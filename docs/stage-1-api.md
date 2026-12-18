# Varcom API and execution rules

This guide describes the runtime and generated bindings in this checkout.
See the [sample](../Samples/Sample/Program.cs) for a single processor and the
[queue example](../Samples/Sample/QueueSample.cs) for independent processors sharing a registry.

## Ownership is not invocation context

The owner is the existing object whose method/property is exposed. `registry.Register(owner)`
generates delegates to that exact instance. Its state and dependencies remain its own.
An explicit handler is also an existing instance, accepting only a typed command and
returning CommandResult. If it needs output, a logger, permissions or game services,
the application passes them through its constructor. No service locator is introduced.

## Contracts

Public contracts live in `Core/Contracts`, one top-level type per file, under
`Varcom.Contracts`. Attributes remain in `Varcom`. Internal definitions, parsing and storage
use `Varcom.Bindings`, `Varcom.Parsing` and `Varcom.Processing`.

- ICommand: marker for typed data; no priority or execution method.
- ICommandHandler<T>.Handle(in T): returns success with an optional result value or failure.
- Cmd/Var/CmdHandler: declarations consumed at build time, not a reflection scan.
- CommandRegistry: concrete runtime registry, direct registration and read-only discovery.
- `CommandProcessor` executes independently waiting sequences on the host thread.
- `CommandSuspension` identifies an external wait on one processor.
- `CommandQueueStats` describes pending calls and sequences at the time of inspection.
- CommandInfo/CommandParameter: description and explicit positional parameter metadata.
- VariableInfo: value type and read-only state independent of invocation.
- `CommandEntry` describes an active registration in `GetEntries()` or an explicitly
  loaded declaration in `GetMetadata()`. Disposal only affects the active catalog.

- CommandResult: a readonly record struct with IsSuccess, Error and Value; no inheritance.
  Ok() and Fail create value results without a heap allocation for an existing message.
  Error.Code is None for success; Error is no longer a nullable reference.
  Enqueue success means queued; execution success means the handler finished successfully.
  ReadVariable returns the same result with the raw value. Read-only/type metadata is
  already available in VariableInfo; it is not duplicated in the result.
- CommandError: readonly value type with machine-readable code, message and optional argument name.
- CmdString: immutable view of decoded command text backed by the original input.
- CommandValue: supported scalar, enum or text value stored without boxing.
- `CommandArguments` exposes validated arguments during a synchronous method or factory.
  After the delegate returns or throws, `Count` and `Get<T>()` throw `InvalidOperationException`.
  Values read during the call remain usable, including `CmdString` views.
- IDisposable registration handles: idempotently remove their own bindings, not services.
- RegistrationGroup: atomically connects multiple members of an owner, rolling back on failure.

## Generated registration

Generated extensions live in `Varcom.Generated.Assembly_<sanitized assembly name>`.
`registry.Register(handler)` adds the handler's command metadata, factory and typed binding.
`registry.Register(owner)` connects all directly declared attributed methods and variables
on that instance. One class may contain both Cmd and Var, and may also be a handler.

Owners are public non-static non-generic top-level classes. Commands are public top-level
non-generic structs (including record structs) implementing ICommand, with one unambiguous
public constructor. Methods are public synchronous non-generic methods returning void or
CommandResult; void methods are adapted to success. Static methods on an instance owner
are supported. Static owner classes, conditional methods, private members, async methods,
ref/out/in method arguments, params, generics, inheritance discovery and custom parsers
are not included. Unsupported declarations produce VARCOM001 where analyzed.

No Global/Level enum exists. The host registers ready-made handler/owner instances at the
appropriate time and disposes handles at scope end. There is no need for separate assemblies
for global and level commands. Duplicate active names or command types throw ArgumentException.
Same-name conflicts between owners are checked on registration, not globally at compile time.

## Metadata catalog

CommandRegistry owns two independent catalogs: GetMetadata returns explicitly loaded
command/variable declarations, while GetEntries returns active registrations. Both start
empty. Metadata storage is allocated lazily on the first AddMetadata; registry construction
and module registration never populate it. No flag or static metadata store exists.

The generator emits a GenerateMetadata(this CommandRegistry) extension in the assembly's
generated namespace. Calling it creates metadata without owners or handlers. It includes
local command structs (including those without handlers), command methods, variables and
referenced command structs used by local handlers. Referenced module owners do not import
their assembly's metadata; invoke each assembly's generated extension explicitly.

