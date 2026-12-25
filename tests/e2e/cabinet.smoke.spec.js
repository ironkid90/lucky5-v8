import { devices, expect, test } from '@playwright/test';

const pixel = devices['Pixel 7'];
const touchProfile = { viewport: pixel.viewport, isMobile: true, hasTouch: true, userAgent: pixel.userAgent };
const cabinetCommandPath = '**/api/Game/cabinet/command';

function cabinetFixture(page, defaultMachine, defaultFunding) {
    const signIn = async (username = 'tester', password = 'password') => {
        await page.goto('/');
        await expect(page).toHaveTitle(/Lucky 5/);
        await page.locator('#auth-username').fill(username);
        await page.locator('#auth-password').fill(password);
        await page.locator('#auth-submit').click();
        await expect(page.locator('#lobby-screen.active')).toBeVisible();
    };
    const openMachine = async machine => {
        await page.locator('.lobby-machine-card')
            .filter({ has: page.getByText('CAB #' + machine, { exact: true }) }).click();
        await expect(page.locator('#game-screen.active')).toBeVisible();
    };
    const readSnapshot = (machine = defaultMachine) => page.evaluate(async id => {
        const response = await fetch('/api/Game/machine/' + id + '/cabinet-snapshot', {
            headers: { Authorization: 'Bearer ' + sessionStorage.getItem('lucky5_token') }
        });
        if (!response.ok) throw new Error('Snapshot HTTP ' + response.status);
        return (await response.json()).data;
    }, machine);
    const fundMachine = async (machine = defaultMachine, amount = defaultFunding) => {
        await page.locator('#btn-menu').click();
        await page.locator('#btn-cash-in').click();
        const input = page.locator('#admin-modal-inputs input');
        await expect(input).toBeFocused();
        await input.fill(String(amount));
        await page.locator('#admin-modal-btn-confirm').click();
        await expect.poll(async () => Number((await readSnapshot(machine)).credits.machine_credits)).toBe(amount);
    };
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
    const commandResponse = type => page.waitForResponse(response =>
        response.request().method() === 'POST'
        && new URL(response.url()).pathname.toLowerCase() === '/api/game/cabinet/command'
        && response.request().postDataJSON().command_type === type, { timeout: 15000 });
    const awardEntries = roundId => page.evaluate(async round => {
        const response = await fetch('/api/Auth/MemberHistory', {
            headers: { Authorization: 'Bearer ' + sessionStorage.getItem('lucky5_token') }
        });
        if (!response.ok) throw new Error('Member history HTTP ' + response.status);
        return (await response.json()).data.filter(entry => entry.type === 'DoubleUpCashout'
            && entry.reference === round.replaceAll('-', ''));
    }, roundId);
    const drawAndSwitchToProtection = async () => {
        const deal = page.locator('#btn-deal');
        const status = page.locator('#paytable').getByRole('status');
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
        await expect(page.locator('#btn-take-score')).toBeEnabled({ timeout: 15000 });
    };
    return { signIn, openMachine, readSnapshot, fundMachine, setHolds, commandResponse, awardEntries, drawAndSwitchToProtection };
}

async function activateCardFace(page, card, touch) {
    await expect(card).toBeVisible();
    const { x, y, width, height } = await card.boundingBox();
    if (touch) await page.touchscreen.tap(x + width / 2, y + height / 2);
    else await page.mouse.click(x + width / 2, y + height / 2);
}

