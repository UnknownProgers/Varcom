# Changelog

## 0.7.1-alpha.1 — 2026-12-18

### Compatibility

- The generator now reports `VARCOM001` for parameter names that differ only
  by case and for duplicate command or variable names within a module.
  Independent modules can still reuse names.
- Ordinary enums now reject comma-separated names in text input. Use a single
  declared name or numeric value. `[Flags]` enums accept combinations of declared
  values by name or number. Zero must be explicitly declared.

### Fixes

- Changing `ValueType` on a copy of a `CommandParameter` now selects the correct
  parser for explicit arguments and default values.
- `RegistrationGroup` attempts every cleanup during disposal and rollback.
  A single exception propagates unchanged. Multiple failures produce an
  `AggregateException` with the original registration error first, if present.

### Documentation and verification

- Document and test that `WaitFrames` after an immediate `Resume` counts from
  the current frame. The continuation runs no earlier than the next update.
- Verify benchmark scenarios in CI before packaging.

## 0.7.0-alpha.1 — 2026-12-18

### Queue control

- Limit each update by command count, elapsed time or both with `UpdateLimited`.
  It returns the number of attempted calls. Time limits are checked after each
  command and callback, so a slow command can exceed the budget.
- Give other sequences a turn when a budget runs out. The unfinished sequence
  moves behind pending work. Existing `Update()` calls remain unlimited.
- Use `Cancel(token)` to discard one suspended continuation or `ClearPending()`
  to discard all queued commands and waits on a processor.
- Inspect pending commands, sequences and waits with `GetQueueStats()`.
- Keep suspension tokens without retaining the processor that issued them.

### Compatibility

- Varcom now requires .NET 10. Update your project to `net10.0` or later.

- Read `CommandArguments` inside the registered method delegate or factory.
  After it returns or throws, `Count` and `Get<T>()` throw `InvalidOperationException`
  on every copy. Keep the extracted values if you need them later.
- The generator now reports `VARCOM001` for conditional command methods and
  async partial implementations. Use synchronous, unconditional command methods.

### Performance

- Set `initialTypedCapacity` independently of the shared queue capacity.
  Per-type queues now start with four slots. Pass the same value for both
  capacities to retain the previous sizing behavior.
- Parse text arguments once per invocation and reuse token buffers per processor.
- Reduce repeated work in module and metadata generation. Cache registrations,
  metadata and modules independently across incremental builds.

### Examples and verification

- Demonstrate separate input and background queues sharing one registry.
  The readiness example now tracks each suspended sequence independently.
- Verify cross-assembly registration and run the packaged README quick start
  in an isolated .NET 10 project before publishing.

## 0.6.2-alpha.1 — 2026-11-28

- Emit each generated module constructor parameter on its own line.
- Remove generated null guards from module constructors, owner registrations and metadata entry points.

## 0.6.1-alpha.1 — 2026-11-28

- Distinguish caught execution and variable-read exceptions with `ExceptionThrown`.
- Preserve the original exception and its stack trace in `CommandError.Exception`.
- Add `CommandResult.FromException`; keep ordinary failures as `ExecutionFailed`.
- Keep registration errors and completion callback exceptions propagating to the host.

## 0.6.0-alpha.1 — 2026-11-27

- Scope frame and external waits to independently submitted command sequences.
- Keep other sequences runnable while one waits; process ready sequences in submission order.
- Make handler Insert calls extend their caller, including nested exec continuations.
- Bind external signals to individual sequence generations and defer resumption to the next Update.
- Reuse sequence storage and command nodes without warmed execution allocations.
- Cover independent waits, nested exec, ten concurrent sequences and a six-sequence timeline.

Breaking behavior: each Enqueue call creates one sequence. Outside execution, each Insert call
creates an independent sequence before pending work. WaitFrames and Suspend now require an
executing command or completion callback; they no longer pause the entire processor.

## 0.5.0-alpha.1 — 2026-11-27

