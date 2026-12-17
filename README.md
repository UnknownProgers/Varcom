# Varcom

Current version: **0.6.2-alpha.1**.

A C# command and console variable framework for games, featuring attribute-based
declarations, source generation, typed handlers, and queued execution.

Varcom has no engine, GUI, logging or DI dependency. The host constructs its services,
registers their existing instances, and calls `CommandProcessor.Update()` on its game thread.
Varcom allocates **0 managed bytes on the calling thread** for typed, text and prepared
calls under the [warmup and capacity conditions](#zero-allocation-contract) below.
Expected parsing errors use value results and prebuilt diagnostics.

Text parameters use `CmdString`, not `string`. It retains an immutable view into the
submitted string, including quote/escape information, and remains valid after execution.
Use `Equals`, enumeration or `TryCopyTo(Span<char>)` without allocations. `ToString()` explicitly
materializes decoded text and may allocate. Retaining a small view retains its entire source.

When using the low-level `RegisterMethod` or `Register<TCommand>` API, read `CommandArguments`
inside the method delegate or factory. Once it returns or throws, `Count` and `Get<T>()`
throw `InvalidOperationException` on all copies, even for pre-tokenized calls. The factory's
arguments expire before the typed handler runs. Values already read, including `CmdString`,
remain valid.

`CommandResult.Value` is a `CommandValue`: use `Get<int>()`, `Get<CmdString>()` or
`TryFormat(Span<char>, out int)` without boxing or allocating formatted strings. Supported
values are CmdString, bool, int, float, double and enum. `CommandValue.From(enumValue)`
creates a typed enum result. `CommandError` is also a value type; check `IsSuccess`, then
`Error.Code`/`Error.Message`. Expected errors carry stable messages and parameter names;
the caller retains the submitted input for display. Constructing dynamic messages or
throwing exceptions can still allocate.
Caught command execution exceptions and exceptions from `ReadVariable` return
`CommandErrorCode.ExceptionThrown`. `result.Error.Exception` retains the original exception,
including its stack trace; retaining that result also retains the exception. Ordinary
`CommandResult.Fail("message")` still returns `ExecutionFailed` with no exception.
`CommandResult.FromException(exception)` explicitly creates the same exception result.
Registration errors and completion callback exceptions still propagate to the host.

Commands are always structs. Enqueue, registration and handlers enforce `struct, ICommand`;
class commands and interface-typed submissions are rejected at compile time.

There is no mandatory invocation context: a method's owner is its registered instance.
Handlers return a value-type `CommandResult`, including expected business failures.
`Enqueue` returns the same result type: success means accepted, not executed. `Update()`
executes the queue without allocating a results collection. Use `Update(OnResult)` to
receive results inline; keep/reuse the delegate when calling every frame. Without a
callback execution results are discarded, including failures. No tickets or completion objects.
The supplied callback must not throw; a callback exception stops the current batch and
leaves unprocessed calls in the queue.

## The main concepts

Think of `give medkit 2`: the command says **what to do**, the handler knows **how to
do it**, and registration makes that handler **available to the processor**.

| Concept          | Responsibility                                                                                                          | Example                                                                                         |
|------------------|-------------------------------------------------------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------|
| Command          | Carries the data for one action. It does not execute itself.                                                            | `GiveItemCmd` contains the item ID and count.                                                   |
| Handler          | Contains the code that performs the action, using its existing game services.                                           | `GiveItemHandler.Handle` changes the inventory.                                                 |
| Command method   | A shorter alternative to a command struct plus a handler.                                                               | A method marked `[Cmd("ping")]` is called on its registered object.                             |
| Console variable | Exposes a field or property for reading and, when writable, changing through commands.                                  | `[Var("capacity")]` exposes inventory capacity.                                                 |
| Registry         | Keeps track of the commands and variables currently available.                                                          | Connects the name `give` and the type `GiveItemCmd` to their handler.                           |
| Registration     | A live connection between a command or variable and a particular object. Removing it makes that connection unavailable. | Registers `give` against this level's `GiveItemHandler` instance.                               |
| Module           | Registers a group together and removes that group on `Dispose()`.                                                       | `LevelCommands` groups the commands available while a level is loaded.                          |
| Processor        | Accepts calls, queues them and executes them when the game calls `Update()`.                                            | `Enqueue("give medkit 2")`, then `Update()`.                                                    |
| Result           | Reports whether accepting or executing a call succeeded, with an optional value or error.                               | An enqueue success means queued; an execution success means the handler completed successfully. |
| Source generator | Writes the connection code at build time from your attributes.                                                          | Generates registration methods and module constructors.                                         |

### Handler versus registration

A handler is an ordinary object with game logic. A registration is the connection that
allows Varcom to call that object. Creating a handler alone does not make its commands
available; attributes describe the connection, and generated registration code establishes it.

The lower-level, per-object form looks like this (import the generated namespace
`Varcom.Generated.Assembly_MyGame` for a project named MyGame):

```csharp
var handler = new GiveItemHandler(inventory);
var registration = registry.Register(handler);

processor.Enqueue("give medkit 2");
processor.Update(); // Calls this handler.

registration.Dispose(); // Removes its commands; does not dispose the handler.
```

Declare at least one module with `[CmdModule]` in a project containing attributed handlers
or objects with commands/variables. The generator does not create an implicit module for you.
A module registers several objects together, so you do not have to keep individual
registration handles. The direct Register overloads above are lower-level generated APIs;
modules are the normal entry point.
Generated constructors and registration helpers assume a non-null registry and owners;
they do not emit runtime null guards.

### Who owns the lifetime?

Your application creates handlers and other game objects. Varcom uses those existing
instances and keeps them reachable while their registrations are active. It never calls
`Dispose()` on those objects. The application also decides when registrations are removed,
either through individual handles or through a module.

For example, on level load the application creates the inventory, its handler and a
`LevelCommands` module. On level unload it disposes that module first, making the level's
commands unavailable, and then releases the level's own resources. A separate global module
can remain active for the whole game. "Level" and "global" are your grouping choices;
Varcom has no special rules for either.

A handler may outlive its registration and be registered again later. Conversely, leaving
an old registration active keeps its handler reachable and its commands available, even if
the game has otherwise finished with that level. Removing a registration does not undo
completed actions. Queued calls resolve the current registration when executed, by console
name for text and command type for typed calls. A replacement receives pending calls. Without
a current registration, text calls report UnknownCommand and typed calls report Unavailable.

The processor does not run the game loop or own the game simulation. Your game calls
`Update()` where command execution belongs. Calls are processed in queue order; calls added
through Enqueue during an update wait for the next update; Insert runs before the pending remainder. Use the registry, processor and
registration
handles on the same game thread.

## Quick start

Reference the Varcom package. It includes the runtime and the source generator.

```sh
dotnet add package Varcom --version 0.6.2-alpha.1
```

Varcom is available on [nuget.org](https://www.nuget.org/packages/Varcom/).
For local package builds and publishing, see
[publishing instructions](https://github.com/UnknownProgers/Varcom/blob/master/docs/publishing.md).
Declare a partial class with `[CmdModule]` to group your commands.

```csharp
using System;
using Varcom;
using Varcom.Contracts;

var registry = new CommandRegistry();
var inventory = new Inventory();
using var commands = new GameCommands(registry, new GiveItemHandler(inventory), inventory);
var processor = new CommandProcessor(registry);

processor.Enqueue("give medkit 2");
processor.Enqueue("capacity 20");
processor.Update(result =>
    Console.WriteLine(result.IsSuccess ? result.Value.ToString() : result.Error.Message));

[CmdModule]
public sealed partial class GameCommands { }

[Cmd("give", "Give an item")]
public readonly record struct GiveItemCmd(CmdString ItemId, int Count = 1) : ICommand;

[CmdHandler(typeof(GiveItemCmd))]
public sealed class GiveItemHandler(Inventory inventory) : ICommandHandler<GiveItemCmd>
{
    public CommandResult Handle(in GiveItemCmd command)
    {
        if (command.Count <= 0) return CommandResult.Fail("Count must be positive.");
        inventory.Count += command.Count;
        return CommandResult.Ok($"Given {command.Count} x {command.ItemId}");
    }
}

public sealed class Inventory
{
    public int Count { get; set; }
    [Var("capacity")] public int Capacity { get; set; } = 10;
}
```

`[CmdModule]` without a type list selects all valid attributed handlers and objects declared
in the current assembly. The generator creates the module constructor and `Dispose()`.
The constructor takes CommandRegistry first, then an existing instance per object, sorted by
fully qualified type name. Construction registers the group atomically; Dispose removes
registrations without disposing those objects. No implicit module is generated.

With DI, the container can provide the constructor dependencies when it creates the module;
without DI, pass the existing objects as above. The module must actually be created to
activate its commands, and disposed to disconnect them.

To choose independent groups, declare modules with explicit type lists:

```csharp
// In the host, using existing objects:
using var actions = new InventoryCommands(registry, new GiveItemHandler(inventory));
using var variables = new InventoryVariables(registry, inventory);

[CmdModule(typeof(GiveItemHandler))]
public sealed partial class InventoryCommands { }

[CmdModule(typeof(Inventory))]
public sealed partial class InventoryVariables { }
```

Construction belongs in host initialization code; module declarations are top-level classes. In explicit lists constructor dependencies
follow the declared order. `[CmdModule]`
with no types selects all local attributed owners. Modules are non-generic top-level
partial classes without a base class; their constructor and Dispose are generated.

Explicit lists may reference public owners from other assemblies when those assemblies
provide the generated Register overload. Automatic selection is local, not an assembly scan.
A module may not itself declare commands/variables or act as a command handler.

Without DI the host creates the instances and module as above. With DI the host registers
its services and module with its own container; the generated constructor exposes the exact
dependencies for constructor injection. Varcom does not register services, resolve them,
create owners or depend on lifecycle interfaces. The host decides when to activate/dispose
modules. There are no built-in application/level categories, and modules must not be
constructed over already-active registrations for the same commands.

For a debug-only command, wrap the entire method and its `[Cmd]` attribute in `#if DEBUG`
and `#endif`. The generator rejects `[Conditional]` methods with `VARCOM001` in all builds.
Otherwise the compiler could omit the method call while the command still reports success.

For `+`/`-` bindings declare explicit command names; no automatic pairing is introduced.

See the [complete sample](https://github.com/UnknownProgers/Varcom/blob/master/Samples/Sample/Program.cs) and
[execution/API rules](https://github.com/UnknownProgers/Varcom/blob/master/docs/stage-1-api.md).

A single submission can contain a command sequence:

```csharp
processor.Enqueue("give medkit 2; capacity 20");
```

Semicolons inside quotes are preserved. A syntax error rejects the whole sequence before
it enters the queue; existing queued work is untouched. Unknown commands and invalid arguments
are accepted, then reported independently during Update. Command construction is deferred
until Update, so constructor exceptions are execution failures. Commands produced by handlers
still wait for the next Update. Execution failures do not roll back prior game actions.

## Tokenization, enqueueing and insertion

Text calls are tokenized before entering the queue. No registration or parameter schema is
retained: both Enqueue and Insert look up the active registration and validate arguments when
executed. A `load; give medkit 2` sequence can therefore activate a level's module in load
before resolving give. Typed Enqueue stores struct data and also resolves its handler during
Update. Within a running invocation its resolved binding stays fixed, including a recheck
after command construction if a constructor disposes that binding.

Use CommandTokenizer in application code to read an immutable CommandInvocation at a time:

```csharp
var tokenizer = new CommandTokenizer(scriptText);
while (tokenizer.TryRead(out var command, out var result))
{
    if (result.IsSuccess) processor.Insert(command);
    else ReportError(result.Error); // Application-owned output.
}
```

TryRead returns false at end; true can carry a syntax failure, which the host reports before
continuing. It never consults the registry. CommandInvocation exposes Name, ArgumentCount
and GetArgument(index) as CmdString views. It owns immutable token storage and remains valid
after reading further, executing, or reusing the invocation on another processor. Tokenizer
construction and producing persistent invocation arrays allocate during preparation.

Insert(CommandInvocation) inserts one call. Insert(ReadOnlySpan<CommandInvocation>) inserts
a batch in input order; pass an array directly, including batches larger than 100. The span
is consumed synchronously and never retained. Enqueue has the same tokenized overloads,
creating an independent sequence at the tail. Default CommandInvocation is accepted into the queue and reports InvalidSyntax during
execution through the Update callback; subsequent calls continue. Empty batches are no-ops.

From a handler, Insert runs before the original sequence continues in the same Update. Multiple
Insert calls preserve call order. Nested exec handlers insert before the rest of their caller's
already-queued commands. Enqueue from handlers still waits for the next Update. A callback
exception preserves remaining work. There are no source-text continuations in the queue.

A host-defined exec loads text, tokenizes it and inserts calls using the loop above. Loading,
command naming, syntax-error reporting and read errors belong to the host. Its success means
calls were inserted; execution results arrive individually through the Update callback.

The convenience Insert(string) tokenizes the whole supplied text atomically before insertion;
it returns a syntax error without adding any prefix. Unlike the tokenizer loop, it cannot
accept the rest of a script containing malformed quotes. Both string overloads reject empty
input and use the same preparation component and grammar. Neither
checks command availability or argument values at acceptance.

CommandTokenizer defaults to physical newline separators as well as unquoted semicolons;
malformed quotes recover at the next line. Quoted semicolons and quote/backslash escaping
are preserved. Both string overloads use these default rules, including physical newline
separators. For newline-as-whitespace parsing use CommandTokenizer(separateLines: false)
and pass the resulting invocations to either method. Null text throws.

Each processor creates its own token array pool on first use of the string overloads.
Each call rents one array sized to the next power of two for its name and arguments.
Pending calls keep their arrays while waiting. Execution and syntax rejection clear and
return the arrays they finish using. Extracted CmdString values retain their source strings.

The pool retains cleared arrays for the lifetime of the processor. A new peak in simultaneous
rentals for any array size can allocate, even when the execution queue has enough capacity.
Public CommandTokenizer invocations own separate arrays and can be queued repeatedly
without allocations within queue capacity. Tokenization through that public API and
loading text can allocate.

## Limiting work per frame

`Update()` drains ready work without a limit. A script that repeatedly inserts
itself can keep that call running indefinitely. Use `UpdateLimited` in the game
loop to bound the number of commands attempted per frame.

```csharp
// Choose one update per processor per frame.
int executed = processor.UpdateLimited(maxCommands: 100);
// Alternatively, use a soft time budget or combine both limits.
// int executed = processor.UpdateLimited(timeBudget: TimeSpan.FromMilliseconds(6));
// int executed = processor.UpdateLimited(maxCommands: 100, timeBudget: TimeSpan.FromMilliseconds(6));
```

Each supplied limit must be positive. Each attempted call counts once, including failures and
commands inserted during execution. Skipping a waiting sequence costs no commands.
The method returns the number attempted. Use `GetQueueStats()` to check for remaining
work. The limit cannot interrupt a slow handler or callback and does not bound elapsed time.

Timed updates measure elapsed time from the start of the update with `Stopwatch` and
check the budget after each command and its completion callback. The first ready call
can always run. A single slow call can exceed the budget. With both limits the first
one reached ends the update. Waiting sequences still require scanning, even in a frame
with no ready calls. Untimed updates skip timer reads.

Use a count limit for reproducible replay. Time budgets depend on machine speed and load.
Budgets apply independently to each processor, even when they share a registry.

When the limit is reached, the unfinished sequence moves to the back of the queue.
This lets other sequences progress even when a script keeps inserting itself.
For example, with `Enqueue("a; b")` followed by `Enqueue("c")`, a limit of one
per frame produces `a`, `c`, `b`. Order within each sequence is preserved.
The application still needs to stop a cyclic script if it should no longer run.

## Sharing registrations across independent queues

Run the [three-queue sample](https://github.com/UnknownProgers/Varcom/blob/master/Samples/Sample/QueueSample.cs)
from the repository root.

```sh
dotnet run --project Samples/Sample/Sample.csproj -c Release -- --queues
```

The host registers handlers once and chooses which processor receives each command.
All three processors run sequentially on the game thread. The host updates gameplay
first so the jump on frame 2 runs while the gate script is suspended and decoration
work is still pending. On frame 3 the host signals readiness and the gate opens.

```csharp
// Create once, using the same registry.
var gameplay = new CommandProcessor(registry);
var scripts = new CommandProcessor(registry);
var background = new CommandProcessor(registry);

// Each frame, after collecting input:
gameplay.Update();
scripts.UpdateLimited(timeBudget: TimeSpan.FromMilliseconds(2));
background.UpdateLimited(maxCommands: 2, timeBudget: TimeSpan.FromMilliseconds(0.5));
```

These example limits apply separately. A slow handler can still delay the next frame.
Keep the unlimited gameplay queue small and reserve it for bounded, trusted actions.
The background queue shares the game thread and does not create worker threads.

The registry shares handler instances. It does not route calls or switch a handler's
processor reference. The sample registers `WaitCommands(scripts)`, so it submits
`wait_ready` and `wait_frames` only through `scripts`. The same rule applies to
handlers that capture a processor for `Insert` or `Suspend`.

## Waiting for frames or application readiness

Both `Update(callback)` and `UpdateLimited(maxCommands, callback)` advance one frame
per call. Varcom has no clock or tick input.
An application handler requests `processor.WaitFrames(count)` and returns its result:

```csharp
[Cmd("wait")]
public CommandResult Wait(int frames) => processor.WaitFrames(frames);
```

A frame means one call to this processor's Update, not necessarily a rendered frame.
WaitFrames(1) resumes on the next Update; WaitFrames(2) resumes on the second subsequent
Update. Zero does not pause; negative counts return InvalidArguments. Names such as wait
are ordinary application declarations, not built-ins.

Each Enqueue call creates an independent sequence: a string or tokenized span is one
sequence, while a single tokenized or typed call is a one-command sequence. Empty spans
create no work. A wait delays only the remaining commands in its sequence. Ready sequences
execute in submission order, skipping those still waiting. New submissions do not inherit
another sequence's delay; Enqueue from a handler still first becomes eligible on the next Update.

```csharp
processor.Enqueue("first; wait 100; second"); // Only second is delayed.
processor.Enqueue("hello");                   // Runs while the first sequence waits.
```

Insert during a handler or its completion callback extends the current sequence, before
its pending tail. Nested exec scripts therefore delay their caller's continuation as well:
`first; exec config; last` waits before last if config contains a wait. Multiple Insert calls
inside that handler belong to the same sequence and preserve call order. Outside Update,
each nonempty Insert call creates an independent sequence before pending work; consecutive
Insert calls preserve their submission order. To submit a prepared script as one sequence
outside a handler, use one string or span call, not separate single-call submissions.

WaitFrames and Suspend require a currently executing command or its completion callback;
outside execution they return ExecutionFailed because there is no current sequence.
A trailing wait has no continuation to delay and does not affect future submissions.

For a shared event such as level readiness, keep one token per waiting sequence.
This example uses one `WaitCommands` instance per level. The application calls
`SignalReady()` on the game thread once the level is ready.

```csharp
public sealed class WaitCommands(CommandProcessor processor)
{
    private readonly List<CommandSuspension> _pending = [];
    private bool _ready;

    [Cmd("wait_ready")]
    public CommandResult WaitReady()
    {
        if (_ready) return CommandResult.Ok();

        var result = processor.Suspend(out var token);
        if (result.IsSuccess) _pending.Add(token);
        return result;
    }

    public void SignalReady()
    {
        _ready = true;
        foreach (var token in _pending)
            processor.Resume(token);
        _pending.Clear();
    }
}
```

The pending list uses `System.Collections.Generic` and may allocate when it grows.
Each active continuation becomes eligible on the next Update. A trailing `wait_ready`
leaves a stale token that Resume safely ignores. Later calls to `wait_ready` on this
instance return immediately. Use separate token lists for independent events.

Each sequence may have one active wait. Conflicting Suspend or WaitFrames requests return
ExecutionFailed without replacing it. Different sequences can wait independently, including
separate external signals.
A failed Suspend outputs a default token. Default, foreign, stale and duplicate signals return
false; completing a sequence invalidates its token even when its storage is reused.
A saved token holds no reference to the processor or its queue. The host must keep the
processor alive while it expects to resume work.
Resume never executes inline or later in the same Update that delivered the signal.
Even Suspend followed by Resume inside the same handler defers its continuation until the
next Update. WaitFrames(0) is a no-op only when the current sequence has no active wait.

Call `processor.Cancel(token)` on the game thread to discard the remaining calls of
one externally suspended sequence. For example, cancel a pending script when its level
is abandoned. The first successful `Resume` or `Cancel` consumes the token. Both return
`false` for default, foreign or expired tokens. Frame waits have no cancellation token.

Cancellation skips the remaining handlers and their completion callbacks. Cancelling
from the current handler or its callback lets that call finish and discards the entire
continuation, including any later `Insert` from that call. Independent `Enqueue` submissions
keep their order. Discarding a continuation takes time proportional to its remaining
calls and releases their rented token arrays.

Use `processor.ClearPending()` on the game thread when all pending work belongs to
a level being unloaded. It discards queued typed, text and prepared calls, including
frame waits, suspended tails and work already signalled for the next update. Outstanding
tokens expire. Skipped calls produce no completion callbacks. Registrations and grown
buffer capacities remain available for reuse. Other processors are unaffected.

If a handler or callback calls `ClearPending()`, the current call finishes normally.
Only work pending at the moment of clearing is discarded. Subsequent `Insert` calls
can run in the current update and subsequent `Enqueue` calls wait until the next one.
Use `Cancel(token)` when independent sequences must survive.

### Inspecting pending work

Call `processor.GetQueueStats()` on the game thread to take a value snapshot,
for example for a debug overlay after `Update`. It visits each live sequence once
and allocates no managed memory. Reuse the snapshot when displaying several counters.

| Counter | Meaning |
|---|---|
| `PendingCommands` | All queued calls, including inserted calls and waiting continuations |
| `PendingSequences` | Sequences with at least one pending call |
| `SuspendedSequences` | Sequences awaiting an external signal |
| `DelayedSequences` | Sequences waiting for a future frame after `WaitFrames` or `Resume` |
| `WaitingSequences` | Sum of suspended and delayed sequences |

For example, after a script suspends with two calls left, it contributes two pending
commands and one suspended sequence. A successful `Resume` moves that sequence to
`DelayedSequences` until the next update. A trailing wait with no remaining calls
contributes nothing. Counts exclude the executing call and cancelled work, even inside
a completion callback. A new `Enqueue` during Update counts as pending immediately,
but the batch boundary alone does not count as a wait.

Results include the wait command itself, with no extra callbacks for waiting sequences.
Callback exceptions preserve remaining work and waits; elapsed frames still count on every
Update even if another sequence's callback throws. Scheduling is a side effect: a later
handler error does not undo an earlier wait request. Registrations are resolved only when
the continuation actually executes. Completed sequence storage and command nodes are reused;
new concurrency peaks may allocate, while warmed execution remains allocation-free.

The application watches conditions and transfers background notifications to its game thread.
Varcom stores no predicates, event subscriptions, Task or timers. Replays schedule calls in
the application independently. Both waiting modes allocate zero bytes after warmup.

## Declarations and available commands

The registry has two independent catalogs:

| Method          | What it returns                                                                              |
|-----------------|----------------------------------------------------------------------------------------------|
| `GetMetadata()` | Declarations explicitly loaded by `GenerateMetadata()`, including commands without handlers. |
| `GetEntries()`  | Commands and variables registered and available right now.                                   |

Both start empty. Metadata is optional: if you never call `GenerateMetadata()`, its catalog
stays empty and no storage or declaration entries are created for it. Creating modules does
not generate metadata. There is no constructor flag and no static metadata store.

The Varcom generator writes the `GenerateMetadata()` extension in your project from its
attributes. You only call it; you do not describe or register the declarations by hand.
For a project named MyGame, import `Varcom.Generated.Assembly_MyGame` (punctuation in assembly
names becomes underscores):

```csharp
using Varcom.Generated.Assembly_MyGame;

var registry = new CommandRegistry();
registry.GenerateMetadata(); // Optional. No handlers or variable owners need to exist yet.

foreach (var entry in registry.GetMetadata())
{
    var available = registry.IsAvailable(entry.Info.Name);
    Console.WriteLine($"{entry.Info.Name}: {entry.Info.Description}, available: {available}");
}
```

This creates names, descriptions and parameter information in this registry. Variables also
describe their type and whether they are read-only. It does not create game objects, call
getters, read variable values or make commands executable.

Later, creating a module connects existing game objects and fills the active catalog.
Disposing that module removes its active registrations, leaving the metadata unchanged.
Metadata can also be generated after modules have been created or disposed.

Repeated `GenerateMetadata()` calls skip declarations already present before creating their
entries. Metadata and active-entry snapshots are read-only and cached until their respective
catalog changes. Each registry owns its own metadata; generated code holds no static copies.
If you retain a returned snapshot, that snapshot keeps its entries alive like any other list.

`IsAvailable(name)` checks active names without regard to case. Distinct declarations with
the same name remain separate metadata entries; availability by name means that some
registration under that name is active, not necessarily a particular owner. Multiple handlers
for one command struct share one declaration.

Each generated method covers its assembly's attributed declarations, plus commands referenced
by its local handlers. It does not scan other assemblies. To include several assemblies, call
their generated methods explicitly; this also avoids ambiguous extensions when multiple generated
namespaces are imported:

```csharp
Varcom.Generated.Assembly_Gameplay.CommandMetadata.GenerateMetadata(registry);
Varcom.Generated.Assembly_DebugTools.CommandMetadata.GenerateMetadata(registry);
```

Declarations are deduplicated by their runtime Type and a generated numeric member index,
not their console name. Type identity already distinguishes assemblies; no string IDs are stored. Explicit module lists do not automatically
import external metadata.

The first generation and first snapshot read allocate during setup. Without generation,
`GetMetadata()` returns a shared empty list. Names and argument information needed to parse
and execute commands still exist in active bindings; normal registration and buffer growth
still allocate. Generated active registrations omit help descriptions. The warmed execution
paths remain allocation-free whether or not you generate metadata.

## Zero-allocation contract

The guarantee covers repeated `Enqueue`, text and prepared `Insert`, and `Update` on
the same processor, including frame waits and external suspension. Warm up by running
the intended workload through completion, including any delayed continuations. Use
prebuilt input strings, cached delegates and allocation-free handlers and callbacks.

| What can grow | What to exercise during warmup |
|---|---|
| Execution queue and sequence storage | Peak simultaneous calls and independent sequences, including suspended tails and nested insertions |
| External suspensions | Peak simultaneous outstanding suspension tokens, including trailing waits during callbacks |
| Typed queues | Each concrete command type and its largest pending batch |
| String preparation and token pool | Largest script, tokens per call and peak simultaneous rentals for each power-of-two array size |
| Parsed argument values | Largest number of explicitly supplied arguments in a single valid text or prepared call during `Update` |
| Decoding scratch space | Longest quoted name or argument that needs decoding for lookup or conversion |

`initialCapacity` (default 128) sizes the shared execution queue and text staging
buffers. Each concrete command type gets a separate queue on its first typed
`Enqueue<TCommand>`. These queues start with `initialTypedCapacity` slots (default 4)
and retain their grown capacity for the lifetime of the processor.

Keep the per-type capacity small when most types are used rarely. For frequent
bursts of a single type, set it to the expected batch size to avoid repeated growth
during warmup. To restore the previous sizing behavior, pass the same value twice.

```csharp
var processor = new CommandProcessor(registry, initialCapacity: 128, initialTypedCapacity: 128);
```

Both capacities accept zero and grow on demand. Sequence storage grows independently.
One script containing 128 calls uses one sequence, whereas 128 separate submissions
use 128 sequences.

Setup, first-use caches, buffer growth, creating input strings or public tokenizer
results, explicit string formatting and exceptions are outside the guarantee.
Warm up with test handlers if executing real commands would change game state.

The nonparallel allocation tests use `GC.GetAllocatedBytesForCurrentThread()` and
require an exact zero-byte difference across each measured loop. This measures
managed allocations on that thread, independently of retained pool memory and timing.

```sh
dotnet test Tests/Core.Tests/Core.Tests.csproj -c Release --filter Category=Allocations
DOTNET_PROCESSOR_COUNT=1 dotnet test Tests/Core.Tests/Core.Tests.csproj -c Release --filter Category=Allocations
```

The second command uses POSIX shell syntax to change the CPU count visible to .NET.

## Development

The repository uses .NET 8/C# 12. Core uses file-local `#nullable enable`; internal projects (generator implementation, tests, benchmarks
and sample) use project-wide nullable. Generated
files declare their own nullable context; consumers do not need to enable it in their projects. The generator targets netstandard2.0 and
Roslyn 4.8.
The included .slnx requires a newer IDE/SDK to open; with SDK 8 build the project paths below.

```sh
dotnet build Core/Core.csproj
dotnet test Tests/Core.Tests/Core.Tests.csproj -c Release
dotnet test Tests/Generator.Tests/Generator.Tests.csproj -c Release
dotnet run --project Samples/Sample/Sample.csproj
dotnet pack Core/Core.csproj -c Release -o artifacts
```

Both test projects use xUnit and are discovered by IDE test runners and `dotnet test`.
Core.Tests separates processor, text, registry, variable, lifetime and allocation behavior.
Generator.Tests compiles attributed sources and checks emitted code and diagnostics
using data-driven theories.

Performance benchmarks live in [Tests/Benchmarks](https://github.com/UnknownProgers/Varcom/blob/master/Tests/Benchmarks/README.md). Run the
console project in Release; its results are separate from xUnit correctness/allocation tests.

The initial timing report is in [performance-baseline](https://github.com/UnknownProgers/Varcom/blob/master/docs/performance-baseline.md),
including the requested 128-byte payload comparison and original CSV measurements.

The [argument-validation follow-up](https://github.com/UnknownProgers/Varcom/blob/master/docs/performance-arguments.md) records the first
measured optimization, preserving zero allocations and existing execution semantics.
