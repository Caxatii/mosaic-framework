# Multiplayer Sessions and Selective Prediction

Start with `NetworkProfile`, `NetworkServerSession`, and `NetworkClientSession`. A profile declares game
choices: visible whole models, command authority, continuous input, one-shot actions, presentation events,
and the systems safe to predict. Sessions own clocks, bootstrap, measured input lead, resend history,
authoritative restore, replay, action deduplication and connection cleanup. The existing domain command bus
continues to serve server AI and internal rules.

## Try the Real Arena

### Separate playable processes

With the project open in Unity, run these commands from the repository root:

```powershell
pwsh -NoProfile -File Tools/NetworkReview.ps1 -Mode Build
pwsh -NoProfile -File Tools/NetworkReview.ps1 -Mode Play
pwsh -NoProfile -File Tools/NetworkReview.ps1 -Mode Test
```

The build uses `Assets/Scenes/Arena.unity` and produces `Builds/NetworkReview/Prediction/Mosaic.exe`.
Play starts a background authority and two visible clients with the ordinary arena, HUD and inventory.
Use WASD to move, mouse to aim/fire, and I for inventory. The script prints the server shutdown command.
The server listens on loopback. `-Port 8000` selects a different port. Test invokes the Unity TestRunner API
and saves EditMode results to `Library/NetworkReview/editmode.xml`.

Alternatively launch the executable normally. **Host multiplayer** starts a local server. Another player
enters `127.0.0.1:7777` and selects **Join server**. The host plays directly in the authority world. Escape
cancels connecting. Disconnect returns to the menu with a reason. Leaving the host's match stops the server.
Single-player New Game and Continue retain save and replay behavior. Multiplayer retains the local profile
and keeps simulating while the pause menu is open.

The executable also supports explicit roles:

```powershell
./Builds/NetworkReview/Prediction/Mosaic.exe -batchmode -nographics -mosaic-server 7777
./Builds/NetworkReview/Prediction/Mosaic.exe -mosaic-host 7777
./Builds/NetworkReview/Prediction/Mosaic.exe -mosaic-connect 127.0.0.1:7777 -mosaic-delay-ms 60
```

`TcpNetworkListener` accepts a configurable bind address. The Arena review caps the server at eight remote
players. TCP IO runs off the game thread. The server processes accepted connections, commands and snapshots
on the simulation thread.

Build and check the playable host with one delayed remote client:

```powershell
pwsh -NoProfile -File Tools/NetworkReview.ps1 -Mode Smoke -Build -WithHost -DelayMilliseconds 60
```

The remote client adds the specified one-way delay independently to sent and received packets. Smoke checks
movement, stop, the displayed positions of the running shooter, projectile and other player, shot latency,
identity, privacy and the final command outcome. The playable host also drives a combat review using the
ordinary Arena systems: a moving enemy and projectile approach each other, a visible enemy fires, and the
authority displaces the guest continuously to induce and measure a smoothed prediction correction. Both
processes count the player's shot after event delivery. Reports stay in `Library/NetworkReview`.

### In-process inspection

Open **Mosaic > Networking > Arena Network Review** in Unity, without entering Play mode. Start the review,
then join the second client while waves are running. The authority and both clients use ordinary `Match`
composition. Move either player, fire, reload, pick up or use an inventory slot. Watch the final accepted or
rejected action result. Each client has a separate World, an authority-assigned player, public actor/projectile
state, and its own private inventory. Source-only AI, combat, loot, waves and inventory rules run unchanged.
The review uses the project's ArenaConfig assets; no test content or alternate movement implementation is used.

**Mosaic > Networking > Prediction Demo** provides a focused movement review: WASD/arrows, prediction toggle,
teleport, speed correction, visibility changes, delay, jitter and packet loss. Space pauses this development
scenario. The orange actor exists only on the authority. The demo calls the same framework sessions; it does
not calculate client lead from server memory or implement resend/replay itself.

## Migration Example

Arena constructs the same Match in all modes. Single-player and the host use a simulation context. A remote
client uses a prediction context. Declare the systems once and pass the same schedule to each tick runner:

```csharp
schedule.EveryTick(movementSystem);
schedule.EveryTick(projectileSystem);

void RunLocalTick(long tick) =>
    schedule.RunFixedTick(context, tick, ticksPerSecond, localClock: true, beforeInput, afterTick);

void RunSessionTick(long tick, float delta) =>
    schedule.RunFixedTick(context, tick, ticksPerSecond, localClock: false, beforeInput, afterTick);
```

The local runner records the tick marker after the input hook. The network client samples through its
session and reuses sampled input across catch-up and replay. The legacy variable-step recording reader
still uses the original format. The host keeps its ordinary command bus and runs authority hooks.

