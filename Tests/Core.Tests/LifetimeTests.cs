using System;
using System.Runtime.CompilerServices;
using Varcom.Contracts;
using Xunit;
using static Varcom.Tests.TestCommands;

namespace Varcom.Tests;

public sealed class LifetimeTests
{
	[Fact]
	public void ClearPendingReleasesReferencesFromTypedAndTextQueues()
	{
		var processor = new CommandProcessor(new CommandRegistry());
		var (text, payload) = SubmitAndClear(processor);
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		Assert.False(text.IsAlive);
		Assert.False(payload.IsAlive);
		GC.KeepAlive(processor);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static (WeakReference, WeakReference) SubmitAndClear(CommandProcessor processor)
	{
		var text = new string("echo temporary".AsSpan());
		var label = new string('x', 256);
		Assert.True(processor.Enqueue(text).IsSuccess);
		processor.Enqueue(new WideCommand(1, 2, 3, 4, 5, 6, 7, 8, label));
		processor.ClearPending();
		return (new WeakReference(text), new WeakReference(label));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void SavedSuspensionDoesNotKeepProcessorAlive(bool completed)
	{
		var (reference, token) = CreateSuspension(completed);
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		Assert.False(reference.IsAlive);
		GC.KeepAlive(token);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static (WeakReference, CommandSuspension) CreateSuspension(bool completed)
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		CommandSuspension token = default;
		using var pause = registry.RegisterMethod(new("pause", "", []), _ => processor.Suspend(out token));
		using var finish = registry.RegisterMethod(new("finish", "", []), _ => CommandResult.Ok());
		processor.Enqueue("pause; finish");
		Assert.True(Assert.Single(Collect(processor)).IsSuccess);
		Assert.NotEqual(default, token);
		if (completed)
		{
			Assert.True(processor.Resume(token));
			Assert.True(Assert.Single(Collect(processor)).IsSuccess);
			Assert.False(processor.Resume(token));
		}

		return (new WeakReference(processor), token);
	}

	[Theory]
	[InlineData("echo value", CommandErrorCode.None)]
	[InlineData("echo value; broken \"", CommandErrorCode.InvalidSyntax)]
	[InlineData("fail value", CommandErrorCode.ExceptionThrown)]
	[InlineData("pair value bad", CommandErrorCode.InvalidArguments)]
	[InlineData("pair value", CommandErrorCode.InvalidArguments)]
	public void ProcessorBuffersDoNotKeepSourceTextAlive(string script, CommandErrorCode expected)
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		CommandParameter[] parameters = [new("text", typeof(CmdString))];
		using var echo = registry.RegisterMethod(new("echo", "", parameters), a => CommandResult.Ok(a.Get<CmdString>(0)));
		using var fail = registry.RegisterMethod(new("fail", "", parameters), _ => throw new InvalidOperationException());
		using var pair = registry.RegisterMethod(new("pair", "", [.. parameters, new("number", typeof(int))]),
			_ => CommandResult.Ok());

		var source = SubmitTemporaryText(processor, script, expected);
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		Assert.False(source.IsAlive);
		GC.KeepAlive(processor);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static WeakReference SubmitTemporaryText(CommandProcessor processor, string script, CommandErrorCode expected)
	{
		// Avoid keeping the submitted string alive through the test data.
		var text = new string(script.AsSpan());
		var result = processor.Enqueue(text);
		if (result.IsSuccess)
			result = Assert.Single(Collect(processor));
		Assert.Equal(expected, result.Error.Code);
		return new WeakReference(text);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void MethodArgumentsExpireBeforeCompletionAndStayExpiredDuringNextCall(bool prepared)
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		CommandArguments saved = default;
		CmdString value = default;
		using var registration = registry.RegisterMethod(new("echo", "", [new("text", typeof(CmdString))]), args =>
		{
			if (value.Length == 0)
			{
				saved = args;
				value = args.Get<CmdString>(0);
			}
			else
				AssertExpired<CmdString>(saved);

			return CommandResult.Ok(args.Get<CmdString>(0));
		});

		const string text = "echo \"first value\"";
		if (prepared)
		{
			var tokenizer = new CommandTokenizer(text);
			Assert.True(tokenizer.TryRead(out var invocation, out _));
			processor.Enqueue(invocation);
		}
		else
			processor.Enqueue(text);

		processor.Update(result =>
		{
			Assert.True(result.IsSuccess);
			AssertExpired<CmdString>(saved);
		});
		processor.Enqueue("echo second");
		AssertExpired<CmdString>(saved);
		var second = Assert.Single(Collect(processor));
		Assert.True(second.IsSuccess);
		Assert.True(second.Value.Get<CmdString>().Equals("second"));
		Assert.True(value.Equals("first value"));
	}

	[Fact]
	public void NestedProcessorCannotReadExpiredArgumentsOrInvalidateTheOuterCall()
	{
		var registry = new CommandRegistry();
		var outer = new CommandProcessor(registry);
		var inner = new CommandProcessor(registry);
		CommandArguments saved = default;
		using var registration = registry.RegisterMethod(new("echo", "", [new("text", typeof(CmdString))]), args =>
		{
			var text = args.Get<CmdString>(0);
			if (text.Equals("first"))
				saved = args;
			else if (text.Equals("outer"))
			{
				inner.Enqueue("echo inner");
				AssertExpired<CmdString>(saved);
				var result = Assert.Single(Collect(inner));
				Assert.True(result.IsSuccess, result.Error.Message);
				Assert.True(result.Value.Get<CmdString>().Equals("inner"));
				Assert.Equal(1, args.Count);
			}
			else
				AssertExpired<CmdString>(saved);

			return CommandResult.Ok(args.Get<CmdString>(0));
		});

		outer.Enqueue("echo first; echo outer");
		var results = Collect(outer);
		Assert.Equal(2, results.Count);
		Assert.All(results, result => Assert.True(result.IsSuccess, result.Error.Message));
		Assert.True(results[1].Value.Get<CmdString>().Equals("outer"));
	}

	[Fact]
	public void FactoryArgumentsExpireBeforeTheTypedHandlerRuns()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		CommandArguments saved = default;
		using var registration = registry.Register(Info(), args =>
		{
			saved = args;
			return new Add(args.Get<int>(0), args.Get<int>(1));
		}, new Handler(command =>
		{
			AssertExpired<int>(saved);
			Assert.Throws<InvalidOperationException>(() => saved.Get<int>(1));
			return CommandResult.Ok(command.Value + command.Count);
		}));

		processor.Enqueue("add 5");
		var result = Assert.Single(Collect(processor));
		Assert.True(result.IsSuccess);
		Assert.Equal(6, result.Value.Get<int>());
	}

	[Fact]
	public void ThrowingFactoryInvalidatesArgumentsBeforeTheNextFactoryCall()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		CommandArguments saved = default;
		var failure = new Exception("Factory failed");
		using var registration = registry.Register(Info(), args =>
		{
			var value = args.Get<int>(0);
			if (value < 0)
			{
				saved = args;
				throw failure;
			}

			AssertExpired<int>(saved);
			return new Add(value);
		}, new Handler(command => CommandResult.Ok(command.Value)));

		processor.Enqueue("add -1; add 7");
		var results = Collect(processor);
		Assert.Equal(2, results.Count);
		Assert.Same(failure, results[0].Error.Exception);
		Assert.True(results[1].IsSuccess, results[1].Error.Message);
		Assert.Equal(7, results[1].Value.Get<int>());
	}

