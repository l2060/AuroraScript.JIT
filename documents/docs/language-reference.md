# AuroraScript Language Reference

> This document is the machine-readable companion to the English wiki Language Guide; use it for parser and runtime details, while the wiki page provides the author tutorial.

This document summarizes language features supported by the current parser, binder, compiler, and runtime.

## Author Tutorial

AuroraScript is dynamically typed by default. Optional variable, parameter, return, field and callable annotations define checked contracts. The compiler can use native storage whenever it preserves script semantics. See the [language design principles](language-design.md) for the boundary between contracts and optimization.

### 1. Create a module

Put `@module(NAME);` at the beginning of a module when host APIs or script `global.getModule` need a stable lookup name. Comments and blank lines may precede it, but no other effective statement may come first.

```as
// math.as
@module(MATH);

func square(value) {
    return value * value;
}

export func add(left, right) {
    return left + right;
}
```

The host builds the source through its configured `SourceResolver`, then calls an exported function by module name and export name. A source without `@module` is anonymous: it can still be imported by path, but it is not available to host `GetModule`, `GetMethod`, or `Execute` calls or to script `global.getModule` by name. The compiler never derives a default name from the source filename or path.

The explicit name is a lookup label, not module identity. Each resolved source is identified by its normalized absolute file path or virtual `ScriptSourceReference.FullPath`; imports, dependency ordering, generated module access, and runtime registration use that path. Consequently, anonymous files with the same filename in different directories can be compiled together. Name-conflict checks apply only to explicit `@module` names.

Scripts normally use `import` for dependencies. When a module must be selected dynamically by its explicit name, `global.getModule("NAME")` returns the already loaded module object or `null`. This lookup does not import a source and does not add a name key to the path-keyed `global.modules` registry.

### 2. Import or include dependencies

```as
// main.as
@module(MAIN);
import math from "./math";

const OFFSET = 2;

export func run(value) {
    return math.add(math.square(value), OFFSET);
}
```

`import Alias from "path";` binds one local name to the dependency's exported module object. `include "path";` instead merges another source file into the current module and exposes its private declarations directly. Both declarations must be at the top of the module, before ordinary declarations, and paths are resolved by the host resolver. The language does not provide named-import braces, default exports, or wildcard imports.

External reads and member calls to unexported module members return `null`. The hidden
function body is not executed, but call arguments are still evaluated. This also applies
to computed member names and spread calls. An ordinary `null()` call remains an error.

The host may opt in to NativePackages through `EngineOptions.Packages`. Shipped packages use bare imports such as `import fs from "fs";` and `import http from "http";`; they are not global objects and are unavailable when the host has not enabled them. A relative path such as `./fs` remains a project-source import even when the `fs` package is enabled.

### 3. Bind execution context

`context name;` and `context name as NativeType;` alias the current `UserState` object for this module. They are not properties of a session bag. Multiple names are allowed; every name still refers to that same instance, and a function that uses several names caches each one in its own local.

```as
context bag;
context player as UserState;

export func tick() Number {
    return player.x;
}

export func dump() {
    return bag.name;
}

export func both() Number {
    return player.x + bag.y;
}

export func current() UserState {
    return player;
}
```

Each function loads a typed context once and casts it to the selected host class. Field reads and method calls can then use that CLR reference directly. An untyped context uses the same exported members and dynamic properties as a regular argument. Script NativeType names are valid function return contracts. An `export native func player() UserState` entry returns the CLR `UserState` instance on the `$native` path; proven call sites invoke members without wrapping through `ScriptDatum`. Context names cannot be exported. A parameter or local of the same name shadows the context. The type listed after `as` must be a host `[NativeType]` selected with `WithNativeTypes`, `AddNativeType`, or `AddNativeTypes`.

### 4. Declare variables and constants

```as
var total = 0;
var pending;       // null when no initializer is supplied
const limit = 100;

total += 1;
if (total < limit) pending = total;
```

`var` is reassignable; `const` prevents assignment, compound assignment, and increment/decrement after declaration. `const` fixes the binding, not the referenced object:

```as
const settings = { retries: 2 };
settings.retries = 3; // allowed
// settings = {};     // compilation error
```

Enum members are read-only. An incremental patch can reference existing module constants and enums by name. A replacement initializes them again. A module containing `export const`, `export enum` or `export native func` rejects both patch modes. See [patch boundaries](host-integration.md#patch-boundaries).

Runtime properties retain dynamic behavior. For example, after a method sets `m.RATE = 1.5` on its module, a later incremental patch can read `RATE` directly. If the property subsequently contains the string `"2"`, the expression `RATE + 1` evaluates to `"21"`.

Optional annotations go between the keyword and the name. A typed local or module variable requires an initializer. A typed iteration variable receives its value from the iterator on each step.

```as
var Number rate = 1.5;
const Number scale = 2;
func total(values) {
    var Number sum = 0;
    for (var Number value in values) sum += value;
    return sum * rate * scale;
}
```

Initializers, assignments, compound assignments, increments and decrements must satisfy the contract. This also applies to writes through closures and module properties. A failed check leaves the destination unchanged. Reference contracts accept an explicit `null`. In `var rate = value as Number`, only the initializer is checked and later assignments remain dynamic. An annotation applies to a single binding. Destructuring uses a binding pattern and an initializer.

A declaration can bind several names in source order. Each annotation applies only to the following name. Destructuring requires an initializer.

```as
var Number start = 1, end = start + 9;
const left = 0, right = 10;
var { name: displayName, age, ...details } = person;
var [first, , third, ...rest] = values;
```

Duplicate declarations in one scope are rejected. A child block may shadow an outer `var`, but may not redeclare a visible outer `const`. Use `var` or `const` for declarations. The language has no `let` keyword.

### 5. Define functions and methods

A single trailing comma is allowed in a nonempty parameter or argument list, including a lambda or constructor call. For example, `func add(a, b,) { return a + b; }` accepts `add(1, 2,)`. A trailing comma adds no argument. Empty positions within the list are invalid.

`func` is the only keyword that defines a function body. Types remain
optional. A function without a return contract keeps the normal weakly typed
behavior; a type name after the parameter list adds an exact boundary contract:

```as
func clamp(value, minimum, maximum) {
    if (value < minimum) return minimum;
    if (value > maximum) return maximum;
    return value;
}

func sum(first, ...rest) {
    var total = first;
    for (var item in rest) total += item;
    return total;
}

func add(Number left, Number right) Number {
    return left + right;
}

export native func distance(Number dx, Number dy) Number {
    return Math.sqrt(dx * dx + dy * dy);
}
```

For a single expression, write `=> expression;` after the parameters or
the return type. The semicolon is required. The expression is evaluated
once and its result is returned. An explicit `void` return type discards
the result. Parameter checks, return checks and scoping follow the same
rules as a block body. Each function in a scope needs a distinct name.

```as
func addAny(a, b) => a + b;
func addNumbers(Number a, Number b) => a + b;
func addInts(int32 a, int32 b) => a + b;
func checkedSum(int32 a, int32 b) int32 => a + b;
```

`addAny` also permits string concatenation. `addNumbers` accepts exact
64-bit integers. `addInts` checks its inputs and returns a `float64` sum.
`checkedSum` also requires the result to fit in `int32`.

Parameter positions require names. Ordinary functions and lambdas evaluate a default only when the caller omits that argument. Passing `null` supplies a value. Default expressions must be free of function and constructor calls. A trailing `...xs` collects the remaining arguments into a fresh mutable `Array`, including an empty array when none remain. Its optional annotation is `Array` and it has no default.

Functions are values. An object can store one in a property.

```as
var operations = {
    add: (left, right) => left + right,
    format: value => `#${value}`
};
return operations.format(operations.add(20, 22));
```

Lambdas can have an expression body or a block body and can capture outer bindings.

Callable contracts use the same `type` keyword as structural types. A
parameter list selects a callable type, while a member block selects a
structural type:

```as
type Callback();
export type Predicate(Number value, Array items) Boolean;

