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

For repeated synchronous calls, pass `ScriptDatum` values directly. C# 13 and later support expanded arguments for the `params ReadOnlySpan<ScriptDatum>` overload. An array or a slice can also supply the values.

```csharp
ScriptDatum[] args = [ScriptDatum.FromNumber(10), ScriptDatum.FromNumber(20)];
var sum = domain.Execute("MAIN", "add", args.AsSpan());
var next = domain.Execute("MAIN", "add", sum, ScriptDatum.FromNumber(1));
```

`Execute`, `ClosureFunction.InvokeClr` and blocks without imports read a `ReadOnlySpan<ScriptDatum>` directly. Pass the domain explicitly for repeated calls to an unbound block.

`Execute` and `CompiledBlock.Invoke` also accept `ReadOnlySpan<ScriptObject>`. The runtime converts the values needed by the callee to `ScriptDatum`. Fixed-parameter functions can ignore extra values. Rest parameters receive all remaining arguments and checked callbacks enforce their declared count.

Temporary argument storage uses up to 32 inline slots per call. An imported block needs a contiguous buffer with its modules first, so each import occupies one slot. When the required buffer exceeds 32 slots the runtime creates an exact-sized array. For wide calls without imports, passing a reusable `ScriptDatum[]` or a slice avoids that allocation.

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
See [CompileBlock import details](language-reference.md#compileblock).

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

Use `engine.NewEnvironment()` to prepare a global environment before passing it to `engine.CreateDomain(environment)`. Each domain inherits the global type bindings of its own engine. The engine global itself and environments from other engines are invalid arguments. Invoke a `CompiledBlock` with a domain or context from the engine that compiled it.

Built-in types, read-only NativeType registrations and frozen CLR aliases are protected against reassignment, deletion and forced property copies. For a domain-specific service that can change at runtime, use a writable global under a separate name.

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

The script directory can contain any number of `@global()` files. The resolver
identifies each file by its header. Keep hand-written functions, variables and
callback signatures in `global.as` and generated object declarations in
`native.global.as`. Each name belongs to one file. Both are visible without imports.

Use [ScriptDoc](script-doc.md) to document a native type, exported field,
constructor, method, visible parameter or return value. The generator writes
`///` comments with `@param` and `@returns` tags above each signature.
Query `aurora_get_native_type` with `rootDirectory` or `sourcePath`. Pass fresh
host declarations as `expected` to `aurora_validate_native_declarations` to
compare signatures. Verify behavior on the host that registers the types.

The export uses generated metadata for the selected types. It excludes built-ins,
importable packages, replaceable members, implicit receivers and `ScriptContext`.
Dynamic values stay unannotated. Each registered signature is checked against
the selected exports. A declaration never grants access to a CLR member.

### Exported constants

Mark a public `const` or `static readonly` scalar field with `[Export]`. The
generator reads its value when writing `native.global.as`. Accessing a static
field can run the host type initializer. Use values that stay stable across
export and deployment. The linker checks declared values against registered
fields. Instance fields and getters describe access and type only.

| CLR field | Script type | Generated literal |
|---|---|---|
| `sbyte` | `int8` | `-128` |
| `byte` | `uint8` | `255` |
| `short` | `int16` | `-32768` |
| `ushort` | `uint16` | `65535` |
| `int` | `int32` | `-1` |
| `uint` | `uint32` | `0xFFFF0000` |
| `long` | `int64` | `-9223372036854775808L` |
| `ulong` | `uint64` | `18446744073709551615UL` |
| `float`, `double` | `Number` | `3.141592653589793` |
| `bool` | `Boolean` | `false` |
| `string` | `String` | `"RGBA"`, `""`, `null` |

`aurora_get_native_type` exposes the literal in `signature` and its value in
`value`. The tool returns `int64` and `uint64` values as decimal strings to
preserve every digit in JSON clients. A declared `null` has a JSON null value.
A declaration without a literal omits the `value` key.

### Native object references

Register each referenced type with the compiler. Use its concrete CLR type for
exported fields, getters, setters, parameters and results. A public `static readonly`
field of a registered native type exports a shared reference. Its declaration
records the type and name, for example `static const Color RED;`. The binding
is constant. Call `Frozen()` on the instance before publishing it to protect
its fields and dynamic properties from script writes. Host code remains responsible
for writes from C#.

The example host registers `Color` with byte channels and a packed `uint32`
in `0xRRGGBBAA` order. A new color defaults to alpha 255. Named colors are
frozen and `clone()` returns a writable copy.

```as
const Color shade = Color.RED.clone();
shade.a = 128;
const uint32 packed = shade.toRgba();
const Color restored = Color.fromRgba(packed);
const Color overlay = tdoc Color 0xFF000080;
```

`Color.RED_RGBA` is `0xFF0000FF`. `fromHex` accepts `#RRGGBB` or `#RRGGBBAA`
and `toHex()` returns `#RRGGBBAA`. Use `toHex(false)` for `#RRGGBB`. `TypedDocumentOutput.WriteHexValue(uint)`
writes the packed TDoc scalar as eight uppercase hexadecimal digits with a `0x`
prefix. Scalar documents contain only the packed value.

Static-only types omit a constructor. A minimal hand-written subset follows.

```as
@global();

declare type Stats {
    static const Number PI = 3.141592653589793;
    static func mean(Number a, Number b) Number;
}

declare type Vec2 {
    constructor(Number x, Number y);
    Number x;
    Number y;
    func length() Number;
    static const Number DIMENSIONS = 2;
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

// Clear selected application types (infrastructure Types remain):
compiler.ClearNativeTypes();
```

`Register` accepts any `ScriptObject` when a Type needs to be exposed under a
nested object instead. Types selected through the compiler options are global,
engine-scoped registrations.

The engine always registers `Math`, `JSON`, `XML`, `XmlDocument`, `XmlElement`, `TDoc`, `console`, `Conv8`, and `HotPatch`.
`typeof Math`, `typeof console`, and `typeof Conv8` are `"type"`; `new Math()`, `new console()`, and `new Conv8()`
fail because those Types have no exported constructor.

`console.log` uses the ordinary export overload rules. One or two unknown values can
call its `ScriptDatum` overloads directly; primitive arguments can select primitive
overloads. Spread calls and unsupported argument shapes use the shared dynamic adapter.

`Conv8` reads and writes scalars and UTF-8 text on a `UInt8Array` only. Multi-byte
values take `littleEndian` (default `true`). There is no script `Encoding` global.

### Built-in object contracts

Use `new` for constructible types including Date, Array, Object and user NativeTypes. Number, Boolean and String also provide conversion calls. Call exported static methods such as `Date.parse` directly.

Date and HashMap place their getters on frozen prototypes. Date component getters expose script numbers. Script `date.toString()` uses the invoking engine's `Runtime.DateTimeFormat`. Error exposes a read-only enumerable message and captures the script call stack.

Array has a live length setter. The compiler can specialize indexing, push, construction and loops for known receivers. See the [performance guide](performance-best-practices.md) for array and numeric storage.

Hosts describe exported members with `NativeType` and `Export`. The engine owns the catalogs for immutable primitive receivers. Exact signed and unsigned 64-bit values format as invariant decimal or uppercase hexadecimal with `toString(16)`. Number uses current-culture decimal and Int32 hexadecimal formatting.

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

Static `[Export]` methods and [exported constants](#exported-constants)
live on the generated Type (`Vec2.Type`), like JavaScript class statics.
Instance members stay on native instances. A static factory returning `Vec2`
preserves the concrete native type proof, so subsequent instance access can
remain on direct CLR calls.

Rules:

- Public instance fields support `double`, `sbyte`, `byte`, `short`, `ushort`, `int`, `uint`, `bool`, `string` and registered native object types.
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
- `sbyte`, `byte`, `short`, `ushort` and `uint` require exact integral Number values in the CLR range. The generated adapter validates dynamic inputs. Proven calls pass the CLR value directly.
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

Trailing C# default values are allowed. Static exports can accept any number of
mixed script values in a single `params ReadOnlySpan<ScriptDatum>` parameter.
Only the implicit prefixes above may precede it. The span is valid during the
call. Its script declaration uses `...values`.

```csharp
[Export("count")]
public static int CountCore(params ReadOnlySpan<ScriptDatum> values) => values.Length;
```

A matching fixed overload takes priority. The compiler uses the span overload
when no fixed signature matches. It stores up to eight values in a local buffer
and rents a buffer for larger calls. A spread expression such as
`console.log(...values)` uses the dynamic adapter.

For unshadowed native constants, the compiler emits `ldsfld` for `static readonly` fields and loads CLR literals directly for `const` fields. Both paths preserve the script type without boxing.

`[AuroraParam(MatchLevel.Exact)]` or `Strict` tightens adapter coercion. `MatchFailure` controls adapter mismatch: `Default` infers NaN for numeric returns and null otherwise; `Throw` raises `AuroraRuntimeException`.

Object returns keep the original `ValueKind` through `ScriptDatum.WriteObject` / `FromObject`, so `Array`, `Date`, and `Error` are not collapsed to a generic object.

### Direct calls

When argument types are proven, the compiler calls the Core method directly. Requirements:

- Unshadowed global receiver (`Math.abs(x)`, not `var m = Math; m.abs(x)`).
- A public Core method with a supported signature.
- Compatible proven argument types, including optional trailing defaults.
- Catalog metadata present. Infrastructure native types in the engine assembly
  are always included. Application types must be selected with
  `WithNativeTypes`, `AddNativeType<T>()`, or scanned from assemblies with
  `AddNativeTypes`. `ClearNativeTypes()` removes selected application
  types; infrastructure Types stay registered.

```csharp
var options = EngineOptions.Default.WithCompiler(compiler =>
    compiler.AddNativeTypes(typeof(Vec2).Assembly));
```

Static exports with `params double[]` or `params ScriptDatum[]` use the Datum adapter.
Shadowed globals follow normal script lookup. Calls without a compatible direct
signature use the adapter.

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

### Patch boundaries

Use the [hot reload example](hot-reload.md) to verify state across an incremental patch and a full replacement in the same domain.

A module with any `export const`, `export enum` or `export native func` is stable. Both patch modes reject the entire module, even when the patch only edits an ordinary function. An `include` brings the exported declarations into the including module. An `import` leaves the importing module's classification unchanged. Patches cannot introduce stable exports. Rebuild and create a new domain to change a stable module.

Stable modules still allow writes to mutable state. Runtime properties do not affect patch eligibility. An incremental patch can use an existing dynamic module property by name. Its current value supplies no type guarantee.

| Mode | Effect on a dynamic module |
| --- | --- |
| `Incremental` | Retains omitted members and adds new ones. Update ordinary functions and writable variables. Reference existing module constants, enums and native functions by name without repeating their declarations. An existing import alias must keep its target. |
| `Replace` | Recompiles the module, clears its properties and initializes the new source. This can change or remove non-exported constants, enums and native functions. Recreate any dynamic properties the new version needs. |
| `IgnoreDepends` | Reuses all loaded dependencies. Both patch modes always reuse loaded stable dependencies. |

Preserve existing typed variable contracts, visibility and script type layouts. A retained function reference still executes its original code and reads live module state. The compiler checks declarations across participating modules before running initializers. A conflict raises `AuroraCompilationException`. Script exceptions during initialization can leave earlier writes in place.

## MCP workflow

Check host signatures in `host-api` and script calls in `runtime-api`. For workspace checks use `aurora_check_file` with a root, entry path and optional source overlays. Use `aurora_build_workspace` to compile the full resolver set. Validate application-specific Native registrations in the configured host. Use the [programming guide](ai-programming-guide.md) for the script boundary.

## XML documents

Use [XML, XmlDocument and XmlElement](xml.md) for document navigation, edits and output. Configure `RuntimeOptions.XmlLimits` through `EngineOptions.WithRuntime` before creating the engine. File and network access stay with the caller. The XML parser accepts text and rejects DTDs.
