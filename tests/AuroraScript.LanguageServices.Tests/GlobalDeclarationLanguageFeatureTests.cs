using AuroraScript.LanguageServices;
using AuroraScript.LanguageServices.Builtins;
using AuroraScript.LanguageServices.Features.SemanticTokens;
using AuroraScript.LanguageServices.Text;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace AuroraScript.LanguageServices.Tests;

public sealed class GlobalDeclarationLanguageFeatureTests : IDisposable
{
    private readonly string _root;

    public GlobalDeclarationLanguageFeatureTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "aurora-ambient-ls-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [Theory]
    [InlineData("console.log(\"RED=\",Color.);")]
    [InlineData("console.log(Color., 1);")]
    [InlineData("console.log(Color.")]
    [InlineData("var colors = [Color., 1];")]
    [InlineData("Color.")]
    public void StaticMembersCompleteInsideExpressionsAndUnfinishedCalls(string statement)
    {
        using var service = CreateService();
        var path = Path.Combine(_root, "main.as");
        service.OpenOrUpdateDocument(Path.Combine(_root, "native.global.as"), """
            @global();
            declare type Color {
                static const Color RED;
                static func fromHex(String text) Color;
                var uint8 alpha;
            }
            """);
        var main = "@module(MAIN);\n" + statement;
        service.OpenOrUpdateDocument(path, main);
        var items = service.GetCompletions(path, PositionAfter(main, "Color.")).Items;
        Assert.Contains(items, i => i.Label == "RED");
        Assert.Contains(items, i => i.Label == "fromHex");
        Assert.DoesNotContain(items, i => i.Label is "alpha" or "Array");
    }

    [Theory]
    [InlineData("if (obj is Actor actor && actor.) return 1;", true)]
    [InlineData("if (obj is not Actor actor || actor.) return 0;", true)]
    [InlineData("if (obj is not Actor actor) return 0; return actor.;", true)]
    [InlineData("if (obj is not Actor actor) return actor.;", false)]
    [InlineData("if (obj is Actor actor || actor.) return 0;", false)]
    public void NativePatternCompletionFollowsSuccessfulMatchPaths(string body, bool visible)
    {
        using var service = CreateService();
        var path = Path.Combine(_root, "main.as");
        service.OpenOrUpdateDocument(Path.Combine(_root, "native.global.as"), """
            @global();
            declare type Actor { var Number hp; func hit(Number amount) Number; static func create() Actor; }
            """);
        var main = "@module(MAIN); export func read(obj) { " + body + " }";
        service.OpenOrUpdateDocument(path, main);
        var items = service.GetCompletions(path, PositionAfter(main, "actor.")).Items;
        Assert.Equal(visible, items.Any(item => item.Label == "hp"));
        Assert.Equal(visible, items.Any(item => item.Label == "hit"));
        Assert.DoesNotContain(items, item => item.Label == "create");
    }

    [Fact]
    public void MemberOfNativeConstantCompletesAsInstanceInArgument()
    {
        using var service = CreateService();
        var path = Path.Combine(_root, "main.as");
        service.OpenOrUpdateDocument(Path.Combine(_root, "native.global.as"), """
            @global();
            declare type Color { static const Color RED; var uint8 alpha; }
            """);
        const string main = "@module(MAIN);\nconsole.log(Color.RED.);";
        service.OpenOrUpdateDocument(path, main);
        var items = service.GetCompletions(path, PositionAfter(main, "Color.RED.")).Items;
        Assert.Contains(items, i => i.Label == "alpha");
        Assert.DoesNotContain(items, i => i.Label == "RED");
    }

    [Theory]
    [InlineData("console.log(Math.);")]
    [InlineData("console.log(Math.")]
    public void BuiltinMembersCompleteInArgumentsWithOrWithoutWorkspace(string statement)
    {
        using var service = CreateService();
        var path = Path.Combine(_root, "main.as");
        var main = "@module(MAIN);\nvar unrelated = 1;\n" + statement;
        var position = PositionAfter(main, "Math.");
        Assert.Contains(service.GetCompletions(path, main, position).Items, i => i.Label == "PI");
        service.OpenOrUpdateDocument(path, main);
        var items = service.GetCompletions(path, position).Items;
        Assert.Contains(items, i => i.Label == "PI");
        Assert.DoesNotContain(items, i => i.Label == "unrelated");
    }

