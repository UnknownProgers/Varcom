using System;
using BenchmarkDotNet.Attributes;
using Varcom.Generated.Assembly_Benchmarks;

namespace Varcom.Benchmarks;

// Include processor construction and first-use growth. Registrations outlive each processor.
[MemoryDiagnoser]
public class TypedCapacityBenchmarks
{
	private CommandRegistry _registry = null!;
	private readonly SmallHandler _small = new();
	private readonly LargeHandler _large = new();
	private readonly Payload128Handler _wide = new();
	private readonly SmallCommand _smallCommand = new(1);
	private readonly LargeCommand _largeCommand = new(1, 2, 3, 4, 5, 6, 7, 8, "stable");
	private readonly Payload128Command _wideCommand = default(Payload128Command) with { A = 1 };
	private IDisposable _smallRegistration = null!;
	private IDisposable _largeRegistration = null!;
	private IDisposable _wideRegistration = null!;

	public static int[] Capacities => [4, 128];
	[ParamsSource(nameof(Capacities))] public int TypedCapacity { get; set; }

	[GlobalSetup]
	public void Setup()
	{
		_registry = new CommandRegistry();
		_smallRegistration = _registry.Register(_small);
		_largeRegistration = _registry.Register(_large);
		_wideRegistration = _registry.Register(_wide);
		OnePerType();
		if (_small.Sum != 1 || _large.Sum != 1 || _wide.Sum != 1 || SingleTypeBurst() != 129)
			throw new InvalidOperationException("Unexpected first batch.");
	}

	[Benchmark]
	public long OnePerType()
	{
		var processor = new CommandProcessor(_registry, 128, TypedCapacity);
		processor.Enqueue(in _smallCommand);
		processor.Enqueue(in _largeCommand);
		processor.Enqueue(in _wideCommand);
		processor.Update();
		return _small.Sum + _large.Sum + _wide.Sum;
	}

	[Benchmark]
	public long SingleTypeBurst()
	{
		var processor = new CommandProcessor(_registry, 128, TypedCapacity);
		for (var i = 0; i < 128; i++) processor.Enqueue(in _wideCommand);
		processor.Update();
		return _wide.Sum;
	}

	[GlobalCleanup]
	public void Cleanup()
	{
		_smallRegistration.Dispose();
		_largeRegistration.Dispose();
		_wideRegistration.Dispose();
	}
}
