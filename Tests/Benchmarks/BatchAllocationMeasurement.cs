using System;

namespace Varcom.Benchmarks;

internal static class BatchAllocationMeasurement
{
	internal static void Run()
	{
		Console.WriteLine("ProcessorCount,Method,BatchSize,Batches,AllocatedBytes");
		foreach (var size in new[] { 1, 32, 64, 128, 256, 512, 1024, 4096 })
		{
			var pipeline = new PipelineBenchmarks { BatchSize = size };
			pipeline.Setup();
			try
			{
				Measure(size, pipeline.TypedSmall);
				Measure(size, pipeline.TextIndividual);
				Measure(size, pipeline.PreparedIndividual);
				Measure(size, pipeline.TextSequence);
				Measure(size, pipeline.PreparedSequence);
				Measure(size, pipeline.InsertTextSequence);
				Measure(size, pipeline.InsertPreparedSequence);
			}
			finally
			{
				pipeline.Cleanup();
			}
		}
	}

	private static void Measure(int size, Func<long> run)
	{
		const int batches = 100;
		long previous = 0;
		for (var i = 0; i < 50; i++) previous = run();

		var before = GC.GetAllocatedBytesForCurrentThread();
		var valid = true;
		for (var i = 0; i < batches; i++)
		{
			var current = run();
			valid &= current - previous == size;
			previous = current;
		}

		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		if (!valid) throw new InvalidOperationException($"Unexpected work in {run.Method.Name}.");
		Console.WriteLine($"{Environment.ProcessorCount},{run.Method.Name},{size},{batches},{allocated}");
	}
}
