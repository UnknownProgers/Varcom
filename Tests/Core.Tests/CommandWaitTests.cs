using System;
using System.Collections.Generic;
using System.Diagnostics;
using Varcom.Contracts;
using Xunit;
using static Varcom.Tests.TestCommands;

namespace Varcom.Tests;

public sealed class CommandWaitTests
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void TimeBudgetIncludesHandlerAndCallbackAndYieldsToOtherSequences(bool spendInCallback)
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		var budget = TimeSpan.FromMilliseconds(1);
		var completed = 0;
		void SpendBudget()
		{
			// Cross the deadline without assuming a particular machine speed.
			var start = Stopwatch.GetTimestamp();
			while (Stopwatch.GetElapsedTime(start) < budget) System.Threading.Thread.SpinWait(32);
		}

		using var slow = fixture.Registry.RegisterMethod(new("slow", "", []), _ =>
		{
			if (!spendInCallback) SpendBudget();
			return CommandResult.Ok();
		});
		void OnResult(CommandResult result)
		{
			Assert.True(result.IsSuccess);
			completed++;
			if (spendInCallback) SpendBudget();
		}

		processor.Enqueue("slow; add 2");
		processor.Enqueue(new Add(1));
		var attempts = spendInCallback
			? processor.UpdateLimited(10, budget, OnResult)
			: processor.UpdateLimited(budget, OnResult);
		Assert.Equal(1, attempts);
		Assert.Equal(1, completed);
		Assert.Empty(fixture.Seen);
		Assert.Equal(2, processor.GetQueueStats().PendingCommands);
		processor.Update();
		Assert.Equal(new[] { 1, 2 }, fixture.Seen);
	}

	[Fact]
	public void CombinedBudgetHonorsCountAndKeepsSharedRegistryProcessorsIndependent()
	{
		using var fixture = new Fixture();
		var scripts = fixture.Processor;
		var gameplay = new CommandProcessor(fixture.Registry);
		scripts.Enqueue("missing; add 2; add 3");
		gameplay.Enqueue(new Add(1));
		Assert.Equal(1, scripts.UpdateLimited(maxCommands: 1, timeBudget: TimeSpan.MaxValue));
		gameplay.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
		Assert.Equal(2, scripts.UpdateLimited(timeBudget: TimeSpan.MaxValue));
		Assert.Equal(new[] { 1, 2, 3 }, fixture.Seen);
		Assert.Equal(0, scripts.UpdateLimited(TimeSpan.FromTicks(1)));
	}

	[Fact]
	public void InvalidBudgetsDoNotAdvanceFrameWaits()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		processor.Enqueue("wait 2; add 1");
		Assert.Equal(1, processor.UpdateLimited(TimeSpan.MaxValue));
		Assert.Throws<ArgumentOutOfRangeException>("timeBudget", () => processor.UpdateLimited(TimeSpan.Zero));
		Assert.Throws<ArgumentOutOfRangeException>("timeBudget", () => processor.UpdateLimited(1, TimeSpan.FromTicks(-1)));
		Assert.Throws<ArgumentOutOfRangeException>("maxCommands", () => processor.UpdateLimited(0, TimeSpan.MaxValue));
		Assert.Equal(0, processor.UpdateLimited(2, TimeSpan.MaxValue));
		Assert.Equal(1, processor.UpdateLimited(TimeSpan.MaxValue));
	}

	[Fact]
	public void LimitedUpdateYieldsASelfInsertingScriptToOtherSequences()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		var calls = 0;
		using var loop = fixture.Registry.RegisterMethod(new("loop", "", []), _ =>
		{
			// Bound the fixture even if the processor stops enforcing the limit.
			if (++calls < 100) processor.Insert("loop");
			return CommandResult.Ok();
		});
		processor.Enqueue("loop; add 9");
		processor.Enqueue(new Add(1));
		processor.Enqueue(new Add(2));
		Assert.Equal(3, processor.UpdateLimited(3));
		Assert.Equal(3, calls);
		Assert.Equal(4, processor.GetQueueStats().PendingCommands);
		Assert.Equal(2, processor.UpdateLimited(2));
		Assert.Equal(new[] { 1, 2 }, fixture.Seen);
		Assert.Equal(1, processor.UpdateLimited(1));
		Assert.Equal(4, calls);
		processor.ClearPending();
		Assert.Equal(0, processor.UpdateLimited(1));
	}

	[Fact]
	public void LimitedUpdateCountsErrorsAndPreservesCallbackInsertOrder()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		var results = new List<CommandResult>();
		processor.Enqueue("missing; add bad; add 4");
		Assert.Equal(2, processor.UpdateLimited(2, result =>
		{
			results.Add(result);
			if (results.Count != 2) return;
			processor.Insert("add 1; add 2");
			processor.Insert("add 3");
		}));
		Assert.Equal(CommandErrorCode.UnknownCommand, results[0].Error.Code);
		Assert.Equal(CommandErrorCode.InvalidArguments, results[1].Error.Code);
		Assert.Empty(fixture.Seen);
		Assert.Equal(1, processor.UpdateLimited(1));
		Assert.Equal(3, processor.UpdateLimited(10));
		Assert.Equal(new[] { 1, 2, 3, 4 }, fixture.Seen);
	}

	[Fact]
	public void LimitedUpdateAdvancesOneFrameAndSkipsWaitingSequencesForFree()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		processor.Enqueue("wait 2; add 2");
		Assert.Equal(1, processor.UpdateLimited(1));
		Assert.Throws<ArgumentOutOfRangeException>(() => processor.UpdateLimited(0));
		Assert.Throws<ArgumentOutOfRangeException>(() => processor.UpdateLimited(-1));
		processor.Enqueue(new Add(1));
		Assert.Equal(1, processor.UpdateLimited(1));
		Assert.Equal(new[] { 1 }, fixture.Seen);
		processor.Update();
		Assert.Equal(new[] { 1, 2 }, fixture.Seen);
	}

	[Fact]
	public void LimitedUpdateHonorsDeferredEnqueueAndRecoversFromCallbackFailure()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		processor.Enqueue(new Add(1));
		Assert.Equal(1, processor.UpdateLimited(10, _ => processor.Enqueue("add 2; add 3")));
		Assert.Equal(new[] { 1 }, fixture.Seen);
		Assert.Throws<InvalidOperationException>(() => processor.UpdateLimited(1, _ => processor.Update()));
		Assert.Equal(1, processor.UpdateLimited(10));
		Assert.Equal(new[] { 1, 2, 3 }, fixture.Seen);
	}

	[Fact]
	public void QueueStatsDistinguishExternalSignalsFromFrameDelays()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		var tokens = new List<CommandSuspension>();
		using var pause = fixture.Registry.RegisterMethod(new("pause", "", []), _ =>
		{
			tokens.Add(Suspend(processor));
			return CommandResult.Ok();
		});
		processor.Enqueue("wait 2; add 1; add 2");
		processor.Enqueue("pause; add 3");
		processor.Enqueue("pause; add 4");
		processor.Enqueue(new Add(5));
		var initial = processor.GetQueueStats();
		Assert.Equal(new CommandQueueStats(8, 4, 0, 0), initial);
		processor.Update();
		var waiting = processor.GetQueueStats();
		Assert.Equal(new CommandQueueStats(4, 3, 2, 1), waiting);
		Assert.Equal(3, waiting.WaitingSequences);
		Assert.True(processor.Resume(tokens[0]));
		Assert.Equal(new CommandQueueStats(4, 3, 1, 2), processor.GetQueueStats());
		Assert.True(processor.Cancel(tokens[1]));
		Assert.Equal(new CommandQueueStats(3, 2, 0, 2), processor.GetQueueStats());
		processor.Update();
		Assert.Equal(new CommandQueueStats(2, 1, 0, 1), processor.GetQueueStats());
		processor.Update();
		Assert.Equal(default, processor.GetQueueStats());
		Assert.Equal(8, initial.PendingCommands);
	}

	[Fact]
	public void QueueStatsExcludeCurrentAndCancelledCallsInsideCallbacks()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		processor.Enqueue("add 1");
		processor.Update(_ =>
		{
			var token = Suspend(processor);
			Assert.Equal(default, processor.GetQueueStats());
			processor.Insert("add 2; add 3");
			Assert.Equal(new CommandQueueStats(2, 1, 1, 0), processor.GetQueueStats());
			Assert.True(processor.Cancel(token));
			Assert.Equal(default, processor.GetQueueStats());
		});
		processor.Enqueue("add 4; add 5");
		Assert.Throws<InvalidOperationException>(() => processor.Update(_ =>
		{
			Assert.Equal(new CommandQueueStats(1, 1, 0, 0), processor.GetQueueStats());
			Assert.True(processor.Resume(Suspend(processor)));
			Assert.Equal(new CommandQueueStats(1, 1, 0, 1), processor.GetQueueStats());
			throw new InvalidOperationException("Callback failed");
		}));
		Assert.Equal(new CommandQueueStats(1, 1, 0, 1), processor.GetQueueStats());
		processor.ClearPending();
		Assert.Equal(default, processor.GetQueueStats());
		processor.Enqueue(new Add(6));
		Assert.Equal(new CommandQueueStats(1, 1, 0, 0), processor.GetQueueStats());
		processor.Update();
		Assert.Equal(new[] { 1, 4, 6 }, fixture.Seen);
	}

	[Fact]
	public void ClearPendingDropsWaitsAndQueuedCallsAndKeepsTheProcessorReusable()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		var tokens = new List<CommandSuspension>();
		using var pause = fixture.Registry.RegisterMethod(new("pause", "", []), _ =>
		{
			tokens.Add(Suspend(processor));
			return CommandResult.Ok();
		});
		processor.Enqueue("wait 2; add 1");
		processor.Enqueue("pause; add 2");
		processor.Enqueue("pause; add 3");
		processor.Update();
		Assert.True(processor.Resume(tokens[0]));
		processor.Enqueue(new Add(4));
		processor.Insert("add 5");
		processor.ClearPending();
		processor.ClearPending();
		Assert.False(processor.Resume(tokens[1]));
		Assert.False(processor.Cancel(tokens[1]));
		processor.Enqueue(new Add(6));
		processor.Insert("add 7");
		Assert.Equal(2, Collect(processor).Count);
		Assert.Empty(Collect(processor));
		Assert.Equal(new[] { 7, 6 }, fixture.Seen);
	}

	[Fact]
	public void ClearDuringHandlerPreservesCurrentResultAndNewSubmissions()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		CommandSuspension token = default;
		using var reset = fixture.Registry.RegisterMethod(new("reset", "", []), _ =>
		{
			processor.Insert("add 1");
			token = Suspend(processor);
			processor.ClearPending();
			processor.Enqueue(new Add(2));
			processor.Insert("add 3");
			return CommandResult.Ok(42);
		});
		processor.Enqueue("wait 2; add 4");
		processor.Enqueue("reset; add 5");
		processor.Enqueue(new Add(6));
		var results = Collect(processor);
		Assert.Equal(3, results.Count);
		Assert.Equal(42, results[1].Value.Get<int>());
		Assert.False(processor.Resume(token));
		Assert.Equal(new[] { 3 }, fixture.Seen);
		Assert.Single(Collect(processor));
		Assert.Equal(new[] { 3, 2 }, fixture.Seen);
	}

	[Fact]
	public void ClearInThrowingCallbackPreservesOnlyLaterWork()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		processor.Enqueue("add 1; add 2");
		processor.Enqueue(new Add(3));
		Assert.Throws<InvalidOperationException>(() => processor.Update(_ =>
		{
			processor.ClearPending();
			processor.Enqueue(new Add(4));
			throw new InvalidOperationException("Callback failed");
		}));
		Assert.Single(Collect(processor));
		Assert.Equal(new[] { 1, 4 }, fixture.Seen);
	}

	[Fact]
	public void CancelConsumesOnlyTheMatchingActiveToken()
	{
		using var fixture = new Fixture();
		using var other = new Fixture();
		var processor = fixture.Processor;
		CommandSuspension first = default, second = default, foreign = default;
		processor.Enqueue("add 1; add 2");
		processor.Enqueue("add 3; add 4");
		processor.Update(_ =>
		{
			if (fixture.Seen.Count == 1) first = Suspend(processor);
			else second = Suspend(processor);
		});
		other.Processor.Enqueue("add 5; add 6");
		other.Processor.Update(_ => foreign = Suspend(other.Processor));

		Assert.False(processor.Cancel(default));
		Assert.False(processor.Cancel(foreign));
		Assert.True(processor.Cancel(first));
		Assert.False(processor.Cancel(first));
		Assert.False(processor.Resume(first));
		Assert.True(processor.Resume(second));
		Assert.False(processor.Cancel(second));
		Assert.True(other.Processor.Resume(foreign));
		Assert.Single(Collect(processor));
		other.Processor.Update();
		Assert.Equal(new[] { 1, 3, 4 }, fixture.Seen);
		Assert.Equal(new[] { 5, 6 }, other.Seen);
	}

	[Fact]
	public void CancelNextAndLastDuringUpdatePreservesBatchBoundaryEvenWhenNodesAreReused()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		var tokens = new List<CommandSuspension>();
		processor.Enqueue("add 1; add 2");
		processor.Enqueue("add 3; add 4");
		processor.Enqueue("add 5; add 6");
		processor.Update(_ => tokens.Add(Suspend(processor)));
		Assert.True(processor.Resume(tokens[1]));
		processor.Insert("add 7");
		processor.Update(_ =>
		{
			if (fixture.Seen[^1] != 7) return;
			Assert.True(processor.Cancel(tokens[0]));
			Assert.True(processor.Cancel(tokens[2]));
			processor.Enqueue(new Add(8));
			processor.Enqueue(new Add(9));
		});
		Assert.Equal(new[] { 1, 3, 5, 7, 4 }, fixture.Seen);
		processor.Update();
		Assert.Equal(new[] { 1, 3, 5, 7, 4, 8, 9 }, fixture.Seen);
	}

	[Fact]
	public void CancelCurrentDropsInsertedCallsEvenWhenTheCallbackThrows()
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		CommandSuspension token = default;
		using var pause = fixture.Registry.RegisterMethod(new("pause", "", []), _ =>
		{
			token = Suspend(processor);
			return processor.Insert("add 1");
		});
		processor.Enqueue("pause; add 2");
		processor.Enqueue(new Add(3));
		Assert.Throws<InvalidOperationException>(() => processor.Update(result =>
		{
			Assert.True(result.IsSuccess);
			Assert.True(processor.Cancel(token));
			processor.Insert("add 4");
			throw new InvalidOperationException("Callback failed");
		}));
		Assert.False(processor.Resume(token));
		Assert.Single(Collect(processor));
		Assert.Equal(new[] { 3 }, fixture.Seen);
	}

	[Fact]
	public void WaitStopsBeforeNextCommandAndResumesAtRequestedUpdate()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("add 1; wait 3; add 2");
		var results = new List<CommandResult>();
		fixture.Processor.Update(results.Add);
		Assert.Equal(new[] { 1 }, fixture.Seen);
		Assert.Equal(2, results.Count);
		Assert.True(results[1].IsSuccess);
		fixture.Processor.Update(results.Add);
		fixture.Processor.Update(results.Add);
		Assert.Equal(2, results.Count);
		fixture.Processor.Update(results.Add);
		Assert.Equal(new[] { 1, 2 }, fixture.Seen);
		Assert.Equal(3, results.Count);
	}

	[Theory]
	[InlineData(0, CommandErrorCode.None)]
	[InlineData(-1, CommandErrorCode.InvalidArguments)]
	public void ZeroOrInvalidDelayDoesNotStopQueue(int delay, CommandErrorCode code)
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue($"wait {delay}; add 2");
		var results = new List<CommandResult>();
		fixture.Processor.Update(results.Add);
		Assert.Equal(code, results[0].Error.Code);
		Assert.Equal(new[] { 2 }, fixture.Seen);
	}

	[Fact]
	public void IndependentAdditionsRunWhileOriginalSequenceWaits()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("wait 3; add 3");
		fixture.Processor.Update();
		fixture.Processor.Enqueue(new Add(4));
		fixture.Processor.Insert("add 1");
		fixture.Processor.Insert("add 2");
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 2, 4 }, fixture.Seen);
		fixture.Processor.Update();
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 2, 4, 3 }, fixture.Seen);
	}

	[Fact]
	public void WaitInsideExecPreservesScriptAndOuterRemainder()
	{
		using var fixture = new Fixture();
		using var exec = fixture.Registry.RegisterMethod(new("exec", "", Array.Empty<CommandParameter>()), _ =>
		{
			var tokenizer = new CommandTokenizer("add 1; wait 2; add 2");
			while (tokenizer.TryRead(out var command, out var result))
				if (result.IsSuccess)
					fixture.Processor.Insert(command);
			return CommandResult.Ok();
		});
		fixture.Processor.Enqueue("exec; add 3");
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
		fixture.Processor.Update();
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 2, 3 }, fixture.Seen);
	}

	[Fact]
	public void ConsecutiveWaitsEachCountTheirOwnUpdates()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("wait 2; add 1; wait 3; add 2");
		fixture.Processor.Update();
		fixture.Processor.Update();
		Assert.Empty(fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
		fixture.Processor.Update();
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 2 }, fixture.Seen);
	}

	[Theory]
	[InlineData(0, 2)]
	[InlineData(1, 2)]
	[InlineData(3, 4)]
	public void WaitAfterImmediateResumeCountsFromTheCurrentFrame(int delay, int expectedFrame)
	{
		using var fixture = new Fixture();
		var processor = fixture.Processor;
		using var binding = fixture.Registry.RegisterMethod(new("pause", "", []), _ =>
		{
			var result = processor.Suspend(out var token);
			if (!result.IsSuccess) return result;
			if (!processor.Resume(token)) return CommandResult.Fail("Immediate resume failed.");
			return processor.WaitFrames(delay);
		});

		processor.Enqueue("pause; add 2");
		processor.Enqueue("add 1");
		processor.Update(result => Assert.True(result.IsSuccess, result.Error.Message));
		Assert.Equal(new[] { 1 }, fixture.Seen);

		for (var frame = 2; frame < expectedFrame; frame++)
		{
			processor.Update();
			Assert.Equal(new[] { 1 }, fixture.Seen);
		}

		processor.Update();
		Assert.Equal(new[] { 1, 2 }, fixture.Seen);
	}

	[Fact]
	public void WaitOneResumesOnNextUpdate()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("wait 1; add 1");
		fixture.Processor.Update();
		Assert.Empty(fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
	}

	[Fact]
	public void CallbackFailurePreservesWaitAndRemainingCommands()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("wait 2; add 1");
		Assert.Throws<InvalidOperationException>(() => fixture.Processor.Update(_ => throw new InvalidOperationException()));
		fixture.Processor.Update();
		Assert.Empty(fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
	}

	[Fact]
	public void CommandsCanBecomeAvailableWhileWaiting()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("wait 2; level");
		fixture.Processor.Update();
		using var level = fixture.Registry.RegisterMethod(new("level", "", Array.Empty<CommandParameter>()), _ => CommandResult.Ok(7));
		var results = new List<CommandResult>();
		fixture.Processor.Update();
		fixture.Processor.Update(results.Add);
		Assert.Equal(7, Assert.Single(results).Value.Get<int>());
	}

	[Fact]
	public void EnqueueFromWaitHandlerStillDefersUntilAnotherUpdate()
	{
		using var fixture = new Fixture();
		using var parent = fixture.Registry.RegisterMethod(new("parent", "", Array.Empty<CommandParameter>()), _ =>
		{
			fixture.Processor.Enqueue(new Add(3));
			return fixture.Processor.WaitFrames(2);
		});
		fixture.Processor.Enqueue("parent; add 2");
		fixture.Processor.Update();
		Assert.Empty(fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 3 }, fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 3, 2 }, fixture.Seen);
	}

	[Fact]
	public void WaitRequestsOutsideExecutionFailWithoutDelayingQueuedWork()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("add 1");
		Assert.Equal(CommandErrorCode.ExecutionFailed, fixture.Processor.WaitFrames(2).Error.Code);
		Assert.Equal(CommandErrorCode.ExecutionFailed, fixture.Processor.Suspend(out var token).Error.Code);
		Assert.False(fixture.Processor.Resume(token));
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
	}

	[Fact]
	public void IndependentSuspensionsHaveSeparateTokensAndIgnoreStaleOrForeignSignals()
	{
		using var fixture = new Fixture();
		var tokens = new List<CommandSuspension>();
		using var ready = fixture.Registry.RegisterMethod(new("ready", "", Array.Empty<CommandParameter>()), _ =>
		{
			tokens.Add(Suspend(fixture.Processor));
			return CommandResult.Ok();
		});
		fixture.Processor.Enqueue("ready; add 1");
		fixture.Processor.Enqueue("ready; add 2");
		fixture.Processor.Update();
		Assert.Equal(2, tokens.Count);
		Assert.False(new CommandProcessor(fixture.Registry).Resume(tokens[0]));
		Assert.False(fixture.Processor.Resume(default));
		Assert.True(fixture.Processor.Resume(tokens[1]));
		Assert.False(fixture.Processor.Resume(tokens[1]));
		fixture.Processor.Update();
		Assert.Equal(new[] { 2 }, fixture.Seen);
		// Reuse the completed sequence's storage; its old signal must remain invalid.
		fixture.Processor.Enqueue("ready; add 3");
		fixture.Processor.Update();
		Assert.False(fixture.Processor.Resume(tokens[1]));
		Assert.True(fixture.Processor.Resume(tokens[0]));
		fixture.Processor.Update();
		Assert.Equal(new[] { 2, 1 }, fixture.Seen);
		Assert.True(fixture.Processor.Resume(tokens[2]));
		fixture.Processor.Update();
		Assert.Equal(new[] { 2, 1, 3 }, fixture.Seen);
	}

	[Fact]
	public void ImmediateExternalSignalStillStopsTheCurrentBatch()
	{
		using var fixture = new Fixture();
		using var wait = fixture.Registry.RegisterMethod(new("ready", "", Array.Empty<CommandParameter>()), _ =>
		{
			Assert.True(fixture.Processor.Resume(Suspend(fixture.Processor)));
			return CommandResult.Ok();
		});
		fixture.Processor.Enqueue("ready; add 1");
		fixture.Processor.Update();
		Assert.Empty(fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
	}

	[Fact]
	public void SignalHandlerCanWaitForNewlyRegisteredLevelCommands()
	{
		using var fixture = new Fixture();
		CommandSuspension suspension = default;
		using var ready = fixture.Registry.RegisterMethod(new("ready", "", Array.Empty<CommandParameter>()), _ =>
		{
			suspension = Suspend(fixture.Processor);
			return CommandResult.Ok();
		});
		fixture.Processor.Enqueue("ready; level");
		fixture.Processor.Update();
		fixture.Processor.Update();
		using var level = fixture.Registry.RegisterMethod(new("level", "", Array.Empty<CommandParameter>()), _ => CommandResult.Ok(7));
		Assert.True(fixture.Processor.Resume(suspension));
		var results = new List<CommandResult>();
		fixture.Processor.Update(results.Add);
		Assert.Equal(7, Assert.Single(results).Value.Get<int>());
	}

	[Fact]
	public void FrameWaitFailsWithoutInvalidatingExternalToken()
	{
		using var fixture = new Fixture();
		CommandSuspension token = default;
		using var replace = fixture.Registry.RegisterMethod(new("replace", "", Array.Empty<CommandParameter>()), _ =>
		{
			token = Suspend(fixture.Processor);
			return fixture.Processor.WaitFrames(1);
		});
		fixture.Processor.Enqueue("replace; add 1");
		var results = new List<CommandResult>();
		fixture.Processor.Update(results.Add);
		Assert.Equal(CommandErrorCode.ExecutionFailed, Assert.Single(results).Error.Code);
		Assert.True(fixture.Processor.Resume(token));
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
	}

	[Fact]
	public void CallbackFailurePreservesExternalSuspension()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("add 1; add 2");
		CommandSuspension token = default;
		Assert.Throws<InvalidOperationException>(() => fixture.Processor.Update(_ =>
		{
			token = Suspend(fixture.Processor);
			throw new InvalidOperationException();
		}));
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
		Assert.True(fixture.Processor.Resume(token));
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 2 }, fixture.Seen);
	}

	[Fact]
	public void SignalAndFrameWaitConflictWithinTheSameSequence()
	{
		using var fixture = new Fixture();
		using var both = fixture.Registry.RegisterMethod(new("both", "", Array.Empty<CommandParameter>()), _ =>
		{
			Assert.True(fixture.Processor.WaitFrames(3).IsSuccess);
			Assert.False(fixture.Processor.Suspend(out var rejected).IsSuccess);
			Assert.False(fixture.Processor.Resume(rejected));
			return CommandResult.Ok();
		});
		fixture.Processor.Enqueue("both; add 1");
		fixture.Processor.Update();
		fixture.Processor.Update();
		fixture.Processor.Update();
		Assert.Empty(fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
	}

	[Fact]
	public void SecondExternalSuspensionInSameHandlerFailsAndOriginalTokenRemainsActive()
	{
		using var fixture = new Fixture();
		CommandSuspension original = default;
		using var both = fixture.Registry.RegisterMethod(new("both", "", Array.Empty<CommandParameter>()), _ =>
		{
			original = Suspend(fixture.Processor);
			Assert.Equal(CommandErrorCode.ExecutionFailed, fixture.Processor.Suspend(out var rejected).Error.Code);
			Assert.False(fixture.Processor.Resume(rejected));
			return CommandResult.Ok();
		});
		fixture.Processor.Enqueue("both; add 1");
		fixture.Processor.Update();
		fixture.Processor.Update();
		Assert.Empty(fixture.Seen);
		Assert.True(fixture.Processor.Resume(original));
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
	}

	[Fact]
	public void SecondFrameWaitFailsAndDoesNotShortenOriginalWait()
	{
		using var fixture = new Fixture();
		using var wait = fixture.Registry.RegisterMethod(new("double_wait", "", Array.Empty<CommandParameter>()), _ =>
		{
			Assert.True(fixture.Processor.WaitFrames(3).IsSuccess);
			Assert.False(fixture.Processor.WaitFrames(0).IsSuccess);
			return fixture.Processor.WaitFrames(1);
		});
		fixture.Processor.Enqueue("double_wait; add 1");
		var results = new List<CommandResult>();
		fixture.Processor.Update(results.Add);
		Assert.Equal(CommandErrorCode.ExecutionFailed, Assert.Single(results).Error.Code);
		fixture.Processor.Update();
		fixture.Processor.Update();
		Assert.Empty(fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
	}

	[Fact]
	public void TenSequencesWaitIndependentlyAndRunInSubmissionOrderWhenReady()
	{
		using var fixture = new Fixture();
		for (var i = 1; i <= 10; i++)
			fixture.Processor.Enqueue($"add {i}; wait {i}; add {100 + i}");
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, fixture.Seen);
		for (var frame = 1; frame <= 10; frame++)
		{
			fixture.Processor.Update();
			Assert.Equal(10 + frame, fixture.Seen.Count);
			Assert.Equal(100 + frame, fixture.Seen[^1]);
		}
	}

	[Fact]
	public void WaitWithoutContinuationDoesNotDelayFutureSubmissions()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("wait 100");
		fixture.Processor.Update();
		fixture.Processor.Enqueue("add 1");
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
	}

	[Fact]
	public void ResumingAnotherSequenceFromHandlerDefersItUntilNextUpdate()
	{
		using var fixture = new Fixture();
		CommandSuspension token = default;
		using var ready = fixture.Registry.RegisterMethod(new("ready", "", Array.Empty<CommandParameter>()), _ =>
		{
			token = Suspend(fixture.Processor);
			return CommandResult.Ok();
		});
		using var signal = fixture.Registry.RegisterMethod(new("signal", "", Array.Empty<CommandParameter>()), _ =>
		{
			Assert.True(fixture.Processor.Resume(token));
			return CommandResult.Ok();
		});
		fixture.Processor.Enqueue("ready; add 1");
		fixture.Processor.Update();
		fixture.Processor.Insert("signal; add 2");
		fixture.Processor.Update();
		Assert.Equal(new[] { 2 }, fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 2, 1 }, fixture.Seen);
	}

	[Fact]
	public void WaitingTailStillCountsFramesWhenAnotherCallbackThrows()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("wait 2; add 2");
		fixture.Processor.Update();
		fixture.Processor.Insert("add 1");
		Assert.Throws<InvalidOperationException>(() => fixture.Processor.Update(_ => throw new InvalidOperationException()));
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 2 }, fixture.Seen);
	}

	[Fact]
	public void TimelineOfSixSequencesAndNewInputMatchesIndependentContinuations()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("add 11; wait 2; add 12; wait 2; add 13");
		fixture.Processor.Enqueue("add 21; wait 1; add 22");
		fixture.Processor.Enqueue("add 31; wait 4; add 32");
		fixture.Processor.Enqueue("add 41; wait 2; add 42");
		fixture.Processor.Enqueue("add 51; wait 3; add 52");
		fixture.Processor.Enqueue("add 61; wait 1; add 62; wait 2; add 63");
		fixture.Processor.Update();
		Assert.Equal(new[] { 11, 21, 31, 41, 51, 61 }, fixture.Seen);
		fixture.Seen.Clear();
		fixture.Processor.Enqueue("add 99");
		fixture.Processor.Update();
		Assert.Equal(new[] { 22, 62, 99 }, fixture.Seen);
		fixture.Seen.Clear();
		fixture.Processor.Update();
		Assert.Equal(new[] { 12, 42 }, fixture.Seen);
		fixture.Seen.Clear();
		fixture.Processor.Update();
		Assert.Equal(new[] { 52, 63 }, fixture.Seen);
		fixture.Seen.Clear();
		fixture.Processor.Update();
		Assert.Equal(new[] { 13, 32 }, fixture.Seen);
	}

	[Fact]
	public void TokenizedBatchIsOneSequenceButSeparateCallsAreIndependent()
	{
		using var fixture = new Fixture();
		var tokenizer = new CommandTokenizer("wait 2; add 1");
		var batch = new List<CommandInvocation>();
		while (tokenizer.TryRead(out var command, out var result))
		{
			Assert.True(result.IsSuccess);
			batch.Add(command);
		}

		fixture.Processor.Enqueue(batch.ToArray());
		foreach (var command in batch) fixture.Processor.Enqueue(command);
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
		fixture.Processor.Update();
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 1 }, fixture.Seen);
	}

	[Fact]
	public void NestedExecWaitsDelayOuterTailButNotIndependentWork()
	{
		using var fixture = new Fixture();
		using var outer = fixture.Registry.RegisterMethod(new("outer", "", Array.Empty<CommandParameter>()), _ =>
			fixture.Processor.Insert("add 1; inner; add 3"));
		using var inner = fixture.Registry.RegisterMethod(new("inner", "", Array.Empty<CommandParameter>()), _ =>
			fixture.Processor.Insert("wait 2; add 2"));
		fixture.Processor.Enqueue("outer; add 4");
		fixture.Processor.Enqueue(new Add(5));
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 5 }, fixture.Seen);
		fixture.Processor.Update();
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 5, 2, 3, 4 }, fixture.Seen);
	}

	[Fact]
	public void StandaloneSuspensionDoesNotRetainAnActiveToken()
	{
		using var fixture = new Fixture();
		CommandSuspension token = default;
		using var ready = fixture.Registry.RegisterMethod(new("ready", "", Array.Empty<CommandParameter>()), _ =>
		{
			token = Suspend(fixture.Processor);
			return CommandResult.Ok();
		});
		fixture.Processor.Enqueue("ready");
		fixture.Processor.Update();
		Assert.False(fixture.Processor.Resume(token));
		fixture.Processor.Enqueue(new Add(1));
		fixture.Processor.Update();
		Assert.Equal(new[] { 1 }, fixture.Seen);
	}

	[Fact]
	public void CallbackFailureAfterInsertionPreservesTailAndClearsActiveSequence()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("add 1; add 3");
		fixture.Processor.Enqueue("add 4");
		Assert.Throws<InvalidOperationException>(() => fixture.Processor.Update(_ =>
		{
			fixture.Processor.Insert("add 2");
			throw new InvalidOperationException();
		}));
		Assert.Equal(CommandErrorCode.ExecutionFailed, fixture.Processor.WaitFrames(1).Error.Code);
		fixture.Processor.Insert("add 0");
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 0, 2, 3, 4 }, fixture.Seen);
	}

	[Fact]
	public void CallbackFailureOnLastCommandReleasesSequenceAndInvalidatesToken()
	{
		using var fixture = new Fixture();
		fixture.Processor.Enqueue("add 1");
		CommandSuspension token = default;
		Assert.Throws<InvalidOperationException>(() => fixture.Processor.Update(_ =>
		{
			token = Suspend(fixture.Processor);
			throw new InvalidOperationException();
		}));
		Assert.False(fixture.Processor.Resume(token));
		Assert.Equal(CommandErrorCode.ExecutionFailed, fixture.Processor.Suspend(out _).Error.Code);
		fixture.Processor.Insert("add 2");
		fixture.Processor.Update();
		Assert.Equal(new[] { 1, 2 }, fixture.Seen);
	}

	[Fact]
	public void ThrowingHandlerPreservesItsWaitAndDoesNotBlockIndependentWork()
	{
		using var fixture = new Fixture();
		using var broken = fixture.Registry.RegisterMethod(new("broken", "", Array.Empty<CommandParameter>()), _ =>
		{
			fixture.Processor.WaitFrames(2);
			throw new InvalidOperationException("Handler failed after requesting wait.");
		});
		fixture.Processor.Enqueue("broken; add 1");
		fixture.Processor.Enqueue("add 2");
		var results = new List<CommandResult>();
		fixture.Processor.Update(results.Add);
		Assert.False(results[0].IsSuccess);
		Assert.Equal(new[] { 2 }, fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 2 }, fixture.Seen);
		fixture.Processor.Update();
		Assert.Equal(new[] { 2, 1 }, fixture.Seen);
	}

	private static CommandSuspension Suspend(CommandProcessor processor)
	{
		Assert.True(processor.Suspend(out var token).IsSuccess);
		return token;
	}

	private sealed class Fixture : IDisposable
	{
		internal CommandRegistry Registry { get; } = new();
		internal CommandProcessor Processor { get; }
		internal List<int> Seen { get; } = new();
		private readonly IDisposable _add;
		private readonly IDisposable _wait;

		internal Fixture()
		{
			Processor = new CommandProcessor(Registry);
			_add = Registry.Register(Info(), a => new Add(a.Get<int>(0)), new Handler(c =>
			{
				Seen.Add(c.Value);
				return CommandResult.Ok();
			}));
			_wait = Registry.RegisterMethod(new("wait", "", new[] { new CommandParameter("frames", typeof(int)) }),
				a => Processor.WaitFrames(a.Get<int>(0)));
		}

		public void Dispose()
		{
			_wait.Dispose();
			_add.Dispose();
		}
	}
}