    [Fact]
    public void InheritedNativeMembersCompleteAndNavigateToTheSelectedType()
    {
        using var service = CreateService();
        var path = Path.Combine(_root, "main.as");
        var globalsPath = Path.Combine(_root, "native.global.as");
        var declarations = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples", "native.global.as"));
        service.OpenOrUpdateDocument(globalsPath, declarations);
        const string source = "@module(MAIN);\nfunc strike(Boss b) { return b.hit(4) + b.phase; }";
        service.OpenOrUpdateDocument(path, source);
        var items = service.GetCompletions(path, PositionAfter(source, "b.")).Items;
        foreach (var name in new[] { "hp", "phase", "hit" })
            Assert.Single(items, i => i.Label == name);
        Assert.DoesNotContain(items, i => i.Label is "Id" or "combo" or "__auroraExtensions");
        var definition = service.GetDefinition(path, PositionOf(source, "hit("));
        Assert.NotNull(definition);
        Assert.Equal(PositionOfLast(declarations, "hit(int32 damage)"), definition!.Range.Start);
    }

    [Fact]
    public void NativeMembersExcludeUnrelatedObjectsWithTheSameName()
    {
        using var service = CreateService();
        var path = Path.Combine(_root, "main.as");
        service.OpenOrUpdateDocument(Path.Combine(_root, "native.global.as"), """
            @global();
            declare type Color { static const Color RED; var uint8 alpha; }
            """);
        const string main = """
            @module(MAIN);
            var Color c = Color.RED;
            console.log(c.);
            func other() { var c = { unrelated: 1 }; }
            """;
        service.OpenOrUpdateDocument(path, main);
        var items = service.GetCompletions(path, PositionAfter(main, "c.")).Items;
        Assert.Contains(items, i => i.Label == "alpha");
        Assert.DoesNotContain(items, i => i.Label == "unrelated");
    }

    [Fact]
    public void NativeConstantAndMemberHoversPreserveObjectAndByteTypes()
    {
        var service = CreateService();
        var path = Path.Combine(_root, "main.as");
        service.OpenOrUpdateDocument(Path.Combine(_root, "native.global.as"), """
            @global();
            declare type Color {
                static const Color RED;
                var uint8 alpha;
                func withAlpha(uint8 value) Color;
            }
            """);
        const string main = """
            @module(MAIN);
            export func run() {
                const Color color = Color.RED.withAlpha(10);
                return color.alpha;
            }
            """;
        service.OpenOrUpdateDocument(path, main);
        Assert.Contains("Color RED", service.GetHover(path, PositionOf(main, "RED"))!.Contents);
        Assert.Contains("uint8 value", service.GetHover(path, PositionOf(main, "withAlpha"))!.Contents);
        Assert.Contains("uint8 alpha", service.GetHover(path, PositionOf(main, "alpha"))!.Contents);
    }