func apply(Predicate callback, Number value, Array items) Boolean {
    return callback(value, items);
}
```

A declaration without parameter and return types is weak and preserves dynamic
invocation. Any parameter or return annotation makes a callable strong. Strong calls validate declared argument types, arity and the declared result on both native and dynamic paths. A complete signature supplies contextual
lambda parameter types, and permits a compatible non-capturing function value
to expose a guarded native entry. Calls fall back to the ordinary Datum closure
when no matching native entry exists.

A script function assigned to a strong signature must have the same number
of parameters, including parameters with defaults. A variadic implementation
can accept a signature covering at least its fixed prefix. Types declared by
both sides must agree, including the defining module of a named type.
Known mismatches fail compilation. For a dynamically obtained script function,
the same checks run when it enters the strong binding, before the target body
can execute. Unannotated slots and host callables without script signature
metadata still receive argument and result checks at invocation.
Both typed and untyped callable declarations check the actual host value.
A property accessor cannot be bound as a function. Its result may be callable.
A dynamic parameter slot can accept a more specific implementation. For
example, `type Read(key) Number;` accepts a function whose parameter is
`String key`. Calling it with a numeric key still fails the implementation's
parameter check.

A strong callable retains its argument count, parameter checks and return contract
when stored, captured, obtained from a typed field or returned to an untyped caller.
A callable declared `void` discards the target's result: calls used as values
produce `null`, including dynamic fallback and spread calls. An `@global()` declaration file uses
`declare type Callback(...);` for a host-provided callable type.

`native func` is an explicit module-scope ABI contract. It emits a
`ScriptContext`-aware CLR-native entry for declared numeric, boolean, array,
packed-array, and host NativeType parameters and returns, while retaining
`ScriptDatum` for dynamic slots. A declared NativeType return is the CLR type
itself (`UserState player$native(...)`), not `ScriptDatum`; only the `$typed`
shell converts at a dynamic boundary. The host is responsible for supplying a
matching `UserState` object. Dynamic expressions inside the body remain valid
and cross a Datum boundary locally; they do not disable native storage in the
rest of the function.
Exported functions and private functions used as values also receive a
Datum-compatible closure shell. A qualified call to an imported exported
native function calls its native entry directly when every native argument is
proven compatible; otherwise it uses that shell. Native functions require a
return contract. Use the contextual return type `void` for procedures:

```as
native func clear(Cache cache) void {
    cache.size = 0;
}
```

The CLR native entry then returns `void`; falling through and bare `return;`
are valid, while `return expression;` is rejected. A direct native call used
as a statement does not materialize a result. Dynamic, exported, or
value-producing calls observe `null`, matching a host `[Export]` method
whose CLR return type is `void`. `void` is not an alias for `Null`; it is valid
only as an ordinary/native function or callable return contract, not on parameters, fields, or assertions.

Native functions may use trailing primitive defaults that the compiler can evaluate as constants,
but the default must exactly match an explicit `Number`, `Boolean`, `String`, or
`Null` parameter type. They cannot use rest parameters and cannot be assigned. In a dynamic
module, an incremental patch may add a non-exported native function. Use a full
replacement to change its implementation. The emitted native
method contains the function body directly. It does not enter a script frame
or add an exception wrapper. Runtime error conversion derives native function
names from the CLR exception stack and combines them with recorded source
locations.

### 6. Choose a value type

The source-level primitive and collection forms are:

| Type | Script spelling and construction | Notes |
| --- | --- | --- |
| `Number` | `func step(Number x) Number { return x + 1; }` | Accepts `int32`, `float64`, `int64` and `uint64`. Preserves the value and its numeric tag. |
| `float32` | `var float32 x = 0.1;` | Rounds to IEEE 754 single precision at the declared boundary. Arithmetic uses double precision. |
| `float64` | `3.14`, `6e2`, `10000D` | IEEE 754 double. Use `D` to force floating-point arithmetic. |
| `int8`, `uint8` | `var uint8 alpha = 255;` | Integers in -128..127 or 0..255. Both use `int32` values. |
| `int16`, `uint16` | `func read(uint16 index) int16` | Integers in -32768..32767 or 0..65535. Both use `int32` values. |
| `int32` | `42`, `func index(int32 value) int32` | Exact signed 32-bit integer. `typeof 42` is `"int32"`. |
| `uint32` | `func word(uint32 value) uint32`, `0xD76AA478u` | Exact unsigned 32-bit constraint. Native calls use `UInt32` and dynamic values use the `float64` tag. |
| `int64` | `1L`, `9223372036854775807L`, `func id(int64 v) int64` | First-class signed 64-bit integer. `typeof` is `"int64"`; `new int64` is invalid. Same-kind arithmetic wraps like CLR `long`. |
| `uint64` | `1UL`, `18446744073709551615UL`, `func id(uint64 v) uint64` | First-class unsigned 64-bit integer. `typeof` is `"uint64"`; `new uint64` is invalid. Same-kind arithmetic wraps like CLR `ulong`. |
| integer hex | `0xFFFF`, `0xD76AA478u`, `0x100000000L`, `0x8000000000000000UL` | Unsuffixed hexadecimal literals also have Number semantics. The suffixes `L`, `I`, `U` and `UL`/`LU` select `Int64`, `Int32`, `UInt32` and `UInt64` respectively. Suffixes ignore case. `D` is a hex digit. |
| `string` | `'text'`, `"text"`, `` `value=${expr}` ``, `\|> line` | Immutable UTF-16 text. Templates interpolate expressions. A block string consumes one space or tab after each marker and preserves subsequent whitespace and line breaks. |
| `boolean` | `true`, `false` | Boolean value. |
| `null` | `null` | Missing value. |
| general `array` | `[1, "two", null]`, `new Array(n)` | Growable and heterogeneous; `new Array(n)` creates `n` null slots. |
| plain `object` | `{ name: "Aurora", ...other }` | Mutable property map. |
| `function` | `func f() {}`, `x => x` | Runtime `typeof` name for callable values/closures; named callable contracts use `type Name(...);`. |
| `regex` | `/pattern/flags`, `new Regex(pattern, flags)` | Regex values are immutable. Literal flags are `g`, `i`, `m`, `u`, and `y`. |
| `enum` | `enum Mode { Read, Write = 4 }` | Object whose members are 32-bit integer numbers. |

A script object type declares permanent field contracts. Construct it explicitly.

```as
export type Point { Number x; Number y; }
type Sample { String label; Number y; Number x; }

