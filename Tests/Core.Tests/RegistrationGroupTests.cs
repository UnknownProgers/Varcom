using System;
using System.Collections.Generic;
using Xunit;

namespace Varcom.Tests;

public sealed class RegistrationGroupTests
{
	private sealed class Registration(Action release) : IDisposable
	{
		public void Dispose() => release();
	}

	[Fact]
	public void DisposeFinishesInReverseOrderAndRethrowsTheOnlyFailureOnce()
	{
		var calls = new List<int>();
		var failure = new InvalidOperationException();
		var group = RegistrationGroup.Create(
			() => new Registration(() => calls.Add(1)),
			() => new Registration(() => { calls.Add(2); throw failure; }),
			() => new Registration(() => calls.Add(3)));

		Assert.Same(failure, Assert.Throws<InvalidOperationException>(group.Dispose));
		group.Dispose();
		Assert.Equal(new[] { 3, 2, 1 }, calls);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void AllFailuresAreReportedInOrderAndEarlierRegistrationsAreReleased(bool rollback)
	{
		var registry = new CommandRegistry();
		var creation = new ArgumentException();
		var first = new InvalidOperationException();
		var second = new InvalidOperationException();
		var error = Assert.Throws<AggregateException>(() =>
		{
			using var group = RegistrationGroup.Create(
				() => registry.RegisterMethod(new("run", "", Array.Empty<Contracts.CommandParameter>()),
					_ => Contracts.CommandResult.Ok()),
				() => new Registration(() => throw first),
				() => new Registration(() => throw second),
				() => rollback ? throw creation : new Registration(() => { }));
		});

		Assert.Empty(registry.GetEntries());
		Assert.Equal(rollback ? new Exception[] { creation, second, first } : new Exception[] { second, first },
			error.InnerExceptions);
	}
}
