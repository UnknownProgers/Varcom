#nullable enable

namespace Varcom.Contracts;

/// <summary>Identifies one external suspension of one command sequence. Default and stale values cannot resume it.</summary>
public readonly struct CommandSuspension
{
	internal long ProcessorId { get; }
	internal ulong Generation { get; }

	internal CommandSuspension(long processorId, ulong generation)
	{
		ProcessorId = processorId;
		Generation = generation;
	}
}
