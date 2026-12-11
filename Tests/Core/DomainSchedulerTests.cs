using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Mosaic.Core.Tests
{
    public sealed class DomainSchedulerTests
    {
        [Test]
        public void Due_actions_run_once_in_registration_order_and_flush_events_before_later_predicates()
        {
            var context = new GameplayContext(throwOnSubscriberException: true);
            var scheduler = context.Scheduler;
            var calls = new List<string>();
            var ready = false;
            var entity = default(EntityId);

            void Publish()
            {
                calls.Add("first");
                entity = context.World.Spawn(1).Id;
                context.EventBus.Publish(new Ping());
            }

            bool Ready() => ready;
            void Respond() => calls.Add("condition");

            context.Events.Subscribe<Ping>(_ =>
            {
                Assert.That(context.World.Get<Kind>(entity).Id, Is.EqualTo(1));
                calls.Add("event");
                ready = true;
            });
            scheduler.After(TimeSpan.Zero, Publish);
            scheduler.When(Ready, Respond);
            scheduler.After(TimeSpan.Zero, () => calls.Add("last"));
            Assert.That(calls, Is.Empty);

            Tick(scheduler, 1);
            Tick(scheduler, 2);

            Assert.That(calls, Is.EqualTo(new[] { "first", "event", "condition", "last" }));
        }

        [Test]
        public void A_pending_condition_is_polled_until_it_first_becomes_true()
        {
            var scheduler = new GameplayContext().Scheduler;
            var polls = 0;
            var calls = 0;
            scheduler.When(() => ++polls == 3, () => calls++);

            for (var tick = 1; tick <= 4; tick++)
            {
                Tick(scheduler, tick);
                Assert.That(calls, Is.EqualTo(tick >= 3 ? 1 : 0));
            }

            Assert.That(polls, Is.EqualTo(3));
        }

        [Test]
        public void Pending_work_can_be_cancelled_before_or_during_the_phase()
        {
            var scheduler = new GameplayContext().Scheduler;
            var calls = new List<string>();
            ScheduledAction cancelledInCallback = default;

            var cancelledBefore = scheduler.When(
                () => throw new AssertionException("The cancelled condition was polled"),
                () => calls.Add("cancelled before"));
            cancelledBefore.Dispose();
            cancelledBefore.Cancel();

            scheduler.After(TimeSpan.Zero, () =>
            {
                calls.Add("cancel");
                cancelledInCallback.Cancel();
            });
            cancelledInCallback = scheduler.After(TimeSpan.Zero, () => calls.Add("cancelled during"));
            scheduler.After(TimeSpan.Zero, () => calls.Add("survived"));

            Tick(scheduler, 1);
            Tick(scheduler, 2);

            Assert.That(calls, Is.EqualTo(new[] { "cancel", "survived" }));
        }

        [Test]
        public void Input_work_is_eligible_this_phase_and_work_registered_in_callbacks_waits()
        {
            var context = new GameplayContext();
            var scheduler = context.Scheduler;
            var calls = new List<string>();
            scheduler.After(TimeSpan.Zero, () =>
            {
                calls.Add("callback");
                scheduler.When(() => true, () => calls.Add("child condition"));
                scheduler.After(TimeSpan.Zero, () => calls.Add("child delay"));
            });

            context.Simulation.Run(() =>
            {
                scheduler.When(() => true, () => calls.Add("input condition"));
                scheduler.After(TimeSpan.Zero, () => calls.Add("input delay"));
            });
            Tick(scheduler, 1);
            Assert.That(calls, Is.EqualTo(new[] { "callback", "input condition", "input delay" }));

            Tick(scheduler, 2);
            Assert.That(calls, Is.EqualTo(new[]
            {
                "callback", "input condition", "input delay", "child condition", "child delay"
            }));
        }

        [TestCase(30, 30, 8)]
        [TestCase(144, 30, 8)]
        [TestCase(30, 60, 15)]
        [TestCase(144, 60, 15)]
        public void A_deadline_uses_the_first_fixed_tick_at_or_after_its_delay(
            int framesPerSecond, int ticksPerSecond, long dueTick)
        {
            var scheduler = new GameplayContext().Scheduler;
            var clock = new FixedStepClock(ticksPerSecond);
            var fired = new List<long>();
            scheduler.After(TimeSpan.FromMilliseconds(250), () => fired.Add(clock.TickIndex));
            Action step = () => Tick(scheduler, clock.TickIndex, ticksPerSecond);

            for (var frame = 0; frame < framesPerSecond; frame++)
                clock.Advance(1d / framesPerSecond, step);

            Assert.That(fired, Is.EqualTo(new[] { dueTick }));
        }

        [Test]
        public void Paused_frames_do_not_spend_tick_debt_or_advance_a_deadline()
        {
            var scheduler = new GameplayContext().Scheduler;
            var frames = new GameClock();
            var clock = new FixedStepClock(ticksPerSecond: 10, maxTicksPerFrame: 2);
            var fired = new List<long>();
            Action step = () => Tick(scheduler, clock.TickIndex, clock.TicksPerSecond);
            scheduler.After(TimeSpan.FromMilliseconds(300), () => fired.Add(clock.TickIndex));

            using (frames.SlowDown(0.5f))
                Assert.That(clock.Advance(frames.Advance(0.7f), step), Is.EqualTo(2));
            using (frames.HoldPause())
                Assert.That(clock.Advance(frames.Advance(10), step), Is.Zero);
            Assert.That(fired, Is.Empty);

            Assert.That(clock.Advance(frames.Advance(0.01f), step), Is.EqualTo(1));
            Assert.That(fired, Is.EqualTo(new long[] { 3 }));
        }

        [Test]
        public void A_scheduled_command_runs_once_in_live_play_and_replay()
        {
            var live = new GameplayContext();
            var liveHandler = new BeginHandler(live);
            live.Commands.Register(liveHandler);
            live.Commands.Register(liveHandler.Finish);
            var recording = new CommandRecording();
            live.Commands.Recording = recording;

            recording.RecordTick(1f / 60);
            Tick(live.Scheduler, 1);
            live.Commands.Send(new Begin());
            Assert.That(liveHandler.Finish.Calls, Is.Zero);
            recording.RecordTick(1f / 60);
            Tick(live.Scheduler, 2);

            Assert.That(liveHandler.Finish.Calls, Is.EqualTo(1));
            Assert.That(recording.Entries.Count, Is.EqualTo(3));
            Assert.That(recording.Entries[0].IsTick, Is.True);
            Assert.That(recording.Entries[1].Command, Is.TypeOf<Begin>());
            Assert.That(recording.Entries[2].IsTick, Is.True);

            var replay = new GameplayContext();
            var replayHandler = new BeginHandler(replay);
            replay.Commands.Register(replayHandler);
            replay.Commands.Register(replayHandler.Finish);
            var tickIndex = 0L;
            var divergence = recording.Play(replay.Commands, _ => Tick(replay.Scheduler, ++tickIndex));

            Assert.That(divergence, Is.Null);
            Assert.That(replayHandler.Finish.Calls, Is.EqualTo(1));
        }

        [Test]
        public void A_throwing_callback_is_consumed_and_the_scheduler_can_resume()
        {
            var context = new GameplayContext();
            var scheduler = context.Scheduler;
            var error = new InvalidOperationException();
            var calls = 0;
            scheduler.After(TimeSpan.Zero, () => throw error);
            scheduler.After(TimeSpan.Zero, () => calls++);

            Assert.That(Assert.Throws<InvalidOperationException>(() => Tick(scheduler, 1)), Is.SameAs(error));
            Assert.That(context.Simulation.IsRunning, Is.False);

            Tick(scheduler, 2);
            Tick(scheduler, 3);
            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void A_throwing_predicate_can_be_evaluated_again_next_tick()
        {
            var scheduler = new GameplayContext().Scheduler;
            var polls = 0;
            var calls = 0;
            scheduler.When(() => ++polls == 1 ? throw new InvalidOperationException() : true, () => calls++);

            Assert.Throws<InvalidOperationException>(() => Tick(scheduler, 1));
            Assert.That(calls, Is.Zero);

            Tick(scheduler, 2);
            Tick(scheduler, 3);
            Assert.That(polls, Is.EqualTo(2));
            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void Empty_ticks_and_pending_predicate_checks_do_not_allocate_after_warmup()
        {
#if UNITY_5_3_OR_NEWER
            Assert.Ignore("Allocation checks run in dotnet test only");
#else
            var empty = new GameplayContext().Scheduler;
            var pending = new GameplayContext().Scheduler;
            var polls = 0;
            pending.When(() =>
            {
                polls++;
                return false;
            }, () => { });
            pending.After(TimeSpan.FromHours(1), () => { });

            for (var tick = 1; tick <= 100; tick++)
            {
                Tick(empty, tick);
                Tick(pending, tick);
            }

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var tick = 101; tick <= 200; tick++)
            {
                Tick(empty, tick);
                Tick(pending, tick);
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.That(allocated, Is.Zero);
            Assert.That(polls, Is.EqualTo(200));
#endif
        }

        private static void Tick(DomainScheduler scheduler, long tickIndex, int ticksPerSecond = 60) =>
            scheduler.Tick(tickIndex, ticksPerSecond);

        private readonly struct Ping : IEvent { }
        private readonly struct Begin : ICommand { }
        private readonly struct Finish : ICommand { }

        private sealed class BeginHandler : ICommandHandler<Begin>
        {
            private readonly GameplayContext _context;

            public BeginHandler(GameplayContext context) => _context = context;

            public FinishHandler Finish { get; } = new FinishHandler();

            public CommandResult Handle(Begin command)
            {
                _context.Scheduler.After(TimeSpan.Zero, () => _context.Commands.Send(new Finish()));
                return CommandResult.Ok;
            }
        }

        private sealed class FinishHandler : ICommandHandler<Finish>
        {
            public int Calls { get; private set; }

            public CommandResult Handle(Finish command)
            {
                Calls++;
                return CommandResult.Ok;
            }
        }
    }
}
