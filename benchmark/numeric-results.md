# Numeric contracts and performance

## Results

The comparison uses the Release runtime from `ae5e8f6` and the unified
`Number` implementation. The largest improvements are in mixed numeric
classification, `Number.isInteger` and the generated host call with a dynamic
argument. A direct call to `step(x)` with a known floating-point argument
takes 4.988 ns per iteration. Fields and narrow integers are the largest
slowdowns in this run at 5.3% each. No workload allocated more managed
memory than the baseline.

| Probe | Workload | Before ns/op | After ns/op | Paired time change | Before B/call | After B/call |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| `isDouble` | All inputs are float64 | 1.108 | 1.095 | +0.3% | 0 | 0 |
| `isNumeric` | Random float64, int64 and uint64 values | 11.792 | 1.067 | -91.0% | 0 | 0 |
| `heterogeneous` | Half numeric, half null or Boolean | 12.355 | 1.044 | -91.3% | 0 | 0 |
| `integerTest` | Number.isInteger on integral doubles | 43.765 | 2.220 | -95.1% | 0 | 0 |
| `direct` | step(i + 0.5) with a known operand | 16.959 | 4.988 | -71.6% | 0 | 0 |
| `checked` | step(items[i]) with a dynamic operand | 18.525 | 7.453 | -58.0% | 0 | 0 |
| `exact` | Increment int64 above 2^53 | 17.002 | 14.444 | -14.3% | 0 | 0 |
| `host` | Generated host call with known arguments | 0.649 | 0.669 | +3.1% | 0 | 0 |
| `hostDynamic` | Same host call with dynamic int8 input | 30.967 | 2.634 | -91.5% | 0 | 0 |
| `mixed` | Mixed numeric array elements plus 0.5 | 13.035 | 10.239 | -22.1% | 0 | 0 |
| `fields` | Increment a Number field | 2.392 | 2.507 | +5.3% | 104 | 104 |
| `integer` | Sum an int32 loop counter | 0.394 | 0.394 | +1.0% | 0 | 0 |
| `narrow` | Double a uint8 with a uint16 result | 0.527 | 0.555 | +5.3% | 0 | 0 |
| `packed` | Write and sum Int32Array elements | 0.589 | 0.581 | -1.4% | 0 | 0 |

Each time column gives the median of seven processes. The change column
gives the median of the seven paired percentage changes. Lower times are
better. The two statistics can differ slightly, including in sign for
near-ties. The measurements are specific to these inputs and this machine.
The allocation columns cover one invocation of 32,768 iterations. The field
case creates a single object for the entire invocation.

## What was compared

The [probe](NumericProbe.cs) and a standalone baseline run were built before
the runtime edits. The final comparison reused the saved baseline DLL and ran
both engines with the same benchmark executable. All 14 result checks matched
the original run across all seven pairs. All cases use identical data. Two
script expressions depend on the capabilities of the loaded runtime.

- `isDouble`, `isNumeric` and `heterogeneous` measure the same membership
  test on three distributions. The baseline evaluates
  `x is Number || typeof x == 'int64' || typeof x == 'uint64'`. The candidate
  evaluates `Number.isNumeric(x)`. The timings include the script expression
  and array access. They do not isolate a single CPU instruction.
- `exact` starts at `9007199254740993L`. The baseline uses an `int64` parameter
  and `x + 1L`. The candidate uses a `Number` parameter and `x + 1`. Both must
  return an int64 difference of 32,768. The comparison measures equivalent
  tasks with different signatures.

`direct` and `checked` use the same `func step(Number x) Number { return x + 1; }`
on both runtimes. `hostDynamic` changes the third argument of
`NumericHost.mix(double, int, sbyte)` from a proven value to an array read.
The compiler can validate that argument after evaluation and invoke the
single generated export directly. Weak conversions, overloads and custom
adapters retain their dispatch rules.

## Reproduction

The measurement ran on Windows x64 build 28000, Intel Core i7-13700KF,
.NET SDK 11.0.101 and .NET runtime 10.0.16. The script alternates process
order and the probe pins each process to its first allowed CPU. Each case
warms up for at least 20 ms and reports the median of seven timed batches.
Allocations use 16 invocations per sample. Every batch checks its sum.
The seeded data use `Random(42)`. Run from the repository root with other
builds and tests idle.

```powershell
git worktree add --detach ../AuroraScript-numeric-baseline ae5e8f6
dotnet build ../AuroraScript-numeric-baseline/src/AuroraScript.csproj -c Release -f net10.0 -p:GeneratePackageOnBuild=false
dotnet build benchmark/Benchmark.csproj -c Release -p:GeneratePackageOnBuild=false
$env:DOTNET_TieredCompilation = '0'
./benchmark/CompareDatum.ps1 -Numeric -Pairs 7 -Baseline ../AuroraScript-numeric-baseline/src/bin/Release/net10.0/AuroraScript.dll
```

The comparator fails on unequal results, increased median allocation or
a paired slowdown above 10%. It prints the directory containing the raw
JSON Lines samples for both engines.

## Two-argument addition

This separate comparison starts with the unified numeric runtime before
two-argument inlining. Both binaries compile the same `{ return a + b; }`
body in `OnlyRun` mode. Each invocation sums 32,768 results with a checked
total of 536,887,296. The direct cases call `foo(i, 1)`. The array cases
call `foo(items[i], 1)` with the same `int32` values read from a dynamic
`Array`. Times include loop and accumulator work. The table reports
medians over seven alternating pairs, with the median of the paired
percentage changes. All six cases measured 0 B per invocation on both builds.

| Parameters | Input | Before ns/op | After ns/op | Paired time change |
| --- | --- | ---: | ---: | ---: |
| `a, b` | Direct | 16.335 | 4.685 | −71.2% |
| `Number a, Number b` | Direct | 18.279 | 4.606 | −73.5% |
| `int32 a, int32 b` | Direct | 20.556 | 4.701 | −77.0% |
| `a, b` | Array | 16.730 | 6.372 | −61.9% |
| `Number a, Number b` | Array | 18.555 | 6.628 | −64.2% |
| `int32 a, int32 b` | Array | 20.515 | 6.093 | −70.4% |

The compiler checks the target before substituting an eligible local
module function. Two known `int32` values use an IL `add` with a
`float64` result. Dynamic operands retain the argument checks and exact
integer dispatch required by their contracts. A changed target uses
the normal call. These measurements apply to the specified inputs.

`ExpressionBodyTests` checks the same IL opcodes and method calls for
`=> a + b;` and the block form. Use `--expression-probe` to run the six
cases with expression bodies on a compiler that supports them.

```powershell
$env:DOTNET_TieredCompilation = '0'
./benchmark/CompareDatum.ps1 -Binary -Baseline artifacts/expr-body/before.dll -Pairs 7
dotnet benchmark/bin/Release/net10.0/Benchmark.dll --expression-probe
```
