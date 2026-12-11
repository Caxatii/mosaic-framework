using System;
using System.Collections.Generic;
using System.Linq;

namespace Mosaic.Core
{
    /// <summary>Shared command codecs; connection-specific authority is checked separately on the server.</summary>
    public sealed class NetworkCommandSchema
    {
        private readonly Dictionary<Type, CommandCodec> _types = new();
        private readonly Dictionary<int, CommandCodec> _ids = new();
        private bool _frozen;
        private readonly Dictionary<int, Action<ICommand, Action<EntityId>>> _references = new();
        /// <summary>The build generates the complete message serializer for this explicitly registered type.</summary>
        public NetworkCommandSchema Register<T>() where T : struct, ICommand =>
            throw new InvalidOperationException("Generated network registration was not processed. Enable the MOSAIC build postprocessor.");
        public NetworkCommandSchema Register<T>(NetworkCodec<T> codec) where T : struct, ICommand
        {
            if (codec == null) throw new ArgumentNullException(nameof(codec));
            var result = Add(NetworkType.Id<T>(), codec.Encode, codec.Decode, ":" + codec.Contract, automatic: true);
            if (codec.HasEntityReferenceMetadata) _references.Add(NetworkType.Id<T>(), (value, visit) => codec.VisitEntityReferences((T)value, visit));
            return result;
        }
        internal void VisitReferences(EncodedCommand command, Action<EntityId> visit)
        {
            if (!_references.TryGetValue(command.Id, out var references)) throw new InvalidOperationException("Scheduled replication requires command entity-reference metadata.");
            references(Decode(command), visit);
        }
        public NetworkCommandSchema Register<T>(Func<T, byte[]> encode, Func<byte[], T> decode) where T : struct, ICommand =>
            Add(NetworkType.Id<T>(), encode, decode, "", automatic: true);
        public NetworkCommandSchema Register<T>(int id, Func<T, byte[]> encode, Func<byte[], T> decode) where T : struct, ICommand
            => Add(id, encode, decode, "");
        private NetworkCommandSchema Add<T>(int id, Func<T, byte[]> encode, Func<byte[], T> decode, string contract, bool automatic = false) where T : struct, ICommand
        {
            if (_frozen) throw new InvalidOperationException("Command schema is frozen.");
            if (id <= 0 || _ids.ContainsKey(id) || _types.ContainsKey(typeof(T)))
                throw new ArgumentException("Command IDs must be positive. Duplicate command type or wire ID collision; use a distinct type name or an explicit compatibility ID.");
            if (encode == null || decode == null) throw new ArgumentNullException(nameof(encode));
            var codec = new CommandCodec<T>(id, encode, decode, contract,
                automatic ? NetworkType.Name(typeof(T)) : typeof(T).FullName);
            _ids.Add(id, codec); _types.Add(typeof(T), codec); return this;
        }
        internal ulong Fingerprint => NetworkPacket.Fingerprint(_ids.Values.OrderBy(codec => codec.Id)
            .Select(codec => codec.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + codec.SchemaType + codec.Contract));
        internal void Freeze() => _frozen = true;
        internal EncodedCommand Encode<T>(long sequence, T command) where T : struct, ICommand =>
            _types.TryGetValue(typeof(T), out var codec) ? new EncodedCommand(sequence, codec.Id, codec.Encode(command))
                : throw new ArgumentException("Command type has no network codec.");
        internal ICommand Decode(EncodedCommand command) => _ids.TryGetValue(command.Id, out var codec)
            ? codec.Decode(command.Payload) : throw new FormatException("Unknown command ID.");
        internal EncodedCommand EncodeBoxed(long sequence, ICommand command) =>
            _types.TryGetValue(command.GetType(), out var codec) ? new EncodedCommand(sequence, codec.Id, codec.Encode(command)) :
                throw new ArgumentException("Command type has no network registration.");
    }

    internal abstract class CommandCodec
    {
        internal readonly int Id;
        internal readonly Type Type;
        internal readonly string Contract;
        internal readonly string SchemaType;
        protected CommandCodec(int id, Type type, string contract, string schemaType)
        { Id = id; Type = type; Contract = contract; SchemaType = schemaType; }
        internal abstract byte[] Encode(ICommand command);
        internal abstract ICommand Decode(byte[] bytes);
    }
    internal sealed class CommandCodec<T> : CommandCodec where T : struct, ICommand
    {
        private readonly Func<T, byte[]> _encode;
        private readonly Func<byte[], T> _decode;
        internal CommandCodec(int id, Func<T, byte[]> encode, Func<byte[], T> decode, string contract, string schemaType)
            : base(id, typeof(T), contract, schemaType) { _encode = encode; _decode = decode; }
        internal override byte[] Encode(ICommand command)
        {
            var payload = _encode((T)command) ?? throw new InvalidOperationException("A command encoder returned null.");
            if (payload.Length > PredictionProtocol.MaxCommandBytes) throw new ArgumentException("Command payload exceeds its limit.");
            return (byte[])payload.Clone();
        }
        internal override ICommand Decode(byte[] bytes) => _decode((byte[])bytes.Clone());
    }
    internal sealed class EncodedCommand
    {
        internal readonly long Sequence;
        internal readonly int Id;
        internal readonly byte[] Payload;
        internal EncodedCommand(long sequence, int id, byte[] payload) { Sequence = sequence; Id = id; Payload = payload; }
    }
}