async function exerciseCardHolds(page, fixture, dealt, touch, holdRequests) {
    const { readSnapshot, commandResponse } = fixture;
    const cards = page.locator('#card-area .card-slot');
    const buttons = page.locator('.cab-hold');
    let mask = await cards.evaluateAll(slots => slots.filter(slot => slot.classList.contains('held')).map(slot => Number(slot.dataset.slot)));
    const toggleMask = index => {
        mask = mask.includes(index) ? mask.filter(held => held !== index) : [...mask, index].sort();
    };
    const checkHolds = async () => {
        await expect.poll(async () => (await readSnapshot()).hand.held_indexes.toSorted()).toEqual(mask);
        for (let index = 0; index < 5; index++) {
            const held = mask.includes(index);
            await expect(cards.nth(index)).toHaveAttribute('aria-pressed', String(held));
            expect(await cards.nth(index).evaluate(card => card.classList.contains('held'))).toBe(held);
            expect(await buttons.nth(index).evaluate(button => button.classList.contains('active'))).toBe(held);
        }
    };
    const assertToggle = async (index, activate) => {
        const count = holdRequests.length;
        const before = await readSnapshot();
        const received = commandResponse('hold');
        toggleMask(index);
        await activate();
        const response = await received;
        expect((await response.json()).data.accepted).toBe(true);
        const { round_id, hold_indexes } = response.request().postDataJSON().payload;
        expect(round_id).toBe(dealt.hand.round_id);
        expect(hold_indexes.toSorted()).toEqual(mask);
        await checkHolds();
        expect((await readSnapshot()).state_version).toBe(before.state_version + 1);
        expect(holdRequests).toHaveLength(count + 1);
    };

    const firstCard = page.getByRole('button', { name: /^Hold card 1, .+ of .+$/ });
    await assertToggle(0, () => activateCardFace(page, cards.first().locator('.card-front'), touch));
    await expect(firstCard).toHaveAttribute('tabindex', '0');
    await assertToggle(0, () => buttons.first().click());
    if (!touch) {
        await firstCard.focus();
        await page.keyboard.press('Tab');
        const secondCard = page.getByRole('button', { name: /^Hold card 2, / });
        await expect(secondCard).toBeFocused();
        await assertToggle(1, () => page.keyboard.press('Enter'));
        await expect(secondCard).toBeFocused();
        await assertToggle(1, () => page.keyboard.press('Space'));
    }

    // Commit a hold through the local API but lose its reply. Reload must replay the original envelope.
    const committed = Promise.withResolvers();
    const failed = page.waitForEvent('requestfailed', request => request.postDataJSON()?.command_type === 'hold');
    const dropHoldReply = async route => {
        if (route.request().postDataJSON().command_type !== 'hold') return route.continue();
        const response = await route.fetch();
        expect((await response.json()).data.accepted).toBe(true);
        await route.abort('failed');
        committed.resolve(route.request().postDataJSON());
    };
    await page.route(cabinetCommandPath, dropHoldReply, { times: 1 });
    const beforeLoss = await readSnapshot();
    toggleMask(0);
    await activateCardFace(page, firstCard.locator('.card-front'), touch);
    const original = await committed.promise;
    await failed;
    const replayed = commandResponse('hold');
    await page.reload();
    const replay = await replayed;
    expect(replay.request().postDataJSON()).toEqual(original);
    expect((await replay.json()).data.status).toBe('duplicate');
    await expect(firstCard).toBeEnabled();
    await checkHolds();
    const recovered = await readSnapshot();
    expect(recovered.hand.round_id).toBe(dealt.hand.round_id);
    expect(recovered.state_version).toBe(beforeLoss.state_version + 1);
    await assertToggle(0, () => activateCardFace(page, firstCard.locator('.card-front'), touch));
}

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
            test.slow();
            await page.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
            const pageErrors = [];
            page.on('pageerror', error => pageErrors.push(error.message));
            let missRealtimeUpdates = false;
            if (scenario.deterministicWin) {
                await page.routeWebSocket(/\/CarrePokerGameHub(?:\?|$)/i, socket => {
                    const server = socket.connectToServer();
                    server.onMessage(message => {
                        if (!missRealtimeUpdates || typeof message !== 'string') return socket.send(message);
                        // Hold server notifications and let hub calls such as LeaveMachine complete.
                        const delivered = message.split('\x1e').filter(frame => !/"type"\s*:\s*1[,}]/.test(frame)).join('\x1e');
                        if (delivered) socket.send(delivered);
                    });
                });
            }
            const fixture = cabinetFixture(page, scenario.machine, scenario.funding);
            const { signIn, openMachine, readSnapshot, fundMachine, setHolds, commandResponse, awardEntries,
                drawAndSwitchToProtection } = fixture;
            await signIn();
            await openMachine(scenario.machine);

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

            const opening = await readSnapshot();
            expect(Number(opening.credits.machine_credits)).toBe(0);
            await fundMachine();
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

            const checkCardInput = !scenario.deterministicWin && process.env.LUCKY5_BROWSER_FIXTURE === '1';
            const touch = Boolean(scenario.profile.hasTouch);
            const cardFace = page.locator('#card-area .card-slot .card-front').first();
            const holdRequests = [];
            if (checkCardInput) {
                page.on('request', request => {
                    if (request.method() !== 'POST' || !request.url().toLowerCase().endsWith('/api/game/cabinet/command')) return;
                    const command = request.postDataJSON();
                    if (command.command_type === 'hold') holdRequests.push(command);
                });
                // Keep the input lock after the faces are visible, until the test releases reveal completion.
                await page.evaluate(() => {
                    const dealCards = CabinetStage.dealCards;
                    CabinetStage.dealCards = (cards, complete) => {
                        CabinetStage.dealCards = dealCards;
                        dealCards(cards, () => { window.finishTestReveal = complete; });
                    };
                });
            }
            await deal.click();
            await expect.poll(async () => (await readSnapshot()).game_state).toBe('hold');
            const dealt = await readSnapshot();
            expect(Number(dealt.credits.reserved_stake)).toBe(0);
            expect(Number(dealt.credits.machine_credits)).toBe(remainder);
            if (checkCardInput) {
                await page.waitForFunction(() => typeof window.finishTestReveal === 'function');
                await expect(deal).toBeDisabled();
                await activateCardFace(page, cardFace, touch);
                expect((await readSnapshot()).state_version).toBe(dealt.state_version);
                expect(holdRequests).toEqual([]);
                await page.evaluate(() => window.finishTestReveal());
            }
            await expect(deal).toBeEnabled({ timeout: 15000 });
            const handBounds = await page.locator('#card-area').evaluate(stage => {
                const { left, right } = stage.getBoundingClientRect();
                return Array.from(stage.querySelectorAll('.card-slot'), card => {
                    const bounds = card.getBoundingClientRect();
                    return bounds.left >= left && bounds.right <= right;
                });
            });
            expect(handBounds).toEqual([true, true, true, true, true]);
            if (checkCardInput) await exerciseCardHolds(page, fixture, dealt, touch, holdRequests);
            if (checkCardInput && remainder > 0) {
                const spectator = await page.context().browser().newPage({ baseURL: page.url(), ...touchProfile });
                await spectator.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
                spectator.on('pageerror', error => pageErrors.push(error.message));
                try {
                    const watch = cabinetFixture(spectator, scenario.machine);
                    await watch.signIn('admin', 'admin123');
                    await watch.openMachine(scenario.machine);
                    await expect(spectator.locator('#game-message')).toHaveText('SPECTATOR MODE');
                    // A further hold broadcasts the live hand to the spectator after joining.
                    const broadcast = commandResponse('hold');
                    await activateCardFace(page, cardFace, touch);
                    expect((await (await broadcast).json()).data.accepted).toBe(true);
                    const watchedCard = spectator.locator('#card-area .card-slot .card-front').first();
                    await expect(watchedCard).toBeVisible();
                    await expect(spectator.locator('.cab-hold').first()).toBeDisabled();
                    await expect(spectator.locator('#card-area').getByRole('button', { name: /^Hold card/ })).toHaveCount(0);
                    const watched = [];
                    spectator.on('request', request => {
                        if (request.method() === 'POST' && request.url().toLowerCase().endsWith('/api/game/cabinet/command')) {
                            watched.push(request.postDataJSON());
                        }
                    });
                    const before = await readSnapshot();
                    await activateCardFace(spectator, watchedCard, true);
                    expect((await readSnapshot()).state_version).toBe(before.state_version);
                    expect(watched).toEqual([]);
                } finally {
                    await spectator.close();
                }
            }
            const hold = page.locator('.cab-hold[data-index="0"]');
            await setHolds(scenario.deterministicWin ? dealt.hand.advised_holds : [0]);
            if (!scenario.deterministicWin) await expect(hold).toHaveClass(/\bactive\b/);
            const drawStarted = Promise.withResolvers();
            const sendDraw = Promise.withResolvers();
            const holdDraw = async route => {
                if (route.request().postDataJSON().command_type === 'draw') {
                    drawStarted.resolve();
                    await sendDraw.promise;
                }
                await route.continue();
            };
            if (checkCardInput) await page.route(cabinetCommandPath, holdDraw);
            const drawn = commandResponse('draw');
            await deal.click();
            if (checkCardInput) {
                try {
                    await drawStarted.promise;
                    const count = holdRequests.length;
                    await expect(page.locator('#card-area').getByRole('button', { name: /^Hold card/ })).toHaveCount(0);
                    await activateCardFace(page, cardFace, touch);
                    expect(holdRequests).toHaveLength(count);
                } finally {
                    sendDraw.resolve();
                }
            }
            const response = await drawn;
            if (checkCardInput) {
                await page.unroute(cabinetCommandPath, holdDraw);
                expect(response.request().postDataJSON().payload.hold_indexes).toEqual([0]);
            }
            expect(response.ok()).toBeTruthy();
            const result = (await response.json()).data.action_result;
            const ante = Math.min(remainder, scenario.stake);
            expect(result.roundId).toBe(dealt.hand.round_id);
            expect(result.chargedDrawAnte).toBe(ante);
            expect(result.cards).toHaveLength(5);
            expect(result.machineCreditsAfterRound).toBe(remainder - ante);

            if (!scenario.deterministicWin && process.env.LUCKY5_BROWSER_FIXTURE === '1') {
                // Release the shared fixture seat for the later cabinet-switch check.
                await page.locator('#btn-menu').click();
                await page.locator('#game-back-lobby').click();
                const confirm = page.locator('#admin-modal-btn-confirm');
                const lobby = page.locator('#lobby-screen.active');
                await expect(lobby.or(confirm.filter({ visible: true }))).toBeVisible();
                if (await confirm.isVisible()) await confirm.click();
                await expect(lobby).toBeVisible();
            }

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
                await expect(status).toBeEmpty();

                let committedCommand;
                const commandPath = cabinetCommandPath;
                const dropUnprotectedCollection = async route => {
                    const command = route.request().postDataJSON();
                    if (command.command_type !== 'take_score' || committedCommand) return route.continue();
                    const committed = await route.fetch();
                    expect((await committed.json()).data.accepted).toBe(true);
                    committedCommand = command.command_id;
                    await route.abort('failed');
                };
                await page.route(commandPath, dropUnprotectedCollection);
                const retried = commandResponse('take_score');
                await score.click();
                const retry = await retried;
                expect(retry.request().postDataJSON().command_id).toBe(committedCommand);
                expect((await retry.json()).data.status).toBe('duplicate');
                await page.unroute(commandPath, dropUnprotectedCollection);
                await expect.poll(async () => Number((await readSnapshot()).credits.machine_credits))
                    .toBe(scenario.funding - scenario.stake - ante + guessed.currentAmount);
                expect(Number((await readSnapshot()).credits.pending_win_amount)).toBe(0);
                expect(Number((await readSnapshot()).credits.last_played_stake)).toBe(scenario.stake);
                await expect(page.locator('#stake-display span')).toHaveText('10,100');
                await expect(deal).toBeEnabled({ timeout: 15000 });
                await expect(status).toBeEmpty();
                expect(Number((await readSnapshot()).credits.repeat_stake)).toBe(10100);

                await bet.click();
                await expect.poll(async () => Number((await readSnapshot()).credits.reserved_stake)).toBe(10000);
                await expect(deal).toBeEnabled({ timeout: 15000 });
                await expect(page.locator('#stake-display span')).toHaveText('10,000');

                await deal.click();
                await expect.poll(async () => (await readSnapshot()).game_state).toBe('hold');
                await drawAndSwitchToProtection();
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
                await expect(score).toBeEnabled({ timeout: 15000 });

                const protectedBefore = await readSnapshot();
                expect(protectedBefore.double_up.is_lucky5_active).toBe(true);
                const credits = page.locator('#credits span');
                const checkSettlement = async (before, settled) => {
                    const expectedCredits = Number(before.credits.machine_credits) + Number(before.credits.pending_win_amount);
                    expect(settled.game_state).toBe('idle');
                    expect(Number(settled.credits.machine_credits)).toBe(expectedCredits);
                    expect(Number(settled.credits.pending_win_amount)).toBe(0);
                    expect(settled.double_up?.is_lucky5_active).not.toBe(true);
                    const entries = await awardEntries(before.double_up.round_id);
                    expect(entries).toEqual([expect.objectContaining({
                        amount: Number(before.credits.pending_win_amount), balanceAfter: expectedCredits
                    })]);
                };

                let rejectedCommand;
                const pendingScore = Promise.withResolvers();
                const sendRejection = Promise.withResolvers();
                const finishRecovery = Promise.withResolvers();
                const collectionRequests = [];
                const rejectFirstCollection = async route => {
                    const command = route.request().postDataJSON();
                    if (command.command_type !== 'take_score') return route.continue();
                    collectionRequests.push(command);
                    if (collectionRequests.length > 1) return route.continue();
                    pendingScore.resolve();
                    await sendRejection.promise;
                    // The local API rejects a stale version before settlement and returns its protected snapshot.
                    const rejection = await route.fetch({ postData: { ...command, expected_state_version: command.expected_state_version - 1 } });
                    await route.fulfill({ response: rejection });
                };
                const snapshotPath = `**/api/Game/machine/${scenario.machine}/cabinet-snapshot`;
                const holdRecoverySnapshot = async route => {
                    await finishRecovery.promise;
                    await route.continue();
                };
                await page.route(commandPath, rejectFirstCollection);
                try {
                    await test.step('keeps protection visible while collection is pending and blocks repeat input', async () => {
                        await score.click();
                        await pendingScore.promise;
                        await expect(score).toBeDisabled();
                        await score.tap({ force: true });
                        const pending = await readSnapshot();
                        expect(collectionRequests).toHaveLength(1);
                        expect(pending.state_version).toBe(protectedBefore.state_version);
                        expect(pending.double_up.is_lucky5_active).toBe(true);
                        expect(pending.credits).toEqual(protectedBefore.credits);
                        await expect.soft(status, 'protection while TAKE SCORE is pending')
                            .toHaveText('LUCKY5 IS ACTIVE', { timeout: 1000 });
                        await expect(status).toBeVisible();
                    });

                    await test.step('retains the protected round on rejection before any recovery GET', async () => {
                        await page.route(snapshotPath, holdRecoverySnapshot);
                        const rejected = commandResponse('take_score');
                        sendRejection.resolve();
                        const response = await rejected;
                        expect(response.status()).toBe(409);
                        const rejection = (await response.json()).data;
                        expect(rejection.status).toBe('stale_state');
                        expect(rejection.snapshot.double_up.is_lucky5_active).toBe(true);
                        expect(rejection.snapshot.credits).toEqual(protectedBefore.credits);
                        rejectedCommand = response.request().postDataJSON();
                        await expect.poll(() => page.evaluate(key => sessionStorage.getItem(key), `lucky5_command:tester:${scenario.machine}`)).toBeNull();
                        await expect.soft(status, 'protection after rejection without a recovery GET')
                            .toHaveText('LUCKY5 IS ACTIVE', { timeout: 1000 });
                        await expect(status).toBeVisible();
                        await expect(credits).toHaveText(Number(protectedBefore.credits.machine_credits).toLocaleString('en-US'));
                        await expect(score).toBeEnabled();
                    });
                } finally {
                    sendRejection.resolve();
                    finishRecovery.resolve();
                    await page.unroute(snapshotPath, holdRecoverySnapshot);
                    await page.unroute(commandPath, rejectFirstCollection);
                }

                await test.step('retries the rejected collection and clears protection on successful settlement', async () => {
                    await expect(score).toBeEnabled({ timeout: 15000 });
                    await expect(status).toHaveText('LUCKY5 IS ACTIVE');
                    await credits.evaluate(meter => {
                        const readMeter = () => Number(meter.textContent.replaceAll(',', ''));
                        const values = [readMeter()];
                        const observer = new MutationObserver(() => values.push(readMeter()));
                        observer.observe(meter, { childList: true, subtree: true, characterData: true });
                        window.readCollectionMeter = () => {
                            observer.disconnect();
                            return values;
                        };
                    });
                    const accepted = commandResponse('take_score');
                    await score.click();
                    const response = await accepted;
                    expect(response.request().postDataJSON().command_id).not.toBe(rejectedCommand.command_id);
                    const receipt = (await response.json()).data;
                    expect(receipt.status).toBe('accepted');
                    expect(receipt.action_result.roundId).toBe(protectedBefore.double_up.round_id);
                    await checkSettlement(protectedBefore, receipt.snapshot);
                    await expect(status).toBeEmpty();
                    await expect(credits).toHaveText(Number(receipt.snapshot.credits.machine_credits).toLocaleString('en-US'));
                    await expect(deal).toBeEnabled({ timeout: 15000 });
                    const values = await page.evaluate(() => window.readCollectionMeter());
                    expect(new Set(values).size).toBeGreaterThan(2);
                    expect(values).toEqual([...values].sort((a, b) => a - b));
                    expect(values.at(-1)).toBe(Number(receipt.snapshot.credits.machine_credits));
                    await expect(betLabel).toBeVisible();
                });

                await expect(deal).toBeEnabled({ timeout: 15000 });
                const beforeRepeat = await readSnapshot();
                expect(Number(beforeRepeat.credits.repeat_stake)).toBe(10000);
                let committedRepeat;
                await page.route('**/api/Game/cabinet/command', async route => {
                    const command = route.request().postDataJSON();
                    if (command.command_type !== 'repeat_deal' || committedRepeat) return route.continue();
                    expect(command.payload).toEqual({ bet_amount: 10000, initialize_advised_holds: true });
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

                await test.step('replays the collection receipt and reconciles a later cash-out after a failed sync', async () => {
                    await drawAndSwitchToProtection();
                    const before = await readSnapshot();
                    expect(before.double_up.is_lucky5_active).toBe(true);
                    let original;
                    let latest;
                    const scoreRequests = [];
                    const dropProtectedCollection = async route => {
                        const command = route.request().postDataJSON();
                        if (command.command_type !== 'take_score') return route.continue();
                        scoreRequests.push(command);
                        if (original) return route.continue();
                        missRealtimeUpdates = true;
                        const committed = (await (await route.fetch()).json()).data;
                        expect(committed.status).toBe('accepted');
                        expect(committed.snapshot.game_state).toBe('idle');
                        original = { command, receipt: committed };
                        const cashOutId = crypto.randomUUID();
                        const cashOut = (await (await route.fetch({ postData: {
                            ...command,
                            command_type: 'cash_out',
                            command_id: cashOutId,
                            idempotency_key: cashOutId,
                            expected_state_version: committed.snapshot.state_version,
                            client_sequence_number: committed.snapshot.sequence_number + 1,
                            payload: {}
                        } })).json()).data;
                        expect(cashOut.status).toBe('accepted');
                        latest = cashOut.snapshot;
                        expect(latest.state_version).toBeGreaterThan(committed.snapshot.state_version);
                        expect(Number(latest.credits.machine_credits)).toBe(0);
                        expect(Number(latest.credits.repeat_stake)).toBe(0);
                        await route.abort('failed');
                    };
                    const finishSync = Promise.withResolvers();
                    let syncRequests = 0;
                    const controlRecoverySnapshot = async route => {
                        syncRequests++;
                        if (syncRequests === 1) return route.abort('failed');
                        await finishSync.promise;
                        await route.continue();
                    };
                    await page.route(commandPath, dropProtectedCollection);
                    await page.route(snapshotPath, controlRecoverySnapshot);
                    try {
                        const replayed = commandResponse('take_score');
                        await score.click();
                        const response = await replayed;
                        const replay = (await response.json()).data;
                        expect(response.request().postDataJSON()).toEqual(original.command);
                        expect(replay.status).toBe('duplicate');
                        expect(replay.action_result).toEqual(original.receipt.action_result);
                        expect(replay.snapshot.state_version).toBeLessThan(latest.state_version);
                        await checkSettlement(before, replay.snapshot);
                        await expect.soft.poll(() => syncRequests, { message: 'retry the failed authoritative GET' })
                            .toBe(2);
                        await expect.soft(deal, 'repeat DEAL is blocked while the fresh GET is pending').toBeDisabled();
                        await expect.soft(bet, 'BET is blocked while the fresh GET is pending').toBeDisabled();
                        await expect(score).toBeDisabled();
                        await expect(credits).toHaveText(Number(before.credits.machine_credits).toLocaleString('en-US'));
                        expect(scoreRequests).toEqual([original.command, original.command]);
                    } finally {
                        finishSync.resolve();
                        await page.unroute(snapshotPath, controlRecoverySnapshot);
                        await page.unroute(commandPath, dropProtectedCollection);
                        missRealtimeUpdates = false;
                    }
                    await expect(credits).toHaveText('0');
                    await expect(status).toBeEmpty();
                    await expect(deal).toBeDisabled();
                    await expect(score).toBeDisabled();
                    await expect(bet).toBeEnabled();
                    const settled = await readSnapshot();
                    expect(settled.state_version).toBe(latest.state_version);
                    expect(Number(settled.credits.pending_win_amount)).toBe(0);
                });

                await page.locator('#btn-menu').click();
                await page.locator('#game-back-lobby').click();
                await expect(page.locator('#lobby-screen.active')).toBeVisible();
                await page.reload();
                await expect(page.locator('#lobby-screen.active')).toBeVisible();
                const reloaded = await readSnapshot();
                expect(Number(reloaded.credits.machine_credits)).toBe(0);
                expect(reloaded.double_up?.is_lucky5_active).not.toBe(true);

                const startProtectedRound = async () => {
                    await openMachine(scenario.machine);
                    await expect(bet).toBeEnabled();
                    await fundMachine();
                    await bet.click();
                    await expect(deal).toBeEnabled({ timeout: 15000 });
                    await deal.click();
                    await expect.poll(async () => (await readSnapshot()).game_state).toBe('hold');
                    await drawAndSwitchToProtection();
                    return readSnapshot();
                };
                const leaveProtectedCabinet = async () => {
                    await page.locator('#btn-menu').click();
                    await page.locator('#game-back-lobby').click();
                    await page.locator('#admin-modal-btn-confirm').click();
                };

                for (const stage of ['snapshot', 'second replay']) {
                    await test.step(`returns to the lobby during the deferred ${stage}`, async () => {
                        const duringReplay = stage === 'second replay';
                        const before = await startProtectedRound();
                        const release = Promise.withResolvers();
                        const requests = [];
                        let receipt;
                        let heldRequest;
                        const hold = async route => {
                            heldRequest = route.request();
                            await release.promise;
                            if (!heldRequest.failure()) await route.continue();
                        };
                        const holdSnapshot = route => heldRequest ? route.continue() : hold(route);
                        const interceptScore = async route => {
                            const command = route.request().postDataJSON();
                            if (command.command_type !== 'take_score') return route.continue();
                            requests.push(command);
                            if (requests.length === 1) {
                                missRealtimeUpdates = true;
                                receipt = (await (await route.fetch()).json()).data;
                                expect(receipt.status).toBe('accepted');
                                if (!duringReplay) await page.route(snapshotPath, holdSnapshot);
                                return route.abort('failed');
                            }
                            if (duringReplay) {
                                if (requests.length === 2) return route.abort('failed');
                                if (requests.length === 3) return hold(route);
                            }
                            return route.continue();
                        };
                        const pending = () => page.evaluate(key => JSON.parse(sessionStorage.getItem(key)), `lucky5_command:tester:${scenario.machine}`);
                        await page.route(commandPath, interceptScore);
                        try {
                            await score.click();
                            await expect.poll(() => Boolean(heldRequest), { timeout: 15000 }).toBe(true);
                            await expect(score).toBeDisabled();
                            await expect(deal).toBeDisabled();
                            await expect(bet).toBeDisabled();
                            const expectedPending = duringReplay ? requests[0] : null;
                            expect(requests).toEqual(Array(duringReplay ? 3 : 2).fill(requests[0]));
                            expect(await pending()).toEqual(expectedPending);

                            await leaveProtectedCabinet();
                            await expect.poll(async () => ({
                                lobbyVisible: await page.locator('#lobby-screen.active').isVisible(),
                                pageErrors
                            })).toEqual({ lobbyVisible: true, pageErrors: [] });
                            await expect.poll(() => heldRequest.failure()?.errorText).toBeTruthy();
                            expect(await pending()).toEqual(expectedPending);
                            missRealtimeUpdates = false;

                            // Keep the old route held while a different cabinet loads its own state.
                            await openMachine(1);
                            const next = await readSnapshot(1);
                            expect(next.game_state).toBe('idle');
                            expect(Number(next.credits.machine_credits)).toBe(0);
                            await expect(credits).toHaveText('0');
                            await expect(status).toBeEmpty();
                            await expect(deal).toBeDisabled();
                            await expect(bet).toBeEnabled();
                            expect(await page.evaluate(() => sessionStorage.getItem('lucky5_machineId'))).toBe('1');
                            if (duringReplay) {
                                await fundMachine(1, 2500);
                                const reservedNext = commandResponse('reserve_stake');
                                await bet.click();
                                const response = await reservedNext;
                                expect(response.request().postDataJSON().machine_id).toBe(1);
                                expect((await response.json()).data.accepted).toBe(true);
                                await expect(deal).toBeEnabled();
                            }
                            expect(await pending()).toEqual(expectedPending);
                        } finally {
                            release.resolve();
                            missRealtimeUpdates = false;
                            await page.unroute(snapshotPath, holdSnapshot);
                            await page.unroute(commandPath, interceptScore);
                        }

                        await page.locator('#btn-menu').click();
                        await page.locator('#game-back-lobby').click();
                        await expect(page.locator('#lobby-screen.active')).toBeVisible();
                        if (duringReplay) {
                            const replayed = commandResponse('take_score');
                            await openMachine(scenario.machine);
                            const replay = await replayed;
                            expect(replay.request().postDataJSON()).toEqual(requests[0]);
                            expect((await replay.json()).data.status).toBe('duplicate');
                            await expect.poll(pending).toBeNull();
                            await expect(credits).toHaveText('0');
                            await expect(status).toBeEmpty();
                            await expect(deal).toBeDisabled();
                            await expect(bet).toBeEnabled();
                        }
                        await checkSettlement(before, receipt.snapshot);
                        const left = await readSnapshot();
                        expect(Number(left.credits.machine_credits)).toBe(0);
                        expect(Number(left.credits.pending_win_amount)).toBe(0);
                    });
                }
                await page.locator('#btn-menu').click();
                await page.locator('#game-back-lobby').click();
                await expect(page.locator('#lobby-screen.active')).toBeVisible();
            }
            expect(pageErrors).toEqual([]);
        });
    });
}

