using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Host;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class NativeObjectDirectCallTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
    public async Task ProvenNativeObjectsKeepDynamicSemantics(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(
            """
            @module(TEST);
            export func construct() Number {
                var vec = new Vec2(6, 8);
                return vec.length();
            }
            export func writeField() Number {
                var vec = new Vec2(1, 2);
                vec.x = 10;
                return vec.x + vec.y;
            }
            export func chain() Number {
                var vec = new Vec2(1, 2);
                return vec.add(new Vec2(3, 4)).y;
            }
            export func loop(Number count) Number {
                var vec = new Vec2(1, 2);
                var total = 0;
                for (var i = 0; i < count; i++) {
                    vec.x = i;
                    total = total + vec.x;
                }
                return total;
            }
            export func branch(Boolean flag) Number {
                var vec = new Vec2(1, 2);
                if (flag) {
                    vec = new Vec2(5, 6);
                }
                return vec.x;
            }
            export func reassignedToDynamic(other) Number {
                var vec = new Vec2(1, 2);
                vec = other;
                return vec.x;
            }
            export func mutate() Number {
                var vec = new Vec2(1000, 2000);
                var previous = vec.x++;
                var current = ++vec.x;
                vec.x += 65;
                vec.x -= 3;
                return previous + current + vec.x;
            }
            export func captured() Number {
                var vec = new Vec2(1, 2);
                var read = () => vec.x;
                vec.x += 2;
                return read();
            }
            export func accessor() Number {
                var vec = new Vec2(1, 2);
                var assigned = vec.value = 9;
                return assigned + vec.value;
            }
            """,
            mode,
            nativeTypes: true);

        ScriptAssert.Equal(10, TestWorkspace.Execute(domain, "construct"));
        ScriptAssert.Equal(12, TestWorkspace.Execute(domain, "writeField"));
        ScriptAssert.Equal(6, TestWorkspace.Execute(domain, "chain"));
        ScriptAssert.Equal(
            10,
            TestWorkspace.Execute(
                domain,
                "loop",
                arguments: [ScriptDatum.FromNumber(5)]));
        ScriptAssert.Equal(
            5,
            TestWorkspace.Execute(
                domain,
                "branch",
                arguments: [ScriptDatum.True]));
        ScriptAssert.Equal(
            1,
            TestWorkspace.Execute(
                domain,
                "branch",
                arguments: [ScriptDatum.False]));
        ScriptAssert.Equal(
            7,
            TestWorkspace.Execute(
                domain,
                "reassignedToDynamic",
                arguments: [ScriptDatum.FromObject(new Vec2(7, 8))]));
        ScriptAssert.Equal(3066, TestWorkspace.Execute(domain, "mutate"));
        ScriptAssert.Equal(3, TestWorkspace.Execute(domain, "captured"));
        ScriptAssert.Equal(18, TestWorkspace.Execute(domain, "accessor"));
    }

    [Fact]
    public async Task UnprovenReceiverStaysOnTheDynamicProtocol()
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync(
            """
            @module(TEST);
            export func readX(vec) Number {
                return vec.x;
            }
            export func shadowed() Number {
                var Vec2 = 1;
                return Vec2;
            }
            """,
            nativeTypes: true);

        ScriptAssert.Equal(
            3,
            TestWorkspace.Execute(
                domain,
                "readX",
                arguments: [ScriptDatum.FromObject(new Vec2(3, 4))]));
        ScriptAssert.Equal(1, TestWorkspace.Execute(domain, "shadowed"));
    }

    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
    public async Task AmbientDeclareTypeDoesNotBlockNativeDirectCalls(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource(
            "global.as",
            """
            @global();
            declare type Vec2 {
                constructor(Number x, Number y);
                Number x;
                Number y;
                func length() Number;
                static const Number DIMENSIONS;
                static func from(Number x, Number y) Vec2;
                static func length(Number x, Number y) Number;
            }
            """);
        workspace.WriteSource(
            "main.as",
            """
            @module(TEST);
            export func run() Number {
                var constructed = new Vec2(6, 8);
                var factory = Vec2.from(3, 4);
                return constructed.length() + factory.x + Vec2.DIMENSIONS + Vec2.length(6, 8);
            }
            """);
        var assemblyPath = mode == CompilationMode.Persistence
            ? Path.Combine(workspace.Root, "ambient-output.dll")
            : null;
        var engine = workspace.CreateEngine(mode, assemblyOut: assemblyPath, nativeTypes: true);
        await engine.BuildAsync(["main.as"]);
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(10D + 3D + 2D + 10D, TestWorkspace.Execute(domain, "run"));
    }

