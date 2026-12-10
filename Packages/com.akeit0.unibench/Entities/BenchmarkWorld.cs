using System;
using System.Collections.Generic;
using Unity.Core;
using Unity.Entities;

namespace UniBench.Entities
{
    // A private World that updates only the listed systems with a fixed time step. Each Tick runs one
    // World.Update and completes every job it scheduled, so a measured tick includes the work and not
    // only its scheduling. Use Setup to advance one world throughout a launch and dispose it in teardown.
    // List every system the measured systems depend on, such as entity command buffer systems. Mark the
    // systems [DisableAutoCreation] so the default world does not also create them.
    public sealed class BenchmarkWorld : IDisposable
    {
        private readonly float deltaTime;
        private double elapsed;

        public BenchmarkWorld(string name, float deltaTime, params Type[] systems)
        {
            if (!(deltaTime > 0)) throw new ArgumentOutOfRangeException(nameof(deltaTime));
            if (systems == null || systems.Length == 0) throw new ArgumentException("List at least one system.", nameof(systems));
            this.deltaTime = deltaTime;
            World = new World(name, WorldFlags.Simulation);
            DefaultWorldInitialization.AddSystemsToRootLevelSystemGroups(World, (IReadOnlyList<Type>)systems);
        }

        public World World { get; }
        public EntityManager EntityManager => World.EntityManager;
        public long Ticks { get; private set; }

        public BenchmarkWorld Tick()
        {
            elapsed += deltaTime;
            World.SetTime(new TimeData(elapsed, deltaTime));
            World.Update();
            World.EntityManager.CompleteAllTrackedJobs();
            Ticks++;
            return this;
        }

        public void Dispose()
        {
            if (World.IsCreated) World.Dispose();
        }

        public override string ToString() => "ticks=" + Ticks;
    }
}
