using System;
using System.Collections.Generic;
using System.Numerics;
using System.Linq;

namespace Mosaic.Core
{
    /// <summary>Bounded snapshot interpolation. Entity lifetime belongs to the caller; continuity changes snap immediately.</summary>
    public sealed class NetworkPositionBuffer
    {
        private readonly List<(long Tick, Vector2 Value)> _samples = new();
        private uint _continuity;
        public int Count => _samples.Count;
        public void Add(long tick, Vector2 value, uint continuity)
        {
            if (float.IsNaN(value.X) || float.IsNaN(value.Y) || float.IsInfinity(value.X) || float.IsInfinity(value.Y)) throw new ArgumentException("Position must be finite.");
            if (_samples.Count > 0 && tick <= _samples[_samples.Count - 1].Tick) return;
            if (continuity != _continuity) _samples.Clear();
            _continuity = continuity; _samples.Add((tick, value));
            if (_samples.Count > 64) _samples.RemoveAt(0);
        }
        public Vector2? Sample(double tick)
        {
            if (_samples.Count == 0) return null;
            if (tick <= _samples[0].Tick) return _samples[0].Value;
            for (var i = 1; i < _samples.Count; i++)
                if (tick <= _samples[i].Tick)
                {
                    var a = _samples[i - 1]; var b = _samples[i];
                    return Vector2.Lerp(a.Value, b.Value, (float)((tick - a.Tick) / (b.Tick - a.Tick)));
                }
            return _samples[_samples.Count - 1].Value;
        }
    }
    /// <summary>Visual correction only; simulation always uses the reconciled position.</summary>
    public sealed class NetworkPositionSmoother
    {
        private Vector2 _offset;
        public void Correct(Vector2 before, Vector2 after, bool continuous) => _offset = continuous ? _offset + before - after : Vector2.Zero;
        public Vector2 Render(Vector2 position) => position + _offset;
        public void Advance(double seconds)
        {
            if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
            _offset *= (float)Math.Exp(-seconds / 0.08);
        }
    }

    /// <summary>Samples network positions for presentation without writing to the simulation.</summary>
    public sealed class NetworkPositionPresentation : IDisposable
    {
        private readonly NetworkClientSession _session;
        private readonly Func<IEnumerable<EntityId>> _entities;
        private readonly Func<EntityId, (Vector2 Value, uint Continuity)?> _sample;
        private readonly Func<EntityId, bool> _sharesLocalCorrection;
        private readonly Dictionary<EntityId, NetworkPositionBuffer> _remote = new();
        private readonly NetworkPositionSmoother _correction = new();
        private readonly int _delayTicks;
        private (Vector2 Value, uint Continuity)? _before;

        public NetworkPositionPresentation(NetworkClientSession session, Func<IEnumerable<EntityId>> entities,
            Func<EntityId, (Vector2 Value, uint Continuity)?> sample, Func<EntityId, bool> sharesLocalCorrection = null,
            int delayTicks = 3)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _entities = entities ?? throw new ArgumentNullException(nameof(entities));
            _sample = sample ?? throw new ArgumentNullException(nameof(sample));
            _sharesLocalCorrection = sharesLocalCorrection;
            if (delayTicks < 0) throw new ArgumentOutOfRangeException(nameof(delayTicks));
            _delayTicks = delayTicks;
            Capture();
            session.BeforeState += BeforeState;
            session.StateReceived += Capture;
        }

        private void BeforeState() => _before = _sample(_session.LocalPlayer);

        private void Capture()
        {
            if (_sample(_session.LocalPlayer) is { } local)
                _correction.Correct(_before?.Value ?? local.Value, local.Value, _before?.Continuity == local.Continuity);
            else
                _correction.Correct(default, default, false);

            foreach (var id in _entities())
                if (id != _session.LocalPlayer && _sample(id) is { } position)
                {
                    if (!_remote.TryGetValue(id, out var buffer))
                        _remote.Add(id, buffer = new NetworkPositionBuffer());
                    buffer.Add(_session.AuthorityTick, position.Value, position.Continuity);
                }
            foreach (var id in _remote.Keys.ToArray())
                if (!_sample(id).HasValue) _remote.Remove(id);
        }

        public void Advance(double seconds) => _correction.Advance(seconds);

        public Vector2? Sample(EntityId id)
        {
            if (_sample(id) is not { } position) return null;
            if (id == _session.LocalPlayer)
                return _session.Prediction?.PredictionEnabled == true ? _correction.Render(position.Value) : position.Value;
            if (_session.Prediction?.Predicts(id) == true)
                return _sharesLocalCorrection?.Invoke(id) == true ? _correction.Render(position.Value) : position.Value;
            return _remote.TryGetValue(id, out var buffer)
                ? buffer.Sample(_session.AuthorityTick - _delayTicks + _session.Alpha) ?? position.Value
                : position.Value;
        }

        public void Dispose()
        {
            _session.BeforeState -= BeforeState;
            _session.StateReceived -= Capture;
            _remote.Clear();
        }
    }
}
