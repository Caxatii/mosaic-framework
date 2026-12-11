using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    public enum NetworkDefault { Deny, Allow }

    /// <summary>Known wire formats, independent of recipient permissions.</summary>
    public sealed class NetworkModelCatalog
    {
        private readonly List<Action<ReplicationPolicy>> _register = new();
        private readonly HashSet<Type> _types = new();
        private bool _used;
        /// <summary>Generates the public, concrete top-level models in the anchor's assembly, plus Kind.
        /// Declare the catalog in that assembly. Explicit Add registrations can extend it with private/library types.</summary>
        public static NetworkModelCatalog FromAssembly<TAnchor>() =>
            throw new InvalidOperationException("Generated model catalog was not processed.");
        public NetworkModelCatalog Add<T>(NetworkCodec<T> codec) where T : class, IModel
        {
            if (_used) throw new InvalidOperationException("Model catalog cannot change after a policy uses it.");
            if (codec == null) throw new ArgumentNullException(nameof(codec));
            if (!_types.Add(typeof(T))) throw new ArgumentException("Duplicate model in catalog.");
            _register.Add(policy => policy.RegisterModel(codec)); return this;
        }
        internal void Register(ReplicationPolicy policy) { _used = true; foreach (var register in _register) register(policy); }
    }
}