test.describe('TAKE SCORE departure', () => {
    test.use({ ...touchProfile, baseURL: 'http://127.0.0.1:5076' });
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated entropy fixture');

    for (const { phase, wrappers = false } of [
        { phase: 'before forwarding' },
        { phase: 'after commit' },
        { phase: 'during the credit drain' },
        { phase: 'during the credit drain', wrappers: true }
    ]) {
        test(`${wrappers ? 'installed wrappers: ' : ''}leaves ${phase} without carrying state to the next cabinet`, async ({ page }) => {
            test.slow();
            const { signIn, openMachine, readSnapshot, fundMachine, setHolds, commandResponse,
                awardEntries } = cabinetFixture(page, 3, 25000);
            const lobby = page.locator('#lobby-screen.active');
            const deal = page.locator('#btn-deal');
            const bet = page.locator('#btn-bet');
            const score = page.locator('#btn-take-score');
            const pageErrors = [];
            page.on('pageerror', error => pageErrors.push(error.message));
            const leaveCabinet = async (confirm = false) => {
                // The opt-in input guard blocks the menu key during presentation. Open the panel
                // through its runtime entry point and exercise the real Back to Lobby button.
                if (wrappers) await page.evaluate(() => setMenuPanelOpen(true));
                else await page.locator('#btn-menu').click();
                await page.locator('#game-back-lobby').click();
                if (confirm) await page.locator('#admin-modal-btn-confirm').click();
            };
            const pendingScore = () => page.evaluate(() => JSON.parse(sessionStorage.getItem('lucky5_command:tester:3')));
            await signIn();
            const nextCabinetBefore = await readSnapshot(1);
            expect(nextCabinetBefore.game_state).toBe('idle');
            expect(Number(nextCabinetBefore.credits.machine_credits)).toBe(0);
            await openMachine(3);
            await expect(bet).toBeEnabled();
            await fundMachine();
            await bet.click();
            await expect(deal).toBeEnabled({ timeout: 15000 });
            await deal.click();
            await expect.poll(async () => (await readSnapshot()).game_state).toBe('hold');
            await expect(deal).toBeEnabled({ timeout: 15000 });
            await setHolds((await readSnapshot()).hand.advised_holds);
            await deal.click();
            await expect(page.getByRole('button', { name: 'SWITCH', exact: true })).toBeEnabled({ timeout: 15000 });
            await expect(score).toBeEnabled();
            const before = await readSnapshot();
            expect(before.game_state).toBe('double_up');
            expect(Number(before.credits.pending_win_amount)).toBeGreaterThan(0);
            const duringDrain = phase === 'during the credit drain';
            const initialPending = !duringDrain;
            const wrapperNames = await page.evaluate(install => {
                if (install) CabinetOrchestrator.install();
                return Object.keys(CabinetOrchestrator.originals);
            }, wrappers);
            if (wrappers) expect(wrapperNames).toEqual(expect.arrayContaining(['animateDrainToCredits', 'fetchMachineSession']));
            else expect(wrapperNames).toEqual([]);
            const release = Promise.withResolvers();
            const interceptionFinished = Promise.withResolvers();
            const requests = [];
            let heldRequest;
            const interceptCollection = async route => {
                const request = route.request();
                const command = request.postDataJSON();
                requests.push(command);
                if (duringDrain || command.command_type !== 'take_score' || heldRequest) return route.continue();
                const committed = phase === 'after commit' ? await route.fetch() : null;
                if (committed) expect((await committed.json()).data.status).toBe('accepted');
                heldRequest = request;
                try {
                    const resume = await release.promise;
                    if (!resume || request.failure()) return;
                    if (committed) await route.fulfill({ response: committed });
                    else await route.continue();
                } finally {
                    interceptionFinished.resolve();
                }
            };
            if (duringDrain) {
                await page.evaluate(() => {
                    // Run the first real drain frame and hold the rest until the next cabinet opens.
                    const drain = window.animateDrainToCredits;
                    window.animateDrainToCredits = function (...args) {
                        window.animateDrainToCredits = drain;
                        const { registerHandler, unregisterHandler } = CabinetClock;
                        CabinetClock.registerHandler = handler => {
                            let first = true;
                            let active = true;
                            const held = tick => {
                                if (!first) return;
                                first = false;
                                handler(tick);
                            };
                            CabinetClock.unregisterHandler = current => {
                                if (current !== handler) return unregisterHandler(current);
                                active = false;
                                unregisterHandler(held);
                                CabinetClock.unregisterHandler = unregisterHandler;
                            };
                            registerHandler(held);
                            window.heldDrainIsActive = () => active;
                            window.finishHeldDrain = () => {
                                const startTick = CabinetClock.getTickCount();
                                for (let frame = 0; active && frame <= CabinetClock.msToTicks(T.countUpMaxMs); frame++) {
                                    handler(startTick + frame);
                                }
                            };
                        };
                        try { return drain.apply(this, args); }
                        finally { CabinetClock.registerHandler = registerHandler; }
                    };
                });
            }

            await page.route(cabinetCommandPath, interceptCollection);
            const nextCabinetState = async () => {
                const [snapshot, display] = await Promise.all([
                    readSnapshot(1),
                    page.evaluate(() => ({
                        selectedMachine: Number(sessionStorage.getItem('lucky5_machineId')),
                        displayedCredits: document.querySelector('#credits span').textContent
                    }))
                ]);
                return { ...display, serverCredits: Number(snapshot.credits.machine_credits),
                    serverState: snapshot.game_state, serverVersion: snapshot.state_version };
            };
            const expectedNextCabinet = { selectedMachine: 1, displayedCredits: '0', serverCredits: 0,
                serverState: 'idle', serverVersion: expect.any(Number) };
            let original;
            try {
                await score.click();
                if (duringDrain) {
                    await expect(page.locator('#game-message')).toHaveText('COLLECTING...');
                    expect(await page.evaluate(() => window.heldDrainIsActive())).toBe(true);
                } else {
                    await expect.poll(() => Boolean(heldRequest)).toBe(true);
                }
                original = requests[0];
                expect(original).toMatchObject({ command_type: 'take_score', machine_id: 3 });
                expect(await pendingScore()).toEqual(initialPending ? original : null);
                await expect(score).toBeDisabled();
                await expect(deal).toBeDisabled();
                await expect(bet).toBeDisabled();

                await leaveCabinet(initialPending);
                await expect.poll(async () => ({ lobbyVisible: await lobby.isVisible(), pageErrors }))
                    .toEqual({ lobbyVisible: true, pageErrors: [] });
                if (!duringDrain) await expect.poll(() => heldRequest.failure()?.errorText).toBeTruthy();

                await openMachine(1);
                await expect(bet).toBeEnabled();
                await expect.poll(nextCabinetState).toEqual(expectedNextCabinet);
                if (duringDrain) {
                    const outgoingDrainActive = await page.evaluate(() => {
                        const active = window.heldDrainIsActive();
                        window.finishHeldDrain();
                        return active;
                    });
                    expect.soft(outgoingDrainActive, 'outgoing drain remains registered after departure').toBe(false);
                } else release.resolve(true);
                expect(await nextCabinetState()).toEqual(expectedNextCabinet);
                await expect(deal).toBeDisabled();
                await expect(bet).toBeEnabled();
                await expect(page.locator('#paytable').getByRole('status')).toBeEmpty();
                await expect(page.locator('#game-message')).toHaveText('CASH IN FROM MENU');
                expect(await page.evaluate(() => CabinetState.get().presentation.locked)).toBe(false);
                expect(requests).toEqual([original]);
                expect(await pendingScore()).toEqual(initialPending ? original : null);
            } finally {
                release.resolve(false);
                if (heldRequest) await interceptionFinished.promise;
                await page.unroute(cabinetCommandPath, interceptCollection);
            }

            await leaveCabinet();
            await expect(lobby).toBeVisible();
            if (initialPending) {
                const replayed = commandResponse('take_score');
                await openMachine(3);
                const response = await replayed;
                expect(response.request().postDataJSON()).toEqual(original);
                const replay = (await response.json()).data;
                if (phase === 'after commit') expect(replay.status).toBe('duplicate');
                else if (replay.accepted) expect(replay.action_result.currentAmount).toBe(0);
                await expect.poll(pendingScore).toBeNull();
                await expect(bet).toBeEnabled();
                await expect(page.locator('#credits span')).toHaveText('0');
                await expect(deal).toBeDisabled();
                await leaveCabinet();
                await expect(lobby).toBeVisible();
            }
            const settled = await readSnapshot();
            expect(settled.game_state).toBe('idle');
            expect(Number(settled.credits.machine_credits)).toBe(0);
            expect(Number(settled.credits.pending_win_amount)).toBe(0);
            expect(await awardEntries(before.double_up.round_id)).toEqual([expect.objectContaining({
                amount: Number(before.credits.pending_win_amount)
            })]);
            expect(pageErrors).toEqual([]);
        });
    }

    test('keeps machine-closing winnings in machine credits until the player explicitly cashes out', async ({ page }) => {
        test.slow();
        const fx = cabinetFixture(page, 3, 25000);
        const { signIn, openMachine, readSnapshot, fundMachine, setHolds } = fx;
        const pageErrors = [];
        const commands = [];
        page.on('pageerror', error => pageErrors.push(error.message));
        page.on('request', req => {
            if (req.method() === 'POST' && req.url().toLowerCase().endsWith('/api/game/cabinet/command')) {
                commands.push(req.postDataJSON().command_type);
            }
        });
        await page.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
        await signIn();
        await openMachine(3);
        await fundMachine();
        const deal = page.locator('#btn-deal');
        await page.locator('#btn-bet').click();
        await expect(deal).toBeEnabled({ timeout: 15000 });
        await deal.click();
        await expect.poll(async () => (await readSnapshot()).game_state).toBe('hold');
        await expect(deal).toBeEnabled({ timeout: 15000 });
        await setHolds((await readSnapshot()).hand.advised_holds);
        await deal.click();
        await expect(page.getByRole('button', { name: 'SWITCH', exact: true })).toBeEnabled({ timeout: 15000 });

        // Deterministically exercise the MachineClosed branch without waiting for
        // a real 40M credit balance on the fixture cabinet.
        await page.route(cabinetCommandPath, async route => {
            const command = route.request().postDataJSON();
            if (command.command_type !== 'take_score') return route.continue();
            const response = await route.fetch();
            const json = await response.json();
            if (json.data?.accepted) {
                json.data.action_result.status = 'MachineClosed';
                json.data.snapshot.session.is_machine_closed = true;
                json.data.snapshot.session.can_cash_out = true;
            }
            await route.fulfill({ response, json });
        });
        const pendingBefore = Number((await readSnapshot()).credits.pending_win_amount);
        await page.locator('#btn-take-score').click();
        await expect(page.locator('#game-message')).toContainText(/MACHINE CLOSED/i, { timeout: 20000 });
        await expect.poll(() => commands.filter(type => type === 'cash_out').length).toBe(0);
        const after = await readSnapshot();
        expect(Number(after.credits.machine_credits)).toBeGreaterThanOrEqual(pendingBefore);
        expect(Number(after.credits.pending_win_amount)).toBe(0);
        await expect(page.locator('#btn-bet')).toBeDisabled();
        await expect(deal).toBeDisabled();
        await page.locator('#btn-menu').click();
        await expect(page.locator('#btn-cash-out')).toBeVisible();
        expect(await page.evaluate(() => ({ machineSessionClosed, machineCanCashOut })))
            .toEqual({ machineSessionClosed: true, machineCanCashOut: true });
        expect(commands).not.toContain('cash_out');
        expect(pageErrors).toEqual([]);
    });
});

test.describe('Cabinet keyboard focus', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated funded fixture');
    test.use({ baseURL: 'http://127.0.0.1:5075' });

    test('keeps Leave Game confirmation and pending departure from sending a HOLD', async ({ page }) => {
        const { signIn, openMachine, fundMachine, readSnapshot } = cabinetFixture(page, 2, 650);
        const menu = page.getByRole('button', { name: 'Menu', exact: true });
        const back = page.locator('#game-back-lobby');
        const modal = page.locator('#admin-modal-container');
        const yes = modal.locator('#admin-modal-btn-confirm');
        const no = modal.locator('#admin-modal-btn-cancel');
        const holdKey = page.locator('.cab-hold[data-index="0"]');
        const holdRequests = [];
        const pageErrors = [];
        page.on('pageerror', error => pageErrors.push(error.message));
        page.on('request', request => {
            if (request.method() !== 'POST' || !request.url().toLowerCase().endsWith('/api/game/cabinet/command')) return;
            const command = request.postDataJSON();
            if (command.command_type === 'hold') holdRequests.push(command);
        });
        const openLeave = async () => {
            await menu.click();
            await back.click();
            await expect(yes).toBeFocused();
        };

        await signIn('admin', 'admin123');
        await openMachine(2);
        await fundMachine();
        await page.locator('#btn-bet').click();
        await page.locator('#btn-deal').click();
        const card = page.getByRole('button', { name: /^Hold card 1, / });
        await expect(card).toBeEnabled({ timeout: 15000 });
        const before = await readSnapshot();

        const reset = page.locator('#btn-reset-machine');
        await menu.click();
        await reset.click();
        await expect(yes).toBeFocused();
        await expect(holdKey).toBeDisabled();
        await expect(card).toBeDisabled();
        await card.evaluate(element => element.focus());
        await expect(yes).toBeFocused();
        await page.keyboard.press('Escape');
        await expect(modal).toBeHidden();
        await expect(reset).toBeFocused();
        await page.locator('#btn-close-menu').click();

        await openLeave();
        await expect(modal).toHaveRole('dialog');
        await expect(holdKey).toBeDisabled();
        await page.keyboard.press('Shift+Tab');
        await expect(no).toBeFocused();
        await page.keyboard.press('Shift+Tab');
        await expect(yes).toBeFocused();
        await page.keyboard.press('Tab');
        await expect(no).toBeFocused();
        await page.keyboard.press('Enter');
        await expect(modal).toBeHidden();
        await expect(menu).toBeFocused();
        await expect(card).toBeEnabled();

        await openLeave();
        await modal.locator('#admin-modal-message').click();
        await page.keyboard.press('Escape');
        await expect(modal).toBeHidden();
        await expect(menu).toBeFocused();
        await expect(holdKey).toBeEnabled();

        const departure = Promise.withResolvers();
        const release = Promise.withResolvers();
        const snapshotPath = '**/api/Game/machine/2/cabinet-snapshot';
        await openLeave();
        await page.route(snapshotPath, async route => {
            const response = await route.fetch();
            departure.resolve();
            await release.promise;
            await route.fulfill({ response });
        }, { times: 1 });
        try {
            await page.keyboard.press('Tab');
            await page.keyboard.press('Tab');
            await expect(yes).toBeFocused();
            await page.keyboard.press('Enter');
            await departure.promise;
            await expect(modal).toBeHidden();
            await expect(page.locator('#game-screen.active')).toBeVisible();
            await expect(holdKey).toBeDisabled();
            await page.keyboard.press('Tab');
            await page.keyboard.press('Enter');
            await page.keyboard.press('Space');
            const pending = await readSnapshot();
            expect(pending.state_version).toBe(before.state_version);
            expect(pending.hand.held_indexes).toEqual(before.hand.held_indexes);
            expect(holdRequests).toEqual([]);
        } finally {
            release.resolve();
        }
        await expect(page.locator('#lobby-screen.active')).toBeVisible();
        expect(holdRequests).toEqual([]);
        expect(pageErrors).toEqual([]);
    });

    test('retains the focused fallback card across confirmed HOLD snapshots', async ({ page }) => {
        const { signIn, openMachine, fundMachine, readSnapshot, commandResponse } = cabinetFixture(page, 1, 2500);
        await signIn('admin', 'admin123');
        await openMachine(1);
        await fundMachine();
        await page.evaluate(() => {
            const config = window.GAME_CONFIG;
            window.GAME_CONFIG = { ...config, features: { ...config.features, enableCabinetStage: false } };
        });
        await page.locator('#btn-bet').click();
        await page.locator('#btn-deal').click();
        const card = page.getByRole('button', { name: /^Hold card 1, / });
        await expect(card).toBeEnabled({ timeout: 15000 });
        await expect(card.locator('img[alt="card"]')).toBeVisible();
        await expect(page.getByRole('button', { name: 'Hold card 5, 10 of hearts' })).toBeVisible();
        const alternateLabels = await page.evaluate(() => {
            const original = cards[0].code;
            const cardSlot = document.querySelector('#card-area .card-slot');
            try {
                // Exercise label handling for legacy or unrecognized codes without changing the fixture deck.
                return ['JokerW', '15J'].map(code => {
                    cards[0].code = code;
                    updateCardHoldControls(false);
                    return cardSlot.getAttribute('aria-label');
                });
            } finally {
                cards[0].code = original;
                updateCardHoldControls(false);
            }
        });
        expect(alternateLabels).toEqual(['Hold card 1, joker', 'Hold card 1']);
        await card.focus();
        for (const key of ['Enter', 'Space']) {
            const before = await readSnapshot();
            const held = commandResponse('hold');
            await page.keyboard.press(key);
            const receipt = (await (await held).json()).data;
            expect(receipt.accepted).toBe(true);
            expect(receipt.snapshot.hand.round_id).toBe(before.hand.round_id);
            expect(receipt.snapshot.state_version).toBe(before.state_version + 1);
            await expect(card).toBeFocused();
            // Space on the same focused slot is a separate press after the scan debounce.
            await page.evaluate(() => new Promise(resolve => CabinetClock.delayTicks(4, resolve)));
        }
        await page.locator('#btn-menu').click();
        await page.locator('#game-back-lobby').click();
        await page.locator('#admin-modal-btn-confirm').click();
        await expect(page.locator('#lobby-screen.active')).toBeVisible();
    });

    for (const scenario of [
        { label: 'committed HOLD and a different physical HOLD', machine: 1, funding: 2500, committed: true },
        { label: 'precommit loss and a different card HOLD after a failed refresh', machine: 2, funding: 650, committed: false },
        { label: 'committed HOLD and immediate DRAW', machine: 3, funding: 10000, committed: true, draw: true }
    ]) {
        test(`recovers ${scenario.label} without reloading`, async ({ page }) => {
            const { signIn, openMachine, fundMachine, readSnapshot, commandResponse } = cabinetFixture(page, scenario.machine, scenario.funding);
            let muteRealtime = false;
            await page.routeWebSocket(/\/CarrePokerGameHub(?:\?|$)/i, socket => {
                const server = socket.connectToServer();
                server.onMessage(message => {
                    if (!muteRealtime || typeof message !== 'string') return socket.send(message);
                    const replies = message.split('\x1e').filter(frame => !/"type"\s*:\s*1[,}]/.test(frame)).join('\x1e');
                    if (replies) socket.send(replies);
                });
            });
            await signIn();
            await openMachine(scenario.machine);
            await fundMachine();
            await page.locator('#btn-bet').click();
            const deal = page.locator('#btn-deal');
            await deal.click();
            await expect.poll(async () => (await readSnapshot()).game_state).toBe('hold');
            await expect(deal).toBeEnabled({ timeout: 15000 });
            const before = await readSnapshot();
            const cards = page.locator('#card-area .card-slot');
            const keys = page.locator('.cab-hold');
            const initialMask = await cards.evaluateAll(slots => slots.filter(slot => slot.classList.contains('held')).map(slot => Number(slot.dataset.slot)));
            const toggle = (mask, index) => mask.includes(index) ? mask.filter(held => held !== index) : [...mask, index].sort();
            const firstMask = toggle(initialMask, 0);
            const nextMask = scenario.draw ? firstMask : toggle(firstMask, 1);
            const commands = [];
            const receipts = [];
            const errors = [];
            let navigations = 0;
            page.on('pageerror', error => errors.push(error.message));
            page.on('framenavigated', frame => { if (frame === page.mainFrame()) navigations++; });
            page.on('request', request => {
                if (request.method() === 'POST' && request.url().toLowerCase().endsWith('/api/game/cabinet/command')) {
                    commands.push(request.postDataJSON());
                }
            });
            page.on('response', async response => {
                if (response.request().method() !== 'POST' || !response.url().toLowerCase().endsWith('/api/game/cabinet/command')) return;
                receipts.push((await response.json()).data);
            });
            muteRealtime = true;

            await page.route(cabinetCommandPath, async route => {
                if (scenario.committed) {
                    const response = await route.fetch();
                    expect((await response.json()).data.accepted).toBe(true);
                }
                await route.abort('failed');
            }, { times: 1 });
            const lost = page.waitForEvent('requestfailed', request => request.postDataJSON()?.command_type === 'hold');
            if (scenario.committed) await cards.first().click();
            else await keys.first().click();
            await lost;
            await expect(deal).toBeEnabled();
            const afterLoss = await readSnapshot();
            expect(afterLoss.state_version).toBe(before.state_version + Number(scenario.committed));
            expect(afterLoss.hand.held_indexes.toSorted()).toEqual(scenario.committed ? firstMask : before.hand.held_indexes.toSorted());
            expect(commands).toHaveLength(1);
            expect(commands[0].payload.hold_indexes.toSorted()).toEqual(firstMask);

            if (!scenario.committed) {
                // A received replay receipt is insufficient when the current snapshot read fails.
                const snapshotPath = `**/api/Game/machine/${scenario.machine}/cabinet-snapshot`;
                await page.route(snapshotPath, route => route.abort('failed'), { times: 1 });
                await cards.nth(1).click();
                await expect(page.locator('#game-message')).toHaveText('SYNCING CABINET - TRY AGAIN');
                await expect(deal).toBeEnabled();
                expect(commands).toHaveLength(2);
                await page.evaluate(() => new Promise(resolve => CabinetClock.delayTicks(4, resolve)));
            }
            if (!scenario.draw) {
                if (scenario.committed) await keys.nth(1).click();
                else await cards.nth(1).click();
                await expect.poll(() => receipts.length).toBe(2);
                expect(commands).toHaveLength(3);
                expect(commands[2].command_id).not.toBe(commands[0].command_id);
                expect(commands[2].payload.hold_indexes.toSorted()).toEqual(nextMask);
                expect(receipts[1].status).toBe('accepted');
                expect(receipts[1].state_version).toBe(before.state_version + 2);
                expect((await readSnapshot()).hand.held_indexes.toSorted()).toEqual(nextMask);
                for (let index = 0; index < 5; index++) {
                    await expect(cards.nth(index)).toHaveAttribute('aria-pressed', String(nextMask.includes(index)));
                }
            }
            const drawResult = commandResponse('draw');
            await deal.click();
            const draw = await drawResult;
            const receipt = (await draw.json()).data;
            const command = draw.request().postDataJSON();
            expect(command.command_id).not.toBe(commands[0].command_id);
            expect(command.command_id).not.toBe(commands.at(-2).command_id);
            expect(command.payload.round_id).toBe(before.hand.round_id);
            expect(command.payload.hold_indexes.toSorted()).toEqual(nextMask);
            expect(receipt.status).toBe('accepted');
            expect(receipt.state_version).toBe(before.state_version + (scenario.draw ? 2 : 3));
            expect(commands).toHaveLength(scenario.draw ? 3 : 4);
            expect(commands[1]).toEqual(commands[0]);
            expect(receipts[0].status).toBe(scenario.committed ? 'duplicate' : 'accepted');
            expect(receipts[0].state_version).toBe(before.state_version + 1);
            expect(navigations).toBe(0);
            expect(errors).toEqual([]);
        });
    }
});