    [Fact]
    public void OverloadedNativeMembersShareHoverAndSelectTheCalledDefinitionAndReturnType()
    {
        var service = CreateService();
        var mainPath = Path.Combine(_root, "main.as");
        var globalsPath = Path.Combine(_root, "globals.as");
        const string globals = """
            @global();
            declare type Result { var Number size; }
            /// Text codec.
            declare type Codec {
                static func read(Number n) String;
                // Handwritten note.
                /// Reads text.
                /// @param s Source text.
                /// @returns Parsed result.
                static func read(String s, Boolean strict = false) Result;
                static func read(int32 i) Boolean;
                func read(Number n) String;
                func read(String text) Result;
                func write(Number value);
                func write(...items);
            }
            """;
        const string main = """
            @module(MAIN);
            export func run(Codec codec, String text, unknown) {
                const item = Codec.read("typed");
                Codec.read(10);
                Codec.read(1.5);
                codec.read(text);
                codec.write(1, 2);
                codec.read(unknown);
                return item.size;
            }
            """;
        service.OpenOrUpdateDocument(globalsPath, globals);
        service.OpenOrUpdateDocument(mainPath, main);
        var hover = service.GetHover(mainPath, PositionOf(main, "read"))!;
        Assert.Contains("Text codec.", service.GetHover(mainPath, PositionOf(main, "Codec.read"))!.Contents);
        Assert.Contains("Reads text.", hover.Contents);
        Assert.Contains("Parsed result.", hover.Contents);
        Assert.Contains("read(Number n) String", hover.Contents);
        Assert.Contains("read(String s, Boolean strict = false) Result", hover.Contents);
        Assert.DoesNotContain("String text", hover.Contents);
        var help = service.GetSignatureHelp(mainPath, PositionOf(main, "\"typed\""))!;
        Assert.Equal(3, help.Signatures.Count);
        Assert.Equal(1, help.ActiveSignature);
        Assert.Contains("strict = false", help.Signatures[1].Label);
        Assert.Contains("Reads text.", help.Signatures[1].Documentation);
        Assert.Contains("Source text.", help.Signatures[1].Parameters[0].Documentation);
        Assert.DoesNotContain("Reads text.", help.Signatures[0].Documentation ?? "");
        var rest = service.GetSignatureHelp(mainPath, PositionOf(main, "2);"))!;
        Assert.Equal(1, rest.ActiveSignature);
        Assert.Equal(0, rest.ActiveParameter);
        foreach (var (call, target) in new[] {
            ("read(\"typed", "read(String s"), ("read(10", "read(int32 i"), ("read(1.5", "read(Number n"),
            ("read(text", "read(String text"), ("size;", "size;") })
        {
            var definition = service.GetDefinition(mainPath, PositionOf(main, call));
            Assert.NotNull(definition);
            Assert.Equal(PositionOf(globals, target), definition!.Range.Start);
        }
        Assert.Null(service.GetDefinition(mainPath, PositionOf(main, "read(unknown")));
        var completion = Assert.Single(service.GetCompletions(mainPath, PositionAfter(main, "Codec.")).Items, i => i.Label == "read");
        Assert.Contains("Handwritten note.", completion.Documentation);
        Assert.Contains("Handwritten note.", hover.Contents);
        var declaration = service.GetHover(globalsPath, PositionOf(globals, "read(String s"))!;
        Assert.Contains("Handwritten note.", declaration.Contents);
        Assert.DoesNotContain("read(Number", declaration.Contents);
        Assert.DoesNotContain("Handwritten note.", service.GetHover(globalsPath, PositionOf(globals, "read(Number"))!.Contents);
    }

    [Fact]
    public void ManualGlobalCommentsAppearAtDeclarationAndUseWithoutCrossingBlankLines()
    {
        var service = CreateService();
        var globalsPath = Path.Combine(_root, "global.as");
        var mainPath = Path.Combine(_root, "main.as");
        const string globals = """
            @global();
            // Current version.
            declare const VERSION;
            // Game settings.
            declare type Settings {
                // Unrelated section.

                var Number rate; // Updates per second.
                // Number of players.
                var int32 count;
            }
            """;
        const string main = "@module(MAIN); export func run(Settings s) { return s.rate + s.count + VERSION; }";
        service.OpenOrUpdateDocument(globalsPath, globals);
        service.OpenOrUpdateDocument(mainPath, main);
        foreach (var (name, note) in new[] { ("VERSION", "Current version."), ("Settings", "Game settings."),
                     ("rate", "Updates per second."), ("count", "Number of players.") })
        {
            var declaration = PositionOf(globals, name);
            Assert.Contains(note, service.GetHover(globalsPath, declaration)!.Contents);
            Assert.Contains(note, service.GetHover(globalsPath, globals, declaration, _root)!.Contents);
            var hover = service.GetHover(mainPath, PositionOf(main, name))!.Contents;
            Assert.Contains(note, hover);
            Assert.DoesNotContain("Unrelated section.", hover);
        }
    }

    [Fact]
    public void StructuralTypeAndFieldHoversShowManualNotes()
    {
        var service = CreateService();
        var path = Path.Combine(_root, "main.as");
        const string source = """
            @module(MAIN);
            // Search state.
            export type Grid {
                // Cell count.
                int32 size;
                Number cost; // Cost per cell.
            }
            export func run(Grid grid) {
                const copy = new Grid { size: grid.size, cost: grid.cost };
                return copy.size;
            }
            """;
        service.OpenOrUpdateDocument(path, source);
        foreach (var occurrence in new[] { "Grid {", "Grid grid" })
        {
            var hover = service.GetHover(path, PositionOf(source, occurrence))!.Contents;
            Assert.Contains("Search state.", hover);
            Assert.Contains("Cell count.", hover);
            Assert.Contains("Cost per cell.", hover);
        }
        foreach (var occurrence in new[] { "size;", "size:", "size," })
            Assert.Contains("Cell count.", service.GetHover(path, PositionOf(source, occurrence))!.Contents);
        Assert.Contains("Cost per cell.", service.GetHover(path, PositionOf(source, "cost }"))!.Contents);
    }

