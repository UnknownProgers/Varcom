#nullable enable

using System;
using Varcom.Contracts;

namespace Varcom.Parsing;

// Each processor runs one delegate at a time. Copies of CommandArguments carry
// a generation number, never a direct reference to the rented tokens.
internal sealed class ArgumentBuffer
{
	private char[] _characters = new char[128];
	private ulong _generation;
	private CommandInvocation _invocation;
	private ArgumentParser? _parser;

	internal TResult Invoke<TResult>(CommandInvocation invocation, ArgumentParser parser, Func<CommandArguments, TResult> callback)
	{
		_invocation = invocation;
		_parser = parser;
		try
		{
			return callback(new CommandArguments(this, _generation));
		}
		finally
		{
			_generation = unchecked(_generation + 1);
			_invocation = default;
			_parser = null;
		}
	}

	internal int Count(ulong generation)
	{
		ActiveParser(generation);
		return _invocation.ArgumentCount;
	}

	internal T Get<T>(ulong generation, int index) where T : struct =>
		ActiveParser(generation).Get<T>(_invocation, this, index);

	private ArgumentParser ActiveParser(ulong generation) =>
		generation == _generation && _parser != null
			? _parser
			: throw new InvalidOperationException("Command arguments have expired.");

	internal ReadOnlySpan<char> Decode(CmdString text)
	{
		if (text.TryGetSpan(out var span))
			return span;

		if (_characters.Length < text.Length)
			Array.Resize(ref _characters, Math.Max(text.Length, _characters.Length * 2));

		text.TryCopyTo(_characters);
		return _characters.AsSpan(0, text.Length);
	}
}