test.describe('HOLD after SignalR reconnect', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated funded fixture');
    test.use({ baseURL: 'http://127.0.0.1:5077' });

    for (const scenario of [
        { label: 'reconciles the hand before the next HOLD', action: 'hold', machine: 1, funding: 2650, mask: [0, 1] },
        { label: 'reconciles the hand before the next DRAW', action: 'draw', machine: 2, funding: 5100, mask: [0] },
        { label: 'keeps an already drawn hand settled', action: 'draw', machine: 3, funding: 10100, alreadyDrawn: true }
    ]) {
        test(scenario.label, async ({ page }) => {
            const { signIn, openMachine, fundMachine, readSnapshot, commandResponse, setHolds } = cabinetFixture(page, scenario.machine, scenario.funding);
            let socket;
            let connections = 0;
            let missedUpdates = 0;
            let missRealtime = false;
            await page.routeWebSocket(/\/CarrePokerGameHub(?:\?|$)/i, browser => {
                socket = browser;
                connections++;
                const server = browser.connectToServer();
                server.onMessage(message => {
                    if (!missRealtime || typeof message !== 'string') return browser.send(message);
                    const replies = message.split('\x1e').filter(frame => {
                        if (!/"type"\s*:\s*1[,}]/.test(frame)) return true;
                        missedUpdates++;
                        return false;
                    }).join('\x1e');
                    if (replies) browser.send(replies);
                });
            });
            await signIn();
            await openMachine(scenario.machine);
            await fundMachine();
            await page.locator('#btn-bet').click();
            const deal = page.locator('#btn-deal');
            await deal.click();
            await expect.poll(async () => (await readSnapshot()).game_state).toBe('hold');
            await expect(deal).toBeEnabled({ timeout: 15000 });
            if (scenario.alreadyDrawn) {
                await setHolds([]);
                await page.evaluate(() => new Promise(resolve => CabinetClock.delayTicks(4, resolve)));
            }
            const cards = page.locator('#card-area .card-slot');
            const keys = page.locator('.cab-hold');
            const initial = await readSnapshot();
            expect(initial.hand.held_indexes).toEqual([]);
            const commands = [];
            const errors = [];
            const snapshotPath = `**/api/Game/machine/${scenario.machine}/cabinet-snapshot`;
            let failedReads = 0;
            let staleReads = 0;
            let snapshotMode = 'offline';
            let navigations = 0;
            page.on('pageerror', error => errors.push(error.message));
            page.on('framenavigated', frame => { if (frame === page.mainFrame()) navigations++; });
            page.on('request', request => {
                if (request.method() === 'POST' && request.url().toLowerCase().endsWith('/api/game/cabinet/command')) {
                    commands.push(request.postDataJSON());
                }
            });
            missRealtime = true;
            let committed;
            await page.route(cabinetCommandPath, async route => {
                committed = (await (await route.fetch()).json()).data;
                await route.abort('failed');
            }, { times: 1 });
            const lost = page.waitForEvent('requestfailed', request => request.postDataJSON()?.command_type === 'hold');
            await keys.first().click();
            await lost;
            await expect(deal).toBeEnabled();
            expect(committed.status).toBe('accepted');
            expect(committed.snapshot.hand.held_indexes).toEqual([0]);
            expect(committed.state_version).toBe(initial.state_version + 1);
            expect(await keys.first().evaluate(key => key.classList.contains('active'))).toBe(false);

            await page.route(snapshotPath, async route => {
                if (snapshotMode === 'offline') {
                    failedReads++;
                    await route.abort('failed');
                } else if (snapshotMode === 'stale') {
                    staleReads++;
                    // A successful HTTP response below the receipt's version cannot clear the refresh requirement.
                    await route.fulfill({ json: { success: true, data: initial } });
                } else {
                    await route.continue();
                }
            });
            const replayed = commandResponse('hold');
            const firstSocket = socket;
            await firstSocket.close({ code: 1011, reason: 'local reconnect fixture' });
            const replay = await replayed;
            expect((await replay.json()).data.status).toBe('duplicate');
            expect(replay.request().postDataJSON()).toEqual(commands[0]);
            await expect.poll(() => failedReads).toBe(3);
            expect(connections).toBeGreaterThan(1);
            expect(missedUpdates).toBeGreaterThan(0);
            expect(commands).toHaveLength(2);

            const action = scenario.action === 'draw' ? deal : cards.nth(1);
            for (const mode of ['offline', 'stale']) {
                snapshotMode = mode;
                await action.click();
                if (mode === 'stale') await expect.poll(() => staleReads).toBe(1);
                await expect(page.locator('#game-message')).toHaveText('SYNCING CABINET - TRY AGAIN');
                await expect(action).toBeEnabled();
                expect(commands).toHaveLength(2);
                await page.evaluate(() => new Promise(resolve => CabinetClock.delayTicks(4, resolve)));
            }
            expect(failedReads).toBe(4);

            snapshotMode = 'fresh';
            if (scenario.alreadyDrawn) {
                // Finish the draw on the local API while the cabinet is still missing updates.
                const token = await page.evaluate(() => sessionStorage.getItem('lucky5_token'));
                const id = crypto.randomUUID();
                const remoteDraw = await page.request.post('/api/Game/cabinet/command', {
                    headers: { Authorization: `Bearer ${token}` },
                    data: {
                        ...commands[0], command_id: id, idempotency_key: id, command_type: 'draw',
                        expected_state_version: committed.state_version,
                        client_sequence_number: commands[0].client_sequence_number + 1,
                        sent_at_utc: new Date().toISOString(),
                        payload: { round_id: initial.hand.round_id, hold_indexes: [0] }
                    }
                });
                const result = (await remoteDraw.json()).data;
                expect(result.status).toBe('accepted');
                expect(result.action_result.chargedDrawAnte).toBe(100);
                expect(result.state_version).toBe(initial.state_version + 2);
                await action.click();
                await expect(page.getByRole('button', { name: /^Hold card/ })).toHaveCount(0);
                const latest = await readSnapshot();
                expect(latest.state_version).toBe(result.state_version);
                expect(latest.game_state).toBe(result.snapshot.game_state);
                expect(commands).toHaveLength(2);
                expect(navigations).toBe(0);
                expect(errors).toEqual([]);
                return;
            }
            if (scenario.action === 'hold') {
                // The first successful background read restores the mask and permits the next input.
                await socket.close({ code: 1011, reason: 'local reconnect fixture' });
                await expect(cards.first()).toHaveAttribute('aria-pressed', 'true', { timeout: 15000 });
                snapshotMode = 'offline';
            }
            const applied = commandResponse(scenario.action);
            await action.click();
            const response = await applied;
            const result = (await response.json()).data;
            const request = response.request().postDataJSON();
            expect(request.command_id).not.toBe(commands[0].command_id);
            expect(request.payload.round_id).toBe(initial.hand.round_id);
            expect(request.payload.hold_indexes.toSorted()).toEqual(scenario.mask);
            expect(result.status).toBe('accepted');
            expect(result.state_version).toBe(initial.state_version + 2);
            if (scenario.action === 'draw') {
                expect(result.action_result.chargedDrawAnte).toBe(100);
                expect(Number(result.snapshot.credits.machine_credits)).toBe(0);
            } else {
                expect(result.snapshot.hand.held_indexes.toSorted()).toEqual(scenario.mask);
            }
            expect(commands).toHaveLength(3);
            expect(navigations).toBe(0);
            expect(errors).toEqual([]);
        });
    }
});

