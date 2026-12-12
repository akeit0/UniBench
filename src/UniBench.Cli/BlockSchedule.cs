namespace UniBench.Cli;

internal static class BlockSchedule
{
    internal static string Create(int blocks, int seed)
    {
        var random = new Random(seed);
        int aFirst = blocks / 2 + (blocks % 2) * random.Next(2);
        char[] order = (new string('A', aFirst) + new string('B', blocks - aFirst)).ToCharArray();
        random.Shuffle(order);
        return new string(order);
    }
}
