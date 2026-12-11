# Mosaic Framework

Game architecture for Unity with the game logic in plain C#. The domain (world, rules, game flow) does not
reference Unity, so the whole game can be built and tested with regular .NET, and Unity is only the presentation.

- **Entities and components** in a `World` with sparse-set storage: allocation-free queries and systems.
- **Commands in, events out**: input from the player, AI, cheats or network goes through a `CommandBus`; every change
  is announced by an event on an allocation-free `EventBus`.
- **Strict roles**: Operations are the only code that changes components, Evaluators and Queries only read,
  Reactions connect features without making them depend on each other.
- **Predictable actions**: each command or system tick runs as one `Simulation` action with clear visibility rules,
  and reads that miss a buffered change are reported.
- **Debugging**: simulation trace and world inspector in the editor, match recording and exact replay.
- **Game state that survives**: saves with atomic writes and version migrations, seeded random streams that are
  saved with the game, loading through operations a game state polls (scenes, Resources, your own).
- **Tests**: `Mosaic.Testing` checks the role rules against compiled code and records events for assertions.
- **Everyday tools**: a cheat console and a cheat window built from one registration, sounds and effects bound
  to events, rebindable controls saved as settings, a game clock with pause and slow motion, timers for models.
- **UI shell**: screens that follow the domain state machine, windows, popups, input layers, entity views with pooling.

## Mosaic and ECS

Mosaic uses the core ideas of ECS: entities are ids, behaviour comes from composing components, systems iterate
over component sets, and structural changes are deferred. It is **not** a performance-first ECS like DOTS. The
differences are deliberate:

- components are classes that protect their own rules, and only the Operations of the owning feature change them;
- input enters through commands that can be rejected with a reason, and changes are announced with events;
- every command and system tick is one action with simple visibility rules;
- the target is thousands to tens of thousands of entities on one thread, with readable and testable rules.

