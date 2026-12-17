using System;
using System.Linq;
using Varcom.Contracts;
using Xunit;
using static Varcom.Tests.TestCommands;

namespace Varcom.Tests;

[Collection("Allocation tests")]
[Trait("Category", "Allocations")]
public sealed class AllocationTests
{
	[Fact]
	public void LargeStringBatchReusesTokenArraysAcrossEnqueueAndInsert()
	{
		const int batchSize = 4096;
		var script = string.Join(';', Enumerable.Repeat("ping", batchSize));
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry, batchSize);
		var calls = 0;
		using var registration = registry.RegisterMethod(new("ping", "", []), _ =>
		{
			calls++;
			return CommandResult.Ok();
		});

		processor.Enqueue(script);
		processor.Update();
		processor.Insert(script);
		processor.Update();

		var before = GC.GetAllocatedBytesForCurrentThread();
		processor.Enqueue(script);
		processor.Update();
		processor.Insert(script);
		processor.Update();
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		Assert.Equal(4 * batchSize, calls);
		Assert.Equal(0L, allocated);
	}

	[Fact]
	public void ExternalSuspendAndResumeDoNotAllocateAfterWarmup()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		var calls = 0;
		using var ping = registry.RegisterMethod(new("ping", "", Array.Empty<CommandParameter>()), _ =>
		{
			calls++;
			return CommandResult.Ok();
		});
		CommandSuspension token = default;
		using var ready = registry.RegisterMethod(new("ready", "", Array.Empty<CommandParameter>()), _ => processor.Suspend(out token));
		var tokenizer = new CommandTokenizer("ready; ping");
		tokenizer.TryRead(out var first, out _);
		tokenizer.TryRead(out var second, out _);
		var commands = new[] { first, second };
		for (var i = 0; i < 1000; i++)
		{
			processor.Enqueue(commands);
			processor.Update();
			Assert.Equal(i, calls);
			Assert.True(processor.Resume(token));
			processor.Update();
		}

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 10000; i++)
		{
			processor.Enqueue(commands);
			processor.Update();
			processor.Resume(token);
			processor.Update();
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(11000, calls);
		Assert.Equal(0L, allocated);
	}

	[Fact]
	public void FrameWaitingAndResumingDoNotAllocateAfterWarmup()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		var calls = 0;
		using var wait = registry.RegisterMethod(new("wait", "", Array.Empty<CommandParameter>()), _ => processor.WaitFrames(2));
		using var ping = registry.RegisterMethod(new("ping", "", Array.Empty<CommandParameter>()), _ =>
		{
			calls++;
			return CommandResult.Ok();
		});
		for (var i = 0; i < 1000; i++)
		{
			processor.Enqueue("wait; ping");
			processor.Update();
			processor.Update();
			processor.Update();
		}

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 1000; i < 11000; i++)
		{
			processor.Enqueue("wait; ping");
			processor.Update();
			processor.Update();
			processor.Update();
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(11000, calls);
		Assert.Equal(0L, allocated);
	}

	[Fact]
	public void TenIndependentFrameWaitsDoNotAllocateAfterWarmup()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		var calls = 0;
		using var wait = registry.RegisterMethod(new("wait", "", Array.Empty<CommandParameter>()), _ => processor.WaitFrames(2));
		using var ping = registry.RegisterMethod(new("ping", "", Array.Empty<CommandParameter>()), _ =>
		{
			calls++;
			return CommandResult.Ok();
		});
		for (var i = 0; i < 1000; i++)
		{
			for (var j = 0; j < 10; j++) processor.Enqueue("wait; ping");
			processor.Update();
			processor.Update();
			processor.Update();
		}

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 1000; i++)
		{
			for (var j = 0; j < 10; j++) processor.Enqueue("wait; ping");
			processor.Update();
			processor.Update();
			processor.Update();
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(20000, calls);
		Assert.Equal(0L, allocated);
	}

	[Fact]
	public void PreparedBatchInsertionDoesNotAllocateAfterWarmup()
	{
		var tokenizer = new CommandTokenizer("ping");
		tokenizer.TryRead(out var call, out _);
		var batch = new CommandInvocation[256];
		Array.Fill(batch, call);
		var registry = new CommandRegistry();
		var calls = 0;
		using var registration = registry.RegisterMethod(new("ping", "", Array.Empty<CommandParameter>()), _ =>
		{
			calls++;
			return CommandResult.Ok();
		});
		var processor = new CommandProcessor(registry);
		for (var i = 0; i < 100; i++)
		{
			processor.Insert(batch);
			processor.Update();
		}

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 1000; i++)
		{
			processor.Insert(batch);
			processor.Update();
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(1100 * 256, calls);
		Assert.Equal(0L, allocated);
	}

	[Fact]
	public void InsertedTextAndExpectedErrorsDoNotAllocateAfterWarmup()
	{
		var registry = new CommandRegistry();
		var calls = 0;
		using var registration = registry.RegisterMethod(new("ping", "", Array.Empty<CommandParameter>()), _ =>
		{
			calls++;
			return CommandResult.Ok();
		});
		var processor = new CommandProcessor(registry);
		const string script = "ping; unknown\nping\r\n";
		for (var i = 0; i < 1000; i++)
		{
			processor.Insert(script);
			processor.Update();
		}

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 10000; i++)
		{
			processor.Insert(script);
			processor.Update();
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(22000, calls);
		Assert.Equal(0L, allocated);
	}

	[Fact]
	public void ResultsFormattingAndUnavailableLookupsDoNotAllocate()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		var unavailable = 0;
		Action<CommandResult> callback = result =>
		{
			if (result.Error.Code == CommandErrorCode.Unavailable) unavailable++;
		};
		Span<char> buffer = stackalloc char[32];
		for (var i = 0; i < 1000; i++)
		{
			CommandResult.Ok(12345).Value.TryFormat(buffer, out _);
			CommandResult.Fail("Expected failure");
			registry.ReadVariable("missing");
			processor.Enqueue(new Add(1));
			processor.Update(callback);
		}

		var failures = 0;
		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 10000; i++)
		{
			if (!CommandResult.Ok(12345).Value.TryFormat(buffer, out _)) failures++;
			if (CommandResult.Fail("Expected failure").IsSuccess) failures++;
			if (registry.ReadVariable("missing").IsSuccess) failures++;
			if (!processor.Enqueue(new Add(1)).IsSuccess) failures++;
			processor.Update(callback);
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(11000, unavailable);
		Assert.Equal(0, failures);
		Assert.Equal(0L, allocated);
	}

	[Theory]
	[InlineData("ping")]
	[InlineData("echo hello")]
	[InlineData("echo \"hello \\\"world\\\"\"")]
	public void EnqueueAndUpdate_TextDoesNotAllocateAfterWarmup(string text)
	{
		var registry = new CommandRegistry();
		var calls = 0;

		CommandResult Invoke()
		{
			calls++;
			return CommandResult.Ok();
		}

		using var ping = registry.RegisterMethod(new("ping", "", Array.Empty<CommandParameter>()), _ => Invoke());
		using var echo = registry.RegisterMethod(new("echo", "", new[] { new CommandParameter("text", typeof(CmdString)) }),
			_ => Invoke());
		var processor = new CommandProcessor(registry);
		for (var i = 0; i < 1000; i++)
		{
			processor.Enqueue(text);
			processor.Update();
		}

		const int iterations = 10000;
		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < iterations; i++)
		{
			processor.Enqueue(text);
			processor.Update();
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(iterations + 1000, calls);
		Assert.Equal(0L, allocated);
	}

	[Fact]
	public void Update_EmptyProcessorDoesNotAllocate()
	{
		var processor = new CommandProcessor(new CommandRegistry());
		for (var i = 0; i < 1000; i++)
		{
			processor.Update();
			_ = CommandResult.Ok();
		}

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 1000; i++)
		{
			processor.Update();
			_ = CommandResult.Ok();
		}

		Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
	}

	[Fact]
	public void EnqueueAndUpdate_TypedCommandsDoNotAllocateAfterWarmup()
	{
		var registry = new CommandRegistry();
		var count = 0;
		using var registration = registry.Register(Info(), a => new Add(a.Get<int>(0)),
			new Handler(c =>
			{
				count += c.Value;
				return CommandResult.Ok();
			}));
		var processor = new CommandProcessor(registry);
		for (var i = 0; i < 1000; i++)
		{
			processor.Enqueue(new Add(1));
			processor.Update();
		}

		const int iterations = 10000;
		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < iterations; i++)
		{
			processor.Enqueue(new Add(1));
			processor.Update();
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(iterations + 1000, count);

		Assert.Equal(0L, allocated);
	}

	[Theory]
	[InlineData(0, null, 4)]
	[InlineData(128, null, 4)]
	[InlineData(128, 1, 1)]
	[InlineData(1, 16, 16)]
	public void TypedQueueCapacityIsIndependentOfSharedStorage(int shared, int? typed, int expected)
	{
		var registry = new CommandRegistry();
		var processor = typed.HasValue
			? new CommandProcessor(registry, shared, typed.Value)
			: new CommandProcessor(registry, shared);
		var calls = 0;
		using var binding = registry.Register(Info(), a => new Add(a.Get<int>(0)), new Handler(c =>
		{
			calls += c.Value;
			return CommandResult.Ok();
		}));

		// Warm shared nodes and sequences without creating a typed queue.
		for (var i = 0; i <= expected; i++) processor.Enqueue("add 1");
		processor.Update();
		processor.Enqueue(new Add(1));
		processor.Update();

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < expected; i++) processor.Enqueue(new Add(1));
		var atCapacity = GC.GetAllocatedBytesForCurrentThread();
		processor.Enqueue(new Add(1));
		var afterGrowth = GC.GetAllocatedBytesForCurrentThread();
		processor.Update();

		Assert.Equal(before, atCapacity);
		Assert.True(afterGrowth > atCapacity);
		Assert.Equal(2 * (expected + 1) + 1, calls);
	}

	[Theory]
	[InlineData(0, 0)]
	[InlineData(128, 1)]
	[InlineData(1, 16)]
	public void EnqueueAndUpdate_MixedStructBatchesAndCachedCallbackDoNotAllocate(int shared, int typed)
	{
		var registry = new CommandRegistry();
		var sum = 0;
		var wideHandler = new WideHandler();
		using var first = registry.Register(Info(), a => new Add(a.Get<int>(0)),
			new Handler(c =>
			{
				sum += c.Value;
				return CommandResult.Ok();
			}));
		using var second = registry.Register(new CommandInfo("wide", "", Array.Empty<CommandParameter>()),
			_ => new WideCommand(1, 2, 3, 4, 5, 6, 7, 8, "stable"), wideHandler);
		var processor = new CommandProcessor(registry, initialCapacity: shared, initialTypedCapacity: typed);
		Action<CommandResult> onResult = result =>
		{
			if (!result.IsSuccess) throw new Exception(result.Error.Message);
		};
		const int batchSize = 16;
		for (var iteration = 0; iteration < 100; iteration++)
		{
			for (var i = 0; i < batchSize; i++)
			{
				processor.Enqueue(new Add(1));
				processor.Enqueue(new WideCommand(1, 2, 3, 4, 5, 6, 7, 8, "stable"));
			}

			processor.Update(onResult);
		}

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var iteration = 0; iteration < 1000; iteration++)
		{
			for (var i = 0; i < batchSize; i++)
			{
				processor.Enqueue(new Add(1));
				processor.Enqueue(new WideCommand(1, 2, 3, 4, 5, 6, 7, 8, "stable"));
			}

			processor.Update(onResult);
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.Equal(1100 * batchSize, sum);
		Assert.Equal(sum, wideHandler.Count);

		Assert.Equal(0L, allocated);
	}
}
