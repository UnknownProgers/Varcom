#nullable enable

using System;
using System.ComponentModel;
using Varcom.Parsing;

namespace Varcom.Contracts;

/// <summary>Provides access to validated arguments during a synchronous method or factory call.</summary>
/// <remarks>Count and Get throw InvalidOperationException after the delegate returns or throws.
/// Extracted values, including CmdString, remain valid.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct CommandArguments
{
	private readonly ArgumentBuffer? _buffer;
	private readonly ulong _generation;

	internal CommandArguments(ArgumentBuffer buffer, ulong generation)
	{
		_buffer = buffer;
		_generation = generation;
	}

	public int Count => _buffer?.Count(_generation) ?? 0;

	public T Get<T>(int index) where T : struct
	{
		if (_buffer == null)
			throw new InvalidOperationException("Command arguments are not initialized.");

		return _buffer.Get<T>(_generation, index);
	}
}
