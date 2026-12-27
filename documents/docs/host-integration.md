# AuroraScript Host Integration Guide

Version target: AuroraScript.JIT 5.0.0

This document describes the .NET host-side API used to embed AuroraScript, load scripts from custom stores, expose CLR services, run modules and blocks, and apply runtime patches.

Look up .NET members such as `AuroraEngine.BuildAsync` with `aurora_get_host_api` or the [host catalog](../schema/host-api.json). See [API lookup](api-reference.md) for script calls and project exports.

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

For a frequently used export, create an `AuroraScript.Runtime.ScriptMethodSymbol` once. A host can declare the symbol before building the engine and share it across domains.

```csharp
public static class EntryPoints
{
    public static readonly ScriptMethodSymbol Add = new("MAIN", "add");
}
```

```csharp
var total = domain.Execute(EntryPoints.Add, args.AsSpan());
var incremented = domain.Execute(EntryPoints.Add, total, ScriptDatum.FromNumber(1));
```

The symbol holds the two names and lookup positions. Each call checks those positions in the receiving domain and reads the current export, so the same symbol follows hot patches. A closure obtained from `GetMethod` retains the specific function resolved at that time. If engines with different layouts alternate frequently, separate symbol instances can avoid repeated searches. Sharing a symbol does not synchronize writes to script state.

For repeated calls in one domain, bind once after creating the domain and reuse the returned `ScriptMethod`. Both `domain.BindMethod(EntryPoints.Add)` and `domain.BindMethod("MAIN", "add")` create a domain-specific binding. The symbol overload shares validated lookup positions with `Execute` during binding. Subsequent calls use the binding's own slots.

```csharp
var add = domain.BindMethod(EntryPoints.Add);
var result = add.Invoke(10, 20);
var overridden = add.InvokeWithState(new ScriptObject(), args.AsSpan());

// Reuse an exclusively owned context for synchronous calls in the same domain.
var context = new ScriptContext(domain);
var again = add.Invoke(context, args.AsSpan());
```

Binding checks ordinary exports immediately and throws `AuroraException` for a missing, hidden or non-callable target. An export getter runs on invocation. A registry that requires ordered getter reads defers module resolution until invocation. The binding checks the current layouts and reads the current function on every call. If a patch changes the layout it resolves the names again. Invocation follows `Execute` visibility and error rules, including a null result if the member becomes internal.

Keep a binding with its domain. Use a separate binding for each domain. `Invoke` takes script arguments, including positional `ScriptObject` values. Use `InvokeWithState` to override the default state. A caller-supplied context must be active, belong to the bound domain and remain exclusive to the synchronous call.

`Execute`, `ClosureFunction.InvokeClr` and blocks without imports read a `ReadOnlySpan<ScriptDatum>` directly. Pass the domain explicitly for repeated calls to an unbound block.

`Execute` and `CompiledBlock.Invoke` also accept `ReadOnlySpan<ScriptObject>`. The runtime converts the values needed by the callee to `ScriptDatum`. Fixed-parameter functions can ignore extra values. Rest parameters receive all remaining arguments and checked callbacks enforce their declared count.

Temporary argument storage uses up to 32 inline slots per call. An imported block needs a contiguous buffer with its modules first, so each import occupies one slot. When the required buffer exceeds 32 slots the runtime creates an exact-sized array. For wide calls without imports, passing a reusable `ScriptDatum[]` or a slice avoids that allocation.

Pass a registered NativeType instance or a `ScriptObject` as `userState`. The domain, call frames and detached callbacks carry the original reference. The engine checks plain instances against its own native catalog. A typed `context` alias requires a selected NativeType assignable from the supplied instance.

Use the `userState` argument to override the domain default for one call. Pass script arguments as `ScriptDatum` values or a span. A leading positional `ScriptObject` denotes the state. To pass a plain host instance as a script argument, use `engine.ToNativeDatum(instance)`.

```csharp
var state = new UserState();
using var domain = engine.CreateDomain(userState: state);
var result = domain.Execute("MAIN", "player");
if (result.TryGetNative<UserState>(out var current))
    Console.WriteLine(ReferenceEquals(current, state)); // True for a plain UserState.
```

```as
@module(MAIN);
context bag;
context user as UserState;

export native func player() UserState {
    return user;
}
```

