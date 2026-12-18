# API lookup and verification

Choose the catalog by the caller. A known path can be queried directly.

| Caller | MCP lookup | Contract |
|---|---|---|
| Script using a built-in or package | `aurora_get_runtime_api` with `path`, or `aurora_search_runtime_api` with `query` | [Runtime catalog](../schema/runtime-api.json) |
| .NET application embedding the engine | `aurora_get_host_api` with a case-sensitive `path`. Omit it for type names | [Host catalog](../schema/host-api.json) and [integration guide](host-integration.md) |
| Script calling a project NativeType | `aurora_get_native_type` with `name` and one of `rootDirectory`, `sourcePath` or `source` | The project's `@global()` declarations and [host exports](script-doc.md) |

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
