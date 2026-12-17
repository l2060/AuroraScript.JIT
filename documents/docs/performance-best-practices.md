# AuroraScript Performance Best Practices

This document lists practical rules that match AuroraScript.JIT compiler and runtime behavior.

## Inspect a hot path

Compile with `aurora_analyze_script`. Match the function and source span to the loop or call under study. Sites are selected static observations. A missing site alone cannot prove that an operation is absent.

| Observation | Decision |
|---|---|
| `DirectCall`, `DeclaredFieldRead`, `NumericArithmetic` | Keep proven values on this path. Verify the caller with real inputs. |
| `DynamicPropertyRead`, `DynamicBinary`, `ValueCall` | Check whether input, getter or dispatch behavior must stay dynamic. |
| `PackedRead`, `PackedWrite` | Check element range, precision, output capacity and reuse. |
| `ObjectConstruction`, `ArrayConstruction`, `ClosureConstruction` inside a loop | Measure allocations. Preserve identity and capture lifetime when evaluating reuse. |
| `ModuleRead` | Check the declared contract across every writer before making it stronger. |

Use a reference implementation to compare results, exceptions and side effects. Warm both versions under identical host settings and alternate their order. Measure elapsed time and allocated bytes separately for the full workload and the kernel.

## Compilation Mode

- `CompilationMode.Dynamic`: fastest in-memory path and best for production execution when persisted output is not needed.
- `CompilationMode.OnlyRun`: in-memory assembly path, useful when dynamic-method limitations matter.
- `CompilationMode.Persistence`: emits persistent assembly output and is the right choice for DLL/PDB workflows.

## Constants

Use `const` for values that should not change.

```as
const prefix = "item";
export const label = `${prefix}:42`;
```

Eligible primitive `const` values and enum members are folded at same-module and imported-module use sites. For example,
`constants.LIMIT + 1` loads the constant directly instead of resolving the module
and reading a property at runtime. This also preserves the inferred primitive type
through subsequent arithmetic. Incremental patches retain existing module constants.
Use a typed `var` for settings that change without replacing the module.

Do not assign to `const`. The compiler rejects `=`, `+=`, `-=`, `*=`, `/=`, `%=`, `++`, and `--` against constants.

## Typed module state

Declare a stable contract once, for example `var Number rate = 1.5;` or `const Array cases = [];`. Use `rate` and `cases` directly inside functions. The compiler can rely on the declared contract across writes. A numeric initializer alone permits a later string assignment, so optimized reads of a dynamic binding may still require guards. Use a local snapshot only when the calculation needs the same value across callbacks.

## Template Strings

Use template strings for formatting.

```as
return `id=${id}, value=${value}`;
```

The compiler emits small templates with concat-style code and larger templates with builder-style code.
Avoid manually expanding templates into repeated `+` operations unless you have measured a real gain.

## StringBuffer

Use `StringBuffer` for loops that append many parts.

```as
var buffer = new StringBuffer("");
for (var i = 0; i < count; i++) {
    buffer.append(i, "\n");
}
return buffer.stringAndRelease();
```

Use `stringAndRelease()` when the buffer will not be used again. It returns the built string and returns the backing builder to the runtime pool.

## Direct Calls

Direct-call ABI optimization is explicit. Declare hot helpers with stable
parameter and return contracts as native functions:

```as
native func helper(Number value) Number {
    return value + 1;
}
```

Native parameters, locals, arithmetic, comparisons, and returns stay as CLR
values whenever their declared and inferred types permit it. Conversion to
`ScriptDatum` happens only at a dynamic boundary. Ordinary functions retain
their flexible Datum calling convention and can be patched in dynamic modules.

Keep hot helper arguments type-stable. Reassigning a parameter is fine when every assignment preserves its proven native type; assigning unrelated dynamic values forces that parameter back to the dynamic path.

Host types declared with `[NativeType]` / `[Export]` use the same
direct-call idea on the C# side. Unshadowed `Math.abs(x)` with a proven number
calls `AbsCore` directly. Unshadowed `Math.PI` loads `MathSupport.PI` with
`ldsfld`. `params` members such as `Math.max` stay on the generated adapter.
Unshadowed `Conv8.getInt32(bytes, offset)` with a proven `UInt8Array` and integer
offset calls the Core method. Shadowing the global (`var Math = other`) disables
both paths.

Proven string receivers use the same catalog: unshadowed `text.trim()`,
`substring`, `slice`, and the other own String prototype members call CLR Cores
directly. `substring`/`slice` take native `int` indices where the second argument
is **end**, not length. Unknown receivers stay on dynamic dispatch. There is no
runtime string-pooling option; `StringValue.Of` wraps CLR strings without an intern
table.

Proven native-instance locals use the same idea. Keep a `Vec2` (or similar) in
a local that is never reassigned to an unproven value and never captured by a
closure. This applies to both `new Vec2(...)` and static factories such as
`Vec2.from(...)`. The compiler then stores the CLR instance directly; field
`++`/`+=` and method calls stay on `ldfld`/`stfld`/`callvirt` instead of boxing
through `ScriptDatum`. At dynamic boundaries, ordinary exported instance methods
resolve from the NativeType's generated frozen prototype, while native fields
and getter/setter exports use generated property-access overrides.

