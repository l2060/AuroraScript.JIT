# AuroraScript AI Reference

Version target: AuroraScript.JIT 5.0.0

[Task templates](ai-programming-guide.md) · [API lookup](api-reference.md) · [Language reference](language-reference.md)

## File And Module Model

- Script files normally use `.as`.
- A module may start with `@module(NAME);`. It must be the first effective statement when present.
- Omitting `@module` creates an anonymous module. Never derive a default module name from its filename, relative path, or absolute path.
- `@module(NAME)` supplies the explicit name used by host APIs such as `ScriptDomain.Execute`, `GetMethod`, and `GetModule`, and by script `global.getModule`. It is not the identity used by `import` or `include`.
- Only explicit module names must be unique. Anonymous files with the same filename in different directories can coexist because resolved source identity is based on normalized `ScriptSourceReference.FullPath`.
- A global declaration file starts with `@global();`. Before it only comments and blank lines are allowed.
- `@global()` files contain only `declare` statements, cannot also use `@module`, cannot be imported/included, and are not compiled as modules.
- `include "path";` and `import Alias from "path";` must appear at the top of a module before ordinary declarations.
- `export` is only valid at module scope.
- `CompileBlock` accepts a function body with optional leading imports. It remains a lightweight block: imports resolve against an initialized domain without loading dependency sources or creating a module. Other file/module-only syntax remains rejected.
- External reads and member calls to unexported module members return `null`. Call arguments still evaluate; the hidden function does not run. Ordinary `null()` remains an error.
- Import/include paths are raw script text until the module graph asks the configured resolver to resolve them.
- Relative imports are resolved from the importing file's full path, not from a global compiler directory.
- After resolution, compilation, dependency ordering, module initialization, and runtime import binding use the resolved absolute or virtual `FullPath`. `ModulePath` remains resolver-relative source information, not a module name or registry identity.
- The runtime `global.modules` registry has one module-object entry per resolved `FullPath`; it does not duplicate entries under explicit names or resolver-relative paths. Use `global.getModule(name)` only for dynamic lookup of an already loaded, explicitly named module; ordinary dependencies should still use `import`.
- Entry files are resolved from the resolver root.
- Use `/` in generated script paths and tool overlay paths, even on Windows.
- Use `Path.baseModule(...segments)` or `Path.currentDirectory()` when generated script code needs paths relative to the current module.
- In MCP `sources` overlays, keys are paths relative to the tool root/source root. They override disk or later resolver sources only when the resolved target path falls under the overlay root.
- A parent memory overlay can override a child file-system dependency. For example, if memory is rooted at `d:/a/b/c` and disk is rooted at `d:/a/b/c/d`, a disk script importing `../test` can resolve to memory source `d:/a/b/c/test.as`.
- Different protocols or non-overlapping roots are isolated script namespaces, such as `mem://overlay/` versus `d:/project/scripts/`.
- Host-side `DynamicPatch` / `ReplacePatch` / `IncrementalPatch` string overloads require an absolute file path or virtual full path under the current resolver root.
- Script-side `HotPatch.replace` and `HotPatch.incremental` should pass only `script` when patching the current module. If a module path is supplied, relative paths resolve from the current module full path.
- The [hot reload guide](hot-reload.md) includes a tested patch sequence.
- Check for `export const`, `export enum` and `export native func` before writing a patch. Any of these declarations, including those brought in by `include`, makes the entire module stable. Both patch modes reject stable modules and cannot introduce stable exports. Use `import` to reuse a stable dependency from a dynamic module.
- In incremental patches, reference existing module constants, enums and native functions without redeclaring them. Full replacement of a dynamic module rebuilds these declarations and resets state. Keep typed variable contracts and script type layouts intact.
- An existing runtime module property such as `RATE` is available by name in an incremental patch. Its current value can change type. Use ordinary dynamic operations when a type is unknown.
- Hot patch targets are matched by resolved full path, never by `@module` name. A different path cannot target a loaded module by reusing its name, and an explicit patch name cannot rename a module already loaded at that path. An anonymous patch at the same path preserves the loaded module's explicit name. A new path creates a new named or anonymous module, subject to explicit-name conflict checks.
- Extension packages are opt-in host capabilities. `EngineOptions.Default.Packages` is empty; the host must add `NativePackages.FileSystem` and/or `NativePackages.HttpClient` with `WithPackages` before constructing the engine. Do not register those types with `WithNativeTypes`.
- Import enabled native modules by bare path (`import fs from "fs";`, `import http from "http";`). Bare native paths take priority over the project resolver, while `./fs`, `../fs`, and other relative imports remain project sources.

