using System.Diagnostics;
using System.Text.Json;

namespace UniBench.Cli;

internal sealed class MeasurementBudget(int seconds)
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private TimeSpan Remaining => TimeSpan.FromSeconds(seconds) - clock.Elapsed;
    internal bool Expired => Remaining <= TimeSpan.Zero;
    internal bool Fits(double forecastSeconds) => forecastSeconds <= Remaining.TotalSeconds;

    internal string? CooldownLimit(long launches, int cooldownMs)
    {
        double secondsNeeded = launches * (cooldownMs / 1000d);
        return cooldownMs > 0 && !Fits(secondsNeeded)
            ? FormattableString.Invariant($"The {launches} required cooldowns alone need {secondsNeeded:G8} seconds, exceeding the remaining wall-time budget. No measurements collected.")
            : null;
    }

    internal void Arm(CancellationTokenSource source)
    {
        var remaining = Remaining;
        if (remaining <= TimeSpan.Zero) source.Cancel();
        else source.CancelAfter(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)));
    }

    internal int Report(bool json)
    {
        string reason = $"The {seconds}-second wall-time budget expired. Partial runs are retained.";
        Console.Error.WriteLine(reason);
        if (json) Console.WriteLine(JsonSerializer.Serialize(new { verdict = "insufficient", reason }, Program.Json));
        return ExitCodes.Undecided;
    }
}
