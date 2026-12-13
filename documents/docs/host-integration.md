# AuroraScript Host Integration Guide

Version target: AuroraScript.JIT 4.0.0

This document describes the .NET host-side API used to embed AuroraScript, load scripts from custom stores, expose CLR services, run modules and blocks, and apply runtime patches.

Use `schema/host-api.json` for a machine-readable API index. Use `schema/runtime-api.json` for APIs visible inside AuroraScript code.

## Engine Setup

Create an `AuroraEngine` with immutable `EngineOptions`.

```csharp
using AuroraScript;
using AuroraScript.Core;

var options = EngineOptions.Default
    .WithCompiler(compiler =>
    {
        compiler.Mode = CompilationMode.Dynamic;
        compiler.SourceResolver = ScriptSources.FileSystem("scripts");
    })
    .WithRuntime(runtime => runtime.HotReload = false)
    .WithOptimization(optimization => optimization.Level = OptimizeOptions.Release);

var engine = new AuroraEngine(options);
```

### Opt-In Native Packages

Extension packages are import-only capabilities selected by the host. They are not builtins and are not registered on the script global. `EngineOptions.Default.Packages` is empty, so file-system or HTTP access is unavailable unless the host enables it:

```csharp
using AuroraScript.Core;
using AuroraScript.Runtime.Package;

var options = EngineOptions.Default
    .WithPackages(packages => packages.Add(NativePackages.FileSystem))
    .WithCompiler(compiler =>
        compiler.SourceResolver = ScriptSources.FileSystem("scripts"));
```

Scripts can then import the selected module by its bare path:

```as
import fs from "fs";
```

Bare `"fs"` resolves to the enabled extension package before the project resolver. Relative paths such as `"./fs"` and `"../fs"` continue to use the project resolver. Packages are dependency-only sources and are not returned by `BuildAsync()` source enumeration.

Each engine and script domain receives its own module instance. Selecting a package for one engine does not make it available to another engine. Package selections must be finalized before constructing `AuroraEngine` so compiler resolution, Host Core direct calls, and runtime registration stay consistent. `WithNativeTypes(typeof(FileSystemSupport))` and `AddNativeType<FileSystemSupport>()` are rejected; enable packages only with `WithPackages`. Custom packages can also be added with `packages.Add<T>()` when `T` is a generated `[NativePackage]` type.

Custom packages can expose compile-time callback contracts through
`NativePackageAttribute.Declarations`, for example
`export type Completion(Object error, Result value) void;`. Set
`ExportAttribute.CallableType` on the Core method that receives the callback;
`CallableArgumentFromEnd` identifies its script argument when it is not the
last one. The exported Core still receives a normal `ScriptObject` callback.
A compatible non-capturing lambda may additionally use a context-aware native
target, while capturing lambdas retain the dynamic closure entry. Set
`CallableObjectArgumentsAllowNull` when an object-backed callback parameter is
an error-first/optional value.

Every path parameter exposed by `fs` accepts either a path string or a script `Path` object. Write, append, copy, move, and directory-creation operations return `true` when they complete. The module provides these baseline APIs:

| Script API | Result and behavior |
| --- | --- |
| `readText(path)` | Reads a UTF-8 text file and returns a string. |
| `readBytes(path)` | Reads a file and returns a `UInt8Array`. |
| `writeText(path, text)` / `appendText(path, text)` | Replaces or appends text. Parent directories are not created automatically. |
| `writeBytes(path, bytes)` / `appendBytes(path, bytes)` | Replaces or appends a `UInt8Array`. |
| `exist(path)` | Returns whether a file or directory exists. |
| `isFile(path)` / `isDir(path)` | Tests the existing path kind. |
| `size(path)` | Returns a file's length in bytes as a number. Directories are rejected. |
| `mkDir(path)` | Creates the directory and any missing parent directories. |
| `dir(path)` | Returns the top-level file and directory names in ordinal sorted order. |
| `copy(source, destination, overwrite = false)` | Copies a file or recursively copies a directory. With overwrite enabled an existing directory is merged; directory links are rejected instead of followed. |
| `move(source, destination, overwrite = false)` | Moves a file or directory. With `overwrite = true`, an existing destination directory is replaced. |
| `delete(path, recursive = false)` | Deletes a file or directory and returns `false` when it does not exist. A non-empty directory requires an explicit `recursive = true`. |

File-system failures are reported as `AuroraRuntimeException` values whose messages identify the `fs` method and affected path. `overwrite` and `recursive` default to `false` and must be booleans when supplied.

#### HTTP Client Module

Enable HTTP access independently and import its bare module path:

```csharp
var options = EngineOptions.Default.WithPackages(packages =>
    packages.Add(NativePackages.HttpClient));
```

```as
import http from "http";
```

The synchronous methods block the current script execution until the response body has been read:

- `request(method, url, options?)`
- `get(url, options?)`, `delete(url, options?)`, `head(url, options?)`
- `post(url, body?, options?)`, `put(url, body?, options?)`, `patch(url, body?, options?)`

Each method also has a callback form named with an `Async` suffix. The callback is always the final argument; omitted body or options arguments may be left out:

```as
http.getAsync(url, { timeout: 5000 }, (error, response) => {
    if (error != null) {
        console.error(error.message);
        return;
    }
    console.log(response.status, response.text);
});
```

Async methods return `true` after scheduling the request. Their callbacks run from a detached script context, so the original call may return before the callback executes. The callback convention is `callback(null, response)` for a completed HTTP exchange and `callback(error, null)` for transport, timeout, or response-reading failures. HTTP error status codes such as 404 and 500 are normal responses with `ok = false`.

The optional request object supports:

| Option | Type and behavior |
| --- | --- |
| `headers` | Object whose values are strings or string arrays. |
| `body` | String or `UInt8Array`; useful with generic `request`. A positional verb body takes precedence. |
| `contentType` | Non-empty string. Defaults to UTF-8 text or `application/octet-stream` according to the body type. |
| `timeout` | Positive integer timeout in milliseconds. |

Responses are frozen objects with `status`, `statusText`, `ok`, final `url`, `headers`, `body`, `text`, and `bytes`. Header keys are normalized to lowercase. `body` and `text` contain the decoded response text, while `bytes` is the buffered response content as a `UInt8Array`. Responses are fully buffered, redirects and common content decompression are handled by the underlying .NET client, and cookies are not retained between requests.

Common compilation modes:

- `CompilationMode.Dynamic`: fastest in-memory emission. Best for services that do not need persisted DLL/PDB output.
- `CompilationMode.OnlyRun`: in-memory execution with collectible assembly behavior.
- `CompilationMode.Persistence`: produces a loadable assembly image and optionally writes `Output.AssemblyFile`.

Common build entry points:

- `await engine.BuildAsync("main.as")`: resolves one entry file and its imports/includes through the configured resolver.
- `await engine.BuildAsync(["main.as", "tools/job.as"])`: builds multiple explicit entries.
- `await engine.BuildAsync()`: enumerates all resolver-visible sources through `GetAllSourcesAsync`.
- `await engine.BuildAsync(new MemorySource(root, path, source))`: builds already materialized source objects.

### Module Identity And Explicit Names

