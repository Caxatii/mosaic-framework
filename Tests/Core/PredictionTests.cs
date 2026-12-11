using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Net.Sockets;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class PredictionTests
    {
        private sealed class State : IModel
        {
            public State(int value, int direction = 0) { Value = value; Direction = direction; }
            public int Value { get; private set; }
            public int Direction { get; private set; }
            internal void Set(int direction) => Direction = direction;
            internal void Add(int amount) => Value += amount;
        }
        private readonly struct Move : IEntityCommand
        {
            public Move(EntityId entity, int direction) { Entity = entity; Direction = direction; }
            public EntityId Entity { get; }
            public int Direction { get; }
        }
        private readonly struct ServerOnly : IEntityCommand
        {
            public ServerOnly(EntityId entity) => Entity = entity;
            public EntityId Entity { get; }
        }
        private readonly struct Changed : IEvent { }
        private sealed class TestOperations
        {
            private readonly IEventBus _events;
            internal TestOperations(IEventBus events) => _events = events;
            internal void Move(Entity entity, int direction) { entity.Get<State>().Set(direction); _events.Publish(new Changed()); }
            internal void Add(Entity entity, int amount) => entity.Get<State>().Add(amount);
        }
        private sealed class Handler : CommandHandler
        {
            internal Handler(GameplayContext context, TestOperations operations) : base(context)
            {
                On<Move>((entity, command) => { operations.Move(entity, command.Direction); return CommandResult.Ok; });
                On<ServerOnly>((entity, _) => { operations.Add(entity, 5); return CommandResult.Ok; });
            }
        }
        private sealed class MovementSystem : EntitySystem<State>
        {
            private readonly TestOperations _operations;
            internal MovementSystem(GameplayContext context, TestOperations operations) : base(context) => _operations = operations;
            protected override void Tick(Entity entity, State state, float deltaTime) => _operations.Add(entity, state.Direction);
        }
        private sealed class ForbiddenSystem : EntitySystem<State>
        {
            internal int Calls;
            internal ForbiddenSystem(GameplayContext context) : base(context) { }
            protected override void Tick(Entity entity, State state, float deltaTime) => Calls++;
        }
        private sealed class AllowedReaction : Reaction
        {
            internal int Calls;
            internal AllowedReaction(GameplayContext context) : base(context) => On<Changed>(_ => Calls++);
        }
        private sealed class ServerReaction : Reaction
        {
            internal int Calls;
            internal ServerReaction(GameplayContext context) : base(context) => On<Changed>(_ => Calls++);
        }

        private sealed class Rig : IDisposable
        {
            internal readonly GameplayContext Source = new(throwOnSubscriberException: true);
            internal readonly GameplayContext Target = new(throwOnSubscriberException: true, mode: GameplayContextMode.Prediction);
            internal EntityId Owner;
            internal readonly EntityId Other;
            internal readonly EntityId Hidden;
            internal readonly PredictionServer Server;
            internal readonly PredictionPeer Peer;
            internal readonly PredictionClient Client;
            internal readonly AllowedReaction Allowed;
            internal readonly ServerReaction Forbidden;
            internal readonly ForbiddenSystem ForbiddenSystem;
            internal readonly List<PredictionCommandReceipt> Receipts = new();
            internal bool Visible = true;
            internal Rig(Func<EntityId, PredictionPolicy> configurePrediction = null)
            {
                var sourceOps = new TestOperations(Source.Events);
                var targetOps = new TestOperations(Target.Events);
                new Handler(Source, sourceOps); new Handler(Target, targetOps);
                Entity owner = default, other = default, hidden = default;
                Source.Simulation.Run(() =>
                {
                    owner = Source.World.Spawn(1); owner.Add(new State(0));
                    other = Source.World.Spawn(1); other.Add(new State(100, 1));
                    hidden = Source.World.Spawn(1); hidden.Add(new State(999));
                });
                Owner = owner.Id; Other = other.Id; Hidden = hidden.Id;
                var sourceSystem = new MovementSystem(Source, sourceOps);
                var targetSystem = new MovementSystem(Target, targetOps);
                ForbiddenSystem = new ForbiddenSystem(Target);
                Allowed = new AllowedReaction(Target); Forbidden = new ServerReaction(Target);
                Server = new PredictionServer(Source, delta => Source.Simulation.Tick(sourceSystem, delta));
                Peer = Server.AddPeer(Commands(), Models(entity => entity.Id != Hidden && (Visible || entity.Id != Owner)),
                    command => command is IEntityCommand entity && entity.Entity == Owner);
                Client = new PredictionClient(Target, Commands(), Models(_ => true),
                    configurePrediction?.Invoke(Owner) ?? new PredictionPolicy(entity => entity.Id == Owner).AllowCommand<Move>().AllowSystem<MovementSystem>().AllowReaction<AllowedReaction>(),
                    delta => { Target.Simulation.Tick(targetSystem, delta); Target.Simulation.Tick(ForbiddenSystem, delta); ForbiddenSystem.Tick(delta); });
                Client.CommandConfirmed += receipt => Receipts.Add(receipt);
                Client.ReceiveState(Peer.CaptureState());
            }
            internal static ReplicationPolicy Models(Func<Entity, bool> visible) => new ReplicationPolicy(visible)
                .Allow<Kind>(1, value => BitConverter.GetBytes(value.Id), bytes => new Kind(BitConverter.ToInt32(bytes, 0)))
                .Allow<State>(2, value => BitConverter.GetBytes(value.Value).Concat(BitConverter.GetBytes(value.Direction)).ToArray(),
                    bytes => new State(BitConverter.ToInt32(bytes, 0), BitConverter.ToInt32(bytes, 4)));
            internal static NetworkCommandSchema Commands() => new NetworkCommandSchema()
                .Register<Move>(1, value => BitConverter.GetBytes(value.Entity.Index).Concat(BitConverter.GetBytes(value.Entity.Generation)).Concat(BitConverter.GetBytes(value.Direction)).ToArray(),
                    bytes => new Move(new EntityId(BitConverter.ToInt32(bytes, 0), BitConverter.ToUInt32(bytes, 4)), BitConverter.ToInt32(bytes, 8)))
                .Register<ServerOnly>(2, value => BitConverter.GetBytes(value.Entity.Index).Concat(BitConverter.GetBytes(value.Entity.Generation)).ToArray(),
                    bytes => new ServerOnly(new EntityId(BitConverter.ToInt32(bytes, 0), BitConverter.ToUInt32(bytes, 4))));
            internal int Local => Target.World.Get<State>(Owner)?.Value ?? -1;
            internal int Authoritative => Source.World.Get<State>(Owner)?.Value ?? -1;
            internal void Predict(int direction = 1) { Assert.That(Client.Send(new Move(Owner, direction)).IsOk, Is.True); Assert.That(Client.Step(), Is.True); }
            public void Dispose() { Allowed.Dispose(); Forbidden.Dispose(); }
        }

        [Test]
        public void Allow_by_default_honors_rule_exceptions_and_retains_the_selected_entity_boundary()
        {
            using var rig = new Rig(owner => new PredictionPolicy(entity => entity.Id == owner, NetworkDefault.Allow)
                .DenyCommand<ServerOnly>().DenySystem<ForbiddenSystem>().DenyReaction<ServerReaction>());
            rig.Client.Send(new Move(rig.Owner, 2)); rig.Client.Step();
            Assert.That(rig.Target.World.Get<State>(rig.Owner).Value, Is.EqualTo(2));
            Assert.That(rig.Target.World.Get<State>(rig.Other).Value, Is.EqualTo(100));
            Assert.That(rig.Allowed.Calls, Is.EqualTo(1)); Assert.That(rig.Forbidden.Calls, Is.Zero);
            Assert.That(rig.ForbiddenSystem.Calls, Is.Zero);
            rig.Client.Send(new ServerOnly(rig.Owner)); rig.Client.Step();
            Assert.That(rig.Target.World.Get<State>(rig.Owner).Value, Is.EqualTo(4));
        }

        [Test]
        public void Local_input_runs_existing_rules_immediately_for_only_the_selected_entity_and_systems()
        {
            using var rig = new Rig();
            rig.Predict();
            Assert.That(rig.Local, Is.EqualTo(1));
            Assert.That(rig.Authoritative, Is.Zero);
            Assert.That(rig.Target.World.Get<State>(rig.Other).Value, Is.EqualTo(100));
            Assert.That(rig.Target.World.IsAlive(rig.Hidden), Is.False);
            Assert.That(rig.ForbiddenSystem.Calls, Is.Zero);
            Assert.That(rig.Allowed.Calls, Is.EqualTo(1));
            Assert.That(rig.Forbidden.Calls, Is.Zero);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Authoritative_restore_replays_only_unconfirmed_ticks_without_replaying_presentation_effects(bool genericFeed)
        {
            using var rig = new Rig();
            using var feed = genericFeed ? new EventFeed(rig.Target.Events, rig.Target.Simulation) : new EventFeed(rig.Target);
            var effects = 0;
            using var listener = feed.Subscribe<Changed>(_ => effects++);
            rig.Predict();
            var packet = rig.Client.CreateInputPacket();
            Assert.That(rig.Peer.ReceiveInputs(packet), Is.EqualTo(1));
            Assert.That(rig.Peer.ReceiveInputs(packet), Is.Zero);
            rig.Server.Step();
            rig.Predict(); rig.Predict();
            rig.Source.Simulation.Run(() => rig.Source.World.Get<State>(rig.Owner).Add(10));
            Assert.That(rig.Client.ReceiveState(rig.Peer.CaptureState()), Is.True);
            Assert.That(rig.Local, Is.EqualTo(13));
            Assert.That(rig.Client.PendingFrames, Is.EqualTo(2));
            Assert.That(rig.Client.LastReplayTicks, Is.EqualTo(2));
            Assert.That(rig.Client.AuthorityTick, Is.EqualTo(1));
            Assert.That(rig.Allowed.Calls, Is.EqualTo(5));
            Assert.That(rig.Forbidden.Calls, Is.Zero);
            feed.Deliver(); feed.Deliver();
            Assert.That(effects, Is.EqualTo(3));
            Assert.That(rig.Receipts.Count, Is.EqualTo(1));
            Assert.That(rig.Receipts[0].Outcome, Is.EqualTo(AuthorityOutcome.Accepted));
        }

        [Test]
        public void Foreign_input_is_not_predicted_and_authority_rejects_it()
        {
            using var rig = new Rig();
            rig.Client.Send(new Move(rig.Other, 5)); rig.Client.Step();
            Assert.That(rig.Target.World.Get<State>(rig.Other).Value, Is.EqualTo(100));
            rig.Peer.ReceiveInputs(rig.Client.CreateInputPacket()); rig.Server.Step();
            rig.Client.ReceiveState(rig.Peer.CaptureState());
            Assert.That(rig.Target.World.Get<State>(rig.Other).Value, Is.EqualTo(101));
            Assert.That(rig.Receipts.Single().Outcome, Is.EqualTo(AuthorityOutcome.Rejected));
        }

        [Test]
        public void Server_only_commands_use_the_same_route_without_running_locally()
        {
            using var rig = new Rig();
            rig.Client.Send(new ServerOnly(rig.Owner)); rig.Client.Step();
            Assert.That(rig.Local, Is.Zero);
            rig.Peer.ReceiveInputs(rig.Client.CreateInputPacket()); rig.Server.Step();
            rig.Client.ReceiveState(rig.Peer.CaptureState());
            Assert.That(rig.Local, Is.EqualTo(5));
            Assert.That(rig.Receipts.Single().Outcome, Is.EqualTo(AuthorityOutcome.Accepted));
        }

        [Test]
        public void Expired_input_never_executes_at_another_tick_and_does_not_stall_the_server()
        {
            using var rig = new Rig();
            rig.Predict(); var packet = rig.Client.CreateInputPacket();
            rig.Server.Step(); rig.Server.Step();
            Assert.That(rig.Peer.ReceiveInputs(packet), Is.Zero);
            rig.Client.ReceiveState(rig.Peer.CaptureState());
            Assert.That(rig.Local, Is.Zero);
            Assert.That(rig.Receipts.Single().Outcome, Is.EqualTo(AuthorityOutcome.NotRecorded));
            Assert.That(rig.Client.PendingFrames, Is.Zero);
        }

        [Test]
        public void Prediction_can_be_toggled_without_losing_network_inputs_or_duplicating_effects()
        {
            using var rig = new Rig();
            rig.Predict(); rig.Predict(); rig.Predict();
            rig.Client.SetPrediction(false);
            Assert.That(rig.Local, Is.Zero);
            Assert.That(rig.Client.PendingFrames, Is.EqualTo(3));
            rig.Client.SetPrediction(true);
            Assert.That(rig.Local, Is.EqualTo(3));
            rig.Client.SetPrediction(false);
            rig.Peer.ReceiveInputs(rig.Client.CreateInputPacket());
            rig.Server.Step(); rig.Server.Step(); rig.Server.Step();
            rig.Client.ReceiveState(rig.Peer.CaptureState());
            Assert.That(rig.Local, Is.EqualTo(3));
            Assert.That(rig.Client.PendingFrames, Is.Zero);
        }

        [Test]
        public void Visibility_revocation_removes_predicted_entities_instead_of_resurrecting_them_from_history()
        {
            using var rig = new Rig();
            rig.Predict(); rig.Visible = false;
            rig.Client.ReceiveState(rig.Peer.CaptureState());
            Assert.That(rig.Local, Is.EqualTo(-1));
            Assert.That(rig.Target.World.IsAlive(rig.Owner), Is.False);
            rig.Predict();
            Assert.That(rig.Target.World.IsAlive(rig.Owner), Is.False);
        }

        [Test]
        public void History_is_bounded_and_a_fresh_authoritative_state_recovers_after_an_outage()
        {
            using var rig = new Rig();
            for (var i = 0; i < 128; i++) rig.Predict();
            Assert.That(rig.Client.CanStep, Is.False);
            Assert.That(rig.Client.Send(new Move(rig.Owner, 1)).IsOk, Is.False);
            Assert.That(rig.Client.Step(), Is.False);
            for (var i = 0; i < 200; i++) rig.Server.Step();
            rig.Client.ReceiveState(rig.Peer.CaptureState());
            Assert.That(rig.Client.PendingFrames, Is.Zero);
            Assert.That(rig.Client.TickIndex, Is.EqualTo(200));
            rig.Predict();
            Assert.That(rig.Client.TickIndex, Is.EqualTo(201));
        }

        [Test]
        public void Duplicate_or_reordered_state_cannot_rewind_the_client_or_duplicate_receipts()
        {
            using var rig = new Rig();
            var older = rig.Peer.CaptureState();
            rig.Predict(); rig.Peer.ReceiveInputs(rig.Client.CreateInputPacket()); rig.Server.Step();
            var current = rig.Peer.CaptureState();
            Assert.That(rig.Client.ReceiveState(current), Is.True);
            Assert.That(rig.Client.ReceiveState(current), Is.False);
            Assert.That(rig.Client.ReceiveState(older), Is.False);
            Assert.That(rig.Receipts.Count, Is.EqualTo(1));
            Assert.That(rig.Local, Is.EqualTo(1));
        }

        [Test]
        public void Serialized_packets_work_with_independent_model_policies_and_reject_truncation_or_other_connections()
        {
            using var rig = new Rig();
            rig.Predict();
            var packet = rig.Client.CreateInputPacket();
            Assert.Throws<FormatException>(() => rig.Peer.ReceiveInputs(packet.Take(packet.Length - 1).ToArray()));
            Assert.That(rig.Peer.PendingFrames, Is.Zero);
            var peer = rig.Server.AddPeer(Rig.Commands(), Rig.Models(_ => true), _ => true);
            Assert.Throws<FormatException>(() => peer.ReceiveInputs(packet));
            var state = rig.Peer.CaptureState();
            Assert.Throws<FormatException>(() => rig.Client.ReceiveState(state.Take(state.Length - 1).ToArray()));
            Assert.That(rig.Local, Is.EqualTo(1));
            Assert.Throws<FormatException>(() => rig.Client.ReceiveState(peer.CaptureState()));
        }

        [Test]
        public void Multiple_peers_share_one_authority_tick_without_simulating_the_world_twice()
        {
            using var rig = new Rig();
            var peer = rig.Server.AddPeer(Rig.Commands(), Rig.Models(entity => entity.Id == rig.Other),
                command => command is IEntityCommand targeted && targeted.Entity == rig.Other);
            var context = new GameplayContext(throwOnSubscriberException: true, mode: GameplayContextMode.Prediction);
            var operations = new TestOperations(context.Events); new Handler(context, operations);
            var system = new MovementSystem(context, operations);
            var client = new PredictionClient(context, Rig.Commands(), Rig.Models(_ => true),
                new PredictionPolicy(entity => entity.Id == rig.Other).AllowCommand<Move>().AllowSystem<MovementSystem>(),
                delta => context.Simulation.Tick(system, delta));
            client.ReceiveState(peer.CaptureState());
            client.Send(new Move(rig.Other, -1)); client.Step();
            peer.ReceiveInputs(client.CreateInputPacket());
            rig.Predict(); rig.Peer.ReceiveInputs(rig.Client.CreateInputPacket()); rig.Server.Step();
            client.ReceiveState(peer.CaptureState()); rig.Client.ReceiveState(rig.Peer.CaptureState());
            Assert.That(rig.Local, Is.EqualTo(1));
            Assert.That(context.World.Get<State>(rig.Other).Value, Is.EqualTo(99));
            Assert.That(context.World.IsAlive(rig.Owner), Is.False);
            Assert.That(rig.Server.TickIndex, Is.EqualTo(1));
        }

        [Test]
        public void Throwing_presentation_observers_do_not_interrupt_replay_or_lose_other_confirmations()
        {
            using var rig = new Rig();
            var confirmations = 0;
            rig.Client.CommandConfirmed += _ => throw new InvalidOperationException("Observer failed.");
            rig.Client.CommandConfirmed += _ => confirmations++;
            rig.Predict(); rig.Predict();
            rig.Peer.ReceiveInputs(rig.Client.CreateInputPacket());
            rig.Server.Step(); rig.Server.Step();
            rig.Predict();
            var packet = rig.Peer.CaptureState();
            Assert.Throws<InvalidOperationException>(() => rig.Client.ReceiveState(packet));
            Assert.That(confirmations, Is.EqualTo(2));
            Assert.That(rig.Local, Is.EqualTo(3));
            Assert.That(rig.Client.IsFaulted, Is.False);
            Assert.That(rig.Client.ReceiveState(packet), Is.False);
            rig.Client.Reconciled += () => throw new InvalidOperationException("View failed.");
            Assert.Throws<InvalidOperationException>(() => rig.Client.SetPrediction(false));
            Assert.That(rig.Client.IsFaulted, Is.False);
            Assert.That(rig.Local, Is.EqualTo(2));
        }

        [Test]
        public void Input_tick_rejects_pending_external_domain_events_before_consuming_history()
        {
            using var rig = new Rig();
            rig.Client.Send(new Move(rig.Owner, 1));
            rig.Target.Events.Publish(new Changed());
            Assert.Throws<InvalidOperationException>(() => rig.Client.Step());
            Assert.That(rig.Client.PendingFrames, Is.Zero);
            rig.Target.EventBus.ClearPending();
            Assert.That(rig.Client.Step(), Is.True);
            Assert.That(rig.Local, Is.EqualTo(1));
        }

        [Test]
        public async Task Stream_transport_preserves_packet_boundaries_and_rejects_truncated_or_oversized_frames()
        {
            using var stream = new MemoryStream();
            using var transport = new StreamPacketTransport(stream, leaveOpen: true);
            await transport.SendAsync(new byte[] { 1, 2, 3 });
            await transport.SendAsync(new byte[] { 4, 5 });
            stream.Position = 0;
            Assert.That(await transport.ReceiveAsync(), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(await transport.ReceiveAsync(), Is.EqualTo(new byte[] { 4, 5 }));
            Assert.ThrowsAsync<EndOfStreamException>(async () => await transport.ReceiveAsync());
            using var invalid = new StreamPacketTransport(new MemoryStream(new byte[] { 255, 255, 255, 127 }));
            Assert.ThrowsAsync<FormatException>(async () => await invalid.ReceiveAsync());
            using var partial = new StreamPacketTransport(new MemoryStream(new byte[] { 3, 0, 0, 0, 1 }));
            Assert.ThrowsAsync<EndOfStreamException>(async () => await partial.ReceiveAsync());
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            Assert.ThrowsAsync<TaskCanceledException>(async () => await transport.SendAsync(new byte[] { 1 }, cancel.Token));
        }

        [Test]
        public async Task Actual_tcp_loopback_carries_input_and_authority_packets_without_sharing_world_objects()
        {
            using var rig = new Rig();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var accepting = listener.AcceptTcpClientAsync();
                using var socket = new TcpClient();
                await socket.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                using var accepted = await accepting;
                using var clientTransport = new StreamPacketTransport(socket.GetStream());
                using var serverTransport = new StreamPacketTransport(accepted.GetStream());
                rig.Predict();
                await clientTransport.SendAsync(rig.Client.CreateInputPacket(), timeout.Token);
                rig.Peer.ReceiveInputs(await serverTransport.ReceiveAsync(timeout.Token));
                rig.Server.Step();
                await serverTransport.SendAsync(rig.Peer.CaptureState(), timeout.Token);
                rig.Client.ReceiveState(await clientTransport.ReceiveAsync(timeout.Token));
                Assert.That(rig.Local, Is.EqualTo(rig.Authoritative));
                Assert.That(rig.Client.PendingFrames, Is.Zero);
                Assert.That(rig.Receipts.Single().Outcome, Is.EqualTo(AuthorityOutcome.Accepted));
            }
            finally { listener.Stop(); }
        }
    }
}