`player$native` returns `UserState`. Proven callers invoke members on that instance. The `$typed` shell still returns `ScriptDatum` for `Execute` and other dynamic calls. An untyped `context bag;` resolves properties by name. Use a typed alias for frequently accessed fields. There is no `$state` identifier.

## Numeric values in ScriptDatum

On x64 a `ScriptDatum` occupies 16 bytes. Scalar values share a type tag and
store the full 64-bit payload. Read `Kind` before accessing `Number`, `Int64` or
`UInt64`. Each property interprets the same bits according to its own type.

Use `ScriptDatum.FromInt32(int)` for an `int32` tag and `ScriptDatum.FromNumber(double)` for floating-point values. The datum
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

### Generate native declarations from a C# project

Use an SDK-style C# project with a direct reference to an `AuroraScript.JIT`
package that includes `AuroraGenerateNativeDeclarations`. In Solution Explorer,
right-click the host project and choose **AuroraScript**. **Set Declaration
Directory...** saves the folder in the project. **Generate native.global.as**
runs once, **Open native.global.as** opens the result, and **Generate Before
Build** toggles automatic generation. Save C# edits before running the command.

These project settings also work with the .NET CLI and CI without Visual Studio.
The directory defaults to `Scripts` and accepts a project-relative or absolute
path. Automatic generation defaults to `false`.

```xml
<PropertyGroup>
  <AuroraNativeDeclarationDirectory>Assets/Scripts</AuroraNativeDeclarationDirectory>
  <AuroraAutoGenerate>true</AuroraAutoGenerate>
</PropertyGroup>
```

With these settings, a build generates `Assets/Scripts/native.global.as`
before C# compilation. The first build copies it and the project's other
`.as` files under that directory to the corresponding output folder. Existing
copy policies on the other scripts are preserved. Design-time builds skip
generation. Unchanged inputs skip scanning and identical output keeps its timestamp.

To generate once with automatic generation disabled, run this from the project directory.

```sh
dotnet msbuild Host.csproj -restore -t:AuroraGenerateNativeDeclarations
```

The scanner reads the current project's evaluated C# sources, references and
conditional symbols. It includes public global `[NativeType]` classes even if
the host has yet to register them. Imported `[NativePackage]` types and types
defined only in other assemblies are outside the global declarations. Select
the framework with `AuroraNativeTargetFramework` for a multi-targeted host.
All outputs share one file, using the first target framework by default.
The scanner never runs host initializers. A `static readonly` value it cannot
prove from source appears with its type only. Use the runtime export above
when the contract must reflect a specific registration set or runtime values.

Keep custom declarations in `global.as`. The generated file carries a checksum.
If it was edited or contains unrelated text, generation stops and leaves it
intact. After reviewing the file, confirm replacement in the manual VS command
or append `-p:AuroraOverwrite=true` to the one-time command.

### Exported constants

Mark a public `const` or `static readonly` scalar field with `[Export]`. The
runtime export reads its value when writing `native.global.as`. Accessing a static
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
| `float` | `float32` | `0.10000000149011612` |
| `double` | `float64` | `3.141592653589793` |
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
is constant. On a `ScriptObject` instance, call `Frozen()` before publishing
it to block script writes. Plain classes can expose read-only fields or getters.
The host remains responsible for C# writes.

The example host registers `Color` with byte channels and a packed `uint32`
in `0xRRGGBBAA` order. A new color defaults to alpha 255. Named colors are
shared instances. Their channel setters reject writes. Call `clone()` to edit a copy.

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

Choose a public, top-level, non-generic `partial class` in a namespace.
A plain class can keep its business base class. Both plain classes and sealed
`ScriptObject` hosts can serve as context state and opt into TDoc. A type with
only static exports uses an ordinary class with no exported constructor.

```csharp
using AuroraScript.Hosting;
using AuroraScript.Runtime;

namespace Game;

[NativeType("Stats")]
public sealed partial class StatsSupport
{
    [Export("mean", MatchFailure.ReturnNaN)]
    public static double MeanCore(double a, double b) => (a + b) / 2D;

    [Export("echo", MatchFailure.Throw)]
    public static ScriptDatum EchoCore(ScriptDatum value) => value;
}
```

The engine publishes selected types automatically. The generated `Register`
method can also attach a Type to another script object. Selecting plain classes
in the compiler options is required for instance access in that engine.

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

Use a plain class for host-owned entities. The generator exposes only `[Export]`
members. The CLR reference keeps its identity in fields, arrays, closures and
method results. See the `BattleExample.cs` and `tests/battle.as` example pair.

