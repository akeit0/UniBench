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
            SteadyResponse response = new CatalogResponse { protocol = SteadyRequest.Version };
            try
            {
#if UNITY_IOS
                string json = Environment.GetEnvironmentVariable("UNIBENCH_IOS_REQUEST");
#else
                string json = File.ReadAllText(path);
#endif
                var request = JsonUtility.FromJson<SteadyRequest>(json);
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
                        (!(benchmark is IBatchBenchmark) || !response.player.development || response.player.scripts != BuildSettingsMetadata.ExpectedScripts(response.player.buildSettings.managedCodeVariant)))
                        throw new InvalidDataException("Tracked memory requires a batch case in an allocation player.");
                    var header = response;
                    response = benchmark is FrameBenchmark ? (SteadyResponse)new FrameResponse() :
                        benchmark is OperationBenchmark ? new OperationResponse() : new BatchResponse();
                    response.protocol = header.protocol;
                    response.token = header.token;
                    response.player = header.player;
                    response.cases.Add(benchmark.Info);
                    response.frequency = Stopwatch.Frequency;
                    if (benchmark is FrameBenchmark frames)
                    {
                        // The player loop finishes the response after the measured frames.
                        FrameRunner.Start(frames, request.profile, (FrameResponse)response, () => Finish(path, response));
                        return;
                    }
                    if (benchmark is OperationBenchmark operation)
                    {
                        OperationRunner.Start(operation, request.profile, (OperationResponse)response, () => Finish(path, response));
                        return;
                    }
                    MeasureLaunch((IBatchBenchmark)benchmark, request.profile, (BatchResponse)response);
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

        internal static void CaptureSettings(SteadyResponse response)
        {
            response.profilerEnabled = UnityEngine.Profiling.Profiler.enabled;
            response.jobWorkers = JobsUtility.JobWorkerCount;
        }

        internal static bool SettingsMatch(SteadyResponse response) =>
            response.profilerEnabled == UnityEngine.Profiling.Profiler.enabled && response.jobWorkers == JobsUtility.JobWorkerCount;

        internal static void CheckSettings(SteadyResponse response)
        {
            if (!SettingsMatch(response))
                throw new InvalidOperationException("Profiler or job worker settings changed during measurement.");
        }

        private static void Finish(string path, SteadyResponse response)
        {
            try
            {
                File.WriteAllText(path + ".tmp", JsonUtility.ToJson(response));
#if UNITY_IOS && !UNITY_EDITOR
                File.Delete(path + ".result");
#endif
                File.Move(path + ".tmp", path + ".result");
                Application.Quit(response.error.Length == 0 ? 0 : 2);
            }
            catch (Exception error)
            {
                UnityEngine.Debug.LogException(error);
                Application.Quit(2);
            }
        }

        // One launch of a batch case: the fixture's lifetime around calibration, warmup and measurement. The
        // Editor runner calls this as well.
        internal static void MeasureLaunch(IBatchBenchmark batch, SteadyProfile profile, BatchResponse response)
        {
            using var exceptions = new ExceptionWatch();
            response.allocationCounter = AllocationCounter.Probe();
            batch.BeginLaunch();
            try { Measure(batch, profile, response); }
            finally { batch.EndLaunch(); }
            exceptions.Check(batch.Info.id);
        }

        private static void Measure(IBatchBenchmark benchmark, SteadyProfile profile, BatchResponse data)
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
            int budgetMs = Math.Max(SteadyProfile.WarmupBudgetMs, 2 * profile.warmupMs);
            long budgetTicks = budgetMs * data.frequency / 1000;
            int wallLimitMs = Math.Max(SteadyProfile.WarmupWallLimitMs, 2 * budgetMs);
            // Workload ticks exclude per-batch setup. The wall-clock limit keeps expensive setup from
            // stretching warmup toward the host's process timeout. Stopping on it leaves the launch unstable.
            var wall = Stopwatch.StartNew();
            do
            {
                var batch = benchmark.RunBatch(pilotCount);
                data.warmup.Add(batch);
                warmupTicks += batch.ticks;
                data.unstable = profile.WarmupUnstable(data.warmup, warmupTicks, data.frequency);
            } while (data.unstable && warmupTicks < budgetTicks &&
                data.warmup.Count < SteadyProfile.MaxWarmupBatches &&
                wall.ElapsedMilliseconds < wallLimitMs);

            // Tiered compilation can change throughput after the first calibration.
            data.invocations = Calibrate(benchmark, data.targetTicks, pilotCount, data.confirmation);
            data.targetReached = data.confirmation[data.confirmation.Count - 1].ticks >= data.targetTicks;
            // A full collection before each recorded batch. Calibration and warmup skip it: they can run
            // hundreds of batches, and a collection over a large game heap can take tens of milliseconds.
            for (int i = 0; i < 3; i++) data.harness.Add(benchmark.RunBatch(data.invocations, empty: true, collect: true));
            if (profile.trackedMemory) data.trackedMemoryDeltaBytes = new long[profile.measuredBatches];
            using var trackedMemory = profile.trackedMemory ? new TrackedMemorySamples(data.trackedMemoryDeltaBytes) : null;
#if UNITY_IOS && !UNITY_EDITOR
            data.thermalStateBefore = ReadThermalState();
#endif
            // RunBatch observes settings inside the fixture lifetime, immediately outside the timed loop.
            bool captured = false;
            void ObserveSettings()
            {
                if (captured) CheckSettings(data);
                else
                {
                    CaptureSettings(data);
                    captured = true;
                }
            }
            Action observe = ObserveSettings;
            for (int i = 0; i < profile.measuredBatches; i++)
                data.measured.Add(benchmark.RunBatch(data.invocations, collect: true, trackedMemory: trackedMemory, observeSettings: observe,
                    compareArray: i == profile.measuredBatches - 1 && benchmark.Info.group.Length > 0 &&
                        !benchmark.Info.validationRule.StartsWith("rule:", StringComparison.Ordinal)));
#if UNITY_IOS && !UNITY_EDITOR
            data.thermalStateAfter = ReadThermalState();
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        [System.Runtime.InteropServices.DllImport("__Internal")]
        private static extern int UniBenchGetThermalState();

        internal static string ReadThermalState() => UniBenchGetThermalState() switch
        {
            0 => "nominal", 1 => "fair", 2 => "serious", 3 => "critical", _ => "unknown"
        };
#endif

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
    }
}