`@module(NAME);` is optional. It assigns the explicit name used by `ScriptDomain.Execute`, `GetMethod`, `GetModule`, and script `global.getModule`; it does not control import resolution or runtime module identity. A source without `@module` remains anonymous, and AuroraScript does not derive a default name from its filename or resolver-relative path.

Every compiled module is registered by normalized `ScriptSourceReference.FullPath`. Only explicit names participate in name-conflict checks, so anonymous dependencies with the same filename in different directories are valid. Add `@module` to a host entry point that must be called by name or to a module that scripts must find dynamically by name, but normally leave path-imported helper modules anonymous.

`ScriptModule.Name` is therefore nullable at runtime. Source information is available through `ScriptModule.Source`; use `Source.FullPath` for source identity and `Source.ModulePath` only when a resolver-relative path is useful for display or source-relative behavior.

The internal/runtime `global.modules` object stores each module once under `Source.FullPath`; it does not add duplicate keys for the explicit name or `ModulePath`. Host name lookup and script `global.getModule(name)` scan this path-keyed registry for an explicit name rather than maintaining another module-object index. `global.getModule` returns `null` for anonymous, missing, or not-yet-loaded modules and does not import source code.

After a successful build, create a domain and execute exported functions:

```csharp
await engine.BuildAsync("main.as");

using var domain = engine.CreateDomain();
var result = domain.Execute("MAIN", "run");
```

The entry source in this example must declare `@module(MAIN);`. An anonymous module can still initialize and be imported by other scripts, but host name-based APIs do not expose it.

Pass a `ScriptObject` as `userState` when a module needs per-execution host state. Script code binds that object with module-level `context` aliases. A typed alias requires a `[NativeType]` selected with `WithNativeTypes` or `AddNativeType`:

```csharp
using var domain = engine.CreateDomain(userState: new UserState());
```

```as
context bag;
context user as UserState;

export native func player() UserState {
    return user;
}
```

`player$native` returns `UserState`. Proven callers invoke members on that instance. The `$typed` shell still returns `ScriptDatum` for `Execute` and other dynamic calls. An untyped `context bag;` stays on the dynamic property path. There is no `$state` identifier.

## Numeric values in ScriptDatum

On x64 a `ScriptDatum` occupies 16 bytes. Scalar values share a type tag and
store the full 64-bit payload. Read `Kind` before accessing `Number`, `Int64` or
`UInt64`. Each property interprets the same bits according to its own type.

Use `ScriptDatum.FromNumber(double)` for floating-point values. The datum
preserves signed zero, subnormals and NaN payloads on storage. Use
`FromInt64(long)` or `FromUInt64(ulong)` for exact integers. Passing a long
to `FromNumber(long)` converts it to double and can round large values.
For dense homogeneous buffers, use a packed array such as `Float64Array`
or `UInt64Array` to avoid a per-element managed reference.

## CompileBlock

`CompileBlock` compiles a lightweight function body. It can start with imports of modules already loaded in a supplied domain. It does not create or initialize a runtime module. Do not pass `@module`, `@global()`, `include`, `export`, or `declare` syntax.

```csharp
using var block = engine.CompileBlock(
    "return left + right;",
    ["left", "right"]);

var result = block.Invoke(
    ScriptDatum.FromNumber(20),
    ScriptDatum.FromNumber(22));
```

Use `CompileBlockOptions.SourceName` to improve diagnostics:

```csharp
using var block = engine.CompileBlock(
    "return value * 2;",
    new CompileBlockOptions
    {
        SourceName = "rules/double.as",
        Parameters = ["value"]
    });
```

To import an existing user module or an enabled extension package, supply a domain
created by the same engine. The dependency must already be loaded:

```csharp
await engine.BuildAsync(["lib.as"]);
using var domain = engine.CreateDomain();
using var block = engine.CompileBlock(
    "import lib from './lib'; return lib.calculate(value);",
    new CompileBlockOptions
    {
        Domain = domain,
        SourceName = "calculate.as",
        Parameters = ["value"]
    });
var result = block.Invoke(ScriptDatum.FromNumber(42));
```

Imports must precede ordinary statements. Aliases are read-only; aliases plus explicit
parameters are limited to 255. `BaseDirectory` defaults to the source resolver root;
relative imports resolve from the block location formed by `BaseDirectory` and
`SourceName`. Resolution calls `ResolveAsync`, without rereading dependency sources,
reparsing their ASTs, rerunning initialization, or retaining a compiler cache.

Exported native functions use their loaded CLR signatures when compatible; const
values and const closures can bind directly. Mutable members remain dynamic.
Unproven argument shapes use the existing checked dynamic entry. External reads or
member calls to unexported members return script `null`; call arguments still run,
but the hidden function body does not. Calling an ordinary `null` value still fails.

An importing block stays bound to its domain. `Invoke()` uses that domain; supplying
another domain fails. If an imported module is replaced/removed or a statically bound
member changes, recompile the block. `Dispose()` releases the block's delegates and
binding references, not dependency delegates. Keep the block alive while using closures
returned from it. Blocks without imports retain their existing invocation behavior.
See [CompileBlock import details](../../doc/CompileBlock-import.md).

## Source Resolvers

`IScriptSourceResolver` is the extension point for loading scripts from files, memory, virtual directories, databases, embedded resources, object storage, or tenant-specific stores.

The resolver has three responsibilities:

- `ResolveAsync(importer, requestedPath, context)`: map a raw import/include path to a stable `ScriptSourceReference`.
- `GetSourceAsync(reference)`: return the source text for a resolved reference.
- `GetAllSourcesAsync(query)`: enumerate sources visible to `BuildAsync()`.

The resolver does not decide whether a source is "open" in an editor. It only defines the compiler's source universe.

### Built-In Resolvers

```csharp
var fileSystem = ScriptSources.FileSystem("scripts");

var memory = ScriptSources.Memory("mem://app/")
    .Add("main.as", "@module(MAIN); export func run() { return 42; }");

var composite = ScriptSources.Composite(
    memory,
    fileSystem);
```

In `CompositeScriptSourceResolver`, earlier resolvers win when the resolved import/include target falls under their root. Different protocols or non-overlapping roots remain isolated script namespaces. Use `/` for script paths stored inside resolvers.

### Resolution Rules

The compiler pipeline treats parsing and loading as separate steps:

1. The parser keeps the raw text from `import` and `include`, such as `./lib` or `../shared`.
2. Module graph construction calls `ResolveAsync(importer, requestedPath, context)`.
3. If a resolver returns a `ScriptSourceReference`, the compiler calls `GetSourceAsync(reference)` to load the source.

Resolver contracts:

- `ResolveAsync(null, entryPath, ...)` resolves an explicit build entry from the resolver `Root`.
- `ResolveAsync(importer, requestedPath, ...)` resolves from the directory of `importer.FullPath`, not from a global compiler directory.
- `ScriptSourceReference.BaseDirectory` identifies the resolver root that should later read the source. `CompositeScriptSourceResolver.GetSourceAsync` routes by exact normalized `BaseDirectory`.
- `ScriptSourceReference.FullPath` is the compiled and runtime module identity after resolution. `ModulePath` is resolver-relative source information and is not a module name or a second registry key.
- Resolver implementations should normalize roots and source keys when they are constructed or added, use `/` separators internally, and avoid repeated normalization inside hot comparisons.
- `GetAllSourcesAsync` defines what `BuildAsync()` compiles without an explicit entry. Composite enumeration de-duplicates by normalized `ScriptSource.FullPath`, so earlier resolvers hide later sources with the same identity.

