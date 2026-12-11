using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Mosaic.Core
{
    // Versioned envelope shared by independent session clocks. The inner prediction protocol remains bounded.
    internal static class SessionPacket
    {
        internal const int Magic = 0x4d534e33;
        internal static void Header(BinaryWriter writer, byte kind) { writer.Write(Magic); writer.Write(kind); }
        internal static void Header(BinaryReader reader, byte kind)
        { if (reader.ReadInt32() != Magic || reader.ReadByte() != kind) throw new FormatException("Session protocol mismatch."); }
        internal static void Command(BinaryWriter writer, EncodedCommand command)
        { writer.Write(command.Sequence); writer.Write(command.Id); NetworkPacket.Bytes(writer, command.Payload); }
        internal static EncodedCommand Command(BinaryReader reader)
        {
            var sequence = reader.ReadInt64(); var id = reader.ReadInt32();
            if (sequence <= 0 || id <= 0) throw new FormatException("Invalid action identity.");
            return new EncodedCommand(sequence, id, NetworkPacket.Bytes(reader, PredictionProtocol.MaxCommandBytes));
        }
    }

    /// <summary>Owns authority ticks, recipient snapshots, action deduplication, and connection lifetime.</summary>
    public sealed class NetworkServerSession : IDisposable
    {
        private sealed class Peer
        {
            internal INetworkConnection Connection;
            internal PredictionPeer Prediction;
            internal ReplicationPolicy Models;
            internal EntityId Owner;
            internal Guid Id = Guid.NewGuid();
            internal double Echo;
            internal long High;
            internal long EventSequence;
            internal readonly List<(long Sequence, NetworkEventRule Rule, IEvent Value, long Input, int Ordinal, Guid Action)> Events = new();
            internal readonly SortedDictionary<long, EncodedCommand> Pending = new();
            internal readonly SortedDictionary<long, PredictionCommandReceipt> Results = new();
            internal readonly SortedDictionary<long, PredictionCommandReceipt> Expired = new();
        }
        private readonly NetworkProfile _profile;
        private readonly PredictionServer _server;
        private readonly GameplayContext _context;
        private readonly FixedStepClock _clock;
        private readonly List<Peer> _peers = new();
        private readonly List<IDisposable> _subscriptions = new();
        private bool _disposed;
        private bool _busy;
        public NetworkServerSession(GameplayContext context, NetworkProfile profile, Action<long, float> simulate, int ticksPerSecond = 60)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _profile = profile ?? throw new ArgumentNullException(nameof(profile));
            if (simulate == null) throw new ArgumentNullException(nameof(simulate));
            profile.Freeze(); _clock = new FixedStepClock(ticksPerSecond);
            context.Timeline.Bind(profile.Commands, profile.TimelineVisibility);
            _server = new PredictionServer(context, delta => simulate(_clock.TickIndex, delta), ticksPerSecond);
            foreach (var rule in profile.Events.Values)
                _subscriptions.Add(rule.Subscribe(context.Events, (eventRule, value) =>
                {
                    var input = profile.PredictedEvents.Contains(eventRule.Id) ? context.World.InputSequence : 0;
                    var ordinal = input == 0 ? 0 : context.World.NextPredictionEvent(eventRule.Id);
                    foreach (var peer in _peers)
                        if (eventRule.CanSendToRecipient(context.World, peer.Owner, peer.Models, value))
                        {
                            peer.Events.Add((++peer.EventSequence, eventRule, value,
                                context.World.SharedAction || peer.Prediction.Session == context.World.ActionOrigin ? input : 0,
                                input != 0 && (context.World.SharedAction || peer.Prediction.Session == context.World.ActionOrigin) ? ordinal : 0,
                                input != 0 && (context.World.SharedAction || peer.Prediction.Session == context.World.ActionOrigin) ? context.World.InputSession : Guid.Empty));
                            if (peer.Events.Count > 128) peer.Events.RemoveAt(0);
                        }
                }));
        }
        public long TickIndex => _server.TickIndex;
        public int ConnectionCount => _peers.Count;
        public float Alpha => _clock.Alpha;
        public event Action<EntityId> Disconnected;
        /// <summary>The host authenticates and creates the player before assigning this connection.</summary>
        public EntityId Attach(INetworkConnection connection, Func<EntityId> join, Action<EntityId> rollback)
        {
            EnsureIdle();
            if (connection == null || !connection.IsOpen)
                throw new ArgumentException("An open connection is required.", nameof(connection));
            if (join == null) throw new ArgumentNullException(nameof(join));
            if (rollback == null) throw new ArgumentNullException(nameof(rollback));
            foreach (var peer in _peers)
                if (ReferenceEquals(peer.Connection, connection))
                    throw new ArgumentException("Connection is already assigned.", nameof(connection));

            EntityId? player = null;
            try
            {
                player = join();
                AttachCore(connection, player.Value, notifyFailedJoin: false);
                return player.Value;
            }
            catch
            {
                try { if (player.HasValue) rollback(player.Value); }
                finally { connection.Dispose(); }
                throw;
            }
        }

        public void Attach(INetworkConnection connection, EntityId player) =>
            AttachCore(connection, player, notifyFailedJoin: true);

        private void AttachCore(INetworkConnection connection, EntityId player, bool notifyFailedJoin)
        {
            EnsureIdle();
            if (connection == null || !connection.IsOpen) throw new ArgumentException("An open connection is required.");
            if (!_context.World.GetEntity(player).HasValue) throw new ArgumentException("Assigned player must exist on the authority.");
            foreach (var existing in _peers)
                if (existing.Owner == player || ReferenceEquals(existing.Connection, connection)) throw new ArgumentException("Player or connection is already assigned.");
            var peer = new Peer { Connection = connection, Owner = player };
            peer.Models = _profile.Models(_context.World, player);
            peer.Prediction = _server.AddPeer(_profile.Commands, peer.Models,
                command => _profile.IsContinuousInput(command.GetType()) && _profile.Authorize(player, command));
            _peers.Add(peer);
            try { SendState(peer); }
            catch { Remove(peer, notifyFailedJoin); throw; }
        }
        /// <summary>Accepts a bounded batch on the simulation thread before advancing the authority.</summary>
        public int Advance(double seconds, TcpNetworkListener listener, Action<INetworkConnection> join,
            int capacity, int acceptBudget = 8)
        {
            EnsureIdle();
            if (listener == null) throw new ArgumentNullException(nameof(listener));
            if (join == null) throw new ArgumentNullException(nameof(join));
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            if (acceptBudget <= 0) throw new ArgumentOutOfRangeException(nameof(acceptBudget));
            if (listener.Error != null) throw new InvalidOperationException("Server listener failed.", listener.Error);

            for (var count = 0; count < acceptBudget && listener.TryAccept(out var connection); count++)
            {
                if (!connection.IsOpen || ConnectionCount >= capacity)
                {
                    connection.Dispose();
                    continue;
                }

                try { join(connection); }
                catch (IOException) { connection.Dispose(); }
                catch (ArgumentException) when (!connection.IsOpen) { connection.Dispose(); }
                catch (InvalidOperationException) when (!connection.IsOpen) { connection.Dispose(); }
                catch { connection.Dispose(); throw; }
            }

            return Advance(seconds);
        }

        public int Advance(double seconds)
        {
            EnsureIdle(); _busy = true;
            try { PumpCore(); return _clock.Advance(seconds, Tick); }
            finally { _busy = false; }
        }
        public void Step()
        { EnsureIdle(); _busy = true; try { PumpCore(); _clock.Step(Tick); } finally { _busy = false; } }
        public void Pump()
        {
            EnsureIdle(); _busy = true; try { PumpCore(); } finally { _busy = false; }
        }
        private void PumpCore()
        {
            foreach (var peer in _peers.ToArray())
            {
                try
                {
                    for (var count = 0; count < 64 && peer.Connection.TryReceive(out var packet); count++) Receive(peer, packet);
                    if (!peer.Connection.IsOpen) Remove(peer);
                }
                catch (Exception error) when (error is FormatException || error is IOException || error is ArgumentException)
                { Remove(peer); }
            }
        }
        private void Receive(Peer peer, byte[] packet)
        {
            var decoded = NetworkPacket.Read(packet, reader =>
            {
                SessionPacket.Header(reader, 1);
                if (NetworkPacket.Guid(reader) != peer.Id) throw new FormatException("Wrong session identity.");
                if (reader.ReadUInt64() != _profile.EventSchema) throw new FormatException("Event schema mismatch.");
                var acknowledged = reader.ReadInt64();
                if (acknowledged < 0 || acknowledged > peer.EventSequence) throw new FormatException("Invalid event acknowledgement.");
                var echo = reader.ReadDouble();
                if (double.IsNaN(echo) || double.IsInfinity(echo) || echo < 0) throw new FormatException("Invalid echo token.");
                var inputs = NetworkPacket.Bytes(reader, NetworkPacket.MaximumBytes);
                var actions = new List<EncodedCommand>();
                var count = NetworkPacket.Count(reader, 64);
                long previous = 0;
                for (var i = 0; i < count; i++)
                {
                    var action = SessionPacket.Command(reader);
                    if (action.Sequence <= previous) throw new FormatException("Actions must be ordered.");
                    previous = action.Sequence;
                    if (!_profile.IsAction(_profile.Commands.Decode(action).GetType())) throw new FormatException("Unregistered action.");
                    actions.Add(action);
                }
                return (echo, inputs, actions, acknowledged);
            });
            peer.Prediction.ReceiveInputs(decoded.inputs);
            peer.Echo = decoded.echo;
            peer.Events.RemoveAll(value => value.Sequence <= decoded.acknowledged);
            foreach (var action in decoded.actions)
            {
                if (peer.Results.ContainsKey(action.Sequence) || peer.Pending.ContainsKey(action.Sequence)) continue;
                if (action.Sequence <= peer.High - 512)
                {
                    if (peer.Expired.Count < 64) peer.Expired[action.Sequence] = new PredictionCommandReceipt(TickIndex, action.Sequence, AuthorityOutcome.NotRecorded, "Action confirmation expired.");
                    continue;
                }
                if (peer.Pending.Count >= 64) throw new FormatException("Action queue is full.");
                peer.Pending.Add(action.Sequence, action);
            }
        }
        private void Tick()
        {
            foreach (var peer in _peers)
            {
                var processed = 0;
                foreach (var pair in new List<KeyValuePair<long, EncodedCommand>>(peer.Pending))
                {
                    if (processed++ == 8) break;
                    var command = _profile.Commands.Decode(pair.Value);
                    var result = !_profile.Authorize(peer.Owner, command) ? CommandResult.Rejected(NetworkCommandError.NotAuthorized) :
                        !_context.Commands.Handles(command.GetType()) ? CommandResult.Rejected(NetworkCommandError.NoHandler) : _context.Commands.SendBoxed(command);
                    peer.Pending.Remove(pair.Key); peer.High = Math.Max(peer.High, pair.Key);
                    peer.Results[pair.Key] = new PredictionCommandReceipt(TickIndex + 1, pair.Key,
                        result.IsOk ? AuthorityOutcome.Accepted : AuthorityOutcome.Rejected, result.Reason?.ToString() ?? "");
                }
                while (peer.Results.Count > 512)
                { using var iterator = peer.Results.Keys.GetEnumerator(); iterator.MoveNext(); peer.Results.Remove(iterator.Current); }
            }
            _server.Step();
            foreach (var peer in _peers.ToArray())
            {
                if (!peer.Connection.IsOpen) { Remove(peer); continue; }
                try { SendState(peer); }
                catch (IOException) { Remove(peer); }
                catch (InvalidOperationException) when (!peer.Connection.IsOpen) { Remove(peer); }
            }
        }
        private void SendState(Peer peer) => peer.Connection.Send(NetworkPacket.Write(writer =>
        {
            SessionPacket.Header(writer, 2); writer.Write(peer.Id.ToByteArray());
            writer.Write(_profile.EventSchema);
            NetworkStateIO.WriteEntityId(writer, peer.Owner); writer.Write(peer.Echo);
            NetworkPacket.Bytes(writer, peer.Prediction.CaptureState());
            var results = new SortedDictionary<long, PredictionCommandReceipt>(peer.Results);
            foreach (var value in peer.Expired) results[value.Key] = value.Value;
            writer.Write(results.Count);
            foreach (var receipt in results.Values)
            { writer.Write(receipt.Sequence); writer.Write(receipt.Tick); writer.Write((byte)receipt.Outcome); NetworkStateIO.WriteString(writer, receipt.Reason); }
            peer.Expired.Clear();
            peer.Events.RemoveAll(value => !value.Rule.CanSendToRecipient(_context.World, peer.Owner, peer.Models, value.Value));
            writer.Write(peer.Events.Count);
            foreach (var value in peer.Events)
            { writer.Write(value.Sequence); writer.Write(value.Rule.Id); writer.Write(value.Input); writer.Write(value.Ordinal); writer.Write(value.Action.ToByteArray()); NetworkPacket.Bytes(writer, value.Rule.Encode(value.Value)); }
        }));
        private void Remove(Peer peer, bool notify = true)
        {
            _peers.Remove(peer);
            _server.RemovePeer(peer.Prediction);
            if (!notify) return;
            peer.Connection.Dispose();
            foreach (var released in _profile.NeutralInputs(peer.Owner))
                if (_profile.Authorize(peer.Owner, released)) _context.Commands.SendBoxed(released);
            Disconnected?.Invoke(peer.Owner);
        }
        public void Dispose()
        { if (_disposed) return; _disposed = true; foreach (var subscription in _subscriptions) subscription.Dispose(); foreach (var peer in _peers.ToArray()) Remove(peer); }
        private void EnsureOpen() { if (_disposed) throw new ObjectDisposedException(nameof(NetworkServerSession)); }
        private void EnsureIdle() { EnsureOpen(); if (_busy) throw new InvalidOperationException("Network sessions cannot be reentered."); }
    }

    /// <summary>Owns bootstrap, measured input lead, player input, resend, restore and replay.</summary>
    public sealed class NetworkClientSession : IDisposable
    {
        private readonly GameplayContext _context;
        private readonly NetworkProfile _profile;
        private readonly INetworkConnection _connection;
        private readonly Action<long, float> _simulate;
        private readonly FixedStepClock _clock;
        private readonly int _rate;
        private PredictionClient _client;
        private Guid _id;
        private double _elapsed;
        private double _receivedAt;
        private double _roundTripBudgetTicks;
        private bool _disposed;
        private long _lastEvent;
        private readonly EventBus _events = new EventBus(NullLog.Instance);
        private IDisposable _spawned;
        private IDisposable _destroyed;
        private IDisposable _reconciled;
        private readonly List<IDisposable> _predictedSubscriptions = new();
        private readonly List<(NetworkEventRule Rule, IEvent Value)> _predictedCues = new();
        private readonly HashSet<(Guid Action, long Input, int Rule, int Ordinal)> _playedPredictions = new();
        private readonly Queue<(Guid Action, long Input, int Rule, int Ordinal)> _predictionOrder = new();
        private bool _busy;
        public NetworkClientSession(GameplayContext context, NetworkProfile profile, INetworkConnection connection,
            Action<long, float> simulate, int ticksPerSecond = 60)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context)); _profile = profile ?? throw new ArgumentNullException(nameof(profile));
            if (context.Mode != GameplayContextMode.Prediction) throw new ArgumentException("Client requires a prediction context.");
            _connection = connection ?? throw new ArgumentNullException(nameof(connection)); _simulate = simulate ?? throw new ArgumentNullException(nameof(simulate));
            _rate = ticksPerSecond; _clock = new FixedStepClock(ticksPerSecond); profile.Freeze(); Input = new PlayerCommandInput(this, profile);
            context.Timeline.Bind(profile.Commands, profile.TimelineVisibility);
            foreach (var rule in profile.Events.Values)
                if (profile.PredictedEvents.Contains(rule.Id))
                    _predictedSubscriptions.Add(rule.Subscribe(context.Events, (eventRule, value) =>
                    {
                        if (context.IsReplaying || context.World.InputSequence == 0 || _client?.PredictionEnabled != true) return;
                        var key = (context.World.InputSession, context.World.InputSequence, eventRule.Id, context.World.NextPredictionEvent(eventRule.Id));
                        if (!_playedPredictions.Add(key)) return;
                        _predictionOrder.Enqueue(key);
                        while (_predictionOrder.Count > 4096) _playedPredictions.Remove(_predictionOrder.Dequeue());
                        if (_predictedCues.Count < 128) _predictedCues.Add((eventRule, value));
                    }));
        }
        public PlayerCommandInput Input { get; }
        public IEventBus Events => _events;
        public EntityId LocalPlayer { get; private set; }
        public bool IsReady => !_disposed && _connection.IsOpen && _client != null && _client.IsInitialized && !_client.IsFaulted;
        public bool IsConnected => !_disposed && _connection.IsOpen;
        public PredictionClient Prediction => _client;
        public long TickIndex => _client?.TickIndex ?? 0;
        public long AuthorityTick => _client?.AuthorityTick ?? 0;
        public float Alpha => _clock.Alpha;
        public int LeadTicks { get; private set; } = 3;
        public double RoundTripMilliseconds { get; private set; }
        public long UnrecordedInputCommands { get; private set; }
        public long SupersededStates { get; private set; }
        public event Action<PredictionCommandReceipt> InputConfirmed;
        public event Action BeforeInput;
        public event Action StateReceived;
        public event Action BeforeState;
        public event Action AfterTick;
        public void Pump()
        {
            if (_disposed) return;
            EnsureIdle(); _busy = true; try { PumpCore(); } finally { _busy = false; }
        }
        private void PumpCore()
        {
            try
            {
                byte[] latest = null;
                for (var i = 0; i < 64 && !_disposed && _connection.TryReceive(out var packet); i++)
                { if (latest != null) SupersededStates++; latest = packet; }
                // Full states repeat unacknowledged cues and retained receipts. Restore/replay once per pump.
                if (latest != null) Receive(latest);
                if (!_connection.IsOpen) Dispose();
            }
            catch (Exception error) when (error is FormatException || error is IOException || error is ArgumentException)
            { Dispose(); throw; }
        }
        public int Advance(double seconds)
        {
            if (_disposed) return 0;
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) throw new ArgumentOutOfRangeException(nameof(seconds));
            EnsureIdle(); _busy = true;
            try { _elapsed += seconds; PumpCore(); return _clock.Advance(seconds, Tick); }
            finally { _busy = false; }
        }
        public void Step()
        {
            if (_disposed) return; EnsureIdle(); _busy = true;
            try { _elapsed += 1d / _rate; PumpCore(); _clock.Step(Tick); }
            finally { _busy = false; }
        }
        private void Receive(byte[] packet)
        {
            var decoded = NetworkPacket.Read(packet, reader =>
            {
                SessionPacket.Header(reader, 2); var id = NetworkPacket.Guid(reader);
                if (reader.ReadUInt64() != _profile.EventSchema) throw new FormatException("Event schema mismatch.");
                var owner = NetworkStateIO.ReadEntityId(reader);
                var echo = reader.ReadDouble();
                if (double.IsNaN(echo) || double.IsInfinity(echo) || echo < 0 || echo > _elapsed) throw new FormatException("Invalid latency echo.");
                var state = NetworkPacket.Bytes(reader, NetworkPacket.MaximumBytes);
                var results = new List<PredictionCommandReceipt>();
                var count = NetworkPacket.Count(reader, 576); long previous = 0;
                for (var i = 0; i < count; i++)
                {
                    var sequence = reader.ReadInt64(); var tick = reader.ReadInt64(); var outcome = (AuthorityOutcome)reader.ReadByte();
                    if (sequence <= previous || tick < 0 || outcome > AuthorityOutcome.Rejected) throw new FormatException("Invalid action result.");
                    previous = sequence; results.Add(new PredictionCommandReceipt(tick, sequence, outcome, NetworkStateIO.ReadString(reader)));
                }
                var events = new List<(long Sequence, NetworkEventRule Rule, IEvent Value, long Input, int Ordinal, Guid Action)>();
                var eventCount = NetworkPacket.Count(reader, 128); long previousEvent = 0;
                for (var i = 0; i < eventCount; i++)
                {
                    var sequence = reader.ReadInt64(); var type = reader.ReadInt32();
                    if (sequence <= previousEvent || !_profile.Events.TryGetValue(type, out var rule)) throw new FormatException("Invalid event identity.");
                    previousEvent = sequence;
                    var input = reader.ReadInt64(); var ordinal = reader.ReadInt32();
                    if (input < 0 || ordinal < 0 || ordinal >= 64) throw new FormatException("Invalid predicted event identity.");
                    var actionBytes = reader.ReadBytes(16);
                    if (actionBytes.Length != 16) throw new FormatException("Truncated action identity.");
                    var action = new Guid(actionBytes);
                    if ((input == 0) != (action == Guid.Empty)) throw new FormatException("Invalid action identity.");
                    events.Add((sequence, rule, rule.Decode(NetworkPacket.Bytes(reader, 65536)), input, ordinal, action));
                }
                return (id, owner, echo, state, results, events);
            });
            if (_client == null)
            {
                _id = decoded.id; LocalPlayer = decoded.owner;
                _client = new PredictionClient(_context, _profile.Commands, _profile.Models(_context.World, LocalPlayer),
                    _profile.Prediction(LocalPlayer), delta => _simulate(_context.PredictionTick.Value, delta), _rate) { PredictedInputs = _profile.PredictedInputs };
                Input.Initialize(LocalPlayer);
                _client.CommandConfirmed += receipt =>
                {
                    if (receipt.Outcome == AuthorityOutcome.NotRecorded) UnrecordedInputCommands++;
                    InputConfirmed?.Invoke(receipt);
                };
                _spawned = _client.Events.Subscribe<EntitySpawned>(value => _events.Publish(value));
                _destroyed = _client.Events.Subscribe<EntityDestroyed>(value => _events.Publish(value));
                _reconciled = _client.Events.Subscribe<EntityReconciled>(value => _events.Publish(value));
            }
            else if (decoded.id != _id || decoded.owner != LocalPlayer) throw new FormatException("Connection identity changed.");
            BeforeState?.Invoke();
            if (!_client.ReceiveState(decoded.state)) return;
            _client.Deliver();
            if (decoded.echo > 0)
            {
                RoundTripMilliseconds = (_elapsed - decoded.echo) * 1000;
                // Both directions are measured from the last received authority tick.
                // Retain recent latency peaks for jitter, then shed two ticks of margin per second.
                var measuredTicks = (_elapsed - decoded.echo) * _rate;
                _roundTripBudgetTicks = Math.Min(95, Math.Max(measuredTicks,
                    _roundTripBudgetTicks - 2 * (_elapsed - _receivedAt)));
                LeadTicks = 1 + (int)Math.Ceiling(Math.Max(0, _roundTripBudgetTicks - 1e-9));
            }
            _receivedAt = _elapsed;
            foreach (var receipt in decoded.results)
                Input.Resolve(receipt.Sequence, receipt.Outcome == AuthorityOutcome.Accepted ? NetworkRequestStatus.Accepted :
                    receipt.Outcome == AuthorityOutcome.Rejected ? NetworkRequestStatus.Rejected : NetworkRequestStatus.Uncertain, receipt.Reason, receipt.Tick);
            foreach (var value in decoded.events)
                if (value.Sequence > _lastEvent)
                {
                    _lastEvent = value.Sequence;
                    if (value.Input == 0 || !_playedPredictions.Remove((value.Action, value.Input, value.Rule.Id, value.Ordinal))) value.Rule.Publish(_events, value.Value);
                }
            _events.Publish(new NetworkStateReceived(AuthorityTick));
            _events.Dispatch();
            StateReceived?.Invoke();
        }
        private void Tick()
        {
            if (!IsReady) return;
            var target = AuthorityTick + Math.Min(120, (long)Math.Floor((_elapsed - _receivedAt) * _rate) + LeadTicks);
            // Let authority regain one tick in four when an old delay spike left input too far ahead.
            // Keep sending history and acknowledgements even on a tick with no new prediction.
            if (_clock.TickIndex % 4 != 0)
                target = Math.Max(target, TickIndex + 1);
            while (TickIndex < target && _client.CanStep)
            {
                var sample = TickIndex + 1 == target;
                if (sample) BeforeInput?.Invoke();
                Input.ApplyContinuousInput(_client, sample); _client.Step();
            }
            _connection.Send(NetworkPacket.Write(writer =>
            {
                SessionPacket.Header(writer, 1); writer.Write(_id.ToByteArray()); writer.Write(_profile.EventSchema); writer.Write(_lastEvent); writer.Write(_elapsed);
                NetworkPacket.Bytes(writer, _client.CreateInputPacket()); writer.Write(Input.Actions.Count);
                foreach (var request in Input.Actions.Values) SessionPacket.Command(writer, request.Encoded);
            }));
            _client.Deliver();
            foreach (var cue in _predictedCues) cue.Rule.Publish(_events, cue.Value);
            _predictedCues.Clear(); _events.Dispatch(); AfterTick?.Invoke();
        }
        public void Dispose()
        { if (_disposed) return; _disposed = true; _connection.Dispose(); _spawned?.Dispose(); _destroyed?.Dispose(); _reconciled?.Dispose(); foreach (var subscription in _predictedSubscriptions) subscription.Dispose(); Input.Disconnect(); }
        private void EnsureIdle() { if (_busy) throw new InvalidOperationException("Network sessions cannot be reentered."); }
    }

    /// <summary>
    /// Owns transport connection and player assignment across loading and gameplay.
    /// Advance and Dispose are called on the same thread as the match.
    /// </summary>
    public sealed class NetworkClientConnection : IDisposable
    {
        private readonly CancellationTokenSource _cancel = new();
        private readonly Task<INetworkConnection> _connecting;
        private readonly Func<INetworkConnection, NetworkClientSession> _attach;
        private readonly double _timeoutSeconds;
        private double _waiting;
        private int _disposed;

        public NetworkClientConnection(Func<CancellationToken, Task<INetworkConnection>> connect,
            Func<INetworkConnection, NetworkClientSession> attach, double timeoutSeconds = 10)
        {
            if (connect == null) throw new ArgumentNullException(nameof(connect));
            _attach = attach ?? throw new ArgumentNullException(nameof(attach));
            if (!(timeoutSeconds > 0) || double.IsInfinity(timeoutSeconds))
                throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
            _timeoutSeconds = timeoutSeconds;
            try { _connecting = connect(_cancel.Token) ?? throw new InvalidOperationException("The connector did not return a task."); }
            catch { _cancel.Dispose(); throw; }
        }

        public NetworkClientSession Session { get; private set; }
        public bool IsReady => Session?.IsReady == true;

        public void Advance(double seconds)
        {
            if (_disposed != 0) throw new ObjectDisposedException(nameof(NetworkClientConnection));
            if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
                throw new ArgumentOutOfRangeException(nameof(seconds));

            try
            {
                if (Session == null && _connecting.IsCompleted)
                    Session = _attach(_connecting.GetAwaiter().GetResult()) ??
                        throw new InvalidOperationException("The connection did not create a client session.");
                if (Session != null)
                {
                    if (!Session.IsConnected) throw new InvalidOperationException("Disconnected from server.");
                    Session.Advance(seconds);
                }
                if (!IsReady && (_waiting += seconds) >= _timeoutSeconds)
                    throw new TimeoutException("Server did not complete player assignment in time.");
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _cancel.Cancel(); }
            finally
            {
                _cancel.Dispose();
                if (Session != null)
                    Session.Dispose();
                else
                    _ = _connecting.ContinueWith(task =>
                    {
                        if (task.Status == TaskStatus.RanToCompletion) task.Result.Dispose();
                        if (task.IsFaulted) _ = task.Exception;
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }
}
