using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    /// <summary>Tick-bound commands, restored with snapshots and replay. Delegates stay in the authority-only DomainScheduler.</summary>
    public sealed class CommandTimeline
    {
        internal sealed class Entry
        {
            internal NetworkSpawnId Id;
            internal long Tick;
            internal EntityId? Owner;
            internal bool CancelWithOwner, Shared;
            internal Guid Origin;
            internal ICommand Command;
        }
        private readonly GameplayContext _context;
        private readonly List<Entry> _pending = new();
        private NetworkCommandSchema _schema;
        private Func<World, EntityId, ICommand, bool> _visibility;
        private Func<Entity, bool> _ownerAvailable = entity => entity.IsAlive;
        private bool _running;
        internal CommandTimeline(GameplayContext context) => _context = context;
        public int Count => _pending.Count;
        public Func<Entity, bool> OwnerAvailable
        { get => _ownerAvailable; set => _ownerAvailable = value ?? throw new ArgumentNullException(nameof(value)); }
        internal void Bind(NetworkCommandSchema schema, Func<World, EntityId, ICommand, bool> visibility)
        {
            if (_schema != null && _schema.Fingerprint != schema.Fingerprint) throw new InvalidOperationException("Timeline command schema changed.");
            _schema = schema; _visibility = visibility;
        }
        public ScheduledCommand At<T>(long tick, in T command, EntityId? owner = null, bool cancelWithOwner = true) where T : struct, ICommand
        {
            var world = _context.World; world.EnsureWritable();
            if (tick <= world.SimulationTick) throw new ArgumentOutOfRangeException(nameof(tick), "Schedule for a future tick.");
            if (_pending.Count >= 256) throw new InvalidOperationException("Scheduled command budget exceeded.");
            if (world.IsPrediction && !world.Prediction.AllowsCommand(command)) throw new InvalidOperationException("Scheduled command is outside the prediction policy.");
            ICommand detached = _schema == null ? command : _schema.Decode(_schema.Encode(1, command));
            var id = world.NextActionIdentity();
            _pending.Add(new Entry { Id = id, Tick = tick, Command = detached, Owner = owner,
                CancelWithOwner = cancelWithOwner, Shared = world.SharedAction || world.InputSequence == 0, Origin = world.InputSequence == 0 ? Guid.Empty : world.ActionOrigin });
            return new ScheduledCommand(this, id);
        }
        public ScheduledCommand AfterTicks<T>(int delay, in T command, EntityId? owner = null, bool cancelWithOwner = true) where T : struct, ICommand
        {
            if (delay < 1) throw new ArgumentOutOfRangeException(nameof(delay));
            return At(checked(_context.World.SimulationTick + delay), command, owner, cancelWithOwner);
        }
        internal bool Contains(NetworkSpawnId id) => _pending.Exists(entry => entry.Id.Equals(id));
        public bool IsPending(NetworkSpawnId id) => Contains(id);
        /// <summary>Cancel a restored identity only when it belongs to the expected owner.</summary>
        public bool Cancel(NetworkSpawnId id, EntityId? owner)
        {
            if (!_pending.Exists(entry => entry.Id.Equals(id) && entry.Owner == owner)) return false;
            Cancel(id); return true;
        }
        internal void Cancel(NetworkSpawnId id)
        { if (!Contains(id)) return; _context.World.EnsureWritable(); _pending.RemoveAll(entry => entry.Id.Equals(id)); }
        /// <summary>Drain once after input and before systems. Execution checks ownership lifetime and current command policy again.</summary>
        public void Tick(long tick)
        {
            var world = _context.World; world.EnsureWritable();
            if (tick <= 0) throw new ArgumentOutOfRangeException(nameof(tick));
            if (_running || _context.Simulation.IsRunning) throw new InvalidOperationException("Timeline cannot be reentered or drained inside a simulation action.");
            world.SimulationTick = tick;
            if (_pending.Count != 0) _pending.RemoveAll(entry => entry.CancelWithOwner && entry.Owner is { } owner &&
                (!world.TryGetEntity(owner, out var entity) || !_ownerAvailable(entity)));
            if (_pending.Count == 0) return;
            _running = true;
            try
            {
                var due = _pending.FindAll(entry => entry.Tick <= tick);
                due.Sort((a, b) => { var c = a.Tick.CompareTo(b.Tick); if (c != 0) return c; c = a.Id.Session.CompareTo(b.Id.Session); if (c != 0) return c; c = a.Id.Command.CompareTo(b.Id.Command); return c != 0 ? c : a.Id.Ordinal.CompareTo(b.Id.Ordinal); });
                foreach (var entry in due)
                {
                    // A previous command may have cancelled this entry during the same drain.
                    if (!_pending.Remove(entry)) continue;
                    if (entry.Owner is { } owner && entry.CancelWithOwner && (!world.TryGetEntity(owner, out var entity) || !_ownerAvailable(entity))) continue;
                    if (world.IsPrediction && !world.Prediction.AllowsCommand(entry.Command)) continue;
                    var stream = World.DeriveAction(entry.Id.Session, 0x74696d656c696e65UL, entry.Id.Ordinal);
                    using (world.EnterAction(new ActionToken(stream, entry.Id.Command, entry.Shared, entry.Origin))) _context.Commands.SendBoxed(entry.Command);
                }
            }
            finally { _running = false; }
        }
        internal TimelineState Capture(ReplicationPolicy policy, Guid recipientStream)
        {
            var result = new TimelineState();
            if (_pending.Count == 0) return result;
            if (_schema == null) throw new InvalidOperationException("Bind a registered command schema before replicating scheduled commands.");
            result.Schema = _schema.Fingerprint;
            foreach (var entry in _pending)
            {
                if (!entry.Shared && entry.Origin != Guid.Empty && entry.Origin != recipientStream) continue;
                if (_visibility?.Invoke(_context.World, policy.Recipient ?? default, entry.Command) != true) continue;
                var allowed = true;
                void Check(EntityId id) { if (!_context.World.TryGetEntity(id, out var entity) || !policy.ShouldReplicateEntityToRecipient(entity)) allowed = false; }
                if (entry.CancelWithOwner && entry.Owner.HasValue) Check(entry.Owner.Value);
                var encoded = _schema.EncodeBoxed(1, entry.Command); _schema.VisitReferences(encoded, Check);
                if (!allowed) continue;
                result.Entries.Add(new TimelineEntry(entry.Id, entry.Tick, entry.CancelWithOwner ? entry.Owner : null, entry.CancelWithOwner, entry.Shared, entry.Origin, encoded));
            }
            return result;
        }
        internal List<Entry> Decode(TimelineState state)
        {
            if (state.Entries.Count > 0 && (_schema == null || state.Schema != _schema.Fingerprint)) throw new FormatException("Scheduled command schema mismatch.");
            var entries = new List<Entry>();
            foreach (var entry in state.Entries) entries.Add(new Entry { Id = entry.Id, Tick = entry.Tick, Owner = entry.Owner,
                CancelWithOwner = entry.CancelWithOwner, Shared = entry.Shared, Origin = entry.Origin, Command = _schema.Decode(entry.Command) });
            return entries;
        }
        internal void Restore(List<Entry> entries) { _pending.Clear(); _pending.AddRange(entries); }
    }
    public sealed class ScheduledCommand : IDisposable
    {
        private readonly CommandTimeline _timeline;
        public NetworkSpawnId Identity { get; }
        internal ScheduledCommand(CommandTimeline timeline, NetworkSpawnId id) { _timeline = timeline; Identity = id; }
        public bool IsPending => _timeline.Contains(Identity);
        public void Cancel() => _timeline.Cancel(Identity);
        public void Dispose() => Cancel();
    }
    internal sealed class TimelineState
    {
        internal ulong Schema;
        internal readonly List<TimelineEntry> Entries = new();
    }
    internal sealed class TimelineEntry
    {
        internal readonly NetworkSpawnId Id;
        internal readonly long Tick;
        internal readonly EntityId? Owner;
        internal readonly bool CancelWithOwner, Shared;
        internal readonly Guid Origin;
        internal readonly EncodedCommand Command;
        internal TimelineEntry(NetworkSpawnId id, long tick, EntityId? owner, bool cancelWithOwner, bool shared, Guid origin, EncodedCommand command)
        { Id = id; Tick = tick; Owner = owner; CancelWithOwner = cancelWithOwner; Shared = shared; Origin = origin; Command = command; }
    }
}