Built-in resolver details:

- `MemorySourceResolver` only resolves targets under its root that exist in its in-memory table.
- `FileSystemScriptSourceResolver` enumerates files under its root for `BuildAsync()`. For imports/includes, it follows the importer path and may resolve a file outside its root if the relative path points there and the file exists; the returned reference still has the file-system resolver root as `BaseDirectory`.
- `CompositeScriptSourceResolver` tries resolvers in the order they were added. The first resolver that can resolve the target wins.

## Memory Overlay Over File System

Use this when the main project lives on disk but the host needs generated scripts, unsaved editor buffers, tenant customizations, or test-only dependencies.

```csharp
var scriptRoot = Path.GetFullPath("scripts");

var overlay = ScriptSources.Memory(scriptRoot)
    .Add("generated/config.as", """
        @module(CONFIG);
        export const value = 42;
        """);

var resolver = ScriptSources.Composite(
    overlay,
    ScriptSources.FileSystem(scriptRoot));

var options = EngineOptions.Default
    .WithCompiler(compiler =>
    {
        compiler.SourceResolver = resolver;
        compiler.Mode = CompilationMode.Dynamic;
    });

var engine = new AuroraEngine(options);
await engine.BuildAsync("main.as");
```

If `main.as` imports `./generated/config`, the memory source is used before checking the file system because the resolved target falls under the memory root. A parent memory root can also override a child file-system root; for example `Memory("d:/a/b/c")` can override `FileSystem("d:/a/b/c/d")` when a script imports `../test`. A separate virtual root such as `mem://overlay/` remains isolated from file-system paths.

## Custom Virtual Resolver

The following resolver loads scripts from an in-memory virtual path table. The same pattern works for database rows or remote stores if `GetSourceAsync` fetches by the resolved path.

```csharp
using AuroraScript.Core;
using AuroraScript.Source;
using System.Runtime.CompilerServices;

public sealed class VirtualSourceResolver : IScriptSourceResolver
{
    private readonly Dictionary<string, string> _sources = new(StringComparer.Ordinal);

    public VirtualSourceResolver(string root)
    {
        Root = NormalizeRoot(root);
    }

    public string Root { get; }

    public VirtualSourceResolver Add(string path, string source)
    {
        _sources[ResolveFromDirectory(Root, path)] = source ?? string.Empty;
        return this;
    }

    public ValueTask<ScriptSourceReference?> ResolveAsync(
        ScriptSourceReference? importer,
        string requestedPath,
        ScriptResolveContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var currentPath = importer?.FullPath ?? Root;
        var currentDirectory = importer == null ? Root : GetDirectory(currentPath);
        var fullPath = EnsureExtension(
            ResolveFromDirectory(currentDirectory, requestedPath),
            context.Extension);

        return IsUnderRoot(Root, fullPath) && _sources.ContainsKey(fullPath)
            ? new ValueTask<ScriptSourceReference?>(
                new ScriptSourceReference(Root, fullPath))
            : new ValueTask<ScriptSourceReference?>((ScriptSourceReference?)null);
    }

    public ValueTask<ScriptSource> GetSourceAsync(
        ScriptSourceReference reference,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!RootsEqual(reference.BaseDirectory, Root))
        {
            throw new FileNotFoundException("Virtual script source not found.", reference.FullPath);
        }

        if (!_sources.TryGetValue(reference.FullPath, out var text))
        {
            throw new FileNotFoundException("Virtual script source not found.", reference.FullPath);
        }

        return new ValueTask<ScriptSource>(
            new MemorySource(reference.BaseDirectory, reference.FullPath, text));
    }

    public async IAsyncEnumerable<ScriptSource> GetAllSourcesAsync(
        ScriptSourceQuery query,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var pair in _sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();

            if (pair.Key.EndsWith(query.Extension, StringComparison.Ordinal))
            {
                yield return new MemorySource(Root, pair.Key, pair.Value);
            }
        }
    }

    private static string NormalizeRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("A virtual root is required.", nameof(root));
        }

        var trimmed = TrimRoot(root);
        return trimmed.EndsWith("://", StringComparison.Ordinal) ? trimmed : trimmed + "/";
    }

    private static bool IsUnderRoot(string root, string path)
    {
        root = TrimRoot(root);
        path = path.Replace('\\', '/');
        if (root.EndsWith("://", StringComparison.Ordinal))
        {
            return path.StartsWith(root, StringComparison.Ordinal);
        }

        return path.Equals(root, StringComparison.Ordinal) ||
            path.StartsWith(root + "/", StringComparison.Ordinal);
    }

    private static bool RootsEqual(string left, string right)
    {
        return string.Equals(TrimRoot(left), TrimRoot(right), StringComparison.Ordinal);
    }

    private static string TrimRoot(string root)
    {
        root = root.Replace('\\', '/');
        var minLength = 0;
        var schemeSeparator = root.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator >= 0)
        {
            minLength = schemeSeparator + 3;
        }

        while (root.Length > minLength && root[root.Length - 1] == '/')
        {
            root = root.Substring(0, root.Length - 1);
        }

        return root;
    }

    private static string ResolveFromDirectory(string directory, string path)
    {
        path = path.Replace('\\', '/');
        if (Uri.TryCreate(path, UriKind.Absolute, out var absolute))
        {
            return absolute.ToString();
        }

        return new Uri(new Uri(directory, UriKind.Absolute), path).ToString();
    }

    private static string GetDirectory(string path)
    {
        path = path.Replace('\\', '/');
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path.Substring(0, slash + 1);
    }

    private static string EnsureExtension(string path, string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return path;
        }

        if (extension[0] != '.')
        {
            extension = "." + extension;
        }

        var slash = path.LastIndexOf('/');
        var dot = path.LastIndexOf('.');
        return dot > slash ? path : path + extension;
    }
}
```

Usage:

```csharp
var resolver = new VirtualSourceResolver("vfs://tenant-a/app/")
    .Add("main.as", """
        @module(MAIN);
        import lib from './lib/math';
        export func run() { return lib.add(40, 2); }
        """)
    .Add("lib/math.as", """
        export func add(left, right) { return left + right; }
        """);

var engine = new AuroraEngine(
    EngineOptions.Default.WithCompiler(compiler =>
    {
        compiler.SourceResolver = resolver;
        compiler.Mode = CompilationMode.Dynamic;
    }));

await engine.BuildAsync("main.as");
using var domain = engine.CreateDomain();
var result = domain.Execute("MAIN", "run");
```

## Database Resolver Pattern

For database-backed scripts:

- Use a stable virtual root such as `db://tenant-id/scripts/`.
- Store scripts by normalized full virtual path, or map virtual paths to record ids in `ResolveAsync`.
- Keep `ResolveAsync` cheap. It should identify existence and return a reference.
- Do expensive text loading in `GetSourceAsync`.
- Implement `GetAllSourcesAsync` only for the subset that should compile when `BuildAsync()` is called.
- Pass `CancellationToken` into database calls.

