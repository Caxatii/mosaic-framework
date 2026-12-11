using System;
using System.Collections.Generic;
using System.Linq;

namespace Mosaic.Core
{
    /// <summary>Known model formats and recipient-specific permissions with a configurable default.</summary>
    public sealed class ReplicationPolicy
    {
        private readonly Func<Entity, bool> _entityFilter;
        private readonly Dictionary<Type, Func<Entity, bool>> _permissions = new();
        private readonly HashSet<Type> _overrides = new();
        private readonly HashSet<Type> _denied = new();
        private readonly HashSet<Type> _catalogTypes = new();
        private bool _registeringCatalog;
        public NetworkDefault DefaultBehavior { get; }
        /// <summary>The player assigned to this recipient connection; null for a standalone unbound policy.</summary>
        public EntityId? Recipient { get; private set; }
        private readonly Dictionary<Type, ReplicationRule> _types = new();
        private readonly Dictionary<int, ReplicationRule> _ids = new();
        private bool _frozen;
        private readonly NetworkContent _content;
        internal readonly object Identity = new();
        internal IEnumerable<ReplicationRule> Rules => _ids.Values;
        internal ulong Schema => NetworkPacket.Fingerprint(_ids.Values.OrderBy(rule => rule.Id)
            .Select(rule => rule.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + rule.SchemaType + rule.Contract));

        public ReplicationPolicy(Func<Entity, bool> entityFilter, NetworkContent content = null,
            NetworkModelCatalog models = null, NetworkDefault defaultBehavior = NetworkDefault.Deny)
        {
            _entityFilter = entityFilter ?? throw new ArgumentNullException(nameof(entityFilter)); _content = content;
            if (defaultBehavior != NetworkDefault.Deny && defaultBehavior != NetworkDefault.Allow) throw new ArgumentOutOfRangeException(nameof(defaultBehavior));
            if (defaultBehavior == NetworkDefault.Allow && models == null) throw new ArgumentException("Allow by default requires an explicit model catalog.");
            DefaultBehavior = defaultBehavior; _registeringCatalog = true;
            try { models?.Register(this); } finally { _registeringCatalog = false; }
        }
        public ReplicationPolicy Deny<T>() where T : class, IModel
        {
            SetPermission(typeof(T), _ => false); _denied.Add(typeof(T)); return this;
        }
        internal void RegisterModel<T>(NetworkCodec<T> codec) where T : class, IModel => Allow(codec);
        private void SetPermission(Type type, Func<Entity, bool> permission)
        {
            if (_frozen) throw new InvalidOperationException("Replication policy is frozen.");
            if (!_overrides.Add(type)) throw new ArgumentException("Model permission is already configured.");
            _permissions[type] = permission;
        }
        internal void BindRecipient(EntityId recipient)
        {
            if (_frozen || (Recipient.HasValue && Recipient != recipient)) throw new InvalidOperationException("Policy already belongs to another recipient.");
            Recipient = recipient;
        }

        /// <summary>Overrides a catalog model's permission. For locally declared or NetworkSerializable models,
        /// the build can also supply the codec when the policy does not use a catalog.</summary>
        public ReplicationPolicy Allow<T>(Func<Entity, bool> allowed = null) where T : class, IModel
        {
            if (!_types.ContainsKey(typeof(T))) throw new InvalidOperationException(
                "No network format is registered for " + typeof(T).FullName +
                ". Supply a model catalog from its owning assembly or mark the library type NetworkSerializable.");
            SetPermission(typeof(T), allowed ?? (_ => true)); return this;
        }

        /// <summary>The exact model type determines its stable wire ID. Collisions fail during registration.</summary>
        public ReplicationPolicy Allow<T>(NetworkCodec<T> codec, Func<Entity, bool> allowed = null) where T : class, IModel
        {
            if (codec == null) throw new ArgumentNullException(nameof(codec));
            codec = codec.WithContent(_content);
            return Add(NetworkType.Id<T>(), codec.Encode, codec.Decode, allowed, ":" + codec.Contract, automatic: true);
        }

        public ReplicationPolicy Allow<T>(Func<T, byte[]> encode, Func<byte[], T> decode,
            Func<Entity, bool> allowed = null) where T : class, IModel =>
            Add(NetworkType.Id<T>(), encode, decode, allowed, "", automatic: true);

        /// <summary>Codecs must encode the whole model and decode a fresh, detached object graph.</summary>
        public ReplicationPolicy Allow<T>(int modelId, Func<T, byte[]> encode, Func<byte[], T> decode,
            Func<Entity, bool> allowed = null) where T : class, IModel => Add(modelId, encode, decode, allowed, "");

