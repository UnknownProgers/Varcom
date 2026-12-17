using System;
using Varcom;
using Varcom.Contracts;
using Varcom.Generated.Assembly_Sample;

namespace Sample;

internal static class QueueSample
{
	internal static void Run()
	{
		var registry = new CommandRegistry();
		var gameplay = new CommandProcessor(registry);
		var scripts = new CommandProcessor(registry);
		var background = new CommandProcessor(registry);

		var scene = new SceneCommands();
		using var actions = registry.Register(scene);
		// WaitCommands captures the processor that owns the suspended continuation.
		// Route wait_ready and wait_frames through scripts only.
		var waits = new WaitCommands(scripts);
		using var waiting = registry.Register(waits);

		scripts.Enqueue("wait_ready; open_gate");
		for (var tile = 0; tile < 8; tile++) background.Enqueue("decorate");

		Console.WriteLine("Frame | Jumps | Gate   | Waiting | Tiles left");
		for (var frame = 1; frame <= 8; frame++)
		{
			// Simulate a jump input on frame 2 and a level-ready event on frame 3.
			if (frame == 2) gameplay.Enqueue("jump");
			if (frame == 3) waits.SignalReady();

			// All three updates run on the game thread, in the order chosen by the host.
			gameplay.Update(CheckResult);
			scripts.UpdateLimited(timeBudget: TimeSpan.FromMilliseconds(2), onCompleted: CheckResult);
			background.UpdateLimited(maxCommands: 2, timeBudget: TimeSpan.FromMilliseconds(0.5), onCompleted: CheckResult);

			var suspended = scripts.GetQueueStats().SuspendedSequences;
			var remaining = background.GetQueueStats().PendingCommands;
			var gate = scene.GateOpen ? "open" : "closed";
			Console.WriteLine($"{frame,5} | {scene.Jumps,5} | {gate,-6} | {suspended,7} | {remaining,10}");

			if (scene.Jumps != (frame >= 2 ? 1 : 0) || scene.GateOpen != (frame >= 3) ||
			    suspended != (frame < 3 ? 1 : 0) || scene.Tiles + remaining != 8 || scene.Tiles > frame * 2)
				throw new InvalidOperationException("Unexpected queue progress.");
			if (remaining == 0) return;
		}

		throw new InvalidOperationException("Background work did not finish.");
	}

	private static void CheckResult(CommandResult result)
	{
		if (!result.IsSuccess) throw new InvalidOperationException(result.Error.Message, result.Error.Exception);
	}
}

public sealed class SceneCommands
{
	public int Jumps { get; private set; }
	public int Tiles { get; private set; }
	public bool GateOpen { get; private set; }

	[Cmd("jump")]
	public void Jump() => Jumps++;

	[Cmd("open_gate")]
	public void OpenGate() => GateOpen = true;

	[Cmd("decorate")]
	public void Decorate() => Tiles++;
}