The same Arena presentation subscribes through Match:

```csharp
match.BeforePlayerInput += SampleControls;
using var events = match.CreatePresentationFeed();
using var shots = events.Subscribe<WeaponFired>(ShowShot);

// Read the current assignment inside the input handler.
if (match.LocalPlayer is { } player)
    match.PlayerCommands.Send(new MoveCommand(player, direction));
```

Deliver the feed outside simulation and remove the input subscription when the screen exits. Arena owns
defeat rules. A defeated network player remains in the match as an observer, and the server continues
for other players. The presentation feed receives confirmation without re-running domain Reactions.

The game supplies the profile and its declared types generate serializers at build time:

```csharp
var models = NetworkModelCatalog.FromAssembly<Match>();

NetworkProfile Profile() => new NetworkProfile(
    (world, owner) => new ReplicationPolicy(entity => VisibleTo(world, owner, entity),
        models: models, defaultBehavior: NetworkDefault.Allow)
        .Deny<LootDrop>()
        .Allow<Backpack>(entity => entity.Id == owner),
    owner => new PredictionPolicy(entity => entity.Id == owner))
    .ContinuousInput<MoveCommand>(owner => new MoveCommand(owner, Vector2.Zero), prediction: Prediction.Local)
    .Action<UseItemCommand>()
    .Event<InventoryChanged>(recipient: message => message.Owner);

var server = new NetworkServerSession(authority, Profile(), SimulateAuthorityTick);
var client = new NetworkClientSession(prediction, Profile(), clientConnection, SimulatePredictionTick);
server.Disconnected += RemovePlayer;
server.Attach(serverConnection, CreatePlayer, RemovePlayer);

// Each process advances its own session with its own elapsed real time.
server.Advance(serverElapsed);
client.Advance(clientElapsed);

// Existing player input and presenters receive client.Input as ICommandBus.
client.Input.Send(new MoveCommand(client.LocalPlayer, direction));
var request = client.Input.Submit(new UseItemCommand(client.LocalPlayer, slot));
request.OnResolved(result => ShowResult(result.Status, result.Reason));
```

Arena passes its TCP connector and session factory to NetworkClientConnection. The framework handles connection
timeout, cancellation, assignment readiness and late transport disposal. On the host, CreatePlayer and
RemovePlayer supply game entry and exit rules. Attach rolls back a created player if assignment fails.
Disconnected covers players whose assignment succeeded. Arena removes the actor and owned items on disconnect.

Arena uses World.Ownership.IsInSubtree for private inventory. A recipient gets their own backpack and equipment
and can see public enemy equipment. Others' carried items are excluded. A scheduled command is visible only
for the recipient or a visible enemy, and its entity references must pass visibility checks. Arena explicitly
allows new generated models on visible entities by default and explicitly lists remote commands and predicted
systems. Review visibility when adding a model. Kind, the entity ID, and model codecs do not grant
permission to use a remote command.
`NetworkConnection.MemoryPair()` is a bounded local connection. `NetworkConnection.FromStream(duplexStream)`
provides bounded asynchronous byte queues over the framing transport, including a TCP NetworkStream. IO never
touches World. An authenticated host supplies each connection and assigns its player; packets cannot assign
ownership. All session/world calls and callbacks run on one owning thread and must not reenter session methods.
Dispose sessions when leaving. A disconnected player receives released latest-value inputs; ArenaServer also
removes that actor on the authority. A new connection requires a fresh client Match/World.

Model formats and permissions are separate. `NetworkModelCatalog.FromAssembly<Match>()` generates a catalog
of public, concrete top-level IModel types in Match's assembly, plus Kind. Declare it inside that assembly.
Private or library models can be added with explicit codecs. The catalog is a bounded schema scope.
Unknown types outside it are excluded. Unsupported catalog state produces a build diagnostic even if a
policy later denies that type.

## Input and Final Results

`ContinuousInput<T>(released)` declares held input such as movement. The gateway caches a detached encoded value and
repeats it in future input ticks until replaced, including the released/zero value. Losing a stop packet cannot
permanently retain movement while the connection continues delivering packets. The release factory supplies
safe neutral input at bootstrap and disconnect. Missing ticks do not stall authority. Client lead starts small
and adapts from echoed local elapsed time; the client never reads authority memory or simulator latency.

`Action<T>()` declares one-shot authority actions. Each request has a stable sequence, is resent until confirmed,
and executes at the next available authority tick. It is not silently assigned to an expired prediction tick.
Actions are not locally predicted. The authority checks registered type and per-player permission, executes the
ordinary handler once, then includes its result with a coherent snapshot. The client applies state before
notifying completion. Stable requests tolerate duplicate/reordered packets. The deduplication window retains
512 outcomes; requests older than that window report Uncertain and never execute again. Pending requests
resolve Disconnected on connection loss. There are at most 64 pending actions and eight processed per peer/tick.