The common string-only forms of `Path.of`, `path.append`, and `path.reset` with up
to three arguments bind directly and preserve `ScriptPathValue` across the chain;
`append` selects fixed one-, two-, or three-segment Core overloads.
Additional segments, Path-valued segments, spreads, and unknown member names use
the dynamic adapter.

A module-level `context player as Vec2;` is the same proof for
`ScriptContext.UserState`. Each used context name is loaded once per function
into its own typed local. Several names in one function are independent caches
of that same instance. Script NativeType names are valid function return
contracts. A native function declared `Vec2` (or another NativeType) returns
that CLR type from `$native`; proven callees call members directly. Only the
`$typed` shell boxes into `ScriptDatum`. The host must pass a matching
`UserState` instance; the compiler does not insert extra compatibility
conversions on the native ABI.

Use `native func` when the ABI itself must be explicit:

```as
export native func weighted(Number value, Object options) Number {
    // value remains a CLR double. The dynamic property read crosses a
    // ScriptDatum boundary only for this expression.
    return value * options.factor;
}
```

The native entry receives `ScriptContext`, so dynamic calls and module access
still work. Its body is emitted directly without per-call frame management or
an exception wrapper. On failure, runtime error conversion analyzes the CLR
exception stack and combines native method names with recorded script source
locations. Exported or escaped native functions have
a Datum-compatible closure shell for script callers. Private same-module
calls use the native entry whenever their arguments are proven compatible;
unproven calls use the shell and preserve exact parameter checks. Qualified
cross-module calls also use the imported native entry directly when its
native arguments are proven; dynamic arguments keep the exported shell path.
Native functions require a declared return type. Use `void` for a procedure
that does not return a value. Its native entry has a CLR `void` return and
native-to-native statement calls do not create or discard a `ScriptDatum`;
exported and other dynamic calls still observe `null`. Trailing defaults are supported only
when the compiler can fold them to primitive constants; an explicitly typed
parameter requires an exact matching default type. Native functions reject rest parameters and assignment.
Use a replacement patch to update a non-exported native function in a dynamic module.
Exporting a constant, enum or native function makes the entire module stable.

## Loops And Closures

Avoid creating closures in hot loops unless each closure is required.

Prefer:

```as
var count = values.length;
for (var i = 0; i < count; i++) {
    total += values[i];
}
```

Cache a loop bound only when it is invariant or the algorithm needs the initial length. Read it each time when callbacks or mutations must affect the remaining iterations.

Use closures when behavior needs captured state, not as a default loop abstraction.

## Dynamic Property Access

Cache repeated dynamic lookups when the value is stable and skipping subsequent getters preserves behavior.

```as
var items = model.items;
var itemCount = items.length;
for (var i = 0; i < itemCount; i++) {
    process(items[i]);
}
```

## General Arrays

Use a general `Array` when elements are heterogeneous or the collection must grow. Exact local arrays and direct-call parameters use a precise `ScriptArray` path for `length`, numeric index reads/writes, compound assignments, increment/decrement, and an unshadowed `push`.

```as
var values = Array.withCapacity(count);
for (var i = 0; i < count; i++) {
    values.push(i);
}
```

Prefer `Array.withCapacity(count)` when the final capacity is known but the logical length must start at zero. `new Array(count)` creates `count` actual null slots and has different semantics. If an array crosses an ordinary object property or another dynamic boundary, subsequent access can require dynamic lookup when the compiler cannot prove the array type.

General Array `length` is writable: shrinking truncates and clears removed elements,
while growing appends `null` slots. Packed-array `length` remains read-only.

## Packed Primitive Arrays

Use `Int32Array`, `Float32Array`, `Float64Array`, `Int8Array`, or `BooleanArray` for fixed-size homogeneous data instead of a general `Array`:

```as
var distances = new Int32Array(nodeCount);
var scores = new Float64Array(nodeCount);
var terrain = new Int8Array(nodeCount);
var closed = new BooleanArray(nodeCount);

for (var i = 0; i < nodeCount; i++) {
    distances[i] = i;
    closed[i] = false;
}
```

These arrays have primitive CLR backing storage and rely on CLR zero initialization. When the exact array type remains visible to flow analysis, generated code uses native `ldelem`/`stelem` instructions and keeps numeric and boolean values unboxed through the loop.

Packed-array parameters are nullable. A literal `null` is inferred from the
declared parameter type, so call `nativeWork(null)` without adding an `as`
assertion. Native-to-native calls continue to pass the raw CLR array reference.
When storage crosses an object or other dynamic boundary, the runtime restores
its script wrapper without copying and preserves wrapper identity; that work
occurs only at the boundary, not on element access.

`typeof` reports the constructor name (`"Int8Array"`, `"Float64Array"`, …). The datum `Kind` stays `Object`; do not treat `ValueKind` as the packed-array type registry.

