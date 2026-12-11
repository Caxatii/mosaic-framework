using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    public interface IContinuousCommandInput
    {
        void Release<T>() where T : struct, ICommand;
    }
    public enum NetworkRequestStatus { Queued, Accepted, Rejected, Uncertain, Disconnected }
    public enum NetworkInputError { NotReady, Unsupported, QueueFull, NotOwner }
    public readonly struct NetworkCommandCompletion
    {
        internal NetworkCommandCompletion(ICommand command, NetworkRequestStatus status, string reason, long tick)
        { Command = command; Status = status; Reason = reason; Tick = tick; }
        public ICommand Command { get; }
        public NetworkRequestStatus Status { get; }
        public string Reason { get; }
        public long Tick { get; }
        public bool IsOk => Status == NetworkRequestStatus.Accepted;
    }
    public interface ICommandCompletionSource
    {
        event Action<NetworkCommandCompletion> Completed;
    }
    public sealed class NetworkCommandRequest
    {
        internal EncodedCommand Encoded;
        internal ICommand Command;
        public NetworkRequestStatus Status { get; internal set; } = NetworkRequestStatus.Queued;
        public string Reason { get; internal set; } = "";
        private NetworkCommandCompletion _result;
        private event Action<NetworkCommandCompletion> _resolved;
        public void OnResolved(Action<NetworkCommandCompletion> listener)
        {
            if (listener == null) throw new ArgumentNullException(nameof(listener));
            if (Status == NetworkRequestStatus.Queued) _resolved += listener; else listener(_result);
        }
        internal NetworkCommandCompletion Resolve(NetworkRequestStatus status, string reason, long tick)
        {
            Status = status; Reason = reason;
            _result = new NetworkCommandCompletion(Command, status, reason, tick);
            var listeners = _resolved; _resolved = null;
            listeners?.Invoke(_result); return _result;
        }
    }
    /// <summary>Player gateway. ContinuousInput values are repeated; actions have separate final authority outcomes.</summary>
    public sealed class PlayerCommandInput : ICommandBus, ICommandCompletionSource, IContinuousCommandInput
    {
        private readonly NetworkClientSession _session;
        private readonly NetworkProfile _profile;
        private readonly Dictionary<Type, EncodedCommand> _continuousInputs = new();
        private readonly Dictionary<Type, EncodedCommand> _sampledInputs = new();
        internal readonly SortedDictionary<long, NetworkCommandRequest> Actions = new();
        private long _sequence;
        internal PlayerCommandInput(NetworkClientSession session, NetworkProfile profile) { _session = session; _profile = profile; }
        public event Action<NetworkCommandCompletion> Completed;
        public void Release<T>() where T : struct, ICommand
        {
            if (!_session.IsReady) return;
            foreach (var neutral in _profile.NeutralInputs(_session.LocalPlayer))
                if (neutral is T) _continuousInputs[typeof(T)] = _profile.Commands.EncodeBoxed(1, neutral);
        }
        public CommandResult Send<T>(in T command) where T : struct, ICommand
        {
            if (!_session.IsReady) return CommandResult.Rejected(NetworkInputError.NotReady);
            if (command is IEntityCommand targeted && targeted.Entity != _session.LocalPlayer) return CommandResult.Rejected(NetworkInputError.NotOwner);
            if (_profile.IsContinuousInput(typeof(T)))
            { _continuousInputs[typeof(T)] = _profile.Commands.Encode(1, command); return CommandResult.Pending; }
            if (!_profile.IsAction(typeof(T))) return CommandResult.Rejected(NetworkInputError.Unsupported);
            if (Actions.Count >= 64) return CommandResult.Rejected(NetworkInputError.QueueFull);
            Submit(command); return CommandResult.Pending;
        }
        public NetworkCommandRequest Submit<T>(in T command) where T : struct, ICommand
        {
            if (!_session.IsReady || !_profile.IsAction(typeof(T)) || Actions.Count >= 64 ||
                (command is IEntityCommand targeted && targeted.Entity != _session.LocalPlayer))
                throw new InvalidOperationException("Action submission requires a ready session, an owned target, and a registered action.");
            var encoded = _profile.Commands.Encode(checked(++_sequence), command);
            var request = new NetworkCommandRequest { Encoded = encoded, Command = _profile.Commands.Decode(encoded) };
            Actions.Add(encoded.Sequence, request); return request;
        }
        internal void Initialize(EntityId owner)
        {
            foreach (var value in _profile.NeutralInputs(owner))
            {
                var encoded = _profile.Commands.EncodeBoxed(1, value);
                _continuousInputs.Add(value.GetType(), encoded); _sampledInputs.Add(value.GetType(), encoded);
            }
        }
        internal void ApplyContinuousInput(PredictionClient client, bool sample)
        {
            foreach (var type in _profile.ContinuousInputTypes)
            {
                if (sample) _sampledInputs[type] = _continuousInputs[type];
                client.SendBoxed(_profile.Commands.Decode(_sampledInputs[type]));
            }
        }
        internal void Resolve(long id, NetworkRequestStatus status, string reason, long tick)
        {
            if (!Actions.TryGetValue(id, out var request)) return;
            Actions.Remove(id);
            var result = request.Resolve(status, reason, tick);
            Completed?.Invoke(result);
        }
        internal void Disconnect()
        {
            foreach (var id in new List<long>(Actions.Keys)) Resolve(id, NetworkRequestStatus.Disconnected, "Connection closed before confirmation.", 0);
            _continuousInputs.Clear(); _sampledInputs.Clear();
        }
    }
}
