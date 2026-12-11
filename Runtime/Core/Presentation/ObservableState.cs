using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Mosaic.Core
{
    // Implemented by the IL postprocessor on classes with observable properties.
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface IObservableModel
    {
        ObservableState GetObservableState();
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class ObservableState
    {
        private static readonly ConditionalWeakTable<object, ObservableState> States = new();
        private readonly Dictionary<string, Action> _listeners = new();

        private ObservableState() { }

        public static ObservableState GetOrCreate(object model, ref bool observed)
        {
            var state = States.GetValue(model, _ => new ObservableState());
            observed = true;
            return state;
        }

        public static void Set<T>(object model, ref bool observed, ref T field, T value, string property)
        {
            // MemberwiseClone can copy the fast-path flag. Only the original is a key in States.
            if (!States.TryGetValue(model, out var state))
            {
                observed = false;
                field = value;
                return;
            }

            if (!state._listeners.TryGetValue(property, out var listeners))
            {
                field = value;
                return;
            }

            var changed = !EqualityComparer<T>.Default.Equals(field, value);
            field = value;
            if (changed)
                listeners();
        }

        internal void Subscribe(string property, Action listener)
        {
            _listeners.TryGetValue(property, out var existing);
            _listeners[property] = existing + listener;
        }

        internal void Unsubscribe(string property, Action listener)
        {
            var remaining = _listeners[property] - listener;
            if (remaining == null)
                _listeners.Remove(property);
            else
                _listeners[property] = remaining;
        }
    }

    // Unity's linker recognizes attributes named PreserveAttribute, including custom ones.
    [AttributeUsage(AttributeTargets.Property)]
    internal sealed class PreserveAttribute : Attribute
    {
        public PreserveAttribute() { }
    }
}
