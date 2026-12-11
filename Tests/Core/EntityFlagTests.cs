using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class EntityFlagTests
    {
        private enum Combat : byte { First, Second, Last = 63, OutOfRange = 64 }
        private enum Other : byte { First }
        private enum Signed : long { Negative = -1, Last = 63 }
        private enum Wide : ulong { Last = 63, TooWide = 1UL << 32 }
        private enum Short : short { Negative = -1, Last = 63 }
        private enum Regular { Last = 63 }

        [Test]
        public void Flags_are_idempotent_and_isolated_by_enum_entity_and_world()
        {
            var entity = new World().Spawn(1);
            var neighbor = entity.World.Spawn(1);
            var elsewhere = new World().Spawn(1);
            Assert.That(elsewhere.Id, Is.EqualTo(entity.Id));
            Assert.That(entity.Flags.Has(Combat.First), Is.False);
            entity.Flags.Remove(Combat.First);
#if !UNITY_5_3_OR_NEWER
            Assert.That(entity.World.HasFlagStore, Is.False);
#endif
            entity.Flags.Add(Combat.First);
            entity.Flags.Add(Combat.First);
            entity.Flags.Add(Combat.Last);
            Assert.That(entity.Flags.Has(Other.First), Is.False);
            entity.Flags.Add(Other.First);
            entity.Flags.Remove(Combat.First);
            entity.Flags.Remove(Combat.First);
            Assert.That(entity.Flags.Has(Combat.First), Is.False);
            Assert.That(entity.Flags.Has(Combat.Last), Is.True);
            Assert.That(entity.Flags.Has(Other.First), Is.True);
            Assert.That(neighbor.Flags.Has(Combat.Last), Is.False);
            Assert.That(elsewhere.Flags.Has(Combat.Last), Is.False);
        }

        [Test]
        public void Position_is_validated_before_converting_or_shifting()
        {
            var flags = new World().Spawn(1).Flags;
            Assert.Throws<ArgumentOutOfRangeException>(() => flags.Add(Combat.OutOfRange));
            Assert.Throws<ArgumentOutOfRangeException>(() => flags.Has(Signed.Negative));
            Assert.Throws<ArgumentOutOfRangeException>(() => flags.Remove(Short.Negative));
            Assert.Throws<ArgumentOutOfRangeException>(() => flags.Add(Wide.TooWide));

            flags.Add(Wide.Last);
            flags.Add(Signed.Last);
            flags.Add(Short.Last);
            flags.Add(Regular.Last);
            Assert.That(flags.Has(Wide.Last) && flags.Has(Signed.Last) && flags.Has(Short.Last) && flags.Has(Regular.Last), Is.True);
            Assert.That(flags.Has(Combat.First) || flags.Has(Combat.Last), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Destruction_handlers_can_read_flags_but_saved_facades_cannot_reach_recycled_slots(bool deferred)
        {
            var context = new GameplayContext();
            var world = context.World;
            var owner = world.Spawn(1);
            var child = world.Spawn(1);
            world.Ownership.Attach(owner.Id, child.Id);
            var childFlags = child.Flags;
            var seen = new List<EntityId>();
            world.RegisterBeforeDestroyHandler(new Inspect(entity =>
            {
                if (entity.Flags.Has(Combat.First))
                    seen.Add(entity.Id);
            }));

            void Destroy()
            {
                owner.Flags.Add(Combat.First);
                childFlags.Add(Combat.First);
                owner.Destroy();
                Assert.Throws<EntityNotAliveException>(() => childFlags.Has(Combat.First));
                Assert.Throws<EntityNotAliveException>(() => childFlags.Remove(Combat.First));
                Assert.Throws<EntityNotAliveException>(() => childFlags.Add(Combat.First));
            }

            if (deferred)
                context.Simulation.Run(Destroy);
            else
                Destroy();

            Assert.That(seen, Is.EqualTo(new[] { owner.Id, child.Id }));
            var next = world.Spawn(1);
            Assert.That(next.Id.Index, Is.EqualTo(child.Id.Index));
            Assert.That(next.Id.Generation, Is.Not.EqualTo(child.Id.Generation));
            Assert.That(next.Flags.Has(Combat.First), Is.False);
            Assert.Throws<EntityNotAliveException>(() => childFlags.Has(Combat.First));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void A_flag_in_a_failed_definition_does_not_survive_slot_reuse(bool deferred)
        {
            var world = new World();
            var broken = new EntityDefinition(1, "broken", new IEntityPart[] { new StartingFlag(), new ThrowingPart() });

            using (deferred ? world.Defer() : default(World.DeferScope))
                Assert.Throws<InvalidOperationException>(() => world.Spawn(broken));

            Assert.That(world.Count, Is.Zero);
            world.Flush();
            Assert.That(world.DrainSpawned(), Is.Empty);
            var next = world.Spawn(1);
            Assert.That(next.Id.Index, Is.Zero);
            Assert.That(next.Flags.Has(Combat.First), Is.False);
        }

        [Test]
        public void Bindings_read_the_initial_value_and_coalesce_only_changes_to_the_exact_flag()
        {
            using var bindings = new ViewBindings();
            var world = new World();
            var entity = world.Spawn(1);
            var neighbor = world.Spawn(1);
            var elsewhere = new World().Spawn(1);
            var first = new List<bool>();
            var second = new List<bool>();
            var foreign = new List<bool>();
            bindings.WatchFlag(entity, Combat.First, first.Add);
            entity.Flags.Add(Combat.First);
            bindings.WatchFlag(entity, Combat.First, second.Add);
            bindings.WatchFlag(elsewhere, Combat.First, foreign.Add);

            entity.Flags.Remove(Combat.First);
            entity.Flags.Add(Combat.First);
            entity.Flags.Remove(Combat.First);
            bindings.Flush();
            Assert.That(first, Is.EqualTo(new[] { false, false }));
            Assert.That(second, Is.EqualTo(new[] { true, false }));
            Assert.That(foreign, Is.EqualTo(new[] { false }));

            entity.Flags.Remove(Combat.First);
            entity.Flags.Add(Combat.Second);
            entity.Flags.Add(Other.First);
            neighbor.Flags.Add(Combat.First);
            elsewhere.Flags.Add(Combat.First);
            elsewhere.Flags.Add(Combat.First);
            bindings.Flush();
            Assert.That(first.Count + second.Count, Is.EqualTo(4));
            Assert.That(foreign, Is.EqualTo(new[] { false, true }));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        public void Disposal_and_destruction_cancel_queued_deliveries(int cancellation)
        {
            using var bindings = new ViewBindings();
            var world = new World();
            var entity = world.Spawn(1);
            var values = new List<bool>();
            var token = bindings.WatchFlag(entity, Combat.First, values.Add);
            entity.Flags.Add(Combat.First);

            switch (cancellation)
            {
                case 0: token.Dispose(); break;
                case 1: bindings.Unbind(entity.Id); break;
                case 2: bindings.Dispose(); break;
                default:
                    using (cancellation == 4 ? world.Defer() : default(World.DeferScope))
                        entity.Destroy();
                    bindings.Flush();
                    world.Flush();
                    var next = world.Spawn(1);
                    Assert.That(next.Id.Index, Is.EqualTo(entity.Id.Index));
                    Assert.That(next.Flags.Has(Combat.First), Is.False);
                    next.Flags.Add(Combat.First);
                    break;
            }

            bindings.Flush();
            Assert.That(values, Is.EqualTo(new[] { false }));
            token.Dispose();
        }

        [Test]
        public void Changes_from_a_flag_callback_are_delivered_by_the_next_flush()
        {
            using var bindings = new ViewBindings();
            var entity = new World().Spawn(1);
            var values = new List<bool>();
            bindings.WatchFlag(entity, Combat.First, value =>
            {
                values.Add(value);
                if (!value)
                    return;
                entity.Flags.Remove(Combat.First);
                bindings.Flush();
            });

            entity.Flags.Add(Combat.First);
            bindings.Flush();
            Assert.That(values, Is.EqualTo(new[] { false, true }));
            bindings.Flush();
            Assert.That(values, Is.EqualTo(new[] { false, true, false }));
        }

#if !UNITY_5_3_OR_NEWER
        [Test]
        public void Warm_flag_checks_and_quiet_flush_do_not_allocate_or_poll()
        {
            var world = new World();
            using var bindings = new ViewBindings();
            var calls = 0;
            for (var i = 0; i < 10_000; i++)
            {
                var entity = world.Spawn(1);
                bindings.WatchFlag(entity, Combat.First, _ => calls++);
            }

            var flags = world.Spawn(1).Flags;
            flags.Add(Combat.First);
            for (var i = 0; i < 10_000; i++)
            {
                flags.Has(Combat.First);
                bindings.Flush();
            }

            var initial = GC.GetAllocatedBytesForCurrentThread();
            var found = 0;
            for (var i = 0; i < 100_000; i++)
                if (flags.Has(Combat.First))
                    found++;
            var flagAllocations = GC.GetAllocatedBytesForCurrentThread() - initial;

            var reads = world.FlagReads;
            var visits = bindings.BindingVisits;
            var accesses = bindings.RegistryAccesses;
            MeasureQuietFlush(bindings);
            var flushAllocations = MeasureQuietFlush(bindings);

            Assert.That(found, Is.EqualTo(100_000));
            Assert.That(flagAllocations, Is.Zero);
            Assert.That(flushAllocations, Is.Zero);
            Assert.That(world.FlagReads - reads, Is.Zero);
            Assert.That(bindings.BindingVisits - visits, Is.Zero);
            Assert.That(bindings.RegistryAccesses - accesses, Is.Zero);
            Assert.That(calls, Is.EqualTo(10_000));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long MeasureQuietFlush(ViewBindings bindings)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var frame = 0; frame < 100; frame++)
                bindings.Flush();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
#endif

        private sealed class StartingFlag : EntityFlagDefinition<Combat>
        {
            protected override Combat Flag => Combat.First;
        }

        private sealed class ThrowingPart : IEntityPart
        {
            public IModel CreateModel() => throw new InvalidOperationException("Broken spawn.");
        }

        private sealed class Inspect : IBeforeDestroyHandler
        {
            private readonly Action<Entity> _inspect;

            public Inspect(Action<Entity> inspect) => _inspect = inspect;

            public void BeforeDestroy(Entity entity) => _inspect(entity);
        }
    }
}