func add(Point p) Number { return p.x + p.y; }

func example() Number {
    var x = 1;
    var p = new Sample { x, y: 2, label: "origin" };
    var alias = p;
    return add(alias);
}
```

Supply each declared field exactly once, including nullable fields. Initializers
evaluate in source order and allow extra fields and shorthand. Spread is rejected.
An imported declaration uses `new models.Point { x: 1, y: 2 }`.

A value can flow to another script object type when its declaration includes
every required field with an identical contract, in any order. Mutable nested
fields require the same declaration and callable fields require matching signatures.
Extensions never grant compatibility. A weak binding may be rebound and lose its
inferred type. Typed bindings, statically known parameters and returns require
proof of compatibility or null. For dynamic data, `raw as Point` checks an
existing instance and preserves its identity. It cannot turn a plain object into
a Point. To import data use `new Point { x: raw.x, y: raw.y }`.

A field can declare its callable signature inline. The following loop checks
each array element against the structural type before entering the loop body.

```as
type TestCase {
    String name;
    func method() void;
}

func runTests(Array cases) {
    for (var TestCase item in cases) {
        console.log(item.name);
        item.method();
    }
}
```

`func method() void;` has the same contract as a field of type
`type Action() void;`. It takes zero arguments and discards the result.
The object supplies the function value. No receiver is passed implicitly.
`func scale(Number n) Number;` checks both the argument and the result.
A fully untyped signature such as `func notify(value);` keeps dynamic arity.
Fields and methods share one namespace. Inline signatures cannot have bodies,
default values or rest parameters.

Declared fields reject deletion and incompatible writes, including writes through
weak aliases, computed keys and host property APIs. A failed write preserves the
old value. Extra fields remain dynamic and can be deleted. A dynamic call or typed
loop binding checks the instance against its domain's declarations. Reading a field
does not traverse the object graph or trigger unrelated getters. Create a fresh
domain when changing field layouts during hot reload.

An assertion checks the current value. It does not permanently type a weak binding.
For example, `var n = 1 as int32; n = 1.5;` is valid.

A local callback copied to another local with the same signature declaration
keeps its checked target. Passing it to dynamic code still exposes a callable
that checks arguments and results.

The 8-bit and 16-bit constraints accept finite integral numbers and reject negative zero.
A check applies to a declaration, assignment, argument, return, field or `as` expression.
Native signatures preserve the corresponding signed or unsigned CLR parameter and return widths.
Arithmetic widens. Adding two `uint8` values of 200 and 100 gives 300. Storing
that result in a `uint8` binding fails before the write. `typeof` reports
`"int32"`. Packed array element stores follow the array's conversion rules.

`int32` requires a finite integral Number in `-2147483648..2147483647`;
`uint32` requires `0..4294967295`. Both reject negative zero. Assertions do not
truncate or wrap. `(int32)value` explicitly truncates a numeric value toward
zero, rejecting non-finite values and results outside the int32 range. It does
not parse strings or convert booleans. Invalid constant casts fail compilation.
The cast has unary precedence: `(int32)123.5 + 1` is `124`.

Use `value is Number` or `Number.isNumeric(value)` to check the tag without
parsing a string or converting a Boolean. Both include NaN and infinities.
`Number.isInteger` accepts both 64-bit integer kinds and integral finite doubles.
A `float32` variable, field, parameter or return value rounds numeric input to
IEEE 754 binary32. Both `(float32)x` and `x as float32` perform the same conversion.
Finite overflow raises an error. Signed zero, NaN and infinities are preserved.
Use `x is float32` to test exact representability without rounding. The rounded
value uses the `float64` runtime tag, and arithmetic continues in double precision.

```aurorascript
var float32 sample = 16777216;
var wide = sample + 1;    // 16777217
sample = wide;            // 16777216
```

`float32.MIN_SAFE_INTEGER` and `float32.MAX_SAFE_INTEGER` are −16777215 and
16777215. `float32.MIN_VALUE` and `float32.MAX_VALUE` are the finite limits.
`MIN_POSITIVE_VALUE` is the smallest positive subnormal and `EPSILON` is the gap above 1.

A `float64` parameter or `value as float64` accepts a 64-bit integer only if the
conversion is exact. Use `(float64)value` to explicitly allow rounding.

Each integer contract provides `MIN_VALUE` and `MAX_VALUE` as compile-time
constants, for example `int8.MIN_VALUE` and `uint64.MAX_VALUE`.
`float64.MIN_VALUE` and `float64.MAX_VALUE` bound the finite double range
from `-1.7976931348623157E+308` to `1.7976931348623157E+308`.
`float64.MIN_POSITIVE_VALUE` is the smallest positive subnormal (`5E-324`) and `EPSILON` is the gap above 1.
`float64.MIN_SAFE_INTEGER` and `float64.MAX_SAFE_INTEGER` describe the
continuous safe integer range of doubles from `-9007199254740991` to
`9007199254740991`. Exact `int64` and `uint64` values can exceed this range.

Unsuffixed integer literals in the signed 32-bit range use `int32`. Larger
integers through 2^53 - 1 use `float64`. Wider integer literals use `int64` or
`uint64` when representable. `L` and `UL` select a 64-bit integer explicitly.
An untyped variable can change its numeric type on assignment.
`2147483647 + 1` yields 2147483648. Remainder by zero on doubles yields NaN,
and floating-point remainders preserve negative zero.
Bounded loops and array indexes retain integer IL. A declared int32/uint32 assignment or
return checks that the result fits. `/` remains floating division;
`((a - b) / c) as int32` asserts an exact quotient, while `(int32)((a - b) / c)`
explicitly truncates it.

For 32-bit bitwise operations on Number values, truncate toward zero and keep
the low 32 bits. NaN and infinities contribute zero bits. `>>` shifts signed
bits and `>>>` shifts unsigned bits. For example, `4294967295 >> 1` is -1 and
`4294967295 >>> 1` is 2147483647. Use `(a + b) | 0` or `(a + b) >>> 0` when intentional 32-bit wrapping
is required, including algorithms using `uint32` parameters and `U` literals.
Numeric constraints have no constructors.

Number, Boolean, float32, float64 and all integer types are nonnullable value contracts.
String, Object, Array, packed arrays, structural, callable and NativeType
references accept null. Missing arguments still follow argument/default rules;
missing and nullable are not new type annotations. There is no `T?` syntax.

`int64` and `uint64` are runtime integers, not Number aliases. `typeof 1L`
is `"int64"` and `typeof 1UL` is `"uint64"`. Same-kind `+`, `-`, `*`, `/`,
`%`, shifts, bitwise ops, and increments wrap like CLR `long`/`ulong`.
Unlike `int32`, same-kind `/` is integer division (`MinValue / -1L` wraps
to `MinValue`). For `+`, `-` and `*`, combining an `int32` with an `int64` or `uint64`
keeps the 64-bit kind. For example, `9007199254740993L + 1` yields
`9007199254740994L`. Mixing signed and unsigned 64-bit integers or adding
`1D` selects floating-point arithmetic. Numeric comparisons
preserve the exact integer operand even when the other operand is a double.
For example, `9007199254740993UL > 9007199254740992` is true.
`>>>` on `int64` yields
`uint64`. Checked `int64`/`uint64` boundaries accept the matching kind, a
Number that is an exact in-range integer, or the other 64-bit kind when the
magnitude fits. Object
keys keep exact 64-bit identity, including values past
`float64.MAX_SAFE_INTEGER`. Persist them with `tdoc Int64` / `tdoc UInt64`
or packed `Int64Array` / `UInt64Array`. JSON parse keeps integers inside
the safe-integer range as `Number` and wider exact integers as `int64` or
`uint64`. Frozen Int64/UInt64 prototypes format with `toString()` as invariant
decimal and `toString(16)` as full-width uppercase hex; other radices stay
decimal. These paths never convert through `Number`. Out-of-range suffixes such as `9223372036854775808L` are compile
errors. Packed-array checks are nullable:
`null as Float64Array` returns `null`, and a `null` argument is inferred from
a declared `Float64Array` parameter without requiring `as`. Non-null values
must still match the exact packed-array type.

Exported shapes can be referenced through an imported module alias:

```as
import models from "./models";

