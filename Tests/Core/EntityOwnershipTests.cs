using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class EntityOwnershipTests
    {
        [Test]
        public void Attach_transfers_the_subtree_immediately_and_is_idempotent()
        {
            var context = new GameplayContext();
            var world = context.World;
            var owner = world.Spawn(1);
            var next = world.Spawn(1);
            var bag = world.Spawn(1);
            var other = world.Spawn(1);
            var contents = world.Spawn(1);
            var links = world.Ownership;

            context.Simulation.Run(() =>
            {
                links.Attach(owner.Id, bag.Id);
                links.Attach(owner.Id, other.Id);
                links.Attach(owner.Id, bag.Id);
                links.Attach(bag.Id, contents.Id);
                Assert.That(links.ChildrenOf(owner.Id), Is.EqualTo(new[] { bag.Id, other.Id }));

                using (world.Defer())
                {
                    links.Attach(next.Id, bag.Id);
                    Assert.That(links.OwnerOf(bag.Id), Is.EqualTo(next.Id));
                    Assert.That(links.OwnerOf(contents.Id), Is.EqualTo(bag.Id));
                    Assert.That(links.ChildrenOf(next.Id), Is.EqualTo(new[] { bag.Id }));
                    Assert.That(links.ChildrenOf(owner.Id), Is.EqualTo(new[] { other.Id }));
                }
            });

            links.Detach(bag.Id);
            links.Detach(bag.Id);
            Assert.That(links.OwnerOf(bag.Id), Is.Null);
            Assert.That(links.ChildrenOf(next.Id), Is.Empty);
            Assert.That(links.ChildrenOf(bag.Id), Is.EqualTo(new[] { contents.Id }));
        }

        [Test]
        public void Invalid_attachments_keep_the_existing_ownership()
        {
            var world = new World();
            var owner = world.Spawn(1);
            var child = world.Spawn(1);
            var grandchild = world.Spawn(1);
            var gone = world.Spawn(1);
            gone.Destroy();
            var reuse = world.Spawn(1);
            var links = world.Ownership;
            links.Attach(owner.Id, child.Id);
            links.Attach(child.Id, grandchild.Id);

            Assert.Throws<InvalidOperationException>(() => links.Attach(child.Id, child.Id));
            Assert.Throws<InvalidOperationException>(() => links.Attach(grandchild.Id, child.Id));
            Assert.Throws<EntityNotAliveException>(() => links.Attach(gone.Id, child.Id));
            Assert.Throws<EntityNotAliveException>(() => links.Attach(owner.Id, gone.Id));
            Assert.That(links.OwnerOf(child.Id), Is.EqualTo(owner.Id));
            Assert.That(links.OwnerOf(reuse.Id), Is.Null);
            Assert.That(links.ChildrenOf(gone.Id), Is.Empty);

            var otherWorld = new World();
            otherWorld.Spawn(1);
            otherWorld.Spawn(1);
            Assert.That(otherWorld.Ownership.OwnerOf(child.Id), Is.Null);
        }

        [Test]
        public void Children_snapshot_allows_detaching_every_current_child()
        {
            var world = new World();
            var root = world.Spawn(1);
            var first = world.Spawn(1);
            var second = world.Spawn(1);
            world.Ownership.Attach(root.Id, first.Id);
            world.Ownership.Attach(root.Id, second.Id);

            foreach (var id in world.Ownership.ChildrenOf(root.Id))
                world.Ownership.Detach(id);

            Assert.That(world.Ownership.OwnerOf(first.Id), Is.Null);
            Assert.That(world.Ownership.OwnerOf(second.Id), Is.Null);
            Assert.That(world.Ownership.ChildrenOf(root.Id), Is.Empty);
        }

        [Test]
        public void Handlers_run_in_order_and_reparented_subtrees_survive_the_cascade()
        {
            var world = new World();
            var root = world.Spawn(1);
            var first = world.Spawn(1);
            var moved = world.Spawn(1);
            var bag = world.Spawn(1);
            var contents = world.Spawn(1);
            var guardian = world.Spawn(1);
            var links = world.Ownership;
            links.Attach(root.Id, first.Id);
            links.Attach(root.Id, moved.Id);
            links.Attach(root.Id, bag.Id);
            links.Attach(bag.Id, contents.Id);
            var calls = new List<(EntityId, int)>();
            world.RegisterBeforeDestroyHandler(new Handler(entity =>
            {
                calls.Add((entity.Id, 1));
                Assert.That(entity.Get<Kind>(), Is.Not.Null);
                if (entity.Id == root.Id)
                {
                    Assert.That(links.ChildrenOf(root.Id).Count, Is.EqualTo(3));
                    root.Destroy();
                    links.Detach(bag.Id);
                }
                if (entity.Id == first.Id)
                    links.Attach(guardian.Id, moved.Id);
            }));
            world.RegisterBeforeDestroyHandler(new Handler(entity => calls.Add((entity.Id, 2))));

            using (world.Defer())
            {
                world.Destroy(root.Id);
                Assert.That(root.IsAlive || first.IsAlive, Is.False);
                Assert.That(world.DrainDestroyed(), Is.Empty);
                Assert.That(world.Spawn(1).Id.Index, Is.Not.EqualTo(first.Id.Index));
            }
            world.Flush();

            Assert.That(calls, Is.EqualTo(new[] { (root.Id, 1), (root.Id, 2), (first.Id, 1), (first.Id, 2) }));
            Assert.That(world.DrainDestroyed(), Is.EqualTo(new[] { first.Id, root.Id }));
            Assert.That(world.DrainDestroyed(), Is.Empty);
            Assert.That(links.OwnerOf(moved.Id), Is.EqualTo(guardian.Id));
            Assert.That(links.OwnerOf(contents.Id), Is.EqualTo(bag.Id));
            var reused = world.Spawn(1);
            Assert.That(reused.Id.Index, Is.EqualTo(first.Id.Index));
            Assert.That(reused.Id.Generation, Is.Not.EqualTo(first.Id.Generation));
            Assert.That(links.OwnerOf(reused.Id), Is.Null);
        }

        [Test]
        public void Children_attached_by_handlers_are_part_of_the_same_cascade()
        {
            var world = new World();
            var root = world.Spawn(1);
            var first = world.Spawn(1);
            var late = world.Spawn(1);
            world.Ownership.Attach(root.Id, first.Id);
            world.RegisterBeforeDestroyHandler(new Handler(entity =>
            {
                if (entity.Id == first.Id)
                    world.Ownership.Attach(root.Id, late.Id);
            }));

            root.Destroy();

            Assert.That(world.DrainDestroyed(), Is.EqualTo(new[] { first.Id, late.Id, root.Id }));
        }

        [Test]
        public void Destroying_a_child_cleans_its_incoming_link_and_cascades()
        {
            var world = new World();
            var owner = world.Spawn(1);
            var child = world.Spawn(1);
            var contents = world.Spawn(1);
            world.Ownership.Attach(owner.Id, child.Id);
            world.Ownership.Attach(child.Id, contents.Id);

            child.Destroy();

            Assert.That(owner.IsAlive, Is.True);
            Assert.That(world.Ownership.ChildrenOf(owner.Id), Is.Empty);
            Assert.That(world.DrainDestroyed(), Is.EqualTo(new[] { contents.Id, child.Id }));
        }

        [Test]
        public void Nested_destroy_of_an_ancestor_does_not_repeat_the_active_child()
        {
            var world = new World();
            var parent = world.Spawn(1);
            var child = world.Spawn(1);
            var contents = world.Spawn(1);
            world.Ownership.Attach(parent.Id, child.Id);
            world.Ownership.Attach(child.Id, contents.Id);
            var visited = new List<EntityId>();
            world.RegisterBeforeDestroyHandler(new Handler(entity =>
            {
                visited.Add(entity.Id);
                if (entity.Id != child.Id)
                    return;
                parent.Destroy();
                Assert.That(parent.IsAlive, Is.False);
                Assert.That(entity.IsAlive, Is.True);
            }));

            child.Destroy();
            Assert.That(visited, Is.EqualTo(new[] { child.Id, parent.Id, contents.Id }));
            Assert.That(world.DrainDestroyed(), Is.EqualTo(new[] { parent.Id, contents.Id, child.Id }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void A_throw_leaves_live_links_consistent_and_allows_retry(bool deferred)
        {
            var world = new World();
            var root = world.Spawn(1);
            var first = world.Spawn(1);
            var broken = world.Spawn(1);
            var saved = world.Spawn(1);
            world.Ownership.Attach(root.Id, first.Id);
            world.Ownership.Attach(root.Id, broken.Id);
            world.Ownership.Attach(broken.Id, saved.Id);
            var fail = true;
            world.RegisterBeforeDestroyHandler(new Handler(entity =>
            {
                if (entity.Id != broken.Id || !fail)
                    return;
                world.Ownership.Detach(saved.Id);
                throw new InvalidOperationException("test");
            }));

            using var scope = deferred ? world.Defer() : default;
            Assert.Throws<InvalidOperationException>(root.Destroy);
            Assert.That(root.IsAlive && broken.IsAlive && saved.IsAlive, Is.True);
            Assert.That(first.IsAlive, Is.False);
            Assert.That(world.Ownership.ChildrenOf(root.Id), Is.EqualTo(new[] { broken.Id }));
            Assert.That(world.Ownership.OwnerOf(broken.Id), Is.EqualTo(root.Id));
            Assert.That(world.Ownership.OwnerOf(saved.Id), Is.Null);

            fail = false;
            root.Destroy();
            world.Flush();
            Assert.That(world.DrainDestroyed(), Is.EqualTo(new[] { first.Id, broken.Id, root.Id }));
            Assert.That(saved.IsAlive, Is.True);
        }

        [Test]
        public void Fingerprint_includes_child_order()
        {
            var world = new World();
            var root = world.Spawn(1);
            var first = world.Spawn(1);
            var second = world.Spawn(1);
            world.Ownership.Attach(root.Id, first.Id);
            world.Ownership.Attach(root.Id, second.Id);
            var fingerprint = WorldFingerprint.Of(world);

            world.Ownership.Detach(first.Id);
            world.Ownership.Attach(root.Id, first.Id);

            Assert.That(WorldFingerprint.Of(world), Is.Not.EqualTo(fingerprint));
        }

        [Test]
        public void Cascade_visits_only_the_subtree_in_a_large_world_and_handles_deep_ownership()
        {
            const int unrelated = 100_000;
            const int depth = 10_000;
            var world = new World();
            for (var i = 0; i < unrelated; i++)
                world.Spawn(1);

            var tip = world.Spawn(2);
            var root = tip;
            for (var i = 1; i < depth; i++)
            {
                var parent = world.Spawn(2);
                world.Ownership.Attach(parent.Id, root.Id);
                root = parent;
            }

            var visited = new List<EntityId>();
            world.RegisterBeforeDestroyHandler(new Handler(entity => visited.Add(entity.Id)));
            Assert.That(world.Ownership.ChildrenOf(root.Id).Count, Is.EqualTo(1));

            root.Destroy();

            Assert.That(visited, Has.Count.EqualTo(depth));
            Assert.That(world.Count, Is.EqualTo(unrelated));
            var destroyed = world.DrainDestroyed();
            Assert.That(destroyed.Distinct().Count(), Is.EqualTo(depth));
            Assert.That(destroyed[0], Is.EqualTo(tip.Id));
            Assert.That(destroyed[depth - 1], Is.EqualTo(root.Id));
        }

        private sealed class Handler : IBeforeDestroyHandler
        {
            private readonly Action<Entity> _apply;

            public Handler(Action<Entity> apply) => _apply = apply;

            public void BeforeDestroy(Entity entity) => _apply(entity);
        }
    }
}