    [Fact]
    public void TypedInitializerProvidesMembersAndTypeReferences()
    {
        var service = CreateService();
        var path = Path.Combine(_root, "main.as");
        var source = """
            @module(MAIN);
            type Point { Number x; Number y; }
            export func run() {
                var p = new Point { y: 4, x: 3 };
                return p.x;
            }
            """;
        service.OpenOrUpdateDocument(path, source);
        var members = service.GetCompletions(path, PositionAfter(source, "p."));
        Assert.Contains(members.Items, item => item.Label == "y");
        var hover = service.GetHover(path, PositionAfter(source, "p."));
        Assert.Contains("Number", hover!.Contents);
        var definition = service.GetDefinition(path, PositionOfLast(source, "Point"));
        Assert.Equal(PositionOf(source, "Point"), definition!.Range.Start);
    }

    [Fact]
    public void ContractSignaturesRespectGlobalTypesAndLocalShadowing()
    {
        var service = CreateService();
        var mainPath = Path.Combine(_root, "main.as");
        service.OpenOrUpdateDocument(Path.Combine(_root, "globals.as"), """
            @global();
            declare func send(Number id, String text) Boolean;
            declare type Handler(String message) void;
            declare var Handler notify;
            """);
        var main = """
            @module(MAIN);
            export func run(Handler callback) {
                send(7, 'hello');
                notify('message');
                callback('done');
            }
            func other(Handler send) { send('local'); }
            """;
        service.OpenOrUpdateDocument(mainPath, main);
        var call = service.GetSignatureHelp(mainPath, PositionOf(main, "'hello'"));
        Assert.NotNull(call);
        Assert.Equal("declare func send(Number id, String text) Boolean", call.Signatures[0].Label);
        Assert.Equal(2, call.Signatures[0].Parameters.Count);
        Assert.Equal(1, call.ActiveParameter);
        Assert.Contains(call.Signatures[0].Label, service.GetHover(mainPath, PositionOf(main, "send(7"))!.Contents);
        Assert.Equal("func notify(String message) void",
            service.GetSignatureHelp(mainPath, PositionOf(main, "'message'"))?.Signatures[0].Label);
        Assert.Equal("func callback(String message) void",
            service.GetSignatureHelp(mainPath, PositionOf(main, "'done'"))?.Signatures[0].Label);
        Assert.Equal("func send(String message) void",
            service.GetSignatureHelp(mainPath, PositionOf(main, "'local'"))?.Signatures[0].Label);
    }

    [Fact]
    public void ContractSignaturesResolveMethodsAndCallbacksInTheirDeclaringModule()
    {
        var service = CreateService();
        var mainPath = Path.Combine(_root, "main.as");
        service.OpenOrUpdateDocument(Path.Combine(_root, "jobs.as"), """
            @module(JOBS);
            export type Handler(String name) Boolean;
            export type Task { Handler start; func stop(Number id) void; }
            """);
        var main = """
            @module(MAIN);
            import jobs from 'jobs';
            type Handler(Boolean enabled) Number;
            export func run(jobs.Task job, jobs.Handler other) {
                job.start('first');
                job.stop(3);
                job['stop'](4);
                other('second');
                var alias = job.start;
                alias('third');
            }
            """;
        service.OpenOrUpdateDocument(mainPath, main);
        string? Signature(string token) =>
            service.GetSignatureHelp(mainPath, PositionOf(main, token))?.Signatures[0].Label;
        Assert.Equal("func start(String name) Boolean", Signature("'first'"));
        Assert.Equal("func stop(Number id) void", Signature("3)"));
        Assert.Equal("func stop(Number id) void", Signature("4)"));
        Assert.Equal("func other(String name) Boolean", Signature("'second'"));
        Assert.Equal("func alias(String name) Boolean", Signature("'third'"));
    }