Performance guidance for custom resolvers:

- Normalize `Root` once in the constructor.
- Normalize full source keys when sources are added or indexed.
- Store lookup keys in the same canonical form returned in `ScriptSourceReference.FullPath`.
- Use direct dictionary lookups for `ResolveAsync`; avoid scanning all sources for each import.
- Compare already-normalized roots and paths in `ResolveAsync` and `GetSourceAsync`.

## CLR Interop

Expose CLR types through `EngineOptions.WithRuntime` using `RegisterCLRType`:

```csharp
var options = EngineOptions.Default.WithRuntime(runtime =>
{
    runtime.RegisterCLRType<MyService>("Service", TypeAccess.All);
    runtime.RegisterCLRType(typeof(Math), "HostMath", TypeAccess.Static);
});
var engine = new AuroraEngine(options);
```

Registrations are applied when an engine is created. Each engine has its own CLR registry, and options can be reused across engines. Omitted or blank aliases use the CLR type name; aliases must be unique within the runtime configuration.

Aliases selected through `RuntimeOptionsBuilder.RegisterCLRType` form the engine's
frozen compilation catalog. They cannot be unregistered or shadowed on a domain
global because emitted code may bind their constructors and members directly.
Types added later through `engine.ClrRegistry.RegisterType` remain runtime-only:
they use dynamic CLR dispatch and may be unregistered.

Frozen aliases are also valid source type contracts:

```as
func read(Service service) { return service.Name; }
var service = value as Service;
```

Both forms validate that the script value wraps an instance assignable to the
registered CLR type. A failed check raises a runtime error. Runtime-only
registrations cannot be used as source type contracts.

When flow analysis proves a frozen CLR receiver, accessing a statically named
member that does not exist produces a non-fatal compilation warning. Warnings
are available through `AuroraEngine.CompilationWarnings`; the host decides how
to display or log them. Dynamic receivers remain unrestricted.

Expose a host object or delegate to one domain:

```csharp
using var domain = engine.CreateDomain(global =>
{
    global.Define("tenantId", "tenant-a", writeable: false);
    global.Define("hostLog", (Action<string>)(message => Console.WriteLine(message)), writeable: false);
});
```

Host-provided global values do not require script declarations to work at runtime. When modules or AI tools need a compile-time contract for editor assistance and static diagnostics, declare those values in a resolver-visible `@global()` file:

```as
@global();

declare const tenantId;
declare func hostLog(message);
```

For mutable host-provided values, the optional contract uses `declare var NAME;` in the same kind of file:

```as
@global();

declare var ONLINE_TOTAL;
```

`declare` is compile-time only and is only valid in `@global()` files. These files cannot be imported or included, are not compiled as modules, and are loaded by scanning resolver-visible project `.as` files before module analysis. If no `@global()` file exists, the host globals still work at runtime; the project simply lacks those optional compile-time symbols. Do not write `export declare`; it is invalid. Reads and writes go to the domain `global` unless a local variable shadows the name. Do not model host globals as `export const NAME;` or `export var NAME;`; those forms create module properties and can hide the host-defined value.

Generate a standalone declaration file from the application's selected native types.
Run this when updating the host API, outside the script execution loop.

```csharp
var options = EngineOptions.Default.WithCompiler(c =>
    c.WithNativeTypes(typeof(StatsSupport), typeof(Vec2)));
File.WriteAllText(Path.Combine(scriptRoot, "native.global.as"),
    options.Compiler.GenerateNativeDeclarations());
```

Place the file under a resolver-visible directory used by the host and editor.
Remove duplicate hand-written declarations for those names. Keep unrelated
global functions and variables in another `@global()` file. The export uses
generated metadata for the selected types. Built-ins and importable packages
are excluded. Replaceable methods and constants are omitted because their signatures can change. ScriptContext and the implicit receiver are hidden. Dynamic
values stay unannotated. Ambient syntax supports one signature per member
and scope, so only the primary overload is emitted and optional parameter
initializers are omitted. Static-only types omit a constructor. Registered
native instance declarations are checked against actual exports. Native
registration still controls execution. A minimal hand-written subset follows.

```as
@global();

declare type Stats {
    static const Number PI;
    static func mean(Number a, Number b) Number;
}

declare type Vec2 {
    constructor(Number x, Number y);
    Number x;
    Number y;
    func length() Number;
    static const Number DIMENSIONS;
    static func from(Number x, Number y) Vec2;
}
```

`ClrMarshaller` converts common values:

- CLR to script: `null`, numbers, `bool`, `string`, `DateTime`, `DateTimeOffset`, `Enum`, `Delegate`, `IDictionary`, `IEnumerable`, `ScriptObject`, `ScriptDatum`, registered CLR objects.
- Script to CLR: strings, numbers, booleans, arrays, `ScriptObject`, CLR instance wrappers.

Use `ScriptDatum` when you need exact runtime values and minimum conversion overhead. `ValueKind` is the storage tag: packed arrays, `StringBuffer`, `Path`, and `HashMap` stay `ValueKind.Object`. Call `ScriptDatum.TypeOf` or `GetTypeName` for the script `typeof` string (`"Int8Array"`, `"StringBuffer"`, and so on).

## Script Native Types

Use `[NativeType]` when a script global should be a native Type with typed
static members and optional native instances. Referencing the
`AuroraScript.JIT` package (or the `AuroraScript` project in this repo) brings
in the hosting source generator automatically. The analyzer turns
`[Export]` members into Datum adapters and compiler catalog metadata.

AuroraScript has three host identities:

| Identity | Script use | Host enablement | Compiler direct-call key |
| --- | --- | --- | --- |
| Builtin / infrastructure NativeType | Global name (`Math`, `JSON`, …) | Always `Register(Global)` | Unshadowed global |
| Application NativeType | Global Type | `WithNativeTypes` / `AddNativeType` / `AddNativeTypes` | Unshadowed global |
| NativePackage | `import alias from "path"` only; not a global | `WithPackages` | Import alias bound to an enabled package path |

`fs` and `http` are NativePackages. Proven calls such as `import fs from "fs"; fs.readText(path)` with a proven string compile to the same Host Core path as `Math.abs`. `var x = fs; x.readText(...)` stays on the generated dynamic adapters.

This is distinct from script `native func` (a module ABI). Do not list a package type in `WithNativeTypes`.

Declare a public sealed partial class derived from `ScriptObject`, including
types that expose only static members. Omit the exported constructor for a
static-only type.

```csharp
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;

[NativeType("Stats")]
public sealed partial class StatsSupport : ScriptObject
{
    [Export("mean", MatchFailure.ReturnNaN)]
    public static double MeanCore(double a, double b) => (a + b) / 2D;

    [Export("echo", MatchFailure.Throw)]
    public static ScriptDatum EchoCore(ScriptDatum value) => value;
}
```

`Register` is optional when the type is listed with `WithNativeTypes` or
`AddNativeType`. Call it
only to attach the Type to a nested object, or to register a type that is not
in the engine catalog:

```csharp
StatsSupport.Register(global);
```

Normally, select application native types once on the engine instead. The
engine registers them on its shared global, so every domain created by that
engine sees the same set:

```csharp
var options = EngineOptions.Default.WithCompiler(compiler =>
    compiler.AddNativeType<StatsSupport>().AddNativeType<Vec2>());

// Replace the catalog instead of appending:
options = EngineOptions.Default.WithCompiler(compiler =>
    compiler.WithNativeTypes(typeof(StatsSupport), typeof(Vec2)));

// Or scan every public [NativeType] in one or more assemblies:
options = EngineOptions.Default.WithCompiler(compiler =>
    compiler.AddNativeTypes(typeof(Vec2).Assembly, pluginAssembly));

// Clear previously selected application types (infrastructure Types remain):
compiler.ClearNativeTypes();
```

`Register` accepts any `ScriptObject` when a Type needs to be exposed under a
nested object instead. Types selected through the compiler options are global,
engine-scoped registrations.

The engine always registers `Math`, `JSON`, `TDoc`, `console`, `Conv8`, and `HotPatch`.
`typeof Math`, `typeof console`, and `typeof Conv8` are `"type"`; `new Math()`, `new console()`, and `new Conv8()`
fail because those Types have no exported constructor.

`console.log` uses the ordinary export overload rules. One or two unknown values can
call its `ScriptDatum` overloads directly; primitive arguments can select primitive
overloads. Spread calls and unsupported argument shapes use the shared dynamic adapter.

`Conv8` reads and writes scalars and UTF-8 text on a `UInt8Array` only. Multi-byte
values take `littleEndian` (default `true`). There is no script `Encoding` global.

### Engine-owned object exports

`StringBuffer`, `HashMap`, `Regex`, `Date` and `Error` use `NativeType` and generated
Type registration. Constructors use the existing `Export(DynamicAdapter = nameof(...))`
option for compatibility parsing; no separate built-in marker is needed. An adapter
receives the complete argument span and is never bypassed by direct CLR constructor
emission. This option is also available to ordinary host NativeTypes.

All type objects require `new`, except the built-in Number, Boolean and String
conversion types. This includes Date, Array, Object, and user NativeTypes, even
through aliases or spread calls. Explicit static methods such as Date.parse and
Number.valueOf remain callable. Date remains frozen; the other four engine object
Types retain their existing non-frozen state.

Instance methods use `Export`; Date and HashMap getters stay on frozen prototypes,
not newly introduced own properties. Built-in typeof identities, HashMap key
enumeration, CLR fallback and value equality are unchanged. Error remains a
non-sealed CLR class; its message is still a read-only enumerable own data property,
and its constructor still captures the script call stack. No new Error prototype
getter or wrapper object is introduced. Existing argument adapters retain missing,
extra and weak-conversion behavior, including the historical Regex arity branches.

Date exports `Year`, `Month`, `Day`, `Hour`, `Minute`, `Second`, `Millisecond`, and
`DayOfYear` directly from their CLR getters. Their redundant `*Core()` wrappers have
been removed. `DayOfWeekCore` and `TicksCore` retain the enum/integer conversions needed
for the existing script Number representation. Dynamic getters keep their compatibility
adapters and frozen prototype placement.

Script `date.toString()` uses the invoking engine's `Runtime.DateTimeFormat` on both
direct and dynamic paths. Its CLR export is `ToStringCore(ScriptContext, string = null)`;
`FormatCore(string = null)` is the context-free CLR formatting helper. An explicit
script `null` format retains the existing string conversion to `"null"`.

### Array exports and specializations

Array also uses NativeType registration and an Export constructor adapter. Its
existing CLR length getter carries Export(IsGetter = true) on the getter accessor;
the generator references that CLR getter directly, without a wrapper Core.
Array's live prototype retains its existing length setter and member behavior.
The compiler keeps index, push, constructor and loop specializations; known Int32
and Number capacities use raw Core overloads, while weak/dynamic arguments share
the canonical Datum conversion Core. Array's built-in native-function ABI is not
changed into an ordinary host-object ABI by its NativeType metadata.

### Built-in primitive receivers

The engine also uses the same `NativeType` generator and compiler catalog for
immutable primitive members. The following annotations are engine-internal,
not available to host extensions; host instance members use public `Export`:

API compatibility: `NativeType.NativeReceiverType` and `NativeType.NativeConstructor`
have been removed from the public attribute. Their configuration now belongs to
internal `NativeReceiver`; `ReceiverExport` is internal as well. Ordinary host
`[NativeType("Vec2")]` and `[Export]` declarations are unchanged.

```csharp
[NativeType("String")]
[NativeReceiver(typeof(string))]
public sealed partial class StringValue
{
    [ReceiverExport("trim")]
    public static string TrimCore(string value) => value.Trim();
}
```

The internal `NativeReceiver` attribute supports engine-owned `string`, `bool`,
`double`, `long`, and `ulong` representations; it is not a host extension point for replacing
their object wrappers. The internal `ReceiverExport` marks a static Core as a
primitive instance member; `Export` on a static member always belongs to the
script type object. The first receiver Core argument (after an optional
`ScriptContext`) is the raw CLR receiver, not a script argument. When instance
members exist, the generator creates one lazy
`NativePrototype` for that NativeType and calls the generated `RegisterNativeMembers`
to install them using each export's `Writable` and `Enumerable` flags. It does not
create an `IAuroraNativeInstance` wrapper. Primitive types with static exports or an
explicit constructor factory also receive a generated `Type` and `Register`. A
prototype or Type is frozen only when none of its generated slots is writable.

When `DynamicAdapter` is omitted, the existing coercion, failure handling and result
writer generate the dynamic entry point automatically. Set `IsGetter = true` for a
zero-argument, context-free read-only getter. An explicit `DynamicAdapter` names the
callback used for dynamic calls and suppresses generation of a dynamic wrapper.
Exact-arity overloads must share one explicit adapter.

Boolean instance `toString` also uses `NativeReceiver(typeof(bool))` and
`ReceiverExport`. Proven Boolean calls use the raw bool Core; dynamic calls keep
the existing adapter, including its `"false"` result for invalid receivers.
Boolean construction and `valueOf` use `NativeReceiver.Constructor = nameof(CreateCore)`
and the existing generated Type registration. `BooleanValue.Register(Global)` replaces
the handwritten BooleanConstructor. Its dynamic adapter preserves truthiness conversion,
missing arguments, aliases and spreads. The generated `true`/`false` static constants
remain Boolean values, read-only and non-enumerable; singleton values are unchanged.

Method and constant exports default to non-writable and non-enumerable. Native
instance fields retain their CLR defaults: mutable fields are writable and fields
are enumerable. Set `Writable` or `Enumerable` explicitly to override those field
defaults. Set `Writable = true` on a method or constant only when scripts may
replace that exported slot, and `Enumerable = true` only when it should appear in
property enumeration.
Writable method and constant slots are deliberately omitted from the compiler's
native-call catalog because a script may replace their values. Native field access
and explicit getter/setter access remain eligible for direct compilation when their
generated binding is stable. Replaceable accessor exports are rejected.

