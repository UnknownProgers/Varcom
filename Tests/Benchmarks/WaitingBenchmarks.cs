using System;
using BenchmarkDotNet.Attributes;
using Varcom.Contracts;

namespace Varcom.Benchmarks;

[MemoryDiagnoser]
public class WaitingBenchmarks
{
	private CommandProcessor _processor = null!;
	private CommandSuspension[] _tokens = null!;
	private CommandInvocation _ready;
	private IDisposable _pauseRegistration = null!;
	private IDisposable _tailRegistration = null!;
	private IDisposable _readyRegistration = null!;
	private long _readyCalls;
	private int _tails;

	public static int[] Counts => [0, 100, 1000, 10000, 50000];
	[ParamsSource(nameof(Counts))] public int Waiting { get; set; }

	[GlobalSetup]
	public void Setup()
	{
		var registry = new CommandRegistry();
		_processor = new CommandProcessor(registry);
		_tokens = new CommandSuspension[Waiting];
		var suspended = 0;
		_pauseRegistration = registry.RegisterMethod(new("pause", "", []),
			_ => _processor.Suspend(out _tokens[suspended++]));
		_tailRegistration = registry.RegisterMethod(new("tail", "", []), _ =>
		{
			_tails++;
			return CommandResult.Ok();
		});
		_readyRegistration = registry.RegisterMethod(new("ready", "", []), _ =>
		{
			_readyCalls++;
			return CommandResult.Ok();
		});

		_ready = BenchmarkInput.Prepare("ready");
		CommandInvocation[] script = [BenchmarkInput.Prepare("pause"), BenchmarkInput.Prepare("tail")];
		for (var i = 0; i < Waiting; i++) _processor.Enqueue(script);
		_processor.Update();
		if (suspended != Waiting || IdleUpdate() != 0 || ReadyBehindWaits() != 1 || _tails != 0)
			throw new InvalidOperationException("Failed to prepare independently suspended sequences.");
	}

	[Benchmark]
	public int IdleUpdate()
	{
		_processor.Update();
		return _tails;
	}

	[Benchmark]
	public long ReadyBehindWaits()
	{
		_processor.Enqueue(_ready);
		_processor.Update();
		return _readyCalls;
	}

	[GlobalCleanup]
	public void Cleanup()
	{
		if (_tails != 0) throw new InvalidOperationException("Suspended work ran before resume.");
		foreach (var token in _tokens)
			if (!_processor.Resume(token)) throw new InvalidOperationException("Lost suspension.");
		_processor.Update();
		if (_tails != Waiting) throw new InvalidOperationException("Missing continuation.");

		_pauseRegistration.Dispose();
		_tailRegistration.Dispose();
		_readyRegistration.Dispose();
	}
}
