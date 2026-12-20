# NativeType instance costs

Two comparisons answer different questions. [Program.cs](Program.cs) runs three host models on the same engine. The [existing Datum probe](../README.md#datum-runtime-comparison) runs the same workload on two runtime DLLs. Both validate outputs before reporting measurements.

## Environment

Windows x64 build 28000, Intel Core i7-13700KF, SDK 11.0.101, .NET 10.0.16, Release, OnlyRun. Each process used the first allowed logical processor. Builds and tests were kept out of the measurement intervals. The baseline was built from `e0e612d883549f0aaece24d344f13fbb4f9bcc0c` before runtime changes. Its .NET 10 suite passed 2,055 tests. The candidate is the NativeType implementation in this working tree. SHA-256 identifies the measured binaries.

| Binary | SHA-256 |
|---|---|
| Baseline AuroraScript.dll | `611017798aeefa64d61c19dd20f2498004b0f41b3da1c2e2d30ba0bf4cd39ba6` |
| Candidate AuroraScript.dll | `c58d7f78734f8f50d0a85e58f8416e6b98189e315ae052abd801c0c8770e51a0` |
| Candidate hosting generator | `5faca6485bb4925a434550eba6c4b3a868fe1e39ce339eeed3f9b01e0c12ef97` |

## Instance size and first write

Each class has two double fields. The control is an ordinary CLR class. The other three use the generator. Construction stores instances in a preallocated reference array. For the first-write workload, preparation creates fresh objects and fills a script array outside the timer. The script adds `combo` to every eighth instance or every instance. The shape for this key has already been warmed. Totals add the measured creation and first-write allocations.

| Model | Creation ns | Creation B | First write B per touched instance | Average B at 12.5% | Total B at 100% |
|---|---:|---:|---:|---:|---:|
| Control | 6.54 | 32 | — | — | — |
| Legacy ScriptObject | 10.63 | 80 | 56 | 87 | 136 |
| Plain NativeType | 6.56 | 32 | — | — | — |
| NativeType with IDynamicExtensible | 7.09 | 40 | 88 | 51 | 128 |

The optional reference costs 8 B here. The initial container and two-slot array cost another 88 B at first use. At 12.5% use this averages 11 additional bytes per object. The advantage narrows as more objects receive an extension. Export a typed field for data needed on every instance. The measured `ScriptDatum` size was 16 B.

## Execution costs

Times are ns per loop iteration except for the separately measured domain entry. Both first-write rows divide by **all** 32,768 input objects. The other rows each measured **0 B per iteration** in the median sample. The benchmark measures current-thread managed allocations. Creating method values, growing storage, producing arrays of keys and serializing objects are outside those steady-state loops.

| Operation | Legacy | Plain | Extensible |
|---|---:|---:|---:|
| ToNativeDatum and reference identity check | 22.98 | 4.95 | 4.90 |
| One domain.Execute with identity return | 106.94 | 104.11 | 112.21 |
| Typed field update | 1.51 | 1.51 | 1.51 |
| Typed method | 1.51 | 1.51 | 1.51 |
| Chain of two typed methods | 1.89 | 1.89 | 1.89 |
| First write at 12.5% | 4.95 | — | 4.08 |
| First write at 100% | 37.47 | — | 34.64 |
| Existing combo read and sum | 13.65 | — | 16.08 |
| combo += 1 | 34.40 | — | 33.69 |
| Missing key read | 18.69 | — | 16.87 |

The extensible model took about 2.4 ns more per dynamic read hit on this machine. Domain lookup time depended on module order. Use the typed loop rows to assess direct access, and the entry row for a full host invocation. Persisted IL tests independently check direct field and method targets and exclude dynamic dispatch on the typed path.

[Process samples](measurements.csv) contain the seven-batch median for each operation, with tiered compilation disabled for all three models and the control. Each batch used 32,768 iterations. Creation had 32 warm-up batches to touch fresh GC segments. All other operations had six. The tables report the median of six fresh processes covering every order of the three host modules.

```powershell
dotnet build benchmark/native-composition -c Release -p:GeneratePackageOnBuild=false
$env:DOTNET_TieredCompilation = '0'
foreach ($order in 'Legacy Plain Extensible', 'Extensible Plain Legacy',
    'Plain Extensible Legacy', 'Legacy Extensible Plain',
    'Extensible Legacy Plain', 'Plain Legacy Extensible') {
    $modules = $order.Split(' ')
    dotnet benchmark/native-composition/bin/Release/net10.0/NativeComposition.dll @modules
}
```

## Existing workload regression check

[Paired samples](comparison.csv) contain all 11 baseline and candidate process pairs for each suite and JIT setting. The script alternates process order. Times are ns per operation and bytes are per whole invocation. Each reported change is the median of the paired percentage changes. This can differ from the ratio of separate time medians.

| JIT | Suite | Passed | Largest paired slowdown | Any median allocation increase |
|---|---|---:|---|---|
| Default | Datum | 9/9 | ArrayRead +1.1% | No |
| Default | Script types | 15/15 | dynamicCreate +9.7% | No |
| Tiered compilation off | Datum | 9/9 | ArrayRead +4.7% | No |
| Tiered compilation off | Script types | 15/15 | typedUpdate +2.0% | No |

Default-JIT `dynamicCreate` was close to the repository's 10% threshold. Its time medians were 63.860 and 64.911 ns, and both allocated 3,932,160 B per call. With tiered compilation off, the paired change was −3.8%. Process-to-process variation is large enough to warrant repeating this workload on the target machine.

Capture the baseline as described in the [benchmark instructions](../README.md#datum-runtime-comparison). Start a fresh PowerShell process with default JIT settings and run the suites sequentially.

```powershell
dotnet build benchmark/Benchmark.csproj -c Release -p:GeneratePackageOnBuild=false
./benchmark/CompareDatum.ps1 -Baseline artifacts/datum-before.dll -Pairs 11 -ScriptTypes
./benchmark/CompareDatum.ps1 -Baseline artifacts/datum-before.dll -Pairs 11
$env:DOTNET_TieredCompilation = '0'
./benchmark/CompareDatum.ps1 -Baseline artifacts/datum-before.dll -Pairs 11 -ScriptTypes
./benchmark/CompareDatum.ps1 -Baseline artifacts/datum-before.dll -Pairs 11
```
