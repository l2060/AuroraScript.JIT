using AuroraScript.Core;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Host;
using AuroraScript.Tests.Infrastructure;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

// The unmarked overload intentionally precedes the export in metadata.
[NativeType("BindingBox")]
public sealed partial class BindingBox : ScriptObject
{
    public BindingBox(IndexedBox other) : base(NativePrototype) => Value = 2;
    [Export] public BindingBox(Vec2 point) : base(NativePrototype) => Value = 1;
    [Export("value")] public int Value;
    [Export("forPoint")] public int Select(Vec2 point) => 11;
    [Export("forIndex")] public int Select(IndexedBox other) => 22;
}

public sealed class NativeExportBindingTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ReferenceOverloadsRespectExportAndScriptName(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource("main.as", """
            @module(TEST);
            export func good() {
                var b = new BindingBox(new Vec2(1, 2));
                return [b.value, b.forPoint(new Vec2(1, 2)), b.forIndex(new IndexedBox())];
            }
            export func badConstructor() { return new BindingBox(new IndexedBox()).value; }
            export func badMethod(BindingBox b) { return b.forIndex(new Vec2(1, 2)); }
            export func weak(b, a) { return b.forIndex(a); }
            """);
        var options = EngineOptions.Default.WithCompiler(c =>
        {
            c.Mode = mode;
            c.SourceResolver = ScriptSources.FileSystem(workspace.Root);
            c.WithNativeTypes(typeof(BindingBox), typeof(Vec2), typeof(IndexedBox));
        }).WithOutput(o => o.AssemblyFile = Path.Combine(workspace.Root, "binding.dll"));
        var declarations = options.Compiler.GenerateNativeDeclarations();
        Assert.Contains("constructor(Vec2 point)", declarations);
        Assert.Contains("func forIndex(IndexedBox other)", declarations);
        var engine = new AuroraEngine(options);
        await engine.BuildAsync("main.as");
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(new object[] { 1, 11, 22 }, domain.Execute("TEST", "good"));
        var point = new Vec2(1, 2);
        var box = new BindingBox(point);
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "badConstructor"));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "badMethod", ScriptDatum.FromObject(box)));
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "weak", ScriptDatum.FromObject(box), ScriptDatum.FromObject(point)));
    }
}
