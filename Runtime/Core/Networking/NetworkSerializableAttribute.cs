using System;

namespace Mosaic.Core
{
    /// <summary>Generate state IO in a library even when registration occurs in a consuming assembly. Does not grant replication.</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
    public sealed class NetworkSerializableAttribute : Attribute { }
}
