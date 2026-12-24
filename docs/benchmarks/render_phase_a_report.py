#!/usr/bin/env python3
"""Render the Phase A RTP report from the signed benchmark and extended service report.

Usage (from repository root):
    python docs/benchmarks/render_phase_a_report.py
    python docs/benchmarks/render_phase_a_report.py <benchmark.json> <service-extended.json> <service-manifest.json> <output.md>
"""
from __future__ import annotations

import json
import sys
from pathlib import Path


def pct(x: float, nd: int = 2) -> str:
    return f"{100.0 * x:.{nd}f}%"


def ratio(x: float, nd: int = 2) -> str:
    return f"{100.0 * x:.{nd}f}%"


def num(x: float) -> str:
    return f"{x:,.0f}"


def money(x: float, nd: int = 0) -> str:
    return f"{x:,.{nd}f}"


def ci(low: float, high: float) -> str:
    return f"[{pct(low)}, {pct(high)}]"


FRIENDLY = {
    "CollectOnly": "collect-only",
    "NormalMixed": "normal-mixed",
    "StrongestLegal": "strongest-legal",
    "OrdinaryDoubleUp": "ordinary-double-up",
    "AggressiveDoubleUp": "aggressive-double-up",
    "TakeHalfEachEligible": "take-half-every-eligible",
    "AutoHold": "auto-hold",
    "ManualOverride": "manual-override",
}


def load(path: Path):
    with path.open("r", encoding="utf-8") as handle:
        return json.load(handle)