```csharp
using AuroraScript.Hosting;

namespace Game;

public abstract class Entity
{
    public int Id { get; init; }
}

[NativeType("Actor")]
public partial class Actor : Entity, IDynamicExtensible
{
    [Export("hp")] public int Hp = 100;
    [Export("hit")] public virtual int Hit(int damage) => Hp -= damage;
}

[NativeType("Boss")]
public sealed partial class Boss : Actor
{
    [Export("phase")] public int Phase = 1;
    public override int Hit(int damage) => base.Hit(damage / 2);
}
```

Select both classes before building the script. A host-created object needs
no exported constructor. Only a concrete class with a public `[Export]`
constructor supports script `new`.

```as
@module(BATTLE);

export native func strike(Actor target) int32 {
    if (target.combo == null) target.combo = 0;
    target.combo += 1;
    return target.hit(24);
}

export func pass(Actor target) { return target; }
```

```csharp
var options = EngineOptions.Default.WithCompiler(c =>
{
    c.SourceResolver = ScriptSources.FileSystem(scriptDirectory);
    c.AddNativeType<Actor>().AddNativeType<Boss>();
});
var engine = new AuroraEngine(options);
await engine.BuildAsync("battle.as");
using var domain = engine.CreateDomain();
var boss = new Boss { Id = 42 };
var target = engine.ToNativeDatum(boss);
var first = domain.Execute("BATTLE", "strike", target);   // 88
var second = domain.Execute("BATTLE", "strike", target);  // 76
var returned = domain.Execute("BATTLE", "pass", target);
if (!returned.TryGetNative<Actor>(out var actor) || !ReferenceEquals(actor, boss))
    throw new InvalidOperationException("Expected the same entity.");
engine.ClearDynamicMembers(boss); // removes combo, leaves Hp at 76
```

`Actor` accepts a `Boss` and dispatches virtual methods to its override.
Register every annotated base and subclass that will enter the script.
A subclass without its own annotation uses the nearest annotated contract.
An annotated subclass missing from the receiving engine is rejected. Only
instance exports are inherited. An override keeps the base export name and
signature. Hiding an inherited export under the same script name is invalid.

`ValueKind.NativeObject` holds a plain instance by reference. `typeof target`
returns `"Boss"`. Equality and hash keys use reference identity. Script
`Object` parameters accept the value. In C#, use the exported CLR type or
`ScriptDatum`. The `ScriptDatum.Object` view returns null, `TryGetScriptObject`
returns false and `ToObject` throws. A null CLR reference becomes script null.
`TryGetNative<T>` returns false for null or an incompatible type.

#### Dynamic properties on plain instances

- `IDynamicExtensible` lets the script add properties directly on a selected
  instance. It requires no dictionary or callback implementation. The first
  capable class in the inheritance chain gets one private reference. The
  first added key allocates its storage. A class without this capability
  gets no extra instance field.
- The Type itself stays fixed. A shared object returned by a static member
  follows its own instance contract. A constructor export is independent of
  this choice.
- Dot access and calculated keys resolve actual instance exports first.
  `target["phase"]` updates the field on `Boss`. A null getter, a read-only
  member or an invalid assignment cannot create a shadow property. Integer
  indexing honors `IAuroraNativeIndexer`. Unexported CLR members stay private.
- Added names use ordinal comparison. A missing key reads as null. Assigning
  null keeps the key. `delete target.combo` removes it. Deleting the final key
  releases the storage. Reinserted keys go to the end. A fixed instance rejects
  unknown writes. A misspelled dot member on a known sealed, fixed type is a
  compile-time error.
