using System;
using System.Collections;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.SceneManagement;

namespace UniBench
{
    // Drives a frame case from Unity's player loop. Timestamps bracket every top-level phase, so a
    // frame sample is main-thread time from the start of the first phase to the end of the last.
    // Time between frames, such as a vsync wait outside the loop, is excluded. A phase's time adds up
    // every run in the frame. Each duration rounds to the player's Stopwatch tick independently.
    internal sealed class FrameRunner
    {
        private enum State { Loading, Setup, Warmup, Measuring, Done }

        private struct PhaseStart { }
        private struct PhaseEnd { }

        private readonly FrameBenchmark benchmark;
        private readonly SteadyProfile profile;
        private readonly FrameResponse response;
        private readonly Action finish;
        private readonly AsyncOperation loading;
        private readonly ExceptionWatch exceptions = new ExceptionWatch();
        private State state;
        private IEnumerator setup;
        private long[] starts, elapsed;
        private int[] runs;
        private long frameStart, previousEnd;
        private int phases, fixedPhase = -1, warmed, frame, gcAtStart;

        private FrameRunner(FrameBenchmark benchmark, SteadyProfile profile, FrameResponse response, Action finish)
        {
            this.benchmark = benchmark;
            this.profile = profile;
            this.response = response;
            this.finish = finish;
            // A fixed simulated step makes every frame advance the same game time on every machine.
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            Time.captureDeltaTime = benchmark.DeltaTime > 0 ? benchmark.DeltaTime : Time.fixedDeltaTime;
            // Unity rounds the captured step. Matching the fixed step to it keeps one fixed update per frame.
            if (!(benchmark.DeltaTime > 0)) Time.fixedDeltaTime = Time.captureDeltaTime;
            var data = response.frames;
            data.scope = benchmark.Info.scope;
            data.warmupFrames = profile.warmupFrames;
            if (benchmark.SceneIndex >= 0) loading = SceneManager.LoadSceneAsync(benchmark.SceneIndex, LoadSceneMode.Single);
            else if (!string.IsNullOrEmpty(benchmark.SceneName)) loading = SceneManager.LoadSceneAsync(benchmark.SceneName, LoadSceneMode.Single);
            if ((benchmark.SceneIndex >= 0 || !string.IsNullOrEmpty(benchmark.SceneName)) && loading == null)
                throw new ArgumentException("Cannot load the benchmark scene. Add it to the build's scene list.");
            Install();
        }

        internal static void Start(FrameBenchmark benchmark, SteadyProfile profile, FrameResponse response, Action finish) =>
            new FrameRunner(benchmark, profile, response, finish);

        private void Install()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var top = (PlayerLoopSystem[])loop.subSystemList.Clone();
            phases = top.Length;
            starts = new long[phases];
            elapsed = new long[phases];
            runs = new int[phases];
            var data = response.frames;
            data.phases = new string[phases];
            data.frameTicks = new long[profile.frames];
            data.phaseTicks = new long[profile.frames * phases];
            data.gen0Collections = new int[profile.frames];
            data.fixedSteps = new int[profile.frames];
            data.betweenFrameTicks = new long[profile.frames];
            for (int i = 0; i < phases; i++)
            {
                int index = i;
                data.phases[i] = top[i].type != null ? top[i].type.Name : "Phase" + i;
                if (data.phases[i] == "FixedUpdate") fixedPhase = i;
                var inner = top[i].subSystemList ?? new PlayerLoopSystem[0];
                var wrapped = new PlayerLoopSystem[inner.Length + 2];
                Array.Copy(inner, 0, wrapped, 1, inner.Length);
                wrapped[0] = new PlayerLoopSystem
                {
                    type = typeof(PhaseStart),
                    // A phase such as FixedUpdate can run several times in a frame, or not at all.
                    updateDelegate = () =>
                    {
                        if (index == 0) BeginFrame();
                        runs[index]++;
                        starts[index] = Stopwatch.GetTimestamp();
                    }
                };
                wrapped[wrapped.Length - 1] = new PlayerLoopSystem
                {
                    type = typeof(PhaseEnd),
                    updateDelegate = () =>
                    {
                        elapsed[index] += Stopwatch.GetTimestamp() - starts[index];
                        if (index == phases - 1) EndFrame();
                    }
                };
                top[i].subSystemList = wrapped;
            }
            if (data.scope != "Frame" && Array.IndexOf(data.phases, data.scope) < 0)
                throw new ArgumentException($"This player loop has no {data.scope} phase. Phases: {string.Join(", ", data.phases)}.");
            loop.subSystemList = top;
            PlayerLoop.SetPlayerLoop(loop);
        }

