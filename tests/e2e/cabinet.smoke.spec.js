import { devices, expect, test } from '@playwright/test';

const pixel = devices['Pixel 7'];
const touchProfile = { viewport: pixel.viewport, isMobile: true, hasTouch: true, userAgent: pixel.userAgent };

// Run against an isolated Development host with the seeded tester and empty seats.
for (const scenario of [
    { name: 'Desktop with a partial draw ante', profile: {}, machine: 1, funding: 2650, stake: 2500 },
    { name: 'Pixel 7 with a below-minimum last hand', profile: touchProfile, machine: 2, funding: 650, stake: 650 },
    { name: 'Pixel 7 with a lost collection response and a protected switch', profile: touchProfile, machine: 3, funding: 25000, stake: 10100, deterministicWin: true }
]) {
    test.describe(scenario.name, () => {
        test.use(scenario.profile);

        test('plays through the real API', async ({ page }) => {
            test.skip(scenario.deterministicWin && process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated entropy fixture');
            if (scenario.deterministicWin) test.slow();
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

            const paytable = page.locator('#paytable');
            const status = paytable.getByRole('status');
            await expect(status).toBeEmpty();
            await expect(paytable.locator('.hand-name').first()).toHaveCSS('font-family', /IBM Plex Mono/);
            await expect(page.locator('#credits')).toHaveCSS('color', 'rgb(133, 242, 188)');
            await expect(page.locator('#stake-display')).toHaveCSS('color', 'rgb(255, 207, 121)');
            const fontLoaded = await paytable.evaluate(async () => {
                const [font] = await document.fonts.load('600 12px "IBM Plex Mono"', 'LUCKY5');
                return font?.status === 'loaded';
            });
            expect(fontLoaded).toBe(true);
            const betLabel = page.locator('#btn-bet .bet-label');
            await expect(betLabel).toBeVisible();
            await expect(betLabel).toHaveCSS('font-family', /IBM Plex Mono/);
            await expect(page.getByRole('button', { name: 'Menu', exact: true })).toBeVisible();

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
            const overlappingPayouts = await paytable.locator('.pay-row').evaluateAll(rows => rows
                .filter(row => {
                    const label = document.createRange();
                    label.selectNodeContents(row.querySelector('.hand-name'));
                    return label.getBoundingClientRect().right > row.querySelector('.pay-amount').getBoundingClientRect().left;
                })
                .map(row => row.dataset.hand));
            expect(overlappingPayouts).toEqual([]);

            await deal.click();
            await expect.poll(async () => (await readSnapshot()).game_state).toBe('hold');
            const dealt = await readSnapshot();
            expect(Number(dealt.credits.reserved_stake)).toBe(0);
            expect(Number(dealt.credits.machine_credits)).toBe(remainder);
            await expect(deal).toBeEnabled({ timeout: 15000 });
            const handBounds = await page.locator('#card-area').evaluate(stage => {
                const { left, right } = stage.getBoundingClientRect();
                return Array.from(stage.querySelectorAll('.card-slot'), card => {
                    const bounds = card.getBoundingClientRect();
                    return bounds.left >= left && bounds.right <= right;
                });
            });
            expect(handBounds).toEqual([true, true, true, true, true]);
            const hold = page.locator('.cab-hold[data-index="0"]');
            const setHolds = async desiredHolds => {
                for (let index = 0; index < 5; index++) {
                    const button = page.locator('.cab-hold[data-index="' + index + '"]');
                    const active = await button.evaluate(node => node.classList.contains('active'));
                    if (active !== desiredHolds.includes(index)) {
                        await button.click();
                        if (desiredHolds.includes(index)) await expect(button).toHaveClass(/\bactive\b/);
                        else await expect(button).not.toHaveClass(/\bactive\b/);
                    }
                }
            };
            await setHolds(scenario.deterministicWin ? dealt.hand.advised_holds : [0]);
            if (!scenario.deterministicWin) await expect(hold).toHaveClass(/\bactive\b/);
            const commandResponse = type => page.waitForResponse(response =>
                response.request().method() === 'POST'
                && new URL(response.url()).pathname.toLowerCase() === '/api/game/cabinet/command'
                && response.request().postDataJSON().command_type === type, { timeout: 15000 });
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
                await expect(deal).toBeEnabled({ timeout: 15000 });
                expect(Number((await readSnapshot()).credits.repeat_stake)).toBe(10100);

                await bet.click();
                await expect.poll(async () => Number((await readSnapshot()).credits.reserved_stake)).toBe(10000);
                await expect(deal).toBeEnabled({ timeout: 15000 });
                await expect(page.locator('#stake-display span')).toHaveText('10,000');

                await deal.click();
                await expect.poll(async () => (await readSnapshot()).game_state).toBe('hold');
                await expect(deal).toBeEnabled({ timeout: 15000 });
                await setHolds((await readSnapshot()).hand.advised_holds);
                await deal.click();
                const switchButton = page.getByRole('button', { name: 'SWITCH', exact: true });
                await expect(switchButton).toBeEnabled({ timeout: 15000 });
                await expect(status).toBeEmpty();
                const switched = commandResponse('double_up_switch');
                await switchButton.click();
                const protectedRound = (await (await switched).json()).data.action_result;
                expect(protectedRound.dealerCard.code).toBe('5S');
                expect(protectedRound.isNoLoseActive).toBe(true);
                await expect(status).toHaveText('LUCKY5 IS ACTIVE');
                await expect(status).toBeVisible();
                await expect(status).toHaveCSS('color', 'rgb(255, 101, 95)');
                const lastPayout = await paytable.locator('.pay-row').last().boundingBox();
                const label = await status.boundingBox();
                const cards = await page.locator('#card-area').boundingBox();
                expect(label.y).toBeGreaterThanOrEqual(lastPayout.y + lastPayout.height);
                expect(label.y + label.height).toBeLessThanOrEqual(cards.y);
                await expect(page.locator('#lucky5-flash')).not.toHaveClass(/\bactive(?:-quick)?\b/);
                await expect(status).toHaveText('LUCKY5 IS ACTIVE');
                const frames = page.locator('#card-area .du-card-frame');
                await expect(frames).toHaveCount(5);
                for (const frame of await frames.all()) {
                    const bounds = await frame.boundingBox();
                    expect(bounds.x).toBeGreaterThanOrEqual(cards.x);
                    expect(bounds.x + bounds.width).toBeLessThanOrEqual(cards.x + cards.width);
                    expect(bounds.y).toBeGreaterThanOrEqual(label.y + label.height);
                    expect(bounds.y + bounds.height).toBeLessThanOrEqual(cards.y + cards.height);
                }

                await page.reload();
                await expect(status).toHaveText('LUCKY5 IS ACTIVE', { timeout: 15000 });
                expect((await readSnapshot()).double_up.is_lucky5_active).toBe(true);
                await expect(score).toBeEnabled({ timeout: 15000 });
                await score.click();
                await expect.poll(async () => (await readSnapshot()).game_state).toBe('idle');
                await expect(status).toBeEmpty();
                await expect(betLabel).toBeVisible();

                await expect(deal).toBeEnabled({ timeout: 15000 });
                const beforeRepeat = await readSnapshot();
                expect(Number(beforeRepeat.credits.repeat_stake)).toBe(10000);
                let committedRepeat;
                await page.route('**/api/Game/cabinet/command', async route => {
                    const command = route.request().postDataJSON();
                    if (command.command_type !== 'repeat_deal' || committedRepeat) return route.continue();
                    expect(command.payload).toEqual({ bet_amount: 10000 });
                    const committed = (await (await route.fetch()).json()).data;
                    expect(committed.accepted).toBe(true);
                    committedRepeat = { commandId: command.command_id, roundId: committed.action_result.roundId };
                    await route.abort('failed');
                });
                const repeated = commandResponse('repeat_deal');
                await deal.click();
                const repeatResponse = await repeated;
                expect(repeatResponse.request().postDataJSON().command_id).toBe(committedRepeat.commandId);
                const repeatReceipt = (await repeatResponse.json()).data;
                expect(repeatReceipt.status).toBe('duplicate');
                expect(repeatReceipt.action_result.roundId).toBe(committedRepeat.roundId);
                const repeatedHand = await readSnapshot();
                expect(repeatedHand.game_state).toBe('hold');
                expect(Number(repeatedHand.credits.reserved_stake)).toBe(0);
                expect(Number(repeatedHand.credits.machine_credits)).toBe(Number(beforeRepeat.credits.machine_credits) - 10000);
                expect(Number(repeatedHand.credits.stake)).toBe(10000);
                await expect(deal).toBeEnabled({ timeout: 15000 });

                await page.locator('#btn-menu').click();
                await page.locator('#game-back-lobby').click();
                await page.locator('#admin-modal-btn-confirm').click();
                await expect(page.locator('#lobby-screen.active')).toBeVisible();
            }
            expect(pageErrors).toEqual([]);
        });
    });
}