        private ReplicationPolicy Add<T>(int modelId, Func<T, byte[]> encode, Func<byte[], T> decode,
            Func<Entity, bool> allowed, string contract, bool automatic = false) where T : class, IModel
        {
            if (_frozen) throw new InvalidOperationException("A policy cannot change after a publisher or receiver uses it.");
            if (modelId <= 0) throw new ArgumentOutOfRangeException(nameof(modelId));
            if (encode == null) throw new ArgumentNullException(nameof(encode));
            if (decode == null) throw new ArgumentNullException(nameof(decode));
            if (!_registeringCatalog) SetPermission(typeof(T), allowed ?? (_ => true));
            if (_types.TryGetValue(typeof(T), out var existing))
            {
                if (!_registeringCatalog && existing.Id == modelId && existing.Contract == contract && _catalogTypes.Contains(typeof(T))) return this;
                throw new ArgumentException("Duplicate model registration or incompatible catalog codec.");
            }
            if (_ids.ContainsKey(modelId))
                throw new ArgumentException("Duplicate model type or wire ID collision. Use a distinct type name or an explicit compatibility ID.");
            if (_registeringCatalog) _catalogTypes.Add(typeof(T));
            var rule = new ReplicationRule<T>(modelId, encode, decode, entity => CanReplicateModel(typeof(T), entity), contract,
                automatic ? NetworkType.Name(typeof(T)) : typeof(T).FullName);
            _types.Add(typeof(T), rule);
            _ids.Add(modelId, rule);
            return this;
        }

        private bool CanReplicateModel(Type type, Entity entity) => _permissions.TryGetValue(type, out var permission)
            ? permission(entity) : DefaultBehavior == NetworkDefault.Allow;
        /// <summary>Whether the observed entity's identity is included for this policy's recipient connection.
        /// Model permissions still decide which complete models accompany that identity.</summary>
        public bool ShouldReplicateEntityToRecipient(Entity observedEntity) => _entityFilter(observedEntity) &&
            observedEntity.Has<Kind>() && _types.ContainsKey(typeof(Kind)) && CanReplicateModel(typeof(Kind), observedEntity);
        internal ReplicationRule KindRule => _types.TryGetValue(typeof(Kind), out var rule) ? rule : null;
        internal ReplicationRule Rule(int id)
        {
            if (!_ids.TryGetValue(id, out var rule)) throw new InvalidOperationException("Snapshot contains an unregistered model ID.");
            if (_denied.Contains(rule.Type) || (!_permissions.ContainsKey(rule.Type) && DefaultBehavior == NetworkDefault.Deny))
                throw new FormatException("Snapshot model is denied by the recipient policy.");
            return rule;
        }
        internal void Freeze() => _frozen = true;
    }

    internal abstract class ReplicationRule
    {
        internal readonly int Id;
        internal readonly Type Type;
        internal readonly string Contract;
        internal readonly string SchemaType;
        protected ReplicationRule(int id, Type type, string contract, string schemaType)
        { Id = id; Type = type; Contract = contract; SchemaType = schemaType; }
        internal abstract byte[] Capture(Entity entity);
        internal abstract IModel Decode(byte[] payload);
    }

    internal sealed class ReplicationRule<T> : ReplicationRule where T : class, IModel
    {
        private readonly Func<T, byte[]> _encode;
        private readonly Func<byte[], T> _decode;
        private readonly Func<Entity, bool> _allowed;
        internal ReplicationRule(int id, Func<T, byte[]> encode, Func<byte[], T> decode, Func<Entity, bool> allowed, string contract, string schemaType)
            : base(id, typeof(T), contract, schemaType) { _encode = encode; _decode = decode; _allowed = allowed; }

        internal override byte[] Capture(Entity entity)
        {
            if (_allowed != null && !_allowed(entity)) return null;
            var model = entity.Get<T>();
            if (model == null || model.GetType() != typeof(T)) return null;
            var payload = _encode(model) ?? throw new InvalidOperationException("A model encoder returned null.");
            return (byte[])payload.Clone();
        }

        internal override IModel Decode(byte[] payload)
        {
            var model = _decode((byte[])payload.Clone());
            if (model == null || model.GetType() != typeof(T))
                throw new InvalidOperationException("A decoder must return a fresh model of the registered exact type.");
            return model;
        }
    }

    /// <summary>Resource bounds for the in-process prototype, including sparse entity indices.</summary>
    public sealed class ReplicationLimits
    {
        public ReplicationLimits(int maxEntityIndex = 65535, int maxEntities = 4096,
            int maxModelsPerEntity = 64, int maxPayloadBytes = 4194304)
        {
            if (maxEntityIndex < 0 || maxEntityIndex == int.MaxValue || maxEntities <= 0 ||
                maxModelsPerEntity <= 0 || maxPayloadBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxEntityIndex), "Replication limits must be positive and bounded.");
            MaxEntityIndex = maxEntityIndex; MaxEntities = maxEntities;
            MaxModelsPerEntity = maxModelsPerEntity; MaxPayloadBytes = maxPayloadBytes;
        }
        public int MaxEntityIndex { get; }
        public int MaxEntities { get; }
        public int MaxModelsPerEntity { get; }
        public int MaxPayloadBytes { get; }
    }
}