Generated registration code checks ContainsMetadata before constructing an entry. Identity
uses the runtime Type plus a generated numeric member index (zero for command structs), preserving overloads
and distinct declarations with the same console name, without storing string IDs. It deduplicates shared command
structs. ContainsMetadata/AddMetadata are generated-code support APIs hidden from IntelliSense.
Metadata and parameter collections are immutable snapshots, owned by the registry/caller,
not static state. Repeated generation skips existing entries and preserves cached snapshots.

IsAvailable(string) checks active registration by case-insensitive name. Generating metadata
does not activate commands; creating/disposing modules does not change metadata. Active-entry
snapshots and metadata snapshots are invalidated independently. Reading variable values still
requires active registration. Execution schemas remain necessary for parsing; generated
active registrations omit descriptions, which belong to the optional declaration catalog.

## Registration modules

A compilation containing valid attributed owners must declare at least one [CmdModule]
partial class; otherwise the generator reports VARCOM001. No implicit module is generated.
Compilations without owners do not need a module.

[CmdModule(typeof(OwnerA), typeof(HandlerB))] on an empty partial class emits its typed
constructor and IDisposable implementation. Explicit lists preserve their declared order;
an empty list selects all local owners in fully qualified name order. The constructor
accepts the registry and ready-made instances, atomically registers them and never creates services.
Groups carry no lifetime enum: the application chooses their composition and activation.

Dispose is idempotent and removes registrations in reverse order. It never disposes owners.
Constructor failure rolls back previously registered members and owners. Queued calls retain
names/types resolved at execution, so a replacement module receives pending calls.
The generated module stores only its disposable registration group and clears it on Dispose.

Modules are concrete non-generic top-level partial classes without custom instance
constructors, base classes, command declarations or disposal members. Incorrect declarations,
duplicate member types and unavailable registrations produce VARCOM001. Automatic selection
is confined to the current compilation. Explicit external owner types are supported through
their assembly's public generated Register overload, with no runtime reflection.

Module construction/disposal allocates during initialization as registration already does;
it does not add work or allocations to Enqueue/Update. DI adapters and lifecycle activation
remain application responsibilities. No processor interface, module interface, resolver
callback, engine dependency or container dependency is introduced.

## Text boundary

Both string overloads accept invocations separated by physical newlines and semicolons outside quotes.
Tokenization and statement boundaries are handled internally in a single scan. There is
also a public CommandTokenizer for applications that load scripts and insert calls individually.

Both string overloads tokenize the complete submission before queueing it. A syntax error
rejects the entire submission and leaves previously queued calls intact. Name lookup,
argument validation and command construction happen during execution. An execution
failure affects that call alone. Earlier side effects remain in place.

Empty segments between separators are ignored; input containing no commands is rejected.
Whitespace separates arguments; quoted empty strings are preserved. Within quotes,
backslash escapes quote/backslash; other backslashes remain literal. Newlines are
command separators for both string overloads. Comments/files are host concerns.

Names use ASCII letters, digits, underscore or dot, begin with a letter, and may have a
leading +/-. Lookup is ordinal case-insensitive. No automatic +/- generation is performed.

Supported argument/variable values: CmdString, bool, int, float, double, enum. Boolean input is true/false (case-insensitive) or 1/0;
non-finite floats and
undefined enum values are rejected.
Numeric parsing/formatting use invariant culture. Missing required, malformed and extra
arguments fail the individual invocation during execution. Defaults apply only to explicitly optional parameters.
Command construction does not happen while accepting text. Recheck binding activity after
construction so a constructor cannot redirect its command to a replacement registration.
Typed submissions skip parsing, so domain checks belong to handlers and setters.

## Execution and lifetime

The host calls each processor on one thread. Each nonempty `Enqueue` creates an
independent sequence. One script or span creates one sequence, even if it contains
many calls. `Update()` visits ready sequences in queue order and skips waiting ones.

- `Enqueue` from a handler or completion callback first becomes eligible on the next update.
- `Insert` from either extends the current sequence ahead of its remaining calls. Those
  insertions can execute in the same update. Multiple inserts preserve submission order.
- Outside an update, each nonempty `Insert` creates a sequence ahead of pending work.
  Consecutive inserts preserve their order.

Each attempted invocation produces one result. The optional completion callback receives
results in execution order. If the callback throws, the exception propagates, the update
ends and pending work remains queued. Calling either update method recursively on the
same processor throws `InvalidOperationException`. If this escapes a handler, the processor
reports it as an execution exception.

