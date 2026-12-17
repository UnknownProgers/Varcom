#nullable enable

using System;
using System.Collections.Generic;
using System.Numerics;
using Varcom.Contracts;

namespace Varcom.Parsing;

// Processor-local, single-threaded storage. Each pending invocation owns one array
// so that a suspended sequence can outlive any number of other submissions.
internal sealed class TokenArrayPool
{
	private struct Bucket
	{
		internal Stack<CmdString[]>? Free;
		internal int Allocated;
	}

	private readonly Bucket[] _buckets = new Bucket[32];

	internal CommandInvocation Rent(List<CmdString> tokens)
	{
		// Every successfully scanned invocation includes at least its name.
		var capacity = BitOperations.RoundUpToPowerOf2((uint)tokens.Count);
		ref var bucket = ref _buckets[BitOperations.Log2(capacity)];
		var free = bucket.Free ??= new Stack<CmdString[]>();
		if (!free.TryPop(out var array))
		{
			// Reserve the return slot now so releasing a batch never grows the stack during Update.
			free.EnsureCapacity(bucket.Allocated + 1);
			array = new CmdString[capacity];
			bucket.Allocated++;
		}

		tokens.CopyTo(array);
		return new CommandInvocation(array, tokens.Count);
	}

	internal void Return(CommandInvocation invocation)
	{
		var array = invocation.Tokens;
		Array.Clear(array, 0, invocation.TokenCount);
		_buckets[BitOperations.Log2((uint)array.Length)].Free!.Push(array);
	}
}
