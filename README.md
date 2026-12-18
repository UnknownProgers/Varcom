<p align="center">
  <img src="https://raw.githubusercontent.com/UnknownProgers/Varcom/master/assets/icon.png" alt="Varcom logo" width="120"/>
</p>

<h1 align="center">Varcom</h1>

<p align="center">
  Engine-independent commands and console variables for games on .NET 10.
</p>

<p align="center">
  <a href="https://github.com/UnknownProgers/Varcom/releases">
    <img src="https://img.shields.io/github/v/release/UnknownProgers/Varcom?include_prereleases&amp;label=release" alt="GitHub Releases"/>
  </a>
  <a href="https://www.nuget.org/packages/Varcom/">
    <img src="https://img.shields.io/nuget/vpre/Varcom?label=NuGet" alt="Varcom on NuGet"/>
  </a>
</p>

Send command structs from game code or type the same commands in a console.
Varcom generates the registration code for commands, handlers and variables.
You decide when queued commands run by calling `Update()` on the game thread.

[API guide](https://github.com/UnknownProgers/Varcom/blob/master/docs/api.md) ·
[Samples](https://github.com/UnknownProgers/Varcom/tree/master/Samples/Sample) ·
[Zero-allocation contract](https://github.com/UnknownProgers/Varcom/blob/master/docs/allocations.md) ·
[Benchmarks](https://github.com/UnknownProgers/Varcom/blob/master/Tests/Benchmarks/README.md) ·
[License](https://github.com/UnknownProgers/Varcom/blob/master/LICENSE)

## Features

- [Typed commands and console methods](#commands) with source-generated registration
- [Console variables](#variables) with read-only and writable properties
- [Independent queues](#queue-commands) with [command and time limits](#frame-budgets)
- [Frame delays, external signals and cancellation](#wait-resume-and-cancel)
- [Zero managed allocations after warmup](#performance) for supported workloads

## Quick start

Create a console project and install the latest preview from [NuGet](https://www.nuget.org/packages/Varcom/).

```sh
dotnet new console -n MoveGame -f net10.0
cd MoveGame
dotnet add package Varcom --prerelease
```

Replace `Program.cs` with this example and run `dotnet run`.

```csharp
using System;
using Varcom;
using Varcom.Contracts;

var registry = new CommandRegistry();
var player = new Player();
using var commands = new GameCommands(registry, player);
var processor = new CommandProcessor(registry);

processor.Enqueue("speed 12; move 3"); // Console input
processor.Enqueue(new Move(2));        // Game code
processor.Update();
Console.WriteLine(player.Position); // 60

[CmdModule]
public sealed partial class GameCommands { }

[Cmd("move")]
public readonly record struct Move(int Steps) : ICommand;

[CmdHandler(typeof(Move))]
public sealed class Player : ICommandHandler<Move>
{
    [Var("speed")]
    public int Speed { get; set; } = 1;

    public int Position { get; private set; }

    public CommandResult Handle(in Move command)
    {
        Position += command.Steps * Speed;
        return CommandResult.Ok();
    }
}
```

Both moves reach the same handler. At speed 12, five steps add 60 to the position.
Disposing `GameCommands` unregisters the player's commands and variables.

## Commands

Each example below starts from the quick start. Put game code before `[CmdModule]`
and add any new members inside `Player`.

### Typed commands

Use a struct when game code and the console share an action. Both calls below
pass two steps to `Player.Handle`. Only the text form needs parsing.

```csharp
processor.Enqueue(new Move(2));
processor.Enqueue("move 2");
processor.Update();
```

### Method commands

For a console shortcut, add a public method to `Player`. The existing module
registers it automatically.

```csharp
[Cmd("teleport")]
public void Teleport(int position) => Position = position;
```

Run `teleport 100` to set the position directly. Return `CommandResult` instead
of `void` when the method needs to report a failure or return a value.

## Variables

The quick start exposes `Speed` for reading and writing. Add a getter-only
property to let the console inspect the player's position.

```csharp
[Var("position")]
public int CurrentPosition => Position;
```

A name alone reads a variable. Supply a value to change it.
Use `ReadVariable` for an immediate read from game code.

```csharp
processor.Enqueue("speed 5; move 2; position");
processor.Update();

var position = registry.ReadVariable("position");
if (position.IsSuccess)
    Console.WriteLine(position.Value.Get<int>()); // 70
```

## Supported types

| Argument or variable | Console input |
| --- | --- |
| `int`, `float`, `double` | `42`, `0.5`, `-1.25` using invariant culture |
| `bool` | `true`, `false`, `1`, `0` |
| Enum | One declared name or value, such as `Hard` or `3` |
| `[Flags]` enum | A combination of declared values, such as `Read,Write` or `3` |
| `CmdString` | `medkit` or `"red key"` |

Use `CmdString` for text parameters. It holds a view into the original input.
Calling `ToString()` materializes the decoded text and may allocate.

## Queue commands

Each submission starts an independent sequence. Calls within a sequence run in order.

| API | Use it to |
| --- | --- |
| `Enqueue(new Move(2))` | Send a struct directly, without parsing text. |
| `Enqueue("speed 12; move 3")` | Run a console script. Separate calls with semicolons or newlines. |
| `CommandTokenizer.TryRead` | Parse text once and reuse a `CommandInvocation` or a span of invocations with `Enqueue` or `Insert`. |
| `Insert("move 1")` | Run next in the current sequence, or ahead of pending work outside an update. |

Inside a handler or completion callback, `Enqueue` schedules work for the next update.
`Insert` can run in the current update. It accepts text and prepared calls only.

## Frame budgets

Choose one call per processor per frame. Each call advances that processor's frame counter.

| Call | When it stops |
| --- | --- |
| `processor.Update()` | All ready work for this frame is done. |
| `processor.UpdateLimited(100)` | 100 commands have been attempted. |
| `processor.UpdateLimited(TimeSpan.FromMilliseconds(6))` | 6 ms have elapsed. |
| `processor.UpdateLimited(100, TimeSpan.FromMilliseconds(6))` | Either limit is reached. |

`UpdateLimited` accepts the same optional callback and returns the number of attempts,
including failures. Limits must be positive. Time is checked after each command and
its callback, so one slow command can exceed the budget.

To keep input responsive, create [separate queues](https://github.com/UnknownProgers/Varcom/blob/master/Samples/Sample/QueueSample.cs)
once with the same registry. In the game loop, process input first.

```csharp
// Create once.
var input = new CommandProcessor(registry);
var background = new CommandProcessor(registry);

// Run each frame.
input.Update();
background.UpdateLimited(TimeSpan.FromMilliseconds(6));
```

## Wait, resume and cancel

Call `WaitFrames(n)` or `Suspend(out token)` inside a handler or completion callback.
Only the remaining commands in that sequence wait. Other sequences keep running.

```csharp
// This processor has just one pending sequence.
CommandSuspension token = default;
processor.Enqueue("move 1; move 10");
processor.Update(result =>
{
    if (result.IsSuccess) processor.Suspend(out token);
});

// The player declines the second move.
processor.Cancel(token); // Drops move 10. The first move is already complete.
processor.Update();
Console.WriteLine(player.Position); // 72 after the quick start
```

| API | Effect |
| --- | --- |
| `WaitFrames(2)` | Continue on the second subsequent update. |
| `Suspend(out token)` | Wait for an external signal. Keep one token per suspended sequence. |
| `Resume(token)` | Make the rest of the sequence eligible on the next update. |
| `Cancel(token)` | Discard the rest of that sequence. |
| `ClearPending()` | Drop all pending work and waits on this processor. The current call finishes. |
| `GetQueueStats()` | Count pending commands, sequences and waits. |

The first successful `Resume` or `Cancel` consumes the token. Both return `false`
for expired tokens or tokens from another processor.

## Registration and discovery

| API | Purpose |
| --- | --- |
| `[CmdModule]` | Generate a disposable registration class. |
| `[Cmd]`, `[CmdHandler]` | Declare a command struct and its handler, or put `[Cmd]` directly on a method. |
| `[Var]`, `ReadVariable(name)` | Expose a variable and read its current value. Use `CmdString` for text values. |
| `Register<TCommand>`, `RegisterMethod`, `RegisterVariable<T>` | Register manually. Dispose the returned handle to unregister. |
| `IsAvailable(name)`, `GetEntries()` | Check a name or list active registrations. |
| `GenerateMetadata()`, `GetMetadata()` | Load and inspect declarations before creating game objects. |
| `ContainsMetadata`, `AddMetadata` | Check or add individual declarations. |

## Error handling

A syntax error rejects the entire text submission. Unknown names and invalid
arguments fail during execution. Later commands can still run.

```csharp
var queued = processor.Enqueue("move invalid; move 1");
if (!queued.IsSuccess)
    Console.WriteLine(queued.Error.Message);

processor.Update(result =>
{
    if (!result.IsSuccess)
        Console.WriteLine($"{result.Error.Code} - {result.Error.Message}");
});
```

Here the first move fails and the second succeeds. Use `Error.Code` for branching
and `Error.Message` for display. Read a successful value with `Value.Get<T>()`
when you know its type.

## Performance

Repeated typed, text and prepared calls can run with zero managed allocations
on the game thread. Warm up each command type and peak queue size, reuse input
strings and callbacks, and keep handlers allocation-free. See the
[allocation tests and warmup conditions](https://github.com/UnknownProgers/Varcom/blob/master/docs/allocations.md).

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| The module constructor is missing | Mark the class `partial`, add `[CmdModule]` and check generator diagnostics. |
| A command is unavailable | Check `registry.IsAvailable(name)` and keep the module alive through execution. |
| A command runs a frame later | `Enqueue` during an update defers work. Use `Insert` for a text call that belongs to the current sequence. |
| A suspended sequence never resumes | Call `Resume(token)` on the original processor, then advance it with another update. |
