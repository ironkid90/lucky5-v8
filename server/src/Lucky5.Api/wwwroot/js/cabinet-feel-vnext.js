/**
 * cabinet-feel-vnext.js — Honest Gameplay Feel & Readable Outcome Explanations.
 *
 * Strictly reflects the fixed, server-authoritative settled result.
 * NEVER alters outcomes, odds, card order, or creates synthetic near-misses.
 */
(function attachCabinetFeel(global) {
    'use strict';

    const RANK_VALUE = {
        '2': 2, '3': 3, '4': 4, '5': 5, '6': 6, '7': 7, '8': 8, '9': 9,
        '10': 10, 'T': 10, 'J': 11, 'Q': 12, 'K': 13, 'A': 14
    };
    const RANK_NAME = {
        2: '2S', 3: '3S', 4: '4S', 5: '5S', 6: '6S', 7: '7S', 8: '8S', 9: '9S',
        10: '10S', 11: 'JACKS', 12: 'QUEENS', 13: 'KINGS', 14: 'ACES'
    };

    function parseCard(card) {
        if (!card) return null;
        const raw = typeof card === 'string' ? card : (card.code || `${card.rank || ''}${card.suit || ''}`);
        const code = String(raw || '').trim().toUpperCase();
        const m = /^(10|[2-9TJQKA])([CDHS])$/.exec(code);
        if (!m) return null;
        return { code, rank: RANK_VALUE[m[1]] || 0, suit: m[2] };
    }

    function explainSettledDraw(cards, handRank, winAmount) {
        const amount = Number(winAmount || 0);
        const normalizedRank = String(handRank || '').trim();
        if (amount > 0) {
            const label = normalizedRank && normalizedRank !== 'Nothing' ? normalizedRank.toUpperCase() : 'WIN';
            const tier = amount >= 100000 ? 'big' : (amount >= 25000 ? 'medium' : 'small');
            return {
                kind: 'win',
                tier,
                isCloseCall: false,
                headline: `${label} — WON ${Math.floor(amount).toLocaleString()} CR`,
                audioEvent: tier === 'big' ? 'win-big' : (tier === 'medium' ? 'win-medium' : 'win-small')
            };
        }

        const parsed = Array.isArray(cards) ? cards.map(parseCard).filter(Boolean) : [];
        if (parsed.length !== 5) {
            return { kind: 'loss', tier: 'none', isCloseCall: false, headline: 'NO WIN — TWO PAIR OR BETTER PAYS', audioEvent: null };
        }

        // Honest post-settlement observation only: check if the actual dealt/drawn result was 1 card short.
        const suitCounts = new Map();
        const rankCounts = new Map();
        for (const c of parsed) {
            suitCounts.set(c.suit, (suitCounts.get(c.suit) || 0) + 1);
            rankCounts.set(c.rank, (rankCounts.get(c.rank) || 0) + 1);
        }

        const maxSuit = Math.max(...suitCounts.values());
        if (maxSuit === 4) {
            return {
                kind: 'close_call',
                tier: 'close',
                isCloseCall: true,
                headline: 'NO WIN — 4-TO-A-FLUSH (1 CARD SHORT)',
                audioEvent: 'close-call'
            };
        }

        const uniqueRanks = Array.from(rankCounts.keys()).sort((a, b) => a - b);
        if (uniqueRanks.length >= 4) {
            for (let i = 0; i <= uniqueRanks.length - 4; i++) {
                if (uniqueRanks[i + 3] - uniqueRanks[i] <= 4) {
                    return {
                        kind: 'close_call',
                        tier: 'close',
                        isCloseCall: true,
                        headline: 'NO WIN — 4-TO-A-STRAIGHT (1 CARD SHORT)',
                        audioEvent: 'close-call'
                    };
                }
            }
            if (uniqueRanks.includes(14) && uniqueRanks.filter(r => r >= 2 && r <= 5).length >= 3) {
                return {
                    kind: 'close_call',
                    tier: 'close',
                    isCloseCall: true,
                    headline: 'NO WIN — ACE-LOW STRAIGHT DRAW MISSED',
                    audioEvent: 'close-call'
                };
            }
        }

        const pairEntry = Array.from(rankCounts.entries()).find(([, count]) => count === 2);
        if (pairEntry) {
            return {
                kind: 'loss',
                tier: 'none',
                isCloseCall: false,
                headline: `PAIR OF ${RANK_NAME[pairEntry[0]] || pairEntry[0]} — TWO PAIR+ PAYS`,
                audioEvent: null
            };
        }

        return {
            kind: 'loss',
            tier: 'none',
            isCloseCall: false,
            headline: 'NO WIN — TWO PAIR OR BETTER PAYS',
            audioEvent: null
        };
    }

    function explainDoubleUpResult(dealerCard, challengerCard, guess, outcome, nextAmount) {
        const d = parseCard(dealerCard);
        const c = parseCard(challengerCard);
        const normOutcome = String(outcome || '').toLowerCase();
        const dir = String(guess || '').toUpperCase();
        const amt = Math.floor(Number(nextAmount || 0)).toLocaleString();

        if (normOutcome === 'win') {
            const close = d && c && Math.abs(c.rank - d.rank) === 1;
            return {
                kind: 'win',
                isCloseCall: Boolean(close),
                headline: close
                    ? `CLOSE WIN (${d.code} vs ${c.code}) — ${amt} CR`
                    : `${dir} HIT (${c ? c.code : ''}) — ${amt} CR`,
                audioEvent: 'du-win'
            };
        }
        if (normOutcome === 'safefail' || normOutcome === 'safe_fail') {
            return {
                kind: 'safe_fail',
                isCloseCall: true,
                headline: `5\u2660 PROTECTED — ${amt} CR SAVED`,
                audioEvent: 'lucky5'
            };
        }
        if (d && c && (d.rank === c.rank || Math.abs(c.rank - d.rank) === 1)) {
            const label = d.rank === c.rank ? `TIE (${d.code} vs ${c.code})` : `1 RANK OFF (${d.code} vs ${c.code})`;
            return {
                kind: 'close_call',
                isCloseCall: true,
                headline: `CLOSE CALL — ${label}`,
                audioEvent: 'du-lose'
            };
        }
        return {
            kind: 'loss',
            isCloseCall: false,
            headline: c && d ? `MISSED ${dir} (${d.code} vs ${c.code})` : 'DOUBLE UP LOST',
            audioEvent: 'du-lose'
        };
    }

    global.CabinetFeel = Object.freeze({
        explainSettledDraw,
        explainDoubleUpResult
    });
})(typeof window !== 'undefined' ? window : globalThis);