func distance(models.Point point) Number {
    return point.x * point.x + point.y * point.y;
}
```

A shape field may itself be another shape. Nested members stay objects at
runtime; reading through them continues Native derivation:

```as
export type Rect {
    Point origin;
    Number width;
    Number height;
}

func left(Rect rect) Number {
    return rect.origin.x;
}
```

Shapes may reference themselves or other shapes cyclically. Start with a nullable link, then assign the other instance.

```as
export type Node {
    Number value;
    Node next;
}

func tailValue(Node node) Number {
    return node.next.value;
}
```

Mutually recursive shapes are also allowed:

```as
export type Left {
    Number value;
    Right other;
}
export type Right {
    Number value;
    Left other;
}
```

For example, `var node = new Node { value: 1, next: null }; node.next = node;`
creates a cycle. Each assignment checks just the incoming value.

Only `export type` declarations are visible through the alias. Qualified
shape references remain compile-time metadata and do not add runtime module
properties. Their boundaries validate objects just like local shapes. Using an imported type as a value
(`models.Point` in an expression) is rejected at compile time. The alias
itself is still the module instance: `models.add` is a function, `models.Point`
is not a property.

There is no separate `Unit`/`void` value type in the script language.

Common object-like built-ins are `Date`, `Error`, `HashMap`, `Path`, `Proxy`, `Regex`, and `StringBuffer`. Construct them with `new` and use the members documented in `schema/runtime-api.json` and the Script API pages. `TDoc` additionally provides the compiler-recognized `tdoc` expression for typed document values.

### 7. Use packed arrays for homogeneous data

The runtime exposes eleven fixed-length packed arrays:

```as
var signedBytes = new Int8Array(size);
var bytes = new UInt8Array(size);
var shorts = new Int16Array(size);
var unsignedShorts = new UInt16Array(size);
var ints = new Int32Array(size);
var unsignedInts = new UInt32Array(size);
var longs = new Int64Array(size);
var unsignedLongs = new UInt64Array(size);
var singles = new Float32Array(size);
var fractions = new Float64Array(size);
var flags = new BooleanArray(size);
```

Each constructor accepts an optional non-negative length and zero-initializes contiguous primitive storage. `length` is read-only; `push`, `pop`, and element deletion are not supported. A general `Array` has writable `length`: shortening clears removed elements, while growing appends `null` slots. Use a general `Array` when the collection must grow or contain mixed values. `Int64Array` and `UInt64Array` reads produce exact `int64` and `uint64` values, respectively; they do not round through Number.

Numeric array indices truncate toward zero. The result must fit a signed 32-bit
integer. Non-finite indices and values outside that range raise a script error.
A negative index on an ordinary array counts from the end. Packed arrays require
an index in the range 0 through `length - 1`. Out-of-range access raises a
catchable error. The runtime supplies the error text, which can vary by platform
and locale.

For an ordinary `Array`, `Object.freeze(array)` prevents changes to elements,
length and order through any script alias. Packed arrays share mutable CLR
storage. Calling `Object.freeze` on a packed array raises a script error and
leaves the array writable. Freezing a containing object protects the property
binding. Its packed array elements remain writable.

Writes to 8-, 16- and 32-bit integer arrays truncate the Number toward zero and
keep the low bits of the element width. NaN and infinities store zero. This
conversion affects storage only. With a zero-initialized `Int32Array` named
`a`, `var n = a[0] += 1.75;` yields 1.75 for `n` and stores 1 in `a[0]`.
A compound assignment evaluates its target and index once. An outer type
assertion runs after the write.

`Conv8` reads and writes scalars and UTF-8 text on a `UInt8Array` only. Multi-byte integers and floats take `littleEndian` (default `true`). `typeof Conv8` is `"type"`; `new Conv8()` fails. There is no script `Encoding` global.

`typeof` reports the constructor name for these packed arrays (`"Int8Array"`, `"UInt8Array"`, and so on). They remain object-backed `ScriptDatum` values; they do not consume a dedicated `ValueKind` bit. `value as Int8Array` is the exact assertion used by the typed backend, while `typeof value == "Int8Array"` is the dynamic name check.

### 8. Understand the strong-typing path

The compiler performs flow analysis rather than requiring explicit annotations. Stable numbers, booleans, integer loop variables, and known packed-array references can be emitted as native CIL locals and direct array accesses. When a value is put in a dynamic object, read through an unknown property, passed to an unknown host callback, assigned an unrelated kind, or otherwise escapes the proven flow, the compiler boxes it into the normal `ScriptDatum` representation.

This path exists for three practical reasons:

1. Native locals avoid temporary `ScriptDatum` construction and boxing in numeric loops.
2. Packed arrays use contiguous primitive storage instead of one dynamic slot per element.
3. Explicit `native func` calls can avoid generic property lookup and dynamic dispatch.

It is therefore an optimization and a semantic boundary, not a second statically typed source language. Dynamic scripts remain valid, and unsupported local flow safely falls back to the dynamic path. To help inference, keep hot locals single-kind, cache an invariant `length`, keep packed arrays in locals, and avoid unknown callbacks in the inner loop. Function-call ABI optimization is explicit: use `native func` when a callable native ABI is required.

### 9. Handle host globals and compile blocks

Host globals can be described for tooling in a separate declaration file:

```as
@global();