Variable reads via text are queued and observe preceding writes. Both queued and immediate reads return
a typed CommandValue. Use Get<T> for data or TryFormat for invariant text in caller-owned
space; ToString explicitly materializes a string. ReadVariable is immediate and does not
construct a command.

Queued text and typed calls resolve current registrations at execution by name and type.
Disposal removes availability; a replacement handler receives pending calls. Released bindings clear their owner delegates; externally
supplied payloads must avoid retaining game owners if that is unwanted. Varcom does not roll
back game side effects if an invocation throws. Services and their disposal belong to the host.

| Outcome | Result |
|---|---|
| A handler returns `CommandResult.Fail(message)` | `ExecutionFailed` |
| A handler returns a failure with an explicit code | The supplied code |
| The processor catches an exception during execution, or `ReadVariable` catches a getter exception | `ExceptionThrown` with the original exception in `Error.Exception` |
| A completion callback throws | The exception reaches the host |

`default(CommandResult)` is an empty success. The host can display a returned value or
record the error. The processor keeps no result history.

## Verification

Runtime checks cover deferred execution, strict arguments/defaults, FIFO batches, continued
processing after failure, disposal/replacement, variable reads/writes/read-only protection,
atomic registration rollback, business failures, reentrancy, metadata snapshots and escaping.
Generator xUnit theories compile actual attributed sources and verify diagnostics for invalid forms.
A separate executable sample exercises generated bindings, not hand-written equivalents.

The [benchmark guide](../Tests/Benchmarks/README.md) covers setup validation,
allocation measurements and timing runs.

## Allocation scope

Queued entries are structs inside an array-backed linked queue, not individual heap objects. Successful Enqueue
and handler results are structs. Empty Update and result dispatch do not allocate arrays
or wrappers. Each processor lazily owns a Queue<T> per concrete typed command. Global
pending entries reference that queue without boxing the command. The shared registry holds
handlers but never owns payload queues, so processors remain independent.

Release checks on x64 .NET 8 measure zero allocated bytes for warmed typed and text calls,
including escaped text, enums, numeric results, variable reads/writes, expected parse errors,
metadata reads and a cached result callback formatting into Span<char>. Handlers, callbacks
and callers remain responsible for their own allocations.

The processor uses `initialCapacity` (default 128) for shared execution and text staging.
The three-argument constructor also accepts `initialTypedCapacity` for each concrete
command type. The original constructor uses four slots per type. Both capacities must
be nonnegative. First use of a typed queue, runtime cache initialization, registration and capacity
growth allocate. Numeric/name decoding uses processor-owned scratch space, initially 128
characters, growing for larger decoded tokens. Text values never refer to this scratch space.

CmdString retains the immutable submitted string and token boundaries. Enumeration,
Equals and TryCopyTo decode without allocating. ToString is explicit materialization.
A retained view keeps its entire original string alive, not just the argument range.
Normal string parameters/variables are rejected by the generator: use CmdString.

CommandValue stores scalars, enums and text without object boxing. CommandError is a struct;
expected diagnostics use static or registration-time strings. Messages identify the invalid
parameter and expected type without interpolating the received value on each rejection.
Dynamic user messages and exceptions can allocate. Varcom stores no result histories.

A typed call with no current registration still dequeues its data and reports Unavailable; this keeps the
remaining payloads aligned after re-registration. Typed queues contain no handler references;
registration disposal clears handler/delegate references in the binding.

## Tokenized invocations and execution

CommandTokenizer exposes independent lexical parsing without a registry. TryRead returns
immutable CommandInvocation values with CmdString name/argument tokens, or a syntax error
with recovery at the next physical line. Optional separateLines: false preserves the original
newline-as-whitespace grammar. It allocates persistent token arrays for public invocations.

String overloads delegate to CommandTextPreparer, which owns reusable tokenization/staging
storage and a lazy, processor-local pool of token arrays. Arrays are grouped by power-of-two
capacity and retained up to the peak concurrent demand for each size. PreparedTextCommands is a synchronous
lease that returns only rentals not transferred to the queue. Accepted calls return their
arrays cleared after execution, cancellation or queue clearing. The processor has no scanner, token staging or rental logic. Syntax failure rejects the
whole submission and releases staged tokens. Unknown names and invalid argument values are
accepted, then fail individually during Update. The processor parses arguments into
a reusable value buffer during validation. `CommandArguments.Get<T>()` reads a parsed
value or a registered default. Used slots are cleared even on failure.