	[Fact]
	public void ThrowingMethodInvalidatesSavedArguments()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		CommandArguments saved = default;
		var failure = new Exception("Test failure");
		using var registration = registry.RegisterMethod(Info(), args =>
		{
			saved = args;
			throw failure;
		});

		processor.Enqueue("add 7");
		Assert.Same(failure, Assert.Single(Collect(processor)).Error.Exception);
		AssertExpired<int>(saved);
	}

	private static void AssertExpired<T>(CommandArguments arguments) where T : struct
	{
		Assert.Throws<InvalidOperationException>(() => arguments.Get<T>(0));
		Assert.Throws<InvalidOperationException>(() => arguments.Count);
	}

	[Fact]
	public void Dispose_ReleasesVariableOwnerWhileCallIsPending()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		var owner = RegisterAndDispose(registry, processor);
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		Assert.False(owner.IsAlive);
		Assert.Equal(CommandErrorCode.UnknownCommand, Collect(processor)[0].Error.Code);
	}

	[Fact]
	public void Dispose_ReleasesTypedHandlerWhileCallIsPending()
	{
		var registry = new CommandRegistry();
		var processor = new CommandProcessor(registry);
		var handler = RegisterTypedAndDispose(registry, processor);
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		Assert.False(handler.IsAlive);
		var result = Collect(processor)[0];
		Assert.False(result.IsSuccess);
		Assert.Equal(CommandErrorCode.Unavailable, result.Error.Code);
	}
}