## Statements

- Empty statement: `;`
- Block: `{ statement* }`
- Define a named function with `func name(args) { ... }` or `func add(Number a, Number b) => a + b;`. An optional return type goes before `=>`.
- Callable type: `type Name();` (weak) or `type Name(Type arg) ReturnType;` (strong). A parameter list distinguishes it from a structural `type Name { ... }`; only `func` defines a body.
- Execution context: `context name;` or `context name as NativeType;` at module scope. Each name aliases `ScriptContext.UserState`. Typed names require a host `[NativeType]` selected with `WithNativeTypes`, `AddNativeType`, or `AddNativeTypes`. Do not generate `$state`.
- External declaration in an `@global()` file: `declare func name(args);`, `declare var name;`, `declare const name;`, `declare type Name { ... }`
- Dynamic binding: `var name;`, `var name = expr;`, `const name = expr;`
- Typed module or local binding: `var Number rate = 1.5;`, `const Array cases = [];`, `export const int32 limit = 10;`
- Typed iteration: `for (var Number item in values) { ... }` checks each value supplied by the iterator.
- Use `var { a: alias, ...others } = obj;` or `var [ first, , third, ...rest ] = array;`. Reassign existing writable names with `[a, b] = [b, a];` or `({x: a} = obj);`.
- Enum: `enum Name { A, B = 3, C }`
- Control flow: `if`, `else`, `switch`, `sync`, `failed`, `while`, `do-while`, `for`, `for-in`, `break`, `continue`, `return`, `throw`, `try`, `catch`, `finally`, `delete`, `debugger`

Use `switch (x) { case 1, 2: return true; default: return false; }` for constant labels. Matching uses `===`. Arms exit automatically. An optional default goes last. A break exits the nearest loop or switch. Continue always targets a loop.

Share one object such as a module-level `const gate = {};` across all readers and writers. Use `sync (gate) { ... }` to wait or `sync (gate, ms) { ... } failed { ... }` to pass the wait policy as a value. Use `-1` to wait indefinitely, zero to try immediately or a positive integer for milliseconds. Explicit `null` is invalid. Only unsuccessful acquisition runs `failed`. Exiting releases the lock and propagates errors.

Use `do { work(); } while (ready);`, `for (;;)`, `for (var i = 0, j = 9; i < j; i++, j--)` or `for (const item in values)`. Each iteration gets its own constant.

Declarations can share a keyword, as in `var a = 1, b = a + 1;`. A type annotation applies to a single name and requires an initializer. Use `var Array pending = null;` for a reference that will be assigned later. Numeric and Boolean contracts reject `null`.

Read typed module variables directly, including inside functions. `var Number rate = value;` checks the initial value and subsequent writes. `var rate = value as Number;` checks only the initial value. A failed write leaves the previous value intact. `const` prevents rebinding and still allows `cases.push(item)`. An `Array` contract leaves element types dynamic.

In `try { work(); } finally { cleanup(); }`, an exception from `work()` is consumed and cleanup runs. To propagate it, add `catch { throw; }` before `finally`.