declare const APP_NAME;
declare var ONLINE_TOTAL;
declare func HOST_LOG(message);
```

Native host types use `declare type`. For a registered native instance type,
the linker checks the declared subset of constructors, fields and methods
against the actual exports. Registration determines whether `new` and direct
member access are available. A declaration alone cannot grant either.
Declarations for unregistered dynamic host objects serve as editor metadata.

A host type can declare several overloads of the same method. Static and
instance members have separate scopes. Overloads differ in parameter count,
ordered parameter types or the rest marker. Return types, names of parameters
and default values cannot distinguish overloads. Fields cannot share a name
with methods in the same scope. At most one constructor is allowed.

```as
@global();
declare type Reader {
    static func read(Number id) String;
    static func read(String path, Boolean cached = true) String;
    func append(String text) void;
    func append(Number ...values) void;
}
```

Methods and constructors can describe trailing optional parameters with
compatible literal defaults, followed by an optional rest parameter. Host
defaults supply omitted arguments. The linker verifies any explicit defaults.
The editor shows all signatures and navigates to the matching declaration
when the argument types identify one overload. A weak call can require the
host's dynamic adapter. Script object fields and callable types keep their
single signatures.

For a registered `Vec2` with an exported constructor, write
`var Vec2 v = new Vec2(1, 2);`. An ordinary object literal creates a script
object even in a typed assignment. `var Vec2 v = { x: 1, y: 2 };` fails the
native type check. Passing the literal to a typed parameter or applying
`as Vec2` also cannot construct a host instance. Script object types use explicit initializers such as `new Point { x: 1, y: 2 }`.

A global callable type such as `declare type Handler(Number n) Number;`
defines a signature shared by modules. A global function such as
`declare func echo(Number n) Number;` describes an externally supplied value.
The typed function checks arguments and results even when called through an
alias. A typed global like `declare var Number rate;` checks reads and writes.

```as
@global();

declare type Color {
    constructor(uint8 r, uint8 g, uint8 b, uint8 a = 255);
    static const Color RED;
    static const uint32 RED_RGBA = 0xFF0000FF;
    static const String FORMAT = "RGBA";
    func toRgba() uint32;
    func clone() Color;
}

declare type Stats {
    static const Number PI = 3.141592653589793;
    static func mean(Number a, Number b) Number;
}

declare type Vec2 {
    constructor(Number x, Number y);
    Number x;
    func length() Number;
    static const Number DIMENSIONS = 2;
    static func from(Number x, Number y) Vec2;
}
```

An `@global()` file may contain only `declare` statements and cannot also contain `@module`, imports, includes, or exports. Declarations do not create runtime values; the host must define them on the script domain. `CompileBlock` accepts a function body with host-supplied parameters and optional leading imports of already loaded modules; other module-only syntax is rejected.

> **Authoring rule of thumb:** use a full module for imports, exports, shared helpers, and host-called entry points; use a `CompileBlock` for a small one-off body; use packed arrays and stable locals for numeric hot paths; use ordinary arrays/objects for flexible application data.

## Lexical Elements

Identifiers may start with ASCII letters, `_`, `$`, or CJK characters in the `0x4e00..0x9fbb` range.
Identifier parts may also contain digits.

Value tokens include strings, template strings, regex literals, numbers, booleans, and `null`.

Line and block comments are accepted by the lexer.

## Module Syntax

```as
@module(TEST);
include "shared";
import UTIL from "util";

export const VALUE = 42;
export var mutable = 0;
export func run() { return VALUE; }
export native func add(Number left, Number right) Number { return left + right; }
```

Rules:

- `@module(NAME);` is metadata, not a function annotation.
- `@module` must be first when present.
- Omitting `@module` leaves the module anonymous; no filename- or path-derived name is created.
- An explicit name is used by host name-based module APIs and script `global.getModule`, and must be unique across explicitly named project and enabled built-in modules.
- Imports resolve source paths and do not depend on the imported module's explicit name.
- `include` and `import` must be at the top of the module.
- A host-enabled native module is imported by its bare module path. Native modules do not become globals, and relative paths continue to resolve as project sources.
- `export` may only appear at module scope.
- `native` is contextual: it modifies a module-scope `func`
  declaration and remains a valid identifier elsewhere.
- `declare` is not valid in modules. Use a separate `@global()` declaration file for host globals.
- Duplicate module-scope names are rejected.

## Declarations

```as
var value;
var value2 = 1;
const name = "Aurora";
enum Mode { Read, Write = 4, Append }
```

Destructuring:

```as
var { name, age } = person;
var [ first, ...rest ] = values;
```

An empty array position skips one element. An array rest binding collects the middle or remaining elements, so `[head, ...middle, last]` reserves the final element. An object alias uses `sourceName: localName`. The final `...rest` creates an object with the remaining own enumerable properties. Exclusion uses the original property names.

Use a flat pattern of existing writable names for reassignment. The right side runs once. Assignment returns the source value.

```as
var a = 1, b = 2, details;
[a, b] = [b, a];
({ name: a, ...details } = person);
```

External declarations:

```as
@global();

