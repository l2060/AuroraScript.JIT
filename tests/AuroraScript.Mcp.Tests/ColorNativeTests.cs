using AuroraScript.Core;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using Examples;
using System.Reflection;

namespace AuroraScript.Mcp.Tests;

[NativeType("Palette")]
public sealed partial class Palette : ScriptObject
{
    [Export("DEFAULT")] public static readonly ColorSupport Default = ColorSupport.Red;
    [Export("color")] public ColorSupport Color;
    [Export("offset")] public sbyte Offset;
    [Export("index")] public ushort Index;
    [Export("delta")] public short Delta;

    [Export]
    public Palette(ColorSupport color) : base(NativePrototype) => Color = color;

    [Export("packed")] public static uint Packed(uint value = uint.MaxValue) => value;
    [Export("current", IsGetter = true)] public ColorSupport Current() => Color;
    [Export("current", IsSetter = true)] public void SetCurrent(ColorSupport value) => Color = value;
    [Export("replace")] public ColorSupport Replace(ColorSupport color)
    {
        var previous = Color;
        Color = color;
        return previous;
    }
}

public sealed class ColorNativeTests
{
    private static ColorSupport AsColor(ScriptDatum datum)
    {
        Assert.Equal(ValueKind.NativeObject, datum.Kind);
        Assert.True(datum.TryGetNative<ColorSupport>(out var color));
        return color;
    }

