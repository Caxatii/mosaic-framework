using System;
using System.Linq;
using System.Numerics;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class NetworkCodecTests
    {
        private sealed class Counter : IModel
        {
            public Counter(int value) => Value = value;
            public int Value { get; }
        }
        private readonly struct Increment : ICommand
        {
            public Increment(int amount) => Amount = amount;
            public int Amount { get; }
        }
        private readonly struct Reset : ICommand { }
        private sealed class Handler : CommandHandler
        {
            internal int Value;
            internal Handler(GameplayContext context) : base(context)
            {
                On<Increment>(command => { Value += command.Amount; return CommandResult.Ok; });
                On<Reset>(_ => { Value = 0; return CommandResult.Ok; });
            }
        }
        private static readonly NetworkCodec<Counter> CounterCodec = NetworkCodecs.Int32
            .Map<Counter>(value => value.Value, value => new Counter(value));
        private static readonly NetworkCodec<Increment> IncrementCodec = NetworkCodecs.Int32
            .Map<Increment>(value => value.Amount, value => new Increment(value));
        private static readonly NetworkCodec<Reset> ResetCodec = NetworkCodecs.Int32
            .Map<Reset>(_ => 0, _ => new Reset());

        private static GameplayContext Authority()
        {
            var source = new GameplayContext();
            source.Simulation.Run(() => source.World.Spawn(7).Add(new Counter(42)));
            return source;
        }

        [Test]
        public void Runtime_catalog_permission_override_uses_the_registered_codec_and_rejects_missing_formats()
        {
            // Exercise the runtime call retained when Unity supplies an unprocessed dependency reference.
            var allow = typeof(ReplicationPolicy).GetMethods().Single(method => method.Name == "Allow" && method.GetParameters().Length == 1)
                .MakeGenericMethod(typeof(Counter));
            var catalog = new NetworkModelCatalog().Add(NetworkCodecs.Kind).Add(CounterCodec);
            var policy = new ReplicationPolicy(_ => true, models: catalog).Allow(NetworkCodecs.Kind);
            Func<Entity, bool> permission = entity => entity.Get<Counter>().Value == 42;
            Assert.That(allow.Invoke(policy, new object[] { permission }), Is.SameAs(policy));
            var source = Authority(); var snapshot = new ReplicationPublisher(source, policy).Capture();
            var target = new GameplayContext(mode: GameplayContextMode.Replica);
            new ReplicationReceiver(target, policy).Apply(snapshot);
            Assert.That(target.World.Get<Counter>(source.World.Entities.Single()).Value, Is.EqualTo(42));
            var error = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
                allow.Invoke(new ReplicationPolicy(_ => true), new object[] { permission }));
            Assert.That(error.InnerException, Is.TypeOf<InvalidOperationException>());
            Assert.That(error.InnerException.Message, Does.Contain("No network format is registered"));
        }

        [Test]
        public void Independent_policies_exchange_models_regardless_of_registration_order_without_manual_ids()
        {
            var source = Authority();
            var outgoing = new ReplicationPolicy(_ => true).Allow(NetworkCodecs.Kind).Allow(CounterCodec);
            var incoming = new ReplicationPolicy(_ => true).Allow(CounterCodec).Allow(NetworkCodecs.Kind);
            var snapshot = new ReplicationPublisher(source, outgoing).Capture();
            var target = new GameplayContext(mode: GameplayContextMode.Replica);
            new ReplicationReceiver(target, incoming).Apply(ReplicationSnapshot.FromBytes(snapshot.ToBytes(), incoming));
            var id = source.World.Entities.Single();
            Assert.That(target.World.Get<Counter>(id).Value, Is.EqualTo(42));
            Assert.That(target.World.Get<Counter>(id), Is.Not.SameAs(source.World.Get<Counter>(id)));
        }

        [Test]
        public void Automatic_id_matches_a_stable_wire_fixture_and_collisions_fail_before_use()
        {
            var source = Authority();
            var policy = new ReplicationPolicy(_ => true).Allow(NetworkCodecs.Kind);
            var packet = new ReplicationPublisher(source, policy).Capture().ToBytes();
            Assert.That(packet[48], Is.EqualTo(0), "This fixture has no input spawn identity.");
            var kindId = BitConverter.ToInt32(packet, 53);
            Assert.That(kindId, Is.EqualTo(420973218));
            var collision = new ReplicationPolicy(_ => true).Allow(NetworkCodecs.Kind);
            Assert.Throws<ArgumentException>(() => collision.Allow(kindId, CounterCodec.Encode, CounterCodec.Decode));
        }

        [Test]
        public void Visibility_and_model_grants_remain_default_deny_before_encoding()
        {
            var calls = 0;
            var codec = NetworkCodecs.Int32.Map<Counter>(value => { calls++; return value.Value; }, value => new Counter(value));
            var policy = new ReplicationPolicy(_ => true).Allow(NetworkCodecs.Kind).Allow(codec, _ => false);
            var snapshot = new ReplicationPublisher(Authority(), policy).Capture();
            Assert.That(calls, Is.Zero);
            Assert.That(snapshot.ModelCount, Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Codec_layout_or_version_changes_are_rejected_before_decoding_state(bool changeVersion)
        {
            var outgoing = new ReplicationPolicy(_ => true).Allow(NetworkCodecs.Kind).Allow(CounterCodec);
            var decoded = 0;
            var changed = changeVersion
                ? NetworkCodecs.Int32.Map<Counter>(value => value.Value,
                    value => { decoded++; return new Counter(value); }, version: "2")
                : NetworkCodecs.UInt32.Map<Counter>(value => (uint)value.Value,
                    value => { decoded++; return new Counter((int)value); });
            var incoming = new ReplicationPolicy(_ => true).Allow(NetworkCodecs.Kind).Allow(changed);
            var packet = new ReplicationPublisher(Authority(), outgoing).Capture().ToBytes();
            Assert.Throws<FormatException>(() => ReplicationSnapshot.FromBytes(packet, incoming));
            Assert.That(decoded, Is.Zero);
        }

        [Test]
        public void Composed_values_preserve_exact_bits_and_reject_invalid_lengths_and_nonfinite_values()
        {
            var codec = NetworkCodecs.EntityId.And(NetworkCodecs.Vector2);
            var value = (new EntityId(193, 72), new Vector2(-0.0f, 0.70710677f));
            var packet = codec.Encode(value);
            Assert.That(codec.Encode(codec.Decode(packet)), Is.EqualTo(packet));
            Assert.Throws<FormatException>(() => codec.Decode(packet.Take(packet.Length - 1).ToArray()));
            Assert.Throws<FormatException>(() => codec.Decode(packet.Concat(new byte[] { 0 }).ToArray()));
            Assert.Throws<FormatException>(() => NetworkCodecs.Single.Encode(float.NaN));
            Assert.Throws<FormatException>(() => NetworkCodecs.Single.Decode(BitConverter.GetBytes(float.PositiveInfinity)));
        }

        [Test]
        public void Independent_command_schemas_route_inputs_with_a_different_registration_order()
        {
            var source = new GameplayContext();
            var handler = new Handler(source);
            var server = new PredictionServer(source, _ => source.Simulation.Run(() => { }));
            var peer = server.AddPeer(new NetworkCommandSchema().Register(IncrementCodec).Register(ResetCodec),
                new ReplicationPolicy(_ => true), _ => true);
            var target = new GameplayContext(mode: GameplayContextMode.Prediction);
            var client = new PredictionClient(target, new NetworkCommandSchema().Register(ResetCodec).Register(IncrementCodec),
                new ReplicationPolicy(_ => true), new PredictionPolicy(_ => false), _ => { });
            client.ReceiveState(peer.CaptureState());
            client.Send(new Increment(9)); client.Step();
            peer.ReceiveInputs(client.CreateInputPacket()); server.Step();
            client.ReceiveState(peer.CaptureState());
            Assert.That(handler.Value, Is.EqualTo(9));
            Assert.That(client.PendingFrames, Is.Zero);
        }

        [Test]
        public void Existing_explicit_id_byte_codecs_keep_their_wire_schema()
        {
            var source = Authority();
            var oldPolicy = new ReplicationPolicy(_ => true)
                .Allow<Kind>(1, value => BitConverter.GetBytes(value.Id), bytes => new Kind(BitConverter.ToInt32(bytes, 0)));
            var packet = new ReplicationPublisher(source, oldPolicy).Capture().ToBytes();
            Assert.That(BitConverter.ToInt32(packet, 53), Is.EqualTo(1));
            Assert.That(BitConverter.ToUInt64(packet, 4), Is.EqualTo(5114931326986070889UL));
            var compatible = new ReplicationPolicy(_ => true)
                .Allow<Kind>(1, value => BitConverter.GetBytes(value.Id), bytes => new Kind(BitConverter.ToInt32(bytes, 0)));
            Assert.That(ReplicationSnapshot.FromBytes(packet, compatible).EntityCount, Is.EqualTo(1));
        }
    }
}