test.describe('Server auto-hold advice', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated advice fixture');
    test.use({ baseURL: 'http://127.0.0.1:5078' });

    test('initializes advice only on a new deal and draws the acknowledged mask', async ({ page }) => {
        test.slow();
        const fixture = cabinetFixture(page, 1, 65000);
        const { signIn, openMachine, fundMachine, readSnapshot, commandResponse } = fixture;
        const bet = page.locator('#btn-bet');
        const deal = page.locator('#btn-deal');
        const score = page.locator('#btn-take-score');
        const keys = page.locator('.cab-hold');
        const cards = page.locator('#card-area .card-slot');
        const currentMask = () => cards.evaluateAll(slots => slots.filter(slot => slot.classList.contains('held')).map(slot => Number(slot.dataset.slot)));
        const keyMask = () => keys.evaluateAll(buttons => buttons.filter(button => button.classList.contains('active')).map(button => Number(button.dataset.index)));
        const visibleCodes = () => cards.locator('.card-front').evaluateAll(images => images.map(img =>
            (img.dataset.cardCode || new URL(img.src).pathname.split('/').at(-1).replace(/\.png$/, '')).replace(/^T/, '10')));
        const commands = [];
        const pageErrors = [];
        let suppressRealtime = false;
        let socket;
        await page.routeWebSocket(/\/CarrePokerGameHub(?:\?|$)/i, browser => {
            socket = browser;
            const server = browser.connectToServer();
            server.onMessage(message => {
                if (!suppressRealtime || typeof message !== 'string') return browser.send(message);
                const replies = message.split('\x1e').filter(frame => !/"type"\s*:\s*1[,}]/.test(frame)).join('\x1e');
                if (replies) browser.send(replies);
            });
        });
        page.on('pageerror', error => pageErrors.push(error.message));
        page.on('request', request => {
            if (request.method() === 'POST' && request.url().toLowerCase().endsWith('/api/game/cabinet/command')) {
                commands.push(request.postDataJSON());
            }
        });

        await signIn();
        await openMachine(1);
        await fundMachine();
        const scenarios = [
            { name: 'open-ended', cards: ['6H', '7H', '8H', '9D', 'KS'], advice: [0, 1, 2, 3] },
            { name: 'ace-low', cards: ['AC', '2H', '3H', '4S', '9S'], afterDraw: ['AD', 'JS', 'AS', '3S', 'KC'], advice: [0, 1, 2, 3], repeat: true },
            { name: 'made full house', cards: ['JD', 'JC', 'JS', '8C', '8D'], advice: [0, 1, 2, 3, 4] },
            { name: 'unpaid pair', cards: ['4C', '10C', '4D', '7C', '6S'], afterDraw: ['4C', 'QC', '4D', '6D', 'AD'], advice: [0, 2] },
            { name: 'four-flush', cards: ['9S', '6S', '5S', 'KS', '8D'], afterDraw: ['9S', '6S', '5S', 'KS', 'JH'], advice: [0, 1, 2, 3] },
            { name: 'inside straight', cards: ['6D', '7C', '9D', '10C', 'AD'], afterDraw: ['6D', '7C', '9D', '10C', '10S'], advice: [0, 1, 2, 3], loseDeal: true },
            { name: 'duplicate ranks', cards: ['6H', '6C', '7D', '8S', '9D'], afterDraw: ['3C', '6C', '7D', '8S', '9D'], advice: [1, 2, 3, 4] },
            { name: 'no hold and explicit empty advice', cards: ['2C', 'QD', '8H', '5H', '10H'], afterDraw: ['KS', 'JD', 'AD', '2H', '7C'], advice: [] },
            { name: 'advice omitted from DEAL reply', cards: ['4C', '10C', '4D', '7C', '6S'], afterDraw: ['4C', 'QC', '4D', '6D', 'AD'], advice: [0, 2], omitAdvice: true }
        ];
        for (const scenario of scenarios) {
            await test.step(scenario.name, async () => {
                const dealType = scenario.repeat ? 'repeat_deal' : 'deal';
                if (scenario.repeat) {
                    // Recover the idle repeat stake through the normal page entry point.
                    await page.reload();
                } else {
                    const reservation = commandResponse('reserve_stake');
                    await bet.click();
                    expect((await (await reservation).json()).data.status).toBe('accepted');
                }
                await expect(deal).toBeEnabled({ timeout: 15000 });
                const beforeDeal = await readSnapshot();
                const firstCommand = commands.length;
                if (scenario.name === 'open-ended') {
                    await page.evaluate(() => {
                        const original = CabinetStage.dealCards;
                        CabinetStage.dealCards = (hand, complete) => {
                            CabinetStage.dealCards = original;
                            original(hand, () => { window.finishAdviceReveal = complete; });
                        };
                    });
                }
                if (scenario.loseDeal || scenario.omitAdvice) {
                    suppressRealtime = scenario.loseDeal === true;
                    await page.route(cabinetCommandPath, async route => {
                        const response = await route.fetch();
                        if (scenario.loseDeal) {
                            expect((await response.json()).data.status).toBe('accepted');
                            await route.abort('failed');
                        } else {
                            const json = await response.json();
                            delete json.data.snapshot.hand.advised_holds;
                            await route.fulfill({ response, json });
                        }
                    }, { times: 1 });
                }
                const dealt = commandResponse(dealType);
                await deal.click();
                const dealResponse = await dealt;
                const receipt = (await dealResponse.json()).data;
                const initial = receipt.snapshot;
                expect(dealResponse.request().postDataJSON().payload.initialize_advised_holds).toBe(true);
                expect(initial.state_version).toBe(beforeDeal.state_version + 1);
                expect(initial.hand.cards.map(card => card.code)).toEqual(scenario.cards);
                expect(initial.hand.advised_holds).toEqual(scenario.omitAdvice ? undefined : scenario.advice);
                expect(initial.hand.held_indexes).toEqual(scenario.advice);
                if (scenario.loseDeal) {
                    expect(receipt.status).toBe('duplicate');
                    expect(commands[firstCommand + 1]).toEqual(commands[firstCommand]);
                    suppressRealtime = false;
                } else {
                    expect(receipt.status).toBe('accepted');
                }
                if (scenario.name === 'open-ended') {
                    await page.waitForFunction(() => typeof window.finishAdviceReveal === 'function');
                    await expect(deal).toBeDisabled();
                    await expect(keys.first()).toBeDisabled();
                    expect(await currentMask()).toEqual([]);
                    await page.evaluate(() => window.finishAdviceReveal());
                }
                await expect(deal).toBeEnabled({ timeout: 15000 });
                await expect.poll(currentMask).toEqual(scenario.advice);
                expect(await keyMask()).toEqual(scenario.advice);
                const visibleCards = await visibleCodes();
                expect(visibleCards).toEqual(scenario.cards);
                expect(commands.slice(firstCommand).map(command => command.command_type))
                    .toEqual(scenario.loseDeal ? [dealType, dealType] : [dealType]);
                const saved = await readSnapshot();
                expect(saved.hand.advised_holds).toEqual(scenario.advice);
                expect(saved.hand.held_indexes).toEqual(scenario.advice);
                expect(saved.state_version).toBe(initial.state_version);
                if (!scenario.loseDeal) {
                    const message = !scenario.omitAdvice && scenario.advice.length > 0 ? 'AUTO HOLD' : 'PRESS HOLDS TO KEEP CARD';
                    await expect(page.locator('#game-message')).toHaveText(message);
                }
                console.log(JSON.stringify({ case: scenario.name, cards: visibleCards,
                    advice: saved.hand.advised_holds, visible: await currentMask(), acknowledged: saved.hand.held_indexes }));

                let drawMask = scenario.advice;
                if (scenario.name === 'open-ended') {
                    const holdStarted = Promise.withResolvers();
                    const releaseHold = Promise.withResolvers();
                    const holdCount = commands.length;
                    await page.route(cabinetCommandPath, async route => {
                        const response = await route.fetch();
                        holdStarted.resolve();
                        await releaseHold.promise;
                        await route.fulfill({ response });
                    }, { times: 1 });
                    const held = commandResponse('hold');
                    try {
                        await cards.nth(4).click();
                        await holdStarted.promise;
                        await expect(deal).toBeDisabled();
                        await activateCardFace(page, deal, false);
                        expect(commands).toHaveLength(holdCount + 1);
                    } finally {
                        releaseHold.resolve();
                    }
                    drawMask = [0, 1, 2, 3, 4];
                    expect((await (await held).json()).data.snapshot.hand.held_indexes).toEqual(drawMask);
                    await expect.poll(currentMask).toEqual(drawMask);
                    expect(await keyMask()).toEqual(drawMask);
                }
                if (scenario.name === 'ace-low') {
                    suppressRealtime = true;
                    await page.route(cabinetCommandPath, async route => {
                        const response = await route.fetch();
                        expect((await response.json()).data.snapshot.hand.held_indexes).toEqual([]);
                        await route.abort('failed');
                    }, { times: 1 });
                    const replyLost = page.waitForEvent('requestfailed', request => request.postDataJSON()?.command_type === 'hold');
                    await page.locator('#btn-cancel').click();
                    await replyLost;
                    const clear = commands.at(-1);
                    const oldSocket = socket;
                    const replayed = commandResponse('hold');
                    await page.reload();
                    const replay = await replayed;
                    expect(replay.request().postDataJSON()).toEqual(clear);
                    expect((await replay.json()).data.status).toBe('duplicate');
                    await expect(deal).toBeEnabled({ timeout: 15000 });
                    expect(await currentMask()).toEqual([]);
                    await expect.poll(() => socket !== oldSocket).toBe(true);
                    await expect.poll(() => page.evaluate(() => isHubConnected() && machineJoined)).toBe(true);
                    const reconnected = page.waitForResponse(response => response.request().method() === 'GET'
                        && new URL(response.url()).pathname.toLowerCase() === '/api/game/machine/1/cabinet-snapshot');
                    await socket.close({ code: 1011, reason: 'local advice fixture reconnect' });
                    expect((await reconnected).ok()).toBe(true);
                    socket.send(JSON.stringify({ type: 1, target: 'MachineStateUpdated', arguments: [initial] }) + '\x1e');
                    await page.evaluate(() => new Promise(resolve => CabinetClock.delayTicks(4, resolve)));
                    const current = await readSnapshot();
                    expect(current.hand.advised_holds).toEqual(scenario.advice);
                    expect(current.hand.held_indexes).toEqual([]);
                    expect(current.state_version).toBe(initial.state_version + 1);
                    expect(await currentMask()).toEqual([]);
                    expect(await keyMask()).toEqual([]);
                    suppressRealtime = false;
                    drawMask = [];
                }

                const beforeDraw = await readSnapshot();
                await page.evaluate(() => {
                    const original = CabinetStage.drawCards;
                    CabinetStage.drawCards = (hand, held, complete) => {
                        CabinetStage.drawCards = original;
                        original(hand, held, () => { window.finishAdviceDraw = complete; });
                    };
                });
                const drawn = commandResponse('draw');
                await deal.click();
                const draw = await drawn;
                const result = (await draw.json()).data;
                expect(draw.request().postDataJSON().payload).toEqual({ round_id: initial.hand.round_id, hold_indexes: drawMask });
                expect(result.status).toBe('accepted');
                expect(result.state_version).toBe(beforeDraw.state_version + 1);
                const expectedCards = scenario.afterDraw ?? scenario.cards;
                expect(result.action_result.cards.map(card => card.code)).toEqual(expectedCards);
                await page.waitForFunction(() => typeof window.finishAdviceDraw === 'function');
                expect(await visibleCodes()).toEqual(expectedCards);
                await page.evaluate(() => {
                    window.finishAdviceDraw();
                    delete window.finishAdviceDraw;
                });
                console.log(JSON.stringify({ case: scenario.name, drawMask, resultCards: expectedCards, version: result.state_version }));
                if (result.action_result.winAmount > 0) {
                    const collected = commandResponse('take_score');
                    await score.click();
                    expect((await (await collected).json()).data.status).toBe('accepted');
                }
                await expect.poll(async () => (await readSnapshot()).game_state).toBe('idle');
                await expect(bet).toBeEnabled({ timeout: 15000 });
            });
        }
        expect(pageErrors).toEqual([]);
    });
});

test.describe('DEAL presentation', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated advice fixture');
    test.use({ baseURL: 'http://127.0.0.1:5078' });

    test('leaving during a deal reveal releases only the outgoing cabinet lock', async ({ page }) => {
        const { signIn, openMachine, fundMachine, readSnapshot, commandResponse } = cabinetFixture(page, 2, 650);
        const bet = page.locator('#btn-bet');
        const deal = page.locator('#btn-deal');
        const hold = page.locator('.cab-hold').first();
        const errors = [];
        page.on('pageerror', error => errors.push(error.message));
        await signIn();
        await openMachine(2);
        await fundMachine();
        await page.evaluate(() => {
            const original = CabinetStage.dealCards;
            window.dealRevealCallbacks = [];
            CabinetStage.dealCards = (cards, complete) => original(cards, complete
                ? () => window.dealRevealCallbacks.push(complete) : undefined);
        });
        const startDeal = async () => {
            await bet.click();
            const received = commandResponse('deal');
            await deal.click();
            const result = (await (await received).json()).data;
            expect(result.status).toBe('accepted');
            return result.snapshot;
        };
        const revealState = () => page.evaluate(() => ({
            locked: CabinetState.get().presentation.locked,
            activeAnimations: _stageAnimations,
            buttonDisabled: document.querySelector('#btn-bet').disabled
        }));
        const outgoing = await startDeal();
        await page.waitForFunction(() => window.dealRevealCallbacks.length === 1);
        await expect(hold).toBeDisabled();
        expect(await revealState()).toEqual({ locked: true, activeAnimations: 1, buttonDisabled: true });
        await page.locator('#btn-menu').click();
        await page.locator('#game-back-lobby').click();
        await page.locator('#admin-modal-btn-confirm').click();
        await expect(page.locator('#lobby-screen.active')).toBeVisible();
        await openMachine(3);
        expect(await revealState()).toMatchObject({ locked: false, activeAnimations: 0 });
        expect((await readSnapshot(3)).game_state).toBe('idle');
        await fundMachine(3, 10_000);
        const incoming = await startDeal();
        await page.waitForFunction(() => window.dealRevealCallbacks.length === 2);
        await page.evaluate(() => window.dealRevealCallbacks[0]());
        expect(await revealState()).toEqual({ locked: true, activeAnimations: 1, buttonDisabled: true });
        await expect(hold).toBeDisabled();
        await expect(deal).toBeDisabled();
        expect(incoming.hand.round_id).not.toBe(outgoing.hand.round_id);
        expect((await readSnapshot(3)).hand).toEqual(incoming.hand);
        await page.evaluate(() => window.dealRevealCallbacks[1]());
        await expect(hold).toBeEnabled();
        await expect(deal).toBeEnabled();
        expect(await revealState()).toMatchObject({ locked: false, activeAnimations: 0 });
        expect(errors).toEqual([]);
    });
});

test.describe('Consumed reservation replay', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated advice fixture');
    test.use({ baseURL: 'http://127.0.0.1:5079' });

    test('a cabinet opt-in cannot initialize a reservation consumed by legacy DEAL', async ({ page }) => {
        const { signIn, openMachine, fundMachine, readSnapshot, commandResponse } = cabinetFixture(page, 1, 5_000);
        await signIn();
        await openMachine(1);
        await fundMachine();
        const reserved = commandResponse('reserve_stake');
        await page.locator('#btn-bet').click();
        const before = (await (await reserved).json()).data.snapshot;
        const legacyPayload = { machineId: 1, betAmount: Number(before.credits.reserved_stake), reservationId: before.credits.reservation_id };
        const post = (path, body) => page.evaluate(async ({ path, body }) => {
            const response = await fetch(path, { method: 'POST', headers: {
                Authorization: 'Bearer ' + sessionStorage.getItem('lucky5_token'), 'Content-Type': 'application/json'
            }, body: JSON.stringify(body) });
            return { httpStatus: response.status, data: (await response.json()).data };
        }, { path, body });
        const legacy = await post('/api/Game/deal', legacyPayload);
        expect(legacy.httpStatus).toBe(200);
        const original = await readSnapshot();
        expect(original.hand.round_id).toBe(legacy.data.roundId);
        expect(original.hand.advised_holds).toEqual([0, 1, 2, 3]);
        expect(original.hand.held_indexes).toEqual([]);
        await page.reload();
        const held = commandResponse('hold');
        await page.locator('.cab-hold[data-index="4"]').click();
        const edited = (await (await held).json()).data.snapshot;
        expect(edited.hand.held_indexes).toEqual([4]);
        expect(edited.state_version).toBe(original.state_version + 1);
        const changed = await post('/api/Game/cabinet/command', {
            message_type: 'cabinet_command', schema_version: 'cabinet.v1',
            command_id: crypto.randomUUID(), idempotency_key: crypto.randomUUID(),
            command_type: 'deal', machine_id: 1, session_id: edited.session.session_id,
            expected_state_version: edited.state_version, client_sequence_number: edited.sequence_number + 1,
            sent_at_utc: new Date().toISOString(),
            payload: { bet_amount: legacyPayload.betAmount, reservation_id: legacyPayload.reservationId, initialize_advised_holds: true }
        });
        const restored = await readSnapshot();
        console.log(JSON.stringify({ legacyRetry: changed.data.status, versionBeforeRetry: edited.state_version,
            versionAfterRetry: restored.state_version, held: restored.hand.held_indexes, advice: restored.hand.advised_holds }));
        expect(changed.httpStatus).toBe(400);
        expect(changed.data).toMatchObject({ accepted: false, status: 'rejected', error: {
            code: 'COMMAND_REJECTED', message: expect.stringContaining('Reservation already dealt')
        } });
        expect(changed.data.action_result).toBeUndefined();
        expect(changed.data.snapshot.hand).toEqual(edited.hand);
        expect(restored.hand).toEqual(edited.hand);
        expect(restored.credits).toEqual(edited.credits);
        expect(restored.state_version).toBe(edited.state_version);
        const legacyRetry = await post('/api/Game/deal', legacyPayload);
        expect(legacyRetry).toEqual(legacy);
        expect((await readSnapshot()).hand).toEqual(edited.hand);
        const wagerCount = await page.evaluate(async () => {
            const history = await fetch('/api/Auth/MemberHistory', {
                headers: { Authorization: 'Bearer ' + sessionStorage.getItem('lucky5_token') }
            });
            return (await history.json()).data;
        });
        expect(wagerCount.filter(entry => entry.type === 'Bet' && entry.reference === legacy.data.roundId.replaceAll('-', ''))).toHaveLength(1);
    });
});