The compiler selects and saves a proven signature during type analysis, then emits
a direct CLR call for stable exports. String `substring` and `slice` export only `int` indices, with
the second index still meaning **end**, not length. Number, Int64/UInt64, spread,
and unsupported argument shapes retain their dynamic semantics when the compiler
cannot prove the native signature applicable. No unchecked Number-to-Int32 narrowing
is added. String length bounds allow expressions such as `text.length - 2` to stay
Int32, including in loops, without assuming a loop-local assignment range is stable.

All 21 own String prototype members now use this catalog (20 methods plus `length`):
`substring`, `slice`, `charCodeAt`, `contains`, `indexOf`, `lastIndexOf`, `startsWith`,
`endsWith`, `trim`, `trimLeft`, `trimRight`, `toString`, `toLowerCase`, `toUpperCase`,
`split`, `match`, `matchAll`, `replace`, `padLeft`, and `padRight`.
`split` returns a `ScriptArray`; `match` and `matchAll` deliberately return
`ScriptDatum` because their result shape is not unconditional. A known string receiver
can call `match`, `matchAll`, or `replace` with Datum arguments, preserving regex,
callback and weak-conversion behavior. Unknown receivers and unsupported call shapes
keep ordinary dynamic dispatch; there is no requirement to force a native signature.
Literal string replacement avoids callback closures, while callback argument buffers
use stack storage for small arities and exception-safe pooling for larger ones.
Padding retains its historical first-UTF-16-code-unit rule and takes native `int` widths.

String's construction and static surface use the same NativeType model as well:

```csharp
[NativeType("String")]
[NativeReceiver(typeof(string), Constructor = nameof(CreateCore))]
public sealed partial class StringValue
{
    [Export("valueOf", DynamicAdapter = nameof(CREATE))]
    public static string CreateCore(string value = "") => value;
    // CREATE preserves the existing weak conversion and missing-argument rules.
}
```

`Export` on a static Core always exports to the Type object, while
`ReceiverExport` identifies a static Core whose first business parameter is the
declared native receiver. `NativeReceiver.Constructor` names a static Type export whose CLR
Core must return the receiver type; both `String(...)` and `new String(...)` use it.
Factory metadata points to the existing static export catalog; no separate factory
registry is introduced. The generated type adapter handles dynamic construction,
aliases and spreads, while proven calls use the raw CLR factory directly.
`StringValue.Register(Global)` replaces the handwritten StringConstructor registration.
`String.fromCharCode` takes a native `int` and `String.compare` takes two strings;
weak/wide conversions still use their compatibility adapters. Character construction
keeps the first UTF-16 code-unit rule, and compare still compares only the first
code units, returning 1 when either input is empty. String's instance `toString`
uses an automatically generated dynamic adapter; wrong receiver types fail the
String receiver check rather than being formatted as unrelated objects.

Number's `double` receiver also permits `int` and `uint` Core specializations,
selected by the proven receiver representation. These specializations require an
explicit compatibility adapter; an arbitrary dynamic Number cannot be silently
cast to Int32. `NumberValue.FormatString` takes an `int` radix and overloads its
value parameter for `double`, `int`, `uint`, `long`, and `ulong`. Exact 64-bit
values never pass through double. Int64/UInt64 now have frozen own prototypes:
`toString(16)` formats all 64 bits as uppercase hexadecimal (previously the inherited
object method ignored the radix); no argument formats invariant decimal. Other
radices still select decimal, consistent with the existing limited Number API.
Number keeps its current-culture formatting and historical Int32 hexadecimal
conversion, including the compatibility case for UInt32 values above Int32.MaxValue.
Number construction, static parsing helpers, predicates, and constants now use the
same generated NativeType as String. `NumberValue.Register(Global)` replaces the
handwritten NumberConstructor, while proven `Number(...)`, `new Number(...)`,
`Number.valueOf(...)`, parsing, predicate, and constant accesses bind directly to
the exported CLR members. Dynamic inputs retain the previous weak-conversion rules
through compatibility adapters.
Native `int64`/`uint64` type annotations remain lowercase.

`Path.of` and `path.reset` expose fixed string Core shapes for up to three arguments;
`path.append` exposes one-, two-, and three-segment `AppendCore` overloads. Common
calls therefore retain the concrete `ScriptPathValue` and chain through native calls.
Their explicit adapters preserve the public variadic behavior
for additional segments, Path-valued segments, spread arguments, and other dynamic
shapes. A misspelled or unknown member such as `path.appent(...)` still uses ordinary
dynamic property dispatch.

### Native instances

The same `[NativeType]` supports fixed-shape native instances. A type with
instance exports must derive `ScriptObject`. Generated code adds the native
instance marker, so unannotated CLR members are not exposed through reflection.
Native fields and exported getter/setter pairs stay on the instance and use generated
property-access overrides. Ordinary exported instance methods instead live on a
generated, frozen prototype owned by that NativeType.

```csharp
using AuroraScript.Hosting;
using AuroraScript.Runtime.Types;

[NativeType("Vec2")]
public sealed partial class Vec2 : ScriptObject
{
    [Export("x")]
    public double X;

    [Export("y")]
    public double Y;

    [Export]
    public Vec2(double x, double y) : base(NativePrototype)
    {
        X = x;
        Y = y;
    }

    [Export("length")]
    public double LengthCore() => Math.Sqrt((X * X) + (Y * Y));
}
```

When `Vec2` is selected with `WithNativeTypes` or `AddNativeType`, the engine already
registers the constructor Type. Call `Vec2.Register` only for a nested object
or a type outside that catalog:

```csharp
Vec2.Register(global);
```

Script code can then construct and use instances:

```as
var vec = new Vec2(3, 4);
return vec.length();
```

Host code can also `new Vec2(3, 4)` and pass the instance as `ScriptDatum.FromObject(vec)`.

If a NativeType has at least one ordinary instance method, every user-written
constructor must explicitly call `base(NativePrototype)`, as in the example. The
generator does this automatically for constructors that it creates. If a NativeType
has only native fields, getter/setter exports, or static exports, no per-type prototype
is generated and `base(NativePrototype)` must not be used; the normal `ScriptObject`
constructor remains valid.

For application NativeTypes, `RegisterNativeMembers` populates the shared prototype. Exported methods are
non-writable and non-enumerable by default. A script can add a new property
such as `vec.label`. Assigning to `vec.length`, including through an alias,
an index or `Object.assign`, fails. An explicit `[Export("name", Writable = true)]`
keeps that method dynamically replaceable and excludes it from direct calls.
Fixed built-in methods such as `Array.push` follow the same rule. Writes to
read-only fields and getter-only properties raise a script error.

Use `new Vec2(3, 4)` to invoke an exported constructor. A type annotation or
an `as` assertion checks an existing value. Neither turns `{ x: 3, y: 4 }`
into a CLR instance. TDoc deserialization has a separate opt-in contract.

Native fields use CLR storage. Direct and dynamic writes must satisfy the
field type. In particular, an `int` field requires an exact `int32`, including
on increment and compound assignment. Fractional values and out-of-range
results fail before the field changes. Use an explicit numeric cast when
truncation is intended. Method and accessor adapters retain their parameter
matching rules.