    [Fact]
    public async Task ConsoleFormatsColorsInDirectAndDynamicCallsAndPreservesObjectJson()
    {
        using var output = new StringWriter();
        var memory = ScriptSources.Memory("mem://color-console/");
        memory.Add("main.as", """
            @module(TEST);
            export func run() {
                console.log("RED=", Color.RED);
                console.log(Color.RED);
                var log = console.log;
                log(Color.RED);
                log("color", new Color(0, 1, 171, 15));
                console.log("object", { x: 1 });
            }
            """);
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.WithNativeTypes(typeof(ColorSupport));
            c.SourceResolver = memory;
        }).WithRuntime(r => r.ConsoleStdOut = output));
        await engine.BuildAsync("main.as");
        using var domain = engine.CreateDomain();
        domain.Execute("TEST", "run");
        var lines = output.ToString().ReplaceLineEndings("\n").TrimEnd().Split('\n');
        Assert.Equal(new[] { "RED=, #FF0000FF", "#FF0000FF", "#FF0000FF", "color, #0001AB0F" }, lines[..4]);
        Assert.Equal("object, {\"x\":1}", lines[4]);
    }

    [Fact]
    public async Task VectorContextPreservesDynamicColorAndReadonlyMembersInTDoc()
    {
        var sources = ScriptSources.Memory("mem://vector-state/").Add("main.as", """
            @module(TEST);
            context point as Vec2;
            export func save() {
                point.tint = Color.RED;
                return TDoc.stringify(point);
            }
            export func change() { point.label = "changed"; }
            export func inspect() { return point.label + point.tint.toHex(); }
            export func distance() { var p = tdoc Vec2 [3, 4]; return p.length(); }
            """);
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.AddNativeType<Vec2>().AddNativeType<ColorSupport>();
            c.SourceResolver = sources;
        }));
        await engine.BuildAsync("main.as");
        var original = TypedDocumentSerializer.Deserialize(engine, """Vec2 { x 3, y 4, readonly label "offset" }""");
        Assert.True(original.TryGetNative<Vec2>(out var point));
        using var domain = engine.CreateDomain(userState: point);
        Assert.Equal(5, domain.Execute("TEST", "distance").Number);
        var saved = domain.Execute("TEST", "save").ToString();
        Assert.Contains("Color tint 0xFF0000FF", saved);
        Assert.True(TypedDocumentSerializer.Deserialize(engine, saved).TryGetNative<Vec2>(out var restored));
        Assert.NotSame(point, restored);
        Assert.Equal(5, restored.LengthCore());
        Assert.Equal("offset#FF0000FF", domain.Execute("TEST", "inspect", userState: restored).ToString());
        Assert.Throws<AuroraRuntimeException>(() => domain.Execute("TEST", "change", userState: restored));
        Assert.Throws<TypedDocumentException>(() => TypedDocumentSerializer.Deserialize(engine, "Vec2 { readonly x 1 }"));
    }

    [Fact]
    public async Task NativeReferencesKeepTheirTypeAndIdentityAcrossBoundaries()
    {
        var options = EngineOptions.Default.WithCompiler(c => c.WithNativeTypes(typeof(Palette), typeof(ColorSupport)));
        var memory = ScriptSources.Memory("mem://palette/");
        var source = options.Compiler.GenerateNativeDeclarations();
        Assert.Contains("static const Color DEFAULT;", source);
        Assert.Contains("var Color color;", source);
        Assert.Contains("var Color current;", source);
        Assert.Contains("func replace(Color color) Color;", source);
        memory.Add("native.global.as", source);
        memory.Add("main.as", """
            @module(TEST);
            export func run() {
                const Palette p = new Palette(Palette.DEFAULT);
                p.offset = -128;
                p.index = 65535;
                p.delta = -32768;
                p.color = Color.WHITE;
                p.current = Color.GREEN;
                return p.replace(Color.RED);
            }
            export func packed() { return Palette.packed(); }
            export func nativeRead(Palette p) uint32 { return p.color.toRgba(); }
            export func field(p, value) { p.color = value; return p.color; }
            export func property(p, value) { p.current = value; return p.current; }
            export func method(p, value) { p.replace(value); return p.color; }
            """);
        var engine = new AuroraEngine(options.WithCompiler(c => c.SourceResolver = memory));
        await engine.BuildAsync("main.as");
        var domain = engine.CreateDomain();
        ScriptDatum Call(string name, params ScriptDatum[] args) => domain.Execute("TEST", name, ScriptObject.Null, args);
        Assert.Same(ColorSupport.Green, AsColor(Call("run")));
        Assert.Equal(uint.MaxValue, Call("packed").Number);
        var p = ScriptDatum.FromObject(new Palette(ColorSupport.White));
        Assert.Equal(uint.MaxValue, Call("nativeRead", p).Number);
        foreach (var name in new[] { "field", "property", "method" })
        {
            Assert.Equal(ValueKind.Null, Call(name, p, ScriptDatum.Null).Kind);
            Assert.Same(ColorSupport.Red, AsColor(Call(name, p, engine.ToNativeDatum(ColorSupport.Red))));
            Assert.Throws<AuroraRuntimeException>(() => Call(name, p, p));
            Assert.Equal(ColorSupport.RedRgba, Call("nativeRead", p).Number);
        }
    }

    [Theory]
    [InlineData(0u, "Color 0x00000000")]
    [InlineData(0x0102CAFEu, "Color 0x0102CAFE")]
    [InlineData(uint.MaxValue, "Color 0xFFFFFFFF")]
    public void ColorIsAnEightDigitHexScalar(uint packed, string expected)
    {
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c => c.WithNativeTypes(typeof(ColorSupport))));
        var value = engine.ToNativeDatum(ColorSupport.FromRgba(packed));
        var text = TypedDocumentSerializer.Serialize(engine, value, new TypedDocumentOptions { Indented = false });
        Assert.Equal(expected, text);
        var restored = TypedDocumentSerializer.Deserialize(engine, text);
        var color = AsColor(restored);
        Assert.Equal(packed, color.ToRgba());
        if (packed == 0x0102CAFEu)
            Assert.Equal((1, 2, 202, 254), ((int)color.R, (int)color.G, (int)color.B, (int)color.A));
    }

    [Theory]
    [InlineData("Color -1")]
    [InlineData("Color 0x100000000")]
    [InlineData("Color 0.5")]
    [InlineData("Color [1,2,3]")]
    [InlineData("Color {r 1}")]
    public void InvalidColorsAreRejected(string text)
    {
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c => c.WithNativeTypes(typeof(ColorSupport))));
        Assert.Throws<TypedDocumentException>(() => TypedDocumentSerializer.Deserialize(engine, text));
    }

    [Fact]
    public async Task GeneratedColorContractMatchesDirectAndDynamicCalls()
    {
        var options = EngineOptions.Default.WithCompiler(c => c.WithNativeTypes(typeof(ColorSupport)));
        var memory = ScriptSources.Memory("mem://colors/");
        var declarations = options.Compiler.GenerateNativeDeclarations();
        Assert.Contains("constructor(uint8 r, uint8 g, uint8 b, uint8 a = 255);", declarations);
        Assert.Contains("var uint8 r;", declarations);
        Assert.Contains("func toRgba() uint32;", declarations);
        memory.Add("native.global.as", declarations);
        memory.Add("main.as", """
            @module(TEST);
            export native func pack(uint8 red) uint32 {
                const Color color = new Color(red, 2, 3);
                color.b = red;
                return color.toRgba();
            }
            export func literal() { var Color c = tdoc Color 0xFFFFFFFF; return c.toRgba(); }
            export func red() Color { return Color.RED; }
            export func frozen() { Color.RED.r = 1; }
            export func channels() { return JSON.stringify(Color.RED); }
            export func color() {
                var Color c = Color.RED.clone();
                c.g = 128;
                return c;
            }
            export func dynamic(c, n) { c.g = n; return c.toRgba(); }
            export func rgb(Color c) { return c.toHex(false); }
            export func hex(c, alpha) { return c.toHex(alpha); }
            export func parse(text) { return Color.fromHex(text).toHex(); }
            export func make(value) { return new Color(1, 2, 3, value); }
            var int32 hits = 0;
            native func next() int32 { return ++hits; }
            export func ordered(int32 n) { return new Color(n, next(), next()); }
            export func count() { return hits; }
            export func change(Color c, int32 delta) { c.r += delta; return c.r; }
            export func write(Color c, int32 n) { c.g = n; }
            export func bump(Color c) { c.r++; }
            export func mix() {
                return Color.WHITE.lerp(Color.BLACK, 0.5).withAlpha(16).clone().toRgba();
            }
            export func unpack(uint32 x) uint32 { return Color.fromRgba(x).toRgba(); }
            """);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "color.dll");
            var engine = new AuroraEngine(options.WithCompiler(c =>
            {
                c.Mode = CompilationMode.Persistence;
                c.SourceResolver = memory;
            }).WithOptimization(o => o.Level = OptimizeOptions.Release).WithOutput(o => o.AssemblyFile = path));
            await engine.BuildAsync("main.as");
            var domain = engine.CreateDomain();
            ScriptDatum Call(string name, params ScriptDatum[] args) => domain.Execute("TEST", name, ScriptObject.Null, args);
            Assert.Equal(0xFE02FEFFu, Call("pack", ScriptDatum.FromNumber(254)).Number);
            Assert.Equal(uint.MaxValue, Call("literal").Number);
            var red = Call("red");
            Assert.Same(ColorSupport.Red, AsColor(red));
            Assert.Equal("""{"a":255,"b":0,"g":0,"r":255}""", Call("channels").ToString());
            Assert.Throws<AuroraRuntimeException>(() => Call("frozen"));
            Assert.Throws<AuroraRuntimeException>(() => Call("dynamic", red, ScriptDatum.FromNumber(1)));
            Assert.Equal(ColorSupport.RedRgba, ColorSupport.Red.ToRgba());
            var c = Call("color");
            var color = AsColor(c);
            Assert.Equal(0xFF8000FFu, color.ToRgba());
            Assert.Equal(0xFF4000FFu, Call("dynamic", c, ScriptDatum.FromNumber(64)).Number);
            Assert.Equal(0x80808010u, Call("mix").Number);
            foreach (var value in new uint[] { 0, 1, 0x80ABCDEF, uint.MaxValue })
                Assert.Equal(value, Call("unpack", ScriptDatum.FromNumber(value)).Number);
            var sample = engine.ToNativeDatum(new ColorSupport(0, 1, 171, 15));
            Assert.Equal("#0001AB", Call("rgb", sample).ToString());
            Assert.Equal("#0001AB", Call("hex", sample, ScriptDatum.FromBoolean(false)).ToString());
            Assert.Equal("#0001AB0F", Call("hex", sample, ScriptDatum.FromBoolean(true)).ToString());
            Assert.Equal("#ABCDEFFF", Call("parse", ScriptDatum.FromString("#abcdef")).ToString());
            Assert.Equal("#01020304", Call("parse", ScriptDatum.FromString("#01020304")).ToString());
            Assert.Throws<AuroraRuntimeException>(() => Call("parse", ScriptDatum.FromString("#invalid")));
            var invalid = ScriptDatum.FromNumber(256);
            Assert.Throws<AuroraRuntimeException>(() => Call("ordered", invalid));
            Assert.Equal(2, Call("count").Number);
            Assert.Throws<AuroraRuntimeException>(() => Call("make", invalid));
            Assert.Throws<AuroraRuntimeException>(() => Call("change", c, ScriptDatum.FromNumber(1)));
            Assert.Equal(128, Call("change", c, ScriptDatum.FromNumber(-127)).Number);
            Assert.Equal(255, Call("change", c, ScriptDatum.FromNumber(127)).Number);
            Assert.Throws<AuroraRuntimeException>(() => Call("write", c, invalid));
            Assert.Throws<AuroraRuntimeException>(() => Call("dynamic", c, invalid));
            Assert.Throws<AuroraRuntimeException>(() => Call("bump", c));
            Assert.Equal(0xFF4000FFu, color.ToRgba());

            var methods = Assembly.Load(await File.ReadAllBytesAsync(path)).GetTypes().SelectMany(t => t.GetMethods());
            var pack = methods.Single(m => m.Name == "pack$native");
            Assert.Equal(typeof(byte), pack.GetParameters()[1].ParameterType);
            Assert.Equal(typeof(uint), pack.ReturnType);
            var calls = IlReader.GetCalls(pack);
            Assert.Contains(calls, m => m.DeclaringType == typeof(ColorSupport) && m.Name == nameof(ColorSupport.ToRgba));
            Assert.DoesNotContain(calls, m => m.DeclaringType == typeof(NarrowInteger<byte>));
        }
        finally
        {
            root.Delete(true);
        }
    }
}