test.describe('TAKE HALF on each double-up step', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated odd-award fixture');
    test.use({ baseURL: 'http://127.0.0.1:5080' });

    test('shares the opening split, reopens on a win, and recovers a lost second split', async ({ page }) => {
        const { signIn, openMachine, readSnapshot, commandResponse, awardEntries } = cabinetFixture(page, 1);
        const half = page.locator('#btn-take-half');
        const score = page.locator('#btn-take-score');
        const big = page.locator('#btn-big');
        const cabinetCredits = page.locator('#credits span');
        const win = page.locator('#win-indicator');
        const errors = [];
        const halfRequests = [];
        page.on('pageerror', error => errors.push(error.message));
        page.on('request', request => {
            if (request.method() !== 'POST' || !request.url().toLowerCase().endsWith('/api/game/cabinet/command')) return;
            const command = request.postDataJSON();
            if (command.command_type === 'take_half') halfRequests.push(command);
        });
        // Confirm the controls refresh from the HTTP receipt alone.
        await page.routeWebSocket(/\/CarrePokerGameHub(?:\?|$)/i, browser => {
            const server = browser.connectToServer();
            server.onMessage(message => {
                if (typeof message !== 'string') return browser.send(message);
                const replies = message.split('\x1e').filter(frame => !/"type"\s*:\s*1[,}]/.test(frame)).join('\x1e');
                if (replies) browser.send(replies);
            });
        });
        await signIn();
        await openMachine(1);
        await expect(win).toHaveText('WIN 101');
        await expect(half).toBeEnabled();
        const initial = await readSnapshot();
        expect(initial.game_state).toBe('win');
        expect(initial.credits.pending_win_amount).toBe('101');
        expect(initial.double_up.current_round_index).toBe(0);
        const round = initial.hand.round_id;

        const started = commandResponse('double_up_start');
        const firstReceipt = commandResponse('take_half');
        await half.click();
        const first = (await (await firstReceipt).json()).data;
        expect(first.status).toBe('accepted');
        expect(first.action_result.currentAmount).toBe(51);
        expect(first.snapshot.credits.machine_credits).toBe('50');
        expect(halfRequests[0].payload).toEqual({ round_id: round, expected_round_index: 0 });
        await expect(cabinetCredits).toHaveText('50');
        await expect(win).toHaveText('WIN 51');
        await expect(half).toBeDisabled();
        await expect(score).toBeEnabled();
        expect(await page.evaluate(() => gameState)).toBe('win');
        const board = (await (await started).json()).data.snapshot;
        expect(board.game_state).toBe('double_up');
        expect(board.double_up.current_round_index).toBe(0);
        expect(board.credits.pending_win_amount).toBe('51');
        await expect(big).toBeEnabled();

        const switched = commandResponse('double_up_switch');
        await page.getByRole('button', { name: 'SWITCH', exact: true }).click();
        const switchReceipt = (await (await switched).json()).data;
        expect(switchReceipt.action_result.status).toBe('Switched');
        expect(switchReceipt.snapshot.double_up.current_round_index).toBe(0);
        expect(switchReceipt.snapshot.credits.pending_win_amount).toBe('51');
        await page.reload();
        await expect(big).toBeEnabled();
        await expect(half).toBeDisabled();

        const guessed = commandResponse('double_up_guess');
        await big.click();
        const guess = (await (await guessed).json()).data;
        console.log(JSON.stringify({ dealer: switchReceipt.action_result.dealerCard.code,
            challenger: guess.action_result.challengerCard.code, result: guess.action_result.status }));
        expect(guess.action_result.status).toBe('Win');
        expect(switchReceipt.action_result.dealerCard.code).toBe('4H');
        // The live bucket steering may choose a different near-miss winner
        // than the raw shuffled deck would have produced.
        expect(guess.action_result.challengerCard.code).toMatch(/^[5-9TJQKA][CDHS]$/);
        expect(guess.snapshot.double_up.current_round_index).toBe(1);
        expect(guess.snapshot.credits.pending_win_amount).toBe('102');
        await expect(half).toBeDisabled();
        await expect(half).toBeEnabled();
        await expect(win).toHaveText('WIN 102');

        const dropped = Promise.withResolvers();
        await page.route(cabinetCommandPath, async route => {
            if (route.request().postDataJSON().command_type !== 'take_half') return route.continue();
            const response = await route.fetch();
            dropped.resolve((await response.json()).data);
            await route.abort('failed');
        }, { times: 1 });
        const replayed = commandResponse('take_half');
        await half.click();
        const second = await dropped.promise;
        expect(second.status).toBe('accepted');
        expect(second.snapshot.credits.machine_credits).toBe('101');
        expect(second.snapshot.credits.pending_win_amount).toBe('51');
        const replay = (await (await replayed).json()).data;
        expect(replay.status).toBe('duplicate');
        expect(replay.snapshot).toEqual(second.snapshot);
        expect(halfRequests).toHaveLength(3);
        expect(halfRequests[1].payload).toEqual({ round_id: round, expected_round_index: 1 });
        expect(halfRequests[2]).toEqual(halfRequests[1]);
        await expect(half).toBeDisabled();
        await expect(score).toBeEnabled();
        await expect(cabinetCredits).toHaveText('101');
        await expect(win).toHaveText('WIN 51');
        const collected = commandResponse('take_score');
        await score.click();
        expect((await (await collected).json()).data.status).toBe('accepted');
        await expect(cabinetCredits).toHaveText('152');
        const settled = await readSnapshot();
        expect(settled.credits.pending_win_amount).toBe('0');
        expect(settled.credits.machine_credits).toBe('152');
        expect(await awardEntries(round)).toHaveLength(1);
        expect(errors).toEqual([]);
    });

    test('replays a lost guess reply and reconciles TAKE HALF from a current snapshot', async ({ page }) => {
        const fixture = cabinetFixture(page, 2);
        const half = page.locator('#btn-take-half');
        const score = page.locator('#btn-take-score');
        const big = page.locator('#btn-big');
        const credits = page.locator('#credits span');
        const win = page.locator('#win-indicator');
        const errors = [];
        page.on('pageerror', error => errors.push(error.message));
        await page.routeWebSocket(/\/CarrePokerGameHub(?:\?|$)/i, browser => {
            const server = browser.connectToServer();
            server.onMessage(message => {
                if (typeof message !== 'string') return browser.send(message);
                const replies = message.split('\x1e').filter(frame => !/"type"\s*:\s*1[,}]/.test(frame)).join('\x1e');
                if (replies) browser.send(replies);
            });
        });
        await fixture.signIn();
        await fixture.openMachine(2);
        await expect(win).toHaveText('WIN 101');
        const round = (await fixture.readSnapshot()).hand.round_id;
        const token = await page.evaluate(() => sessionStorage.getItem('lucky5_token'));
        const started = fixture.commandResponse('double_up_start');
        await half.click();
        await started;
        const switched = fixture.commandResponse('double_up_switch');
        await page.getByRole('button', { name: 'SWITCH', exact: true }).click();
        await switched;
        await expect(big).toBeEnabled();

        const readStarted = Promise.withResolvers();
        const releaseRead = Promise.withResolvers();
        const committed = Promise.withResolvers();
        await page.route('**/api/Game/machine/2/cabinet-snapshot', async route => {
            const response = await route.fetch();
            readStarted.resolve((await response.json()).data);
            await releaseRead.promise;
            await route.fulfill({ response });
        }, { times: 1 });
        await page.route(cabinetCommandPath, async route => {
            const command = route.request().postDataJSON();
            expect(command.command_type).toBe('double_up_guess');
            const original = (await (await route.fetch()).json()).data;
            expect(original.status).toBe('accepted');
            expect(original.state_version).toBe(command.expected_state_version + 1);
            expect(original.snapshot.credits.pending_win_amount).toBe('102');

            // Another authorized client spends the fresh step before the cabinet retries its guess.
            const split = await page.request.post('/api/Game/double-up/take-half', {
                headers: { Authorization: 'Bearer ' + token }, data: { roundId: round, expectedRoundIndex: 1 }
            });
            expect(split.ok()).toBe(true);
            expect((await split.json()).data.currentAmount).toBe(51);
            committed.resolve({ command, original });
            await route.abort('failed');
        }, { times: 1 });

        const dropped = page.waitForEvent('requestfailed', request => request.postDataJSON()?.command_type === 'double_up_guess');
        const retried = fixture.commandResponse('double_up_guess');
        try {
            await big.click();
            const { command, original } = await committed.promise;
            expect((await dropped).postDataJSON()).toEqual(command);
            const retry = await retried;
            expect(retry.request().postDataJSON()).toEqual(command);
            const replay = (await retry.json()).data;
            expect(replay.status).toBe('duplicate');
            expect(replay.snapshot).toEqual(original.snapshot);
            expect(replay.snapshot.buttons.find(button => button.id === 'take_half').enabled).toBe(true);
            const fresh = await readStarted.promise;
            expect(fresh.state_version).toBe(original.state_version + 1);
            expect(fresh.double_up.current_round_index).toBe(1);
            expect(fresh.buttons.find(button => button.id === 'take_half').enabled).toBe(false);
            expect(fresh.credits.machine_credits).toBe('101');
            expect(fresh.credits.pending_win_amount).toBe('51');
            await expect(half).toBeDisabled();
            await expect(score).toBeDisabled();
            await expect(credits).toHaveText('50');
        } finally {
            releaseRead.resolve();
        }
        await expect(score).toBeEnabled();
        await expect(half).toBeDisabled();
        await expect(credits).toHaveText('101');
        await expect(win).toHaveText('WIN 51');
        const collected = fixture.commandResponse('take_score');
        await score.click();
        expect((await (await collected).json()).data.snapshot.credits.pending_win_amount).toBe('0');
        await expect(credits).toHaveText('152');
        const history = await page.request.get('/api/Auth/MemberHistory', { headers: { Authorization: 'Bearer ' + token } });
        const halves = (await history.json()).data.filter(entry => entry.type === 'TakeHalf' && entry.reference === round.replaceAll('-', ''));
        expect(halves.map(entry => Number(entry.amount)).sort((a, b) => a - b)).toEqual([50, 51]);
        expect(await fixture.awardEntries(round)).toHaveLength(1);
        expect(errors).toEqual([]);
    });
});

test.describe('Milestone 1 synchronization and state reliability', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated sync browser fixture');
    test.use({ baseURL: 'http://127.0.0.1:5081' });

    test('reconciles two conflicting tabs across stale BET, DEAL, HOLD, and DRAW without duplicate debit', async ({ browser }) => {
        test.setTimeout(90000);
        const contextA = await browser.newContext({ viewport: { width: 1280, height: 900 } });
        const contextB = await browser.newContext({ viewport: { width: 1280, height: 900 } });
        // Prevent external Google Fonts requests from stalling local E2E runs.
        await contextA.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
        await contextB.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
        const pageA = await contextA.newPage();
        const pageB = await contextB.newPage();
        const errors = [];
        pageA.on('pageerror', error => errors.push(`A:${error.message}`));
        pageB.on('pageerror', error => errors.push(`B:${error.message}`));

        try {
            // Suppress SignalR push on Tab B so Tab B deliberately holds a stale state version.
            await pageB.routeWebSocket(/\/CarrePokerGameHub(?:\?|$)/i, ws => {
                const server = ws.connectToServer();
                server.onMessage(message => {
                    if (typeof message !== 'string') return ws.send(message);
                    const replies = message.split('\x1e').filter(frame => !/"type"\s*:\s*1[,}]/.test(frame)).join('\x1e');
                    if (replies) ws.send(replies);
                });
            });

            const fxA = cabinetFixture(pageA, 1, 20000);
            const fxB = cabinetFixture(pageB, 1, 20000);

            await fxA.signIn();
            await fxA.openMachine(1);
            await fxA.fundMachine(1, 20000);

            // Open Tab B directly onto the same machine with the same authenticated user token.
            const token = await pageA.evaluate(() => sessionStorage.getItem('lucky5_token'));
            await pageB.goto('/');
            await pageB.evaluate(t => {
                sessionStorage.setItem('lucky5_token', t);
                sessionStorage.setItem('lucky5_username', 'tester');
                sessionStorage.setItem('lucky5_role', 'player');
                sessionStorage.setItem('lucky5_machineId', '1');
            }, token);
            await pageB.reload();
            await expect(pageB.locator('#game-screen.active')).toBeVisible();
            await expect(pageB.locator('#credits span')).toHaveText('20,000');

            // Tab A reserves BET and deals a hand -> state_version advances.
            const betA = fxA.commandResponse('reserve_stake');
            await pageA.locator('#btn-bet').click();
            const betAReq = (await betA).request().postDataJSON();
            expect(betAReq.cabinet_id).toBe(1);
            expect(betAReq.session_id).toBeTruthy();
            expect(betAReq.idempotency_key).toBeTruthy();
            expect(typeof betAReq.expected_state_version).toBe('number');
            expect(betAReq.round_id).toBeUndefined();

            const dealA = fxA.commandResponse('deal');
            await expect(pageA.locator('#btn-deal')).toBeEnabled();
            await pageA.locator('#btn-deal').click();
            const dealAData = (await (await dealA).json()).data;
            expect(dealAData.status).toBe('accepted');
            const activeRoundId = dealAData.snapshot.hand.round_id;
            expect(activeRoundId).toBeTruthy();

            // 1. Stale BET from Tab B -> HTTP 409 stale_state + authoritative snapshot; Tab B converges to active dealt hand!
            const staleBetRes = fxB.commandResponse('reserve_stake');
            await pageB.locator('#btn-bet').click();
            const staleBet = await staleBetRes;
            expect(staleBet.status()).toBe(409);
            const stalePayload = (await staleBet.json()).data;
            expect(stalePayload.accepted).toBe(false);
            expect(stalePayload.status).toBe('stale_state');
            expect(stalePayload.snapshot.hand.round_id).toBe(activeRoundId);

            // Confirm Tab B did not stay stuck in idle: it rendered the 5 dealt cards and enabled HOLD buttons.
            await expect(pageB.locator('#credits span')).toHaveText('17,500');
            await expect(pageB.locator('.cab-hold[data-index="0"]')).toBeEnabled();
            await expect(pageB.locator('#btn-deal')).toBeEnabled();

            // 2. Tab A changes holds -> state_version advances; Tab B sends stale HOLD -> 409 + snapshot convergence.
            await expect(pageA.locator('.cab-hold[data-index="0"]')).toBeEnabled({ timeout: 10000 });
            const holdA = fxA.commandResponse('hold');
            await pageA.locator('.cab-hold[data-index="0"]').click();
            const holdAReq = (await holdA).request().postDataJSON();
            expect(holdAReq.round_id).toBe(activeRoundId);
            expect(holdAReq.cabinet_id).toBe(1);

            const staleHoldRes = fxB.commandResponse('hold');
            await pageB.locator('.cab-hold[data-index="1"]').click();
            const staleHold = await staleHoldRes;
            expect(staleHold.status()).toBe(409);
            const staleHoldData = (await staleHold.json()).data;
            expect(staleHoldData.status).toBe('stale_state');
            expect(staleHoldData.snapshot.hand.round_id).toBe(activeRoundId);

            // 3. Tab A completes DRAW -> round finishes; Tab B sends stale DRAW -> 409 + converges cleanly (never wedged in 'drawing'!).
            await expect(pageA.locator('#btn-deal')).toBeEnabled({ timeout: 10000 });
            const drawA = fxA.commandResponse('draw');
            await pageA.locator('#btn-deal').click();
            const drawAData = (await (await drawA).json()).data;
            expect(drawAData.status).toBe('accepted');
            const authoritativeAfterDraw = await fxA.readSnapshot(1);

            // Tab B still thinks it is in 'hold' and clicks DEAL/DRAW -> must receive 409 stale_state and exit 'drawing' cleanly!
            await expect(pageB.locator('#btn-deal')).toBeEnabled({ timeout: 10000 });
            const staleDrawRes = fxB.commandResponse('draw');
            await pageB.locator('#btn-deal').click();
            const staleDraw = await staleDrawRes;
            expect(staleDraw.status()).toBe(409);
            const staleDrawData = (await staleDraw.json()).data;
            expect(staleDrawData.status).toBe('stale_state');
            expect(staleDrawData.snapshot).toBeTruthy();

            // Verify Tab B converged out of 'drawing', matches server credits, and zero duplicate debit occurred.
            const authoritative = await fxA.readSnapshot(1);
            expect(authoritative.credits.machine_credits).toBe(authoritativeAfterDraw.credits.machine_credits);
            await expect(pageB.locator('#credits span')).toHaveText(Number(authoritative.credits.machine_credits).toLocaleString());
            expect(await pageB.evaluate(() => window.CabinetState.get().machine.gameState)).not.toBe('drawing');
            expect(errors).toEqual([]);
        } finally {
            await contextA.close();
            await contextB.close();
        }
    });

    test('shows bounded retry state with visible manual RETRY button, reconciles on wake, and recovers on click', async ({ page }) => {
        test.setTimeout(60000);
        await page.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
        const fx = cabinetFixture(page, 2, 10000);
        const errors = [];
        page.on('pageerror', error => errors.push(error.message));

        await fx.signIn();
        await fx.openMachine(2);
        await fx.fundMachine(2, 10000);

        // Simulate offline: verify explicit offline state, visible RETRY button, and no permanent spinner.
        await page.evaluate(() => {
            window.dispatchEvent(new Event('offline'));
        });
        const banner = page.locator('#network-error-banner');
        const retryBtn = page.locator('#sync-retry-btn');
        await expect(banner).toBeVisible();
        await expect(banner).toHaveAttribute('data-sync-state', 'offline');
        await expect(retryBtn).toBeVisible();
        await expect(page.locator('#network-error-banner .sync-spinner')).toBeHidden();

        // Block snapshot endpoint so automatic online reconcile fails and enters retrying with visible RETRY.
        let failSnapshot = true;
        await page.route('**/api/Game/machine/2/cabinet-snapshot', async route => {
            if (failSnapshot) {
                await route.abort('failed');
                return;
            }
            await route.continue();
        });
        await page.evaluate(() => {
            window.dispatchEvent(new Event('online'));
        });
        await expect(banner).toBeVisible();
        await expect(banner).toHaveAttribute('data-sync-state', /retrying|offline/);
        await expect(retryBtn).toBeVisible();

        // Restore network and click the visible manual RETRY button -> authoritative snapshot reconciles cleanly.
        failSnapshot = false;
        const snapshotRecovered = page.waitForResponse(response =>
            response.request().method() === 'GET'
            && response.url().includes('/api/Game/machine/2/cabinet-snapshot')
            && response.status() === 200);
        await retryBtn.click();
        await snapshotRecovered;
        await expect(banner).toBeHidden();
        expect(await page.evaluate(() => window.CabinetSyncState.getState().state)).toBe('ready');

        // Simulate tab sleep -> wake (visibilitychange) and verify authoritative snapshot reconciliation runs.
        const wakeSnapshot = page.waitForResponse(response =>
            response.request().method() === 'GET'
            && response.url().includes('/api/Game/machine/2/cabinet-snapshot')
            && response.status() === 200);
        await page.evaluate(() => {
            Object.defineProperty(document, 'visibilityState', { value: 'hidden', configurable: true });
            document.dispatchEvent(new Event('visibilitychange'));
        });
        await page.waitForTimeout(1100);
        await page.evaluate(() => {
            Object.defineProperty(document, 'visibilityState', { value: 'visible', configurable: true });
            document.dispatchEvent(new Event('visibilitychange'));
        });
        await wakeSnapshot;
        await expect(banner).toBeHidden();
        expect(await page.evaluate(() => window.CabinetSyncState.getState().state)).toBe('ready');
        expect(errors).toEqual([]);
    });
});