External `declare` declarations are optional compile-time declarations for host-defined globals. They improve semantic coloring, go-to-definition, and static diagnostics, but host globals still work at runtime without them. They do not create module properties, do not assign `null`, and do not emit runtime initialization code. Put them in one or more `@global()` files when a .NET host defines values or services on `global` and the project wants that compile-time contract:

```as
@global();

declare const APP_VERSION;
declare var ONLINE_TOTAL;
declare func HOST_LOG(message);

declare type Stats {
    static func mean(Number a, Number b) Number;
}

declare type Vec2 {
    constructor(Number x, Number y);
    Number x;
    func length() Number;
}
```

Rules:

- Plain `declare` is only valid inside `@global()` files. `export declare` is invalid.
- The compiler scans resolver-visible project `.as` files and loads `@global()` files before module analysis when they exist.
- Duplicate global declarations across `@global()` files are rejected. Function overloads are not allowed.
- `declare var/const` must declare one simple name and must not have an initializer or destructuring pattern.
- `declare const` participates in compile-time const assignment checks, but reads still resolve from host-defined `global`.
- `declare var` reads and writes resolve through `global` unless shadowed by a local variable.
- Do not use `export const HOST_VALUE;` for host-provided values; that emits a module property initialized to `null` and can hide the host global.
- `declare type` is the script contract for an `[NativeType]`. Static-only
  types omit `constructor` and mark members `static`; constructible types include
  one constructor. Application native types must be selected explicitly with
  `AddNativeType<T>()`, `WithNativeTypes(...)`, or `AddNativeTypes(...)`; that
  selection applies to every domain of the engine. Call
  `options.Compiler.GenerateNativeDeclarations()` in the host to generate one
  resolver-visible file. The compiler checks declared members of registered
  instance types. Only the registered exports authorize native access.
- Use `type Job { Number input; func complete() void; }` for script objects
  with callable fields. Construct with `new Job { input: 1, complete: () => {} }`.
  Supply all declared fields exactly once. Extra fields are dynamic. Deleting
  declared fields or writing invalid values through aliases fails. A wider
  declaration can supply matching fields in any order. Use `value as Job`
  only to check an existing instance or null. Convert plain data by selecting
  fields explicitly in a new initializer. A callback copied to a local of the same
  signature keeps its target, and passing it to dynamic code preserves checks.

## Functions

```as
func add(a, b = 1) {
    return a + b;
}

func collect(first, ...rest) {
    return rest.length;
}
```

Rules:

- Parameter names must be unique.
- A rest parameter must be last.
- A rest parameter collects a fresh array and accepts the optional type annotation `Array`.
- A default is evaluated for an omitted argument. Function and constructor calls inside a default are syntax errors.
- Function declarations inside a block are local to that block.
- Lambdas use `=>` and may have expression or block bodies.
- `native func` requires a return contract. Use `void` for a procedure; it is not an alias for `Null`.
- A NativeType return on `native func` is the CLR type on `$native`. Proven callees keep that instance; only `$typed` converts to `ScriptDatum`.

```as
var inc = x => x + 1;
var add = (a, b = 1) => a + b;
var run = () => { return add(1, 2); };
```

## Scope And Declaration Rules

AuroraScript uses module, function, and block scopes.

- Same scope cannot declare duplicate names.
- Function parameters live in the function root scope.
- A child block may shadow an outer `var`.
- A child block may not redeclare a visible outer `const`.
- `const` cannot be assigned after declaration.
- `const` cannot be mutated by `=`, compound assignment, `++`, or `--`.

Valid:

```as
var a = 123;
{
    var a = 123456;
    console.log(a);
}
```

Invalid:

```as
const a = 123;
{
    var a = 123456;
}
```

Invalid:

```as
const a = 123;
a = { b: 1234 };
```

## Expressions

Literals:

- number: `1`, `1.5`, `10000D` (force `float64`), `1L` (force `int64`), `1UL` (force `uint64`), `0xD76AA478u` (force `UInt32`), `100000` (inferred `Int32` when it fits), hexadecimal `0xFFFF` (integer by default)
- `int8`, `uint8`, `int16`, `uint16`, `int32` and `uint32` are exact Number constraints. Declarations enforce them;
  `as` asserts only the current value and does not pin a weak local's type.
  Narrow integers use the `int32` runtime tag. A `uint32` uses the `float64` tag.
  `2147483647 + 1` widens to 2147483648.
- `Number` accepts `int32`, `float64`, `int64` and `uint64` without rounding.
  `typeof` reports the concrete tag. Use `Number.isNumeric(value)` or `value is Number`
  to test membership and `(float64)value` to allow rounding explicitly.
  Read `MIN_VALUE` and `MAX_VALUE` on the concrete type, such as `int8`,
  `int64` or `float64`. Both `float32` and `float64` have `MIN_SAFE_INTEGER` and `MAX_SAFE_INTEGER`.
- `float32` rounds on stores, arguments, returns, `(float32)x` and `x as float32`. Finite overflow fails. `x is float32` checks exact representability. Arithmetic and `typeof` use `float64`.
- `(int32)value` truncates numeric values toward zero and rejects non-finite
  or out-of-range results. Strings and booleans are not numeric casts.
- Use `(a + b) | 0` or `(a + b) >>> 0` for explicit 32-bit wrapping.
  `>>` is signed for all Number values, including `U` literals; `>>>` is unsigned.
- Strong boundaries reject known mismatches during compilation and dynamic
  mismatches at runtime. Structural assertions check fields; aliases and unknown
  calls invalidate the proof for unchecked field reads. Reference types accept
  null, value types do not. Callable annotations are contracts, not just hints.
- exact 64-bit integers: lowercase `int64` / `uint64` are runtime types
  (`typeof 1L` is `"int64"`, `typeof 1UL` is `"uint64"`). Same-kind arithmetic
  wraps like CLR `long`/`ulong`, including integer `/`. Combining with `int32` in `+`, `-` or `*` keeps the
  64-bit type. Combining with `float64` or the other signedness produces `float64`. Persist with `tdoc Int64` /
  `tdoc UInt64` or `Int64Array` / `UInt64Array`. Out-of-range suffixes fail
  at compile time.
- string: `'text'`, `"text"`
- template string: `` `value=${expr}` ``
- regex literal
- boolean: `true`, `false`
- null: `null`

Collections:

```as
var array = [1, 2, null];
var object = { name: "Aurora", count: 1 };
var shorthand = { object };
var merged = { ...object, count: 2 };
```

Access and calls:

```as
object.name;
object["name"];
array[0];
fn(1, 2);
fn(...array);
new StringBuffer("");
```

Operators, high to low:

1. grouping, array/object literal, member access, index, function call
2. `new`
3. postfix `++`, `--`
4. prefix `...`, `++`, `--`, `!`, `~`, unary `-`
5. `typeof`, `in`, `is`, `is not`, relational `< <= > >=`
6. `* / %`
7. `+ -`
8. `<< >> >>>`
9. `== != === !==`
10. `&`, `^`, `|`
11. `&&`, `||`
12. `??`
13. `condition ? yes : no`
14. `= += -= *= /= %= &= |= ^= <<= >>= >>>= ??=`, `=>`

Assignments and conditionals are right-associative. Function parameters and call arguments accept one trailing comma. Use `??` and `??=` for null-only defaults. Strict equality compares numbers exactly across representations, strings by ordinal text and objects by identity. It keeps `false`, `0` and `"0"` distinct.

Use `value is Number` for a Boolean test. In `if` and `while`, `value is Number n` binds the matched number once. Use `if (value is not Number n || n <= 0) return 0;` to guard a subsequent use of `n`. A null value matches only `Null`. A failed type match makes `is` false and `is not` true.

`typeof` results:

