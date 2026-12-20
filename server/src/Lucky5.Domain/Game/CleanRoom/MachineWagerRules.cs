namespace Lucky5.Domain.Game.CleanRoom;

using Lucky5.Domain.Entities;

public static class MachineWagerRules
{
    public const string Version = "lucky5.online.v1";

    public static bool IsAllowedStake(Machine machine, decimal amount, decimal available)
    {
        if (amount <= 0 || amount != decimal.Truncate(amount) || amount > available)
            return false;
        if (available < machine.MinBet)
            return amount == decimal.Truncate(available);
        return amount >= machine.MinBet && amount <= machine.MaxBet
            && (amount == machine.MinBet || amount == machine.MaxBet
                || (machine.BetIncrement > 0 && (amount - machine.MinBet) % machine.BetIncrement == 0));
    }

    public static decimal DrawAnte(decimal stake, decimal remainingCredits)
        => Math.Min(stake, Math.Max(0m, remainingCredits));
}