declare func HOST_LOG(message);
declare const APP_VERSION;
declare var ONLINE_TOTAL;

declare type Stats {
    static func mean(Number a, Number b) Number;
}
```

`declare` is compile-time only and is only valid inside `@global()` files. A global declaration file must start with `@global();` after only comments or blank lines, cannot also use `@module`, cannot be imported or included, and is not compiled as a module. The compiler scans resolver-visible project `.as` files and loads these optional declarations before module analysis when they exist. Host-provided globals still work at runtime without an `@global()` file; the file exists to improve editor assistance and static diagnostics.

A script directory can contain multiple `@global()` files. The compiler identifies them by the header, independently of the file name. For example, `global.as` can declare host variables and callbacks, and `native.global.as` can contain generated NativeType declarations. Both files contribute to the same global namespace. A type must be declared in a single file.

Global declarations create compiler symbols for binding, duplicate checks, and `const` assignment checks, but do not emit module initialization code or create runtime module properties. `declare var/const` must use one simple name and cannot have an initializer or destructuring pattern. Reads and writes of declared external variables resolve through the script domain `global` unless a local variable shadows the name. Duplicate global names across `@global()` files are rejected; functions do not support overloads. For native instance members, the registered exports supply the compiler's type information.

Built-in types, read-only NativeType registrations and CLR aliases registered at engine creation keep their global bindings across domains and hot patches. Assigning to `Array`, replacing `global["Array"]`, deleting `global.Array` or copying a replacement with `Object.assign` raises a runtime error. A local `var Array` shadows the name within its scope. Array instances still support element writes, `push` and other mutations.

## Scope

Scopes:

- module scope
- function root scope
- block scope
- catch scope

Rules:

- Duplicate declarations in the same scope are rejected.
- Function parameters and function-body root locals share the same function root scope.
- Reading a local `var` before its first write yields `null`, including a read in its own initializer.
- A `catch` variable starts with the error object and can be reassigned to a value of any type.
- A child block may shadow an outer `var`.
- A child block may not redeclare a visible outer `const`.
- `const` cannot be assigned after declaration.

## Control Flow

```as
if (condition) statement else statement
while (condition) statement
do statement while (condition);
for (var i = 0, j = 9; i < j; i++, j--) statement
for (;;) statement
for (i = 0; i < 10; i++) statement
for (var item in values) statement
for (const item in values) statement
for (item in values) statement
try { ... } catch (error) { ... } finally { ... }
throw value;
return value;
break;
continue;
delete target;
debugger;
```

A `do` loop executes its body before the condition. A missing `for` condition is always true. Updates run left to right after each iteration, including after `continue`. Each iteration of `for (const item in values)` gives closures a separate read-only binding.

```as
func category(value) {
    switch (value) {
        case null: return "missing";
        case 1, 2: return "small";
        case "1": return "text";
        default: return "other";
    }
}
```

`switch` evaluates its selector once. Labels use strict equality and must be literals, foldable module constants or enum members. Use a comma to combine labels. Duplicate values, including `1` and `1L`, are rejected. Every branch has its own block scope and exits automatically. Write `{}` for an explicit no-op. A switch requires at least one case. An optional `default` goes last.

`break` exits the nearest loop or switch. `continue` targets the nearest loop. Neither can cross a function boundary.

Inside a catch body, `throw;` rethrows the original exception even if the catch variable has been reassigned.

In AuroraScript, `try { ... } finally { ... }` consumes exceptions from the try block and runs the cleanup. An explicit `catch { ... }` also discards the error. Use `catch (error) { ... }` to inspect it. Control transfers from nested finally blocks still take effect.

### Synchronizing shared state

```as
const gate = {};
var stock = 10;

export native func reserve() Boolean {
    sync (gate, 100) {
        if (stock <= 0) return false;
        stock--;
        return true;
    } failed {
        return false;
    }
}

export func remaining() { sync (gate) { return stock; } }
```

Use one shared object for every access to the protected state. A module-level `const gate = {};` creates a distinct object per domain. Creating a new object on each call cannot coordinate concurrent callers. The lock uses reference identity and permits reentry on the owning thread. Null, strings, booleans and numbers are invalid targets.

| Form | Acquisition |
|---|---|
| `sync (gate) { ... }` | Wait until acquired. A `failed` block is invalid here. |
| `sync (gate, -1) { ... }` | Wait until acquired. An explicit timeout expression can evaluate to `-1` at runtime. |
| `sync (gate, 0) { ... } failed { ... }` | Try immediately. |
| `sync (gate, ms) { ... } failed { ... }` | A positive integer limits the wait to that many milliseconds, up to 2147483647. |

Use `-1` to request an infinite wait through a parameter, for example `export native func take(int32 wait = -1) Boolean`. When the value is `-1`, acquisition cannot time out and the optional `failed` block never runs. Explicit `null`, values below `-1`, fractions and values above the maximum are errors. Omitting a function argument selects its default. Passing `null` does not select that default.

The target and timeout are evaluated once in order. A failed acquisition skips the body and runs the optional `failed` block without acquiring the lock. Omitting it simply skips the body. Both blocks require braces and have separate local scopes. In `if (ready) sync (gate, 0) { work(); } else { idle(); }`, only a false `ready` calls `idle()`.

Normal completion, `return`, `break`, `continue` and exceptions all release a held lock when they leave its block. Errors propagate to the enclosing handler and never trigger `failed`. Earlier writes remain visible. Keep the critical section short, avoid blocking callbacks and acquire multiple locks in a consistent order.

## Expressions

### Conditional and assignment operators

- `test ? yes : no` evaluates one branch. Nested conditionals associate to the right.
- `value ?? fallback` evaluates the fallback only when the value is `null`. Zero, `false` and empty strings are preserved.
- `target ??= fallback` reads the target once and writes only when null. The receiver and index are evaluated once. The result is the retained or assigned value.
- `===` and `!==` compare without coercing text or booleans into numbers. Numeric representations compare by exact value, including 64-bit integers. Strings compare by ordinal text and objects by identity.
- `&=`, `|=`, `^=`, `<<=`, `>>=` and `>>>=` use the corresponding bitwise operations with a single evaluation of the target.

Logical OR binds more tightly than `??`, followed by `?:` and then assignment.

### Type matching

`value is Type` evaluates the left operand once and returns a Boolean. A mismatch returns `false`. Errors from evaluating the operand still propagate. The operator has the same precedence as `<`. Use `value is not Type` to test for a mismatch. It is equivalent to `!(value is Type)`. The word `not` has this meaning only immediately after `is`.

```as
func positive(raw) {
    if (raw is not Number n || n <= 0) return 0;
    return n;
}

