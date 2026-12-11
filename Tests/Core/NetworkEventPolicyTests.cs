using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class NetworkEventPolicyTests
    {
        private sealed class Payload
        {
            private readonly EntityId?[] _entities;
            private readonly Dictionary<EntityId, EntityId> _links;
            internal Payload(EntityId first, EntityId second)
            { _entities = new EntityId?[] { null, second }; _links = new Dictionary<EntityId, EntityId> { [first] = second }; }
        }
        private readonly struct Notice : IEvent
        {
            private readonly EntityId _subject;
            private readonly Payload _payload;
            internal Notice(EntityId subject, Payload payload) { _subject = subject; _payload = payload; }
        }
        [Test]
        public void Generated_event_references_use_each_recipients_model_policy_and_recheck_revocation_before_encoding()
        {
            var source = new GameplayContext(); EntityId first = default, second = default, secret = default;
            source.Simulation.Run(() => { first = source.World.Spawn(1).Id; second = source.World.Spawn(1).Id; secret = source.World.Spawn(1).Id; });
            var grantSecret = true;
            NetworkProfile Profile() => new NetworkProfile((world, recipient) => new ReplicationPolicy(entity =>
                entity.Id == first || entity.Id == second || (recipient == first && grantSecret && entity.Id == secret)).Allow<Kind>()).Event<Notice>();
            using var server = new NetworkServerSession(source, Profile(), (_, __) => { });
            var a = NetworkConnection.MemoryPair(); var b = NetworkConnection.MemoryPair();
            var firstWorld = new GameplayContext(mode: GameplayContextMode.Prediction);
            var secondWorld = new GameplayContext(mode: GameplayContextMode.Prediction);
            using var firstClient = new NetworkClientSession(firstWorld, Profile(), a.Client, (_, __) => { });
            using var secondClient = new NetworkClientSession(secondWorld, Profile(), b.Client, (_, __) => { });
            server.Attach(a.Server, first); server.Attach(b.Server, second); firstClient.Pump(); secondClient.Pump();
            var receivedFirst = 0; var receivedSecond = 0; var domainEvents = 0;
            using var firstEvents = firstClient.Events.Subscribe<Notice>(_ => receivedFirst++);
            using var secondEvents = secondClient.Events.Subscribe<Notice>(_ => receivedSecond++);
            using var domain = firstWorld.Events.Subscribe<Notice>(_ => domainEvents++);
            source.Simulation.Run(() => source.Events.Publish(new Notice(first, new Payload(first, secret))));
            server.Step(); firstClient.Pump(); secondClient.Pump();
            Assert.That(receivedFirst, Is.EqualTo(1)); Assert.That(receivedSecond, Is.Zero);
            Assert.That(secondWorld.World.IsAlive(secret), Is.False); Assert.That(domainEvents, Is.Zero);
            source.Simulation.Run(() => source.Events.Publish(new Notice(first, new Payload(first, secret))));
            grantSecret = false; server.Step(); firstClient.Pump(); secondClient.Pump();
            Assert.That(receivedFirst, Is.EqualTo(1)); Assert.That(firstWorld.World.IsAlive(secret), Is.False);
        }
        [Test]
        public void Custom_event_codecs_must_declare_reference_metadata_instead_of_silently_bypassing_privacy()
        {
            var codec = NetworkCodecs.Binary<Notice>("test", (writer, value) => { }, reader => default);
            Assert.Throws<ArgumentException>(() => new NetworkProfile((world, player) => new ReplicationPolicy(_ => true)).Event(codec));
        }
    }
}
