using System;
using Varcom.Contracts;
using Xunit;
using static Varcom.Tests.TestCommands;

namespace Varcom.Tests;

[Collection("Allocation tests")]
[Trait("Category", "Allocations")]
public sealed class WarmedQueueAllocationTests
{
	[Fact]
	public void TimeAndCombinedLimitsDoNotAllocateAfterWarmup()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		var total = 0;
		using var binding = registry.Register(Info(), a => new Add(a.Get<int>(0)), new Handler(c =>
		{
			total += c.Value;
			return CommandResult.Ok();
		}));
		CheckWarmedLoop(() =>
		{
			total = 0;
			processor.Enqueue("add 1; add 2; add 3");
			return processor.UpdateLimited(2, TimeSpan.MaxValue) == 2 &&
			       processor.UpdateLimited(TimeSpan.MaxValue) == 1 && total == 6;
		});
	}

	[Fact]
	public void LimitedUpdatesReusePartiallyExecutedSequences()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		var order = 0;
		using var binding = registry.Register(Info(), a => new Add(a.Get<int>(0)), new Handler(c =>
		{
			order = order * 10 + c.Value;
			return CommandResult.Ok();
		}));

		CheckWarmedLoop(() =>
		{
			order = 0;
			processor.Enqueue("add 1; add 3");
			processor.Enqueue(new Add(2));
			return processor.UpdateLimited(1) == 1 && processor.UpdateLimited(2) == 2 && order == 123;
		});
	}

	[Fact]
	public void QueueStatsDoNotAllocateOrChangePendingWork()
	{
		var processor = new CommandProcessor(new CommandRegistry(), initialCapacity: 0);
		var tokenizer = new CommandTokenizer("ping");
		Assert.True(tokenizer.TryRead(out var call, out _));
		CommandInvocation[] batch = [call, call, call];
		CheckWarmedLoop(() =>
		{
			processor.Enqueue(batch);
			processor.Insert(batch);
			processor.Enqueue(new Add(1));
			var stats = processor.GetQueueStats();
			var valid = stats == new CommandQueueStats(7, 3, 0, 0) && processor.GetQueueStats() == stats;
			processor.ClearPending();
			return valid && processor.GetQueueStats() == default;
		});
	}

	[Fact]
	public void ClearPendingReusesTextPreparedAndTypedStorage()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry, initialCapacity: 0);
		var tokenizer = new CommandTokenizer("add 7");
		Assert.True(tokenizer.TryRead(out var prepared, out _));
		var total = 0;
		using var binding = registry.Register(Info(), a => new Add(a.Get<int>(0)), new Handler(c =>
		{
			total += c.Value;
			return CommandResult.Ok();
		}));

		CheckWarmedLoop(() =>
		{
			total = 0;
			processor.Enqueue("add 1; add 2 3");
			processor.Enqueue(new Add(4));
			processor.Insert(prepared);
			processor.ClearPending();
			processor.Enqueue(prepared);
			processor.Enqueue(new Add(8));
			processor.Update();
			return total == 15;
		});
	}

	[Fact]
	public void CancelReturnsRentedTokensAndPreservesPreparedCallsWithoutAllocating()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry, initialCapacity: 0);
		var calls = 0;
		CommandSuspension token = default;
		var tokenizer = new CommandTokenizer("add 7");
		Assert.True(tokenizer.TryRead(out var prepared, out _));
		using var pause = registry.RegisterMethod(new("pause", "", []), _ =>
		{
			processor.Insert(prepared);
			return processor.Suspend(out token);
		});
		using var add = registry.RegisterMethod(Info(), args =>
		{
			calls += args.Get<int>(0);
			return CommandResult.Ok();
		});

		CheckWarmedLoop(() =>
		{
			calls = 0;
			processor.Enqueue("pause; add 1; add 2 3");
			processor.Update();
			if (!processor.Cancel(token)) return false;
			processor.Enqueue(prepared);
			processor.Update();
			return calls == 7;
		});
	}

	[Fact]
	public void ConcurrentSuspensionsReuseStorageAndRejectPreviousSignals()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		var tokens = new CommandSuspension[128];
		var paused = 0;
		var finished = 0;
		CommandSuspension stale = default;
		using var pause = registry.RegisterMethod(new("pause", "", []),
			_ => processor.Suspend(out tokens[paused++]));
		using var finish = registry.RegisterMethod(new("finish", "", []), _ =>
		{
			finished++;
			return CommandResult.Ok();
		});

		CheckWarmedLoop(() =>
		{
			paused = finished = 0;
			for (var i = 0; i < tokens.Length; i++) processor.Enqueue("pause; finish");
			processor.Update();
			if (paused != tokens.Length || finished != 0 || processor.Resume(stale)) return false;
			stale = tokens[0];
			for (var i = tokens.Length - 1; i >= 0; i--)
				if (!processor.Resume(tokens[i])) return false;
			processor.Update();
			return finished == tokens.Length;
		}, iterations: 100);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void IndependentStringSubmissionsReuseSequencesAndMultipleTokenSizes(bool insert)
	{
		const int batchSize = 4096;
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry, initialCapacity: 0);
		var sum = 0;
		using var registration = registry.RegisterMethod(Info(), args =>
		{
			sum += args.Get<int>(0) * args.Get<int>(1);
			return CommandResult.Ok();
		});

		CheckWarmedLoop(() =>
		{
			sum = 0;
			for (var i = 0; i < batchSize; i++)
			{
				var text = (i & 1) == 0 ? "add 1" : "add 2 3";
				if (insert) processor.Insert(text);
				else processor.Enqueue(text);
			}

			processor.Update();
			return sum == batchSize / 2 * 7;
		}, iterations: 16);
	}

	[Fact]
	public void SyntaxRejectionReturnsStagedArraysWhileAcceptedCommandsArePending()
	{
		const string invalid = "add 1; add 2 3; add 4; broken \"";
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry, initialCapacity: 1);
		var calls = 0;
		using var registration = registry.RegisterMethod(Info(), args =>
		{
			calls++;
			return CommandResult.Ok();
		});

		CheckWarmedLoop(() =>
		{
			calls = 0;
			processor.Enqueue("add 5");
			var first = processor.Enqueue(invalid);
			var second = processor.Insert(invalid);
			processor.Update();
			return first.Error.Code == CommandErrorCode.InvalidSyntax
				&& second.Error.Code == CommandErrorCode.InvalidSyntax && calls == 1;
		});
	}

	[Fact]
	public void NestedInsertAndDeferredEnqueueReuseStorageAcrossSuspension()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry, initialCapacity: 0);
		CommandSuspension token = default;
		var order = 0;
		using var start = registry.RegisterMethod(new("start", "", []), _ =>
		{
			processor.Enqueue("add 3");
			return processor.Insert("pause; add 2");
		});
		using var pause = registry.RegisterMethod(new("pause", "", []), _ => processor.Suspend(out token));
		using var add = registry.RegisterMethod(Info(), args =>
		{
			order = order * 10 + args.Get<int>(0);
			return CommandResult.Ok();
		});

		CheckWarmedLoop(() =>
		{
			order = 0;
			processor.Enqueue("start; add 4");
			processor.Enqueue("add 1");
			processor.Update();
			if (order != 1 || !processor.Resume(token)) return false;
			processor.Update();
			return order == 1243;
		});
	}

	[Fact]
	public void QuotedNamesAndNumbersReuseGrownDecodingBuffer()
	{
		var name = new string('a', 256);
		var script = $"\"{name}\" \"{new string(' ', 512)}42\"";
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		var value = 0;
		using var registration = registry.RegisterMethod(new(name, "", [new("value", typeof(int))]), args =>
		{
			value = args.Get<int>(0);
			return CommandResult.Ok();
		});

		CheckWarmedLoop(() =>
		{
			value = 0;
			processor.Enqueue(script);
			processor.Update();
			return value == 42;
		});
	}

	[Fact]
	public void WideCallsReuseParsedValuesAcrossErrorsAndShorterCalls()
	{
		const int width = 32;
		var parameters = new CommandParameter[width];
		for (var i = 0; i < width; i++)
			parameters[i] = new($"n{i}", typeof(int), true, 1);
		var prefix = "sum" + string.Concat(System.Linq.Enumerable.Repeat(" 2", width - 1));
		var script = $"{prefix} 3; {prefix} bad; sum 4";
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		var total = 0;
		using var registration = registry.RegisterMethod(new("sum", "", parameters), args =>
		{
			for (var i = 0; i < width; i++)
				total += args.Get<int>(i);
			total += args.Get<int>(width - 1);
			return CommandResult.Ok();
		});

		CheckWarmedLoop(() =>
		{
			total = 0;
			processor.Enqueue(script);
			processor.Update();
			return total == (31 * 2 + 3 + 3) + (4 + 31 + 1);
		});
	}

	[Fact]
	public void PreparedAndTypedCommandsReuseGrownBuffersTogether()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry, initialCapacity: 1);
		var handler = new GeneratedHandler();
		using var module = new TestModule(registry, handler, new GeneratedOwner());
		var tokenizer = new CommandTokenizer("generated item 2 First");
		Assert.True(tokenizer.TryRead(out var call, out var result));
		Assert.True(result.IsSuccess);
		var batch = new CommandInvocation[32];
		Array.Fill(batch, call);
		var typed = new GeneratedCommand("typed", 3);
		var completed = 0;
		Action<CommandResult> callback = r =>
		{
			if (r.IsSuccess) completed++;
		};

		CheckWarmedLoop(() =>
		{
			completed = 0;
			var previous = handler.Count;
			processor.Enqueue(batch);
			for (var i = 0; i < batch.Length; i++) processor.Enqueue(typed);
			processor.Insert(call);
			processor.Update(callback);
			return completed == 2 * batch.Length + 1 && handler.Count - previous == 5 * batch.Length + 2;
		});
	}

	// Reuse the same delegate for warmup and measurement. Verify the work as well as the byte count.
	private static void CheckWarmedLoop(Func<bool> run, int iterations = 1000)
	{
		for (var i = 0; i < 16; i++) Assert.True(run());
		var successes = 0;
		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < iterations; i++)
			if (run()) successes++;
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		Assert.Equal(iterations, successes);
		Assert.Equal(0L, allocated);
	}
}
