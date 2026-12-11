using System;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class ActionExecutionTests
    {
        private sealed class Counter : IModel { internal int Value; }
        private sealed class CounterSystem : EntitySystem<Counter>
        {
            internal CounterSystem(GameplayContext context) : base(context) { }
            protected override void Tick(Entity entity, Counter value, float deltaTime) => value.Value++;
        }
        private sealed class CountTicks : ISystem
        {
            public int Count { get; private set; }
            public void Tick(float deltaTime) => Count++;
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Scheduled_prediction_is_per_entry_and_respects_mode_denials(bool deny)
        {
            var context = new GameplayContext(mode: GameplayContextMode.Prediction);
            var schedule = new SystemSchedule();
            var predicted = new CountTicks();
            var ordinary = new CountTicks();
            schedule.Every(TimeSpan.FromSeconds(1), predicted, Prediction.Local);
            schedule.EveryTick(ordinary);
            var policy = new PredictionPolicy(_ => true);
            if (deny) policy.DenySystem<CountTicks>();
            context.World.Prediction.Begin(policy, 60, false);
            try { schedule.Tick(context.Simulation, 60, 60); }
            finally { context.World.Prediction.End(); }
            Assert.That(predicted.Count, Is.EqualTo(deny ? 0 : 1));
            Assert.That(ordinary.Count, Is.Zero);
        }

        private sealed class SpawnSystem : ISystem
        {
            private readonly World _world;
            internal SpawnSystem(World world) => _world = world;
            public void Tick(float deltaTime) => _world.Spawn(1);
        }
        [Test]
        public void Multiple_instances_of_the_same_system_have_distinct_automatic_creation_scopes()
        {
            var context = new GameplayContext(); var one = new SpawnSystem(context.World); var two = new SpawnSystem(context.World);
            var server = new PredictionServer(context, delta => { context.Simulation.Tick(one, delta); context.Simulation.Tick(two, delta); });
            server.Step();
            var outgoing = new ReplicationPolicy(_ => true).Allow(NetworkCodecs.Kind);
            var bytes = new ReplicationPublisher(context, outgoing).Capture().ToBytes();
            Assert.That(ReplicationSnapshot.FromBytes(bytes, outgoing).EntityCount, Is.EqualTo(2));
        }
        [Test]
        public void Recorded_rule_scopes_do_not_allocate_in_steady_state_without_events_or_randomness()
        {
            var context = new GameplayContext();
            context.Simulation.Run(() => { for (var index = 0; index < 32; index++) context.World.Spawn(1).Add(new Counter()); });
            var system = new CounterSystem(context);
            var server = new PredictionServer(context, delta => context.Simulation.Tick(system, delta));
            for (var index = 0; index < 100; index++) server.Step();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var index = 0; index < 1000; index++) server.Step();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(allocated, Is.Zero);
        }
    }
}
