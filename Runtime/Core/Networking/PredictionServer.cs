using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    /// <summary>One authoritative clock and simulation, shared by independently authorized recipient connections.</summary>
    public sealed class PredictionServer
    {
        private readonly GameplayContext _context;
        private readonly Action<float> _step;
        private readonly List<PredictionPeer> _peers = new();
        private bool _busy;
        public PredictionServer(GameplayContext context, Action<float> step, int ticksPerSecond = 60, long initialTick = 0)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            context.World.TrackActions = true;
            _step = step ?? throw new ArgumentNullException(nameof(step));
            if (context.Mode != GameplayContextMode.Simulation) throw new ArgumentException("Authority requires a simulation context.");
            if (ticksPerSecond <= 0 || initialTick < 0) throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
            TicksPerSecond = ticksPerSecond; TickIndex = initialTick;
        }
        public int TicksPerSecond { get; }
        public long TickIndex { get; private set; }
        public bool IsFaulted { get; private set; }
        internal bool IsBusy => _busy;
        public PredictionPeer AddPeer(NetworkCommandSchema commands, ReplicationPolicy replication, Func<ICommand, bool> authorize)
        {
            if (_busy || IsFaulted) throw new InvalidOperationException("Authority is not idle.");
            var peer = new PredictionPeer(this, _context, commands, replication, authorize);
            _peers.Add(peer); return peer;
        }
        public void Step()
        {
            if (_busy || IsFaulted) throw new InvalidOperationException("Authority is busy or faulted.");
            ReplicationBoundary.Ensure(_context);
            _busy = true;
            try
            {
                TickIndex = checked(TickIndex + 1);
                _context.World.SimulationTick = TickIndex;
                foreach (var peer in _peers) peer.Process(TickIndex);
                _step(1f / TicksPerSecond);
                ReplicationBoundary.Ensure(_context);
            }
            catch { IsFaulted = true; throw; }
            finally { _busy = false; }
        }
        public bool RemovePeer(PredictionPeer peer)
        {
            if (_busy) throw new InvalidOperationException("Remove peers between ticks.");
            return _peers.Remove(peer);
        }
    }

    /// <summary>The host binds this connection to its authenticated player; packets never select their own authority.</summary>
    public sealed class PredictionPeer
    {
        private readonly PredictionServer _server;
        private readonly GameplayContext _context;
        private readonly NetworkCommandSchema _commands;
        private readonly Func<ICommand, bool> _authorize;
        private readonly ReplicationPublisher _publisher;
        private readonly SortedDictionary<long, PredictionInputFrame> _inputs = new();
        private readonly Queue<PredictionCommandReceipt> _receipts = new();
        private readonly Guid _session = Guid.NewGuid();
        private long _lastSequence;
        internal PredictionPeer(PredictionServer server, GameplayContext context, NetworkCommandSchema commands,
            ReplicationPolicy replication, Func<ICommand, bool> authorize)
        {
            _server = server; _context = context;
            _commands = commands ?? throw new ArgumentNullException(nameof(commands));
            _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
            _publisher = new ReplicationPublisher(context, replication);
            _publisher.PredictionSession = _session;
            commands.Freeze();
        }
        public int PendingFrames => _inputs.Count;
        internal Guid Session => _session;

        public int ReceiveInputs(byte[] packet)
        {
            if (_server.IsBusy || _server.IsFaulted) throw new InvalidOperationException("Receive input between authority ticks.");
            var decoded = PredictionProtocol.ReadInputs(packet);
            if (decoded.Session != _session || decoded.Rate != _server.TicksPerSecond || decoded.Schema != _commands.Fingerprint)
                throw new FormatException("Input connection, tick rate, or command schema mismatch.");
            var pending = new List<PredictionInputFrame>();
            foreach (var frame in decoded.Frames)
            {
                if (frame.Tick <= _server.TickIndex) continue; // An expired input never executes at another tick.
                if (frame.Tick - _server.TickIndex > PredictionProtocol.MaxHistory)
                    throw new FormatException("Input is too far ahead of the authority.");
                foreach (var command in frame.Commands) _commands.Decode(command); // Validate the whole packet before queuing.
                if (_inputs.TryGetValue(frame.Tick, out var previous))
                {
                    if (!previous.Same(frame)) throw new FormatException("Conflicting input for the same tick.");
                }
                else pending.Add(frame);
            }
            if (_inputs.Count + pending.Count > PredictionProtocol.MaxHistory) throw new FormatException("Input queue is full.");
            foreach (var frame in pending) _inputs.Add(frame.Tick, frame);
            return pending.Count;
        }

        internal void Process(long tick)
        {
            while (_receipts.Count > 0 && tick - _receipts.Peek().Tick >= PredictionProtocol.MaxHistory) _receipts.Dequeue();
            if (!_inputs.TryGetValue(tick, out var frame)) return;
            _inputs.Remove(tick);
            foreach (var encoded in frame.Commands)
            {
                var command = _commands.Decode(encoded);
                CommandResult result;
                if (encoded.Sequence <= _lastSequence) continue;
                _lastSequence = encoded.Sequence;
                if (!_authorize(command))
                    result = CommandResult.Rejected(NetworkCommandError.NotAuthorized);
                else
                {
                    _context.World.BeginInput(_session, encoded.Sequence);
                    try { result = _context.Commands.Handles(command.GetType()) ? _context.Commands.SendBoxed(command)
                        : CommandResult.Rejected(NetworkCommandError.NoHandler); }
                    finally { _context.World.EndInput(); }
                }
                _receipts.Enqueue(new PredictionCommandReceipt(tick, encoded.Sequence,
                    result.IsOk ? AuthorityOutcome.Accepted : AuthorityOutcome.Rejected, result.Reason?.ToString() ?? ""));
            }
        }

        public byte[] CaptureState()
        {
            if (_server.IsBusy || _server.IsFaulted) throw new InvalidOperationException("Capture after a complete authority tick.");
            return PredictionProtocol.State(_session, _server.TicksPerSecond, _server.TickIndex,
                _commands.Fingerprint, _publisher.Capture(), _receipts);
        }
    }
    public enum NetworkCommandError { NotAuthorized, NoHandler }
}