test.describe('Milestone 2 card graphics, caching and deal performance', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated card cache browser fixture');
    test.use({ baseURL: 'http://127.0.0.1:5082' });

    test('preloads all 52 card faces on cold load, serves zero card fetches on warm reload and fast repeat deal, and keeps card dimensions stable', async ({ browser }) => {
        test.setTimeout(90000);
        const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
        await context.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
        const page = await context.newPage();
        const errors = [];
        const cardRequests = [];
        page.on('pageerror', err => errors.push(err.message));
        page.on('request', req => {
            if (/\/cards\/[^/]+\.png/i.test(req.url())) cardRequests.push(req.url());
        });

        try {
            const fx = cabinetFixture(page, 1, 20000);
            await fx.signIn();
            await page.waitForFunction(() => window.CabinetImageCache?.getProgress?.().ready === true, null, { timeout: 20000 });
            const coldProgress = await page.evaluate(() => window.CabinetImageCache.getProgress());
            expect(coldProgress.total).toBe(53);
            expect(coldProgress.loaded).toBe(53);
            expect(coldProgress.failed).toBe(0);
            expect(cardRequests.length).toBeGreaterThanOrEqual(53);
            expect(cardRequests.every(u => u.includes('v='))).toBe(true);

            // Enter machine, fund, BET, DEAL -> zero card PNG fetches during visible deal!
            await fx.openMachine(1);
            await fx.fundMachine(1, 20000);
            const countBeforeDeal = cardRequests.length;
            const betDone = fx.commandResponse('reserve_stake');
            await page.locator('#btn-bet').click();
            await betDone;
            const dealDone = fx.commandResponse('deal');
            await expect(page.locator('#btn-deal')).toBeEnabled();
            await page.locator('#btn-deal').click();
            await dealDone;
            await expect(page.locator('#btn-deal')).toBeEnabled({ timeout: 15000 });
            expect(cardRequests.length).toBe(countBeforeDeal);

            // Verify all 5 dealt cards are loaded, non-blank, using cached blob: URLs, and uniform dimensions.
            const cardMetrics = await page.evaluate(() => Array.from(document.querySelectorAll('#card-area .card-slot img.card-front')).map(img => {
                const rect = img.getBoundingClientRect();
                return {
                    src: img.currentSrc || img.src,
                    complete: img.complete,
                    naturalWidth: img.naturalWidth,
                    width: Math.round(rect.width),
                    height: Math.round(rect.height)
                };
            }));
            expect(cardMetrics).toHaveLength(5);
            for (const m of cardMetrics) {
                expect(m.complete).toBe(true);
                expect(m.naturalWidth).toBeGreaterThan(0);
                expect(m.src.startsWith('blob:')).toBe(true);
                expect(Math.abs(m.width - cardMetrics[0].width)).toBeLessThanOrEqual(2);
                expect(Math.abs(m.height - cardMetrics[0].height)).toBeLessThanOrEqual(2);
            }

            // Complete DRAW (losing hand on machine 1), then exercise fast repeat DEAL with zero card fetches.
            await fx.setHolds([]);
            const drawDone = fx.commandResponse('draw');
            await page.locator('#btn-deal').click();
            await drawDone;
            await expect(page.locator('#btn-deal')).toBeEnabled({ timeout: 15000 });
            const repeatDone = fx.commandResponse('repeat_deal');
            await page.locator('#btn-deal').click();
            await repeatDone;
            await expect(page.locator('#btn-deal')).toBeEnabled({ timeout: 15000 });
            expect(cardRequests.length).toBe(countBeforeDeal);

            // Warm reload in same context -> CacheStorage serves all 53 cards with 0 network PNG fetches!
            const countBeforeReload = cardRequests.length;
            await page.reload();
            await page.waitForFunction(() => window.CabinetImageCache?.getProgress?.().ready === true, null, { timeout: 20000 });
            const warmProgress = await page.evaluate(() => window.CabinetImageCache.getProgress());
            expect(warmProgress.loaded).toBe(53);
            expect(warmProgress.failed).toBe(0);
            expect(cardRequests.length).toBe(countBeforeReload);
            expect(errors).toEqual([]);
        } finally {
            await context.close();
        }
    });

    test('renders safe SVG fallback under broken card network and deals cleanly with disabled Cache API, reduced motion, and mobile viewport', async ({ browser }) => {
        test.setTimeout(90000);
        const context = await browser.newContext({ ...touchProfile, reducedMotion: 'reduce' });
        await context.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
        const page = await context.newPage();
        const errors = [];
        page.on('pageerror', err => errors.push(err.message));

        // Disable browser Cache API before page scripts execute and abort card PNG fetches to exercise fallback + no deal deadlock.
        await page.addInitScript(() => {
            Object.defineProperty(window, 'caches', { value: undefined, configurable: true });
        });
        await page.route(/\/cards\/[^/]+\.png/i, route => route.abort('failed'));

        try {
            const fx = cabinetFixture(page, 2, 10000);
            await fx.signIn();
            await fx.openMachine(2);
            await fx.fundMachine(2, 10000);

            const betDone = fx.commandResponse('reserve_stake');
            await page.locator('#btn-bet').click();
            await betDone;
            const dealDone = fx.commandResponse('deal');
            await expect(page.locator('#btn-deal')).toBeEnabled();
            await page.locator('#btn-deal').click();
            await dealDone;
            await expect(page.locator('#btn-deal')).toBeEnabled({ timeout: 15000 });

            // Every dealt card must render the inline SVG fallback with non-zero dimensions (zero blank cards, zero deadlock).
            const fallbackCards = await page.evaluate(() => Array.from(document.querySelectorAll('#card-area .card-slot img.card-front')).map(img => ({
                src: img.currentSrc || img.src,
                complete: img.complete,
                naturalWidth: img.naturalWidth,
                rectWidth: Math.round(img.getBoundingClientRect().width),
                rectHeight: Math.round(img.getBoundingClientRect().height)
            })));
            expect(fallbackCards).toHaveLength(5);
            for (const c of fallbackCards) {
                expect(c.src.startsWith('data:image/svg+xml')).toBe(true);
                expect(c.complete).toBe(true);
                expect(c.naturalWidth).toBeGreaterThan(0);
                expect(c.rectWidth).toBeGreaterThan(20);
                expect(c.rectHeight).toBeGreaterThan(30);
            }
            expect(errors).toEqual([]);
        } finally {
            await context.close();
        }
    });
});

test.describe('Milestone 6 admin, role separation, round inspector, QA actions and agent tools', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated Milestone 6 admin browser fixture');
    test.use({ baseURL: 'http://127.0.0.1:5085' });

    test('supports admin overview, recorded-fact replay, confirmed QA actions, redacted audit export, auditor read-only enforcement, and agent registry controls', async ({ browser }) => {
        test.setTimeout(150000);
        const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
        await context.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
        const page = await context.newPage();
        const errors = [];
        page.on('pageerror', error => errors.push(error.message));
        let auditorContext;

        try {
            const fx = cabinetFixture(page, 1, 10000);
            await fx.signIn('admin', 'admin123');
            await fx.openMachine(1);
            await fx.fundMachine(1, 10000);
            await page.locator('#btn-bet').click();
            await expect(page.locator('#btn-deal')).toBeEnabled({ timeout: 15000 });
            await page.locator('#btn-deal').click();
            await expect(page.locator('#btn-deal')).toBeEnabled({ timeout: 15000 });
            await page.locator('#btn-deal').click();
            await expect.poll(async () => page.evaluate(() => {
                const bet = document.getElementById('btn-bet');
                const take = document.getElementById('btn-take-score');
                return Boolean((bet && !bet.disabled) || (take && !take.disabled));
            }), { timeout: 20000 }).toBe(true);
            if (await page.locator('#btn-take-score').isEnabled()) {
                const takeDone = fx.commandResponse('take_score');
                await page.locator('#btn-take-score').click();
                await takeDone;
            }
            await expect(page.locator('#btn-bet')).toBeEnabled({ timeout: 15000 });

            const roundId = await page.evaluate(async () => {
                const rows = await apiCall('GET', '/api/Admin/rounds?machineId=1&take=5');
                return rows[0]?.roundId || null;
            });
            expect(roundId).toMatch(/^[0-9a-f-]{36}$/i);

            await page.evaluate(() => showAdmin());
            await expect(page.locator('#admin-screen.active')).toBeVisible({ timeout: 15000 });
            await expect(page.locator('#admin-role-banner')).toContainText('ADMIN — ADMIN FULL CONTROL');
            // Observed RTP must never present an undersized live sample as a measured rate.
            await expect(page.locator('#db-stat-rtp')).toHaveText('INSUFFICIENT SAMPLE', { timeout: 15000 });
            await expect(page.locator('#db-stat-rtp-meta')).toContainText(/SAMPLE \d[\d,]* \/ 10,000 ROUNDS/);
            await expect(page.locator('#db-stat-rtp-meta')).toContainText('CONFIDENCE: NOT ESTABLISHED');

            // Machine overview: configuration version, connections, liabilities, deployed SHA
            await page.locator('.admin-tab-btn[data-tab="machines"]').click();
            await expect(page.locator('#admin-machine-overview-list')).toContainText('#1 HAMRA 2.5K');
            await expect(page.locator('#admin-machine-overview-list')).toContainText('CONFIG');
            await expect(page.locator('#admin-machine-overview-list')).toContainText('DEPLOYED');
            await expect(page.locator('#admin-machine-overview-list')).toContainText('PENDING LIABILITIES');

            // Round inspector + recorded-fact replay
            await page.locator('.admin-tab-btn[data-tab="rounds"]').click();
            await expect(page.locator('#admin-rounds-list')).toContainText(roundId.replace(/-/g, '').slice(0, 10).toUpperCase());
            // Click the row's INSPECT button itself. This is the regression path that
            // previously surfaced INVALID ROUND ID instead of the selected GUID.
            await page.locator(`#admin-rounds-list [data-round-guid="${roundId}"] [data-inspect-round]`).click();
            await expect(page.locator('#admin-round-detail')).toBeVisible({ timeout: 15000 });
            await expect(page.locator('#admin-round-detail')).toContainText(roundId.replace(/-/g, '').slice(0, 10).toUpperCase());
            await expect(page.locator('#admin-round-detail')).toContainText('COMMAND SEQUENCE');
            await expect(page.locator('#admin-round-detail')).toContainText('TAKE HALF');
            await expect(page.locator('#admin-round-detail')).toContainText('TOTAL DEBITS');
            await expect(page.locator('#admin-round-detail')).toContainText('RETRIES');
            await expect(page.locator('#admin-round-detail')).toContainText('RECONNECTS');
            await page.locator('#admin-round-replay-btn').click();
            await expect(page.locator('#admin-round-replay-result')).toContainText(/REPLAY MATCH/i, { timeout: 15000 });
            await expect(page.locator('#admin-round-replay-result')).toContainText(/no new random draw|recorded/i);

            // QA actions require confirmation + reason, mutate simulated credits, and redact secrets in audit export
            const testerUserId = await page.evaluate(async () => {
                const users = await apiCall('GET', '/api/Admin/users');
                return users.find(user => user.username === 'tester')?.userId || null;
            });
            expect(testerUserId).toMatch(/^[0-9a-f-]{36}$/i);
            const unconfirmedDenied = await page.evaluate(async () => {
                try {
                    await apiCall('POST', '/api/Admin/qa/actions', { action: 'cabinet_disable', machineId: 2, reason: 'missing confirmation', confirmed: false });
                    return false;
                } catch { return true; }
            });
            expect(unconfirmedDenied).toBe(true);
            const qa = await page.evaluate(async ({ targetUserId }) => apiCall('POST', '/api/Admin/qa/actions', {
                action: 'simulated_credit_seed',
                machineId: 1,
                targetUserId,
                amount: 5000,
                reason: 'E2E token=supersecret123 C:\\Users\\secretuser\\file',
                confirmed: true
            }), { targetUserId: testerUserId });
            expect(qa.outcome).toBe('succeeded');
            expect(Number(qa.walletBalance)).toBeGreaterThan(0);

            const auditExport = await page.evaluate(async () => {
                const res = await fetch('/api/Admin/audit/export/redacted', {
                    headers: { Authorization: 'Bearer ' + sessionStorage.getItem('lucky5_token') }
                });
                return { status: res.status, text: await res.text() };
            });
            expect(auditExport.status).toBe(200);
            expect(auditExport.text).toContain('simulated_credit_seed');
            expect(auditExport.text).not.toContain('supersecret123');
            expect(auditExport.text).not.toContain('secretuser');

            // Agent registry: registration, duplicate-work detection, secret redaction, ownership enforcement, pause control, audit trail
            await page.evaluate(async () => {
                await apiCall('POST', '/api/Admin/agent-tools/registry/register', {
                    agentId: 'e2e-builder-a', name: 'E2E Builder A', owner: 'owner-e2e', capabilities: ['build', 'test'],
                    branch: 'e2e-branch-a', commitSha: 'd0f6604', taskId: 'e2e-task-a', taskTitle: 'E2E task A',
                    evidencePath: 'C:\\Users\\alice\\evidence.json', blockerState: 'token=supersecret123', leaseSeconds: 300
                });
                await apiCall('POST', '/api/Admin/agent-tools/registry/register', {
                    agentId: 'e2e-reviewer-b', name: 'E2E Reviewer B', owner: 'owner-e2e', capabilities: ['review'],
                    branch: 'e2e-branch-b', commitSha: 'd0f6604', taskId: 'e2e-task-b', taskTitle: 'E2E task B', leaseSeconds: 300
                });
            });
            await page.locator('.admin-tab-btn[data-tab="agent-tools"]').click();
            await expect(page.locator('#admin-agent-tools-list')).toContainText('E2E Builder A');
            await expect(page.locator('#admin-agent-tools-list')).toContainText('DUPLICATE WORK');
            await expect(page.locator('#admin-agent-tools-list')).not.toContainText('supersecret123');
            await expect(page.locator('#admin-agent-tools-list')).not.toContainText('alice');
            await expect(page.locator('#admin-agent-tools-audit')).toContainText('REGISTER');

            const duplicateBranchDenied = await page.evaluate(async () => {
                try {
                    await apiCall('POST', '/api/Admin/agent-tools/registry/register', {
                        agentId: 'e2e-duplicate', name: 'Dup', owner: 'other-owner', capabilities: ['x'],
                        branch: 'e2e-branch-a', commitSha: 'd0f6604', taskId: 'e2e-task-c', taskTitle: 'Duplicate branch'
                    });
                    return false;
                } catch { return true; }
            });
            expect(duplicateBranchDenied).toBe(true);

            await page.locator('[data-agent-control="pause"][data-agent-id="e2e-builder-a"]').click();
            await expect(page.locator('#admin-modal-inputs input')).toBeFocused();
            await page.locator('#admin-modal-inputs input').fill('E2E pause check');
            await page.locator('#admin-modal-btn-confirm').click();
            await expect(page.locator('#admin-agent-tools-list')).toContainText('PAUSED', { timeout: 15000 });
            await expect(page.locator('#admin-agent-tools-audit')).toContainText('PAUSE');

            // Assign auditor role and verify read-only admin console + server enforcement
            await page.evaluate(async id => apiCall('POST', `/api/Admin/users/${id}/role`, { role: 'Auditor' }), testerUserId);
            auditorContext = await browser.newContext({ viewport: { width: 1280, height: 900 } });
            await auditorContext.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
            const auditorPage = await auditorContext.newPage();
            auditorPage.on('pageerror', error => errors.push(error.message));
            const auditorFx = cabinetFixture(auditorPage, 1);
            await auditorFx.signIn();
            await auditorPage.locator('#nav-admin').click();
            await expect(auditorPage.locator('#admin-screen.active')).toBeVisible({ timeout: 15000 });
            await expect(auditorPage.locator('#admin-role-banner')).toContainText('AUDITOR — READ-ONLY');
            await expect(auditorPage.locator('#admin-create-user-btn')).toBeHidden();
            await expect(auditorPage.locator('#qa-temp-reset-btn')).toBeHidden();
            await auditorPage.locator('.admin-tab-btn[data-tab="audit"]').click();
            await expect(auditorPage.locator('#admin-audit-export-redacted-btn')).toBeVisible();
            const auditorWriteDenied = await auditorPage.evaluate(async () => {
                try {
                    await apiCall('POST', '/api/Admin/qa/actions', { action: 'cabinet_disable', machineId: 2, reason: 'auditor must be denied', confirmed: true });
                    return false;
                } catch { return true; }
            });
            expect(auditorWriteDenied).toBe(true);
            const auditorReadOk = await auditorPage.evaluate(async () => {
                const rows = await apiCall('GET', '/api/Admin/machines/overview');
                return Array.isArray(rows) && rows.length > 0;
            });
            expect(auditorReadOk).toBe(true);
            expect(errors).toEqual([]);
        } finally {
            await auditorContext?.close();
            await context.close();
        }
    });
});

