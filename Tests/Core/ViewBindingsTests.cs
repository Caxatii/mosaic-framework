using System;
using System.Collections.Generic;
using Mosaic.Core;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class ViewBindingsTests
    {
        private static readonly EntityId Actor = new EntityId(0, 0);
        private static readonly EntityId Other = new EntityId(1, 0);

        [Test]
        public void Real_setters_publish_only_changed_properties_of_the_bound_instance()
        {
            using var bindings = new ViewBindings();
            var actor = new ActorModel();
            var other = new ActorModel();
            var current = new List<int>();
            var otherCurrent = new List<int>();
            var ratio = new List<(int, float)>();

            bindings.Watch(Actor, actor, model => model.Current, current.Add);
            bindings.Watch(Other, other, model => model.Current, otherCurrent.Add);
            bindings.Watch(Actor, actor, model => model.Current, model => model.Max, (value, max) => ratio.Add((value, max)));
            Assert.That(current, Is.EqualTo(new[] { 40 }));
            Assert.That(otherCurrent, Is.EqualTo(new[] { 40 }));
            Assert.That(ratio, Is.EqualTo(new[] { (40, 100f) }));

            actor.SetMax(80);
            actor.SetMax(60);
            bindings.Flush();
            Assert.That(current, Is.EqualTo(new[] { 40 }));
            Assert.That(ratio, Is.EqualTo(new[] { (40, 100f), (40, 60f) }));

            actor.SetCurrent(39);
            actor.SetCurrent(38);
            other.SetCurrent(37);
            Assert.That(current, Has.Count.EqualTo(1));
            bindings.Flush();

            actor.SetCurrent(38);
            other.SetCurrent(37);
            actor.SetMax(60);
            bindings.Flush();
            Assert.That(current, Is.EqualTo(new[] { 40, 38 }));
            Assert.That(otherCurrent, Is.EqualTo(new[] { 40, 37 }));
            Assert.That(ratio, Is.EqualTo(new[] { (40, 100f), (40, 60f), (38, 60f) }));
        }

        [Test]
        public void Individual_unbind_keeps_another_widget_and_ignores_a_stale_update_after_reuse()
        {
            using var bindings = new ViewBindings();
            var actor = new ActorModel();
            var nextActor = new ActorModel();
            nextActor.SetCurrent(30);
            var widget = new List<int>();
            var independent = new List<int>();
            var token = bindings.Watch(Actor, actor, model => model.Current, widget.Add);
            bindings.Watch(Actor, actor, model => model.Current, independent.Add);

            actor.SetCurrent(15);
            token.Dispose();
            token.Dispose();
            bindings.Watch(Other, nextActor, model => model.Current, widget.Add);
            bindings.Flush();

            Assert.That(widget, Is.EqualTo(new[] { 40, 30 }));
            Assert.That(independent, Is.EqualTo(new[] { 40, 15 }));
        }

        [Test]
        public void Unbind_and_dispose_cancel_already_queued_updates()
        {
            using var bindings = new ViewBindings();
            var actor = new ActorModel();
            var values = new List<int>();
            bindings.Watch(Actor, actor, model => model.Current, values.Add);
            bindings.Watch(Actor, actor, model => model.Current, values.Add);
            bindings.Watch(Other, actor, model => model.Current, values.Add);
            actor.SetCurrent(30);
            bindings.Unbind(Actor);
            bindings.Flush();
            Assert.That(values, Is.EqualTo(new[] { 40, 40, 40, 30 }));

            actor.SetCurrent(20);
            bindings.Dispose();
            actor.SetCurrent(10);
            bindings.Flush();
            Assert.That(values, Has.Count.EqualTo(4));
            Assert.Throws<ObjectDisposedException>(() => bindings.Watch(Actor, actor, model => model.Current, values.Add));
        }

        [Test]
        public void Changes_during_delivery_survive_and_detaching_another_widget_is_safe()
        {
            using var bindings = new ViewBindings();
            var actor = new ActorModel();
            var first = new List<int>();
            var second = new List<int>();
            IDisposable token = null;
            bindings.Watch(Actor, actor, model => model.Current, value =>
            {
                first.Add(value);
                if (value != 30)
                    return;
                token.Dispose();
                actor.SetCurrent(20);
                bindings.Flush();
            });
            token = bindings.Watch(Actor, actor, model => model.Current, second.Add);

            actor.SetCurrent(30);
            bindings.Flush();
            Assert.That(first, Is.EqualTo(new[] { 40, 30 }));
            Assert.That(second, Is.EqualTo(new[] { 40 }));
            bindings.Flush();
            Assert.That(first, Is.EqualTo(new[] { 40, 30, 20 }));
        }

        [Test]
        public void A_failed_handler_keeps_later_work_queued()
        {
            using var bindings = new ViewBindings();
            var actor = new ActorModel();
            var values = new List<int>();
            bindings.Watch(Actor, actor, model => model.Current, value =>
            {
                if (value == 25)
                    throw new InvalidOperationException("widget failed");
            });
            bindings.Watch(Other, actor, model => model.Current, values.Add);

            actor.SetCurrent(25);
            Assert.Throws<InvalidOperationException>(() => bindings.Flush());
            Assert.That(values, Is.EqualTo(new[] { 40 }));
            bindings.Flush();
            Assert.That(values, Is.EqualTo(new[] { 40, 25 }));
        }

        [Test]
        public void Selector_must_be_a_direct_marked_property()
        {
            using var bindings = new ViewBindings();
            var actor = new ActorModel();
            Assert.Throws<ArgumentException>(() => bindings.Watch(Actor, actor, model => model.Plain, _ => { }));
            Assert.Throws<ArgumentException>(() => bindings.Watch(Actor, actor, model => model.Current + 1, _ => { }));
            Assert.Throws<ArgumentException>(() => bindings.Watch(Actor, actor, model => actor.Current, _ => { }));
            Assert.Throws<ArgumentException>(() => bindings.Watch<ActorModel, object>(Actor, actor, model => model.Current, _ => { }));
        }

        [Test]
        public void Binding_state_is_excluded_from_world_fingerprints_and_field_saves()
        {
            var world = new World();
            var actor = world.Spawn(1);
            var model = new ActorModel();
            actor.Add(model);
            var fingerprint = WorldFingerprint.Of(world);
            var serializer = new JsonFieldSerializer();
            var save = serializer.Write(model);
            using var bindings = new ViewBindings();
            bindings.Watch(actor.Id, model, value => value.Current, _ => { });

            Assert.That(WorldFingerprint.Of(world), Is.EqualTo(fingerprint));
            Assert.That(serializer.Write(model), Is.EqualTo(save));
            Assert.That(serializer.Read<ActorModel>(save).Saved, Is.EqualTo(42));
        }

        [Test]
        public void Inherited_properties_share_one_instance_state()
        {
            using var bindings = new ViewBindings();
            var model = new EliteModel();
            var values = new List<(int, int)>();
            bindings.Watch(Actor, model, actor => actor.Current, actor => actor.Armor, (health, armor) => values.Add((health, armor)));
            model.SetCurrent(12);
            model.Armor = 7;
            bindings.Flush();
            Assert.That(values, Is.EqualTo(new[] { (40, 0), (12, 7) }));
            Assert.That(typeof(EliteModel).GetFields(System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly),
                Has.None.Matches<System.Reflection.FieldInfo>(field => field.Name == "<Mosaic.HasObservers>"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Shallow_copy_has_independent_subscriptions(bool writeBeforeWatch)
        {
            using var bindings = new ViewBindings();
            var original = new ActorModel();
            var originals = new List<int>();
            var copies = new List<int>();
            bindings.Watch(Actor, original, model => model.Current, originals.Add);
            var copy = original.Copy();
            if (writeBeforeWatch)
                copy.SetCurrent(30);
            bindings.Flush();
            bindings.Watch(Other, copy, model => model.Current, copies.Add);
            copy.SetCurrent(20);
            bindings.Flush();
            original.SetCurrent(10);
            bindings.Flush();
            Assert.That(originals, Is.EqualTo(new[] { 40, 10 }));
            Assert.That(copies, Is.EqualTo(new[] { writeBeforeWatch ? 30 : 40, 20 }));
        }

        [Serializable]
        private class ActorModel : IModel
        {
            public int Saved = 42;
            public int Plain { get; set; }
            [Observable] public int Current { get; private set; } = 40;
            [Observable] public float Max { get; private set; } = 100;

            public void SetCurrent(int value) => Current = value;
            public ActorModel Copy() => (ActorModel)MemberwiseClone();
            public void SetMax(float value) => Max = value;
        }

        private sealed class EliteModel : ActorModel
        {
            [Observable] public int Armor { get; set; }
        }
    }
}
