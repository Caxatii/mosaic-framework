using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Numerics;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class GeneratedNetworkTests
    {
        private sealed class Details
        {
            internal static int Constructions;
            internal readonly string Label;
            internal readonly int[] Items;
            internal Details(string label, int[] items) { Constructions++; Label = label; Items = items; }
        }
        private sealed class State : IModel
        {
            internal static int Constructions;
            private readonly uint _revision;
            [NonSerialized] private readonly int _cache = 91;
            [Observable] public int Value { get; private set; }
            public List<Details> Children { get; }
            public uint Revision => _revision;
            public int Cache => _cache;
            internal State(int value, uint revision, List<Details> children)
            { Constructions++; Value = value; _revision = revision; Children = children; }
        }
        private readonly struct Adjust : ICommand
        {
            internal static int Constructions;
            internal readonly Vector2 Direction;
            internal readonly EntityId Target;
            internal Adjust(EntityId target, Vector2 direction) { Constructions++; Target = target; Direction = direction; }
        }
        private sealed class Handler : CommandHandler
        {
            internal Adjust Last;
            internal Handler(GameplayContext context) : base(context) => On<Adjust>(command => { Last = command; return CommandResult.Ok; });
        }
        private static ReplicationPolicy Models(Func<Entity, bool> visible = null) =>
            new ReplicationPolicy(visible ?? (_ => true)).Allow<Kind>().Allow<State>();

        [Test]
        public void Generated_state_restores_all_private_and_readonly_data_without_running_domain_constructors()
        {
            var source = new GameplayContext();
            var original = new State(7, 0xfedcba98, new List<Details>
                { new Details("first", new[] { 3, 8 }), null, new Details(null, null), new Details("empty", Array.Empty<int>()) });
            Entity entity = default;
            source.Simulation.Run(() => { entity = source.World.Spawn(1); entity.Add(original); });
            var stateConstructions = State.Constructions; var detailConstructions = Details.Constructions;
            var packet = new ReplicationPublisher(source, Models()).Capture().ToBytes();
            var target = new GameplayContext(mode: GameplayContextMode.Replica);
            var policy = Models();
            new ReplicationReceiver(target, policy).Apply(ReplicationSnapshot.FromBytes(packet, policy));
            var restored = target.World.Get<State>(entity.Id);
            Assert.That(restored.Value, Is.EqualTo(7));
            Assert.That(restored.Revision, Is.EqualTo(0xfedcba98));
            Assert.That(restored.Cache, Is.Zero);
            Assert.That(restored.Children[0].Items, Is.EqualTo(new[] { 3, 8 }));
            Assert.That(restored.Children[1], Is.Null);
            Assert.That(restored.Children[2].Label, Is.Null);
            Assert.That(restored.Children[2].Items, Is.Null);
            Assert.That(restored.Children[3].Items, Is.Empty);
            Assert.That(State.Constructions, Is.EqualTo(stateConstructions));
            Assert.That(Details.Constructions, Is.EqualTo(detailConstructions));
            Assert.That(restored.Children, Is.Not.SameAs(original.Children));
            restored.Children[0].Items[0] = 100;
            Assert.That(original.Children[0].Items[0], Is.EqualTo(3));
        }

        [Test]
        public void Generated_message_routes_readonly_fields_without_running_its_domain_constructor()
        {
            var source = new GameplayContext(); var handler = new Handler(source);
            var server = new PredictionServer(source, _ => source.Simulation.Run(() => { }));
            var peer = server.AddPeer(new NetworkCommandSchema().Register<Adjust>(), new ReplicationPolicy(_ => true), _ => true);
            var target = new GameplayContext(mode: GameplayContextMode.Prediction);
            var client = new PredictionClient(target, new NetworkCommandSchema().Register<Adjust>(),
                new ReplicationPolicy(_ => true), new PredictionPolicy(_ => false), _ => { });
            client.ReceiveState(peer.CaptureState());
            var command = new Adjust(new EntityId(912, 42), new Vector2(0.70710677f, -0.0f));
            var constructions = Adjust.Constructions;
            client.Send(command); client.Step();
            peer.ReceiveInputs(client.CreateInputPacket()); server.Step();
            Assert.That(handler.Last.Target, Is.EqualTo(command.Target));
            Assert.That(handler.Last.Direction, Is.EqualTo(command.Direction));
            Assert.That(Adjust.Constructions, Is.EqualTo(constructions));
        }

        [Test]
        public void Generated_permission_is_recipient_specific_and_does_not_grant_unregistered_models()
        {
            var source = new GameplayContext();
            source.Simulation.Run(() => source.World.Spawn(1).Add(new State(4, 9, null)));
            var denied = new ReplicationPolicy(_ => true).Allow<Kind>().Allow<State>(_ => false);
            Assert.That(new ReplicationPublisher(source, denied).Capture().ModelCount, Is.EqualTo(1));
            Assert.That(new ReplicationPublisher(source, Models(_ => false)).Capture().EntityCount, Is.Zero);
            Assert.That(new ReplicationPublisher(source, new ReplicationPolicy(_ => true).Allow<Kind>()).Capture().ModelCount, Is.EqualTo(1));
        }

        [Test]
        public void Generated_state_rejects_shared_mutable_references_instead_of_silently_changing_aliases()
        {
            var source = new GameplayContext(); var child = new Details("shared", new[] { 1 });
            source.Simulation.Run(() => source.World.Spawn(1).Add(new State(1, 0, new List<Details> { child, child })));
            Assert.Throws<ArgumentException>(() => new ReplicationPublisher(source, Models()).Capture());
        }

        [Test]
        public void Collection_item_budget_is_shared_across_nested_reads_before_allocating_each_collection()
        {
            var codec = NetworkCodecs.Binary<int[][]>("budget-test",
                (writer, values) => NetworkStateIO.WriteArray(writer, values,
                    (inner, items) => NetworkStateIO.WriteArray(inner, items, NetworkStateIO.WriteInt32)),
                reader => NetworkStateIO.ReadArray(reader, inner => NetworkStateIO.ReadArray(inner, NetworkStateIO.ReadInt32)));
            Assert.Throws<ArgumentException>(() => codec.Encode(Enumerable.Range(0, 5).Select(_ => new int[4096]).ToArray()));
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(5);
            for (var list = 0; list < 5; list++) { writer.Write(4096); for (var item = 0; item < 4096; item++) writer.Write(item); }
            Assert.Throws<FormatException>(() => codec.Decode(stream.ToArray()));
        }

        [Test]
        public void Generated_collections_enforce_bounds_and_truncated_state_cannot_partially_replace_the_world()
        {
            var source = new GameplayContext(); Entity entity = default;
            source.Simulation.Run(() => { entity = source.World.Spawn(1); entity.Add(new State(4, 2, new List<Details>())); });
            var publisher = new ReplicationPublisher(source, Models());
            var target = new GameplayContext(mode: GameplayContextMode.Replica); var incoming = Models();
            var receiver = new ReplicationReceiver(target, incoming);
            receiver.Apply(ReplicationSnapshot.FromBytes(publisher.Capture().ToBytes(), incoming));
            var baseline = target.World.Get<State>(entity.Id);
            var packet = publisher.Capture().ToBytes();
            Assert.Throws<FormatException>(() => receiver.Apply(ReplicationSnapshot.FromBytes(packet.Take(packet.Length - 1).ToArray(), incoming)));
            Assert.That(target.World.Get<State>(entity.Id), Is.SameAs(baseline));
            source.World.Get<State>(entity.Id).Children.AddRange(Enumerable.Repeat<Details>(null, 4097));
            Assert.Throws<ArgumentException>(() => publisher.Capture());
        }
    }
}
