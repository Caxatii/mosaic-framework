using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    /// <summary>Bounded typed traversal used by generated event reference metadata, before encoding.</summary>
    public static class NetworkEntityReferences
    {
        public static void VisitArray<T>(T[] values, Action<T, Action<EntityId>> visit, Action<EntityId> entity)
        { if (values == null) return; Check(values.Length); foreach (var value in values) visit(value, entity); }
        public static void VisitList<T>(List<T> values, Action<T, Action<EntityId>> visit, Action<EntityId> entity)
        { if (values == null) return; Check(values.Count); foreach (var value in values) visit(value, entity); }
        public static void VisitNullable<T>(T? value, Action<T, Action<EntityId>> visit, Action<EntityId> entity) where T : struct
        { if (value.HasValue) visit(value.Value, entity); }
        public static void VisitDictionary<TKey, TValue>(Dictionary<TKey, TValue> values,
            Action<TKey, Action<EntityId>> key, Action<TValue, Action<EntityId>> value, Action<EntityId> entity)
        { if (values == null) return; Check(values.Count); foreach (var pair in values) { key(pair.Key, entity); value(pair.Value, entity); } }
        public static void VisitEntityId(EntityId value, Action<EntityId> visit) => visit(value);
        private static void Check(int count) { if (count > 4096) throw new ArgumentException("Event reference collection exceeds its limit."); }
    }
}