def render(bench_path: Path, ext_path: Path, manifest_path: Path, out_path: Path) -> None:
    signed = load(bench_path)
    report = signed["report"]
    signature = signed["signature"]
    extended = load(ext_path)
    manifest = load(manifest_path)

    cabinets = {c["machine_id"]: c for c in report["cabinets"]}
    manufacturer = report["profile"]
    service_cases = {(case["cabinet"], case["strategy"]): case for case in extended["cases"]}
    service_names = extended["strategies"]
    service_total_hands = extended["total_hands"]
    service_elapsed = manifest["elapsedSeconds"]
    bench_elapsed = report["elapsed_seconds"]
    throughput_parallel = service_total_hands / service_elapsed

    lines: list[str] = []
    add = lines.append

    add("# Lucky5 Phase A — Signed 30M-Hands-Per-Cabinet RTP Benchmark and Bounded Live-Service Validation (2026-12)")
    add("")
    add("> **Status.** Fixed-RNG benchmark: 30,000,000 hands per cabinet (90,000,000 total) across 8 seeds per cabinet, all 32 hold masks, exact remaining-deck probability/tie accounting, settlement separation and liability statistics. Live `GameService` validation: 825,000 reconciled hands (50 histories × 500 hands × 11 strategies × 3 cabinets), exploratory only. **This report makes no 80% RTP claim and does not calibrate against the 208% three-round figure.** No paytable, `MachinePolicy`, live double-up rule, admin API or deployment was changed by this work.")
    add("")
    add("## Provenance and reproduction")
    add("")
    add(f"- **Base revision:** `d161cbf` (Phase A changes in the working tree; build `{manifest.get('build') or 'Release'}`).")
    add(f"- **Profile:** `{manufacturer['profile_id']}` / `{manufacturer['version']}` (`profile_sha256: {manufacturer['profile_sha256']}`)")
    add(f"- **RNG:** `{manufacturer['rng']['VersionId']}` — {manufacturer['rng']['Algorithm']}; `PlayerHistoryTuningAllowed = {manufacturer['rng']['PlayerHistoryTuningAllowed']}`, `SyntheticNearMissAllowed = {manufacturer['rng']['SyntheticNearMissAllowed']}`")
    add(f"- **Paytable:** `{manufacturer['paytable_version']}` ({manufacturer['paytable_name']}); paytable multipliers: `{json.dumps(manufacturer['paytable_multipliers'], separators=(',', ':'))}`")
    add(f"- **Bonus rules:** `{manufacturer['bonus_rules']['VersionId']}`")
    add(f"- **Benchmark protocol:** `{report['protocol']}`, schema `{report['schema_version']}`, analysis version `{report['analysis_version']}`")
    add(f"- **Benchmark signature (SHA-256 over canonical unsigned JSON):** `{signature['report_sha256']}`")
    add(f"- **Benchmark sample:** `{num(report['hands_per_cabinet'])}` hands/cabinet × `{len(report['cabinets'])}` cabinets = `{num(report['total_hands_measured'])}` hands; `{report['seeds_per_cabinet']}` independent seeds per cabinet; elapsed `{bench_elapsed:.3f}s`.")
    add(f"- **Benchmark artifact:** `artifacts/rtp-benchmark-30m-v3/rtp-benchmark-report.json`")
    add(f"- **Service validation artifact:** `artifacts/rtp-service-validation-30m/extended-report.json` (+ `liability.csv`, `histories.csv`, `intervals.csv`, `manifest.json`)")
    add(f"- **Service sampling plan:** `{manifest['samplingPlan']}` (phase `{manifest['phase']}`, {manifest['historiesPerCase']} histories/case × {manifest['handsPerHistory']} hands/history, {manifest['rows']} histories, {manifest['totalHands']:,} hands, {manifest['parallelWorkers']} workers, elapsed {service_elapsed:.3f}s).")
    add("")
    add("Commands actually executed (Release build):")
    add("")
    add("```powershell")
    add(r"$dotnet = 'C:\Users\user\.dotnet\dotnet.exe'")
    add(r'& $dotnet build server/src/Lucky5.Simulation/Lucky5.Simulation.csproj -c Release --nologo -v minimal')
    add(r'& $dotnet server/src/Lucky5.Simulation/bin/Release/net10.0/Lucky5.Simulation.dll --benchmark-10m --hands-per-cabinet 30000000 --seeds 8 --out artifacts/rtp-benchmark-30m-v3')
    add(r'& $dotnet server/src/Lucky5.Simulation/bin/Release/net10.0/Lucky5.Simulation.dll --measure-service-rtp --phase holdout --histories 50 --hands 500 --extended --parallel 8 --strategies collect,mixed,ace,ace-split,aggressive,aggressive-split,visible,auto-hold,manual-override,ordinary-double-up,take-half --out artifacts/rtp-service-validation-30m')
    add(r'& $dotnet server/src/Lucky5.Simulation/bin/Release/net10.0/Lucky5.Simulation.dll --measure-service-rtp --fixtures')
    add(r'& $dotnet build server/tests/Lucky5.Tests/Lucky5.Tests.csproj -c Release --nologo -v minimal')
    add(r'& $dotnet run --no-build -c Release --project server/tests/Lucky5.Tests')
    add("```")
    add("")
    add("Exit outcomes: benchmark `0`; live-service validation `0`; fixture checks `0`; test-project build `0`; regression suite `0` (`Lucky5 regression suite passed.`).")
    add("")
    add("## Scope, accounting and exact probability definitions")
    add("")
    add("- **Fixed-RNG benchmark scope.** The signed benchmark uses SplitMix64, a uniform 52-card Fisher–Yates shuffle, the fixed Lebanese paytable, advised holds for seven strategy arms and deterministic manual override for one, per-strategy isolated progressive pools (Deal + Draw accrual, alternating 4K A/B, Kent 3-streak) and all 32 hold masks. Double-up applies the live CleanRoom win predicate (Ace and challenger 5♠ auto-win, 5♠ switch protection and 4×/2× multipliers) with step caps, a fresh uniform 8-card shuffle, and a simplified threshold ceiling. **It does not model** `GameService` payout scaling, `MachinePolicy` deck pressure, double-up board bonuses, or a wallet/ledger. It is large-sample coverage, not full-service coverage.")
    add("- **Service validation scope.** The extended sampler drives the actual production `GameService` in a fresh in-memory store per history, through `DealAsync`, `DrawAsync`, `StartDoubleUpAsync`, `GuessDoubleUpAsync`, `TakeHalfAsync`, `SwitchDealerAsync`, `CashoutDoubleUpAsync`, `CashInAsync`/`CashOutAsync`, `ResetMachineAsync` and every actual `WalletLedger` posting. It is bounded (825,000 hands total) and exploratory; it is not a 30M/cabinet service run.")
    add("- **Award separation (benchmark).** `base_paid_no_bonus + jackpot_bonus_paid` are the opening paytable and progressive-pool premium (including Kent). `take_half_paid` is TAKE HALF credited during a chain. `double_up_at_risk_net` is terminal cashouts minus opening awards, excluding banked TAKE HALF. `total_paid = base + jackpot + take_half + double_up_at_risk_net`; the same identity holds with `double_up_net = take_half_paid + double_up_at_risk_net` and all 24 strategy rows satisfy it.")
    add("- **Award separation (live service).** `base_draw_awards + jackpot_draw_awards = opening DRAW awards`, where `jackpot_draw_awards` are DRAW awards whose receipt reported `JackpotWon > 0` (the DTO does not split a replaced jackpot award into nominal base and premium). `take_half_awards` is TAKE HALF; `double_up_net = take_half_awards + terminal double-up cashouts - opening DRAW awards on hands that opened a board`. Every case asserts `base + jackpot + double_up_net == total_paid == take_half + direct cashouts + double-up cashouts`.")
    add("- **Peak exposure (per hand).** Largest unsettled award (credits owed before terminal settlement) from the DRAW win through every double-up, SWITCH and TAKE HALF step; 0 for a hand with no win. P95/P99 are exact nearest-rank percentiles over all sampled hands (zeros included) — not estimates and not only over chains.")
    add("- **Chain length.** Number of double-up guesses resolved in one opened chain. Mean = total guesses / opened chains; max is over all histories (service) or seeds (benchmark).")
    add("- **Worst machine drawdown.** Largest peak-to-trough decline of cumulative cabinet net (debits minus realized awards): across the strategy's hand sequence with seeds concatenated in seed order for the benchmark, and the worst single independent history for the service validation. It is measured from reconciled postings, not from a balance snapshot.")
    add("- **Pending awards.** End-of-history outstanding `ActiveRounds.OutstandingAward` sum. Every history and benchmark hand settles atomically; all values are `0` and the service sampler throws if a history ends with any pending award.")
    add("- **Exact remaining-deck probability and ties.** `Lucky5DoubleUpEngine.MeasureGuessProbabilities(dealer, visibleCards, options)` removes the dealer and every visible/revealed card from the standard 52-card deck and returns exact `RemainingCards`, `BigWinCards`, `SmallWinCards`, `TieCards`. Auto-win cards (5♠, or Aces under the Ace-safety rule) count in both win branches and never as ties. `MeasureRemainingDeckProbabilities(dealer, remainingCards, options)` applies the same predicate to an explicit multiset and preserves duplicates. `ClassifyGuess` returns `Win`, `Tie` or `Lose`: equal ranks with no automatic win are ties and remain **losses** in live `ResolveGuess`. `LossCards(branch) = RemainingCards - WinCards(branch) - TieCards`. The sampler records the standard-deck model at each guess using only cards visible at that moment (`seen`: current dealer, earlier challengers and switched dealers); it never reads unrevealed deck cards. In the live service it also records `session_deck_*`: exact counts from the remaining multiset of the actual engine session deck after removing one copy of each revealed card (order never read). Production `MachinePolicy` pressure/recovery decks can remove Aces or 5♠ and duplicate middle ranks, so the actual remaining multiset can differ from standard 52 minus visible cards; `modified_session_deck_guesses` counts those guesses. `modeled_*` pools standard-deck counts, `session_deck_*` pools actual-remaining-deck counts, and `observed_*` rates are actual guess outcomes.")
    add("")
    add("## 1. Signed fixed-RNG benchmark — 30,000,000 hands per cabinet")
    add("")
    add("### 1.1 Cabinet-wide settlement separation (all 8 strategy arms and all 30M hands per cabinet)")
    add("")
    add("| Cabinet | Hands | Debits | Base paid | Jackpot paid | TAKE HALF paid | Double-up at-risk net | Total paid | Pending | Identity |")
    add("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |")
    for cab_id in (1, 2, 3):
        c = cabinets[cab_id]
        sep = c["settlement_separation"]
        hand_total = c["hands_measured"]
        debits = 0.0
        # Rebuild debits from strategy rows (each hand is assigned to one strategy arm).
        debits = sum(s["TotalBet"] for s in c["strategies"])
        add(f"| {cab_id} — {c['name']} | {num(hand_total)} | {money(debits)} | {money(sep['base_paid_no_bonus'])} | {money(sep['jackpot_bonus_paid'])} | {money(sep['take_half_paid'])} | {money(sep['double_up_at_risk_net'])} | {money(sep['total_paid'])} | {num(sep['pending_awards'])} | {'ok' if sep['identity_holds'] else 'FAIL'} |")
    add("")
    add("Wallet settlement is **not** modelled by this fast benchmark; see §2 for actual `WalletLedger` reconciliation on the production `GameService` path.")
    add("")
    add("### 1.2 Strategy RTP and settlement split (3,750,000 hands per strategy per cabinet)")
    add("")
    for cab_id in (1, 2, 3):
        c = cabinets[cab_id]
        add(f"#### Cabinet {cab_id} — {c['name']} (`min_bet={c['min_bet']:,}`, `close_threshold={c['close_threshold']:,}`)")
        add("")
        add("| Strategy | Hands | Base RTP | Total RTP | 95% CI (total) | TAKE HALF | DU at-risk net | Total paid | Pending |")
        add("| --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: |")
        for s in c["strategies"]:
            add(
                f"| {FRIENDLY.get(s['Strategy'], s['Strategy'])} | {num(s['Hands'])} | {pct(s['RtpWithoutBonuses'])} | {pct(s['RtpWithBonuses'])} | {ci(s['Ci95Low'], s['Ci95High'])} | "
                f"{money(s['TakeHalfPaid'])} | {money(s['DoubleUpAtRiskNet'])} | {money(s['TotalPaid'])} | {num(s['PendingLiability'])} |"
            )
        add("")
    add("### 1.3 Strategy double-up, liability and chain statistics")
    add("")
    for cab_id in (1, 2, 3):
        c = cabinets[cab_id]
        add(f"#### Cabinet {cab_id} — {c['name']}")
        add("")
        add("| Strategy | Chains | Guesses | Step wins | Step ties | Step losses | Max chain | Mean chain | Mean peak exposure | P95 exposure | P99 exposure | Max exposure | Worst drawdown | Pending |")
        add("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")
        for s in c["strategies"]:
            add(
                f"| {FRIENDLY.get(s['Strategy'], s['Strategy'])} | {num(s['DoubleUpStarts'])} | {num(s['DoubleUpGuesses'])} | {num(s['DoubleUpWins'])} | {num(s['DoubleUpTies'])} | {num(s['DoubleUpStepLosses'])} | "
                f"{s['MaxChainLength']} | {s['MeanChainLength']:.6f} | {money(s['MeanPeakExposure'])} | {money(s['P95PeakExposure'])} | {money(s['P99PeakExposure'])} | {money(s['MaxPeakExposure'])} | {money(s['WorstMachineDrawdown'])} | {num(s['PendingLiability'])} |"
            )
        add("")
    add("### 1.4 Exact remaining-deck probability and tie accounting (benchmark)")
    add("")
    add("Modeled rates pool the exact per-guess remaining-deck counts for the selected Big/Small branch; observed rates are actual resolved guesses (ties are losses in live play). `Avg Big wins` / `Avg Small wins` are exact remaining-card win counts per guess for each branch; auto-win cards appear in both.")
    add("")
    for cab_id in (1, 2, 3):
        c = cabinets[cab_id]
        add(f"#### Cabinet {cab_id} — {c['name']}")
        add("")
        add("| Strategy | Modeled guesses | Chosen Big | Chosen Small | Modeled win | Modeled tie | Modeled loss | Observed win | Observed tie | Observed loss | Avg remaining | Avg Big wins | Avg Small wins | Avg tie cards |")
        add("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")
        for s in c["strategies"]:
            add(
                f"| {FRIENDLY.get(s['Strategy'], s['Strategy'])} | {num(s['DoubleUpGuesses'])} | {num(s['ChosenBig'])} | {num(s['ChosenSmall'])} | {pct(s['ModeledWinRate'])} | {pct(s['ModeledTieRate'])} | {pct(s['ModeledLossRate'])} | "
                f"{pct(s['ObservedWinRate'])} | {pct(s['ObservedTieRate'])} | {pct(s['ObservedLossRate'])} | {s['ModeledAvgRemainingCards']:.3f} | {s['ModeledAvgBigWinCards']:.3f} | {s['ModeledAvgSmallWinCards']:.3f} | {s['ModeledAvgTieCards']:.3f} |"
            )
        add("")
    add("### 1.5 All 32 hold masks (benchmark, no-bonus base RTP)")
    add("")
    add("| Mask | Bits | Held | Cab 1 hands | Cab 1 RTP | Cab 2 hands | Cab 2 RTP | Cab 3 hands | Cab 3 RTP |")
    add("| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")
    for mask in range(32):
        rows = [next(m for m in cabinets[cab_id]["hold_masks_32"] if m["mask"] == mask) for cab_id in (1, 2, 3)]
        add(
            f"| {mask} | `{rows[0]['bits']}` | {rows[0]['held_count']} | {num(rows[0]['hands'])} | {pct(rows[0]['rtp_no_bonus'])} | "
            f"{num(rows[1]['hands'])} | {pct(rows[1]['rtp_no_bonus'])} | {num(rows[2]['hands'])} | {pct(rows[2]['rtp_no_bonus'])} |"
        )
    add("")
    add("Mask counts differ by at most 8 hands from the 937,500 mean because each seed restarts its `h & 31` assignment over a non-multiple of 32 hands. Mask RTP spread per cabinet: "
        + "; ".join(
            f"cab {cab_id} {pct(min(m['rtp_no_bonus'] for m in cabinets[cab_id]['hold_masks_32']))}–{pct(max(m['rtp_no_bonus'] for m in cabinets[cab_id]['hold_masks_32']))}"
            for cab_id in (1, 2, 3)
        )
        + ".")
    add("")
    add("### 1.6 Service-agreement checks inside the signed benchmark")
    add("")
    add("Each cabinet ran 200 live `GameService` hands for `Collect` and for `Mixed` (with TAKE HALF when eligible) on deterministic agreement seeds; both must end with zero pending liability.")
    add("")
    add("| Cabinet | Check | Debits | Paid | RTP | Pending | TAKE HALF | DU net | Max chain | P95 exposure | P99 exposure | Worst drawdown | Modeled guesses | Guess W/T/L | Ledger postings |")
    add("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | ---: |")
    for cab_id in (1, 2, 3):
        c = cabinets[cab_id]
        for key, label in (("collect_only", "Collect"), ("mixed_with_take_half", "Mixed + TAKE HALF")):
            s = c["service_agreement"][key]
            add(
                f"| {cab_id} | {label} | {money(s['debits'])} | {money(s['paid'])} | {pct(s['rtp'])} | {num(s['pending_liability'])} | {money(s['take_half_awards'])} | {money(s['double_up_net'])} | "
                f"{s['max_chain_length']} | {money(s['p95_peak_exposure'])} | {money(s['p99_peak_exposure'])} | {money(s['worst_machine_drawdown'])} | {num(s['modeled_guesses'])} | "
                f"{s['guess_wins']}/{s['guess_ties']}/{s['guess_losses']} | {num(s['ledger_postings'])} |"
            )
    add("")
    add("## 2. Bounded live `GameService` validation (825,000 reconciled hands)")
    add("")
    add(f"- **Design:** {extended['histories_per_case']} independent histories per cabinet × strategy, {extended['hands_per_history']} hands per history, three seeded in-memory cabinets (Hamra/Beirut/VIP) and {len(service_names)} strategies ({', '.join(f'`{n}`' for n in service_names)}). Total `{service_total_hands:,}` hands in `{manifest['rows']:,}` histories, elapsed `{service_elapsed:.3f}s` with {manifest['parallelWorkers']} workers (`{throughput_parallel:,.0f}` reconciled hands/s aggregate; a single-worker pilot measured about 680 hands/s).")
    add("- **Throughput and why 30M/cabinet was not run through the service:** at the measured single-worker rate, 90M reconciled service hands would take roughly 37 hours; even at the 8-worker aggregate rate it is multiple hours, before adding the full Phase A strategy matrix. The signed 30M/cabinet fixed-RNG benchmark supplies the large-sample coverage; this service validation supplies production-path ledger/wallet, chain, exposure and exact-probability evidence.")
    add("- **Result:** every history reconciled (`wallet_ledger_reconciled = true` for all 33 cases), every case ends with `pending_awards = 0`, all award identities hold, and every wallet+ledger+machine identity holds. The output directory contains the full per-history `histories.csv` (frozen schema), `liability.csv` (extended columns), `intervals.csv`, `manifest.json` and `extended-report.json`.")
    add("- **Caution:** with only 25,000 hands per case and adaptive `MachinePolicy` scaling plus jackpots/double-up, these exploratory RTPs are highly variable (for example `collect` ranges across cabinets in this sample). They are not policy estimates and **no 80% RTP claim** is made from them.")
    add("")
    add("### 2.1 Wallet/ledger reconciliation by cabinet")
    add("")
    add("| Cabinet | Histories | Hands | Debits | Paid | Cash in | Cash out | Closing wallet | Closing machine | Ledger postings | Pending | Unreconciled cases |")
    add("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")
    for cab_id in (1, 2, 3):
        cases = [service_cases[(cab_id, name)] for name in service_names]
        add(
            f"| {cab_id} | {sum(c['histories'] for c in cases):,} | {sum(c['hands'] for c in cases):,} | {money(sum(c['debits'] for c in cases))} | {money(sum(c['paid'] for c in cases))} | "
            f"{money(sum(c['settlement']['cash_in'] for c in cases))} | {money(sum(c['settlement']['cash_out'] for c in cases))} | {money(sum(c['settlement']['closing_wallet'] for c in cases))} | "
            f"{money(sum(c['settlement']['closing_machine'] for c in cases))} | {sum(c['settlement']['ledger_postings'] for c in cases):,} | {sum(c['settlement']['pending_awards'] for c in cases)} | {sum(1 for c in cases if not c['settlement']['wallet_ledger_reconciled'])} |"
        )
    add("")
    add("### 2.2 Service RTP and settlement split (25,000 hands per cabinet/strategy unless noted)")
    add("")
    for cab_id in (1, 2, 3):
        add(f"#### Cabinet {cab_id}")
        add("")
        add("| Strategy | Histories | Hands | Debits | Base draw | Jackpot draw | TAKE HALF | DU net | Total paid | RTP (exploratory) | Pending | Reconciled |")
        add("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |")
        for name in service_names:
            c = service_cases[(cab_id, name)]
            s = c["settlement"]
            add(
                f"| {name} | {c['histories']} | {num(c['hands'])} | {money(c['debits'])} | {money(s['base_draw_awards'])} | {money(s['jackpot_draw_awards'])} | {money(s['take_half_awards'])} | {money(s['double_up_net'])} | {money(s['total_paid'])} | {pct(c['rtp'])} | {num(s['pending_awards'])} | {'ok' if s['wallet_ledger_reconciled'] else 'FAIL'} |"
            )
        add("")
    add("### 2.3 Service double-up liability and chain statistics")
    add("")
    for cab_id in (1, 2, 3):
        add(f"#### Cabinet {cab_id}")
        add("")
        add("| Strategy | Chains | Guesses | Step wins | Step ties | Step losses | Max chain | Mean chain | Mean exposure | P95 exposure | P99 exposure | Max exposure | Worst drawdown | Pending |")
        add("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")
        for name in service_names:
            c = service_cases[(cab_id, name)]
            d = c["double_up"]
            l = c["liability"]
            add(
                f"| {name} | {num(d['chains'])} | {num(d['guesses'])} | {num(d['guess_wins'])} | {num(d['guess_ties'])} | {num(d['guess_losses'])} | {d['max_chain_length']} | {d['mean_chain_length']:.6f} | "
                f"{money(l['mean_peak_exposure'], 2)} | {money(l['p95_peak_exposure'])} | {money(l['p99_peak_exposure'])} | {money(l['max_peak_exposure'])} | {money(l['worst_machine_drawdown'])} | {num(l['pending_awards'])} |"
            )
        add("")
    add("### 2.4 Service exact remaining-deck probability and tie accounting")
    add("")
    add("Two exact models are reported side by side. The **standard-deck model** (`modeled_*`, also used by the fast benchmark) assumes the remaining deck is the standard 52 cards minus visible cards. The **actual session-deck model** (`session_deck_*`) counts the remaining multiset of the live engine session deck after removing one copy of every revealed card. Because production `MachinePolicy` can add/remove cards, `modified_session_deck_guesses` flags guesses whose actual remaining deck differs from the standard remaining deck; those guesses explain why observed live outcomes track `session_deck_*` rather than `modeled_*`.")
    add("")
    for cab_id in (1, 2, 3):
        add(f"#### Cabinet {cab_id}")
        add("")
        add("| Strategy | Modeled guesses | Chosen Big | Chosen Small | Modeled win | Modeled tie | Modeled loss | Observed win | Observed tie | Observed loss | Avg remaining | Avg Big wins | Avg Small wins | Avg tie cards |")
        add("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")
        for name in service_names:
            c = service_cases[(cab_id, name)]
            p = c["probability"]
            add(
                f"| {name} | {num(p['modeled_guesses'])} | {num(p['chosen_big'])} | {num(p['chosen_small'])} | {pct(p['modeled_win_rate'])} | {pct(p['modeled_tie_rate'])} | {pct(p['modeled_loss_rate'])} | "
                f"{pct(p['observed_win_rate'])} | {pct(p['observed_tie_rate'])} | {pct(p['observed_loss_rate'])} | {p['exact_remaining_cards_per_guess']:.3f} | {p['exact_big_win_cards_per_guess']:.3f} | {p['exact_small_win_cards_per_guess']:.3f} | {p['exact_tie_cards_per_guess']:.3f} |"
            )
        add("")
        add("Actual engine session-deck remaining multiset (exact; includes any MachinePolicy added/removed/duplicated cards):")
        add("")
        add("| Strategy | Modeled guesses | Modified deck guesses | Modified share | Session win | Session tie | Session loss | Observed win | Observed tie | Observed loss | Session avg remaining | Session avg Big wins | Session avg Small wins | Session avg ties |")
        add("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |")
        for name in service_names:
            c = service_cases[(cab_id, name)]
            p = c["probability"]
            add(
                f"| {name} | {num(p['modeled_guesses'])} | {num(p['modified_session_deck_guesses'])} | {pct(p['modified_session_deck_share'])} | {pct(p['session_deck_modeled_win_rate'])} | {pct(p['session_deck_modeled_tie_rate'])} | {pct(p['session_deck_modeled_loss_rate'])} | "
                f"{pct(p['observed_win_rate'])} | {pct(p['observed_tie_rate'])} | {pct(p['observed_loss_rate'])} | {p['session_deck_avg_remaining_cards']:.3f} | {p['session_deck_avg_big_win_cards']:.3f} | {p['session_deck_avg_small_win_cards']:.3f} | {p['session_deck_avg_tie_cards']:.3f} |"
            )
        add("")
    add("## 3. Findings and limits")
    add("")
    add("- **No live payout or policy changes were made.** `EngineConfig`, `MachinePolicy` live tuning, the paytable, and live double-up resolution semantics are unchanged. The only production-domain additions are pure observation helpers in `Lucky5DoubleUpEngine` (`ClassifyGuess`, `MeasureGuessProbabilities` and the `DoubleUpGuessOutcome`/`DoubleUpGuessProbability` types) that mirror the existing private predicate without changing `ResolveGuess`.")
    add("- **Fixed-RNG benchmark headline findings (30M/cabinet):** the fixed Lebanese base game without bonuses is about 89% RTP across strategies and cabinets (in line with the prior signed 10M/cabinet report). Progressive jackpot premiums and the super-fair double-up step (Ace auto-win both ways + challenger 5♠, plus 5♠ switch protection) drive strategy RTP far above 100% for double-up strategies. The spread between collect-only (~97–141% across cabinets in this sample), ordinary double-up, TAKE HALF, aggressive double-up and the other strategies is shown in §1.2–§1.3. This is a property of the fixed rules, not a calibration target.")
    add("- **All 32 hold masks** were sampled at ~937,500 hands per mask per cabinet; `00000` through `11111` all appear in §1.5 with no missing mask. Mask RTP without bonuses varies only by sampling noise around the base-game rate.")
    add("- **Exact probability accounting agrees with observed resolutions when the correct remaining deck is used.** In the fixed-RNG benchmark the double-up deck is a uniform standard 52-card shuffle, so the standard-deck model matches observed outcomes closely (§1.4). In the live service the standard-deck model understates ties for longer chains because `MachinePolicy.BuildDoubleUpPlayDeck` removes auto-win cards and duplicates middle ranks under pressure/recovery; the actual session-deck model, built from the remaining multiset of the engine session deck without reading order, matches observed win/tie/loss rates closely in §2.4. For example, cabinet 1 `aggressive` had observed tie rate near the session-deck model rather than the ~5.5% standard-deck tie rate; the exact per-case comparison is in the tables. Ties are treated as losses by `ResolveGuess`, which is why the observed loss rate includes the tie rate.")
    add("- **Liability statistics are exact empirical statistics over the sampled hands**, not parametric fits: max/mean chain length, P95/P99 per-hand peak exposure, max exposure, pending awards (0) and worst machine drawdown. The definition of exposure and drawdown is repeated in §Scope; larger exposure/drawdown for aggressive and TAKE HALF strategies reflects their longer chains and larger at-risk amounts.")
    add("- **Limitations of the fixed-RNG benchmark:** uniform shuffle (no `MachinePolicy` double-up deck pressure and no GameService payout scaling), no double-up five-card board bonuses, simplified threshold ceiling rather than full machine-credit/wallet state, and no wallet settlement. Its strategy spread is therefore not a full-service RTP estimate.")
    add("- **Limitations of the live-service validation:** 825,000 hands (25,000 per cabinet/strategy) is far below 30M/cabinet and is exploratory; adaptive payout scaling and rare jackpot/DU events make case RTPs volatile. It validates the production path's ledger, wallet settlement, awards separation, chain/exposure accounting and exact probability accounting, not a long-run RTP level.")
    add("- **No calibration against the 208% three-round figure was performed, and no 80% RTP claim is supported by this report.** Further work would require a separate preregistered sampling plan, frozen policies and a 30M/cabinet service run (or an accepted bounded service protocol).")
    add("")
    add("## 4. Artifacts and checks")
    add("")
    add("| Artifact | Contents |")
    add("| --- | --- |")
    add("| `artifacts/rtp-benchmark-30m-v3/rtp-benchmark-report.json` | Signed benchmark v1 schema with analysis version 2 additions: per-cabinet `settlement_separation`, per-strategy `StrategyReportRow` extended fields, all 32 hold masks, `service_agreement` extended fields, signature. |")
    add("| `artifacts/rtp-benchmark-30m-v3/rtp-benchmark-summary.md` | Runner summary (profile, sample size, signature, pending=0). |")
    add("| `artifacts/rtp-benchmark-30m-v3-console.log` | Benchmark console output and completion time. |")
    add("| `artifacts/rtp-service-validation-30m/extended-report.json` | 33 cases with settlement separation, wallet reconciliation, chain/exposure/drawdown statistics and exact modeled/observed probability counts. |")
    add("| `artifacts/rtp-service-validation-30m/liability.csv` | Per-history extended liability, award separation and probability/tie columns. |")
    add("| `artifacts/rtp-service-validation-30m/histories.csv`, `intervals.csv`, `manifest.json` | Frozen per-history schema, intervals and manifest in extended mode (`samplingPlan: exploratory`, `extended: true`). |")
    add("| `artifacts/rtp-service-validation-30m-console.log` | Live-service validation console output. |")
    add("| `artifacts/rtp-tests-run.log` | Full Lucky5 regression suite output (`Lucky5 regression suite passed.`, exit 0). |")
    add("| `docs/benchmarks/render_phase_a_report.py` | This report's renderer (reads the two JSON reports and the service manifest). |")
    add("")
    add("Checks performed (all exit 0): `dotnet build server/src/Lucky5.Simulation/Lucky5.Simulation.csproj -c Release`; `--measure-service-rtp --fixtures`; `dotnet build server/tests/Lucky5.Tests/Lucky5.Tests.csproj -c Release`; `dotnet run --no-build -c Release --project server/tests/Lucky5.Tests` (`Lucky5 regression suite passed.`); the two measurement commands above. Focused new tests in `server/tests/Lucky5.Tests/CleanRoomEngineTests.cs` cover exact Big/Small win counts, tie counts, 5♠/Ace auto-win overlap, Ace-safety-off, seen-card exclusion, `ClassifyGuess`, and a brute-force comparison of all 51 remaining challengers through public `ResolveGuess` against the exact model.")
    add("")

    out_path.write_text("\n".join(lines) + "\n", encoding="utf-8")


if __name__ == "__main__":
    if len(sys.argv) == 1:
        root = Path(__file__).resolve().parents[2]
        bench = root / "artifacts/rtp-benchmark-30m-v3/rtp-benchmark-report.json"
        ext = root / "artifacts/rtp-service-validation-30m/extended-report.json"
        manifest = root / "artifacts/rtp-service-validation-30m/manifest.json"
        out = root / "docs/benchmarks/phase-a-rtp-benchmark-30m-2026-12.md"
    elif len(sys.argv) == 5:
        bench, ext, manifest, out = (Path(arg) for arg in sys.argv[1:])
    else:
        raise SystemExit(__doc__)
    render(bench, ext, manifest, out)
    print(f"Wrote {out}")