- `Object.keys`, `for in`, object spread and JSON visit enumerable exports
  followed by added keys in insertion order. `Object.assign` writes one key
  at a time. Successful writes survive a later error. Freezing, cloning a
  host entity and using it as a prototype raise script errors. Only entities
  implementing [INativeTypedDocument](#native-types-in-tdoc) participate in TDoc.
- Domains that share an entity share its added properties. Serialize mutations
  in host code. Retire old aliases before pool reuse, then call
  `engine.ClearDynamicMembers(entity)`. Clearing does not revoke a retained
  reference. A stored closure can keep its domain state alive. Use an
  exported field for a value present on most instances in a hot loop.

#### ScriptObject instances

Choose a sealed `ScriptObject` subclass for prototype behavior or script freezing. Native fields and exported getter/setter pairs use
generated property overrides. Ordinary exported methods live on a generated
prototype. Additional properties use the existing script object storage.

```csharp
using System;
using AuroraScript.Hosting;
using AuroraScript.Runtime.Types;

namespace Game;

[NativeType("Point")]
public sealed partial class Point : ScriptObject
{
    [Export("x")]
    public double X;

    [Export("y")]
    public double Y;

    [Export]
    public Point(double x, double y) : base(NativePrototype)
    {
        X = x;
        Y = y;
    }

    [Export("length")]
    public double LengthCore() => Math.Sqrt((X * X) + (Y * Y));
}
```

When `Point` is selected with `WithNativeTypes` or `AddNativeType`, the engine already
registers the constructor Type. Call `Point.Register` only for a nested object
or a type outside that catalog:

```csharp
Point.Register(global);
```

Script code can then construct and use instances:

```as
var point = new Point(3, 4);
return point.length();
```

Host code can also `new Point(3, 4)` and pass the instance as `ScriptDatum.FromObject(point)`.

If a `ScriptObject` host exports an ordinary instance method, every user-written
constructor must explicitly call `base(NativePrototype)`, as in the example. The
generator does this automatically for constructors that it creates. If the host
has only native fields, getter/setter exports, or static exports, no per-type prototype
is generated and `base(NativePrototype)` must not be used; the normal `ScriptObject`
constructor remains valid.

For `ScriptObject` hosts, `RegisterNativeMembers` populates the shared prototype. Exported methods are
non-writable and non-enumerable by default. A script can add a new property
such as `point.label`. Assigning to `point.length`, including through an alias,
an index or `Object.assign`, fails. An explicit `[Export("name", Writable = true)]`
keeps that method dynamically replaceable and excludes it from direct calls.
Fixed built-in methods such as `Array.push` follow the same rule. Writes to
read-only fields and getter-only properties raise a script error.

Use `new Point(3, 4)` to invoke an exported constructor. A type annotation or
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

Implement `INativeTypedDocument` on a concrete `[NativeType]` class and register it with the compiler. Script literals, `TDoc.parse`, `TDoc.stringify` and `TypedDocumentSerializer` use the same contract. Plain classes keep their CLR base class. Pass the instance to the serializer with `engine.ToNativeDatum(instance)` and recover a plain result with `datum.TryGetNative<T>(out var value)`. A `ScriptObject` host keeps its script representation.

`WriteTypedDocument` chooses the canonical stored shape. The first `WriteMember` call emits an object body (`Vec2 {x 3,y 4}`); the first `WriteElement` call emits an array body (`Vec2 [3,4]`); the first `WriteValue` call emits a scalar body (`User "a,b,c"`, `State 10000000000`, `Flag false`). Do not mix those calls on one write. `WriteValue` accepts only null, boolean, number, or string. `ReadTypedDocument` handles all three shapes through one input: inspect `IsMember` / `IsElement` / `IsValue`, then get `MemberName`, `ElementIndex`, and `Value`. Array form is the compact layout for vectors; scalar form is the compact layout for ids, flags, and packed strings.

For extra properties, implement `IDynamicExtensible` on a plain host or use
a `ScriptObject` host. Each type chooses which names to persist. An object-body type can
opt in by calling `output.WriteDynamicMembers(this)` after its native
`WriteMember` calls, then route accepted extra input through
`input.DefineDynamicMember(this)`. These helpers preserve enumerable readonly
metadata. A readonly extra property rejects assignment and deletion. An extra
name cannot replace an exported member. Array and scalar bodies have no named properties.

`JSON.stringify` follows runtime property enumeration instead of the TDoc
contract. It includes exported enumerable native fields and enumerable dynamic
properties automatically; native methods remain excluded.

TDoc uses a parameterless constructor or a public static `CreateTypedDocument()` factory. The generator supplies a factory when a class has only parameterized constructors. Supply your own when a business base class needs arguments or construction requires extra setup. Return a new instance of the registered class. The script constructor can stay unexported. The engine binds the factory once. Member, element and scalar input use `ScriptDatum`. The output is a ref struct that must not be stored.

```csharp
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Serialization;

namespace Game;

[NativeType("Vec2")]
public sealed partial class Vec2 : INativeTypedDocument, IDynamicExtensible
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
        output.WriteMember("x", X);
        output.WriteMember("y", Y);
        output.WriteDynamicMembers(this);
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
                    throw input.Error("Vec2 accepts at most two coordinates.");
            }
        }

        if (input.IsReadOnly && input.MemberName is "x" or "y")
            throw input.Error("Coordinates must be writable.");

        switch (input.MemberName)
        {
            case "x": X = ReadNumber(ref input); return;
            case "y": Y = ReadNumber(ref input); return;
            default:
                input.DefineDynamicMember(this);
                return;
        }
    }

    private static double ReadNumber(ref TypedDocumentInput input)
    {
        var value = input.Value;
        if (value.Kind is not (ValueKind.Number or ValueKind.Int32) || !double.IsFinite(value.Number))
        {
            throw input.Error("Vec2 values require a finite number.");
        }

        return value.Number;
    }
}
```

```as
var named = tdoc Vec2 { x 3, y 4, readonly label "offset" };
var packed = tdoc Vec2 [3, 4];
var restored = TDoc.parse(TDoc.stringify(named));
return [restored.label, packed.x, packed.y];
```

The TDoc type-name prefix comes from `[NativeType]` through the engine catalog, so the implementation never declares its own script name. A registered NativeType can be assigned by reference in a script field such as `Actor owner player`. Without `INativeTypedDocument`, it cannot be constructed from TDoc data, and the writer omits such members or emits `null` at the root.

When flow analysis proves a local always holds one native object type, the compiler stores that local as the CLR type (`Vec2`) instead of `ScriptDatum`. Proven `new`, field reads/writes, `++`/`--`, compound assignments such as `+=`, and method calls bind to CLR constructors, fields, and methods (`newobj` / `ldfld` / `stfld` / `callvirt`) without boxing through `ScriptDatum`. Typed parameters can also retain the native CLR reference. Unknown receivers use the dynamic property protocol.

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
- Exported fields use CLR storage. Extra script properties require `IDynamicExtensible` on a plain class or the regular `ScriptObject` storage.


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
  wraps like the CLR integer. A script `Number` accepts all four numeric tags.
  Use `ScriptDatum.IsNumeric` to test a dynamic argument. Read `Int64` or
  `UInt64` for the corresponding tag and `Number` for `int32` or `float64`.
- CLR `float` maps to `float32`. The generated adapter accepts numeric values,
  rounds to single precision and rejects finite overflow. Both direct and
  dynamic calls widen the returned single to the script `float64` tag.
- CLR `double` maps to `float64`. The exact adapter accepts only values that
  round-trip without precision loss. A script can explicitly cast with
  `(float64)value` to allow rounding. Use a `ScriptDatum` parameter to
  preserve the full numeric range across a host call.
- `void` returns: a CLR `void` method is a procedure. Direct native calls used as statements do not materialize a result. Dynamic, exported, or otherwise value-producing calls observe script `null`, matching script `native func work(...) void`.
- `ScriptDatum`
- selected plain `[NativeType]` classes, including abstract base contracts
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

- Application types must be public, top-level, non-generic `partial` classes in a namespace. Plain classes may be abstract. `ScriptObject` hosts and packages must be sealed. C# static classes are unsupported.
- `AddNativeType<T>()` accepts class type arguments. The options snapshot checks each type’s own annotation, generated registration method, script name and required bases. Engine construction checks the generated metadata. Package types, value receivers and engine infrastructure have separate registration rules.
- Plain instance exports must be public. Plain classes use fixed method and static bindings. Plain setters apply exact field checks. Keep replaceable methods and `ScriptObject` adapters on `ScriptObject` hosts.
- `AURORAEXP004` warns about redundant `IDynamicExtensible` on a `ScriptObject` host. A package cannot opt in.
- Concrete NativeTypes can implement `INativeTypedDocument`. A TDoc factory is independent of the script-visible constructor.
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

## Verify host behavior

Check a workspace entry with `aurora_check_file` or the full resolver set with `aurora_build_workspace`. For host-dependent behavior, exercise the real registration, resolver and domain configuration. Compare return values, exceptions and state changes against the [task criteria](ai-programming-guide.md).

## XML documents

Use [XML, XmlDocument and XmlElement](xml.md) for document navigation, edits and output. Configure `RuntimeOptions.XmlLimits` through `EngineOptions.WithRuntime` before creating the engine. File and network access stay with the caller. The XML parser accepts text and rejects DTDs.
