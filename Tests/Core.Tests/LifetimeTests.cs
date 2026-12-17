using System;
using Varcom.Contracts;
using Xunit;
using static Varcom.Tests.TestCommands;

namespace Varcom.Tests;

public sealed class LifetimeTests
{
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
