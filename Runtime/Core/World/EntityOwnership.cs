using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    /// <summary>Tracks direct ownership and its reverse index within one world.</summary>
    public sealed class EntityOwnership
    {
        private readonly World _world;
        private readonly Dictionary<EntityId, Link> _owners = new();
        private readonly Dictionary<EntityId, LinkedList<EntityId>> _children = new();
        private int _notificationDepth;

        internal bool IsNotifying => _notificationDepth != 0;

        internal EntityOwnership(World world) => _world = world;

        /// <summary>Raised with the child and former owner after a transfer, detach or destruction ends their link.</summary>
        public event Action<EntityId, EntityId> Released;

        /// <summary>Attaches or transfers a live child and its subtree. Reattaching to the same owner is a no-op.</summary>
        public void Attach(EntityId owner, EntityId child)
        {
            _world.EnsureStructuralWritable();
            _world.EnsureAlive(owner);
            _world.EnsureAlive(child);
            if (_owners.TryGetValue(child, out var previous) && previous.Owner == owner)
                return;

            for (EntityId? ancestor = owner; ancestor.HasValue; ancestor = OwnerOf(ancestor.Value))
                if (ancestor.Value == child)
                    throw new InvalidOperationException($"Attaching {child} to {owner} would create an ownership cycle.");

            var formerOwner = Unlink(child);
            if (!_children.TryGetValue(owner, out var children))
                _children.Add(owner, children = new LinkedList<EntityId>());
            _owners.Add(child, new Link(owner, children.AddLast(child)));
            if (formerOwner.HasValue)
                NotifyReleased(child, formerOwner.Value);
        }

        /// <summary>Separates a live child and its subtree from its immediate owner.</summary>
        public void Detach(EntityId child)
        {
            _world.EnsureStructuralWritable();
            _world.EnsureAlive(child);
            Release(child);
        }

        /// <summary>Returns null for a root or an unavailable child.</summary>
        public EntityId? OwnerOf(EntityId child) =>
            _owners.TryGetValue(child, out var link) ? link.Owner : (EntityId?)null;

        /// <summary>Checks whether a live entity is the root itself or belongs to its ownership subtree.</summary>
        public bool IsInSubtree(EntityId root, EntityId entity)
        {
            if (!_world.GetEntity(entity).HasValue) return false;

            for (EntityId? current = entity; current.HasValue; current = OwnerOf(current.Value))
                if (current.Value == root) return true;

            return false;
        }

        /// <summary>Returns a snapshot of direct children in attachment order.</summary>
        public IReadOnlyList<EntityId> ChildrenOf(EntityId owner)
        {
            if (!_children.TryGetValue(owner, out var children))
                return Array.Empty<EntityId>();

            var snapshot = new EntityId[children.Count];
            children.CopyTo(snapshot, 0);
            return snapshot;
        }

        internal EntityId? FirstChildOf(EntityId owner) =>
            _children.TryGetValue(owner, out var children) ? children.First.Value : (EntityId?)null;

        internal void Release(EntityId child)
        {
            var formerOwner = Unlink(child);
            if (formerOwner.HasValue)
                NotifyReleased(child, formerOwner.Value);
        }

        private void NotifyReleased(EntityId child, EntityId formerOwner)
        {
            _notificationDepth++;
            try { Released?.Invoke(child, formerOwner); }
            finally { _notificationDepth--; }
        }

        private EntityId? Unlink(EntityId child)
        {
            if (!_owners.Remove(child, out var link))
                return null;

            var children = link.Node.List;
            children.Remove(link.Node);
            if (children.Count == 0)
                _children.Remove(link.Owner);
            return link.Owner;
        }

        private readonly struct Link
        {
            public readonly EntityId Owner;
            public readonly LinkedListNode<EntityId> Node;

            public Link(EntityId owner, LinkedListNode<EntityId> node)
            {
                Owner = owner;
                Node = node;
            }
        }
    }

    /// <summary>Runs synchronously while the entity is still alive and before its owned children are selected.</summary>
    public interface IBeforeDestroyHandler
    {
        void BeforeDestroy(Entity entity);
    }
}
