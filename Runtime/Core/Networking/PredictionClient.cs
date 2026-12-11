using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    /// <summary>Fixed-tick local input, bounded resend history, authoritative restore, and replay of unconfirmed ticks.</summary>
    public sealed class PredictionClient : ICommandBus
    {
        private readonly GameplayContext _context;
        private readonly NetworkCommandSchema _commands;
        private readonly ReplicationPolicy _replication;
        private readonly ReplicationLimits _limits;
        private readonly PredictionPolicy _policy;
        private readonly ReplicationReceiver _receiver;
        private readonly Action<float> _step;
        private readonly List<PredictionInputFrame> _history = new();
        private readonly List<EncodedCommand> _queued = new();
        private Guid _session;
        private bool _busy;
        private long _sequence;
        private bool _enabled = true;
        private readonly EventBus _presentation = new(NullLog.Instance);
        private Dictionary<EntityId, (int Kind, NetworkSpawnId? Spawn)> _presented = new();

        public PredictionClient(GameplayContext context, NetworkCommandSchema commands, ReplicationPolicy replication,
            PredictionPolicy prediction, Action<float> step, int ticksPerSecond = 60, ReplicationLimits limits = null)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            if (context.Mode != GameplayContextMode.Prediction) throw new ArgumentException("Client needs a prediction context.");
            _commands = commands ?? throw new ArgumentNullException(nameof(commands));
            _replication = replication ?? throw new ArgumentNullException(nameof(replication));
            _policy = prediction ?? throw new ArgumentNullException(nameof(prediction));
            _step = step ?? throw new ArgumentNullException(nameof(step));
            if (ticksPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
            TicksPerSecond = ticksPerSecond; _limits = limits ?? new ReplicationLimits();
            _receiver = new ReplicationReceiver(context, replication, _limits);
            commands.Freeze(); prediction.Freeze();
        }
        public GameplayContext Context => _context;
        public int TicksPerSecond { get; }
        public long TickIndex { get; private set; }
        public long AuthorityTick { get; private set; }
        internal HashSet<Type> PredictedInputs { get; set; }
        public int PendingFrames => _history.Count;
        public int LastReplayTicks { get; private set; }
        public long TotalReplayTicks { get; private set; }
        public bool IsInitialized { get; private set; }
        public bool IsFaulted { get; private set; }
        public bool CanStep => IsInitialized && !IsFaulted && _history.Count < PredictionProtocol.MaxHistory;
        public bool PredictionEnabled => _enabled;
        public bool Predicts(EntityId id) => _enabled && _context.World.TryGetEntity(id, out var entity) && _policy.Entity(entity);
        public IEventSource Events => _presentation;
        public event Action<PredictionCommandReceipt> CommandConfirmed;
        public event Action Reconciled;

        /// <summary>Ok means accepted into the next local input tick, not accepted by the server.</summary>
        public CommandResult Send<TCommand>(in TCommand command) where TCommand : struct, ICommand
            => SendBoxed(command);

        internal CommandResult SendBoxed(ICommand command)
        {
            EnsureIdle();
            if (!IsInitialized) return CommandResult.Rejected(PredictionError.NotInitialized);
            if (IsFaulted) return CommandResult.Rejected(PredictionError.Faulted);
            if (_history.Count >= PredictionProtocol.MaxHistory) return CommandResult.Rejected(PredictionError.HistoryFull);
            if (_queued.Count >= PredictionProtocol.MaxCommandsPerTick) return CommandResult.Rejected(PredictionError.QueueFull);
            _queued.Add(_commands.EncodeBoxed(checked(++_sequence), command));
            return CommandResult.Ok;
        }

        public bool Step()
        {
            EnsureIdle();
            if (!CanStep) return false;
            ReplicationBoundary.Ensure(_context);
            var frame = new PredictionInputFrame(checked(TickIndex + 1), _queued.ToArray());
            _queued.Clear(); _history.Add(frame); TickIndex = frame.Tick;
            _busy = true;
            try { if (_enabled) Run(frame, false); return true; }
            catch { IsFaulted = true; throw; }
            finally { _busy = false; }
        }

        public byte[] CreateInputPacket()
        {
            EnsureIdle();
            if (!IsInitialized) throw new InvalidOperationException("Receive the authoritative bootstrap first.");
            return PredictionProtocol.Inputs(_session, TicksPerSecond, _commands.Fingerprint, _history);
        }

        public bool ReceiveState(byte[] packet)
        {
            EnsureIdle();
            var state = PredictionProtocol.ReadState(packet, _replication, _limits);
            if (state.Rate != TicksPerSecond || state.CommandSchema != _commands.Fingerprint ||
                (IsInitialized && state.Session != _session)) throw new FormatException("State connection, rate, or schema mismatch.");
            if (IsInitialized && state.Tick < AuthorityTick) return false;
            _busy = true;
            try
            {
                if (IsFaulted) _context.EventBus.ClearPending();
                Exception observerError = null;
                try { if (!_receiver.Apply(state.Snapshot)) return false; }
                catch (Exception error)
                {
                    if (_receiver.LastSequence != state.Snapshot.Sequence) throw;
                    observerError = error;
                }
                _session = state.Session; IsInitialized = true; IsFaulted = false;
                AuthorityTick = state.Tick; TickIndex = Math.Max(TickIndex, state.Tick);
                var confirmed = new List<PredictionCommandReceipt>();
                var receipts = new Dictionary<long, PredictionCommandReceipt>();
                foreach (var receipt in state.Receipts) receipts.Add(receipt.Sequence, receipt);
                foreach (var frame in _history)
                    if (frame.Tick <= state.Tick)
                        foreach (var command in frame.Commands)
                            confirmed.Add(receipts.TryGetValue(command.Sequence, out var receipt) ? receipt :
                                new PredictionCommandReceipt(frame.Tick, command.Sequence, AuthorityOutcome.NotRecorded,
                                    "Input tick was not received or its receipt is no longer retained."));
                _history.RemoveAll(frame => frame.Tick <= state.Tick);
                LastReplayTicks = 0;
                try
                {
                    if (_enabled) foreach (var frame in _history) { Run(frame, true); LastReplayTicks++; }
                }
                catch { IsFaulted = true; throw; }
                TotalReplayTicks += LastReplayTicks;
                foreach (var receipt in confirmed)
                    Notify(CommandConfirmed, callback => callback(receipt), ref observerError);
                Notify(Reconciled, callback => callback(), ref observerError);
                if (observerError != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(observerError).Throw();
                return true;
            }
            finally { _busy = false; }
        }

        public void SetPrediction(bool enabled)
        {
            EnsureIdle();
            if (_enabled == enabled) return;
            _enabled = enabled;
            if (!IsInitialized) return;
            _busy = true;
            try
            {
                Exception observerError;
                try
                {
                    observerError = _receiver.RestoreAccepted();
                    LastReplayTicks = 0;
                    if (enabled) foreach (var frame in _history) { Run(frame, true); LastReplayTicks++; }
                }
                catch { IsFaulted = true; throw; }
                Notify(Reconciled, callback => callback(), ref observerError);
                if (observerError != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(observerError).Throw();
            }
            finally { _busy = false; }
        }

        public void Deliver()
        {
            EnsureIdle(); _busy = true;
            try
            {
                _receiver.Deliver();
                var current = new Dictionary<EntityId, (int Kind, NetworkSpawnId? Spawn)>();
                var bySpawn = new Dictionary<NetworkSpawnId, EntityId>();
                foreach (var entity in _context.World.Query<Kind>())
                {
                    var spawn = _context.World.SpawnIdentity(entity.Id);
                    current.Add(entity.Id, (entity.Get<Kind>().Id, spawn));
                    if (spawn.HasValue) bySpawn.Add(spawn.Value, entity.Id);
                }
                var matched = new HashSet<EntityId>();
                foreach (var previous in _presented)
                {
                    if (current.TryGetValue(previous.Key, out var same) && same.Kind == previous.Value.Kind && Nullable.Equals(same.Spawn, previous.Value.Spawn))
                    { matched.Add(previous.Key); continue; }
                    if (previous.Value.Spawn is { } key && bySpawn.TryGetValue(key, out var id) && current[id].Kind == previous.Value.Kind)
                    { matched.Add(id); _presentation.Publish(new EntityReconciled(previous.Key, id, current[id].Kind)); }
                    else _presentation.Publish(new EntityDestroyed(previous.Key));
                }
                foreach (var entity in current)
                    if (!matched.Contains(entity.Key)) _presentation.Publish(new EntitySpawned(entity.Key, entity.Value.Kind));
                _presented = current;
                _presentation.Dispatch();
            }
            finally { _busy = false; }
        }

        private void Run(PredictionInputFrame frame, bool replay)
        {
            _context.World.Prediction.Begin(_policy, frame.Tick, replay, PredictedInputs);
            try
            {
                foreach (var input in frame.Commands)
                {
                    var command = _commands.Decode(input);
                    if (_context.World.Prediction.AllowsCommand(command))
                    {
                        _context.World.BeginInput(_session, input.Sequence);
                        try { _context.Commands.SendBoxed(command); }
                        finally { _context.World.EndInput(); }
                    }
                }
                _step(1f / TicksPerSecond);
            }
            finally { _context.World.Prediction.End(); }
            ReplicationBoundary.Ensure(_context);
        }
        private void EnsureIdle()
        {
            if (_busy) throw new InvalidOperationException("Prediction and reconciliation cannot be reentered.");
        }
        private static void Notify<T>(T listeners, Action<T> invoke, ref Exception firstError) where T : Delegate
        {
            if (listeners == null) return;
            foreach (T callback in listeners.GetInvocationList())
                try { invoke(callback); }
                catch (Exception error) { firstError ??= error; }
        }
    }
}