        private bool deltaChangedAtStart, settingsChangedAtStart;

        private void StartMeasuring()
        {
            float delta = Time.captureDeltaTime;
            if (!(delta > 0) || float.IsInfinity(delta)) throw new InvalidOperationException("Frame measurement requires a finite, positive captured frame duration.");
            response.frames.simulatedDeltaTime = delta;
            state = State.Measuring;
        }

        private void BeginFrame()
        {
#if UNITY_IOS && !UNITY_EDITOR
            if (state == State.Measuring && frame == 0) response.thermalStateBefore = SteadyRunner.ReadThermalState();
#endif
            if (state == State.Measuring)
            {
                if (frame == 0) SteadyRunner.CaptureSettings(response);
                settingsChangedAtStart = !SteadyRunner.SettingsMatch(response);
            }
            deltaChangedAtStart = state == State.Measuring && response.frames.simulatedDeltaTime != Time.captureDeltaTime;
            Array.Clear(elapsed, 0, phases);
            Array.Clear(runs, 0, phases);
            gcAtStart = GC.CollectionCount(0);
            frameStart = Stopwatch.GetTimestamp();
        }

        private void EndFrame()
        {
            long frameEnd = Stopwatch.GetTimestamp();
            if (state == State.Done) return;
            try
            {
                exceptions.Check(benchmark.Info.id);
                Advance(frameEnd);
                previousEnd = frameEnd;
            }
            catch (Exception error)
            {
                UnityEngine.Debug.LogException(error);
                response.error = error.Message;
                Complete();
            }
        }

        private void Advance(long frameEnd)
        {
            var data = response.frames;
            switch (state)
            {
                case State.Loading:
                    data.setupFrames++;
                    if (loading != null && !loading.isDone) return;
                    setup = benchmark.Setup == null ? null : Steps.PerFrame(benchmark.Setup());
                    state = State.Setup;
                    return;
                case State.Setup:
                    data.setupFrames++;
                    if (setup != null && setup.MoveNext()) return;
                    if (profile.warmupFrames > 0) state = State.Warmup;
                    else StartMeasuring();
                    return;
                case State.Warmup:
                    if (++warmed >= profile.warmupFrames) StartMeasuring();
                    return;
                case State.Measuring:
                    if (settingsChangedAtStart || !SteadyRunner.SettingsMatch(response))
                        throw new InvalidOperationException("Profiler or job worker settings changed during measurement.");
                    if (deltaChangedAtStart || data.simulatedDeltaTime != Time.captureDeltaTime)
                        throw new InvalidOperationException("Captured frame duration changed during measurement.");
                    data.frameTicks[frame] = frameEnd - frameStart;
                    // Engine work outside the top-level phases, such as presenting, falls in this gap.
                    data.betweenFrameTicks[frame] = previousEnd == 0 ? 0 : frameStart - previousEnd;
                    data.gen0Collections[frame] = GC.CollectionCount(0) - gcAtStart;
                    data.fixedSteps[frame] = fixedPhase < 0 ? 0 : runs[fixedPhase];
                    Array.Copy(elapsed, 0, data.phaseTicks, frame * phases, phases);
                    if (++frame < profile.frames) return;
#if UNITY_IOS && !UNITY_EDITOR
                    response.thermalStateAfter = SteadyRunner.ReadThermalState();
#endif
                    if (benchmark.Validate?.Invoke() == false) throw new InvalidOperationException("Result validation failed for " + benchmark.Info.id);
                    exceptions.Check(benchmark.Info.id);
                    Complete();
                    return;
            }
        }

        private void Complete()
        {
            exceptions.Dispose();
            state = State.Done;
            finish();
        }
    }
}
