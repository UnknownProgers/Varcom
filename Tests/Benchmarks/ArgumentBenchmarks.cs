using System;
using BenchmarkDotNet.Attributes;
using Varcom.Contracts;
using Varcom.Generated.Assembly_Benchmarks;

namespace Varcom.Benchmarks;

public enum ArgumentCase
{
	None, One, Quoted, Enum, Eight, Defaults, ThirtyTwo, Invalid, Missing, Extra
}

[MemoryDiagnoser]
public class ArgumentBenchmarks
{
	private CommandProcessor _processor = null!;
	private string _text = null!;
	private CommandInvocation _prepared;
	private IDisposable _registration = null!;
	private Action<CommandResult> _onResult = null!;
	private CommandErrorCode _error;
	private long _completed;

	[ParamsAllValues] public ArgumentCase Input { get; set; }

	[GlobalSetup]
	public void Setup()
	{
		var registry = new CommandRegistry();
		var owner = new BenchmarkOwner();
		_registration = registry.Register(owner);
		_processor = new CommandProcessor(registry);
		_onResult = result =>
		{
			_completed++;
			_error = result.Error.Code;
		};
		const string eight = " 1 2 3 4 5 6 7 8";
		(_text, int expected) = Input switch
		{
			ArgumentCase.None => ("ping", 1),
			ArgumentCase.One => ("one 1234", 1234),
			ArgumentCase.Quoted => ("one 1\"23\"4", 1234),
			ArgumentCase.Enum => ("day Friday", 5),
			ArgumentCase.Eight => ("many" + eight, 36),
			ArgumentCase.Defaults => ("many", 36),
			ArgumentCase.ThirtyTwo => ("wide" + eight + eight + eight + eight, 144),
			ArgumentCase.Invalid => ("many 1 2 3 4 5 6 7 bad", 0),
			ArgumentCase.Missing => ("one", 0),
			ArgumentCase.Extra => ("many" + eight + " 9", 0),
			_ => throw new ArgumentOutOfRangeException(nameof(Input))
		};
		_prepared = BenchmarkInput.Prepare(_text);
		var error = expected == 0 ? CommandErrorCode.InvalidArguments : CommandErrorCode.None;
		if (Text() != error || _completed != 1 || owner.Calls != expected ||
		    Prepared() != error || _completed != 2 || owner.Calls != 2 * expected)
			throw new InvalidOperationException($"Unexpected command result for {Input}.");
	}

	[Benchmark(Baseline = true)]
	public CommandErrorCode Text()
	{
		_processor.Enqueue(_text);
		_processor.Update(_onResult);
		return _error;
	}

	[Benchmark]
	public CommandErrorCode Prepared()
	{
		_processor.Enqueue(_prepared);
		_processor.Update(_onResult);
		return _error;
	}

	[GlobalCleanup]
	public void Cleanup() => _registration.Dispose();
}