`Object.keys` and `for-in` include enumerable native fields and accessors
alongside dynamic keys. Enumerating names does not invoke getters.
`Object.assign` reads enumerable native members from the source and routes
writes through the target's native members. This prevents duplicate property
slots. `Object.freeze` blocks script writes through native fields, setters
and indexers. It is shallow and does not constrain arbitrary host method bodies.

An existing public CLR instance property can export its getter without a Core wrapper:

```csharp
public int Count
{
    [Export("count", IsGetter = true)]
    get => _count;
}
```

Place `[Export]` on the `get` accessor, not on the property declaration. The generator
already supports CLR property getters and records `get_Count` as the native entry;
proven reads call it directly, while dynamic reads use the generated adapter. Use an
explicit script name and a supported return type. A getter has no script parameters
or context prefix. Moving an export must preserve its script value kind and conversion
behavior; an enum-to-number or long-to-Number conversion still needs an adapter Core.

Native instances can expose a property without a CLR field by pairing one getter and
one setter under the same script name:

```csharp
private double _value;

[Export("value", IsGetter = true)]
public double GetValueCore() => _value;

[Export("value", IsSetter = true)]
public void SetValueCore(double value) => _value = value;
```

A getter takes no script parameters and returns the property value. A setter returns
`void` and takes exactly one required script parameter. `IsGetter` and `IsSetter`
cannot be combined on one method, and setters are not supported on immutable
internal `NativeReceiver` members. Proven native-instance reads and writes call the CLR
Core methods directly; dynamic access uses the generated adapters without allocating
an argument array.

### Native types in TDoc

Implement `INativeTypedDocument` on a native instance class so script `tdoc Type { ... }` / `tdoc Type [ ... ]` / `tdoc Type "a,b"` literals and host `TDoc.parse` / `TDoc.stringify` construct that NativeType directly. The engine indexes selected NativeType classes that implement the interface and derive `ScriptObject`. There is no CLR wrapper and no property-slot reflection on this path.

`WriteTypedDocument` chooses the canonical stored shape. The first `WriteMember` call emits an object body (`Vec2 {x 3,y 4}`); the first `WriteElement` call emits an array body (`Vec2 [3,4]`); the first `WriteValue` call emits a scalar body (`User "a,b,c"`, `State 10000000000`, `Flag false`). Do not mix those calls on one write. `WriteValue` accepts only null, boolean, number, or string. `ReadTypedDocument` handles all three shapes through one input: inspect `IsMember` / `IsElement` / `IsValue`, then get `MemberName`, `ElementIndex`, and `Value`. Array form is the compact layout for vectors; scalar form is the compact layout for ids, flags, and packed strings.

Dynamic ScriptObject properties are not included by default: each NativeType
decides whether they belong to its persistent contract. An object-body type can
opt in by calling `output.WriteDynamicMembers(this)` after its native
`WriteMember` calls, then route accepted extra input through
`input.DefineDynamicMember(this)`. These helpers preserve enumerable readonly
metadata. They cannot be mixed with array or scalar bodies.

`JSON.stringify` follows runtime property enumeration instead of the TDoc
contract. It includes exported enumerable native fields and enumerable dynamic
properties automatically; native methods remain excluded.

Construction is automatic. If the type has no user constructor, the NativeType generator already emits a parameterless constructor. If the type has a script constructor such as `Vec2(double x, double y)`, the generator emits `CreateTypedDocument()` so TDoc does not call that constructor with dummy arguments. Write a factory yourself only when construction needs extra setup. Member, element, and scalar assignment receive `ScriptDatum` (numbers and booleans do not allocate). Serialization writes through `TypedDocumentOutput`, a ref struct that must not be stored.

```csharp
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Runtime.Types;

[NativeType("Vec2")]
public sealed partial class Vec2 : ScriptObject, INativeTypedDocument
{
    [Export("x")] public double X;
    [Export("y")] public double Y;

    [Export]
    public Vec2(double x, double y)
    {
        X = x;
        Y = y;
    }

    public void WriteTypedDocument(ref TypedDocumentOutput output)
    {
        output.WriteElement(X);
        output.WriteElement(Y);
    }

    public void ReadTypedDocument(ref TypedDocumentInput input)
    {
        if (input.IsElement)
        {
            switch (input.ElementIndex)
            {
                case 0: X = ReadNumber(ref input); return;
                case 1: Y = ReadNumber(ref input); return;
                default:
                    throw input.Error("Vec2 array form requires exactly two numbers.");
            }
        }

        if (input.IsReadOnly)
        {
            throw input.Error("readonly is not supported by Vec2 TDoc members.");
        }

        switch (input.MemberName)
        {
            case "x": X = ReadNumber(ref input); return;
            case "y": Y = ReadNumber(ref input); return;
            default:
                throw input.Error($"Unknown field '{input.MemberName}' for native type 'Vec2'.");
        }
    }

    private static double ReadNumber(ref TypedDocumentInput input)
    {
        var value = input.Value;
        if (value.Kind != ValueKind.Number || !double.IsFinite(value.Number))
        {
            throw input.Error("Vec2 values require a finite number.");
        }

        return value.Number;
    }
}
```

```as
var named = tdoc Vec2 { x 3, y 4 };
var packed = tdoc Vec2 [3, 4];
var off = tdoc Flag false;
var user = tdoc User "xxx,xx,xxx,xx";
return packed.length();
```

The TDoc type-name prefix comes from `[NativeType]` through the engine catalog, so the implementation never declares its own script name. A NativeType that does not implement `INativeTypedDocument` is omitted from TDoc output (serialized as `null`) and is not a valid TDoc type name.

When flow analysis proves a local always holds one native object type, the compiler stores that local as the CLR type (`Vec2`) instead of `ScriptDatum`. Proven `new`, field reads/writes, `++`/`--`, compound assignments such as `+=`, and method calls bind to CLR constructors, fields, and methods (`newobj` / `ldfld` / `stfld` / `callvirt`) without boxing through `ScriptDatum`. Locals captured by closures, values reassigned to an unproven type, and receivers the compiler cannot prove (for example a function parameter) stay on the dynamic property protocol.

Static `[Export]` methods and `public static readonly double` or `bool` constants
live on the generated Type (`Vec2.Type`), like JavaScript class statics.
Instance members stay on native instances. A static factory returning `Vec2`
preserves the concrete native type proof, so subsequent instance access can
remain on direct CLR calls.

Rules:

- Instance fields must be public `double`, `int`, `bool`, or `string`.
- Instance methods use the same Core signatures as static exports, without a `thisObject` parameter.
- Script construction requires exactly one public constructor marked
  `[Export]`. With no marked constructor the Type is not constructible.
- Exported static methods remain methods of the instance CLR class and may
  access its private fields. Only members called directly from generated script
  IL must themselves be public.
- Do not store native fields in HiddenClass slots. Extra script properties still use the normal object path.


### Core signatures

Supported Core parameter and return types:

- `double`, `int`, `bool`, `string`
- CLR `int` aligns with the lowercase script `int32` constraint. Source
  `int32` boundaries and `[AuroraParam(MatchLevel.Exact)] int` require an
  exact integral Number in signed 32-bit range; weak host adapters retain
  their existing coercion behavior. Proven direct calls use the native
  `System.Int32` ABI. Inferred integer storage preserves Number arithmetic; only range-proven operations or explicit bitwise wrapping remain integer operations. Declared integer stores and returns check range.
- CLR `long` / `ulong` align with script `int64` / `uint64`. Proven direct
  calls use `System.Int64` / `System.UInt64`. Same-kind script arithmetic
  wraps like the CLR integer; mixed `int64`/`uint64`/`Number` operands become
  `double`. Weak adapters still coerce in-range exact integers across those
  kinds; a declared `Number` parameter rejects an `int64` argument.
- `void` returns: a CLR `void` method is a procedure. Direct native calls used as statements do not materialize a result. Dynamic, exported, or otherwise value-producing calls observe script `null`, matching script `native func work(...) void`.
- `ScriptDatum`
- any `ScriptObject` subclass (`ScriptArray`, packed arrays, `Path`, `Proxy`, `Regex`, `Date`, `HashMap`, `Error`, `ClosureFunction`, wrappers)

Optional implicit prefixes, in this order only:

1. `ScriptContext ctx` — not a script argument.
2. `ScriptObject thisObject` — the receiver; the parameter name must be `thisObject`.

Trailing C# default values are allowed. `params double[]` and `params ScriptDatum[]`
are allowed on Datum adapters only. An object-backed NativeType may put the broad
behavior in an explicit `DynamicAdapter` while exporting a fixed, directly callable
Core signature, as the variadic Path helpers do.

Public static `readonly double` or `readonly bool` fields marked `[Export]` become script constants. Unshadowed reads emit `ldsfld` and preserve Number or Boolean identity, without boxing.

`[AuroraParam(MatchLevel.Exact)]` or `Strict` tightens adapter coercion. `MatchFailure` controls adapter mismatch: `Default` infers NaN for numeric returns and null otherwise; `Throw` raises `AuroraRuntimeException`.

Object returns keep the original `ValueKind` through `ScriptDatum.WriteObject` / `FromObject`, so `Array`, `Date`, and `Error` are not collapsed to a generic object.

### Direct calls

When argument types are proven, the compiler calls the Core method directly. Requirements:

- Unshadowed global receiver (`Math.abs(x)`, not `var m = Math; m.abs(x)`).
- Public Core method without `params`.
- Compatible proven argument types, including optional trailing defaults.
- Catalog metadata present. Infrastructure native types in the engine assembly
  are always included. Application types must be selected with
  `WithNativeTypes`, `AddNativeType<T>()`, or scanned from assemblies with
  `AddNativeTypes`. `ClearNativeTypes()` removes previously selected application
  types; infrastructure Types stay registered.

```csharp
var options = EngineOptions.Default.WithCompiler(compiler =>
    compiler.AddNativeTypes(typeof(Vec2).Assembly));
```

`params` exports, spread arguments, shadowed globals, and unproven argument types stay on the generated Datum adapter.

### Type and generator rules

- The class must be a public sealed, non-abstract, non-generic, top-level `partial` `ScriptObject` in a namespace. Persistence and OnlyRun emit direct calls into a generated assembly, so internal NativeTypes are not supported.
- `WithNativeTypes`, `AddNativeType<T>()`, and `NativePackageDefinition` reject types that are not generated in that shape, package types listed as NativeTypes, value receivers, engine infrastructure types, and types missing `Register` / `RegisterPackage`.
- Implementing `INativeTypedDocument` does not require a factory. The generator emits construction for TDoc. Write `CreateTypedDocument()` only when the empty instance needs extra setup.
- Invalid globals are `AURORAEXP001`; unsupported members/signatures are `AURORAEXP002`; duplicate script names are `AURORAEXP003`.
- Unsupported: `async`, `Span`/`ref`/`out`/`in`, generic methods, nested types, records, empty export names, `params` with `[AuroraParam]`, `ctx`/`thisObject` after script parameters.

Referencing `AuroraScript.JIT` brings in the hosting generator automatically. Do not apply `AuroraGeneratedExportAttribute` or `AuroraGeneratedConstantAttribute` by hand.

## Custom iteration

Override `ScriptObject.GetEnumerator()` to supply values to a script `for-in` loop. Each loop stores a mutable `ScriptEnumerator` struct locally. Copying the struct copies its position. A C# helper that advances the caller's position must accept `ref ScriptEnumerator`. Use `default` for an empty enumerator.

Rebuild host assemblies and persisted scripts compiled against the previous class-based enumerator. Code that used `null` or shared an enumerator instance needs to account for the new value semantics.

## Domains And State

An engine owns compiled code and shared prototypes. A `ScriptDomain` owns one isolated global/module registry.

```csharp
using var first = engine.CreateDomain(userState: ScriptObject.Null);
using var second = engine.CreateDomain(userState: ScriptObject.Null);
```

Use separate domains for isolated executions over the same compiled assembly.

## Hot Patch

Enable hot reload in runtime options, then patch a loaded domain:

```csharp
var mainPath = Path.GetFullPath(Path.Combine(scriptRoot, "main.as"));

await domain.ReplacePatchAsync(
    mainPath,
    "@module(MAIN); export func run() { return 43; }");
```

Host-side string overloads require an absolute file path or virtual full path. The path must fall under the current source resolver. In a composite resolver, the longest matching root is used. This is intentional: patching a non-existent script with a relative path would otherwise assign the patch to an arbitrary resolver namespace. Script-side `HotPatch.replace` / `HotPatch.incremental` may omit the path to patch the current module, or use a relative path resolved from the current module full path.

A patch targets the loaded module at the exact resolved full path; `@module` name is never used to select the target. Reusing a loaded name at a different path produces a name conflict. At an existing path, a patch cannot declare a different explicit name. It may omit `@module`, in which case the existing module object and any explicit name already attached to it are preserved.

If no module is loaded at the resolved path, the patch creates a new module there. It is anonymous when the patch omits `@module`; an explicit name is allowed only when no module at another path already uses it.

```csharp
await domain.ReplacePatchAsync(
    Path.GetFullPath(Path.Combine(scriptRoot, "main.as")),
    """
    @module(MAIN);
    import util from "./util";
    export func run() { return util.value; }
    """);
```

Patch types:

- `Replace`: replaces matching module members.
- `Incremental`: adds new members and updates matching members.
- `IgnoreDepends`: skips dependencies that are already loaded.

## MCP Workflow

For AI-assisted development:

1. Read `host-integration` for .NET host usage, including native host exports.
2. Read `host-api` for a structured API index (`NativeType`, `Export`, `AddNativeType`, `WithNativeTypes`).
3. Use `aurora_search_runtime_api` or `aurora_get_runtime_api` before using runtime APIs that look like JavaScript built-ins.
4. Use `aurora_check_script` to validate generated in-memory script text.
5. Use `aurora_run_script` to execute a small module or block and inspect `stdout`, `stderr`, and `result`.
6. Use `aurora_check_file` or `aurora_run_file` when the script exists on disk and imports/includes should be resolved by the file-system resolver.
7. Use `aurora_build_workspace` when the resolver should compile every visible `.as` file under a root.