The full comparison, with the reason behind each difference, is in
[Architecture, section 2](Documentation~/Architecture.md#2-mosaic-and-ecs).

## Documentation

| Read | When |
|---|---|
| [Getting Started](Documentation~/GettingStarted.md) | first: a step-by-step tutorial that builds a small complete game |
| [Design Guide](Documentation~/DesignGuide.md) | every day: common decisions with "don't / what goes wrong / do / why" |
| [Architecture](Documentation~/Architecture.md) | to understand the design: roles, the life of an action, visibility rules, Mosaic and ECS |
| [Reference](Documentation~/Reference.md) | to look something up: every type of the package, its members and pitfalls |

## Installation

Unity 2021.3 or newer (tested on 6000.3; if something doesn't work on an older version, please open an issue).
In **Window > Package Manager > + > Add package from git URL**, with the version you want after `#`:

```
https://github.com/Caxatii/mosaic-framework.git#v0.3.0
```

Without `#v…` you get the latest `main`, which may contain unreleased changes. To update, change the tag in
`Packages/manifest.json` and read the [changelog](CHANGELOG.md) first.

Dependencies (`com.unity.ugui`, `com.unity.inputsystem`) are installed automatically. On Unity 2021 and 2022
the project also needs the **TextMeshPro** package (it is installed in the default project templates; in Unity 6
it is part of uGUI).

## Versions

Versions follow [Semantic Versioning](https://semver.org) as `vX.Y.Z`, with the usual rule for `0.x` while the API
settles:

| Release | Before 1.0 | From 1.0 |
|---|---|---|
| Breaking changes (see below) | `0.Y.0` | `X.0.0` |
| New features, old code works as before | `0.Y.0` or `0.Y.Z` | `X.Y.0` |
| Fixes only | `0.Y.Z` | `X.Y.Z` |

Breaking means more than a changed signature: a public type or member removed or renamed, the same API behaving
differently (marked **Behaviour change** in the changelog), saved data of the package (replays, versioned saves,
input bindings) no longer readable, a changed GUID or serialized field name of a package asset, or a higher minimum
Unity version. Members are marked `[Obsolete]` for at least one minor version before they are removed. Previews of
coming features are tagged `vX.Y.Z-preview.N`.

## Quick start

```csharp
using Mosaic.Core;

public sealed class Health : IModel
{
    public Health(float max) => Max = Current = max;

    public float Max { get; }
    public float Current { get; private set; }

    internal float Take(float amount)
    {
        var dealt = System.Math.Min(amount, Current);
        Current -= dealt;
        return dealt;
    }
}

public readonly struct Damaged : IEvent
{
    public Damaged(EntityId target, float amount) { Target = target; Amount = amount; }

    public EntityId Target { get; }
    public float Amount { get; }
}

public readonly struct HitCommand : IEntityCommand
{
    EntityId IEntityCommand.Entity => Target;

    public HitCommand(EntityId target, float amount) { Target = target; Amount = amount; }

    public EntityId Target { get; }
    public float Amount { get; }
}

public enum HitError { NoHealth }

internal sealed class HealthOperations
{
    private readonly IEventBus _events;

    public HealthOperations(IEventBus events) => _events = events;

    public void Damage(Entity target, float amount)
    {
        var dealt = target.Get<Health>().Take(amount);
        if (dealt > 0)
            _events.Publish(new Damaged(target.Id, dealt));
    }
}

internal sealed class HealthCommandHandler : CommandHandler
{
    private readonly HealthOperations _operations;

    public HealthCommandHandler(GameplayContext context, HealthOperations operations) : base(context)
    {
        _operations = operations;
        On<HitCommand>(Hit);
    }

    private CommandResult Hit(Entity target, HitCommand command)
    {
        if (!target.Has<Health>())
            return CommandResult.Rejected(HitError.NoHealth);

        _operations.Damage(target, command.Amount);
        return CommandResult.Ok;
    }
}
```

Assembling and using the world:

```csharp
var context = new GameplayContext();
var healthOperations = new HealthOperations(context.Events);
new HealthCommandHandler(context, healthOperations);

context.Events.Subscribe<Damaged>(e => UnityEngine.Debug.Log($"{e.Target} took {e.Amount}"));

var enemy = context.World.Spawn(kind: 1);
enemy.Add(new Health(30));

var result = context.Commands.Send(new HitCommand(enemy.Id, 10)); // Ok, logs "Entity(0:0) took 10"
```

In a real game the composition root (a match class) owns a `FixedStepClock` and registers systems in a
`SystemSchedule`. The clock turns elapsed game time into fixed simulation steps. Each due system runs as an
action in registration order. `GameplayContext.Scheduler` runs one-shot domain actions before systems on each
tick. See [fixed-step simulation](Documentation~/Reference.md#fixedstepclock-and-systemschedule) and
[DomainScheduler](Documentation~/Reference.md#domainscheduler).

## Networking

Selective whole-model replication and opt-in prediction run existing game rules in independent contexts.
NetworkProfile declares whole-model grants, held input, one-shot actions, event visibility and prediction.
Replication and prediction support Allow/Deny defaults with explicit exceptions. A generated NetworkModelCatalog
separates known wire formats from permissions; Event<T>() checks all entity references against the recipient policy.
NetworkServerSession and NetworkClientSession own clocks, bootstrap, resend, replay and final action outcomes.
Tick-aligned firing predicts weapon state and projectile travel. Explicit spawn/despawn policies bound reversible
entity changes; automatic creation identities reconcile existing views with server entities. PredictEvent<T>()
plays selected local cues immediately and suppresses replay and authority echoes. Damage remains authoritative.
Register models with Allow<T>() and commands with ContinuousInput<T>() / Action<T>(); the build generates complete state IO and
wire contracts from their fields. Custom codecs remain optional extensions; wire IDs are automatic and order independent.
Bounded input history, authoritative restore/replay, command receipts, binary packets, and stream framing are
documented in [Networking](Documentation~/Networking.md). In this repository, open
`pwsh -File Tools/NetworkReview.ps1 -Mode Build` followed by `-Mode Play` for a server and two playable clients.
The ordinary game menu also offers Host multiplayer and Join server. Open
**Mosaic > Networking > Arena Network Review** for the real game with independent clients and late join, or
**Mosaic > Networking > Prediction Demo** to compare immediate local movement with delayed authority.

## Tests

Add the package to `"testables"` in `Packages/manifest.json` to run its tests in the Unity Test Runner.

## License

[MIT](LICENSE.md)
