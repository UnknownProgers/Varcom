#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Varcom.Contracts;
using Varcom.Parsing;
using Varcom.Processing;

namespace Varcom;

/// <summary>A synchronous processor of independently waiting FIFO sequences. All operations belong to the host's game thread.</summary>
public sealed class CommandProcessor
{
	private readonly CommandRegistry _registry;
	private readonly ExecutionQueue _executionQueue;
	private readonly CommandTextPreparer _textPreparer;
	private readonly int _initialTypedCapacity;
	private readonly ArgumentBuffer _argumentBuffer = new();
	private readonly Dictionary<Type, ICommandBuffer> _commandBuffers = new();

	private bool _updating;
	private bool _stopSequence;
	private CommandSequence? _currentSequence;
	private CommandSequence? _updateBoundary;
	private bool _cancelCurrent;
	private ulong _frame;
	// Tokens contain only numbers. Only the processor owns the pending continuations.
	private static long _nextProcessorId;
	private readonly long _processorId = Interlocked.Increment(ref _nextProcessorId);
	private Dictionary<ulong, CommandSequence>? _suspensions;
	private ulong _suspensionGeneration;

	/// <summary>Sizes the execution queue and text staging buffers. Each typed queue starts with four slots.</summary>
	public CommandProcessor(CommandRegistry registry, int initialCapacity = 128)
		: this(registry, initialCapacity, initialTypedCapacity: 4)
	{
	}

	/// <summary>Sets independent starting capacities. All buffers grow on demand.</summary>
	/// <param name="registry">Registry used to resolve commands during Update.</param>
	/// <param name="initialCapacity">Starting capacity of the execution queue and text staging buffers.</param>
	/// <param name="initialTypedCapacity">Starting capacity per command type, allocated on its first typed Enqueue.</param>
	public CommandProcessor(CommandRegistry registry, int initialCapacity, int initialTypedCapacity)
	{
		ArgumentNullException.ThrowIfNull(registry);
		ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
		ArgumentOutOfRangeException.ThrowIfNegative(initialTypedCapacity);

		_registry = registry;
		_executionQueue = new ExecutionQueue(initialCapacity);
		_textPreparer = new CommandTextPreparer(initialCapacity);
		_initialTypedCapacity = initialTypedCapacity;
	}

	/// <summary>Counts pending work without allocating. Visits each live sequence once.</summary>
	public CommandQueueStats GetQueueStats()
	{
		var commands = 0;
		var sequences = 0;
		var suspended = 0;
		var delayed = 0;
		for (var sequence = _executionQueue.First; sequence != null; sequence = sequence.Next)
		{
			// Cancellation of the current sequence defers physical removal until its callback finishes.
			if (sequence.PendingCount == 0 || (_cancelCurrent && sequence == _currentSequence))
				continue;

			commands += sequence.PendingCount;
			sequences++;
			if (sequence.Suspended) suspended++;
			else if (sequence.WaitUntilFrame > _frame || sequence.ResumeFrame > _frame) delayed++;
		}

		return new CommandQueueStats(commands, sequences, suspended, delayed);
	}

	/// <summary>Extends the current sequence, or creates an independent sequence before pending work outside Update.</summary>
	public void Insert(CommandInvocation command)
	{
		_executionQueue.Insert(_currentSequence ?? _executionQueue.CreateSequence(insert: true), QueuedInvocation.FromText(command));
	}

	/// <summary>Inserts a batch in input order. The span is consumed synchronously and is never retained.</summary>
	public void Insert(ReadOnlySpan<CommandInvocation> commands)
	{
		if (commands.IsEmpty)
			return;

		var sequence = _currentSequence ?? _executionQueue.CreateSequence(insert: true);
		foreach (var command in commands)
			_executionQueue.Insert(sequence, QueuedInvocation.FromText(command));
	}

	/// <summary>Convenience text insertion. Only syntax is checked now; lookup and arguments are checked during Update.</summary>
	public CommandResult Insert(string commandText)
	{
		using var prepared = _textPreparer.Prepare(commandText);
		if (!prepared.Result.IsSuccess)
			return prepared.Result;

		var sequence = _currentSequence ?? _executionQueue.CreateSequence(insert: true);
		while (prepared.TryDequeue(out var command))
			_executionQueue.Insert(sequence, command);

		return CommandResult.Ok();
	}

	/// <summary>Tokenizes a sequence atomically. Success means accepted, not that commands are available or arguments valid.</summary>
	public CommandResult Enqueue(string commandLine)
	{
		using var prepared = _textPreparer.Prepare(commandLine);
		if (!prepared.Result.IsSuccess)
			return prepared.Result;

		var sequence = _executionQueue.CreateSequence();
		while (prepared.TryDequeue(out var command))
			_executionQueue.Enqueue(sequence, command);

		return CommandResult.Ok();
	}