- lowercase for primitives and privileged kinds: `"null"`, `"boolean"`, `"int32"`, `"float64"`, `"int64"`, `"uint64"`, `"string"`, `"object"`, `"array"`, `"date"`, `"regex"`, `"function"`, `"type"`, `"error"`, `"clr:function"`, `"clr:bonding"`
- `"type"` for infrastructure NativeTypes (`Math`, `JSON`, `XML`, `XmlDocument`, `XmlElement`, `TDoc`, `console`, `Conv8`, `HotPatch`) and host types registered with `WithNativeTypes` / `AddNativeType`
- constructor names for native objects stored as `ValueKind.Object`: `"Int8Array"`, `"UInt8Array"`, `"Int16Array"`, `"UInt16Array"`, `"Int32Array"`, `"UInt32Array"`, `"Int64Array"`, `"UInt64Array"`, `"Float32Array"`, `"Float64Array"`, `"BooleanArray"`, `"StringBuffer"`, `"HashMap"`, `"Path"`
- Do not assume JavaScript `typeof new Int8Array() === "object"`. Use `typeof bytes == "Int8Array"` or `check Int8Array bytes`.
- Plain host classes share `ValueKind.NativeObject`. `typeof` returns the nearest `[NativeType]` name. They expose only exported members and optional instance properties enabled by `IDynamicExtensible`.

## Template Strings

```as
return `[ ${0 + 10} - ${1 + 10} ]`;
```

Semantics:

- Interpolation uses `${ expression }`.
- Parts evaluate left to right.
- The compiler emits small templates through concat-style code and larger templates through `StringBuilder`-style code.
- Module-level primitive constants and enum members can be folded across imports. A constant template string requires every part to be compile-time evaluable.

## Runtime Globals

Constructors and globals:

- `Array`, `String`, `Boolean`, `Object`, `Number`, `Date`
- `Error`, `HashMap`, `Regex`, `Proxy`, `StringBuffer`, `Path`
- Packed arrays: `Int8Array`, `UInt8Array`, `Int16Array`, `UInt16Array`, `Int32Array`, `UInt32Array`, `Int64Array`, `UInt64Array`, `Float32Array`, `Float64Array`, `BooleanArray`
- Infrastructure Types (`typeof` is `"type"`; `new` fails): `console`, `JSON`, `XML`, `XmlDocument`, `XmlElement`, `TDoc`, `Math`, `Conv8`, `Env`, `HotPatch`

Common APIs:

- `console.log(...values)`, `console.error(...values)`, `console.time(label)`, `console.timeEnd(label)`
- [XML documents](xml.md) use `XML.parse(text)`, `XML.create(localName)` and `XML.stringify(doc, indented = false)`. Traverse elements with `doc.root.child(name)` and `element.next(name)` until `null`.
- `JSON.parse(text)`, `JSON.stringify(value, indented = false)`
- `JSON.stringify` enumerates NativeType instances normally: exported enumerable Native fields and enumerable dynamic properties are included; Native methods are not.
- `TDoc.parse(text)`, `TDoc.stringify(value, indented = false, emitTypes = false)`；`emitTypes = true` 强制输出所有可用类型名
- TDoc numeric field tags are `Int8`, `UInt8`, `Int16`, `UInt16`, `Int32`, `UInt32`, `Int64`, `UInt64`, `Float32` and `Float64`. TDoc also accepts their lowercase script names. For example, `tdoc { Int8 a 127, int32 b 127, float64 c 127 }` serializes as `{Int8 a 127,Int32 b 127,Float64 c 127}`. `TDoc.parse` restores these field checks. A bare number carries no width information.
- Native TDoc literals use `tdoc [TypeName] value`, for example `const value = tdoc Object { readonly String id user.id, enabled true, };`. Concrete registered NativeTypes that implement `INativeTypedDocument` can be named directly (`tdoc Vec2 { x 3, y 4 }`, `tdoc Vec2 [3, 4]`, `tdoc Flag false`, `tdoc User "a,b"`). `WriteTypedDocument` chooses the canonical object, array, or scalar body. Use `[readonly] [Type] name expression`, `tdoc (expression)` or `tdoc Type(expression)`. Two bare identifiers before brackets, subtraction or a single argument require a valid type in the first position. Parentheses around a value cannot disambiguate a bare name. Write `Number first arr[0]`, `Number result value - 1` or quote a key such as `"Number"` or `"user name"`. Property names and type names are static. Script types support `tdoc Point { x a, y b }`. Explicit fields check initialization and later writes. Standalone `.tdoc` documents and `TDoc.parse` accept literal data only, without the `tdoc` prefix.
- `Math.PI`, `Math.E`, `Math.Tau`, `Math.abs`, `Math.max`, `Math.min`, `Math.random`, `Math.log`, `Math.pow`, `Math.exp`, `Math.cos`, `Math.sin`, `Math.tan`, `Math.acos`, `Math.asin`, `Math.atan`, `Math.floor`, `Math.round`
- `Env.ticks()` returns monotonic 100-nanosecond ticks as `int64`; `Env.elapsedMs()` returns elapsed milliseconds as `Number`.
- `Conv8` on `UInt8Array` only: `BYTES1`/`BYTES2`/`BYTES4`/`BYTES8`; `get`/`set` for bool, int8–64, uint8–64, float32/64 (`littleEndian` default `true`); `getString(buffer, offset, byteLength)` / `setString(buffer, offset, value)` as UTF-8. `Conv8.getInt64`/`getUInt64` still round-trip through `Number`; prefer `Int64Array`/`UInt64Array` or `int64`/`uint64` locals for exact 64-bit values.
- Array: writable `length` (shrinking truncates; growing appends `null` slots), `push`, `pop`, `sort`, `join`, `slice`, `reverse`, `unshift`, `shift`, `concat`, `find`, `findIndex`, `findLast`, `findLastIndex`, `map`, `filter`, `some`, `every`, `flat`, `reduce`, `indexOf`, `lastIndexOf`, `has`
- String: `length`, `contains`, `indexOf`, `lastIndexOf`, `startsWith`, `endsWith`, `substring`, `split`, `match`, `matchAll`, `replace`, `padLeft`, `padRight`, `trim`, `trimLeft`, `trimRight`, `slice`, `toString`, `charCodeAt`, `toLowerCase`, `toUpperCase`. `String(value)` and `new String(value)` share one factory and return a primitive string. Proven string receivers call native Cores; `substring`/`slice` take `int` indices where the second argument is **end**, not length.
- Number / int64 / uint64: `toString([radix])`. Number uses current-culture decimal and Int32 hex for radix 16. Exact 64-bit values never go through double: no-arg `toString` is invariant decimal; `toString(16)` is full-width uppercase hex.
- StringBuffer: `append`, `insert`, `appendLine`, `clear`, `release`, `stringAndRelease`, `toString`
- Path constructor/static: `new Path(root, ...segments)`, `Path.of(root, ...segments)`, `Path.isPath(value)`, `Path.join(root, ...segments)`, `Path.baseModule(...segments)`, `Path.normalize(path)`, `Path.directoryName(path)`, `Path.fileName(path)`, `Path.extName(path)`, `Path.protocol(path)`, `Path.changeExt(path, extension)`, `Path.isRooted(path)`, `Path.isUnderRoot(root, path)`, `Path.currentFile()`, `Path.currentDirectory()`
- Path instance: `append(...segments)`, `reset(root, ...segments)`, `changeExt(extension)`, `directoryName()`, `fileName()`, `extName()`, `protocol()`, `clone()`, `toString()`

Constructor signatures are also available in `schema/runtime-api.json` under each constructor global's `constructors` array:

