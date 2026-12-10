using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;
using Unity.Jobs.LowLevel.Unsafe;

namespace UniBench
{
    internal static class SteadyRunner
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AfterSceneLoad()
        {
#if !UNITY_EDITOR
            string path = BenchmarkSuite.RequestPath;
            if (string.IsNullOrEmpty(path)) return;
            var response = new SteadyResponse { protocol = SteadyRequest.Version };
            try
            {
                var request = JsonUtility.FromJson<SteadyRequest>(File.ReadAllText(path));
                if (request.protocol != SteadyRequest.Version)
                    throw new InvalidDataException($"The UniBench CLI uses steady-state protocol {request.protocol}, but this player uses " +
                        $"{SteadyRequest.Version}. Use the CLI that matches the player's UniBench package.");
                if (string.IsNullOrEmpty(request.token) || !request.profile.IsValid())
                    throw new InvalidDataException("Invalid UniBench request.");
                response.token = request.token;
                StartupProbe.DescribePlayer(response.player);
                var suite = BenchmarkSuite.Build();
                if (request.command == "list")
                {
                    foreach (var benchmark in suite.Cases) response.cases.Add(benchmark.Info);
                }
                else if (request.command == "run")
                {
                    var benchmark = suite.Find(request.caseId);
                    if (request.profile.trackedMemory &&
                        (!(benchmark is IBatchBenchmark) || !response.player.development || response.player.scripts != "release"))
                        throw new InvalidDataException("Tracked memory requires a batch case in an allocation player.");
                    response.cases.Add(benchmark.Info);
                    response.frequency = Stopwatch.Frequency;
                    response.profilerEnabled = UnityEngine.Profiling.Profiler.enabled;
                    response.jobWorkers = JobsUtility.JobWorkerCount;
                    if (benchmark is FrameBenchmark frames)
                    {
                        // The player loop finishes the response after the measured frames.
                        FrameRunner.Start(frames, request.profile, response, () => Finish(path, response));
                        return;
                    }
                    if (benchmark is OperationBenchmark operation)
                    {
                        OperationRunner.Start(operation, request.profile, response, () => Finish(path, response));
                        return;
                    }
                    var batch = (IBatchBenchmark)benchmark;
                    response.allocationCounter = AllocationCounter.Probe();
                    batch.BeginLaunch();
                    try { Measure(batch, request.profile, response); }
                    finally { batch.EndLaunch(); }
                }
                else throw new InvalidDataException("Unknown benchmark command.");
            }
            catch (Exception error)
            {
                response.error = error.Message;
                UnityEngine.Debug.LogException(error);
            }
            Finish(path, response);
#endif
        }

        private static void Finish(string path, SteadyResponse response)
        {
            try
            {
                File.WriteAllText(path + ".tmp", JsonUtility.ToJson(response));
                File.Move(path + ".tmp", path + ".result");
                Application.Quit(response.error.Length == 0 ? 0 : 2);
            }
            catch (Exception error)
            {
                UnityEngine.Debug.LogException(error);
                Application.Quit(2);
            }
        }

        private static void Measure(IBatchBenchmark benchmark, SteadyProfile profile, SteadyResponse data)
        {
            data.timerReadTicks = new long[101];
            for (int i = 0; i < data.timerReadTicks.Length; i++)
            {
                long first = Stopwatch.GetTimestamp();
                data.timerReadTicks[i] = Stopwatch.GetTimestamp() - first;
            }
            var sorted = (long[])data.timerReadTicks.Clone();
            Array.Sort(sorted);
            data.targetTicks = Math.Max((long)Math.Ceiling(profile.targetMs * (double)data.frequency / 1000),
                100 * Math.Max(1, sorted[sorted.Length / 2]));
            int pilotCount = Calibrate(benchmark, data.targetTicks, 1, data.pilot);
            long warmupTicks = 0;
            long minimumTicks = (long)Math.Ceiling(profile.warmupMs * (double)data.frequency / 1000);
            long budgetTicks = SteadyProfile.WarmupBudgetMs * data.frequency / 1000;
            // Workload ticks exclude per-batch setup. The wall-clock limit keeps expensive setup from
            // stretching warmup toward the host's process timeout. Stopping on it leaves the launch unstable.
            var wall = Stopwatch.StartNew();
            do
            {
                var batch = benchmark.RunBatch(pilotCount);
                data.warmup.Add(batch);
                warmupTicks += batch.ticks;
                data.unstable = data.warmup.Count < profile.warmupBatches ||
                    warmupTicks < minimumTicks || Drifting(data.warmup);
            } while (data.unstable && warmupTicks < budgetTicks &&
                data.warmup.Count < SteadyProfile.MaxWarmupBatches &&
                wall.ElapsedMilliseconds < SteadyProfile.WarmupWallLimitMs);

            // Tiered compilation can change throughput after the first calibration.
            data.invocations = Calibrate(benchmark, data.targetTicks, pilotCount, data.confirmation);
            data.targetReached = data.confirmation[data.confirmation.Count - 1].ticks >= data.targetTicks;
            // A full collection before each recorded batch. Calibration and warmup skip it: they can run
            // hundreds of batches, and a collection over a large game heap can take tens of milliseconds.
            for (int i = 0; i < 3; i++) data.harness.Add(benchmark.RunBatch(data.invocations, empty: true, collect: true));
            if (profile.trackedMemory) data.trackedMemoryDeltaBytes = new long[profile.measuredBatches];
            using var trackedMemory = profile.trackedMemory ? new TrackedMemorySamples(data.trackedMemoryDeltaBytes) : null;
            for (int i = 0; i < profile.measuredBatches; i++)
                data.measured.Add(benchmark.RunBatch(data.invocations, collect: true, trackedMemory: trackedMemory));
        }

        private static int Calibrate(IBatchBenchmark benchmark, long target, int count, List<Batch> attempts)
        {
            long spentTicks = 0;
            long budgetTicks = SteadyProfile.PilotBudgetMs * Stopwatch.Frequency / 1000;
            var wall = Stopwatch.StartNew();
            while (true)
            {
                var batch = benchmark.RunBatch(count);
                attempts.Add(batch);
                spentTicks += batch.ticks;
                if (batch.ticks >= target || count == SteadyProfile.MaxInvocations ||
                    spentTicks >= budgetTicks || wall.ElapsedMilliseconds >= SteadyProfile.WarmupWallLimitMs) return count;
                count *= 2;
            }
        }

        private static bool Drifting(List<Batch> batches)
        {
            int n = batches.Count;
            long earlier = Median3(batches[n-6].ticks, batches[n-5].ticks, batches[n-4].ticks);
            long later = Median3(batches[n-3].ticks, batches[n-2].ticks, batches[n-1].ticks);
            return earlier == 0 || Math.Abs((double)later - earlier) > 0.10 * earlier;
        }

        private static long Median3(long a, long b, long c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
    }
}
