using UniBench;
using UniBench.Entities;
using Unity.Burst;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace UniBenchSamples.Entities
{
    public struct Position : IComponentData { public float3 Value; }
    public struct Velocity : IComponentData { public float3 Value; }

    // DisableAutoCreation keeps the system out of the default world. Only the benchmark world runs it.
    [BurstCompile, DisableAutoCreation]
    public partial struct MoveSystem : ISystem
    {
        [BurstCompile]
        public void OnUpdate(ref SystemState state) =>
            new MoveJob { DeltaTime = SystemAPI.Time.DeltaTime }.ScheduleParallel();
    }

    [BurstCompile]
    public partial struct MoveJob : IJobEntity
    {
        public float DeltaTime;
        private void Execute(ref Position position, in Velocity velocity) => position.Value += velocity.Value * DeltaTime;
    }

    public static class CrowdBenchmark
    {
        private const int Count = 10000;
        private const float DeltaTime = 0.25f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register()
        {
            if (BenchmarkSuite.IsRequested) BenchmarkSuite.Configure += Configure;
        }

        private static void Configure(BenchmarkSuite suite) =>
            suite.Case("entities.crowd.move/v1", parameters: "entities=10000,dt=0.25", unit: "tick")
                .Setup(Create)
                .Teardown(world => world.Dispose())
                .Measure(world => world.Tick())
                .Validate(Moved);

        private static BenchmarkWorld Create()
        {
            var world = new BenchmarkWorld("UniBench crowd", DeltaTime, typeof(MoveSystem));
            var manager = world.EntityManager;
            var entities = manager.CreateEntity(manager.CreateArchetype(typeof(Position), typeof(Velocity)), Count,
                Unity.Collections.Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                manager.SetComponentData(entities[i], new Position { Value = new float3(i, 0, 0) });
                manager.SetComponentData(entities[i], new Velocity { Value = new float3(0, 1, i % 4) });
            }
            entities.Dispose();
            return world;
        }

        // Velocities and the time step are exact binary fractions, so every tick is exact in float arithmetic.
        private static bool Moved(BenchmarkWorld world)
        {
            float travelled = world.Ticks * DeltaTime;
            var query = world.EntityManager.CreateEntityQuery(typeof(Position), typeof(Velocity));
            var positions = query.ToComponentDataArray<Position>(Unity.Collections.Allocator.Temp);
            var velocities = query.ToComponentDataArray<Velocity>(Unity.Collections.Allocator.Temp);
            bool valid = positions.Length == Count;
            for (int i = 0; valid && i < positions.Length; i++)
            {
                float3 start = positions[i].Value - velocities[i].Value * travelled;
                valid = start.y == 0 && start.z == 0 && start.x == math.round(start.x);
            }
            positions.Dispose();
            velocities.Dispose();
            query.Dispose();
            return valid;
        }
    }
}
