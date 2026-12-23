# Host method resolution

```powershell
dotnet build benchmark/Benchmark.csproj -c Release -p:GeneratePackageOnBuild=false
dotnet benchmark/bin/Release/net10.0/Benchmark.dll --filter '*HostMethodBenchmarks*' --inProcess --affinity 1 --warmupCount 5 --iterationCount 7 --iterationTime 200
```

Each batch replays the same 4,096 seeded choices among 1, 64 or 256 exports.
Setup creates one reusable `ScriptMethodSymbol` and one domain-bound `ScriptMethod`
per export. It checks the resolved closures and results before measurement.
The bind benchmarks create new bindings from names or warmed symbols and store
them in a preallocated array. The resolve benchmarks call the private resolvers
via `UnsafeAccessor`. The execute and invoke benchmarks include context rental,
invocation of a short script and result consumption. `InvokeBoundWithContext`
reuses an exclusive context. Times and allocations are per call.
Run without concurrent builds or tests. If the in-process job shows inconsistent
timings across cases, repeat in a fresh process with `DOTNET_TieredCompilation=0`
and keep the JIT setting identical for both sides of each comparison.

# Host context reuse

Use the same Release DLL capture and benchmark build as in the next section.
The baseline must support `ScriptMethodSymbol` and `BindMethod`.

```powershell
./benchmark/CompareDatum.ps1 -ContextPool -Baseline artifacts/datum-before.dll
```

Each process measures a shared domain running a pure echo function on one
thread and then four threads. `Execute` uses a symbol, `Bound` uses a bound method,
and `Exclusive` gives each thread its own context. The single-thread run also
measures a detached closure, alternating domains and a synchronous host callback
that calls the bound method again. Every batch verifies its result.

The probe rotates case order, warms up ten batches and measures nine batches of
40,000 calls per worker with four threads or 120,000 with one. It reports the
median time per call across worker batches, excluding the start barrier, and
the maximum managed bytes per call across those batches. On Windows it uses
processor mask `0x55` when available and the first allowed CPU for one thread.
Run without concurrent builds or tests. Repeat with `DOTNET_TieredCompilation=0`
to check sensitivity to JIT decisions.

# Datum runtime comparison

Build the benchmark once for the candidate. Supply an existing Release net10.0
baseline DLL with the same public API. To capture a baseline, run the first three
commands **before editing the runtime** and keep that copy for later comparisons.

```powershell
dotnet build src/AuroraScript.csproj -c Release -f net10.0 -p:GeneratePackageOnBuild=false
New-Item -ItemType Directory -Force artifacts
Copy-Item src/bin/Release/net10.0/AuroraScript.dll artifacts/datum-before.dll
# After editing the runtime
dotnet build benchmark -c Release -p:GeneratePackageOnBuild=false
./benchmark/CompareDatum.ps1 -Baseline artifacts/datum-before.dll
```

Add `-ScriptTypes` to compare dynamic and declared reads, writes, construction
and calls across field layouts. `dynamicRelay` passes dynamic fields through typed locals and parameters to an array literal. `packedCreate` stores shared and fresh arrays in a typed object. `checkedCall` measures dynamic inputs to a declared native signature, `branchRelay` tests conditional assignments, and `temporaryRead` measures immediate reads and destructuring of literals. `mapReceiver` measures two writes to a shared HashMap per iteration. Allocation samples use 16 calls each, independently of the adaptive timing batch. The probe selects the initializer syntax supported
by the loaded engine. Keep the same JIT settings for both processes.

The probe loads each DLL in a fresh process, alternates the order for five pairs
and pins to the first allowed CPU on Windows. Each workload warms up, validates
results and measures seven batches of 32,768-element operations. The report shows
median ns per element, median paired time change and bytes allocated per invocation.
`MixedThenFill` includes both the randomized mixed copy and the numeric fill.
`CreateNumber` assigns a whole struct. `ReuseNumber` uses
`ScriptDatum.WriteAsNumber(ref slot, value)` on existing Number slots.

## Numeric contracts

Use the baseline capture and candidate build above, then run the [numeric probe](numeric-results.md).

