namespace UniBench.Cli;

internal static class Statistics
{
    // Hyndman–Fan type 7 (linear interpolation between order statistics), the default of R and NumPy.
    // The median is the usual midpoint for an even count.
    internal static double Quantile(IReadOnlyCollection<double> values, double probability)
    {
        if (values.Count == 0) throw new InvalidDataException("A quantile needs at least one value.");
        if (probability is < 0 or > 1 || double.IsNaN(probability)) throw new ArgumentOutOfRangeException(nameof(probability));
        double[] sorted = values.Order().ToArray();
        double h = (sorted.Length - 1) * probability;
        int low = (int)Math.Floor(h);
        if (low + 1 >= sorted.Length) return sorted[^1];
        return sorted[low] + (h - low) * (sorted[low + 1] - sorted[low]);
    }
}
