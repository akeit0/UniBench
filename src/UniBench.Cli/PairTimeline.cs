using System.Text;

namespace UniBench.Cli;

internal sealed record BlockTiming(int Block, string Order, double Baseline, double Candidate)
{
    public double ChangePercent => 100 * (Candidate / Baseline - 1);
}

internal sealed record HalfMedians(double First, double Last)
{
    public double ChangePercent => 100 * (Last / First - 1);
}

internal sealed record PairTimeline(BlockTiming[] Blocks, int BlocksPerHalf, HalfMedians? Baseline, HalfMedians? Candidate)
{
    internal static PairTimeline Create(double[] baseline, double[] candidate, string order)
    {
        var blocks = new BlockTiming[order.Length];
        for (int i = 0; i < blocks.Length; i++)
            blocks[i] = new(i + 1, order[i] == 'A' ? "AB" : "BA", baseline[i], candidate[i]);

        int half = order.Length / 2;
        HalfMedians? Halves(double[] values) => half == 0 ? null :
            new(Steady.Median(values[..half]), Steady.Median(values[^half..]));
        return new(blocks, half, Halves(baseline), Halves(candidate));
    }

    internal string Format(string unit)
    {
        var output = new StringBuilder();
        output.AppendLine();
        output.AppendLine("Paired launch order (A = baseline, B = candidate)");
        output.AppendLine();
        output.AppendLine($"| Block | Order | Baseline ({Markdown.Escape(unit)}) | Candidate ({Markdown.Escape(unit)}) | Change |");
        output.AppendLine("|---:|:---:|---:|---:|---:|");
        foreach (var row in Blocks)
            output.AppendLine(FormattableString.Invariant(
                $"| {row.Block} | {row.Order} | {row.Baseline:G6} | {row.Candidate:G6} | {row.ChangePercent:+0.00;-0.00;0.00}% |"));
        if (Baseline != null && Candidate != null)
        {
            output.AppendLine();
            output.AppendLine($"Median per arm, first and last halves ({BlocksPerHalf} blocks per half):");
            void Arm(string name, HalfMedians arm) => output.AppendLine(FormattableString.Invariant(
                $"- {name}: {arm.First:G6} → {arm.Last:G6} {unit} ({arm.ChangePercent:+0.00;-0.00;0.00}%)"));
            Arm("Baseline", Baseline);
            Arm("Candidate", Candidate);
        }
        return output.ToString();
    }
}
