using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace Mosaic.Core
{
    /// <summary>Configuration objects shared by ID; this marker never grants model replication.</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Interface, Inherited = true)]
    public sealed class NetworkReferenceAttribute : Attribute { }

    /// <summary>Immutable configuration manifest. Field inspection runs once at composition, never per frame.</summary>
    public sealed class NetworkContent
    {
        private readonly Dictionary<object, int> _ids = new(ReferencesByIdentity.Instance);
        private readonly List<object> _values = new();
        private readonly List<string> _manifest = new();
        private readonly HashSet<object> _seen = new(ReferencesByIdentity.Instance);
        private NetworkContent(object root)
        {
            Visit(root, "content", 0);
            Fingerprint = NetworkPacket.Fingerprint(_manifest).ToString("x16", CultureInfo.InvariantCulture);
        }
        public static NetworkContent From(object immutableConfiguration) => new(immutableConfiguration ?? throw new ArgumentNullException(nameof(immutableConfiguration)));
        public string Fingerprint { get; }
        internal int Id(object value) => _ids.TryGetValue(value, out var id) ? id :
            throw new InvalidOperationException("A shared value is absent from the session content catalog.");
        internal T Get<T>(int id) where T : class => id >= 0 && id < _values.Count && _values[id] is T value && value.GetType() == typeof(T)
            ? value : throw new FormatException("Unknown shared content ID or type.");
        private void Visit(object value, string path, int depth)
        {
            if (depth > 32 || _manifest.Count > 100000) throw new ArgumentException("Shared content graph exceeds its bounds.");
            if (value == null) { _manifest.Add(path + "=null"); return; }
            var type = value.GetType(); _manifest.Add(path + ":" + NetworkType.Name(type));
            if (type.IsPrimitive || type.IsEnum || value is string || value is decimal)
            { _manifest.Add(Convert.ToString(value, CultureInfo.InvariantCulture)); return; }
            if (!type.IsValueType)
            {
                if (!_seen.Add(value)) { _manifest.Add("ref:" + (_ids.TryGetValue(value, out var previous) ? previous : -1)); return; }
                if (type.IsDefined(typeof(NetworkReferenceAttribute), true) || type.GetInterfaces().Any(item => item.IsDefined(typeof(NetworkReferenceAttribute), true)))
                { _ids.Add(value, _values.Count); _values.Add(value); }
            }
            if (value is IList list)
            { for (var i = 0; i < list.Count; i++) Visit(list[i], path + "[" + i.ToString(CultureInfo.InvariantCulture) + "]", depth + 1); return; }
            if (value is IDictionary) throw new ArgumentException("Use ordered configuration sequences for shared content.");
            if (value is Delegate || value is Type) throw new ArgumentException("Shared content cannot contain services or delegates.");
            for (var current = type; current != null && current != typeof(object); current = current.BaseType)
                foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                             .Where(field => !field.IsDefined(typeof(NonSerializedAttribute), false)).OrderBy(field => field.Name, StringComparer.Ordinal))
                    Visit(field.GetValue(value), path + "." + field.Name, depth + 1);
        }
    }
}
