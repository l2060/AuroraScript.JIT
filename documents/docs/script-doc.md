# Document a C# NativeType with ScriptDoc

Use this guide when implementing a host API for AuroraScript. Put the script name on `[NativeType]`, mark each visible member with `[Export]` and describe the script contract with `[ScriptDoc]`. The host selects the available types through `WithNativeTypes`.

## Write the host type

Reference AuroraScript and enable its hosting source generator in the host project. Keep script names stable and document observable behavior, units, side effects and failure cases where relevant. Write one description for each overload. Use the language of the project.

```csharp
using AuroraScript;
using AuroraScript.Hosting;
using AuroraScript.Runtime.Types;
using System.IO;

namespace Game;

[NativeType("Stats")]
[ScriptDoc("Numeric summaries for game statistics.")]
public sealed partial class StatsSupport : ScriptObject
{
    [Export("LABEL")]
    public const string Label = "Score";

    [Export("PI")]
    [ScriptDoc("Ratio of a circle's circumference to its diameter.")]
    public static readonly double Pi = System.Math.PI;

    [Export("mean", MatchFailure.ReturnNaN)]
    [ScriptDoc("Returns the arithmetic mean of two numbers.")]
    [return: ScriptDoc("The midpoint of the two values.")]
    public static double MeanCore(
        [ScriptDoc("First value.")] double a,
        [ScriptDoc("Second value.")] double b) => (a + b) / 2D;
}

public static class ScriptHost
{
    public static EngineOptions Configure(string scriptRoot)
    {
        var options = EngineOptions.Default.WithCompiler(c =>
            c.WithNativeTypes(typeof(StatsSupport)));
        Directory.CreateDirectory(scriptRoot);
        File.WriteAllText(Path.Combine(scriptRoot, "native.global.as"),
            options.Compiler.GenerateNativeDeclarations());
        return options;
    }
}
```

Use `ScriptHost.Configure` during development or API export. Use the same options for `new AuroraEngine(options)` and configure the source resolver for the script directory. Generate declarations when the host API changes, outside the script execution loop.

## Check what script authors see

The host writes the following `native.global.as`. VS and MCP read the adjacent `///` comments. In hand-written declarations, place a `//` comment directly above a declaration or after its terminator on the same line. Separate unrelated notes with a blank line. Use `/// @param` and `/// @returns` for structured help. A parameter tag uses the name in the script signature.

```as
@global();

/// Numeric summaries for game statistics.
declare type Stats {
    static const String LABEL = "Score";
    /// Ratio of a circle's circumference to its diameter.
    static const Number PI = 3.141592653589793;
    /// Returns the arithmetic mean of two numbers.
    /// @param a First value.
    /// @param b Second value.
    /// @returns The midpoint of the two values.
    static func mean(Number a, Number b) Number;
}
```

Call the exported name directly from a module. Running `run` on the registered host returns `3`.

```as
@module(TEST);
export func run() Number {
    return Stats.mean(2, 4);
}
```

## Expose an instance

For a constructible type, export one public constructor. A class with ordinary instance methods initializes the generated prototype in its constructor. Add the following type to the same namespace and register it with `c.WithNativeTypes(typeof(StatsSupport), typeof(Counter))`.

```csharp
[NativeType("Counter")]
[ScriptDoc("Counts completed tasks.")]
public sealed partial class Counter : ScriptObject
{
    [Export("count")]
    [ScriptDoc("Number of completed tasks.")]
    public int Count;

    [Export]
    [ScriptDoc("Creates a counter with an initial count.")]
    public Counter([ScriptDoc("Tasks already completed.")] int initial)
        : base(NativePrototype) => Count = initial;

    [Export("increment")]
    [ScriptDoc("Adds one completed task.")]
    [return: ScriptDoc("The updated count.")]
    public int Increment() => ++Count;
}
```

Use `const Counter tasks = new Counter(0);` and call `tasks.increment()`. Document only script-visible parameters. Context and implicit receiver parameters stay inside the host. Use `[return: ScriptDoc(...)]` for a method result. Use plain text, including line breaks where needed. The generator supplies the comment prefixes and tags.

## Verify the exported API

Keep hand-written globals in `global.as` and generated types in `native.global.as`. Each name belongs to one file.

| Question | Evidence |
|---|---|
| What do script authors see? | `aurora_get_native_type` with `{"rootDirectory":"D:/game/scripts","name":"Stats"}` returns `description`, `members[].signature`, parameter descriptions and `returns` for the exported overloads |
| Do signatures match the host? | Pass `sourcePath` and fresh `GenerateNativeDeclarations()` output as `expected` to `aurora_validate_native_declarations`. Expect `valid=true`, `compared=true` and no differences |
| Can callers use the API? | `aurora_build_workspace` checks cross-file resolution. On the registered host, `Stats.mean(2, 4)` returns `3` and a new `Counter(0)` returns `1` on the first `increment()` |

See [API lookup](api-reference.md) and [host integration](host-integration.md) for overload selection, registration and execution.
