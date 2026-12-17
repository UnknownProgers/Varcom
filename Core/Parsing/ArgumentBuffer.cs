#nullable enable

using System;
using System.Numerics;
using Varcom.Contracts;

namespace Varcom.Parsing;

// Each processor runs one delegate at a time. Copies of CommandArguments carry
// a generation number, never a direct reference to the rented tokens.
internal sealed class ArgumentBuffer
{
	private char[] _characters = new char[128];
	private ulong _generation;
	private CommandValue[] _values = Array.Empty<CommandValue>();
	private ArgumentParser? _parser;

	internal int SuppliedCount { get; private set; }

	internal CommandValue[] Prepare(int count)
	{
		if (_values.Length < count)
			_values = new CommandValue[BitOperations.RoundUpToPowerOf2((uint)count)];

		SuppliedCount = count;
		return _values;
	}

	internal void ClearValues()
	{
		if (SuppliedCount == 0) return;
		Array.Clear(_values, 0, SuppliedCount);
		SuppliedCount = 0;
	}

	internal TResult Invoke<TResult>(ArgumentParser parser, Func<CommandArguments, TResult> callback)
	{
		_parser = parser;
		try
		{
			return callback(new CommandArguments(this, _generation));
		}
		finally
		{
			_generation = unchecked(_generation + 1);
			_parser = null;
		}
	}

	internal int Count(ulong generation)
	{
		ActiveParser(generation);
		return SuppliedCount;
	}

	internal T Get<T>(ulong generation, int index) where T : struct =>
		Get<T>(ActiveParser(generation), index);

	internal T Get<T>(ArgumentParser parser, int index) where T : struct =>
		(uint)index < (uint)SuppliedCount ? _values[index].Get<T>() : parser.GetDefault<T>(index);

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