func select(value) {
    if (value is String s && s.length > 0) return s;
    return "unknown";
}
```

In `positive`, a failed match short-circuits the condition and returns zero. When the type matches, `n` is available to the right of `||` and after the guard. Reading `n` in the failure branch would be a compile-time error.

In an `if` or `while` condition, a name after the type binds the matched value. The binding is read-only. Its members follow the normal write rules. The name is available only where a successful match is guaranteed, including short-circuit operands, the corresponding branch and code following an early exit from the other branch. For example, `x is Number n || n > 0` fails to compile because the right operand runs only when the match fails. A loop tests the value again at each iteration.

- A null operand matches only `Null`. For example, `null is String` is false and `null is not String` is true.
- Numeric checks use the same exact ranges as `as`. Text is never parsed. A successful `int64` or `uint64` binding holds the corresponding integer representation.
- Use built-in types, compatible declared script object types, native instances or registered CLR instances. An ordinary object literal cannot satisfy a declared script type by field names alone. Unknown types and function signatures produce compilation errors.

See the [Actor example](../examples/valid/type-match.as) for a complete module. Reassigning a bound variable produces `AS2202`. Binding outside an `if` or `while` condition, or reading a name without a guaranteed match, produces `AS2203`.

### Primary expressions

- identifiers
- literals
- grouping
- arrays
- objects
- templates
- lambdas

Objects:

```as
var value = 1;
var obj = {
    value,
    label: "item",
    1: "number key",
    true: "boolean key",
    null: "null key",
    ...other
};
```

Arrays:

```as
var values = [1, 2, 3];
var copy = [...values];
```

Native TDoc literals:

```as
func createProfile(user) {
    return tdoc Object {
        readonly String id user.id,
        name "Aurora",
        tags [String "system", user.role],
        Flag enabled false,
    };
}
```

Script members use `[readonly] [Type] name value`. Names and types are
static. The value may be a literal, a variable, a method call or an expression.
Values evaluate once in source order. Array elements also accept expressions,
including `[arr[0], value - 1]`.

```as
func summarize(Int32Array arr, Number value) {
    return tdoc {
        Number first arr[0],
        "result" value - 1,
        Number offset -1,
        Int32Array samples [value],
        readonly Number "first value" arr[0],
        "Number" value - 1
    };
}
```

After two bare identifiers, a bracket, minus sign or single-argument
parenthesis starts a typed member. For example, `Number offset -1` sets
`offset` to negative one. `Int32Array samples [value]` constructs an array.
Whitespace and comments do not change this rule. An unknown type is a
compile error, even if the second identifier names a variable in scope.

| Intended value | Explicit type | Quoted name |
| --- | --- | --- |
| Index | `Number first arr[0]` | `"first" arr[0]` |
| Difference | `Number result value - 1` | `"result" value - 1` |
| Single-argument call | `Number score compute(x)` | `"score" compute(x)` |

The explicit type checks the initial value and later writes. A quoted name
can also include spaces or escapes, as in `"user\"name" user.name`. Keep
simple forms such as `name user.name`, `score getScore()` and `total sum(x, y)`.
In a script member, grouping a value after a bare untyped key, as in
`first (arr[0])`, cannot replace the type or quotes. Grouping within an
expression such as `total price * (count + 1)` remains valid.

Visual Studio reports `AS2109` for an unresolved ambiguous prefix or a
grouped value after a bare untyped key. The preferred fix inserts a type
when it can be inferred. The other fix quotes the key. `AS2110` indicates
that the value shape is incompatible with an ambiguous type prefix.

Use `tdoc (expression)` for a computed root and `tdoc Type(expression)`
to construct a value from runtime data. `Vec2 p position` checks and keeps
the existing instance. `Vec2 p [x, y]` constructs a new instance from data.
Parentheses around a member value force expression semantics, so
`Vec2 p ([x, y])` requires the array itself to satisfy the `Vec2` contract.

```as
type Point { Number x; Number y; }
type Player { String name; Point position; }

