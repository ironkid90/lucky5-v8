import { devices, expect, test } from '@playwright/test';

// Run against an isolated Development host with the seeded tester and empty seats.
for (const scenario of [
    { name: 'Desktop with a partial draw ante', profile: {}, machine: 1, funding: 2650, stake: 2500 },
    { name: 'Pixel 7 with a below-minimum last hand', profile: { viewport: devices['Pixel 7'].viewport, isMobile: true, hasTouch: true, userAgent: devices['Pixel 7'].userAgent }, machine: 2, funding: 650, stake: 650 },
    { name: 'Winning hand with double-up and a lost collection response', profile: {}, machine: 3, funding: 25000, stake: 10100, deterministicWin: true }
]) {
    test.describe(scenario.name, () => {
        test.use(scenario.profile);

        test('plays through the real API', async ({ page }) => {
            test.skip(scenario.deterministicWin && process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated entropy fixture');
            const pageErrors = [];
            page.on('pageerror', error => pageErrors.push(error.message));
            await page.goto('/');
            await expect(page).toHaveTitle(/Lucky 5/);
            await page.locator('#auth-username').fill('tester');
            await page.locator('#auth-password').fill('password');
            await page.locator('#auth-submit').click();
            await expect(page.locator('#lobby-screen.active')).toBeVisible();
            await page.locator('.lobby-machine-card')
                .filter({ has: page.getByText('CAB #' + scenario.machine, { exact: true }) }).click();
            await expect(page.locator('#game-screen.active')).toBeVisible();

            const readSnapshot = async () => page.evaluate(async machine => {
                const response = await fetch('/api/Game/machine/' + machine + '/cabinet-snapshot', {
                    headers: { Authorization: 'Bearer ' + sessionStorage.getItem('lucky5_token') }
                });
                if (!response.ok) throw new Error('Snapshot HTTP ' + response.status);
                return (await response.json()).data;
            }, scenario.machine);
            const opening = await readSnapshot();
            expect(Number(opening.credits.machine_credits)).toBe(0);
            await page.locator('#btn-menu').click();
            await page.locator('#btn-cash-in').click();
            await page.locator('#admin-modal-inputs input').fill(String(scenario.funding));
            await page.locator('#admin-modal-btn-confirm').click();
            await expect.poll(async () => Number((await readSnapshot()).credits.machine_credits)).toBe(scenario.funding);
            expect(Number((await readSnapshot()).credits.wallet_balance)).toBe(Number(opening.credits.wallet_balance) - scenario.funding);

            const deal = page.locator('#btn-deal');
            const bet = page.locator('#btn-bet');
            await bet.click();
            await expect(deal).toBeEnabled({ timeout: 15000 });
            if (scenario.deterministicWin) {
                await bet.click();
                await expect(page.locator('#stake-display span')).toHaveText('10,100');
            }
            const reserved = await readSnapshot();
            const remainder = scenario.funding - scenario.stake;
            expect(Number(reserved.credits.machine_credits)).toBe(remainder);
            expect(Number(reserved.credits.reserved_stake)).toBe(scenario.stake);
            await expect(page.locator('#stake-display span')).toHaveText(scenario.stake.toLocaleString('en-US'));

            await deal.click();
            await expect.poll(async () => (await readSnapshot()).game_state).toBe('hold');
            const dealt = await readSnapshot();
            expect(Number(dealt.credits.reserved_stake)).toBe(0);
            expect(Number(dealt.credits.machine_credits)).toBe(remainder);
            await expect(deal).toBeEnabled({ timeout: 15000 });
            const hold = page.locator('.cab-hold[data-index="0"]');
            const desiredHolds = scenario.deterministicWin ? dealt.hand.advised_holds : [0];
            for (let index = 0; index < 5; index++) {
                const button = page.locator('.cab-hold[data-index="' + index + '"]');
                const active = await button.evaluate(node => node.classList.contains('active'));
                if (active !== desiredHolds.includes(index)) {
                    await button.click();
                    if (desiredHolds.includes(index)) await expect(button).toHaveClass(/\bactive\b/);
                    else await expect(button).not.toHaveClass(/\bactive\b/);
                }
            }
            if (!scenario.deterministicWin) await expect(hold).toHaveClass(/\bactive\b/);
            const commandResponse = type => page.waitForResponse(response =>
                response.request().method() === 'POST'
                && new URL(response.url()).pathname.toLowerCase() === '/api/game/cabinet/command'
                && response.request().postDataJSON().command_type === type);
            const drawn = commandResponse('draw');
            await deal.click();
            const response = await drawn;
            expect(response.ok()).toBeTruthy();
            const result = (await response.json()).data.action_result;
            const ante = Math.min(remainder, scenario.stake);
            expect(result.roundId).toBe(dealt.hand.round_id);
            expect(result.chargedDrawAnte).toBe(ante);
            expect(result.cards).toHaveLength(5);
            expect(result.machineCreditsAfterRound).toBe(remainder - ante);

            if (scenario.deterministicWin) {
                expect(result.winAmount).toBe(scenario.stake * 5);
                await expect.poll(async () => (await readSnapshot()).game_state, { timeout: 15000 }).toBe('double_up');
                expect((await readSnapshot()).double_up.dealer_card.code).toBe('10S');
                const small = page.locator('#btn-small');
                await expect(small).toBeEnabled({ timeout: 10000 });
                await expect(page.locator('.du-shuffling .card-front')).toBeVisible();
                const checkReelStop = async route => {
                    if (route.request().postDataJSON().command_type === 'double_up_guess') {
                        expect(await page.locator('.du-shuffling').count()).toBe(0);
                        expect(await page.locator('#card-area .card-back-pattern').count()).toBeGreaterThan(0);
                    }
                    await route.continue();
                };
                await page.route('**/api/Game/cabinet/command', checkReelStop);
                const guess = commandResponse('double_up_guess');
                await small.click();
                const guessed = (await (await guess).json()).data.action_result;
                expect(guessed.status).toBe('Win');
                expect(guessed.currentAmount).toBe(result.winAmount * 2);
                await page.unroute('**/api/Game/cabinet/command', checkReelStop);
                const score = page.locator('#btn-take-score');
                await expect(score).toBeEnabled({ timeout: 15000 });

                let committedCommand;
                await page.route('**/api/Game/cabinet/command', async route => {
                    const command = route.request().postDataJSON();
                    if (command.command_type !== 'take_score' || committedCommand) return route.continue();
                    const committed = await route.fetch();
                    expect((await committed.json()).data.accepted).toBe(true);
                    committedCommand = command.command_id;
                    await route.abort('failed');
                });
                const retried = commandResponse('take_score');
                await score.click();
                const retry = await retried;
                expect(retry.request().postDataJSON().command_id).toBe(committedCommand);
                expect((await retry.json()).data.status).toBe('duplicate');
                await expect.poll(async () => Number((await readSnapshot()).credits.machine_credits))
                    .toBe(scenario.funding - scenario.stake - ante + guessed.currentAmount);
                expect(Number((await readSnapshot()).credits.pending_win_amount)).toBe(0);
                expect(Number((await readSnapshot()).credits.last_played_stake)).toBe(scenario.stake);
                await expect(page.locator('#stake-display span')).toHaveText('10,100');
                await expect(deal).toBeDisabled();

                await bet.click();
                await expect(deal).toBeEnabled({ timeout: 15000 });
                await expect(page.locator('#stake-display span')).toHaveText('10,000');
                expect(Number((await readSnapshot()).credits.reserved_stake)).toBe(10000);

                await page.locator('#btn-menu').click();
                await page.locator('#game-back-lobby').click();
                await expect(page.locator('#lobby-screen.active')).toBeVisible();
            }
            expect(pageErrors).toEqual([]);
        });
    });
}