Within a specialized direct-call graph, packed-array parameters and locals are passed as raw `int[]`, `float[]`, `double[]`, `sbyte[]`, or `bool[]` storage. Native helper-to-helper calls therefore do not reload wrapper fields or allocate replacement wrappers.

Keep the array in an exact local or pass it directly to a `native func` helper. Storing it in an ordinary object and reading it back erases the compile-time element type; access remains allocation-free apart from the array itself, but it uses the dynamic helper path and is measurably slower. This explicit boundary keeps the runtime small and predictable without speculative object-shape optimization.

Choose the narrowest type that matches the required semantics:

- `Int32Array`: signed 32-bit indexes, distances, parents, and queue tables.
- `UInt32Array`: unsigned 32-bit words for hashes, checksums, and bit-mixing kernels.
- `Float32Array`: compact IEEE-754 binary32 values; script numbers round on store.
- `Float64Array`: fractional values, `NaN`, infinities, and general script-number data.
- `Int8Array`: compact signed values in the `-128..127` range.
- `BooleanArray`: flags and visited/closed tables.

## Integer Kernels

Number semantics are independent of inferred storage. The compiler retains native
integer IL for proven ranges, bounded induction variables and explicit bitwise
operations. Inferred integers use int32 when their range fits. Exact intermediate
results beyond int32 use native 64-bit integers: `2147483647 + 1` retains
`2147483648` and still has `typeof "number"`. Operations needing IEEE rounding
retain Number precision; inferred storage never introduces wrapping.
Storage selection also requires integer execution to preserve those semantics
without simulating floating-point rounding. Unbounded Number counters keep native
double arithmetic instead of long arithmetic with a saturation branch on every
increment. Proven int32 loops and bounded wider integer calculations retain
integer storage. Discarded local increments/decrements do not materialize their
unused expression values. Integer operation selection respects operand storage
as well as range proofs, avoiding conversions from double to long and back just
because a floating value is known to be integral.

Range proofs follow assignments, comparisons, early exits, loop bounds, and
successful native array accesses. Both `for` and `while` require a proven range;
increment/decrement direction alone cannot justify int32 storage, especially
with inclusive bounds or multiple updates per iteration.
Array's negative-index behavior is preserved;
a right-hand-side mutation invalidates a write's proof about its index variable.
For packed arrays, a proven integer in `int.MinValue..uint.MaxValue` can narrow
directly to int32: positive overflow becomes a negative index and still fails
the CLR array bounds check. This rule does not extend to `2^32`, which would
wrap to zero, or to ordinary Array's negative-index behavior.
Proven integer indexes and their arithmetic stay in native integer storage;
`UInt8Array`, `Int16Array`, and `UInt16Array` reads also retain integer storage.
When a Number local needs several proven integer reads, the compiler shares an
integer representation and refreshes it on every write. Paths without an integer
proof continue to use the original Number. Proven scalar operands keep their native
storage across speculative fast paths and dynamic fallbacks.
Using a value as an array index alone does not prove that its earlier arithmetic
fits in int32; a potentially overflowing calculation still preserves Number semantics.

For an unchanged local string, a proven `0 <= i < text.length` allows
`text.charCodeAt(i)` to use a native integer character read. A write to the index
invalidates that bound; arbitrary indexes keep the NaN-producing checked call.
Counted loops can also bound positive constant accumulations and counters that
reset immediately at a reachable limit. A UTF-8 byte count may need 64-bit
storage even when the source length and individual character codes fit int32.
For exact integer `n` and a positive constant `d`, `(n - n % d) / d` can use
integer division, narrowing the quotient only after the wider calculation.

Use `value as int32` for exact boundaries and `(int32)value` for explicit numeric
truncation. Declared integer bindings reject results outside their range.
For word algorithms, express wrapping with `(a + b) | 0` or `(a + b) >>> 0`.
Adding two 32-bit words before this explicit wrap can still compile to integer
addition. `>>` is signed; use `>>>` for logical shifts. Unsuffixed large literals
remain Number; exact 64-bit literals require `L` or `UL`.

For exact 64-bit values, suffix literals with `L`/`UL` and declare `int64` /
`uint64` parameters, returns, and packed `Int64Array`/`UInt64Array` storage.
Same-kind arithmetic stays on the CLR `long`/`ulong` ABI and wraps, including
integer division. Mixing with `Number` or the other signedness is a double
round-trip and loses values past the safe-integer range. `Env.ticks()` is the
zero-allocation monotonic clock for `int64` durations. `int64.toString(16)` /
`uint64.toString(16)` format all 64 bits as uppercase hex without a Number
conversion.

## Console

`console.log` and `console.error` format objects and may allocate strings.
Keep them out of hot paths and benchmarks.

## Hot Patch

Disable hot reload for stable production builds unless dynamic patching is required.
Hot patch support is valuable operationally, but it can restrict some optimization choices.

## Module Graph

Use `CompilerOptions.MaxDegreeOfParallelism` to tune large module graph parsing.
The default uses processor count.

