# API lookup and verification

Choose the catalog by the caller. A known path can be queried directly.

| Caller | MCP lookup | Contract |
|---|---|---|
| Script testing a value before a call | `aurora_list_features` → `expression.is`, or `aurora_get_guidance` with topic `type-match` | [Type matching](language-reference.md#type-matching) and [runnable example](../examples/valid/type-match.as) |
| Script using a built-in or package | `aurora_get_runtime_api` with `path`, or `aurora_search_runtime_api` with `query` | [Runtime catalog](../schema/runtime-api.json) |
| .NET application embedding the engine | `aurora_get_host_api` with a case-sensitive `path`. Omit it for type names | [Host catalog](../schema/host-api.json) and [integration guide](host-integration.md) |
| Script calling a project NativeType | `aurora_get_native_type` with `name` and one of `rootDirectory`, `sourcePath` or `source` | The project's `@global()` declarations and [host exports](script-doc.md) |

## Language syntax lookup

Use `aurora_list_features` for syntax. Use `aurora_get_guidance` with a topic below for a runnable example, arguments and expected result. Operators and statements are defined in the [language reference](language-reference.md), so they do not have runtime or host API paths.

| Task | Feature IDs | Guidance topic and example |
|---|---|---|
| Select a branch, default a null value or compare without coercion | `expression.conditional`, `expression.strict-equality` | [null-operators](../examples/valid/null-operators.as) |
| Match constant labels | `control.switch` | [switch](../examples/valid/switch.as) |
| Protect shared state and handle contention | `control.sync` | [sync](../examples/valid/sync.as) |
| Loop at least once, omit a condition, iterate constants or update multiple counters | `control.do-while`, `control.for`, `control.for-in`, `declaration.var` | [loops](../examples/valid/loops.as) |
| Skip elements, swap values, rename a field and collect the rest | `declaration.destructuring`, `declaration.const` | [destructuring](../examples/valid/destructuring.as) |
| Update a bit field | `expression.bitwise-assignment` | [bitwise-assignment](../examples/valid/bitwise-assignment.as) |
| Rethrow after handling an error or use a trailing parameter comma | `error.try-catch-finally`, `function.declaration` | [rethrow](../examples/valid/rethrow.as) |

## Choosing a type check

| Intent | Script | Result |
|---|---|---|
| Ask for a type name | `typeof value` | A string, such as `"int32"` or `"float64"` |
| Test a type | `value is Number` or `Number.isNumeric(value)` | True for all numeric tags, false for the string `"3"` |
| Use a matched value | `if (value is Number n && n > 0) return n;` | The right operand and branch can read `n` |
| Reject an input | `if (obj is not Actor actor \|\| actor.hp <= 0) return;` | Subsequent code can access the same actor |
| Require a contract | `value as Number` | The checked value or a runtime error |

`is` and `is not` are language operators. Query `aurora_get_runtime_api` for a built-in type such as `Number`, or `aurora_get_native_type` for a project's exported `Actor` members. The example uses a script declaration so it runs without a host registration.

For an invalid binding or an unsafe read, call `aurora_explain_diagnostic` with `code` set to `AS2203`. Compare the [invalid short-circuit expression](../examples/invalid/unassigned-pattern.as) with the [working guard](../examples/valid/type-match.as).

## Numeric limits

Use `Number` for a parameter that accepts any numeric value. Look up limits
on the concrete type. For example, call `aurora_get_runtime_api` with
`path` set to `float64.MIN_VALUE`. The signature shows the value and
`definition.value` stores its display text, preserving all digits of
64-bit integers.

| Path | Value | Meaning |
|---|---:|---|
| `float32.MIN_VALUE` | `-3.4028234663852886E+38` | Most negative finite single |
| `float32.MAX_VALUE` | `3.4028234663852886E+38` | Largest finite single |
| `float32.MIN_SAFE_INTEGER` | `-16777215` | Lower safe integer bound for singles |
| `float32.MAX_SAFE_INTEGER` | `16777215` | Upper safe integer bound for singles |
| `float64.MIN_VALUE` | `-1.7976931348623157E+308` | Most negative finite double |
| `float64.MAX_VALUE` | `1.7976931348623157E+308` | Largest finite double |
| `float64.MIN_SAFE_INTEGER` | `-9007199254740991` | Lower safe integer bound for doubles |
| `float64.MAX_SAFE_INTEGER` | `9007199254740991` | Upper safe integer bound for doubles |
| `float64.MIN_POSITIVE_VALUE` | `5E-324` | Smallest positive double |

Each integer type exposes its own `MIN_VALUE` and `MAX_VALUE`. For example,
`uint64.MAX_VALUE` is `18446744073709551615`. A `Number` parameter preserves
that value as `uint64`. Use `ScriptDatum.IsNumeric` in C# to test membership
and `ScriptDatum.UInt64` to read a value tagged `ValueKind.UInt64`.

## Script calls

Read `access` to distinguish a static or module call from a receiver member. Signatures describe positional arguments. For a shared path, `alternatives` contains the other definitions. Search returns individual matches with exact paths first.

| Path | Script expression | Observable result |
|---|---|---|
| `new Array` | `new Array(4).length` | `4`, with four null slots |
| `Array.withCapacity` | `Array.withCapacity(4).length` | `0`, with reserved storage |
| `Array.push` | `items.push(3)` | Appends to the receiver |
| `Path.changeExt` | `Path.changeExt("a.txt", ".csv")` | Returns the string `"a.csv"` |
| `Path.changeExt` | `p.changeExt(".csv")` | Mutates and returns the Path instance |

This `aurora_run_script` request exercises both access forms. Expect `success=true` and `result=["a.csv","a.csv","a.csv"]`.

```json
{
  "mode": "block",
  "source": "var p = new Path('a.txt'); var changed = p.changeExt('.csv'); return [Path.changeExt('a.txt', '.csv'), changed.toString(), p.toString()];"
}
```

Use the [XML guide](xml.md) for namespace and traversal semantics. The `http` and `fs` modules require host packages. Static checks accept `packages`, while the MCP execution worker loads neither package.

## .NET host calls

`aurora_get_host_api` returns `namespace` and `definition`. A type describes its members or enum values. A member provides `signature` or `overloads`. Constructors use the key `Constructor`, for example `AuroraEngine.Constructor`. For example, `AuroraEngine.BuildAsync` can build an entry and its dependencies or enumerate the resolver. `ScriptDomain.Execute` needs an explicit module name for named calls. A block importing dependencies needs an initialized `CompileBlockOptions.Domain` from the same engine.

## Project declarations

Select the exported name and `isStatic` scope, then match argument count, types, order and `rest` across overloads. An absent `defaultValue` means no default. An explicit `null` is a default. Static constants expose `value`. Read `description`, parameter descriptions and `returns` for the documented behavior.

Compare the resolver-visible declarations with fresh `CompilerOptions.GenerateNativeDeclarations()` output using `aurora_validate_native_declarations`. A matching comparison has `valid=true`, `compared=true` and empty `differences`. Test actual calls with the same registrations that produced the declarations.
