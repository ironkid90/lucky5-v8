namespace Lucky5.Infrastructure.Services;

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Lucky5.Application.Dtos;

internal static class CabinetCommandTelemetry
{
    internal static readonly ActivitySource Traces = new("Lucky5.Cabinet");
    private static readonly Meter Meter = new("Lucky5.Cabinet");
    private static readonly Counter<long> Commands = Meter.CreateCounter<long>("lucky5.cabinet.commands");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("lucky5.cabinet.command.duration", "ms");

    internal static void Record(Activity? span, CabinetCommandDto command, CabinetCommandResultDto result, long started)
    {
        var tags = new TagList
        {
            { "cabinet.action", result.Status == "invalid" ? "invalid" : command.CommandType },
            { "cabinet.status", result.Status }
        };
        Commands.Add(1, tags);
        Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tags);
        span?.SetTag("cabinet.command_id", command.CommandId);
        span?.SetTag("cabinet.machine_id", command.MachineId);
        span?.SetTag("cabinet.round_id", result.Snapshot?.Hand.RoundId);
        span?.SetTag("cabinet.phase", result.Snapshot?.GameState);
        span?.SetTag("cabinet.state_version", result.StateVersion);
        span?.SetTag("cabinet.error_code", result.Error?.Code);
    }
}
