# AuroraScript Script Authoring Best Practices

Version target: AuroraScript.JIT 4.0.0

Use the [programming guide](ai-programming-guide.md) for the decision process. These templates cover host entry points, module structure and data exchange.

## Choose Module Or CompileBlock

Use a full module when the script has any of these:

- Named exported functions.
- Dependencies that must be loaded from source, or includes.
- Shared helpers or constants.
- Host-visible behavior that should be built once and executed many times.
- Code that may be hot patched.

Use `CompileBlock` for a small function body that the host invokes directly with known parameter names. Leading imports can reuse modules already loaded in `CompileBlockOptions.Domain`; the block does not load dependencies itself.

Do not transform a module into a block just to make a short answer. If the user asks for a `.as` file, generate a module.

## Host Entry Module Template

Use this shape when the host must call the module by name:

```as
@module(MAIN);
import util from "./util";

const DEFAULT_LIMIT = 10;

func normalize(value) {
    if (value == null) {
        return "";
    }
    return value.toString().trim();
}

export func run(input) {
    var text = normalize(input);
    return {
        text,
        limit: DEFAULT_LIMIT
    };
}
```

Rules:

- Put `@module(NAME);` first when present.
- Put `include` and `import` immediately after `@module`.
- Put exported API near the bottom after private helpers.
- Export only values the host or other modules need.
- Use a stable explicit name such as `MAIN` or a domain name from the user only for modules addressed by host APIs or script `global.getModule`.
- Use module `const` for bindings that stay fixed until the module is replaced. Keep adjustable settings in typed variables such as `var Number rate = 1.5;`.
- Keep module initialization cheap. Put work inside exported functions unless a module-level constant is enough.

Imported dependencies normally remain anonymous:

```as
// util.as
export func normalize(value) {
    if (value == null) {
        return "";
    }
    return value.toString().trim();
}
```

The importing file selects this module by resolver path, for example `import util from "./util";`. It does not need to know or assign a module name.

## CompileBlock Template

Use this only when the host wants a function body:

```as
var total = 0;
var count = values.length;
for (var i = 0; i < count; i++) {
    total += values[i];
}
return total;
```

Rules:

- Do not use `@module`, `@global()`, `include`, `export`, or `declare`.
- Use leading imports only when the host supplies an initialized `CompileBlockOptions.Domain` containing the dependencies. Importing blocks remain bound to that domain; see [host integration](host-integration.md#compileblock).
- Treat provided parameter names as local variables.
- End with `return` unless side effects are the only goal.
- Validate with the exact parameter names the host will pass.

## Imports And Includes

Prefer `import` when a dependency has exported members:

```as
import math from "./math";

export func run(value) {
    return math.square(value);
}
```

Use `include` only when the dependency is intentionally merged for declarations or shared setup:

```as
include "./shared";
```

Rules:

- Use relative paths from the importing file: `./lib`, `../shared/util`.
- Omit `.as` unless the user explicitly writes it; the resolver can add the configured extension.
- Do not place imports after variables or functions.
- Resolve entry files from the configured resolver root. Use module-relative paths for imports.
- The parser preserves raw paths; the module graph calls `ResolveAsync`, then loads the returned reference with `GetSourceAsync`.
- Entry paths resolve from the resolver root. Dependency paths resolve from the directory of the importing file's full path.
- Use `/` in paths that you generate, including on Windows.
- For runtime resource paths relative to the current module, use `Path.baseModule(...segments)` or `Path.join(Path.currentDirectory(), ...segments)` instead of hard-coded resolver roots.
- Prefer one module per file. Imported helper files can remain anonymous; add `@module(NAME);` only when the host must retrieve or execute that module by name or a script must query it dynamically through `global.getModule`.
- In examples for MCP validation, include dependency text in the `sources` object using paths relative to the tool root/source root.
- Memory overlays only override later sources when the resolved target falls under the memory root; otherwise different roots or protocols remain isolated.
- If a file under `d:/a/b/c/d` imports `../test`, the resolved target is `d:/a/b/c/test.as`. A memory overlay rooted at `d:/a/b/c` can provide that source when it is ordered before the file-system resolver.

## Declarations And Scope

Choose the type contract separately from whether the name can be reassigned. Use a typed declaration when the same contract should hold on every write.

```as
var Number rate = 1.5;
const Array cases = [];

func addCase(item) {
    cases.push(item);
    return cases.length * rate;
}
```

Read these module bindings directly. A plain `var rate = 1.5;` remains dynamic. Use `value as Number` to check just one expression. Initialize each typed binding, including references that start as `null`. In `for (var Number item in values)`, the iterator supplies each initializer.

Prefer `const` for names that are never reassigned:

```as
const taxRate = 0.13;
var total = subtotal + subtotal * taxRate;
```

Use `var` when the value changes:

```as
var total = 0;
var itemCount = items.length;
for (var i = 0; i < itemCount; i++) {
    total += items[i].price;
}
```

Rules:

- Declare one name per `var` or `const` statement.
- Do not write `var a = 1, b = 2;`.
- Do not redeclare a name in the same scope.
- A child block may shadow an outer `var`, but should only do so when it improves clarity.
- Do not shadow a visible `const`.
- Do not assign, increment, or compound-assign a `const`.

## Functions

Prefer named private helpers for reusable logic:

```as
func clamp(value, min, max) {
    if (value < min) {
        return min;
    }
    if (value > max) {
        return max;
    }
    return value;
}
```

Use lambdas for short local transformations:

```as
var toName = item => item.name;
```

Rules:

- Keep parameter names unique.
- Put a rest parameter last.
- Use a trailing `...xs` to collect extra arguments in a fresh array.
- Keep parameter defaults free of function and constructor calls. Put computed initialization in the function body.
- Use block lambdas when there is more than one expression.
- Avoid creating closures inside hot loops unless the closure is the intended result.

## Data Shape

For a JSON-facing entry with an untyped return, use plain objects and arrays. For a declared script return, construct an instance explicitly using `new TypeName { ... }`.

```as
return {
    success: true,
    items: results,
    count: results.length
};
```

Prefer `null` for missing optional values:

```as
if (user == null) {
    return null;
}
```

Use `HashMap` only when key lookup behavior is central to the algorithm. For JSON-like outputs, use objects.

## Input And Output Contracts

For host-called scripts, make the entry function contract obvious:

```as
@module(PRICING);

const DEFAULT_RATE = 0.1;

func readAmount(input) {
    if (input == null) {
        return 0;
    }
    if (input.amount == null) {
        return 0;
    }
    return input.amount;
}

func readRate(input) {
    if (input == null) {
        return DEFAULT_RATE;
    }
    if (input.rate == null) {
        return DEFAULT_RATE;
    }
    return input.rate;
}

export func run(input) {
    var rate = readRate(input);
    var amount = readAmount(input);
    var tax = amount * rate;
    return {
        amount,
        rate,
        tax
    };
}
```

Rules:

- Return data from the entry function; use `console.log` only for diagnostics.
- Prefer objects with stable property names for multi-value results.
- Check nullable input before reading nested properties.
- Do not mutate host input unless the user explicitly asks for mutation.

## Strings

Prefer template strings for formatting:

```as
return `name=${name}, count=${count}`;
```

Use `StringBuffer` for large loop-built strings:

```as
var buffer = new StringBuffer("");
var rowCount = rows.length;
for (var i = 0; i < rowCount; i++) {
    buffer.appendLine(rows[i]);
}
return buffer.stringAndRelease();
```

Rules:

- Do not manually build long strings with repeated `+` in loops.
- Use `stringAndRelease()` when the buffer is no longer needed.
- Use `toString()` when the buffer will continue to be used.

## Arrays And Loops

Use index loops when order and performance matter:

```as
var total = 0;
var count = values.length;
for (var i = 0; i < count; i++) {
    total += values[i];
}
return total;
```

Use `for-in` when enumerating dynamic object keys or collection values is clearer:

```as
for (var key in object) {
    console.log(key);
}
```

Rules:

- For stable values and side-effect-free lookups, reuse a local snapshot.

```as
var items = model.items;
var itemCount = items.length;
for (var i = 0; i < itemCount; i++) {
    process(items[i]);
}
```

- Use the initial length for snapshot iteration. Read the live length when changes affect the iteration.
- Prefer runtime array methods only when they make the code simpler and are known in `runtime-api.json`.
- Do not assume unsupported JavaScript methods exist.
- Avoid closures in hot loops. Use a named helper or an index loop unless a closure is the result you need.

## Performance

Choose storage and calling conventions using the [performance guide](performance-best-practices.md). Inspect repeated operations with `aurora_analyze_script` and test changes with representative input.

## Error Handling

A bare `try { ... } finally { ... }` consumes exceptions raised in the try block. Add `catch (error) { throw error; }` before `finally` when callers need the error after cleanup.

Handle recoverable errors explicitly:

```as
try {
    return readValue();
} catch (error) {
    console.error(error);
    return null;
}
```

Use `throw` when the caller should handle the failure:

```as
if (name == null) {
    throw new Error("name is required");
}
```

Rules:

- Return structured errors when the host expects data.
- Throw `Error` when execution should fail.
- Do not swallow errors silently.

## Host Interop Friendly Code

When scripts are called from .NET hosts:

- Export one stable entry function such as `run`, `main`, or a user-specified name.
- Return values that serialize cleanly: number, string, boolean, null, arrays, and plain objects.
- Keep console output separate from return values.
- Avoid relying on ambient globals unless the host explicitly defines them.
- When the host defines globals, an `@global()` file is optional but recommended for the compile-time contract: `declare const NAME;`, `declare var NAME;`, `declare func NAME(args);`, or `declare type Name { ... }`.
- Use `declare type` for `[NativeType]` globals. Static-only Types omit `constructor` and mark members `static`. Do not write `declare class`, `declare module`, or a structural `type` for host Types. Export the selected types with `options.Compiler.GenerateNativeDeclarations()`. The compiler validates declared members of registered native instance types. Inference uses the actual host catalog.
- Do not put `declare` inside `@module` files, and do not write `export declare`.
- Do not use plain `export const NAME;` or `export var NAME;` for host-provided values; those create module properties and can hide the host global.
- When using host-defined services, keep access behind a small function so tests can replace it.

Example:

```as
// host-globals.as
@global();

declare func hostLog(message);

declare type Stats {
    static func mean(Number a, Number b) Number;
}
```

```as
@module(REPORT);

func logInfo(message) {
    if (hostLog != null) {
        hostLog(message);
    }
}

export func run(items) {
    var count = items.length;
    logInfo(`items=${count}`);
    return { count };
}
```

## Hot Patch Friendly Code

Use the [hot reload guide](hot-reload.md) to choose a mode and test the patch against loaded state.

Check the module and its includes for `export const`, `export enum` and `export native func`. Any of these declarations makes the entire module stable. Keep such exports in a separate module and use `import` when a caller needs hot updates.

- In an incremental patch, reference existing module constants, enums and native functions directly. Use a full replacement to change their definitions or reset state.
- Dynamic properties already present on the module are available by name to the incremental patch. Read them as dynamic values unless a declaration supplies a type.
- Keep exported function names stable.
- Prefer small functions over large monolithic functions.
- Keep module-level mutable state minimal and explicit.
- Avoid hiding behavior in `include` files unless the patch process intentionally includes them.
- In scripts, prefer `HotPatch.replace(script)` or `HotPatch.incremental(script)` when patching the current module.
- If a script supplies a patch module path, relative paths are resolved from the current module full path. Host-side patch APIs still require an absolute file path or virtual full path.
- Patch identity is the resolved full path, not `@module` name. Use the exact path of the loaded module; reusing its name from another path does not target it.
- Do not change an existing explicit module name in a patch. A same-path patch may omit `@module`, in which case the loaded module keeps its explicit name.
- A patch at a new path creates a new module. Give it `@module` only if host APIs or script `global.getModule` must address it by name and that explicit name is not already in use.

## Validation Examples

Always validate the exact shape being returned to the user. If dependencies are shown, validate them together.

When writing a module, validate with dependencies:

```json
{
  "mode": "module",
  "sourceName": "main.as",
  "moduleName": "MAIN",
  "source": "@module(MAIN); import util from './util'; export func run() { return util.value(); }",
  "sources": {
    "util.as": "export func value() { return 42; }"
  }
}
```

`aurora_check_script` can validate anonymous modules. `aurora_run_script` in module mode executes by explicit name, so the compiled graph must contain the same `@module` name passed as `moduleName` (or `TEST` when the option is omitted); normally the entry source declares it.

When writing a block:

```json
{
  "mode": "block",
  "source": "return left + right;",
  "parameters": ["left", "right"],
  "arguments": [20, 22]
}
```

This block sums a fixed input collection.

```json
{
  "mode": "block",
  "source": "var total = 0; var count = values.length; for (var i = 0; i < count; i++) { total += values[i]; } return total;",
  "parameters": ["values"],
  "arguments": [[1, 2, 3, 4]]
}
```