- `new Array(length?: number): array` creates null slots. `Array.withCapacity(n)` reserves storage with length zero.
- `new String(value?: any): string` — same factory as `String(value)`; always a primitive string
- `new Boolean(value?: any): boolean`
- `new Object(prototype?: object): object`
- `new Number(value?: any): number`
- `new Date(value: number|string): date`; use `Date.now()` or `Date.utcNow()` for the current time.
- Type objects require `new`, including Date, Array, Object and host NativeTypes; only Number, Boolean and String allow direct conversion calls. Aliases and spreads do not bypass this rule. Static methods such as Date.parse remain callable.
- `new Error(message: string): Error` — the instance exposes a read-only `message` string. Catch variables also receive an `Error` instance.
- `new HashMap(capacity?: number): HashMap`
- `new Regex(pattern: string|Regex, flags?: string): Regex`
- `new Proxy(target: object, options: object): Proxy`; `options` must provide `get` and `set`.
- `new StringBuffer(initialValue?: string): StringBuffer`
- `new Path(root?: string|Path, ...segments: string|Path): Path`

Path rules:

- `Path` normalizes text with `/` separators and supports protocol roots such as `mem://app` and `asset://pkg`.
- `Path.join`, `Path.baseModule`, `Path.currentFile`, and `Path.currentDirectory` return strings.
- `Path.extName(path)` and `path.extName()` return the extension including the leading dot, or an empty string when absent.
- `new Path(...)` and `Path.of(...)` return mutable `Path` objects; `append`, `reset`, and `changeExt` mutate and return the same `Path`.
- `Path` objects support `==` by normalized path text value.

## Opt-In Native Packages

These packages are not runtime globals. Generated code may use them only when the host contract explicitly enables the corresponding `NativePackages` definition. Proven `import fs from "fs"; fs.readText(path)` calls compile to Host Cores (`ReadTextCore`) when the argument type is proven; assigning the module to another name keeps the dynamic adapters.

File-system module:

```as
import fs from "fs";
```

- Every path argument accepts `string|Path`.
- Reads: `readText(path): string`, `readBytes(path): UInt8Array`.
- Writes: `writeText(path, text)`, `writeBytes(path, bytes)`, `appendText(path, text)`, `appendBytes(path, bytes)` return `boolean`.
- Inspection: `exist(path)`, `isFile(path)`, `isDir(path)` return `boolean`; `size(path)` returns file bytes and rejects directories.
- Directories: `mkDir(path): boolean`; `dir(path): string[]` returns ordinal-sorted top-level names.
- Changes: `copy(source, destination, overwrite?)`, `move(source, destination, overwrite?)`, and `delete(path, recursive?)` return `boolean`. Overwrite and recursive behavior must be enabled explicitly.
- File-system failures become `AuroraRuntimeException`; recursive directory copy does not follow directory links.

HTTP client module:

```as
import http from "http";
```

- Synchronous: `request(method, url, options?)`, `get/delete/head(url, options?)`, and `post/put/patch(url, body?, options?)` return a buffered response.
- Callback versions use the `Async` suffix and require the callback as the final argument: `requestAsync`, `getAsync`, `postAsync`, `putAsync`, `patchAsync`, `deleteAsync`, and `headAsync`.
- Async scheduling returns `true`. Success calls `callback(null, response)`; transport, timeout, and response-reading failures call `callback(error, null)`.
- Options: `headers` is an object of string or string-array values; `body` is `string|UInt8Array`; `contentType` is a non-empty string; `timeout` is a positive integer in milliseconds.
- Response fields: `status`, `statusText`, `ok`, final `url`, lowercase-key `headers`, decoded `body` and `text`, and raw `bytes: UInt8Array`.
- HTTP 404/500 remain normal responses with `ok = false`. Redirects and common decompression are automatic; cookies are not retained.

## Analysis and verification

Use the [performance guide](performance-best-practices.md) to interpret compiler choices. Use [tested examples](../examples/examples.manifest.json) for inputs and expected results. The compiler reports a source range, stage, severity and code for each diagnostic. Look up the code with `aurora_explain_diagnostic`.
