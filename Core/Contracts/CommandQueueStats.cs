#nullable enable

namespace Varcom.Contracts;

/// <summary>A snapshot of work remaining on one processor.</summary>
/// <param name="PendingCommands">Queued calls, excluding the call currently executing.</param>
/// <param name="PendingSequences">Sequences with at least one queued call, including waiting sequences.</param>
/// <param name="SuspendedSequences">Sequences awaiting an external signal.</param>
/// <param name="DelayedSequences">Sequences delayed by WaitFrames or a successful Resume.</param>
public readonly record struct CommandQueueStats(
	int PendingCommands,
	int PendingSequences,
	int SuspendedSequences,
	int DelayedSequences)
{
	/// <summary>Sequences blocked by an external signal or a frame delay.</summary>
	public int WaitingSequences => SuspendedSequences + DelayedSequences;
}
