using System;

namespace Mosaic.Core
{
    /// <summary>Notifies view bindings when this auto-property is assigned a different value.</summary>
    [AttributeUsage(AttributeTargets.Property, Inherited = false)]
    public sealed class ObservableAttribute : Attribute { }
}
