using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace UniBench.Cli;

internal static class PairedCollection
{
    internal static async Task<(string Baseline, string Candidate)> Collect(ComparisonOptions options, CancellationToken cancel)
    {
        string baseline = await Program.ResolvePlayer(options.Baseline!);
        string candidate = await Program.ResolvePlayer(options.Candidate!);
        int seed = options.Seed ?? RandomNumberGenerator.GetInt32(int.MaxValue);
        Guid experiment = Guid.NewGuid();
        string root = Path.GetFullPath(Path.Combine(options.Out, $"compare-{experiment:N}"));
        string a = Path.Combine(root, "baseline"), b = Path.Combine(root, "candidate");
        bool suite = options.Selection.IsSuite;
        string[] ids = [options.Selection.Ids.FirstOrDefault() ?? ""];
        if (suite)
        {
            ids = await options.Selection.Discover(baseline, Path.Combine(a, "catalog"), options.Timeout, cancel);
            var candidateIds = await options.Selection.Discover(candidate, Path.Combine(b, "catalog"), options.Timeout, cancel);
            SuiteIndex.RequireSameCases(ids, candidateIds);
        }
        var gate = options.ResolveGate(null, ids.Length);
        if (suite)
        {
            SuiteIndex.Write(a, ids, experiment, "baseline", gate);
            SuiteIndex.Write(b, ids, experiment, "candidate", gate);
        }
        Console.Error.WriteLine($"Paired evidence: {root} ({ids.Length} cases, family size {gate.FamilySize}, seed {seed})");
        var seeds = new Random(seed);
        for (int i = 0; i < ids.Length; i++)
        {
            cancel.ThrowIfCancellationRequested();
            int caseSeed = suite ? seeds.Next() : seed;
            string order = BlockOrder(options.Blocks, caseSeed);
            var design = new Pairing(suite ? Guid.NewGuid() : experiment, "baseline", caseSeed, order, gate,
                suite ? experiment : null, suite ? ids.Length : null);
            var left = Arm(suite ? SuiteIndex.CaseDirectory(a, i) : a, baseline, ids[i], design, options, cancel);
            var right = Arm(suite ? SuiteIndex.CaseDirectory(b, i) : b, candidate, ids[i], design with { Arm = "candidate" }, options, cancel);
            for (int block = 0; block < order.Length; block++)
            {
                var (first, second) = order[block] == 'A' ? (left, right) : (right, left);
                if (!await first(block + 1, 2 * block + 1) || !await second(block + 1, 2 * block + 2)) break;
            }
        }
        string file = suite ? SuiteIndex.FileName : "run.json";
        return (Path.Combine(a, file), Path.Combine(b, file));
    }

    private static string BlockOrder(int blocks, int seed)
    {
        var random = new Random(seed);
        int aFirst = blocks / 2 + (blocks % 2) * random.Next(2);
        char[] order = (new string('A', aFirst) + new string('B', blocks - aFirst)).ToCharArray();
        random.Shuffle(order);
        return new string(order);
    }

    private static Func<int, int, Task<bool>> Arm(string directory, string executable, string caseId, Pairing design,
        ComparisonOptions options, CancellationToken cancel)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "run.json");
        string os = RuntimeInformation.OSDescription, arch = RuntimeInformation.ProcessArchitecture.ToString();
        if (options.Startup)
        {
            var run = new Run(Run.CurrentSchema, Program.StartupMetric, Stopwatch.Frequency, executable, os, arch, DateTimeOffset.UtcNow,
                options.Blocks, options.Timeout, options.Headless, [], Program.Version, options.Cooldown, design);
            Program.Save(path, run);
            return async (block, sequence) =>
            {
                var trial = await Startup.Measure(run, block, directory, cancel);
                run.Trials.Add(trial with { Sequence = sequence });
                Program.Save(path, run);
                cancel.ThrowIfCancellationRequested();
                if (trial.Error != null) Console.Error.WriteLine($"{design.Arm} block {block}: {trial.Error}");
                return trial.Error == null;
            };
        }
        var steady = new SteadyRun(SteadyRun.CurrentSchema, Steady.PendingMetric, executable, os, arch, DateTimeOffset.UtcNow, caseId,
            options.Profile, options.Blocks, options.Timeout, options.Headless, [], Program.Version, options.Cooldown, design);
        Program.Save(path, steady);
        return async (block, sequence) =>
        {
            var trial = await Steady.Launch("run", steady, block, directory, cancel);
            steady = Steady.Record(steady, trial with { Sequence = sequence });
            Program.Save(path, steady);
            cancel.ThrowIfCancellationRequested();
            if (trial.Error != null) Console.Error.WriteLine($"{design.Arm} block {block}: {trial.Error}");
            return trial.Error == null;
        };
    }
}
