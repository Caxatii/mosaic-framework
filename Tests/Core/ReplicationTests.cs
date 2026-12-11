using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class ReplicationTests
    {
        private sealed class State : IModel
        {
            public State(int value) => Value = value;
            public int Value { get; private set; }
            internal void Set(int value) => Value = value;
        }
        private sealed class Secret : IModel { public int Value = 731; }
        private sealed class Bag : IModel { public readonly List<int> Items = new(); }
        private enum Flag : byte { Hidden }
        private readonly struct Ping : IEvent { }
        private readonly struct Change : ICommand { }

        private static GameplayContext Server() => new GameplayContext(throwOnSubscriberException: true);
        private static GameplayContext Client() => new GameplayContext(throwOnSubscriberException: true, mode: GameplayContextMode.Replica);
        private static ReplicationPolicy Policy(Func<Entity, bool> visible = null) =>
            new ReplicationPolicy(visible ?? (_ => true))
                .Allow<Kind>(1, model => BitConverter.GetBytes(model.Id), bytes => new Kind(BitConverter.ToInt32(bytes, 0)))
                .Allow<State>(2, model => BitConverter.GetBytes(model.Value), bytes => new State(BitConverter.ToInt32(bytes, 0)));
        private static Entity Spawn(GameplayContext context, int value = 10)
        {
            Entity entity = default;
            context.Simulation.Run(() => { entity = context.World.Spawn(4); entity.Add(new State(value)); });
            return entity;
        }

        [Test]
        public void Full_models_keep_sparse_ids_and_never_copy_unregistered_state_flags_or_ownership()
        {
            var server = Server();
            var hidden = Spawn(server, 111);
            var middle = Spawn(server, 222);
            var visible = Spawn(server, 333);
            server.Simulation.Run(() =>
            {
                visible.Add(new Secret());
                visible.Flags.Add(Flag.Hidden);
                server.World.Ownership.Attach(hidden.Id, visible.Id);
            });
            var policy = Policy(entity => entity.Id == visible.Id);
            var client = Client();
            var receiver = new ReplicationReceiver(client, policy);
            var snapshot = new ReplicationPublisher(server, policy).Capture();

            Assert.That(snapshot.EntityCount, Is.EqualTo(1));
            Assert.That(snapshot.ModelCount, Is.EqualTo(2));
            Assert.That(receiver.Apply(snapshot), Is.True);
            Assert.That(client.World.Entities.ToArray(), Is.EqualTo(new[] { visible.Id }));
            Assert.That(client.World.Get<State>(visible.Id).Value, Is.EqualTo(333));
            Assert.That(client.World.Get<State>(visible.Id), Is.Not.SameAs(visible.Get<State>()));
            Assert.That(client.World.Get<Secret>(visible.Id), Is.Null);
            Assert.That(client.World.IsAlive(hidden.Id) || client.World.IsAlive(middle.Id), Is.False);
            Assert.That(client.World.Ownership.OwnerOf(visible.Id), Is.Null);
            Assert.That(new Entity(visible.Id, client.World).Flags.Has(Flag.Hidden), Is.False);
            Assert.That(server.World.Get<Secret>(visible.Id).Value, Is.EqualTo(731));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Entity_metadata_also_requires_an_explicit_kind_grant(bool registerDeniedKind)
        {
            var server = Server();
            Spawn(server);
            var encoded = 0;
            var policy = new ReplicationPolicy(_ => true)
                .Allow<State>(2, model => { encoded++; return BitConverter.GetBytes(model.Value); }, bytes => new State(0));
            if (registerDeniedKind)
                policy.Allow<Kind>(1, model => { encoded++; return BitConverter.GetBytes(model.Id); }, bytes => new Kind(4), _ => false);
            var snapshot = new ReplicationPublisher(server, policy).Capture();
            var client = Client();
            new ReplicationReceiver(client, policy).Apply(snapshot);
            Assert.That(encoded, Is.Zero);
            Assert.That(snapshot.EntityCount, Is.Zero);
            Assert.That(client.World.Count, Is.Zero);
        }

        [Test]
        public void Visibility_and_model_grants_are_checked_before_encoders_and_revocation_removes_old_data()
        {
            var server = Server();
            var actor = Spawn(server);
            server.Simulation.Run(() => actor.Add(new Secret()));
            var visible = false;
            var allowSecret = false;
            var encoded = 0;
            var policy = Policy(_ => visible).Allow<Secret>(3,
                model => { encoded++; return BitConverter.GetBytes(model.Value); },
                bytes => new Secret { Value = BitConverter.ToInt32(bytes, 0) }, _ => allowSecret);
            var publisher = new ReplicationPublisher(server, policy);
            var client = Client();
            var receiver = new ReplicationReceiver(client, policy);
            receiver.Apply(publisher.Capture());
            Assert.That(client.World.Count, Is.Zero);
            visible = true;
            receiver.Apply(publisher.Capture());
            Assert.That(encoded, Is.Zero);
            Assert.That(client.World.Get<Secret>(actor.Id), Is.Null);
            allowSecret = true;
            receiver.Apply(publisher.Capture());
            Assert.That(client.World.Get<Secret>(actor.Id).Value, Is.EqualTo(731));
            Assert.That(encoded, Is.EqualTo(1));
            allowSecret = false;
            receiver.Apply(publisher.Capture());
            Assert.That(client.World.Get<Secret>(actor.Id), Is.Null);
            Assert.That(encoded, Is.EqualTo(1));
            visible = false;
            receiver.Apply(publisher.Capture());
            Assert.That(client.World.IsAlive(actor.Id), Is.False);
            visible = true;
            receiver.Apply(publisher.Capture());
            Assert.That(client.World.Entities.Single(), Is.EqualTo(actor.Id));
        }

        [Test]
        public void Model_removal_and_reused_slot_generations_replace_the_replica_without_running_destroy_policy()
        {
            var server = Server();
            var actor = Spawn(server);
            var policy = Policy();
            var publisher = new ReplicationPublisher(server, policy);
            var client = Client();
            var destroyedByPolicy = 0;
            client.World.RegisterBeforeDestroyHandler(new DestroyObserver(() => destroyedByPolicy++));
            var receiver = new ReplicationReceiver(client, policy);
            receiver.Apply(publisher.Capture());
            var old = client.World.GetEntity(actor.Id).Value;
            server.Simulation.Run(() => actor.Remove<State>());
            receiver.Apply(publisher.Capture());
            Assert.That(client.World.Get<State>(actor.Id), Is.Null);
            server.Simulation.Run(actor.Destroy);
            var next = Spawn(server, 42);
            Assert.That(next.Id.Index, Is.EqualTo(actor.Id.Index));
            Assert.That(next.Id.Generation, Is.Not.EqualTo(actor.Id.Generation));
            receiver.Apply(publisher.Capture());
            Assert.That(old.IsAlive, Is.False);
            Assert.That(client.World.Get<State>(next.Id).Value, Is.EqualTo(42));
            Assert.That(client.World.Count, Is.EqualTo(1));
            Assert.That(destroyedByPolicy, Is.Zero);
        }

        [Test]
        public void Snapshot_bytes_are_frozen_and_each_receiver_gets_an_independent_nested_graph()
        {
            var server = Server();
            var actor = Spawn(server);
            var bag = new Bag();
            bag.Items.Add(17);
            server.Simulation.Run(() => actor.Add(bag));
            var scratch = new byte[4];
            var policy = Policy().Allow<Bag>(3, model =>
            {
                Array.Copy(BitConverter.GetBytes(model.Items.Single()), scratch, 4);
                return scratch;
            }, bytes =>
            {
                var copy = new Bag();
                copy.Items.Add(BitConverter.ToInt32(bytes, 0));
                Array.Clear(bytes, 0, bytes.Length); // A decoder cannot mutate the snapshot's bytes.
                return copy;
            });
            var snapshot = new ReplicationPublisher(server, policy).Capture();
            bag.Items[0] = 99;
            Array.Clear(scratch, 0, scratch.Length);
            var first = Client();
            var second = Client();
            new ReplicationReceiver(first, policy).Apply(snapshot);
            new ReplicationReceiver(second, policy).Apply(snapshot);
            first.World.Get<Bag>(actor.Id).Items[0] = 55;
            Assert.That(second.World.Get<Bag>(actor.Id).Items.Single(), Is.EqualTo(17));
            Assert.That(bag.Items.Single(), Is.EqualTo(99));
        }

        [Test]
        public void Server_reactions_finish_before_capture_and_client_lifecycle_goes_only_to_presentation()
        {
            var server = Server();
            using var sourceReaction = new SpawnReaction(server, id => server.World.Add(id, new State(22)));
            var actor = Spawn(server);
            var policy = Policy();
            var publisher = new ReplicationPublisher(server, policy);
            var client = Client();
            var repeated = 0;
            using var replicaReaction = new SpawnReaction(client, _ => repeated++);
            var receiver = new ReplicationReceiver(client, policy);
            var spawned = new List<EntityId>();
            var destroyed = new List<EntityId>();
            using var spawn = receiver.Events.Subscribe<EntitySpawned>(message => spawned.Add(message.Entity));
            using var destroy = receiver.Events.Subscribe<EntityDestroyed>(message => destroyed.Add(message.Entity));
            receiver.Apply(publisher.Capture());
            Assert.That(client.World.Get<State>(actor.Id).Value, Is.EqualTo(22));
            Assert.That(spawned.Count, Is.Zero);
            receiver.Deliver();
            client.EventBus.Dispatch();
            Assert.That(spawned, Is.EqualTo(new[] { actor.Id }));
            Assert.That(repeated, Is.Zero);
            server.Simulation.Run(actor.Destroy);
            receiver.Apply(publisher.Capture());
            receiver.Deliver();
            Assert.That(destroyed, Is.EqualTo(new[] { actor.Id }));
            Assert.That(client.EventBus.PendingCount, Is.Zero);
        }

        [Test]
        public void Old_or_duplicate_snapshots_cannot_restore_hidden_data_and_other_streams_are_rejected()
        {
            var server = Server();
            var actor = Spawn(server);
            var visible = true;
            var policy = Policy(_ => visible);
            var publisher = new ReplicationPublisher(server, policy);
            var first = publisher.Capture();
            visible = false;
            var latest = publisher.Capture();
            var client = Client();
            var receiver = new ReplicationReceiver(client, policy);
            Assert.That(receiver.Apply(latest), Is.True);
            Assert.That(receiver.Apply(first), Is.False);
            Assert.That(receiver.Apply(latest), Is.False);
            Assert.That(client.World.IsAlive(actor.Id), Is.False);
            Assert.Throws<InvalidOperationException>(() => receiver.Apply(new ReplicationPublisher(server, policy).Capture()));
            Assert.Throws<InvalidOperationException>(() => receiver.Apply(new ReplicationPublisher(server, Policy()).Capture()));
        }

        [Test]
        public void Decoder_failure_leaves_the_previous_world_and_sequence_unchanged_and_allows_retry()
        {
            var server = Server();
            var actor = Spawn(server);
            var fail = false;
            var policy = new ReplicationPolicy(_ => true)
                .Allow<Kind>(1, model => BitConverter.GetBytes(model.Id), bytes => new Kind(BitConverter.ToInt32(bytes, 0)))
                .Allow<State>(2, model => BitConverter.GetBytes(model.Value), bytes => fail
                    ? throw new FormatException("Invalid model payload") : new State(BitConverter.ToInt32(bytes, 0)));
            var publisher = new ReplicationPublisher(server, policy);
            var client = Client();
            var receiver = new ReplicationReceiver(client, policy);
            receiver.Apply(publisher.Capture());
            server.Simulation.Run(() => actor.Get<State>().Set(20));
            Spawn(server, 30);
            var update = publisher.Capture();
            fail = true;
            Assert.Throws<FormatException>(() => receiver.Apply(update));
            Assert.That(receiver.LastSequence, Is.EqualTo(1));
            Assert.That(client.World.Count, Is.EqualTo(1));
            Assert.That(client.World.Get<State>(actor.Id).Value, Is.EqualTo(10));
            fail = false;
            Assert.That(receiver.Apply(update), Is.True);
            Assert.That(client.World.Count, Is.EqualTo(2));
            Assert.That(client.World.Get<State>(actor.Id).Value, Is.EqualTo(20));
        }

        [Test]
        public void Observers_see_the_whole_committed_snapshot_and_failure_does_not_repeat_lifecycle()
        {
            var server = Server();
            Spawn(server);
            Spawn(server);
            var policy = Policy();
            var snapshot = new ReplicationPublisher(server, policy).Capture();
            var client = Client();
            var receiver = new ReplicationReceiver(client, policy);
            var observed = 0;
            var spawned = 0;
            client.World.ComponentChanged += (_, _) => throw new InvalidOperationException("Observer failed");
            client.World.ComponentChanged += (_, _) =>
            {
                Assert.That(client.World.Count, Is.EqualTo(2));
                Assert.That(client.World.Query<State>().Count(), Is.EqualTo(2));
                Assert.That(receiver.LastSequence, Is.EqualTo(snapshot.Sequence));
                Assert.Throws<InvalidOperationException>(() => receiver.Apply(snapshot));
                observed++;
            };
            using var subscription = receiver.Events.Subscribe<EntitySpawned>(_ =>
            {
                spawned++;
                Assert.Throws<InvalidOperationException>(receiver.Deliver);
            });
            Assert.Throws<InvalidOperationException>(() => receiver.Apply(snapshot));
            Assert.That(observed, Is.EqualTo(4));
            Assert.That(receiver.Apply(snapshot), Is.False);
            receiver.Deliver();
            receiver.Deliver();
            Assert.That(spawned, Is.EqualTo(2));
        }

        [Test]
        public void Capture_rejects_actions_defer_scopes_pending_changes_events_and_event_dispatch()
        {
            var server = Server();
            var publisher = new ReplicationPublisher(server, Policy());
            server.Simulation.Run(() => Assert.Throws<InvalidOperationException>(() => publisher.Capture()));
            using (server.World.Defer()) Assert.Throws<InvalidOperationException>(() => publisher.Capture());
            server.World.Spawn(4);
            Assert.Throws<InvalidOperationException>(() => publisher.Capture());
            server.Simulation.Run(() => { });
            using var subscription = server.Events.Subscribe<Ping>(_ =>
                Assert.Throws<InvalidOperationException>(() => publisher.Capture()));
            server.Events.Publish(new Ping());
            Assert.Throws<InvalidOperationException>(() => publisher.Capture());
            server.EventBus.Dispatch();
            Assert.DoesNotThrow(() => publisher.Capture());
            Assert.Throws<InvalidOperationException>(() => server.Simulation.Run(() =>
            {
                server.World.Spawn(4);
                throw new InvalidOperationException("Interrupted action");
            }));
            Assert.Throws<InvalidOperationException>(() => publisher.Capture());
            server.Simulation.Run(() => { });
            Assert.DoesNotThrow(() => publisher.Capture());
        }

        [Test]
        public void Capture_callbacks_cannot_mutate_the_world_or_reenter_capture_and_failure_releases_the_guard()
        {
            var server = Server();
            Spawn(server);
            var mutate = true;
            ReplicationPublisher publisher = null;
            var policy = Policy(_ =>
            {
                Assert.Throws<InvalidOperationException>(() => publisher.Capture());
                if (mutate) server.World.Spawn(4);
                return true;
            });
            publisher = new ReplicationPublisher(server, policy);
            Assert.Throws<InvalidOperationException>(() => publisher.Capture());
            mutate = false;
            Assert.That(publisher.Capture().Sequence, Is.EqualTo(1));
            Assert.DoesNotThrow(() => Spawn(server));
        }

        [Test]
        public void Capture_is_rejected_inside_immediate_component_notifications()
        {
            var server = Server();
            var actor = Spawn(server);
            var publisher = new ReplicationPublisher(server, Policy());
            var calls = 0;
            server.World.ComponentChanged += (_, _) =>
            {
                calls++;
                Assert.Throws<InvalidOperationException>(() => publisher.Capture());
            };
            actor.Add(new State(45));
            Assert.That(calls, Is.EqualTo(1));
            Assert.DoesNotThrow(() => publisher.Capture());
        }

        [Test]
        public void Capture_is_rejected_during_ownership_release_callbacks_outside_simulation()
        {
            var server = Server();
            var owner = Spawn(server);
            var next = Spawn(server);
            var child = Spawn(server);
            server.World.Ownership.Attach(owner.Id, child.Id);
            var publisher = new ReplicationPublisher(server, Policy());
            var calls = 0;
            server.World.Ownership.Released += (_, _) =>
            {
                calls++;
                Assert.Throws<InvalidOperationException>(() => publisher.Capture());
            };
            server.World.Ownership.Attach(next.Id, child.Id);
            server.World.Ownership.Detach(child.Id);
            Assert.That(calls, Is.EqualTo(2));
            Assert.DoesNotThrow(() => publisher.Capture());
        }

        [Test]
        public void Replica_commands_are_blocked_before_handlers_run()
        {
            var client = Client();
            var called = 0;
            var handler = new ChangeHandler(client, () => called++);
            Assert.Throws<InvalidOperationException>(() => client.Commands.Send(new Change()));
            Assert.That(called, Is.Zero);
        }

        [Test]
        public void Receiver_limits_and_invalid_kind_preserve_the_old_world()
        {
            var server = Server();
            var actor = Spawn(server);
            var policy = Policy();
            var publisher = new ReplicationPublisher(server, policy);
            var client = Client();
            var receiver = new ReplicationReceiver(client, policy, new ReplicationLimits(maxEntities: 1));
            receiver.Apply(publisher.Capture());
            Spawn(server);
            Assert.Throws<InvalidOperationException>(() => receiver.Apply(publisher.Capture()));
            Assert.That(receiver.LastSequence, Is.EqualTo(1));
            Assert.That(client.World.Entities.Single(), Is.EqualTo(actor.Id));
            var tiny = Client();
            Assert.Throws<InvalidOperationException>(() => new ReplicationReceiver(tiny, policy,
                new ReplicationLimits(maxPayloadBytes: 1)).Apply(publisher.Capture()));
            Assert.That(tiny.World.Count, Is.Zero);
            var invalidKind = new ReplicationPolicy(_ => true)
                .Allow<Kind>(1, model => BitConverter.GetBytes(model.Id), _ => new Kind(0));
            var invalidClient = Client();
            Assert.Throws<InvalidOperationException>(() => new ReplicationReceiver(invalidClient, invalidKind)
                .Apply(new ReplicationPublisher(server, invalidKind).Capture()));
            Assert.That(invalidClient.World.Count, Is.Zero);
        }

        [Test]
        public void Replica_context_rejects_local_structural_changes_flags_ownership_and_simulation()
        {
            var server = Server();
            var actor = Spawn(server);
            var policy = Policy();
            var client = Client();
            var receiver = new ReplicationReceiver(client, policy);
            receiver.Apply(new ReplicationPublisher(server, policy).Capture());
            var replica = client.World.GetEntity(actor.Id).Value;
            Assert.Throws<InvalidOperationException>(() => client.World.Spawn(4));
            Assert.Throws<InvalidOperationException>(() => replica.Add(new State(1)));
            Assert.Throws<InvalidOperationException>(() => replica.Remove<State>());
            Assert.Throws<InvalidOperationException>(replica.Destroy);
            Assert.Throws<InvalidOperationException>(() => replica.Flags.Add(Flag.Hidden));
            Assert.Throws<InvalidOperationException>(() => replica.Flags.Remove(Flag.Hidden));
            Assert.Throws<InvalidOperationException>(() => client.World.Ownership.Attach(actor.Id, actor.Id));
            Assert.Throws<InvalidOperationException>(() => client.World.Ownership.Detach(actor.Id));
            Assert.Throws<InvalidOperationException>(() => client.World.Defer());
            Assert.Throws<InvalidOperationException>(client.World.Flush);
            Assert.Throws<InvalidOperationException>(() => client.Simulation.Run(() => { }));
            Assert.Throws<InvalidOperationException>(() => client.Simulation.Run<int, int>(value => value, 1));
            Assert.Throws<InvalidOperationException>(() => client.Simulation.Tick(new EmptySystem(), 0.1f));
            var scheduled = 0;
            client.Scheduler.When(() => { scheduled++; return true; }, () => scheduled++);
            Assert.Throws<InvalidOperationException>(() => client.Scheduler.Tick(1, 60));
            Assert.That(scheduled, Is.Zero);
            Assert.Throws<InvalidOperationException>(() => new ReplicationReceiver(client, policy));
            Assert.Throws<ArgumentException>(() => new ReplicationPublisher(client, policy));
            Assert.Throws<InvalidOperationException>(() => new ReplicationReceiver(server, policy));
        }

        [Test]
        public void Resource_limits_reject_sparse_indices_and_oversized_snapshots_before_import()
        {
            var server = Server();
            Spawn(server);
            var actor = Spawn(server);
            var policy = Policy(entity => entity.Id == actor.Id);
            Assert.Throws<InvalidOperationException>(() => new ReplicationPublisher(server, policy,
                new ReplicationLimits(maxEntityIndex: 0)).Capture());
            var publisher = new ReplicationPublisher(server, policy);
            var client = Client();
            var receiver = new ReplicationReceiver(client, policy, new ReplicationLimits(maxEntityIndex: 0));
            Assert.Throws<InvalidOperationException>(() => receiver.Apply(publisher.Capture()));
            Assert.That(receiver.LastSequence, Is.Zero);
            Assert.That(client.World.Count, Is.Zero);
            Assert.Throws<InvalidOperationException>(() => new ReplicationPublisher(server, Policy(),
                new ReplicationLimits(maxEntities: 1)).Capture());
            Assert.Throws<InvalidOperationException>(() => new ReplicationPublisher(server, Policy(),
                new ReplicationLimits(maxModelsPerEntity: 1)).Capture());
            Assert.Throws<InvalidOperationException>(() => new ReplicationPublisher(server, Policy(),
                new ReplicationLimits(maxPayloadBytes: 1)).Capture());
        }

        [Test]
        public void Policy_is_frozen_and_null_or_shared_decoder_models_are_rejected()
        {
            var server = Server();
            Spawn(server);
            Spawn(server);
            var shared = new State(10);
            var policy = new ReplicationPolicy(_ => true)
                .Allow<Kind>(1, model => BitConverter.GetBytes(model.Id), bytes => new Kind(4))
                .Allow<State>(2, model => BitConverter.GetBytes(model.Value), bytes => shared);
            var publisher = new ReplicationPublisher(server, policy);
            Assert.Throws<InvalidOperationException>(() => policy.Allow<Secret>(3, _ => new byte[0], _ => new Secret()));
            var client = Client();
            var receiver = new ReplicationReceiver(client, policy);
            Assert.Throws<InvalidOperationException>(() => receiver.Apply(publisher.Capture()));
            Assert.That(client.World.Count, Is.Zero);
            var invalid = new ReplicationPolicy(_ => true).Allow<Kind>(1, _ => new byte[0], _ => null);
            var invalidClient = Client();
            Assert.Throws<InvalidOperationException>(() => new ReplicationReceiver(invalidClient, invalid)
                .Apply(new ReplicationPublisher(server, invalid).Capture()));
            Assert.That(invalidClient.World.Count, Is.Zero);
        }

        private sealed class EmptySystem : ISystem { public void Tick(float deltaTime) { } }
        private sealed class ChangeHandler : CommandHandler
        {
            public ChangeHandler(GameplayContext context, Action run) : base(context) =>
                On<Change>(_ => { run(); return CommandResult.Ok; });
        }
        private sealed class DestroyObserver : IBeforeDestroyHandler
        {
            private readonly Action _run;
            public DestroyObserver(Action run) => _run = run;
            public void BeforeDestroy(Entity entity) => _run();
        }
        private sealed class SpawnReaction : Reaction
        {
            public SpawnReaction(GameplayContext context, Action<EntityId> run) : base(context) =>
                On<EntitySpawned>(message => run(message.Entity));
        }
    }
}