- Add WaitFrames during or between updates, counting calls to the single Update(callback) method.
- Add Suspend/Resume with processor-specific generation tokens for application-controlled readiness.
- Ignore stale, duplicate, default and foreign signals; resume only on a subsequent Update.
- Allow one active wait; conflicting frame/signal requests fail without replacing it.
- Preserve pending calls, insertion order, late binding and callbacks across both waiting modes.
- Add frame and readiness commands to the sample, exec/wait regressions and warmed allocation checks.

The processor has no tick/time input, built-in wait command, predicates or event subscriptions.

## 0.4.0-alpha.1 — 2026-11-27

- Add public CommandTokenizer and immutable CommandInvocation for registry-independent text preparation.
- Add single-call and ReadOnlySpan batch insertion and enqueueing, preserving call order.
- Use one execution queue; inserted commands run before the remainder in the current Update.
- Resolve text registrations and typed handlers at execution, allowing level loading and replacement before pending calls run.
- Delegate string preparation and pooled token ownership to a separate component; preserve warmed zero-allocation paths.
- Report empty tokenized calls as InvalidSyntax during execution and continue with subsequent calls.

Breaking behavior: command lookup and argument errors are now execution results rather than enqueue failures.
Pending calls use the current registration, including replacements. Both string overloads treat physical
newlines as separators and reject empty input. Syntax errors still reject a whole string submission atomically.
The application supplies exec loading and syntax-error reporting; wait remains deferred.

## 0.3.0-alpha.1 — 2026-11-26

- Store optional declaration metadata and active registrations in independent registry catalogs.
- Include commands without handlers and expose metadata before game objects exist.
- Generate an explicit GenerateMetadata extension; add GetMetadata and IsAvailable(name).
- Allocate declaration metadata only on request, without flags or static storage; deduplicate repeated calls.

## 0.2.0-alpha.1 — 2026-11-26

- Require an explicit CmdModule declaration and generate its typed constructor dependencies.
- Add CmdModule declarations for explicitly selected registration groups.
- Atomically register groups and dispose only their registration handles, without owning services.
- Support explicit referenced owners with existing generated registration; validate module declarations.

## 0.1.0-alpha.3 — 2026-11-26

- Validate arguments during the first lexical pass, removing redundant scanning.
- Preserve diagnostic priority, atomic rejection and warmed zero-allocation behavior.
- Add six regression cases for competing syntax, count, value and read-only errors.
- Add a separate BenchmarkDotNet project with 31 scenarios, including 128-byte payloads.
- Record baseline, repeated-process validation and complete before/after CSV results.
- Correct the analyzer release-table header present in the previous commit; no RS2007 suppression is needed.

No public API changes. Numeric conversion during execution remains; further performance
work is deferred until application profiling demonstrates a need.

## 0.1.0-alpha.2 — 2026-11-26

- Zero-allocation warmed text commands and expected parse failures within buffer capacity.
- CmdString arguments/variables replace string; CommandValue results replace object.
- CommandError is a struct; success uses CommandErrorCode.None.
- Configurable initial processor capacity, default 128; cached metadata snapshots.
- Text command construction now happens during Update, not Enqueue.
- Corrected analyzer release tracking table; builds no longer need RS2007 suppression.

Breaking API changes: use CmdString for textual parameters/variables; read results via
CommandValue.Get<T>() or TryFormat. Error is a value type; check IsSuccess/Error.Code.
Text command constructor exceptions are reported during Update.

exec and wait remain deferred. Automatic aggregate registration modules are not implemented.

## 0.1.0-alpha.1 — 2026-11-25

Initial implementation of the engine-independent Varcom runtime and source generator.

- Attribute-based struct commands, typed handlers, method commands and console variables.
- FIFO processing, next-update child commands and disposable scope registrations.
- Internal quote-aware command sequences with atomic rejection before enqueue.
- Source-generated registration overloads and compile-time diagnostics.
- xUnit behavior, lifetime, allocation and generator checks.

Known limits: string parsing and result-value boxing can allocate; automatic aggregate
constructor-injected binding modules are not implemented yet. The generator currently
emits registration overloads for individual handler/owner instances.
