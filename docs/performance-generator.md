# Incremental generator checks

Measured on 2026-12-17 with .NET 8.0.34, SDK 8.0.134 and Roslyn 4.8.0 on Linux x64.
The test in `CommandMetadataGeneratorTests` reuses a driver, edits a separate syntax tree,
then changes a command name. It verifies all three cached source outputs after the unrelated
edit and checks that the new command name reaches both registration and metadata.

## Step tracking

Observed with one automatic module and ten commands, both on one owner and on separate
owners. Tracking was enabled separately from timing.

| Step | Same compilation | Unrelated method body edit |
|---|---|---|
| Varcom.Analysis | Cached | Modified |
| Varcom.ModuleAnalysis | Cached | Modified |
| Varcom.Registrations | Cached | Cached |
| Varcom.Metadata | Cached | Cached |
| Varcom.Modules | Cached | Unchanged |
| All three source outputs | Cached | Cached |

Unchanged means the step ran and produced an equivalent value. Cached means Roslyn
reused the previous result. The analysis steps still construct fresh objects, so the
driver can reuse all outputs while doing substantial work upstream. The tests allow
future optimizations to skip that work.

## Driver measurements

Each process ran 10, 100, 500 and 1000 owners with one integer command each, then
the same counts of methods on one owner. A second tree contained an unrelated method.
Each case used a fresh driver for the initial compilation, then reused it for runs with
identical input and runs replacing a numeric constant in the second tree. Only
`RunGenerators` was timed. Initial compilation, edits and output checks were excluded.
Generated file names and text matched across all versions. Each cell below shows
the two process medians after an edit, with three warmups and nine samples per process.
Versions ran in forward and reverse order. MB uses decimal units and counts allocations
on the calling thread only.

| Revision | 1000 owners (ms) | MB | 1000 methods on one owner (ms) | MB |
|---|---:|---:|---:|---:|
| 5d2f3b5 | 131.88 / 84.16 | 37.14 | 29.58 / 68.79 | 40.44 |
| 25efbea | 43.71 / 28.38 | 26.58 | 17.91 / 21.80 | 22.12 |
| 4274cc7 | 41.34 / 40.80 | 24.34 | 23.23 / 23.05 | 19.40 |

The final split reduced allocations in both workloads. It did not consistently improve
elapsed time relative to 25efbea. These synthetic driver runs do not predict IDE latency.
A future optimization could move value comparison ahead of aggregate declaration
analysis while preserving diagnostics and external symbol resolution.
