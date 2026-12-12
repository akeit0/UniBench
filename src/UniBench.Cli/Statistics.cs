using Perfolizer.Mathematics.QuantileEstimators;
using Pragmastat;

namespace UniBench.Cli;

internal static class Statistics
{
    internal static double RelativeMad(double[] values)
    {
        double median = Quantile(values, 0.5);
        return 100 * Quantile(values.Select(v => Math.Abs(v - median)).ToArray(), 0.5) / median;
    }

    // Hyndman–Fan type 7 (linear interpolation between order statistics), the default of R and NumPy.
    // The median is the usual midpoint for an even count.
    internal static double Quantile(IReadOnlyList<double> values, double probability)
    {
        if (values.Count == 0) throw new InvalidDataException("A quantile needs at least one value.");
        if (probability is < 0 or > 1 || double.IsNaN(probability)) throw new ArgumentOutOfRangeException(nameof(probability));
        var sample = new Sample(values);
        return SimpleQuantileEstimator.Instance.Quantile(sample, probability).NominalValue;
    }
}
