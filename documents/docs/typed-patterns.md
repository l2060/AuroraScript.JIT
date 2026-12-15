# Designing a typed AuroraScript module

Start with the host call and the expected result. Decide which inputs can vary, who owns mutable data, and which work repeats. Use one module until a second consumer needs the same contract or algorithm. Use a function body alone for CompileBlock.

## Choose the boundary

| Need | AuroraScript | Consequence |
|---|---|---|
| Reassign a value of any kind | `var item = source();` | A later write may change its type. |
| Keep a numeric setting across calls | `var Number rate = 1.5;` | Initialization and each write are checked. Read `rate` directly. |
| Reuse a mutable container | `const Array cases = [];` | The binding stays fixed. Contents remain dynamic. |
| Check one expression | `const n = raw as Number;` | An assertion checks a value. It neither parses text nor constrains later writes to `raw`. |
| Describe script data | `type Job { Number input; func complete() void; }` | Use `new Job { input: 1, complete: () => {} }`. Declared fields keep their contracts through aliases. A plain literal cannot be asserted into a Job. |
| Pass behavior | `type Transform(Number x) Number;` | A parameter or return annotation makes a signature strong. `type Callback(x);` is weak. |
| Describe a host object | `@global(); declare type Stats { static func mean(Number a, Number b) Number; }` | Use `native.global.as` alongside `global.as`. Register the actual host type separately. |

For a host API, generate the declaration file with `options.Compiler.GenerateNativeDeclarations()` after selecting NativeTypes. Keep it under the script root and regenerate it when the host changes. Read `aurora_get_document(id=host-integration)` for the C# example. Use the exported methods as supplied. Replacing a read-only member such as `array.push` fails even through an alias. Pass a callback when behavior must vary.

A reference contract can accept null. Check required receivers before use. A failed typed assignment preserves the previous binding. Declare one name per statement. Give typed variables initializers. A typed loop variable receives its value from the iterator.

## Arrange the code

1. Keep host interaction, parsing and validation at the entry point. Export only what callers use. Use ordinary functions for orchestration. An explicit module name is needed for execution by name.
2. Keep native helpers small and give them stable input and return types. Use `native func` for repeated work after checking that direct calls help. Keep callbacks dynamic when identity or replacement is part of the design.
3. Infer local values from checked fields and packed array reads. Explicitly type mutable module state, callbacks, weak input and values requiring exact integer semantics. Use `int32` for bounded indexes, `Number` for fractional math and `int64` or `uint64` for exact wide integers. An `int32` assertion rejects a fraction. `(int32)x` deliberately truncates it.
4. Reuse caller-owned buffers. Check capacity before writing and document how much output is valid. Cache a field or loop bound only when a snapshot is correct. A callback or getter may change it. Keep results independent across repeated calls.
5. If errors must reach the caller, use an explicit `catch (e) { throw e; }` before `finally`. A bare `try ... finally` consumes exceptions in AuroraScript.

## Start from a tested example

Read the source with `aurora_get_example`. Both examples use `@module(TEST);`, entry `run` and no arguments.

- `valid/typed-jobs.as` separates a checked collection of jobs from a numeric helper. Its result is `[16, 2]`. Try an incorrect callback result and a missing receiver.
- `valid/packed-scale.as` writes two batches into one Float64Array. Its result is `[3, 3, 12]`. Try empty input and a short output buffer.
- Use `aurora_get_guidance(topic=scratch)` for a reusable work buffer whose logical length changes across calls.
- Use `aurora_get_guidance(topic=astar)` for packed grid data, integer heap positions and a reusable path buffer. Pass its `sources` with the request to supply a three-by-three map in memory. The full application uses the filesystem package and a map file.

## Verify the design

Use `aurora_search_runtime_api` before choosing an unfamiliar API. Check dependencies with `aurora_check_script` and its `sources` map, or use `aurora_check_file` for a workspace. Pass `mode=block` for CompileBlock. Treat `aurora_validate_best_practices` as advice. For trusted, side-effect-free examples use `aurora_run_script` and compare the actual result to the expected one. Test null, invalid input, repeated calls and boundary sizes. Validate host-dependent scripts in the configured engine. A declaration file does not enable packages or register CLR types.