	/// <summary>Creates a one-call sequence for late resolution.</summary>
	public void Enqueue(CommandInvocation command)
	{
		_executionQueue.Enqueue(_executionQueue.CreateSequence(), QueuedInvocation.FromText(command));
	}

	/// <summary>Creates one independent sequence of tokenized calls in input order.</summary>
	public void Enqueue(ReadOnlySpan<CommandInvocation> commands)
	{
		if (commands.IsEmpty)
			return;

		var sequence = _executionQueue.CreateSequence();
		foreach (var command in commands)
			_executionQueue.Enqueue(sequence, QueuedInvocation.FromText(command));
	}

	/// <summary>Creates a one-call typed sequence. Success means accepted, not executed.</summary>
	public CommandResult Enqueue<TCommand>(in TCommand command) where TCommand : struct, ICommand
	{
		var buffer = GetOrCreateBuffer<TCommand>();
		buffer.Add(in command);
		_executionQueue.Enqueue(_executionQueue.CreateSequence(), QueuedInvocation.FromTyped(buffer));
		return CommandResult.Ok();
	}

	/// <summary>Delays the current sequence until the Nth subsequent Update. Requires an executing command or callback.</summary>
	public CommandResult WaitFrames(long frames)
	{
		if (frames < 0)
			return CommandResult.Fail(CommandErrorCode.InvalidArguments, "Invalid frame delay.");

		var sequence = _currentSequence;
		if (sequence == null)
			return CommandResult.Fail(CommandErrorCode.ExecutionFailed, "No active command sequence.");

		if (sequence.Suspended || sequence.WaitUntilFrame > _frame)
			return CommandResult.Fail(CommandErrorCode.ExecutionFailed, "The sequence is already waiting.");

		if (frames == 0)
			return CommandResult.Ok();

		sequence.WaitUntilFrame = _frame + (ulong)frames;
		_stopSequence = true;

		return CommandResult.Ok();
	}

	/// <summary>Suspends the current sequence, leaving independently submitted sequences runnable.</summary>
	public CommandResult Suspend(out CommandSuspension suspension)
	{
		suspension = default;
		var sequence = _currentSequence;
		if (sequence == null)
			return CommandResult.Fail(CommandErrorCode.ExecutionFailed, "No active command sequence.");

		if (sequence.Suspended || sequence.WaitUntilFrame > _frame)
			return CommandResult.Fail(CommandErrorCode.ExecutionFailed, "The sequence is already waiting.");

		_suspensionGeneration = unchecked(_suspensionGeneration + 1);
		_suspensions ??= new Dictionary<ulong, CommandSequence>();
		_suspensions.Add(_suspensionGeneration, sequence);
		sequence.Generation = _suspensionGeneration;
		sequence.Suspended = true;
		_stopSequence = true;

		suspension = new CommandSuspension(_processorId, sequence.Generation);
		return CommandResult.Ok();
	}

	/// <summary>Signals one sequence. Its continuation runs on a subsequent Update, never inline.</summary>
	public bool Resume(CommandSuspension suspension)
	{
		if (!TryTakeSuspension(suspension, out var sequence))
			return false;

		sequence.Suspended = false;
		sequence.ResumeFrame = _frame + 1;
		return true;
	}

	/// <summary>Discards the suspended continuation without invoking completion callbacks for skipped calls.
	/// Returns false for default, foreign, resumed or expired tokens.</summary>
	public bool Cancel(CommandSuspension suspension)
	{
		if (!TryTakeSuspension(suspension, out var sequence))
			return false;

		if (sequence == _currentSequence)
		{
			// Keep the executing sequence valid until its callback finishes, including any later Insert calls.
			_cancelCurrent = true;
			return true;
		}

		if (sequence == _updateBoundary)
			_updateBoundary = sequence.Previous;
		Discard(sequence);
		return true;
	}

	private bool TryTakeSuspension(CommandSuspension suspension, [NotNullWhen(true)] out CommandSequence? sequence)
	{
		sequence = null;
		return suspension.ProcessorId == _processorId && _suspensions != null &&
		       _suspensions.Remove(suspension.Generation, out sequence);
	}

	private void Discard(CommandSequence sequence)
	{
		_executionQueue.DiscardPending(sequence);
		_executionQueue.Remove(sequence);
	}

	/// <summary>Discards all pending calls and waits without callbacks. The current call finishes normally.
	/// Registrations, buffer capacity and calls submitted after clearing are preserved.</summary>
	public void ClearPending()
	{
		_suspensions?.Clear();
		foreach (var pair in _commandBuffers)
			pair.Value.Clear();

		_executionQueue.ResetInsertion();
		// Keep the current node as the batch boundary so a subsequent Enqueue waits for the next Update.
		_updateBoundary = _currentSequence;
		var sequence = _executionQueue.First;
		while (sequence != null)
		{
			var next = sequence.Next;
			if (sequence == _currentSequence)
			{
				_executionQueue.DiscardPending(sequence);
				sequence.Suspended = false;
				sequence.WaitUntilFrame = 0;
				sequence.ResumeFrame = 0;
				_cancelCurrent = false;
				_stopSequence = false;
			}
			else
				Discard(sequence);

			sequence = next;
		}
	}