    [Fact]
    public void TypedContextProvidesTypeAliasAndMemberHover()
    {
        var service = CreateService();
        var mainPath = Path.Combine(_root, "main.as");
        var globalsPath = Path.Combine(_root, "globals.as");
        var globals =
            """
            @global();
            declare type UserState {
                String name;
            }
            """;
        var main =
            """
            @module(MAIN);
            context user as UserState;
            export func player() UserState {
                return user;
            }
            export func name() {
                return user.name;
            }
            """;
        service.OpenOrUpdateDocument(globalsPath, globals);
        service.OpenOrUpdateDocument(mainPath, main);

        var typeHover = service.GetHover(mainPath, PositionOf(main, "UserState"));
        var aliasHover = service.GetHover(mainPath, PositionOfLast(main, "user"));
        var memberHover = service.GetHover(mainPath, PositionOf(main, "name;"));

        Assert.NotNull(typeHover);
        Assert.Contains("declare type UserState", typeHover!.Contents, StringComparison.Ordinal);
        Assert.NotNull(aliasHover);
        Assert.Contains("context user as UserState;", aliasHover!.Contents, StringComparison.Ordinal);
        Assert.NotNull(memberHover);
        Assert.Contains("String name", memberHover!.Contents, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalIndexTracksSameLengthEditsAndRemoval()
    {
        var service = CreateService();
        var path = Path.Combine(_root, "main.as");
        var globals = Path.Combine(_root, "globals.as");
        const string main = "@module(MAIN); context user as UserState; export func run() { return user.name; }";
        const string declaration = "@global(); declare type UserState { String name; }";
        service.OpenOrUpdateDocument(path, main);
        service.OpenOrUpdateDocument(globals, declaration);
        var position = PositionOf(main, "name;");
        Assert.Contains("String name", service.GetHover(path, position)!.Contents);
        service.OpenOrUpdateDocument(globals, declaration.Replace("String", "Number"));
        Assert.Contains("Number name", service.GetHover(path, position)!.Contents);
        service.CloseDocument(globals);
        Assert.Null(service.GetDefinition(path, PositionOf(main, "UserState")));
    }

    [Fact]
    public void DeclaredCallableTypesPreserveStrongSignatures()
    {
        var service = CreateService();
        var mainPath = Path.Combine(_root, "main.as");
        var globalsPath = Path.Combine(_root, "globals.as");
        var globals =
            """
            @global();
            declare type Predicate(Number value) Boolean;
            """;
        var main =
            """
            @module(MAIN);
            export func use(Predicate predicate, Number value) Boolean {
                return predicate(value);
            }
            """;
        service.OpenOrUpdateDocument(globalsPath, globals);
        service.OpenOrUpdateDocument(mainPath, main);

        var definition = service.GetDefinition(
            mainPath,
            PositionOf(main, "Predicate"));
        Assert.NotNull(definition);
        Assert.Equal(
            globalsPath.Replace('\\', '/'),
            definition!.Path.Replace('\\', '/'));

        var hover = service.GetHover(mainPath, PositionOf(main, "Predicate"));
        Assert.NotNull(hover);
        Assert.Contains(
            "declare type Predicate(Number value) Boolean;",
            hover!.Contents,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AmbientTypesDriveEditorFeaturesWithoutShadowingLocals()
    {
        var service = CreateService();
        var mainPath = Path.Combine(_root, "main.as");
        var globalsPath = Path.Combine(_root, "globals.as");
        var globals =
            """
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
                static const Number DIMENSIONS;
                static func from(Number x, Number y) Vec2;
            }
            """;
        var main =
            """
            @module(MAIN);
            export func run() {
                Stats.mean(1, 2);
                var pi = Stats.PI;
                var vec = new Vec2(3, 4);
                vec.length();
                Vec2.from(5, 6);
                var inferred = Vec2.from(7, 8);
                inferred.length();
                return vec.x;
            }
            """;
        service.OpenOrUpdateDocument(globalsPath, globals);
        service.OpenOrUpdateDocument(mainPath, main);

        var completions = service.GetCompletions(mainPath, PositionOf(main, "var vec"));
        Assert.Contains(completions.Items, item => item.Label == "Stats");
        Assert.Contains(completions.Items, item => item.Label == "Vec2");

        var moduleMembers = service.GetCompletions(mainPath, PositionAfter(main, "Stats."));
        Assert.Contains(moduleMembers.Items, item => item.Label == "mean");
        Assert.Contains(moduleMembers.Items, item => item.Label == "PI");
        Assert.DoesNotContain(moduleMembers.Items, item => item.Label == "length");

        var instanceMembers = service.GetCompletions(mainPath, PositionAfter(main, "vec."));
        Assert.Contains(instanceMembers.Items, item => item.Label == "length");
        Assert.Contains(instanceMembers.Items, item => item.Label == "x");
        Assert.DoesNotContain(instanceMembers.Items, item => item.Label == "from");

        var inferredMembers = service.GetCompletions(
            mainPath,
            PositionAfter(main, "inferred."));
        Assert.Contains(inferredMembers.Items, item => item.Label == "length");
        Assert.Contains(inferredMembers.Items, item => item.Label == "x");

        var staticMembers = service.GetCompletions(mainPath, PositionAfter(main, "Vec2."));
        Assert.Contains(staticMembers.Items, item => item.Label == "from");
        Assert.Contains(staticMembers.Items, item => item.Label == "DIMENSIONS");
        Assert.DoesNotContain(staticMembers.Items, item => item.Label == "x");

        var piHover = service.GetHover(mainPath, PositionOf(main, "PI"));
        Assert.Contains("static const Number PI = 3.141592653589793", piHover!.Contents, StringComparison.Ordinal);
        var meanHover = service.GetHover(mainPath, PositionOf(main, "mean"));
        Assert.NotNull(meanHover);
        Assert.Contains("func mean(Number a, Number b) Number", meanHover!.Contents, StringComparison.Ordinal);

        var ctorHelp = service.GetSignatureHelp(mainPath, PositionOf(main, "3, 4"));
        Assert.NotNull(ctorHelp);
        Assert.Contains("constructor(Number x, Number y)", ctorHelp!.Signatures[0].Label, StringComparison.Ordinal);

        var meanHelp = service.GetSignatureHelp(mainPath, PositionOf(main, "1, 2"));
        Assert.NotNull(meanHelp);
        Assert.Contains("func mean(Number a, Number b) Number", meanHelp!.Signatures[0].Label, StringComparison.Ordinal);

        var lengthHelp = service.GetSignatureHelp(mainPath, PositionAfter(main, "vec.length("));
        Assert.NotNull(lengthHelp);
        Assert.Contains("func length()", lengthHelp!.Signatures[0].Label, StringComparison.Ordinal);

        var inferredHover = service.GetHover(
            mainPath,
            PositionOfLast(main, "length"));
        Assert.NotNull(inferredHover);
        Assert.Contains("func length()", inferredHover!.Contents, StringComparison.Ordinal);

        var inferredDefinition = service.GetDefinition(
            mainPath,
            PositionOfLast(main, "length"));
        Assert.NotNull(inferredDefinition);
        Assert.Equal(Path.GetFullPath(globalsPath), Path.GetFullPath(inferredDefinition!.Path));

        var meanDefinition = service.GetDefinition(mainPath, PositionOf(main, "mean"));
        Assert.NotNull(meanDefinition);
        Assert.Equal(Path.GetFullPath(globalsPath), Path.GetFullPath(meanDefinition!.Path));
        Assert.Equal(PositionOf(globals, "mean"), meanDefinition.Range.Start);

        var xDefinition = service.GetDefinition(
            mainPath,
            PositionAtOffset(main, main.IndexOf("return vec.x", StringComparison.Ordinal) + "return vec.".Length));
        Assert.NotNull(xDefinition);
        Assert.Equal(PositionOf(globals, "x;"), xDefinition!.Range.Start);

        var tokens = service.GetSemanticTokens(mainPath);
        AssertToken(main, tokens, "Stats.mean", "Stats", AuroraSemanticTokenTypes.Type);
        AssertToken(main, tokens, "Stats.mean", "mean", AuroraSemanticTokenTypes.MethodCall);
        AssertToken(main, tokens, "new Vec2", "Vec2", AuroraSemanticTokenTypes.Type);
        AssertToken(main, tokens, "vec.length", "length", AuroraSemanticTokenTypes.MethodCall);
        AssertToken(main, tokens, "return vec.x", "x", AuroraSemanticTokenTypes.Property);

        var globalTokens = service.GetSemanticTokens(globalsPath);
        AssertToken(globals, globalTokens, "declare type Stats", "Stats", AuroraSemanticTokenTypes.Type);
        AssertToken(globals, globalTokens, "declare type Vec2", "Vec2", AuroraSemanticTokenTypes.Type);
    }

    [Fact]
    public void AmbientRootsAreHiddenWhenALocalNameShadowsThem()
    {
        var service = CreateService();
        var mainPath = Path.Combine(_root, "main.as");
        var globalsPath = Path.Combine(_root, "globals.as");
        service.OpenOrUpdateDocument(globalsPath, "@global();\ndeclare type Stats { static func mean(Number a, Number b) Number; }");
        var main =
            """
            @module(MAIN);
            export func run() {
                var Stats = { mean: 1 };
                return Stats.mean;
            }
            """;
        service.OpenOrUpdateDocument(mainPath, main);

        var completions = service.GetCompletions(mainPath, PositionOf(main, "return Stats"));
        Assert.DoesNotContain(completions.Items, item => item.Detail == "declared type");

        var hover = service.GetHover(mainPath, PositionOfLast(main, "mean"));
        Assert.True(hover == null || !hover.Contents.Contains("func mean(Number a, Number b)", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void XmlNavigationRetainsTheElementTypeThroughNullableReturns()
    {
        var service = CreateService();
        var path = Path.Combine(_root, "xml.as");
        const string source = """
            @module(TEST);
            export func run(String input) {
                const doc = XML.parse(input);
                const item = doc.root.child("entry");
                if (item == null) { return ""; }
                return item.getAttribute("id");
            }
            """;
        service.OpenOrUpdateDocument(path, source);
        foreach (var (name, expected) in new[] { ("parse", "XmlDocument"), ("root", "XmlElement"),
                     ("child", "XmlElement"), ("getAttribute", "String") })
            Assert.Contains(expected, service.GetHover(path, PositionOf(source, name))!.Contents);
        Assert.Contains(service.GetCompletions(path, PositionAfter(source, "item.")).Items, i => i.Label == "next");
        Assert.NotNull(service.GetSignatureHelp(path, PositionAfter(source, "getAttribute(")));
        Assert.NotNull(service.GetDefinition(path, PositionOf(source, "getAttribute")));
    }

    private AuroraLanguageService CreateService()
    {
        return new AuroraLanguageService(new AuroraLanguageServiceOptions(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()))
        {
            BaseDirectory = _root
        });
    }

    private static void AssertToken(string source, SemanticTokensResult result, string context, string text, int type)
    {
        var contextIndex = source.IndexOf(context, StringComparison.Ordinal);
        Assert.True(contextIndex >= 0, $"Context '{context}' was not found.");
        Assert.Contains(result.Tokens, token =>
            token.Type == type &&
            TokenText(source, token) == text &&
            TokenOffset(source, token) >= contextIndex &&
            TokenOffset(source, token) < contextIndex + context.Length);
    }

    private static string TokenText(string source, SemanticToken token)
    {
        var offset = TokenOffset(source, token);
        return offset + token.Length <= source.Length
            ? source.Substring(offset, token.Length)
            : string.Empty;
    }

    private static int TokenOffset(string source, SemanticToken token)
    {
        var offset = 0;
        var line = 0;
        var character = 0;
        while (offset < source.Length && (line < token.Line || character < token.Character))
        {
            if (source[offset] == '\r')
            {
                if (offset + 1 < source.Length && source[offset + 1] == '\n')
                {
                    offset++;
                }

                line++;
                character = 0;
            }
            else if (source[offset] == '\n')
            {
                line++;
                character = 0;
            }
            else
            {
                character++;
            }

            offset++;
        }

        return offset;
    }

    private static TextPosition PositionOf(string source, string needle)
    {
        var offset = source.IndexOf(needle, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Needle '{needle}' not found.");
        return PositionAtOffset(source, offset);
    }

    private static TextPosition PositionOfLast(string source, string needle)
    {
        var offset = source.LastIndexOf(needle, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Needle '{needle}' not found.");
        return PositionAtOffset(source, offset);
    }

    private static TextPosition PositionAfter(string source, string needle)
    {
        var offset = source.IndexOf(needle, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Needle '{needle}' not found.");
        return PositionAtOffset(source, offset + needle.Length);
    }

    private static TextPosition PositionAtOffset(string source, int offset)
    {
        var line = 0;
        var character = 0;
        for (var i = 0; i < offset; i++)
        {
            if (source[i] == '\r')
            {
                if (i + 1 < offset && source[i + 1] == '\n')
                {
                    i++;
                }

                line++;
                character = 0;
            }
            else if (source[i] == '\n')
            {
                line++;
                character = 0;
            }
            else
            {
                character++;
            }
        }

        return new TextPosition(line, character);
    }
}
