using System.Numerics;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class NetworkPositionTests
    {
        [Test]
        public void Snapshot_interpolation_is_bounded_and_teleport_clears_previous_positions()
        {
            var buffer = new NetworkPositionBuffer();
            buffer.Add(10, Vector2.Zero, 0); buffer.Add(20, new Vector2(10, 0), 0);
            Assert.That(buffer.Sample(15), Is.EqualTo(new Vector2(5, 0)));
            buffer.Add(19, new Vector2(90, 0), 1);
            Assert.That(buffer.Sample(15), Is.EqualTo(new Vector2(5, 0)));
            buffer.Add(21, new Vector2(50, 0), 1);
            Assert.That(buffer.Sample(15), Is.EqualTo(new Vector2(50, 0)));
            for (var tick = 22; tick < 200; tick++) buffer.Add(tick, new Vector2(tick, 0), 1);
            Assert.That(buffer.Count, Is.EqualTo(64));
        }
        [Test]
        public void Correction_changes_only_visual_position_and_true_teleport_snaps()
        {
            var smoother = new NetworkPositionSmoother();
            smoother.Correct(new Vector2(10, 0), Vector2.Zero, true);
            Assert.That(smoother.Render(Vector2.Zero), Is.EqualTo(new Vector2(10, 0)));
            smoother.Advance(1);
            Assert.That(smoother.Render(Vector2.Zero).Length(), Is.LessThan(0.001f));
            smoother.Correct(Vector2.Zero, new Vector2(50, 0), false);
            Assert.That(smoother.Render(new Vector2(50, 0)), Is.EqualTo(new Vector2(50, 0)));
        }
    }
}
