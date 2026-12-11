using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class FixedStepTests
    {
        [TestCase(30)]
        [TestCase(60)]
        public void Frame_partitions_produce_the_same_simulation_ticks(int framesPerSecond)
        {
            var clock = new FixedStepClock();
            var ticks = new List<long>();
            Action step = () => ticks.Add(clock.TickIndex);

            for (var frame = 0; frame < framesPerSecond; frame++)
                clock.Advance(1d / framesPerSecond, step);

            Assert.That(ticks.Count, Is.EqualTo(60));
            Assert.That(ticks[0], Is.EqualTo(1));
            Assert.That(ticks[59], Is.EqualTo(60));
            Assert.That(clock.Alpha, Is.Zero.Within(1e-6));
        }

        [Test]
        public void Catch_up_retains_debt_and_a_paused_frame_does_not_consume_it()
        {
            var clock = new FixedStepClock(ticksPerSecond: 10, maxTicksPerFrame: 2);
            var ticks = new List<long>();
            Action step = () => ticks.Add(clock.TickIndex);

            Assert.That(clock.Advance(0.55, step), Is.EqualTo(2));
            Assert.That(clock.Alpha, Is.EqualTo(1));
            Assert.That(clock.Advance(0, step), Is.Zero);

            clock.Step(step);
            Assert.That(clock.Advance(0.01, step), Is.EqualTo(2));
            Assert.That(clock.Advance(0.01, step), Is.EqualTo(1));
            Assert.That(clock.Alpha, Is.EqualTo(0.7).Within(1e-6));
            Assert.That(ticks, Is.EqualTo(new long[] { 1, 2, 3, 4, 5, 6 }));
        }

        [Test]
        public void Halt_between_ticks_preserves_the_remaining_time()
        {
            var clock = new FixedStepClock(ticksPerSecond: 10);
            Action step = () => { };

            Assert.That(clock.Advance(0.3, step, () => clock.TickIndex == 1), Is.EqualTo(1));
            Assert.That(clock.Advance(0.01, step), Is.EqualTo(2));
            Assert.That(clock.TickIndex, Is.EqualTo(3));
        }

        [TestCase(30, 8, 15, 23, 30)]
        [TestCase(60, 15, 30, 45, 60)]
        public void Interval_deadlines_do_not_drift(int rate, int first, int second, int third, int fourth)
        {
            var clock = new FixedStepClock(rate);
            var context = new GameplayContext();
            var schedule = new SystemSchedule();
            var ticks = new List<long>();
            schedule.Every(TimeSpan.FromMilliseconds(250), new TestSystem(delta =>
            {
                Assert.That(delta, Is.EqualTo(0.25f));
                ticks.Add(clock.TickIndex);
            }));

            for (var i = 0; i < rate; i++)
                clock.Step(() => schedule.Tick(context.Simulation, clock.TickIndex, rate));

            Assert.That(ticks, Is.EqualTo(new long[] { first, second, third, fourth }));
        }

        [TestCase(30)]
        [TestCase(60)]
        public void A_one_second_system_runs_ten_times_over_ten_seconds(int rate)
        {
            var context = new GameplayContext();
            var schedule = new SystemSchedule();
            var calls = 0;
            var tickIndex = 0L;
            schedule.Every(TimeSpan.FromSeconds(1), new TestSystem(delta =>
            {
                calls++;
                Assert.That(delta, Is.EqualTo(1f));
                Assert.That(tickIndex, Is.EqualTo(calls * rate));
            }));

            for (tickIndex = 1; tickIndex <= 10 * rate; tickIndex++)
                schedule.Tick(context.Simulation, tickIndex, rate);

            Assert.That(calls, Is.EqualTo(10));
        }

        [Test]
        public void Registering_a_periodic_system_preserves_independently_offset_effect_timers()
        {
            const int rate = 60;
            var context = new GameplayContext();
            var schedule = new SystemSchedule();
            var firstTimer = new Countdown(1f, 0.25f);
            var secondTimer = new Countdown(1f, 0.75f);
            var firstTicks = new List<int>();
            var secondTicks = new List<int>();
            var scheduledTicks = new List<int>();
            var tickIndex = 0;
            schedule.EveryTick(new TestSystem(delta =>
            {
                firstTimer = firstTimer.Repeat(delta, out var firstRepeats);
                secondTimer = secondTimer.Repeat(delta, out var secondRepeats);
                for (var i = 0; i < firstRepeats; i++)
                    firstTicks.Add(tickIndex);
                for (var i = 0; i < secondRepeats; i++)
                    secondTicks.Add(tickIndex);
            }));

            for (tickIndex = 1; tickIndex <= 2 * rate; tickIndex++)
            {
                if (tickIndex == 30)
                    schedule.Every(TimeSpan.FromSeconds(1), new TestSystem(_ => scheduledTicks.Add(tickIndex)));
                schedule.Tick(context.Simulation, tickIndex, rate);
            }

            Assert.That(firstTicks, Is.EqualTo(new[] { 15, 75 }));
            Assert.That(secondTicks, Is.EqualTo(new[] { 45, 105 }));
            Assert.That(scheduledTicks, Is.EqualTo(new[] { 60, 120 }));
        }

        [Test]
        public void Schedule_dispatches_due_systems_in_registration_order_and_flushes_events()
        {
            var context = new GameplayContext();
            var schedule = new SystemSchedule();
            var log = new List<string>();
            context.Events.Subscribe<Ping>(_ => log.Add("event"));
            schedule.EveryTick(new TestSystem(delta =>
            {
                Assert.That(delta, Is.EqualTo(0.1f));
                log.Add("first");
                context.EventBus.Publish(new Ping());
            }));
            schedule.Every(TimeSpan.FromMilliseconds(200), new TestSystem(_ => log.Add("interval")));
            schedule.Every(TimeSpan.FromMilliseconds(1), new TestSystem(delta =>
            {
                Assert.That(delta, Is.EqualTo(0.1f));
                log.Add("substep");
            }));

            schedule.Tick(context.Simulation, 1, 10);
            schedule.Tick(context.Simulation, 2, 10);

            Assert.That(log, Is.EqualTo(new[] { "first", "event", "substep", "first", "event", "interval", "substep" }));
        }

        [Test]
        public void A_nested_schedule_leaves_event_dispatch_to_the_outer_simulation_action()
        {
            var context = new GameplayContext();
            var schedule = new SystemSchedule();
            var log = new List<string>();
            context.Events.Subscribe<Ping>(_ => log.Add("event"));
            schedule.EveryTick(new TestSystem(_ => context.EventBus.Publish(new Ping())));
            schedule.EveryTick(new TestSystem(_ => log.Add("system")));

            context.Simulation.Run(() =>
            {
                schedule.Tick(context.Simulation, 1, 60);
                log.Add("outer");
            });

            Assert.That(log, Is.EqualTo(new[] { "system", "outer", "event" }));
        }

        private readonly struct Ping : IEvent { }

        private sealed class TestSystem : ISystem
        {
            private readonly Action<float> _tick;

            public TestSystem(Action<float> tick) => _tick = tick;

            public void Tick(float deltaTime) => _tick(deltaTime);
        }
    }
}
