using System;
using System.Collections.Generic;
using Sample;
using Varcom;
using Varcom.Contracts;
using Varcom.Generated.Assembly_Sample;

if (args is ["--queues"])
{
	QueueSample.Run();
	return;
}

var registry = new CommandRegistry();
// Optional: load declarations before constructing game objects. Omit this call if not needed.
registry.GenerateMetadata();
var inventory = new Inventory();
var settings = new MovementSettings();
var processor = new CommandProcessor(registry);
var waits = new WaitCommands(processor);
using var commands = new GameCommands(registry, new GiveItemHandler(inventory), settings, waits);
processor.Enqueue("give medkit 2");
processor.Enqueue("sv_gravity 600");
processor.Enqueue("reset_gravity");
processor.Enqueue("sv_gravity");
if (inventory.Count != 0 || settings.Gravity != 800) throw new Exception("Submission executed user code");
processor.Update(result => Console.WriteLine(result.IsSuccess ? result.Value.ToString() : result.Error.Message));
if (inventory.Count != 2 || settings.Gravity != 800) throw new Exception("Generated bindings did not execute");

processor.Enqueue("wait_frames 2; give medkit 1");
processor.Update();
processor.Update();
if (inventory.Count != 2) throw new Exception("Wait resumed before its target update");
processor.Update();
if (inventory.Count != 3) throw new Exception("Wait did not resume at its target update");

processor.Enqueue("wait_ready; give medkit 1");
processor.Enqueue("wait_ready; give medkit 2");
processor.Enqueue("wait_ready"); // No continuation, so this token expires before the signal.
CheckUpdate(3);
CheckUpdate(0);
if (inventory.Count != 3) throw new Exception("External suspension resumed without a signal");

// The application signals readiness on the same game thread.
waits.SignalReady();
if (inventory.Count != 3) throw new Exception("Signaling readiness executed commands inline");
CheckUpdate(2);
if (inventory.Count != 6) throw new Exception("Both sequences should resume on the next update");

waits.SignalReady(); // A repeated signal has no effect.
processor.Enqueue("wait_ready; give medkit 1");
CheckUpdate(2);
if (inventory.Count != 7) throw new Exception("Commands submitted after readiness should run without waiting");

void CheckUpdate(int expectedResults)
{
	var count = 0;
	CommandError error = default;
	processor.Update(result =>
	{
		count++;
		if (!result.IsSuccess) error = result.Error;
	});
	if (error.Code != CommandErrorCode.None) throw new Exception(error.Message, error.Exception);
	if (count != expectedResults) throw new Exception($"Expected {expectedResults} results, received {count}");
}

namespace Sample
{
	[CmdModule(typeof(GiveItemHandler), typeof(MovementSettings), typeof(WaitCommands))]
	public sealed partial class GameCommands
	{
	}

	[Cmd("give", "Give an item")]
	public readonly record struct GiveItemCmd(CmdString ItemId, int Count = 1) : ICommand;

	public sealed class WaitCommands(CommandProcessor processor)
	{
		private readonly List<CommandSuspension> _pending = [];
		private bool _ready;

		[Cmd("wait_ready", "Pause until the application signals readiness")]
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

		[Cmd("wait_frames", "Pause command execution for processor frames")]
		public CommandResult Wait(int frames) => processor.WaitFrames(frames);
	}

	public sealed class Inventory
	{
		public int Count { get; set; }
	}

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

	public sealed class MovementSettings
	{
		[Var("sv_gravity", "Gravity")] public float Gravity { get; set; } = 800;
		[Var("movement_profile", "Profile")] public CmdString Profile => "default";

		[Cmd("reset_gravity", "Restore default gravity")]
		public CommandResult ResetGravity()
		{
			Gravity = 800;
			return CommandResult.Ok();
		}
	}
}