#if NET9_0_OR_GREATER
    [Fact]
    public async Task NativeObjectStaticsBindFromHostExportMetadata()
    {
        using var workspace = new TestWorkspace();
        var declarations = EngineOptions.Default.WithCompiler(c => c.WithNativeTypes(typeof(Vec2)))
            .Compiler.GenerateNativeDeclarations();
        Assert.Contains("static const float64 DIMENSIONS = 2;", declarations);
        workspace.WriteSource("native.global.as", declarations);
        workspace.WriteSource(
            "main.as",
            """
            @module(TEST);
            export func direct() Number {
                return Vec2.length(6, 8) + Vec2.DIMENSIONS;
            }
            export func factory() Number {
                var vec = Vec2.from(3, 4);
                return vec.factoryValue() + vec.x;
            }
            """);
        var assemblyPath = Path.Combine(workspace.Root, "static-output.dll");
        var engine = workspace.CreateEngine(
            CompilationMode.Persistence,
            assemblyOut: assemblyPath,
            nativeTypes: true);
        await engine.BuildAsync(["main.as"]);
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(12D, TestWorkspace.Execute(domain, "direct"));
        ScriptAssert.Equal(10D, TestWorkspace.Execute(domain, "factory"));

        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        var reader = peReader.GetMetadataReader();
        var direct = FindMethod(reader, "direct$typed");
        var factory = FindMethod(reader, "factory$typed");
        var il = peReader.GetMethodBody(
            reader.GetMethodDefinition(direct).RelativeVirtualAddress).GetILBytes();
        var factoryIl = peReader.GetMethodBody(
            reader.GetMethodDefinition(factory).RelativeVirtualAddress).GetILBytes();

        Assert.Contains(
            FindVec2MemberTokens(reader, nameof(Vec2.StaticLengthCore)),
            token => ContainsInstruction(il, 0x28, token));
        Assert.Contains(
            FindVec2MemberTokens(reader, nameof(Vec2.Dimensions)),
            token => ContainsInstruction(il, 0x7E, token));
        Assert.Contains(
            FindVec2MemberTokens(reader, nameof(Vec2.FromCore)),
            token => ContainsInstruction(factoryIl, 0x28, token));
        Assert.Contains(
            FindVec2MemberTokens(reader, nameof(Vec2.FactoryValueCore)),
            token => ContainsInstruction(factoryIl, 0x6F, token));
        Assert.Contains(
            FindVec2MemberTokens(reader, nameof(Vec2.X)),
            token => ContainsInstruction(factoryIl, 0x7B, token));
        AssertNoCallsTo(reader, factoryIl, "ScriptDatum", "FromObject");
        AssertNoCallsTo(reader, factoryIl, "ScriptDatum", "ToObject");
    }

    [Fact]
    public async Task NativeObjectStaticsStayDynamicWithoutHostExportMetadata()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource(
            "main.as",
            """
            @module(TEST);
            export func dynamic() Number {
                return Vec2.length(6, 8) + Vec2.DIMENSIONS;
            }
            """);
        var assemblyPath = Path.Combine(workspace.Root, "dynamic-static-output.dll");
        var engine = workspace.CreateEngine(
            CompilationMode.Persistence,
            assemblyOut: assemblyPath);
        await engine.BuildAsync(["main.as"]);
        using var domain = engine.CreateDomain(global => Vec2.Register(global));
        ScriptAssert.Equal(12D, TestWorkspace.Execute(domain, "dynamic"));

        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        var reader = peReader.GetMetadataReader();

        Assert.Empty(FindMemberTokens(reader, "Vec2", nameof(Vec2.StaticLengthCore)));
        Assert.Empty(FindMemberTokens(reader, "Vec2", nameof(Vec2.Dimensions)));
    }

    [Fact]
    public async Task ProvenNativeObjectsBindDirectlyToClrMembers()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource(
            "global.as",
            """
            @global();
            declare type Vec2 {
                constructor(Number x, Number y);
                Number x;
                Number y;
                Number value;
                func length() Number;
            }
            """);
        workspace.WriteSource(
            "main.as",
            """
            @module(TEST);
            export func direct() Number {
                var vec = new Vec2(6, 8);
                var original = vec.x++;
                vec.x += 2;
                vec.x = 3;
                vec.value = 11;
                return original + vec.length() + vec.y + vec.value;
            }
            export func dynamicReceiver(vec) Number {
                return vec.length();
            }
            """);
        var assemblyPath = Path.Combine(workspace.Root, "test-output.dll");
        var engine = workspace.CreateEngine(
            CompilationMode.Persistence,
            assemblyOut: assemblyPath,
            nativeTypes: true);
        await engine.BuildAsync(["main.as"]);
        using var domain = engine.CreateDomain();
        // length() runs after the field write, so it measures (3, 8).
        ScriptAssert.Equal(6D + Math.Sqrt(73D) + 8D + 11D, TestWorkspace.Execute(domain, "direct"));

        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        var reader = peReader.GetMetadataReader();
        var direct = FindMethod(reader, "direct$typed");
        var dynamicReceiver = FindMethod(reader, "dynamicReceiver$typed");
        var directIl = peReader.GetMethodBody(
            reader.GetMethodDefinition(direct).RelativeVirtualAddress).GetILBytes();
        var dynamicIl = peReader.GetMethodBody(
            reader.GetMethodDefinition(dynamicReceiver).RelativeVirtualAddress).GetILBytes();

        Assert.Contains(
            FindVec2MemberTokens(reader, ".ctor"),
            token => ContainsInstruction(directIl, 0x73, token));
        Assert.Contains(
            FindVec2MemberTokens(reader, "LengthCore"),
            token => ContainsInstruction(directIl, 0x6F, token));
        Assert.Contains(
            FindVec2MemberTokens(reader, "Y"),
            token => ContainsInstruction(directIl, 0x7B, token));
        Assert.Contains(
            FindVec2MemberTokens(reader, "X"),
            token => ContainsInstruction(directIl, 0x7D, token));
        Assert.Contains(
            FindVec2MemberTokens(reader, nameof(Vec2.SetValueCore)),
            token => ContainsInstruction(directIl, 0x6F, token));
        Assert.Contains(
            FindVec2MemberTokens(reader, nameof(Vec2.GetValueCore)),
            token => ContainsInstruction(directIl, 0x6F, token));
        AssertNoCallsTo(reader, directIl, "ScriptDatum", "FromObject");
        AssertNoCallsTo(reader, directIl, "ScriptDatum", "ToObject");
        AssertNoCallsTo(reader, directIl, "TypedRuntimeOps", "ChangeByOne");

        // A receiver the compiler cannot prove keeps using the dynamic protocol.
        Assert.DoesNotContain(
            FindVec2MemberTokens(reader, "LengthCore"),
            token => ContainsInstruction(dynamicIl, 0x6F, token));
    }

    [Fact]
    public async Task PathFactoriesAndCommonVariadicShapesBindDirectly()
    {
        using var workspace = new TestWorkspace();
        workspace.WriteSource(
            "main.as",
            """
            @module(TEST);
            export native func direct() String {
                var first = Path.of('media', 'input.mp4');
                var path = Path.of('a', 'b', 'c');
                path.append('data');
                path.append('two', 'segments');
                path.append('three', 'more', 'segments');
                return path.toString();
            }
            export native func misspelled() void {
                var path = Path.of('a');
                path.appent('b');
            }
            export native func variadicFactory() String {
                return Path.of('a', 'b', 'c', 'd').toString();
            }
            export native func variadicAppend() String {
                var path = Path.of('a');
                path.append('b', 'c', 'd', 'e');
                return path.toString();
            }
            """);
        var assemblyPath = Path.Combine(workspace.Root, "path-output.dll");
        var engine = workspace.CreateEngine(
            CompilationMode.Persistence,
            assemblyOut: assemblyPath);
        await engine.BuildAsync(["main.as"]);
        using var domain = engine.CreateDomain();
        ScriptAssert.Equal(
            "a/b/c/data/two/segments/three/more/segments",
            TestWorkspace.Execute(domain, "direct"));
        ScriptAssert.Equal("a/b/c/d", TestWorkspace.Execute(domain, "variadicFactory"));
        ScriptAssert.Equal("a/b/c/d/e", TestWorkspace.Execute(domain, "variadicAppend"));

        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        var reader = peReader.GetMetadataReader();
        var direct = FindMethod(reader, "direct$native");
        var misspelled = FindMethod(reader, "misspelled$native");
        var variadicFactory = FindMethod(reader, "variadicFactory$native");
        var variadicAppend = FindMethod(reader, "variadicAppend$native");
        var directIl = peReader.GetMethodBody(
            reader.GetMethodDefinition(direct).RelativeVirtualAddress).GetILBytes();
        var misspelledIl = peReader.GetMethodBody(
            reader.GetMethodDefinition(misspelled).RelativeVirtualAddress).GetILBytes();
        var variadicFactoryIl = peReader.GetMethodBody(
            reader.GetMethodDefinition(variadicFactory).RelativeVirtualAddress).GetILBytes();
        var variadicAppendIl = peReader.GetMethodBody(
            reader.GetMethodDefinition(variadicAppend).RelativeVirtualAddress).GetILBytes();

        Assert.Contains(
            FindMemberTokens(reader, nameof(ScriptPathValue), nameof(ScriptPathValue.OfCore)),
            token => ContainsInstruction(directIl, 0x28, token));
        Assert.Contains(
            FindMemberTokens(reader, nameof(ScriptPathValue), nameof(ScriptPathValue.AppendCore)),
            token => ContainsInstruction(directIl, 0x6F, token));
        Assert.Contains(
            FindMemberTokens(reader, nameof(ScriptPathValue), nameof(ScriptPathValue.ToStringCore)),
            token => ContainsInstruction(directIl, 0x6F, token));
        AssertNoCallsTo(reader, directIl, nameof(CallOps), nameof(CallOps.InvokeProperty1));
        AssertNoCallsTo(reader, directIl, nameof(CallOps), nameof(CallOps.InvokeProperty2));
        AssertNoCallsTo(reader, directIl, nameof(CallOps), nameof(CallOps.InvokeProperty3));
        Assert.Contains(
            FindMemberTokens(reader, nameof(CallOps), nameof(CallOps.InvokeProperty1)),
            token => ContainsInstruction(misspelledIl, 0x28, token));
        Assert.Contains(
            FindMemberTokens(reader, nameof(CallOps), nameof(CallOps.InvokeProperty4)),
            token => ContainsInstruction(variadicFactoryIl, 0x28, token));
        Assert.Contains(
            FindMemberTokens(reader, nameof(CallOps), nameof(CallOps.InvokeProperty4)),
            token => ContainsInstruction(variadicAppendIl, 0x28, token));
        Assert.DoesNotContain(
            FindMemberTokens(reader, nameof(ScriptPathValue), nameof(ScriptPathValue.OfCore)),
            token => ContainsInstruction(variadicFactoryIl, 0x28, token));
    }

    [Fact]
    public async Task PlainAndExtensibleReferencesUseTheTypedClrSurface()
    {
        using var workspace = new TestWorkspace();
        var assemblyPath = Path.Combine(workspace.Root, "native-direct.dll");
        workspace.WriteSource("main.as", """
            @module(TEST);
            context player as Actor;
            export native func contextHit() int32 {
                var int32 damage = player.hp - 70;
                return player.hit(damage);
            }
            type Record { PlainVec2 p; }
            export native func inferredX(float64 x) float64 {
                var d = tdoc Object { p new PlainVec2(x, 4) };
                return d.p.x;
            }
            export native func declaredX(float64 x) float64 {
                var d = tdoc Record { p [x, 4] };
                return d.p.x;
            }
            export native func documentX(float64 x) float64 {
                var p = tdoc PlainVec2 [x, 4];
                return p.x;
            }
            export native func point(float64 x) float64 {
                var PlainVec2 v = new PlainVec2(x, 2);
                v.x += 3;
                return v.scale(2).sum;
            }
            export native func strike(Actor a) int32 {
                a.hp = a.hp - 2;
                return a.hit(24);
            }
            """);
        var engine = new AuroraEngine(EngineOptions.Default.WithCompiler(c =>
        {
            c.Mode = CompilationMode.Persistence;
            c.SourceResolver = Core.ScriptSources.FileSystem(workspace.Root);
            c.AddNativeType<PlainVec2>().AddNativeType<Actor>().AddNativeType<Boss>();
        }).WithOutput(o => o.AssemblyFile = assemblyPath));
        await engine.BuildAsync("main.as");
        using var domain = engine.CreateDomain(userState: new Boss());
        ScriptAssert.Equal(85, domain.Execute("TEST", "contextHit"));
        ScriptAssert.Equal(7, domain.Execute("TEST", "documentX", ScriptDatum.FromNumber(7)));
        ScriptAssert.Equal(14, domain.Execute("TEST", "point", ScriptDatum.FromNumber(3)));
        ScriptAssert.Equal(86, domain.Execute("TEST", "strike", engine.ToNativeDatum(new Boss())));

        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        var reader = peReader.GetMetadataReader();
        var point = Body("point$native");
        var strike = Body("strike$native");
        Require(point, 0x73, nameof(PlainVec2), ".ctor");
        Require(point, 0x7B, nameof(PlainVec2), nameof(PlainVec2.X));
        Require(point, 0x7D, nameof(PlainVec2), nameof(PlainVec2.X));
        Require(point, 0x6F, nameof(PlainVec2), nameof(PlainVec2.Scale));
        Require(point, 0x6F, nameof(PlainVec2), nameof(PlainVec2.Sum));
        Require(strike, 0x7B, nameof(Actor), nameof(Actor.Hp));
        Require(strike, 0x7D, nameof(Actor), nameof(Actor.Hp));
        Require(strike, 0x6F, nameof(Actor), nameof(Actor.Hit));
        var context = Body("contextHit$native");
        Require(context, 0x7B, nameof(Actor), nameof(Actor.Hp));
        Require(context, 0x6F, nameof(Actor), nameof(Actor.Hit));
        AssertNoCallsTo(reader, context, nameof(ScriptDatum), "FromHostReference");
        foreach (var name in new[] { "inferredX", "declaredX" })
        {
            ScriptAssert.Equal(7, domain.Execute("TEST", name, ScriptDatum.FromNumber(7)));
            Require(Body(name + "$native"), 0x7B, nameof(PlainVec2), nameof(PlainVec2.X));
        }
        var document = Body("documentX$native");
        Require(document, 0x7B, nameof(PlainVec2), nameof(PlainVec2.X));
        Require(document, 0x28, "TypedDocumentBinder", "CreateNativeTypedDocument");
        AssertNoCallsTo(reader, document, nameof(ScriptDatum), nameof(ScriptDatum.FromObject));
        AssertNoCallsTo(reader, document, nameof(ScriptDatum), "FromHostReference");
        AssertNoCallsTo(reader, document, nameof(TypeCheckOps), nameof(TypeCheckOps.GetNativeReference));
        foreach (var (name, il) in new[] { ("point", point), ("strike", strike), ("contextHit", context), ("documentX", document) })
        {
            var constructors = 0;
            IlReader.GetCalls(domain.GetMethod("TEST", name).NativeEntry, opcode =>
            {
                Assert.False(opcode == OpCodes.Box || opcode == OpCodes.Newarr);
                if (opcode == OpCodes.Newobj) constructors++;
            });
            Assert.Equal(name == "point" ? 1 : 0, constructors);
            AssertNoCallsTo(reader, il, nameof(ScriptDatum), "FromNativeReference");
            AssertNoCallsTo(reader, il, nameof(ScriptDatum), nameof(ScriptDatum.ToObject));
            AssertNoCallsTo(reader, il, nameof(NativeMembers), nameof(NativeMembers.Resolve));
            AssertNoCallsTo(reader, il, nameof(ObjectOps), nameof(ObjectOps.GetProperty));
            AssertNoCallsTo(reader, il, nameof(ObjectOps), nameof(ObjectOps.SetProperty));
            AssertNoCallsTo(reader, il, nameof(CallOps), nameof(CallOps.InvokeProperty1));
            AssertNoCallsTo(reader, il, nameof(ScriptObject), "EnsureWritable");
        }

        byte[] Body(string name) => peReader.GetMethodBody(
            reader.GetMethodDefinition(FindMethod(reader, name)).RelativeVirtualAddress).GetILBytes()!;
        void Require(byte[] body, byte opcode, string type, string member) =>
            Assert.Contains(FindMemberTokens(reader, type, member), token => ContainsInstruction(body, opcode, token));
    }

    private static MethodDefinitionHandle FindMethod(MetadataReader reader, string name)
    {
        foreach (var handle in reader.MethodDefinitions)
        {
            if (reader.GetString(reader.GetMethodDefinition(handle).Name) == name)
            {
                return handle;
            }
        }
        Assert.Fail($"Method '{name}' was not emitted.");
        return default;
    }

    private static int[] FindVec2MemberTokens(MetadataReader reader, string memberName)
    {
        var tokens = FindMemberTokens(reader, "Vec2", memberName);
        Assert.NotEmpty(tokens);
        return tokens;
    }

    private static int[] FindMemberTokens(
        MetadataReader reader,
        string typeName,
        string memberName)
    {
        return reader.MemberReferences
            .Where(handle =>
            {
                var reference = reader.GetMemberReference(handle);
                return reader.GetString(reference.Name) == memberName &&
                    reference.Parent.Kind == HandleKind.TypeReference &&
                    reader.GetString(
                        reader.GetTypeReference(
                            (TypeReferenceHandle)reference.Parent).Name) == typeName;
            })
            .Select(handle => MetadataTokens.GetToken(handle))
            .ToArray();
    }

    private static void AssertNoCallsTo(
        MetadataReader reader,
        ReadOnlySpan<byte> il,
        string typeName,
        string memberName)
    {
        foreach (var token in FindMemberTokens(reader, typeName, memberName))
        {
            Assert.False(ContainsInstruction(il, 0x28, token));
            Assert.False(ContainsInstruction(il, 0x6F, token));
        }
    }

    private static bool ContainsInstruction(
        ReadOnlySpan<byte> il,
        byte opcode,
        int metadataToken)
    {
        for (var i = 0; i + 5 <= il.Length; i++)
        {
            if (il[i] == opcode &&
                BinaryPrimitives.ReadInt32LittleEndian(
                    il.Slice(i + 1, 4)) == metadataToken)
            {
                return true;
            }
        }
        return false;
    }
#endif
}