test.describe('Milestone 7 auditing, observability, analytics guardrails and privacy', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated Milestone 7 observability browser fixture');
    test.use({ baseURL: 'http://127.0.0.1:5086' });

    test('defaults analytics to no-op, enforces kill switch/sampling/redaction, emits structured error status/trace ID, and versions health reports', async ({ browser }) => {
        test.setTimeout(90000);
        const context = await browser.newContext({ viewport: { width: 390, height: 844 } });
        await context.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
        const page = await context.newPage();
        const errors = [];
        const externalAnalyticsRequests = [];
        page.on('pageerror', error => errors.push(error.message));
        page.on('request', request => {
            try {
                const url = new URL(request.url());
                if (url.hostname !== '127.0.0.1' && /(?:posthog|analytics)/i.test(url.href)) {
                    externalAnalyticsRequests.push(url.href);
                }
            } catch { /* ignore malformed request URL */ }
        });

        try {
            await page.goto('/');
            await page.waitForLoadState('networkidle').catch(() => {});
            const defaultState = await page.evaluate(() => ({
                enabled: window.Lucky5Analytics.isEnabled(),
                killed: window.Lucky5Analytics.killSwitch(),
                track: window.Lucky5Analytics.track('login_completed', { role: 'player' })
            }));
            expect(defaultState).toEqual({ enabled: false, killed: false, track: false });
            expect(externalAnalyticsRequests).toEqual([]);

            const guardrails = await page.evaluate(() => {
                const calls = [];
                window.posthog = { capture: (...args) => calls.push(args) };
                window.LUCKY5_ANALYTICS_ENABLED = true;
                window.Lucky5Analytics.setKillSwitch(true);
                const killedTrack = window.Lucky5Analytics.track('login_completed', { role: 'player' });
                const killedError = window.Lucky5Analytics.captureError(503, 'trace-killed', 'api_get');
                window.Lucky5Analytics.setKillSwitch(false);
                const allowedTrack = window.Lucky5Analytics.track('cash_out_completed', {
                    amount: 100, wallet_balance: 200,
                    username: 'private-user', email: 'private@example.test', token: 'secret-token'
                });
                const errorTrack = window.Lucky5Analytics.captureError(401, '0HN:TRACE-77', 'api_get');
                const disallowedEvent = window.Lucky5Analytics.track('free_text_event', { reason: 'private note' });
                return { killedTrack, killedError, allowedTrack, errorTrack, disallowedEvent, calls };
            });
            expect(guardrails.killedTrack).toBe(false);
            expect(guardrails.killedError).toBe(false);
            expect(guardrails.allowedTrack).toBe(true);
            expect(guardrails.errorTrack).toBe(true);
            expect(guardrails.disallowedEvent).toBe(false);
            expect(guardrails.calls.length).toBe(2);
            expect(guardrails.calls[0]).toEqual(['cash_out_completed', { amount: 100, wallet_balance: 200 }]);
            expect(guardrails.calls[1]).toEqual(['client_error', { context: 'api_get', status_code: 401, trace_id: '0HN:TRACE-77' }]);

            const fx = cabinetFixture(page, 1, 5000);
            await fx.signIn();

            // API error analytics capture includes status + trace ID, never personal content
            const apiErrorCapture = await page.evaluate(async () => {
                const calls = [];
                window.posthog = { capture: (...args) => calls.push(args) };
                window.LUCKY5_ANALYTICS_ENABLED = true;
                window.Lucky5Analytics.setKillSwitch(false);
                let caught;
                try {
                    await apiCall('GET', '/api/Admin/dashboard');
                } catch (error) {
                    caught = { status: error.status, traceId: error.traceId || error.data?.traceId || '', message: error.message };
                }
                return { caught, calls };
            });
            expect(apiErrorCapture.caught.status).toBe(401);
            expect(apiErrorCapture.caught.traceId).toBeTruthy();
            const clientError = apiErrorCapture.calls.find(call => call[0] === 'client_error');
            expect(clientError).toBeTruthy();
            expect(clientError[1].status_code).toBe(401);
            expect(clientError[1].trace_id).toBe(apiErrorCapture.caught.traceId);
            expect(clientError[1].context).toMatch(/^api_get$/);
            expect(JSON.stringify(clientError[1])).not.toMatch(/tester|password|@|token=|secret/i);

            // Structured server error response contains trace ID/status and no sensitive content
            const rawError = await page.evaluate(async () => {
                const response = await fetch('/api/Admin/dashboard');
                return { status: response.status, body: await response.text() };
            });
            expect(rawError.status).toBe(401);
            expect(rawError.body).toMatch(/TraceId/i);
            expect(rawError.body).not.toMatch(/stack|Exception at|password|@lucky5/i);

            // Versioned health/version report
            const version = await page.evaluate(async () => (await fetch('/health/version')).json());
            expect(version.commit_sha).toBeTruthy();
            expect(version.config_version).toBeTruthy();
            expect(version.rng_version).toBeTruthy();
            expect(version.paytable_version).toBeTruthy();
            expect(version.bonus_rule_version).toBeTruthy();
            expect(version.profile_sha256).toMatch(/^[0-9a-f]{64}$/);
            expect(errors).toEqual([]);
        } finally {
            await context.close();
        }
    });
});

test.describe('Milestone 3 auto-hold, BET and DEAL reliability', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated Milestone 3 advice fixture');
    test.use({ baseURL: 'http://127.0.0.1:5083' });

    test('separates advised/user/effective holds, explains required manual BET, handles rejected/duplicate BET & refresh during pending DEAL with exact ledger agreement', async ({ page }) => {
        test.setTimeout(90000);
        await page.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
        const fx = cabinetFixture(page, 1, 2700);
        const errors = [];
        const commands = [];
        page.on('pageerror', err => errors.push(err.message));
        page.on('request', req => {
            if (req.method() === 'POST' && req.url().toLowerCase().endsWith('/api/game/cabinet/command')) {
                commands.push(req.postDataJSON());
            }
        });

        await fx.signIn();
        await fx.openMachine(1);

        // 1. Rejected BET with 0 machine credits -> shows exact cash-in reason, DEAL disabled with reason, zero command sent.
        await expect(page.locator('#btn-bet')).toBeEnabled({ timeout: 15000 });
        await expect(page.locator('#btn-deal')).toBeDisabled();
        await expect(page.locator('#btn-deal')).toHaveAttribute('data-disabled-reason', /CASH IN/i);
        await page.locator('#btn-bet').click();
        await expect(page.locator('#game-message')).toHaveText(/CASH IN TO PLACE A BET/i);
        expect(commands.filter(c => c.command_type === 'reserve_stake')).toHaveLength(0);

        // 2. Fund 2,700 credits, ramp BET from 2,500 to 2,600 (increment 100, leaving 100 available for partial draw ante) and verify rapid duplicate DEAL click sends only one DEAL.
        await fx.fundMachine(1, 2700);
        const bet1 = fx.commandResponse('reserve_stake');
        await page.locator('#btn-bet').click();
        await bet1;
        const bet2 = fx.commandResponse('reserve_stake');
        await page.locator('#btn-bet').click();
        await bet2;
        const afterBet = await fx.readSnapshot(1);
        expect(Number(afterBet.credits.reserved_stake)).toBe(2600);
        expect(Number(afterBet.credits.machine_credits)).toBe(100);

        // 3. Refresh during pending DEAL (commit on server, drop HTTP reply -> reload replays exact DEAL envelope with zero duplicate debit).
        const dealCommitted = Promise.withResolvers();
        await page.route(cabinetCommandPath, async route => {
            const cmd = route.request().postDataJSON();
            if (cmd.command_type !== 'deal') return route.continue();
            const res = await route.fetch();
            const json = await res.json();
            expect(json.data.accepted).toBe(true);
            dealCommitted.resolve({ cmd, roundId: json.data.snapshot.hand.round_id });
            await route.abort('failed');
        }, { times: 1 });

        const dealFailed = page.waitForEvent('requestfailed', req => req.postDataJSON()?.command_type === 'deal');
        await expect(page.locator('#btn-deal')).toBeEnabled();
        // Click DEAL rapidly twice to prove single-flight command busy gating.
        await page.locator('#btn-deal').click();
        await page.locator('#btn-deal').click({ force: true }).catch(() => {});
        const { cmd: originalDealCmd, roundId } = await dealCommitted.promise;
        await dealFailed;

        const replayedDeal = fx.commandResponse('deal');
        await page.reload();
        const replayRes = await replayedDeal;
        expect(replayRes.request().postDataJSON()).toEqual(originalDealCmd);
        expect((await replayRes.json()).data.status).toBe('duplicate');
        await expect(page.locator('#btn-deal')).toBeEnabled({ timeout: 15000 });

        // 4. Verify separated advisedHolds vs userSelectedHolds vs effectiveHolds!
        const initialHoldState = await page.evaluate(() => window.CabinetCommandState.holds.getState());
        expect(initialHoldState.roundId).toBe(roundId);
        expect(initialHoldState.advisedHolds).toEqual([0, 1, 2, 3]);
        expect(initialHoldState.userSelectedHolds).toBeNull();
        expect(initialHoldState.effectiveHolds).toEqual([0, 1, 2, 3]);
        expect(initialHoldState.isUsingAdvice).toBe(true);

        // Manual override: add index 4 -> advisedHolds stays [0,1,2,3], userSelectedHolds & effectiveHolds become [0,1,2,3,4].
        const holdOverride = fx.commandResponse('hold');
        await page.locator('.cab-hold[data-index="4"]').click();
        await holdOverride;
        const overriddenState = await page.evaluate(() => window.CabinetCommandState.holds.getState());
        expect(overriddenState.advisedHolds).toEqual([0, 1, 2, 3]);
        expect(overriddenState.userSelectedHolds).toEqual([0, 1, 2, 3, 4]);
        expect(overriddenState.effectiveHolds).toEqual([0, 1, 2, 3, 4]);
        expect(overriddenState.isManualOverride).toBe(true);

        // Clear-all via CANCEL HOLD -> advisedHolds remains [0,1,2,3], userSelectedHolds & effectiveHolds become [].
        const holdClear = fx.commandResponse('hold');
        await page.locator('#btn-cancel').click();
        await holdClear;
        const clearedState = await page.evaluate(() => window.CabinetCommandState.holds.getState());
        expect(clearedState.advisedHolds).toEqual([0, 1, 2, 3]);
        expect(clearedState.userSelectedHolds).toEqual([]);
        expect(clearedState.effectiveHolds).toEqual([]);

        // Draw with effective holds [] -> charges 100 partial ante (remaining balance = 0), exact server/browser ledger match.
        const drawRes = fx.commandResponse('draw');
        await page.locator('#btn-deal').click();
        const drawReq = (await drawRes).request().postDataJSON();
        expect(drawReq.payload.hold_indexes).toEqual([]);
        await expect(page.locator('#credits span')).toHaveText('0');
        const settled = await fx.readSnapshot(1);
        expect(Number(settled.credits.machine_credits)).toBe(0);
        await expect(page.locator('#btn-bet')).toBeEnabled({ timeout: 15000 });

        // Verify exact manual BET reason when funded below last played stake (2,500 < 2,600).
        await fx.fundMachine(1, 2500);
        await expect(page.locator('#btn-deal')).toBeDisabled();
        const manualBetReason = await page.locator('#btn-deal').getAttribute('data-disabled-reason');
        expect(manualBetReason).toMatch(/BELOW LAST STAKE \(2,600\)/i);
        expect(errors).toEqual([]);
    });
});

test.describe('Milestone 5 UI, accessibility and visual polish', () => {
    test.skip(process.env.LUCKY5_BROWSER_FIXTURE !== '1', 'Requires the isolated Milestone 5 a11y browser fixture');
    test.use({ baseURL: 'http://127.0.0.1:5084' });

    test('supports keyboard-only play, explicit HUD states, Escape focus-safe menu/activity drawer, high contrast, reduced motion, and narrow 360px mobile viewport', async ({ browser }) => {
        test.setTimeout(90000);
        const context = await browser.newContext({ viewport: { width: 360, height: 740 }, reducedMotion: 'reduce' });
        await context.route(/fonts\.google|fonts\.gstatic/i, route => route.abort());
        const page = await context.newPage();
        const errors = [];
        page.on('pageerror', err => errors.push(err.message));

        try {
            const fx = cabinetFixture(page, 1, 10000);
            await fx.signIn();
            await fx.openMachine(1);
            await fx.fundMachine(1, 10000);

            // Verify explicit HUD state, machine identity, confirmed badge, and screen-reader labels
            const hud = page.locator('#cabinet-status-hud');
            await expect(hud).toBeVisible();
            await expect(page.locator('#hud-state-badge')).toHaveText('READY');
            await expect(page.locator('#hud-identity')).toContainText('CAB #1');
            await expect(page.locator('#hud-confirm-badge')).toContainText('CONFIRMED');
            await expect(page.locator('#hud-ledger-summary')).toBeVisible();
            await expect(page.locator('#hud-ledger-summary')).toContainText(/BAL /);
            await expect(page.locator('#game-message')).toHaveAttribute('aria-live', 'polite');
            await expect(page.locator('.cab-hold[data-index="0"]')).toHaveAttribute('aria-label', /Hold slot 1/i);

            const assertHudDoesNotOverlapMeters = async () => {
                const boxes = await page.evaluate(() => {
                    const rect = selector => {
                        const el = document.querySelector(selector);
                        if (!el) return null;
                        const r = el.getBoundingClientRect();
                        return { left: r.left, top: r.top, right: r.right, bottom: r.bottom };
                    };
                    return {
                        hud: rect('#cabinet-status-hud'),
                        credits: rect('#credit-stake-bar'),
                        paytable: rect('#paytable'),
                        holdRow: rect('#hold-row')
                    };
                });
                const overlaps = (a, b) => Boolean(a && b && a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top);
                expect(boxes.hud).not.toBeNull();
                expect(overlaps(boxes.hud, boxes.credits)).toBe(false);
                expect(overlaps(boxes.hud, boxes.paytable)).toBe(false);
                expect(overlaps(boxes.hud, boxes.holdRow)).toBe(false);
            };
            await assertHudDoesNotOverlapMeters();

            // Keyboard-only play: B (BET) -> D (DEAL) -> 1 (HOLD toggle) -> D (DRAW)
            const betDone = fx.commandResponse('reserve_stake');
            await page.keyboard.press('b');
            await betDone;
            // Full House jackpot-rank mode updates accessible label away from "Hold card 1"
            await expect(page.locator('.cab-hold[data-index="0"]')).toHaveAttribute('aria-label', 'Select Full House jackpot rank');
            const dealDone = fx.commandResponse('deal');
            await expect(page.locator('#btn-deal')).toBeEnabled();
            await page.keyboard.press('d');
            await dealDone;
            await expect(page.locator('#hud-state-badge')).toHaveText('CHOOSE HOLDS', { timeout: 15000 });
            await expect(page.locator('#hud-identity')).not.toContainText('RND —');
            await expect(page.locator('.cab-hold[data-index="0"]')).toHaveAttribute('aria-label', 'Hold slot 1');
            await assertHudDoesNotOverlapMeters();
            await expect(page.locator('.cab-hold[data-index="1"]')).toBeEnabled({ timeout: 15000 });

            const holdDone = fx.commandResponse('hold');
            await page.keyboard.press('1');
            await holdDone;
            await expect(page.locator('#btn-deal')).toBeEnabled({ timeout: 15000 });

            const drawDone = fx.commandResponse('draw');
            await page.keyboard.press('d');
            await drawDone;
            await expect(page.locator('#btn-bet')).toBeEnabled({ timeout: 15000 });
            await expect(page.locator('#hud-state-badge')).toHaveText('READY');
            const settledSnap = await fx.readSnapshot(1);
            const settledBalance = Number(settledSnap.credits.machine_credits);
            await expect(page.locator('#cabinet-activity-list .activity-item.is-confirmed').first()).toContainText(`BAL ${settledBalance.toLocaleString('en-US')}`);

            // Open menu via keyboard 'm', verify touch target >= 44px on narrow 360px mobile, toggle high contrast, open activity drawer, Escape closes cleanly with focus restored
            await page.keyboard.press('m');
            await expect(page.locator('#menu-panel.is-open')).toBeVisible();
            const hcHeight = await page.locator('#btn-high-contrast').evaluate(el => Math.round(el.getBoundingClientRect().height));
            expect(hcHeight).toBeGreaterThanOrEqual(44);
            await page.locator('#btn-high-contrast').click();
            expect(await page.evaluate(() => document.body.classList.contains('high-contrast'))).toBe(true);
            await page.locator('#btn-activity-log').click();
            await expect(page.locator('#cabinet-activity-drawer.is-open')).toBeVisible();
            await expect(page.locator('#cabinet-activity-list .activity-item.is-confirmed').first()).toBeVisible();
            await page.keyboard.press('Escape');
            await expect(page.locator('#cabinet-activity-drawer')).toBeHidden();
            // Confirm no focus trap / background inert stuck after drawer close
            expect(await page.evaluate(() => Boolean(document.getElementById('game-container')?.inert))).toBe(false);
            await expect(page.locator('#btn-menu')).toBeFocused();
            // Menu -> Escape closes menu and returns focus to menu button with no stuck inert
            await page.keyboard.press('m');
            await expect(page.locator('#menu-panel.is-open')).toBeVisible();
            await page.keyboard.press('Escape');
            await expect(page.locator('#menu-panel')).not.toHaveClass(/is-open/);
            await expect(page.locator('#btn-menu')).toBeFocused();
            expect(await page.evaluate(() => Boolean(document.getElementById('game-container')?.inert))).toBe(false);
            expect(errors).toEqual([]);
        } finally {
            await context.close();
        }
    });
});