`ICommandBus.Send` returns Pending for queued network input, not domain success. `IsOk` means final immediate
success only. Presenters that show command errors must skip Pending and listen to `ICommandCompletionSource`
for final results. `Submit` exposes a request handle with Queued/Accepted/Rejected/Uncertain/Disconnected status.
Never retry an uncertain action as a new request automatically. Low-level prediction receipts remain separate:
Accepted/Rejected/NotRecorded describe exact-tick latest-value samples, not one-shot action completion.

## Whole Models, Generated Codecs and Shared Content

`Allow<T>()`, `ContinuousInput<T>()`, `Action<T>()` and `Event<T>()` explicitly register concrete domain types. The Unity
IL postprocessor and .NET build tool generate complete typed state IO and exact restoration constructors. Normal
constructors, setters, Operations and Reactions are bypassed during restoration. No DTO, manual field list,
numeric model ID or per-model codec class is required. IDs are deterministic qualified-type hashes; duplicate
types and collisions fail. Renaming a type or changing stored fields changes the wire contract. Endpoints must
update together; schema checks are compatibility checks, not authentication.

All stored instance fields participate, including private/readonly fields and property backing fields. Computed
properties have no state. NonSerialized fields reset; generated Observable bookkeeping is transient. Private
gameplay data belongs in a separate IModel with its own explicit grant. Unregistered models are never inspected
or encoded. No Kind grant means no entity or ID. Flags, ownership links and referenced entities are not granted
implicitly. Account for EntityId references in visible models and events before granting them.

Supported values include finite primitives, enum, string, Vector2, EntityId, supported structs and sealed
non-generic classes, arrays, List<T>, Nullable<T>, and Dictionary<TKey,TValue> with scalar keys. Nested data may
be null. Collections are bounded to 4096 items, aggregate items to 16384/value, strings to 65536 UTF-8 bytes,
and static nesting to 16. Mutable aliases, recursive types, polymorphic fields, services and nested IModel graphs
fail explicitly. References to other entities use EntityId. For another library's supported value type, add
`[NetworkSerializable]` in its owning assembly. This generates IO without granting visibility.

Immutable definitions can be shared content instead of copied into every model. Mark configuration classes
(or their configuration interface) `[NetworkReference]`, create `NetworkContent.From(configuration)` once, and
pass it to `new ReplicationPolicy(visible, content)`. Generated model IO writes checked content IDs. Both sides
build the same ordered configuration graph; a manifest fingerprint rejects mismatches before state import.
The catalog inspects configuration fields once at composition, never per frame. Treat this graph as immutable
throughout the session. Arena uses this for item/weapon/ability and buff definitions. Runtime model state remains
detached. Custom NetworkCodec and explicit ID/byte-codec overloads remain extension points for unusual formats.

## Presentation and Replay Boundaries

### Predicted combat

Arena movement and firing share the recorded input tick. Fire is a continuous channel with neutral zero aim;
weapon rules determine cadence, ammo, cooldown and reload.
New input is sampled on the current target tick after catch-up has simulated the previous sampled input;
a fresh shot is not aged through an entire lead adjustment before its first render. Input adapters release fire
on button release, blocked input, or player changes through `IContinuousCommandInput.Release<AttackCommand>()`.
Inventory and other non-predicted actions retain their separate final-result gateway.

Select predictable entities in the recipient prediction policy. Mark individual schedule entries with
`schedule.EveryTick(movement, prediction: Prediction.Local)` or the equivalent periodic overload. Explicit
command and system denials override these registrations. Server authorization remains independent. `AllowSpawns(kindPredicate)` explicitly permits configuration kinds created by
recorded inputs. `AllowDespawns(entityPredicate)` permits reversible removal of predictable entities. Predicted
removals bypass authority destruction hooks and ownership cascades. The client stops its projectile at the
first visible swept contact. Authority applies damage and buffs immediately at contact, so the next projectile
in the tick can pass through a target that has already died.

The framework assigns each input-created entity a `NetworkSpawnId` from its input stream, command sequence and
creation ordinal. Both simulations run ordinary spawn code. Provisional slots use separate generations; full state
restoration removes them before replay, and free slots are reused. The authority sends creation identities only
where permitted by recipient policy. `EntityReconciled` moves the existing view to its confirmed identity.
Rejection, missed input or expiry removes the speculative result; ammo and timers restore from complete models.
Input commands cannot target provisional slots.