Insert and Enqueue both accept one CommandInvocation or ReadOnlySpan<CommandInvocation>.
The span is consumed synchronously; immutable calls can be reused. Default calls are queued
and report InvalidSyntax during execution, without stopping subsequent calls. Insert(string) remains an atomic-syntax
convenience overload. Both string overloads use physical newline separators and reject empty text.
For recoverable script syntax errors, hosts use CommandTokenizer and insert valid calls
one by one, reporting syntax failures themselves. Varcom has no special exec name or loader.

One execution queue holds text tokens or references to processor-owned typed payload queues.
Neither alternative retains a registration. Execution resolves text by name and typed data by
command type, validates text arguments against that current binding, then executes it. A
replacement receives pending calls; a constructor that disposes the already-resolved binding
still cannot redirect its in-flight invocation to another handler.

## Update budgets

One call to `Update` or `UpdateLimited` advances the processor by one frame, including
an update with only waiting sequences. Choose one mode per processor per game tick.

| Call | Limit |
|---|---|
| `processor.Update()` | Drain ready work. A self-inserting script can keep the update running indefinitely. |
| `processor.UpdateLimited(100)` | Attempt up to 100 calls. |
| `processor.UpdateLimited(TimeSpan.FromMilliseconds(2))` | Check elapsed time after each command and its callback. |
| `processor.UpdateLimited(100, TimeSpan.FromMilliseconds(2))` | Stop at the first limit reached. |

Each supplied limit must be positive. `UpdateLimited` returns the number of attempted
calls, including failures. Skipped sequences consume no calls. The time limit is soft.
The first ready call can always run, and a slow handler or callback may exceed the budget.

At the limit, an unfinished sequence moves behind other pending work. For example,
after `Enqueue("a; b")` and `Enqueue("c")`, three calls to `UpdateLimited(1)` execute
`a`, `c`, then `b`. This lets independent work progress while preserving order within
each sequence. Processors sharing a registry have separate queues, frames and budgets.
Handlers that capture a processor for waiting or insertion must run on that processor.

## Test organization

Core.Tests and Generator.Tests are xUnit projects, run using dotnet test or an IDE test
runner. Each Core behavior group has its own test class; invalid input cases are theories.
Assertions report expected values, sequences and exception types. Allocation checks are
isolated in a collection with DisableParallelization and perform assertions after measurement.
The sample remains an executable consumer; it is not a replacement for unit tests.

## Frame waiting and external suspension

A handler or its completion callback can delay the remainder of its own sequence.
Other sequences continue independently. For example, given `wait_frames` and `give` handlers
where `wait_frames` calls `WaitFrames`, the following script delays only the first gift.

```csharp
processor.Enqueue("wait_frames 2; give medkit 1");
processor.Enqueue("give shield 1");
processor.Update(); // Requests the wait and gives the shield.
processor.Update(); // One frame has elapsed.
processor.Update(); // The medkit becomes eligible.
```

`WaitFrames(n)` counts subsequent processor updates. Zero leaves an unwaiting sequence
unchanged. Negative values return `InvalidArguments`. Without a current sequence,
a nonnegative wait or `Suspend(out token)` returns `ExecutionFailed`. A sequence already
waiting for a frame or external signal rejects another wait, including zero. A failed
suspension returns a default token. A wait with no remaining calls expires when the
current call and callback finish.

Keep one token per suspended continuation. The host delivers signals on the game thread.
Tokens hold numeric identifiers and do not keep a processor alive.

- `Resume(token)` makes the continuation eligible on the next update, even if called
  immediately after `Suspend` inside the same handler.
- `Cancel(token)` discards only that continuation. If the current sequence cancels
  itself, its handler and callback finish before the processor discards the remaining
  work, including later inserts from that call.
- The first successful operation consumes the token. Both methods return `false` for
  default, foreign, expired or previously consumed tokens.

## Clearing and inspecting work

`ClearPending()` discards all pending calls and waits on one processor, including resumed
work awaiting the next frame. It invalidates outstanding tokens and retains registrations
and buffer capacities. The executing call finishes. Work submitted after the clear
follows normal insertion and enqueue rules. Skipped calls receive no completion callback.

`GetQueueStats()` visits each live sequence once and returns a value snapshot without
managed allocations. `PendingCommands` excludes the executing call and cancelled work.
`PendingSequences` counts sequences with work left. `WaitingSequences` adds
`SuspendedSequences` (external signals) and `DelayedSequences` (frame delays and
successful resumes awaiting the next frame). New submissions deferred solely by the
batch boundary count as pending without counting as waiting.
