# Zero-allocation contract

The guarantee covers repeated `Enqueue`, text and prepared `Insert`, and `Update` on
the same processor, including frame waits and external suspension. Warm up by running
the intended workload through completion, including any delayed continuations. Use
prebuilt input strings, cached delegates and allocation-free handlers and callbacks.

| What can grow | What to exercise during warmup |
|---|---|
| Execution queue and sequence storage | Peak simultaneous calls and independent sequences, including suspended tails and nested insertions |
| External suspensions | Peak simultaneous outstanding suspension tokens, including trailing waits during callbacks |
| Typed queues | Each concrete command type and its largest pending batch |
| String preparation and token pool | Largest script, tokens per call and peak simultaneous rentals for each power-of-two array size |
| Parsed argument values | Largest number of explicitly supplied arguments in a single valid text or prepared call during `Update` |
| Decoding scratch space | Longest quoted name or argument that needs decoding for lookup or conversion |

`initialCapacity` (default 128) sizes the shared execution queue and text staging
buffers. Each concrete command type gets a separate queue on its first typed
`Enqueue<TCommand>`. These queues start with `initialTypedCapacity` slots (default 4)
and retain their grown capacity for the lifetime of the processor.

Keep the per-type capacity small when most types are used rarely. For frequent
bursts of a single type, set it to the expected batch size to avoid repeated growth
during warmup. For example, reserve 128 slots for each command type on first use.

```csharp
var processor = new CommandProcessor(registry, initialCapacity: 128, initialTypedCapacity: 128);
```

Both capacities accept zero and grow on demand. Sequence storage grows independently.
One script containing 128 calls uses one sequence, whereas 128 separate submissions
use 128 sequences.

Setup, first-use caches, buffer growth, creating input strings or public tokenizer
results, explicit string formatting and exceptions are outside the guarantee.
Warm up with test handlers if executing real commands would change game state.

See the [benchmark guide](../Tests/Benchmarks/README.md) to measure allocations and execution time.
