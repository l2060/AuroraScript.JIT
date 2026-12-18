# AuroraScript Script Authoring Best Practices

Version target: AuroraScript.JIT 4.0.0

Match the caller's entry point, data contract and expected side effects. See [task templates](ai-programming-guide.md) for acceptance examples.

## Choose Module Or CompileBlock

| Host call | Source |
|---|---|
| Named export, shared module state, source dependencies or hot reload | A module. Name it explicitly for calls by name |
| Direct invocation with known parameter names | A `CompileBlock` body. Leading imports require dependencies already loaded in `CompileBlockOptions.Domain` |

## Host Entry Module Template

With `util.as` below, `MAIN.run("  hi  ")` returns `{"text":"hi","limit":10}`.

```as
@module(MAIN);
import util from "./util";

const DEFAULT_LIMIT = 10;

export func run(input) {
    return {
        text: util.normalize(input),
        limit: DEFAULT_LIMIT
    };
}
```

When present, `@module(NAME);` comes first. Imports and includes precede ordinary declarations. Export the API that callers need. Use module constants for fixed bindings and variables for adjustable settings.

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

The host passes an array as `values`. For `[1, 2, 3, 4]` the block returns `10`.

```as
var total = 0;
var count = values.length;
for (var i = 0; i < count; i++) {
    total += values[i];
}
return total;
```

A block treats parameter names as locals. Pass `parameters: ["values"]` for this example. Module declarations, `@global()`, `include`, `export` and `declare` are outside the block grammar. Leading imports bind the block to an initialized [host domain](host-integration.md#compileblock).

## Imports And Includes

`import` accesses a dependency through its exports.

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

Entry paths resolve from the resolver root. Relative imports resolve from the importing file's directory. The resolver can add the configured extension. Use `/` for portable paths and `Path.baseModule(...segments)` for module-relative resources.

For in-memory validation, key `sources` by paths relative to the source root. Overlays take precedence for paths under their own root. See [host integration](host-integration.md) for resolver composition.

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

A `const` binding stays fixed.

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

Declare one name per statement. Names are unique within a scope. A child block may shadow an outer `var`. A visible `const` cannot be shadowed or reassigned.

## Functions

A named helper can be shared across callers.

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

Parameter names are unique. A trailing `...xs` collects extra arguments in a fresh array. Compute defaults that require function or constructor calls in the body. Use a block lambda for multiple statements.

## Data Shape

For a JSON-facing entry with an untyped return, use plain objects and arrays. For a declared script return, construct an instance explicitly using `new TypeName { ... }`.

```as
return {
    success: true,
    items: results,
    count: results.length
};
```

When the caller expects `null` for an absent user, handle it before dereferencing.

```as
if (user == null) {
    return null;
}
```

Use `HashMap` for key lookup and plain objects for named JSON fields.

## Input And Output Contracts

The pricing module uses a default rate of `0.1` and treats a missing amount as zero.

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

Keep diagnostics separate from return values. Respect the caller's expectations for field names, missing values and mutation.

## Strings

A template formats a fixed number of values.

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

`stringAndRelease()` ends the buffer's lifetime. Use `toString()` to continue appending.

## Arrays And Loops

An index loop can process a snapshot of the initial length.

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

Use the initial length for snapshot iteration. Read the live length when callbacks or mutations affect the remaining iterations. Check [array method signatures](api-reference.md) and [measure](performance-best-practices.md) repeated work on representative inputs.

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

## Host Interop Friendly Code

The host supplies globals. An optional `@global();` file describes them for compilation. A module export creates a property on the module. Global declarations belong in their own file and each name has one declaration. Generate [project NativeTypes](script-doc.md) with `options.Compiler.GenerateNativeDeclarations()`.

The following module calls a host logger when available and returns a count.

```as
// host-globals.as
@global();

declare func hostLog(message);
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

An `export const`, `export enum` or `export native func` in the module or its includes makes the whole module stable. Use `import` for stable dependencies of a patchable caller. The [hot reload guide](hot-reload.md) covers patch identity, state retention and verification in the loaded domain.

## Validation Examples

These `aurora_run_script` requests compile and run trusted code. Compare `success` and `result` with the expected values. The module and its dependency return `42`.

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

`aurora_check_script` can validate anonymous modules. Named execution with `aurora_run_script` requires a matching `@module` in the compiled graph. The default `moduleName` is `TEST`.

This block returns `42`.

```json
{
  "mode": "block",
  "source": "return left + right;",
  "parameters": ["left", "right"],
  "arguments": [20, 22]
}
```

This block sums a fixed input collection and returns `10`.

```json
{
  "mode": "block",
  "source": "var total = 0; var count = values.length; for (var i = 0; i < count; i++) { total += values[i]; } return total;",
  "parameters": ["values"],
  "arguments": [[1, 2, 3, 4]]
}
```
