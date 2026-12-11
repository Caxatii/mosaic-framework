using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;

namespace Mosaic.Core
{
    /// <summary>Owns model-to-view subscriptions and delivers changed values at a presentation boundary.</summary>
    public sealed class ViewBindings : IDisposable
    {
        private readonly Dictionary<EntityId, HashSet<Binding>> _entities = new();
        private readonly Queue<Binding> _dirty = new();
        private bool _flushing;
        private bool _disposed;

        private Dictionary<EntityId, HashSet<Binding>> Entities
        {
            get
            {
#if MOSAIC_BINDING_METRICS
                RegistryAccesses++;
#endif
                return _entities;
            }
        }

#if MOSAIC_BINDING_METRICS
        internal long RegistryAccesses { get; private set; }
        internal long BindingVisits { get; private set; }
        internal long GetterReads { get; private set; }
#endif

        public IDisposable Watch<TModel, TValue>(
            EntityId id, TModel model, Expression<Func<TModel, TValue>> selector, Action<TValue> apply)
            where TModel : class
        {
            if (apply == null)
                throw new ArgumentNullException(nameof(apply));

            var (name, read) = Prepare(model, selector);
            return Bind(id, model, name, null, () => apply(read()));
        }

        public IDisposable Watch<TModel, TFirst, TSecond>(
            EntityId id, TModel model,
            Expression<Func<TModel, TFirst>> first, Expression<Func<TModel, TSecond>> second,
            Action<TFirst, TSecond> apply) where TModel : class
        {
            if (apply == null)
                throw new ArgumentNullException(nameof(apply));

            var (firstName, readFirst) = Prepare(model, first);
            var (secondName, readSecond) = Prepare(model, second);
            return Bind(id, model, firstName, firstName == secondName ? null : secondName,
                () => apply(readFirst(), readSecond()));
        }

        /// <summary>Delivers a flag immediately and queues subsequent changes until Flush.</summary>
        public IDisposable WatchFlag<T>(Entity entity, T flag, Action<bool> apply) where T : unmanaged, Enum
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ViewBindings));
            if (apply == null)
                throw new ArgumentNullException(nameof(apply));
            if (!entity.IsAlive)
                throw new EntityNotAliveException(entity.Id);

            var address = FlagAddress.Of(flag);
            var binding = new Binding(this, entity.Id, () =>
            {
                if (entity.IsAlive)
                    apply(entity.World.HasFlag(entity.Id, address));
            });
            binding.Disconnect = entity.World.ListenFlag(entity.Id, address, binding.MarkDirty, binding.Dispose);
            return Register(entity.Id, binding);
        }

        /// <summary>Delivers the dirty bindings queued before this call. Reentrant calls do nothing.</summary>
        public void Flush()
        {
            if (_dirty.Count == 0 || _flushing)
                return;

            _flushing = true;
            try
            {
                var count = _dirty.Count;
                for (var i = 0; i < count && !_disposed; i++)
                {
                    var binding = _dirty.Dequeue();
#if MOSAIC_BINDING_METRICS
                    BindingVisits++;
#endif
                    binding.Queued = false;
                    binding.Apply?.Invoke();
                }
            }
            finally
            {
                _flushing = false;
            }
        }

        public void Unbind(EntityId id)
        {
            if (!Entities.TryGetValue(id, out var bindings))
                return;

            Entities.Remove(id);
            foreach (var binding in bindings)
                binding.Detach();
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            foreach (var bindings in Entities.Values)
                foreach (var binding in bindings)
                    binding.Detach();

            Entities.Clear();
            _dirty.Clear();
        }

        private IDisposable Bind(EntityId id, object model, string first, string second, Action apply)
        {
            if (!(model is IObservableModel source))
                throw new InvalidOperationException($"Observable postprocessing was not applied to {model.GetType().FullName}.");

            var binding = new Binding(this, id, apply);
            var state = source.GetObservableState();
            Action markDirty = binding.MarkDirty;
            state.Subscribe(first, markDirty);
            if (second != null)
                state.Subscribe(second, markDirty);
            binding.Disconnect = () =>
            {
                state.Unsubscribe(first, markDirty);
                if (second != null)
                    state.Unsubscribe(second, markDirty);
            };
            return Register(id, binding);
        }

        private IDisposable Register(EntityId id, Binding binding)
        {
            if (!Entities.TryGetValue(id, out var bindings))
                Entities.Add(id, bindings = new HashSet<Binding>());
            bindings.Add(binding);

            try
            {
                binding.Apply();
                return binding;
            }
            catch
            {
                binding.Dispose();
                throw;
            }
        }

        private (string Name, Func<TValue> Read) Prepare<TModel, TValue>(
            TModel model, Expression<Func<TModel, TValue>> selector) where TModel : class
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ViewBindings));
            if (model == null)
                throw new ArgumentNullException(nameof(model));
            if (selector == null)
                throw new ArgumentNullException(nameof(selector));

            if (!(selector.Body is MemberExpression member) || member.Expression != selector.Parameters[0] ||
                !(member.Member is PropertyInfo property) || property.PropertyType != typeof(TValue) ||
                !property.IsDefined(typeof(ObservableAttribute), inherit: false))
                throw new ArgumentException($"'{selector}' must select a direct [Observable] property on the model.", nameof(selector));

            var declaringType = property.DeclaringType;
            if (declaringType.IsGenericType)
                declaringType = declaringType.GetGenericTypeDefinition();
            var name = declaringType.Assembly.GetName().Name + ":" + declaringType.FullName + "." + property.Name;
            var getter = (Func<TValue>)property.GetGetMethod(nonPublic: true).CreateDelegate(typeof(Func<TValue>), model);
#if MOSAIC_BINDING_METRICS
            return (name, () =>
            {
                GetterReads++;
                return getter();
            });
#else
            return (name, getter);
#endif
        }

        private sealed class Binding : IDisposable
        {
            private ViewBindings _owner;
            private readonly EntityId _id;

            public Action Apply { get; private set; }
            public Action Disconnect { private get; set; }
            public bool Queued { get; set; }

            public Binding(ViewBindings owner, EntityId id, Action apply)
            {
                _owner = owner;
                _id = id;
                Apply = apply;
            }

            public void Dispose()
            {
                if (_owner == null)
                    return;

                var bindings = _owner.Entities[_id];
                bindings.Remove(this);
                if (bindings.Count == 0)
                    _owner.Entities.Remove(_id);
                Detach();
            }

            public void Detach()
            {
                Disconnect();
                Disconnect = null;
                _owner = null;
                Apply = null;
            }

            public void MarkDirty()
            {
                if (Queued || _owner == null)
                    return;

                Queued = true;
                _owner._dirty.Enqueue(this);
            }
        }
    }
}