	/// <summary>
	/// Advances one frame and executes ready sequences in submission order. Handler Enqueue calls wait for the next Update.
	/// Callback exceptions preserve pending work and waits. Insert extends the current sequence.
	/// </summary>
	public void Update(Action<CommandResult>? onCompleted = null) => UpdateCore(0, onCompleted);

	/// <summary>Advances one frame and returns the number of attempted calls, including failures.
	/// When the positive limit is reached, the unfinished sequence moves behind other pending work.</summary>
	public int UpdateLimited(int maxCommands, Action<CommandResult>? onCompleted = null)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCommands);
		return UpdateCore(maxCommands, onCompleted);
	}

	/// <summary>Advances one frame with a positive soft time budget. Checks elapsed time after
	/// each attempted call and its callback. Returns the number of attempted calls.</summary>
	public int UpdateLimited(TimeSpan timeBudget, Action<CommandResult>? onCompleted = null) =>
		UpdateLimited(int.MaxValue, timeBudget, onCompleted);

	/// <summary>Advances one frame until either positive limit is reached. A running command
	/// and its callback always finish before the time check.</summary>
	public int UpdateLimited(int maxCommands, TimeSpan timeBudget, Action<CommandResult>? onCompleted = null)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCommands);
		ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeBudget, TimeSpan.Zero);
		return UpdateCore(maxCommands, onCompleted, timeBudget);
	}

	private int UpdateCore(int maxCommands, Action<CommandResult>? onCompleted, TimeSpan timeBudget = default)
	{
		if (_updating)
			throw new InvalidOperationException("Reentrant Update is not supported.");

		var timed = timeBudget > TimeSpan.Zero;
		var start = timed ? Stopwatch.GetTimestamp() : 0;
		var attempted = 0;
		_frame++;
		_updateBoundary = _executionQueue.Last;
		var sequence = _executionQueue.First;
		_executionQueue.ResetInsertion();
		_updating = true;

		try
		{
			while (sequence != null)
			{
				if (!sequence.Suspended && sequence.ResumeFrame <= _frame && sequence.WaitUntilFrame <= _frame)
				{
					_currentSequence = sequence;
					_stopSequence = false;
					while (sequence.Head >= 0 && !_stopSequence)
					{
						var invocation = _executionQueue.Dequeue(sequence);
						sequence.InsertionTail = -1;
						var result = Execute(invocation);
						onCompleted?.Invoke(result);
						if (maxCommands == 0) continue;
						attempted++;
						if (attempted == maxCommands || (timed && Stopwatch.GetElapsedTime(start) >= timeBudget))
						{
							// Yield only between calls. EndSequence in finally handles completion or cancellation.
							if (sequence.Head >= 0 && !_cancelCurrent)
								_executionQueue.MoveToEnd(sequence);
							return attempted;
						}
					}
				}

				// A handler may have cancelled the next sequence or the original batch boundary.
				var next = sequence == _updateBoundary ? null : sequence.Next;
				if (_currentSequence != null) EndSequence();
				sequence = next;
			}

			return attempted;
		}
		finally
		{
			EndSequence();
			_updateBoundary = null;
			_executionQueue.ResetInsertion();
			_updating = false;
		}
	}

	private void EndSequence()
	{
		var sequence = _currentSequence;
		_currentSequence = null;
		if (sequence == null) return;
		if (_cancelCurrent)
		{
			_cancelCurrent = false;
			Discard(sequence);
		}
		else if (sequence.Head < 0)
		{
			// A trailing suspension has no continuation, even if the callback threw.
			if (sequence.Suspended) _suspensions!.Remove(sequence.Generation);
			_executionQueue.Remove(sequence);
		}
	}

	private TypedCommandBuffer<TCommand> GetOrCreateBuffer<TCommand>() where TCommand : struct, ICommand
	{
		var type = typeof(TCommand);
		if (!_commandBuffers.TryGetValue(type, out var buffer))
		{
			buffer = new TypedCommandBuffer<TCommand>(_initialTypedCapacity);
			_commandBuffers.Add(type, buffer);
		}

		return (TypedCommandBuffer<TCommand>)buffer;
	}

	private CommandResult Execute(QueuedInvocation invocation)
	{
		try
		{
			return invocation.Execute(_registry, _argumentBuffer);
		}
		catch (Exception ex)
		{
			return CommandResult.FromException(ex);
		}
		finally
		{
			invocation.Release();
		}
	}
}