func makePlayer(user, x, y) {
    var player = tdoc Player {
        name user.name,
        position { x x, y y }
    };
    return tdoc Object {
        readonly Player owner player,
        Number score x * y,
        label user.name.toUpperCase(),
        Int32Array samples [x, y, x + y]
    };
}
```

A named script initializer supplies each declared field exactly once, just
like `new Player { ... }`. In a TDoc object, explicit field types also check
later writes through aliases and indexes. Unannotated fields of an anonymous
object can change type. A known mismatch fails compilation, while a dynamic
value is checked at runtime. A script type declaration is local to the script
and does not add a type to the document reader.

Standalone `.tdoc` files and `TDoc.parse(text)` accept data only. They start
with the root value and do not evaluate scripts, accept `=`, or use the
`tdoc` prefix. `TDoc.stringify` writes the supported data values and omits
function members and unsupported host references.

TDoc accepts `Int8`, `UInt8`, `Int16`, `UInt16`, `Int32`, `UInt32`,
`Int64`, `UInt64`, `Float32` and `Float64` as well as the corresponding lowercase
script names. Use lowercase for ordinary script declarations and constants.
`TDoc.stringify` writes the capitalized tag for a field declared with one
of these types, even when `emitTypes` is false. `TDoc.parse` restores the
field's numeric constraint and checks later assignments.

```aurorascript
var data = tdoc { Int8 a 127, int32 b 127, Float64 c 127, other 127 };
var text = TDoc.stringify(data);
// {Int8 a 127,Int32 b 127,Float64 c 127,other 127}
var copy = TDoc.parse(text);
copy.b = 128;  // valid
// copy.a = 128 would fail the int8 check
```

A bare number carries no field declaration. Its digits alone cannot identify
an integer width or distinguish an integral floating-point value. Standalone
64-bit integer values retain their exact `Int64` or `UInt64` tag. When either
tag precedes a field name, the reader enforces that type on later writes.
`Float32Array` retains its array tag. A field such as `Float32 x 0.1` retains its single-precision constraint.

Concrete NativeTypes participate when the CLR class implements `INativeTypedDocument` and is selected with `WithNativeTypes`, `AddNativeType`, or `AddNativeTypes`. Then `tdoc Vec2 { x 3, y 4 }`, `tdoc Vec2 [3, 4]`, and `tdoc Flag false` construct the native instance directly. `WriteTypedDocument` chooses the canonical stored shape (object members, array elements, or a scalar null/boolean/number/string); deserialize and literals accept the shapes that type implements.

Lambdas:

```as
var one = x => x + 1;
var two = (x, y = 1) => x + y;
var block = () => { return 1; };
```

`typeof` returns interned type-name strings. Primitive and privileged object kinds stay lowercase; native objects that share `ValueKind.Object` storage report their constructor name:

```as
typeof 1;                      // "int32"
typeof [];                     // "array"
typeof {};                     // "object"
typeof Math;                   // "type"
typeof Conv8;                  // "type"
typeof console;                // "type"
typeof new Int8Array(2);       // "Int8Array"
typeof new StringBuffer("");   // "StringBuffer"
typeof new HashMap();          // "HashMap"
typeof new Path("mem://app");  // "Path"
```

A plain host entity uses `ValueKind.NativeObject` and reports its nearest declared `[NativeType]` name. For example, a `Boss` passed through an `Actor` parameter still reports `"Boss"`. Added properties require an extensible instance. See [native instances](host-integration.md#native-instances).

`value as Number` (and other builtin native type names) is a runtime assertion and is not a substitute for `typeof`. `value as Point` checks for a compatible script instance or null. Host code should call `ScriptDatum.TypeOf` / `GetTypeName` for the same names; `ValueKind` is only the datum storage tag.

## Templates

```as
var value = `name=${name}, count=${count}`;
```

Interpolation is parsed as a normal expression and evaluates left to right.

## Runtime Types

Primitive values:

- number
- string
- boolean
- null

Object values:

- object
- array
- function
- error
- regex
- date
- hash map (`typeof` → `"HashMap"`)
- string buffer (`typeof` → `"StringBuffer"`)
- path (`typeof` → `"Path"`)
- packed arrays (`typeof` → `"Int8Array"`, `"UInt8Array"`, `"Int16Array"`, `"UInt16Array"`, `"Int32Array"`, `"UInt32Array"`, `"Int64Array"`, `"UInt64Array"`, `"Float32Array"`, `"Float64Array"`, `"BooleanArray"`)
- infrastructure and script NativeTypes (`typeof` → `"type"`): `Math`, `JSON`, `XML`, `XmlDocument`, `XmlElement`, `TDoc`, `console`, `Conv8`, `HotPatch`, and types selected with `WithNativeTypes` / `AddNativeType` / `AddNativeTypes`
- CLR interop objects exposed by the host

## XML documents

`XML.parse(text)` and `XML.create(localName, namespaceUri)` return `XmlDocument`. Use `doc.root` for the root element. A missing `child` or `next` returns `null`. Names and attribute values are strings. See [the XML API](xml.md) for editing, namespaces, serialization and host limits.

## Runtime Constructors

Use `schema/runtime-api.json` for the complete machine-readable runtime API. Constructor globals expose structured signatures in their `constructors` arrays:

Type objects require `new`, including Date, Array, Object and host NativeTypes.
Only Number, Boolean and String also support direct conversion calls. Aliases and
spread calls follow the same rule; explicit static methods such as Date.parse
remain ordinary calls.

- `new Array(length?: number): array` creates null slots. `Array.withCapacity(n)` reserves storage with length zero.
- `new String(value?: any): string` — same factory as `String(value)`; always a primitive string
- `new Boolean(value?: any): boolean`
- `new Object(prototype?: object): object`
- `new Number(value?: any): number`
- `new Date(value: number|string): date`
- `new Error(message: string): Error` — the instance exposes a read-only `message` string. Catch variables also receive an `Error` instance.
- `new HashMap(capacity?: number): HashMap`
- `new Regex(pattern: string|Regex, flags?: string): Regex`
- `new Proxy(target: object, options: object): Proxy`
- `new StringBuffer(initialValue?: string): StringBuffer`
- `new Path(root?: string|Path, ...segments: string|Path): Path`

## Path Runtime API

`Path` is a protocol-aware script object for path text manipulation. It normalizes separators to `/`, handles dot segments, and supports protocol roots such as `mem://app` and `asset://pkg`.

```as
var path = new Path("mem://app/scripts", "../shared", "main");
path.changeExt("as");

return [
    path.toString(),
    path.directoryName(),
    path.fileName(),
    path.extName(),
    path.protocol(),
    Path.join(Path.currentDirectory(), "generated", "out.as")
];
```

Constructor and static members:

- `new Path(root, ...segments)`
- `Path.of(root, ...segments)`
- `Path.isPath(value)`
- `Path.join(root, ...segments)`
- `Path.baseModule(...segments)`
- `Path.normalize(path)`
- `Path.directoryName(path)`
- `Path.fileName(path)`
- `Path.extName(path)`
- `Path.protocol(path)`
- `Path.changeExt(path, extension)`
- `Path.isRooted(path)`
- `Path.isUnderRoot(root, path)`
- `Path.currentFile()`
- `Path.currentDirectory()`

Instance members:

- `append(...segments)`
- `reset(root, ...segments)`
- `changeExt(extension)`
- `directoryName()`
- `fileName()`
- `extName()`
- `protocol()`
- `clone()`
- `toString()`

`Path` APIs accept string path text or existing `Path` values for path arguments. `Path.join`, `Path.baseModule`, `Path.currentFile`, and `Path.currentDirectory` return strings. `Path.extName(path)` and `path.extName()` return the extension including the leading dot, or an empty string when absent. `new Path(...)` and `Path.of(...)` return mutable `Path` objects. `Path` objects compare with `==` by normalized path text value.

## CompileBlock

`CompileBlock` compiles a function body, not a module.

Leading `import Alias from "path";` statements are supported when the host supplies
`CompileBlockOptions.Domain` from the same engine and the dependencies are already
loaded. User modules and enabled extension packages use the ordinary resolver. The
block does not load source files, create a module, or reinitialize dependencies.
Aliases are read-only. Native/const members can bind directly; mutable members remain
dynamic. An importing block stays bound to its domain and must be recompiled after a
dependency or statically bound member is replaced. See [host integration](host-integration.md#compileblock).

Allowed:

```as
var a = 1;
return a + 1;
```

Rejected:

```as
@module(TEST);
export func run() { return 1; }
```