Register `.Event<WeaponFired>(prediction: Prediction.Local)` to play the local cue immediately. Creation-scoped
event identities suppress replay and later authority confirmation. Other recipients receive the authority cue.
A rejected shot can have already played its local sound. The resulting entity and game state are corrected.

Known visible projectiles use prediction time. Local shots share the actor's visual correction offset. Enemy
attacks that have not reached a client cannot be predicted reliably. Reaction time and attack warnings are
gameplay decisions, and divergent snapshots can require correction.

BrainSystem still uses its existing AI generator. Locally, World.Random consumes the supplied stream and the
current state is captured with the run. In a network action it forks from the base seed and stable action
identity. Unseen actors therefore cannot advance another actor's stream, and replay reconstructs the fork.
This requires matching seeds, rule identity and action identity. Network draws can differ from a local match's
sequential stream.

Normal shots call AttackCommand immediately. The command timeline covers explicitly scheduled commands that
must restore and cancel by tick. Arena's normal weapons need no scheduled preparation, so the command timeline
and local delegate scheduler retain their separate APIs.

`InputConfirmed` reports exact-tick outcomes. `RoundTripMilliseconds`, `UnrecordedInputCommands` and
`SupersededStates` expose review metrics. A client reconciles the newest complete state in each pump. Retained
receipts and unacknowledged cues are repeated in that state. Use one build across participants.

Snapshots preserve EntityId index/generation, remove missing models/entities, and restore allowed full state
before replaying unconfirmed input. Capture/apply require completed simulation actions and no pending world or
event work. Decode finishes before import. Snapshot import bypasses normal Spawn/Destroy, before-destroy hooks,
ownership cascades and domain Reactions. Models are replaced; rebind rather than retaining old references.

`client.Events` combines presentation-only lifecycle and explicitly granted authority events. Feed it into
EventFeed for a screen. `Event<T>()` generates typed reference traversal and sends only when every EntityId in
the complete event is visible for the recipient, including nested fields, nullable values and collection
keys and values. `Event<T>(predicate)` adds audience restrictions such as owner-only inventory notices.
Scalar payload privacy still belongs to the game. Custom event codecs supply entityReferences traversal.
The source rechecks visibility before resend. Events are sequenced, acknowledged and deduplicated on the
client and kept outside the domain bus. The 128-event window holds transient cues. Late join restores state.
`NetworkStateReceived` invalidates presentation after each applied state. Inventory and view spawners use it
to refresh durable state even if a cue was missed.

`NetworkPositionBuffer` retains bounded authoritative position samples. `NetworkPositionSmoother` applies
decaying visual correction without mutating simulation state. `NetworkPositionPresentation` owns the network
time selection and correction. Arena supplies coordinates, the continuity revision, the rule that local
projectiles share their player's correction, and the transform update. Teleports reset interpolation.
Ordinary snapshot replacement preserves continuity and entity removal clears history.

Flags, ownership, structural edits to authority models, damage and inventory actions remain authority-only.
Custom setters, codecs and policies remain trusted game code.
## Limits and Verification

Prediction retains 128 ticks with eight commands/tick and 4096 bytes/command. Full history stops local simulation
until authority frees it. Defaults bound snapshots to 4096 visible entities, index 65535, 64 models/entity and
4 MiB payload; packets are capped at 8 MiB. Connections bound queues, sessions bound per-pump work, action
queues and cue history. Malformed peer input disconnects that peer. The host supplies authentication, encryption,
service discovery, reconnect policy, production traffic controls and bandwidth optimization. No matchmaking,
delta compression or server lag compensation is included. Full state snapshots prioritize a
reviewable correctness baseline; the development simulator is not congestion control.

Run `dotnet test Tools/LogicTests` and Unity EditMode tests. ArenaNetworkTests exercise the actual arena,
independent clients, late join, privacy, repeated stop, final action results and disconnect. CombatPredictionTests
cover immediate running shots, replay cues, late input, and same-tick dodging under latency and loss.
SharedSimulationTests cover deterministic AI spread, immediate damage order, timeline cancellation, and
presentation correction and confirmation. Unity tests check retained projectile views, predicted-time render
positions, and release of fire input. ReplicationTests and
PredictionTests cover boundaries, replay, authorization, malformed packets and stream/TCP framing. Generated
codec tests cover private/readonly state, constructor isolation, detached values and resource bounds.
Generator diagnostics, opt-in, layout changes and idempotence fixtures run after the .NET build:

```text
dotnet Tools/ObservableCodeGen/bin/Debug/net10.0/Mosaic.ObservableCodeGen.dll --check-network Tools/LogicTests/Core/bin/Debug/net10.0/Mosaic.Core.dll Tools/LogicTests/Core/obj/Debug/net10.0/observable-references.txt
```