```powershell
$env:DOTNET_TieredCompilation = '0'
./benchmark/CompareDatum.ps1 -Numeric -Baseline artifacts/datum-before.dll -Pairs 7
```

The probe checks 14 workloads covering tag tests, numeric calls, arithmetic, native
parameters, fields and packed arrays. It verifies every batch against its expected
result and rejects unequal workloads, allocation growth or a paired slowdown
above the configured limit.

For the six [two-argument addition cases](numeric-results.md#two-argument-addition),
supply a baseline built with unified numeric support and use `-Binary`.
Run `dotnet benchmark/bin/Release/net10.0/Benchmark.dll --expression-probe`
to check the same inputs with named expression bodies.

## Script call frames

Use the same DLL capture and benchmark build above. Both binaries must support
`BindMethod` and the same internal frame and native callback APIs.

```powershell
./benchmark/CompareDatum.ps1 -CallFrames -Baseline artifacts/datum-before.dll
```

Each case performs 128 operations per invocation. Times are per operation.
Allocation figures are per invocation, including all 128 operations. The probe
runs with script stack tracing enabled (`trace`) and disabled (`plain`). It warms
up all cases together for at least 500 ms, rotates their order over nine rounds
of 512 invocations, checks the results and reports median time and maximum
allocated bytes across rounds.

* `local`, `closure`, `imported` and `recurse` measure script loops or recursion,
  including the amortized host entry and result checks.
* `frames` pushes 128 closures and unwinds them in one operation. `cold` includes
  creating a new context and growing its frame array. `after` reuses a context
  that has already restored user state.
* `change` writes user state between each push and pop. `native` invokes a cached
  native callback on a detached root.

## Argument dispatch

```powershell
./benchmark/CompareDatum.ps1 -Dispatch -Baseline artifacts/datum-before.dll
```

This probe uses the call frame measurement loop with 128 calls per batch.
Each case invokes a prebuilt closure on a reusable context. The timed loop
includes a delegate call and result accumulation. It excludes method lookup
and context rental. Compare the same case across builds.

* `fixedN` calls the matching internal entry with N arguments. `missing` supplies
  one argument to a two-parameter entry and `extra` supplies two to a unary entry.
* `spanN` calls a span delegate through a fixed entry.
* `clrN`, `clr-missing` and `clr-extra` use the public `InvokeClr` path with
  prebuilt arguments. Use `-ContextPool` to include host lookup and rental, and
  `-CallFrames` to measure calls from compiled scripts.

## Reading CompareDatum results

The script fails if median allocation increases or the median paired
slowdown exceeds `-LimitPercent` (default 10). Use `-Pairs` for longer runs.
Avoid concurrent builds and tests. Repeat unexpected results on an idle machine
and check both default JIT settings and `DOTNET_TieredCompilation=0` before
attributing a change to the runtime. Raw samples stay under `artifacts/datum-*`.

# Plain NativeType and IDynamicExtensible

The [native composition probe](native-composition/README.md) compares instance
size, reference round trips, typed calls and optional dynamic properties with
a ScriptObject host. Its executable is separate so the Datum comparison above
can still load a baseline runtime without the new host APIs.

# Array native benchmarks

```powershell
dotnet build benchmark/Benchmark.csproj -c Release
dotnet benchmark/bin/Release/net10.0/Benchmark.dll --array-compare
dotnet benchmark/bin/Release/net10.0/Benchmark.dll --filter '*ArrayBenchmarks*' --inProcess --affinity 1 --warmupCount 6 --iterationCount 10 --iterationTime 300
```

Setup validates results before measurement and writes `array-bench.dll` in the
benchmark output directory. Each invocation performs 2,048 script operations;
inputs and reusable arrays are prepared outside measurement. Creation benchmarks
necessarily allocate arrays. The quick probe warms for two seconds before sampling.
Do not run measurements alongside builds or tests.

For compiler-only paired comparisons on one runtime:

```powershell
dotnet benchmark/bin/Release/net10.0/Benchmark.dll --array-ab BASELINE/array-bench.dll OPTIMIZED/array-bench.dll
```

This loads both already-compiled workloads, validates them, warms both for three
seconds, and alternates 15 samples on the same thread (CPU 0 on Windows). It isolates
emitted-code differences; it does not compare two different runtime implementations.
Use separate binary snapshots with in-process BenchmarkDotNet for runtime A/B tests,
so BenchmarkDotNet does not rebuild an old snapshot against current sources.

See [array-optimization-results.md](array-optimization-results.md) for retained
changes, measurements and limitations.

# Compiler build benchmarks

```powershell
dotnet build examples/Examples.csproj -c Release
dotnet examples/bin/Release/net10.0/Examples.dll --compile-benchmark
dotnet build benchmark/Benchmark.csproj -c Release
dotnet benchmark/bin/Release/net10.0/Benchmark.dll --profile-examples examples/bin/Release/net10.0/Examples.dll
```

The example probe retains its normal Persistence configuration, including PE
serialization, writing `123.dll` in the working directory, and assembly loading.
It skips script execution. Run 0 measures the first build after engine setup;
runs 8-15 provide warmed full builds, not incremental or cached compilations.
Allocation totals include all compiler worker threads. Run separate processes
for cold samples and avoid simultaneous builds, tests, or example executions.

The diagnostic probe separates source discovery, parsing/linking, binding/plans,
and per-module type analysis. It does not emit code or measure the full build;
its phase timings must not be added to end-to-end measurements. It reads the
example host configuration and redirects its file/memory overlay to the supplied
assembly's `tests` directory.

See [compilation-results.md](compilation-results.md) for the optimization results.

# String / numeric formatting benchmarks

Run from the repository root, in Release mode:

```powershell
dotnet run --project benchmark/Benchmark.csproj -c Release -- --string-smoke
dotnet run --project benchmark/Benchmark.csproj -c Release -- --string-compare
dotnet run --project benchmark/Benchmark.csproj -c Release -- --filter '*StringBenchmarks*' --warmupCount 3 --iterationCount 3 --iterationTime 200
```

`--string-smoke` verifies every workload's output without reporting timings.
`--string-compare` is a same-machine A/B probe: 24 warmups, nine samples in
alternating order, and 50 script invocations per sample. It reports median time
and allocations per operation, not compilation time. BenchmarkDotNet supplies
the statistical and memory-diagnostic run. Do not run benchmarks alongside tests
or builds, and do not use wall-clock thresholds as correctness assertions.

Each invocation performs 10,000 operations with runtime inputs. Host arguments
and the compiled domain are created before measurement; the returned value is
consumed. Per-operation allocation includes the amortized domain entry overhead
(approximately 0.012 B/op), so a zero-allocation search may report a tiny nonzero
number in the fast probe.

The cases cover Int32 and Number substring indices, dynamic dispatch, an ordinal
search, `trim().toLowerCase()`, the historical WordToHex implementation, and exact
Int64/UInt64 hexadecimal formatting beyond double's exact range. Eight additional
workloads compare native and dynamic literal replacement, padding, split, and
`matchAll`. The latter retains a Datum result; split and regex results necessarily
allocate their result arrays and match metadata.

Important semantic boundaries:

- `substring`'s second parameter remains an **end** index. Native exports take
  `int`; unconstrained Number indices currently fall back to the compatibility
  callback. This is a known performance regression relative to the former double
  bridge, not a speedup. No unsafe narrowing or duplicated exported bridges are used.
- String length bounds and non-negative bit masks preserve Int32 storage where
  proved safe. WordToHex's byte and literal radix now call `FormatString(int, int)`.
- Numeric formatting shares `NativeType` metadata with String. Its radix
  parameter is `int`; Int64/UInt64 receivers never pass through double. Only base
  16 selects hexadecimal, as in the existing limited Number API.
- The benchmark validates the existing unusual WordToHex output `7531`, not a
  rewritten MD5 algorithm. It does not claim to eliminate the output strings.

`PerfBenchExampleTests` now follow the example's `Env.elapsedMs()` API. Deterministic
statistics tests lexically shadow Env with a test-only clock object; a separate
integration test uses the real built-in Env. Production Env is neither replaced
nor made mutable, and timing values are not used as correctness thresholds here.

## Measurement snapshot (2026-09-05)

Windows 11, Xeon W-2235, .NET SDK 10.0.400 / runtime 10.0.11, Release.
The same A/B probe was built against an isolated archive of `4279e358` and the
working implementation. These are representative medians, not statistical
speedup guarantees; small timing changes should be treated as noise.

| Workload | `4279e358` ns/op | Current ns/op | Current B/op |
| --- | ---: | ---: | ---: |
| SubstringInt | 16.886 | 14.738 | 40.012 |
| SubstringNumber | 15.707 | 108.643 | 40.013 |
| ContainsNative | 103.907 | 8.216 | 0.012 |
| ChainNative | 212.681 | 77.981 | 96.012 |
| WordToHex | 240.001 | 235.113 | 448.012 |

The clear gains are search and chained primitive calls. WordToHex has cleaner IL,
but this measurement does not establish a meaningful speedup; its 448 B/op output
allocation is unchanged. Number substring indices regress after removing the
double bridge, as noted above. Safe guarded narrowing remains future work.

A separate successful BenchmarkDotNet ShortRun executed the original ten workloads,
without concurrent tests/builds. It measured 12.640 ns / 40 B for SubstringInt,
9.010 ns / 0 B for ContainsNative, 58.220 ns / 96 B for ChainNative, and
202.523 ns / 448 B for WordToHex. Int64/UInt64 hexadecimal formatting measured
30.792 / 29.483 ns, each allocating only its 56-byte result string. The short
three-sample run has wide confidence intervals on several timings; consult the
generated `BenchmarkDotNet.Artifacts/results` reports before drawing precise
timing conclusions.

Before the subsequent factory and PERF_BENCH fixes, String-instance regression results were:
net8 had 908 passes and 4 known PERF_BENCH failures; net9/net10 each had 1016
passes and the same 6 known PERF_BENCH failures. Language services had 150 passes.
Tests cover native signature selection, integer locals, exact 64-bit boundaries,
negative zero, culture behavior, dynamic fallbacks, and all three compilation modes.
String completion also covers regex captures, callback reentrancy, pooled argument
cleanup after exceptions, and native/dynamic result-kind parity. Tests exposed and
fixed a pre-existing Regex-versus-Function tag check that prevented regex replacement.

The final String-completion suite (including the subsequently added no-op allocation
assertion) passed 6/8/8 cases on net8/net9/net10. All 18 benchmark outputs passed smoke
validation. A separate fast probe, without concurrent test/build workloads, measured:

| New workload | Native ns/op | Dynamic ns/op | Native B/op | Dynamic B/op |
| --- | ---: | ---: | ---: | ---: |
| Literal replace | 39.132 | 199.346 | 56.012 | 56.013 |
| Pad left | 13.329 | 182.017 | 64.012 | 64.014 |
| Split | 288.429 | 338.112 | 344.012 | 344.020 |
| Match all | 924.603 | 992.696 | 896.032 | 896.032 |

These compare current native and current dynamic paths, not a historical checkout.
Result allocations are essentially identical; dispatch savings matter most for small
operations. Regex processing and result construction dominate matchAll. The no-op
literal replace and padding cores separately passed a zero-managed-allocation assertion.
These short-probe medians are not statistical speedup guarantees.

## Final factory and receiver update

The two construction workloads bring the suite to 20 cases. String construction
and static members use NativeType; internal `NativeReceiver` declares primitive storage
and internal `ReceiverExport` identifies static Core methods exposed on primitive instances. The wrapper pool
and its configuration/API have been removed. Native construction reuses the raw
string; unknown receivers still permit dynamic dispatch and wrapper allocation.
Consequently, the earlier dynamic allocation snapshots above predate pool removal.
After its removal, the fast probe measured construction at 1.445 ns/op native and
157.532 ns/op dynamic, both 0.012 B/op (amortized domain entry overhead). Dynamic
contains measured 72.012 B/op versus 0.012 B/op native; native WordToHex remained
448.012 B/op. These remain short-probe observations, not timing guarantees.

Final regression: net8 passed 936 tests; net9/net10 passed 1049 each, with no
failures. Language services passed 150 tests. All 20 benchmark outputs passed the
final smoke run; the example and benchmark projects built without warnings/errors.
The old PERF_BENCH failures are resolved, retaining deterministic statistics assertions
and a separate integration check against the real built-in Env.elapsedMs().
