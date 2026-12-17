using System;
using Varcom.Contracts;

namespace Varcom.Benchmarks;

internal static class BenchmarkInput
{
	internal static CommandInvocation Prepare(string text)
	{
		var tokenizer = new CommandTokenizer(text);
		if (!tokenizer.TryRead(out var invocation, out var result) || !result.IsSuccess ||
		    tokenizer.TryRead(out _, out _))
			throw new InvalidOperationException($"Expected one valid benchmark invocation: {text}");

		return invocation;
	}
}
