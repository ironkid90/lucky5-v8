namespace Lucky5.Domain.Game.CleanRoom;

using Lucky5.Domain.Entities;

public static class ProgressivePools
{
	/// <summary>
	/// Applies per-round jackpot contributions. Only the currently-starred
	/// Four-of-a-Kind jackpot (slot 0 -> A, slot 1 -> B) accrues this round;
	/// the other side is frozen. Full House and Straight Flush jackpots
	/// always accrue because they have no A/B split.
	/// </summary>
	public static void Contribute(MachineLedgerState ledger, EngineConfig cfg, int activeFourOfAKindSlot)
	{
		// 4 OF A KIND: Only the active slot (marked with red * on the cabinet) increases.
		// The two slots (A and B) alternate randomly each round.
		// Fixed increment of 500 per round, capped at 99,999.
		if (activeFourOfAKindSlot == 0)
		{
			ledger.JackpotFourOfAKindA = Math.Min(ledger.JackpotFourOfAKindA + cfg.JackpotFourOfAKindContribution, cfg.JackpotFourOfAKindCap);
		}
		else
		{
			ledger.JackpotFourOfAKindB = Math.Min(ledger.JackpotFourOfAKindB + cfg.JackpotFourOfAKindContribution, cfg.JackpotFourOfAKindCap);
		}

		// FULL HOUSE: Fixed increment of 300 per round.
		// Cap scales with the armed rank (Aces = 20M, Deuces = ~1.4M).
		var fhCap = cfg.GetFullHouseCapForRank(ledger.JackpotFullHouseRank);
		ledger.JackpotFullHouse = Math.Min(ledger.JackpotFullHouse + cfg.JackpotFullHouseContribution, fhCap);

		// STRAIGHT FLUSH: Fixed increment of 800 per round. Capped at 9,999,999.
		ledger.JackpotStraightFlush = Math.Min(ledger.JackpotStraightFlush + cfg.JackpotStraightFlushContribution, cfg.JackpotStraightFlushCap);

		// KENT: Fixed increment of 200 per round. Capped at 5,000,000.
		ledger.JackpotKent = Math.Min(ledger.JackpotKent + cfg.JackpotKentContribution, cfg.JackpotKentCap);
	}

}
