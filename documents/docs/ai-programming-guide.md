# Writing high-performance AuroraScript

Start with a concrete input, expected result, data size, mutation rules and the host capabilities. Use the smallest implementation that satisfies the contract. Match the caller’s language when explaining decisions.

## Choose the entry

- For [hot reload](hot-reload.md), read `aurora_get_document(id=hot-reload)` before choosing a patch mode. A single `export const`, `export enum` or `export native func` in the module or its includes blocks both patch modes. Import stable dependencies. Check the live state and verify patches in a host with hot reload enabled.
- For named execution use `@module(TEST);` and `export func run(input) { ... }`. Imports and includes precede declarations. For a block provide only the function body and name the parameters in the request.
- Look up APIs with `aurora_search_runtime_api` and verify the signature with `aurora_get_runtime_api`. Use `access` to distinguish a receiver member such as `items.push(value)` from a static call such as `Array.withCapacity(8)`. Signatures describe parameter metadata. Call arguments are positional. Confirm that the target host registers any required packages. A declaration describes a host capability. The host supplies the implementation.
- For C# host work, use `aurora_get_guidance(topic=ScriptDoc)` or read [the NativeType example](script-doc.md). Document exports with `[ScriptDoc]` and generate `native.global.as` from the host compiler options.
- For project NativeTypes, call `aurora_get_native_type` with `rootDirectory` or `sourcePath`. Check `description`, parameter descriptions, `returns` and the `value` of static constants. Refer to constants by their exported names in scripts. Keep generated `native.global.as` alongside manual `global.as`. Each file starts with `@global();` and each name has one declaration. Verify calls on the host that registers the types.
- Read every matching member with the same name and `isStatic` value. Select an overload by positional argument types and count. A missing `defaultValue` means the parameter has no default. An explicit null is a default. Pass a typed local when the intended overload is ambiguous and the value has been validated.
- When a host enables native packages, pass the matching `packages` list (for example `["http"]` or `["http","fs"]`) to compile and analysis tools. Execution tools do not load these packages.
- For [XML documents](xml.md), start with `aurora_get_guidance(topic=xml)`. Traverse repeated elements with `child` and `next`, guard missing elements, then validate attribute text before conversion. Use `XML.stringify` for escaping.
- JSON supplies dynamic data. Validate required receivers and field values at the boundary. Decide explicitly how missing input should behave. Return a plain object or array when the caller expects JSON.

## Keep type information where it matters

| Need | Choice | Condition |
|---|---|---|
| Temporary local | `var copy = p;` | Use the inferred type while all paths preserve it. |
| Stable binding | `const limit = values.length;` | The algorithm needs the initial length. |
| Mutable module state | `var Number rate = 1.5;` | Every write must satisfy the contract. |
| One checked value | `var n = input.amount as Number;` | Assert the current value. Use explicit parsing for text. |
| Script instance | `new Point { x: raw.x, y: raw.y }` | Supply every field once. Nested objects need their own proof. |
| Host instance | `new Vec2(1, 2)` | The host exports the constructor. |
| Callback | `type Transform(Number n) Number;` | Use a checked signature for a stable interface. |

Script instances retain their field contracts across aliases. An instance whose declaration includes all target fields with matching contracts can pass directly. Dynamic extra keys do not participate. An assertion checks an existing instance or null. Check nullable receivers before dereferencing.

## Design the hot path

1. Choose the algorithm first. State how work and storage scale with input size. Move invariant parsing, conversions and setup outside repeated work when observable behavior permits.
2. Use `Number` for fractional arithmetic. Use `uint8` for byte channels and `int8`, `int16` or `uint16` for fixed-range inputs and fields. Use `int32` for indexes and wider bounded integral values, `int64` or `uint64` for exact wide values with `L` or `UL` literals. Keep exact arithmetic within one signedness. Mixed arithmetic can lose precision.
3. Use `Array` for growing or heterogeneous collections. Use a packed array for fixed-length homogeneous data when the element range and precision fit. Reuse output buffers only with clear ownership and aliasing rules.
4. Give repeated numeric helpers stable parameters and returns. Consider `native func` for a measured kernel. Verify the generated path for its actual callers. Ordinary functions suit orchestration and changing behavior.
5. Reuse a field value only when a getter, callback or mutation cannot change the required observation. Preserve evaluation order. Cache a loop bound only when iteration uses a snapshot or the bound is invariant.
6. Inspect allocations in repeated work. Hoist objects and closures only when identity, capture lifetime and mutation allow reuse. For repeated text assembly consider `StringBuffer`. Keep logging out of measured loops.

## Check and measure

Use `aurora_get_guidance` with a topic for a focused rule and a runnable example. `aurora_analyze_script` compiles the supplied source and returns selected emission facts and conditional findings. Supply the intended module name, method name and JSON arguments to detect missing instance identity at a typed entry. Use `aurora_check_script` for compilation alone or `aurora_check_file` for a workspace. Pass dependency sources and block parameter names with the request.

Run trusted examples with `aurora_run_script` or `aurora_run_file`. Check ordinary, empty, null, invalid, boundary and repeated inputs where relevant. Compare results and side effects against a simple reference implementation. For performance claims compare warmed runs using the same input, JIT settings and host. Record both elapsed time and allocated bytes. Report unverified assumptions explicitly.
