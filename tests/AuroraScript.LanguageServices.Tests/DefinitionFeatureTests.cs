using AuroraScript.Core;
using AuroraScript.LanguageServices;
using AuroraScript.LanguageServices.Builtins;
using AuroraScript.LanguageServices.Text;
using AuroraScript.LanguageServices.Workspace;
using AuroraScript.Source;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Xunit;

namespace AuroraScript.LanguageServices.Tests;

public sealed class DefinitionFeatureTests : IDisposable
{
    private readonly string _root;

    public DefinitionFeatureTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "aurora-ls-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [Theory]
    [InlineData("!(value is Point p)", "p) ||", "is Point")]
    [InlineData("value is not Point p", "p ||", "not Point")]
    public void TypePatternsExposeOnlyDefinitelyAssignedLocals(string guard, string binding, string keyword)
    {
        var path = Path.Combine(_root, "main.as");
        var source = $$"""
            @module(TEST);
            type Point { Number x; }
            export func read(value) {
                if ({{guard}} || p.x < 0) return 0;
                return p.x;
            }
            export func other(value) {
                if (value is Number n || n > 0) return n;
                return 0;
            }
            """;
        var service = CreateService();
        service.OpenOrUpdateDocument(path, source);
        var diagnostics = service.GetDiagnostics(path);
        Assert.Equal(2, diagnostics.Count);
        Assert.All(diagnostics, item => Assert.Equal("AS2203", item.Code));
        var declaration = PositionOf(source, binding);
        Assert.Equal(declaration, service.GetDefinition(path, PositionOf(source, "p.x <"))!.Range.Start);
        Assert.Equal(declaration, service.GetDefinition(path, PositionOf(source, "p.x;"))!.Range.Start);
        Assert.Equal(PositionOf(source, "x; }"), service.GetDefinition(path, PositionOf(source, "x <"))!.Range.Start);
        Assert.Null(service.GetDefinition(path, PositionOf(source, "n >")));
        Assert.Null(service.GetDefinition(path, PositionOf(source, "n;")));
        Assert.Contains(service.GetCompletions(path, PositionOf(source, "x <")).Items, item => item.Label == "x");
        var rename = service.Rename(path, source, PositionOf(source, "p.x;"), "point");
        Assert.True(rename.Success, rename.ErrorMessage);
        Assert.Equal(3, Assert.Single(rename.Changes).Edits.Count);
        Assert.Contains("Number n", service.GetHover(path, PositionOf(source, keyword))!.Contents);
    }

    [Fact]
    public void AssignmentTargetsAndNestedValuesUseTheirOwnDeclarations()
    {
        var path = Path.Combine(_root, "main.as");
        var libPath = Path.Combine(_root, "lib.as");
        const string lib = "@module(LIB); export type Point { int32 x; }";
        const string source = """
            @module(TEST);
            import lib from './lib';
            type Box { lib.Point point; }
            export func update(Box box, Array items, int32 x) {
                box.point.x = x;
                items[0] =
                    box.point.x + x;
                box.point.x += x;
                items.length = x;
            }
            """;
        var service = CreateService();
        service.OpenOrUpdateDocument(libPath, lib);
        service.OpenOrUpdateDocument(path, source);
        Assert.Contains("int32 x", service.GetHover(libPath, PositionOf(lib, "x;"))!.Contents);
        foreach (var use in new[] { "x = x", "x + x", "x += x" })
        {
            var position = PositionOf(source, use);
            var definition = service.GetDefinition(path, position);
            Assert.NotNull(definition);
            Assert.Equal(ScriptPath.NormalizeFullPath(libPath), definition.Path);
            Assert.Equal(PositionOf(lib, "x;"), definition.Range.Start);
            Assert.Contains("int32 x", service.GetHover(path, position)!.Contents);
        }
        var parameter = PositionOf(source, "x) {");
        Assert.Equal(parameter, service.GetDefinition(path, PositionOf(source, "x;"))!.Range.Start);
        Assert.Equal(parameter, service.GetDefinition(path, PositionOfLast(source, "x;"))!.Range.Start);
        var length = PositionOf(source, "length =");
        Assert.Contains("length", service.GetHover(path, length)!.Contents);
        Assert.NotNull(service.GetDefinition(path, length));
    }

    [Fact]
    public void TypedInitializerKeysResolveInTheDeclaringModule()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var libPath = Path.Combine(_root, "lib.as");
        const string lib = "@module(LIB); export type Point { int32 x; int32 y; }";
        const string main = """
            @module(MAIN);
            import lib from './lib';
            type Point { String x; }
            export func create(int32 x, int32 y) lib.Point {
                const plain = { x: x };
                return new lib.Point { "x": x, y };
            }
            """;
        var service = CreateService();
        service.OpenOrUpdateDocument(libPath, lib);
        service.OpenOrUpdateDocument(mainPath, main);

        Assert.Null(service.GetDefinition(mainPath, PositionOf(main, "x: x")));
        foreach (var (key, field) in new[] { ("\"x\"", "x"), ("y }", "y") })
        {
            var position = PositionOf(main, key);
            var definition = service.GetDefinition(mainPath, position);
            Assert.NotNull(definition);
            Assert.Equal(ScriptPath.NormalizeFullPath(libPath), definition.Path);
            Assert.Equal(PositionOf(lib, field + ";"), definition.Range.Start);
            Assert.Contains("int32 " + field, service.GetHover(mainPath, position)!.Contents);
        }
        Assert.Equal(PositionOf(main, "x, int32"), service.GetDefinition(mainPath, PositionOf(main, "x, y }"))!.Range.Start);
    }

    [Fact]
    public void ElseIfRangesCoverConditionsAndUnbracedBodies()
    {
        var path = Path.Combine(_root, "main.as");
        const string source = """
            @module(TEST);
            export func choose(Boolean first, Boolean second, int32 value) int32 {
                if (first) return value;
                else if (second) return -value;
                else return value + 1;
            }
            """;
        var service = CreateService();
        service.OpenOrUpdateDocument(path, source);
        foreach (var (use, name) in new[] { ("first)", "first"), ("second)", "second"), ("value;", "value"), ("value +", "value") })
        {
            var position = PositionOfLast(source, use);
            Assert.Equal(PositionOf(source, name), service.GetDefinition(path, position)!.Range.Start);
            Assert.Contains(name, service.GetHover(path, position)!.Contents);
        }
        Assert.Contains("Boolean second", service.GetHover(path, PositionOf(source, "second"))!.Contents);
    }

    [Fact]
    public void ResolvesContextAliasAndNativeTypeDefinitions()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var globalPath = Path.Combine(_root, "global.as");
        var main =
            """
            @module(MAIN);
            context user as UserState;
            export func player() UserState {
                return user;
            }
            """;
        var global =
            """
            @global();
            declare type UserState {
                String name;
            }
            """;
        var service = CreateService();
        service.OpenOrUpdateDocument(globalPath, global);
        service.OpenOrUpdateDocument(mainPath, main);

        var typeDefinition = service.GetDefinition(mainPath, PositionOf(main, "UserState"));
        var aliasDefinition = service.GetDefinition(mainPath, PositionOfLast(main, "user"));

        Assert.NotNull(aliasDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), aliasDefinition!.Path);
        Assert.Equal(1, aliasDefinition.Range.Start.Line);
        Assert.NotNull(typeDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(globalPath), typeDefinition!.Path);
    }

    [Fact]
    public void ResolvesImportedModuleMemberDefinition()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var libPath = Path.Combine(_root, "lib.as");
        var main =
            """
            @module(MAIN);
            import lib from './lib';
            export func run() {
                return lib.value;
            }
            """;
        var lib = "@module(LIB); export const value = 42;";
        File.WriteAllText(libPath, lib);
        var service = CreateService();

        var definition = service.GetDefinition(
            mainPath,
            main,
            PositionOf(main, "value"),
            new[] { new AuroraWorkspaceDocument(libPath, lib) });

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(libPath), definition!.Path);
        Assert.Equal(0, definition.Range.Start.Line);
        Assert.True(definition.Range.Start.Character > 0);
    }

    [Fact]
    public void ResolvesImportedModuleMemberDefinitionFromWorkspaceDocument()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var libPath = Path.Combine(_root, "lib.as");
        var main =
            """
            @module(MAIN);
            import lib from './lib';
            export func run() {
                return lib.value;
            }
            """;
        var lib = "@module(LIB); export const value = 42;";
        var service = CreateService();

        var definition = service.GetDefinition(
            mainPath,
            main,
            PositionOf(main, "value"),
            new[] { new AuroraWorkspaceDocument(libPath, lib) });

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(libPath), definition!.Path);
    }

    [Fact]
    public void ResolvesImportedModuleMemberDefinitionFromServiceWorkspace()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var libPath = Path.Combine(_root, "lib.as");
        var main =
            """
            @module(MAIN);
            import lib from './lib';
            export func run() {
                return lib.value;
            }
            """;
        var lib = "@module(LIB); export const value = 42;";
        var service = CreateService();
        service.OpenOrUpdateDocument(libPath, lib);
        service.OpenOrUpdateDocument(mainPath, main);

        var definition = service.GetDefinition(mainPath, PositionOf(main, "value"));

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(libPath), definition!.Path);
    }

    [Fact]
    public void ResolvesAndDocumentsImportedFunctionTypes()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var libPath = Path.Combine(_root, "lib.as");
        var main =
            """
            @module(MAIN);
            import lib from './lib';
            export func run(lib.Predicate callback) Boolean {
                return callback(1);
            }
            """;
        var lib =
            """
            @module(LIB);
            export type Predicate(Number value) Boolean;
            """;
        var service = CreateService();
        service.OpenOrUpdateDocument(libPath, lib);
        service.OpenOrUpdateDocument(mainPath, main);

        var position = PositionOf(main, "Predicate");
        var definition = service.GetDefinition(mainPath, position);
        var hover = service.GetHover(mainPath, position);

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(libPath), definition!.Path);
        Assert.NotNull(hover);
        Assert.Contains(
            "export type Predicate(Number value) Boolean;",
            hover!.Contents,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesImportPathDefinitionToTargetDocument()
    {
        var appDirectory = Path.Combine(_root, "app");
        var tempDirectory = Path.Combine(_root, "temp");
        Directory.CreateDirectory(appDirectory);
        Directory.CreateDirectory(tempDirectory);
        var mainPath = Path.Combine(appDirectory, "main.as");
        var targetPath = Path.Combine(tempDirectory, "debug_test.as");
        var main =
            """
            @module(MAIN);
            import debug_test from '../temp/debug_test';
            export func run() {
                return debug_test.value;
            }
            """;
        var target = "@module(DEBUG_TEST); export const value = 42;";
        var service = CreateService();

        var definition = service.GetDefinition(
            mainPath,
            main,
            PositionOf(main, "../temp/debug_test"),
            new[] { new AuroraWorkspaceDocument(targetPath, target) });

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(targetPath), definition!.Path);
        Assert.Equal(TextPosition.Zero, definition.Range.Start);
        Assert.Equal(TextPosition.Zero, definition.Range.End);
    }

    [Fact]
    public void ResolvesImportAliasDeclarationDefinitionToImportDeclaration()
    {
        var appDirectory = Path.Combine(_root, "app");
        var tempDirectory = Path.Combine(_root, "temp");
        Directory.CreateDirectory(appDirectory);
        Directory.CreateDirectory(tempDirectory);
        var mainPath = Path.Combine(appDirectory, "main.as");
        var targetPath = Path.Combine(tempDirectory, "debug_test.as");
        var main =
            """
            @module(MAIN);
            import debug_test from '../temp/debug_test';
            export func run() {
                return debug_test.value;
            }
            """;
        var target = "@module(DEBUG_TEST); export const value = 42;";
        var service = CreateService();

        var definition = service.GetDefinition(
            mainPath,
            main,
            PositionOf(main, "debug_test"),
            new[] { new AuroraWorkspaceDocument(targetPath, target) });

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), definition!.Path);
        Assert.Equal(PositionOf(main, "debug_test"), definition.Range.Start);
    }

    [Fact]
    public void ResolvesImportAliasUsageDefinitionToImportDeclaration()
    {
        var appDirectory = Path.Combine(_root, "app");
        var tempDirectory = Path.Combine(_root, "temp");
        Directory.CreateDirectory(appDirectory);
        Directory.CreateDirectory(tempDirectory);
        var mainPath = Path.Combine(appDirectory, "main.as");
        var targetPath = Path.Combine(tempDirectory, "debug_test.as");
        var main =
            """
            @module(MAIN);
            import debug_test from '../temp/debug_test';
            export func run() {
                return debug_test.value;
            }
            """;
        var target = "@module(DEBUG_TEST); export const value = 42;";
        var service = CreateService();

        var definition = service.GetDefinition(
            mainPath,
            main,
            PositionOfLast(main, "debug_test"),
            new[] { new AuroraWorkspaceDocument(targetPath, target) });

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), definition!.Path);
        Assert.Equal(PositionOf(main, "debug_test"), definition.Range.Start);
    }

    [Fact]
    public void WorkspaceIndexCacheInvalidatesWhenDocumentChanges()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var libPath = Path.Combine(_root, "lib.as");
        var main =
            """
            @module(MAIN);
            import lib from './lib';
            export func run() {
                return lib.value;
            }
            """;
        var firstLib = "@module(LIB); export const value = 1;";
        var secondLib =
            """
            @module(LIB);
            export const other = 1;
            export const value = 2;
            """;
        var service = CreateService();
        service.OpenOrUpdateDocument(libPath, firstLib, version: 1);
        service.OpenOrUpdateDocument(mainPath, main, version: 1);

        var firstDefinition = service.GetDefinition(mainPath, PositionOf(main, "value"));
        service.OpenOrUpdateDocument(libPath, secondLib, version: 2);
        var secondDefinition = service.GetDefinition(mainPath, PositionOf(main, "value"));

        Assert.NotNull(firstDefinition);
        Assert.NotNull(secondDefinition);
        Assert.Equal(0, firstDefinition!.Range.Start.Line);
        Assert.Equal(2, secondDefinition!.Range.Start.Line);
    }

    [Fact]
    public void WatchedIndexTracksEditsAndRestoresDiskImportsAfterClose()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var libPath = Path.Combine(_root, "lib.as");
        const string main = "import lib from './lib'; func read() { return lib.value; }";
        const string lib = "export const value = 1;";
        File.WriteAllText(libPath, lib);
        using var service = new AuroraLanguageService(new AuroraLanguageServiceOptions(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()))
        {
            BaseDirectory = _root,
            IndexWorkspaceFiles = true
        });
        service.WarmWorkspaceIndex(watchFiles: true);
        service.OpenOrUpdateDocument(mainPath, main);
        var position = PositionOf(main, "value");
        int? Line() => service.GetDefinition(mainPath, position)?.Range.Start.Line;
        Assert.Equal(0, Line());
        service.OpenOrUpdateDocument(libPath, "\n" + lib);
        Assert.Equal(1, Line());
        service.CloseDocument(libPath);
        Assert.Equal(0, Line());
        File.WriteAllText(libPath, "\n\n" + lib);
        Assert.True(SpinWait.SpinUntil(() => Line() == 2, TimeSpan.FromSeconds(5)));
        File.Delete(libPath);
        Assert.True(SpinWait.SpinUntil(() => Line() == null, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void WorkspaceIndexCacheInvalidatesWhenDiskImportChanges()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var libPath = Path.Combine(_root, "lib.as");
        var main =
            """
            @module(MAIN);
            import lib from './lib';
            export func run() {
                return lib.value;
            }
            """;
        var firstLib = "@module(LIB); export const value = 1;";
        var secondLib =
            """
            @module(LIB);
            export const other = 1;
            export const value = 2;
            """;
        File.WriteAllText(libPath, firstLib);
        var service = CreateService();
        service.OpenOrUpdateDocument(mainPath, main, version: 1);

        var firstDefinition = service.GetDefinition(mainPath, PositionOf(main, "value"));
        File.WriteAllText(libPath, secondLib);
        var secondDefinition = service.GetDefinition(mainPath, PositionOf(main, "value"));

        Assert.NotNull(firstDefinition);
        Assert.NotNull(secondDefinition);
        Assert.Equal(0, firstDefinition!.Range.Start.Line);
        Assert.Equal(2, secondDefinition!.Range.Start.Line);
    }

    [Fact]
    public void ResolvesImportedModuleMemberDefinitionThroughConfiguredResolver()
    {
        const string root = "memory://aurora-ls";
        const string mainPath = "memory://aurora-ls/main.as";
        const string libPath = "memory://aurora-ls/lib.as";
        var main =
            """
            @module(MAIN);
            import lib from './lib';
            export func run() {
                return lib.value;
            }
            """;
        var lib = "@module(LIB); export const value = 42;";
        var resolver = new InMemoryResolver(root, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [libPath] = lib
        });
        var service = new AuroraLanguageService(new AuroraLanguageServiceOptions(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()))
        {
            BaseDirectory = root,
            SourceResolver = resolver
        });
        service.OpenOrUpdateDocument(mainPath, main);

        var definition = service.GetDefinition(mainPath, PositionOf(main, "value"));

        Assert.NotNull(definition);
        Assert.Equal(libPath, definition!.Path);
    }

    [Fact]
    public void ResolvesIncludedExportDefinition()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var sharedPath = Path.Combine(_root, "shared.as");
        var main =
            """
            @module(MAIN);
            include './shared';
            export func run() {
                return INCLUDED;
            }
            """;
        var shared = "@module(SHARED); export const INCLUDED = 2;";
        File.WriteAllText(sharedPath, shared);
        var service = CreateService();

        var definition = service.GetDefinition(
            mainPath,
            main,
            PositionOf(main, "INCLUDED"),
            new[] { new AuroraWorkspaceDocument(sharedPath, shared) });

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(sharedPath), definition!.Path);
    }

    [Fact]
    public void ResolvesModuleLevelDefinitionInSameFile()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            const value = 42;
            export func run() {
                return value;
            }
            """;
        var service = CreateService();

        var definition = service.GetDefinition(mainPath, main, PositionOfLast(main, "value"));

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), definition!.Path);
        Assert.Equal(1, definition.Range.Start.Line);
    }

    [Fact]
    public void ResolvesModuleLevelVariableDefinitionWhenUsedAsPropertyOwner()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            var state = { count: 1 };
            export func run() {
                return state.count;
            }
            """;
        var service = CreateService();

        var definition = service.GetDefinition(mainPath, main, PositionOfLast(main, "state"));

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), definition!.Path);
        Assert.Equal(1, definition.Range.Start.Line);
    }

    [Fact]
    public void ResolvesModuleLevelVariablesUsedInUnaryAndMemberExpressions()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            export var resetCount = 0;
            var timeCount = 0;
            export var timers = [0,, 1, 2, 3, 4, 5];
            export func run(timer) {
                resetCount++;
                timeCount++;
                const timerInfo = { timeId: timeCount++ };
                timers.push(timer);
            }
            """;
        var service = CreateService();

        var resetDefinition = service.GetDefinition(mainPath, main, PositionOfLast(main, "resetCount"));
        var timeDefinition = service.GetDefinition(mainPath, main, PositionOfLast(main, "timeCount"));
        var timersDefinition = service.GetDefinition(mainPath, main, PositionOfLast(main, "timers"));

        Assert.NotNull(resetDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), resetDefinition!.Path);
        Assert.Equal(1, resetDefinition.Range.Start.Line);
        Assert.NotNull(timeDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), timeDefinition!.Path);
        Assert.Equal(2, timeDefinition.Range.Start.Line);
        Assert.NotNull(timersDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), timersDefinition!.Path);
        Assert.Equal(3, timersDefinition.Range.Start.Line);
    }

    [Fact]
    public void ResolvesIncludedModuleLevelVariableDefinitionWhenUsedAsPropertyOwner()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var sharedPath = Path.Combine(_root, "shared.as");
        var main =
            """
            @module(MAIN);
            include './shared';
            export func run() {
                return state.count;
            }
            """;
        var shared =
            """
            @module(SHARED);
            export var state = { count: 1 };
            """;
        File.WriteAllText(sharedPath, shared);
        var service = CreateService();

        var definition = service.GetDefinition(
            mainPath,
            main,
            PositionOfLast(main, "state"),
            new[] { new AuroraWorkspaceDocument(sharedPath, shared) });

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(sharedPath), definition!.Path);
        Assert.Equal(1, definition.Range.Start.Line);
    }

    [Theory]
    [InlineData("float64", "MIN_VALUE", "-1.7976931348623157E+308")]
    [InlineData("float64", "MIN_POSITIVE_VALUE", "5E-324")]
    [InlineData("uint64", "MAX_VALUE", "18446744073709551615")]
    [InlineData("float64", "MIN_SAFE_INTEGER", "-9007199254740991")]
    [InlineData("float64", "MAX_SAFE_INTEGER", "9007199254740991")]
    [InlineData("float64", "MAX_VALUE", "1.7976931348623157E+308")]
    public void BuiltinDefinitionShowsExactConstantValue(string owner, string name, string value)
    {
        var path = Path.Combine(_root, "main.as");
        var source = $"@module(MAIN); export func run() => {owner}.{name};";
        var service = CreateService();
        var definition = service.GetDefinition(path, source, PositionOf(source, name));
        Assert.NotNull(definition);
        var document = service.GetBuiltinDocument(definition!.Path);
        Assert.NotNull(document);
        Assert.Contains($" {name} = {value};", document!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesBuiltinMemberDefinitionToVirtualDocument()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            export func run() {
                return Math.abs(-1);
            }
            """;
        var service = CreateService();

        var definition = service.GetDefinition(mainPath, main, PositionOf(main, "abs"));

        Assert.NotNull(definition);
        Assert.Equal("aurora-builtin:/Math.as", definition!.Path);
        var document = service.GetBuiltinDocument(definition.Path);
        Assert.NotNull(document);
        Assert.Contains("static func abs(Number value) Number", document!.Text, StringComparison.Ordinal);
        Assert.Contains("static const Number PI", document.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesBuiltinMemberDefinitionBeforeIncludedExportWithSameName()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var constantPath = Path.Combine(_root, "constant.as");
        var main =
            """
            @module(MAIN);
            include './constant';
            export func run() {
                console.log("reset");
            }
            """;
        var constant =
            """
            @module(CONSTANT);
            export func log() {
            }
            """;
        var service = CreateService();

        var definition = service.GetDefinition(
            mainPath,
            main,
            PositionOf(main, "log"),
            new[] { new AuroraWorkspaceDocument(constantPath, constant) });

        Assert.NotNull(definition);
        Assert.Equal("aurora-builtin:/console.as", definition!.Path);
        var document = service.GetBuiltinDocument(definition.Path);
        Assert.NotNull(document);
        Assert.Contains("static func log(...Object values) void", document!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesBuiltinObjectNameBeforeBuiltinMemberName()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var constantPath = Path.Combine(_root, "constant.as");
        var main =
            """
            @module(MAIN);
            include './constant';
            export func run() {
                console.log("reset");
            }
            """;
        var constant =
            """
            @module(CONSTANT);
            export func log() {
            }
            """;
        var service = CreateService();

        var consoleDefinition = service.GetDefinition(
            mainPath,
            main,
            PositionOf(main, "console"),
            new[] { new AuroraWorkspaceDocument(constantPath, constant) });
        var logDefinition = service.GetDefinition(
            mainPath,
            main,
            PositionOf(main, "log"),
            new[] { new AuroraWorkspaceDocument(constantPath, constant) });

        Assert.NotNull(consoleDefinition);
        Assert.Equal("aurora-builtin:/console.as", consoleDefinition!.Path);
        var consoleDocument = service.GetBuiltinDocument(consoleDefinition.Path);
        Assert.NotNull(consoleDocument);
        Assert.Contains("declare type console", consoleDocument!.Text, StringComparison.Ordinal);
        Assert.NotNull(logDefinition);
        Assert.Equal("aurora-builtin:/console.as", logDefinition!.Path);
        var document = service.GetBuiltinDocument(logDefinition.Path);
        Assert.NotNull(document);
        Assert.Contains("static func log(...Object values) void", document!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesBuiltinMemberDefinitionBeforeWorkspaceSymbolWithSameName()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var constantPath = Path.Combine(_root, "constant.as");
        var main =
            """
            @module(MAIN);
            include './constant';
            export func run() {
                console.log("reset");
            }
            """;
        var constant =
            """
            @module(CONSTANT);
            export func log() {
            }
            """;
        File.WriteAllText(mainPath, main);
        File.WriteAllText(constantPath, constant);
        var service = CreateService();
        service.OpenOrUpdateDocument(mainPath, main);
        service.OpenOrUpdateDocument(constantPath, constant);

        var definition = service.GetDefinition(mainPath, PositionOf(main, "log"));

        Assert.NotNull(definition);
        Assert.Equal("aurora-builtin:/console.as", definition!.Path);
    }

    [Fact]
    public void ResolvesPlainObjectPropertyNameWithoutUsingIncludedExportWithSameName()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var constantPath = Path.Combine(_root, "constant.as");
        var main =
            """
            @module(MAIN);
            include './constant';
            export func run() {
                const local = { log: 1 };
                return local.log;
            }
            """;
        var constant =
            """
            @module(CONSTANT);
            export func log() {
            }
            """;
        var service = CreateService();

        var definition = service.GetDefinition(
            mainPath,
            main,
            PositionOfLast(main, "log"),
            new[] { new AuroraWorkspaceDocument(constantPath, constant) });

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), definition!.Path);
        Assert.Equal(3, definition.Range.Start.Line);
    }

    [Fact]
    public void ResolvesObjectLiteralMemberDefinition()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            export func run() {
                const timer = {
                    reset: () => 0,
                    count: 1
                };
                timer.reset();
                return timer.count;
            }
            """;
        var service = CreateService();

        var resetDefinition = service.GetDefinition(mainPath, main, PositionOfLast(main, "reset"));
        var countDefinition = service.GetDefinition(mainPath, main, PositionOfLast(main, "count"));

        Assert.NotNull(resetDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), resetDefinition!.Path);
        Assert.Equal(3, resetDefinition.Range.Start.Line);
        Assert.NotNull(countDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), countDefinition!.Path);
        Assert.Equal(4, countDefinition.Range.Start.Line);
    }

    [Fact]
    public void ResolvesAssignedObjectMemberDefinition()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            export func run() {
                const timer = {};
                timer.reset = () => 0;
                return timer.reset();
            }
            """;
        var service = CreateService();

        var definition = service.GetDefinition(mainPath, main, PositionOfLast(main, "reset"));

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), definition!.Path);
        Assert.Equal(3, definition.Range.Start.Line);
    }

    [Fact]
    public void ResolvesImportedFactoryObjectMemberDefinition()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var timerPath = Path.Combine(_root, "timer.as");
        var main =
            """
            @module(MAIN);
            import time from './timer';
            export func run() {
                var timer = time.createTimer();
                timer.reset();
                return timer.count;
            }
            """;
        var timer =
            """
            @module(TIMER);
            export func createTimer() {
                var timer = {
                    count: 50,
                    reset: () => {
                        timer.count = 0;
                    }
                };
                return Object(timer);
            }
            """;
        File.WriteAllText(timerPath, timer);
        var service = CreateService();

        var resetDefinition = service.GetDefinition(
            mainPath,
            main,
            PositionOfLast(main, "reset"),
            new[] { new AuroraWorkspaceDocument(timerPath, timer) });
        var countDefinition = service.GetDefinition(
            mainPath,
            main,
            PositionOfLast(main, "count"),
            new[] { new AuroraWorkspaceDocument(timerPath, timer) });

        Assert.NotNull(resetDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(timerPath), resetDefinition!.Path);
        Assert.Equal(4, resetDefinition.Range.Start.Line);
        Assert.NotNull(countDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(timerPath), countDefinition!.Path);
        Assert.Equal(3, countDefinition.Range.Start.Line);
    }

    [Fact]
    public void ResolvesLocalFactoryObjectMemberDefinition()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            func createContext() {
                return {
                    failures: [],
                    passed: true
                };
            }
            export func run() {
                var ctx = createContext();
                ctx.failures.push("x");
                return ctx.passed;
            }
            """;
        var service = CreateService();

        var failuresDefinition = service.GetDefinition(mainPath, main, PositionOfLast(main, "failures"));
        var passedDefinition = service.GetDefinition(mainPath, main, PositionOfLast(main, "passed"));

        Assert.NotNull(failuresDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), failuresDefinition!.Path);
        Assert.Equal(3, failuresDefinition.Range.Start.Line);
        Assert.NotNull(passedDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), passedDefinition!.Path);
        Assert.Equal(4, passedDefinition.Range.Start.Line);
    }

    [Fact]
    public void ResolvesFactoryObjectMemberForMatchingLocalDeclaration()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            func createFirst() {
                return { passed: false };
            }
            func createSecond() {
                return { passed: true };
            }
            export func first() {
                var ctx = createFirst();
                return ctx.passed;
            }
            export func second() {
                var ctx = createSecond();
                return ctx.passed;
            }
            """;
        var service = CreateService();

        var definition = service.GetDefinition(mainPath, main, PositionOfLast(main, "passed"));

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), definition!.Path);
        Assert.Equal(5, definition.Range.Start.Line);
    }

    [Fact]
    public void ResolvesBuiltinGlobalDefinitionToVirtualDocument()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            export func run() {
                return Math.PI;
            }
            """;
        var service = CreateService();

        var definition = service.GetDefinition(mainPath, main, PositionOf(main, "Math"));

        Assert.NotNull(definition);
        Assert.Equal("aurora-builtin:/Math.as", definition!.Path);
        var document = service.GetBuiltinDocument(definition.Path);
        Assert.NotNull(document);
        Assert.Contains("declare type Math", document!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesBuiltinStringGlobalDefinitionToVirtualDocument()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            export func run() {
                return String.fromCharCode(65);
            }
            """;
        var service = CreateService();

        var definition = service.GetDefinition(mainPath, main, PositionOf(main, "String"));

        Assert.NotNull(definition);
        Assert.Equal("aurora-builtin:/String.as", definition!.Path);
    }

    [Fact]
    public void ResolvesBuiltinStringMemberDefinitionToVirtualDocument()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            export func run() {
                return String.fromCharCode(65);
            }
            """;
        var service = CreateService();

        var definition = service.GetDefinition(mainPath, main, PositionOf(main, "fromCharCode"));

        Assert.NotNull(definition);
        Assert.Equal("aurora-builtin:/String.as", definition!.Path);
        var document = service.GetBuiltinDocument(definition.Path);
        Assert.NotNull(document);
        Assert.Contains("static func fromCharCode(Number charCode) String", document!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesDamageScriptLambdaCallsAndArguments()
    {
        var path = FindRepositoryFile("examples", "tests", "damage-script.as");
        var source = File.ReadAllText(path);
        using var service = CreateService();
        service.OpenOrUpdateDocument(path, source);
        var hit = PositionOf(source, "hit = null");
        foreach (var (field, target, parameter, type) in new[]
        {
            ("scale", "scale", "factor", "Number"),
            ("crit", "crit", "multiplier", "Number"),
            ("armor", "armor", "reduction", "Number"),
            ("submit", "submitHit", "sink", "DamageSink")
        })
        {
            var key = PositionOf(source, field + ": " + parameter);
            var call = PositionOfLast(source, target + "(hit, " + parameter + ")");
            var capture = new TextPosition(call.Line, call.Character + target.Length + 1);
            var argument = new TextPosition(call.Line, capture.Character + "hit, ".Length);
            var declaration = PositionOf(source, parameter + " =>");
            Assert.Equal(PositionOf(source, field + "("), service.GetDefinition(path, key)!.Range.Start);
            Assert.Equal(PositionOf(source, target + "(ScriptHit"), service.GetDefinition(path, call)!.Range.Start);
            Assert.Contains("native func " + target + "(", service.GetHover(path, call)!.Contents);
            Assert.Equal(hit, service.GetDefinition(path, capture)!.Range.Start);
            Assert.Contains("ScriptHit hit", service.GetHover(path, capture)!.Contents);
            Assert.Equal(declaration, service.GetDefinition(path, argument)!.Range.Start);
            Assert.Contains(type + " " + parameter, service.GetHover(path, argument)!.Contents);
            Assert.Contains(type + " " + parameter, service.GetHover(path, declaration)!.Contents);
            var items = service.GetCompletions(path, argument).Items;
            Assert.Contains(items, item => item.Label == parameter);
            Assert.DoesNotContain(items, item => item.Label.StartsWith("lambda_", StringComparison.Ordinal));
            var help = service.GetSignatureHelp(path, argument);
            Assert.NotNull(help);
            Assert.Equal(1, help.ActiveParameter);
            Assert.Contains(target + "(ScriptHit hit, " + type + " " + parameter + ")", Assert.Single(help.Signatures).Label);
        }
    }

    [Fact]
    public void LambdaParametersUseTheImportedFieldSignatureByPosition()
    {
        var path = Path.Combine(_root, "main.as");
        var libPath = Path.Combine(_root, "lib.as");
        const string lib = """
            @module(LIB);
            export type Point { Number x; }
            export type Reader { func read(Number scale, Point point) Number; }
            """;
        const string source = """
            @module(MAIN);
            import lib from './lib';
            type Point { String x; }
            export func make() lib.Reader {
                return new lib.Reader {
                    read: (factor, p) =>
                        p.x * factor
                };
            }
            """;
        using var service = CreateService();
        service.OpenOrUpdateDocument(libPath, lib);
        service.OpenOrUpdateDocument(path, source);
        var position = PositionOf(source, "x *");
        var definition = service.GetDefinition(path, position);
        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(libPath), definition.Path);
        Assert.Equal(PositionOf(lib, "x;"), definition.Range.Start);
        Assert.Contains("Point p", service.GetHover(path, PositionOf(source, "p.x"))!.Contents);
        Assert.Contains("Number factor", service.GetHover(path, PositionOfLast(source, "factor"))!.Contents);
        Assert.Contains(service.GetCompletions(path, position).Items, item => item.Label == "x");
    }

    [Fact]
    public void ResolvesBothBeginCallsInDamageScriptCombo()
    {
        var path = FindRepositoryFile("examples", "tests", "damage-script.as");
        var source = File.ReadAllText(path);
        using var service = CreateService();
        service.OpenOrUpdateDocument(path, source);

        var declaration = PositionOf(source, "begin(ScriptHit");
        var first = PositionOf(source, "begin(hit");
        var second = PositionOfLast(source, "begin(hit");
        Assert.NotEqual(first, second);
        foreach (var position in new[] { first, second })
        {
            var definition = service.GetDefinition(path, position);
            Assert.NotNull(definition);
            Assert.Equal(ScriptPath.NormalizeFullPath(path), definition.Path);
            Assert.Equal(declaration, definition.Range.Start);
        }
    }

    [Fact]
    public void ResolvesChainedMethodCallsInDamageScriptCombo()
    {
        var path = FindRepositoryFile("examples", "tests", "damage-script.as");
        var source = File.ReadAllText(path);
        using var service = CreateService();
        service.OpenOrUpdateDocument(path, source);

        var offset = source.IndexOf("func combo(", StringComparison.Ordinal);
        foreach (var name in new[] { "scale", "crit", "armor", "submit", "armor", "submit" })
        {
            offset = source.IndexOf("." + name + "(", offset, StringComparison.Ordinal);
            Assert.True(offset >= 0);
            var position = PositionAtOffset(source, offset + 1);
            var definition = service.GetDefinition(path, position);
            Assert.NotNull(definition);
            Assert.Equal(PositionOf(source, name + "("), definition.Range.Start);
            Assert.Contains("func " + name + "(", service.GetHover(path, position)!.Contents);
            Assert.Contains(service.GetCompletions(path, position).Items, item => item.Label == name);
            var argument = new TextPosition(position.Line, position.Character + name.Length + 1);
            var help = service.GetSignatureHelp(path, argument);
            Assert.NotNull(help);
            Assert.StartsWith("func " + name + "(", Assert.Single(help.Signatures).Label);
        }
    }

    [Fact]
    public void ChainedMethodsResolveReturnTypesInTheSignatureModule()
    {
        var path = Path.Combine(_root, "main.as");
        var libPath = Path.Combine(_root, "lib.as");
        const string lib = """
            @module(LIB);
            export type Factory() Result;
            export type Result { func next() Result; Number value; }
            """;
        const string source = """
            @module(MAIN);
            import lib from './lib';
            type Result { String value; }
            type Box { lib.Factory create; }
            export func read(Box box) Number { return box.create().next().value; }
            """;
        using var service = CreateService();
        service.OpenOrUpdateDocument(libPath, lib);
        service.OpenOrUpdateDocument(path, source);
        var position = PositionOfLast(source, "value;");
        var definition = service.GetDefinition(path, position);
        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(libPath), definition.Path);
        Assert.Equal(PositionOf(lib, "value;"), definition.Range.Start);
        Assert.Contains("Number value", service.GetHover(path, position)!.Contents);
    }

    [Fact]
    public void ResolvesBuiltinPackedArrayDefinitionInMd5Example()
    {
        var sourcePath = FindRepositoryFile("examples", "tests", "md5.as");
        var source = File.ReadAllText(sourcePath);
        var service = CreateService();

        var definition = service.GetDefinition(sourcePath, source, PositionOf(source, "UInt32Array"));

        Assert.NotNull(definition);
        Assert.Equal("aurora-builtin:/UInt32Array.as", definition!.Path);
    }

    [Fact]
    public void ResolvesCompilerProvidedGlobalDefinitionToVirtualDocument()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            export func run() {
                return [global.modules, global.getModule("MAIN")];
            }
            """;
        var service = CreateService();

        var globalDefinition = service.GetDefinition(mainPath, main, PositionOf(main, "global"));
        var modulesDefinition = service.GetDefinition(mainPath, main, PositionOf(main, "modules"));
        var getModuleDefinition = service.GetDefinition(mainPath, main, PositionOf(main, "getModule"));

        Assert.NotNull(globalDefinition);
        Assert.Equal("aurora-builtin:/global.as", globalDefinition!.Path);
        Assert.NotNull(modulesDefinition);
        Assert.Equal("aurora-builtin:/global.as", modulesDefinition!.Path);
        Assert.NotNull(getModuleDefinition);
        Assert.Equal("aurora-builtin:/global.as", getModuleDefinition!.Path);
        var document = service.GetBuiltinDocument(modulesDefinition.Path);
        Assert.NotNull(document);
        Assert.Contains("static const Object modules", document!.Text, StringComparison.Ordinal);
        Assert.Contains("static func getModule(String moduleName) Object | Null", document.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesBuiltinDocumentTypeReferenceToVirtualDocument()
    {
        var service = CreateService();
        var mathDocument = service.GetBuiltinDocument("aurora-builtin:/Math.as");
        Assert.NotNull(mathDocument);
        var position = PositionOf(mathDocument!.Text, "Number");

        var definition = service.GetDefinition(mathDocument.Uri, position);

        Assert.NotNull(definition);
        Assert.Equal("aurora-builtin:/Number.as", definition!.Path);
        var numberDocument = service.GetBuiltinDocument(definition.Path);
        Assert.NotNull(numberDocument);
        Assert.Contains("Number;", numberDocument!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesBuiltinDocumentStringTypeReferenceToVirtualDocument()
    {
        var service = CreateService();
        var jsonDocument = service.GetBuiltinDocument("aurora-builtin:/JSON.as");
        Assert.NotNull(jsonDocument);
        var position = PositionOf(jsonDocument!.Text, "String");

        var definition = service.GetDefinition(jsonDocument.Uri, position);

        Assert.NotNull(definition);
        Assert.Equal("aurora-builtin:/String.as", definition!.Path);
    }

    [Fact]
    public void BuiltinDocumentIncludesPrototypeMembersWithTypedDeclarations()
    {
        var service = CreateService();

        var document = service.GetBuiltinDocument("aurora-builtin:/Array.as");

        Assert.NotNull(document);
        Assert.Contains("func push(...Object values) Number", document!.Text, StringComparison.Ordinal);
        Assert.Contains("Number length", document.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesInferredBuiltinInstanceMembersToVirtualDocuments()
    {
        const string source =
            """
            @module(TEST);
            export func run(Number iterations) {
                var map = new HashMap();
                map.set(1, true);
                var text = "abc";
                text.match(/a/);
                /a/.test(text);
                var values = [];
                values.push(1);
                var size = values.length;
                var capacity = Array.withCapacity(iterations);
                capacity.sort();
                return size;
            }
            """;
        var service = CreateService();

        Assert.Equal(
            "aurora-builtin:/HashMap.as",
            service.GetDefinition("test.as", source, PositionOf(source, "set"))!.Path);
        Assert.Equal(
            "aurora-builtin:/String.as",
            service.GetDefinition("test.as", source, PositionOf(source, "match"))!.Path);
        Assert.Equal(
            "aurora-builtin:/Regex.as",
            service.GetDefinition("test.as", source, PositionOf(source, "test"))!.Path);
        Assert.Equal(
            "aurora-builtin:/Array.as",
            service.GetDefinition("test.as", source, PositionOf(source, "push"))!.Path);
        Assert.Equal(
            "aurora-builtin:/Array.as",
            service.GetDefinition("test.as", source, PositionOfLast(source, "length"))!.Path);
        Assert.Equal(
            "aurora-builtin:/Array.as",
            service.GetDefinition("test.as", source, PositionOf(source, "sort"))!.Path);
    }

    [Fact]
    public void BuiltinDocumentIncludesConstructorSignatures()
    {
        var service = CreateService();

        var document = service.GetBuiltinDocument("aurora-builtin:/Path.as");

        Assert.NotNull(document);
        Assert.Contains("constructor(String | Path root = null, ...String | Path segments)", document.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltinDocumentRendersNullableParametersAsDefaultValues()
    {
        var service = CreateService();

        var document = service.GetBuiltinDocument("aurora-builtin:/Date.as");

        Assert.NotNull(document);
        Assert.Contains("func toString(String format = null) String;", document!.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("| Null format", document.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltinDocumentAlignsMemberDocumentationWithMembers()
    {
        var service = CreateService();

        var document = service.GetBuiltinDocument("aurora-builtin:/Date.as");

        Assert.NotNull(document);
        Assert.Contains("    /**\n     * ", document!.Text, StringComparison.Ordinal);
        Assert.Contains("\n     */\n    const Number year;", document.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesBuiltinFunctionTypeReferenceToVirtualDocument()
    {
        var service = CreateService();
        var arrayDocument = service.GetBuiltinDocument("aurora-builtin:/Array.as");
        Assert.NotNull(arrayDocument);
        var position = PositionOf(arrayDocument!.Text, "ArrayMapCallback");

        var definition = service.GetDefinition(arrayDocument.Uri, position);

        Assert.NotNull(definition);
        Assert.Equal("aurora-builtin:/ArrayMapCallback.as", definition!.Path);
        var functionDocument = service.GetBuiltinDocument(definition.Path);
        Assert.NotNull(functionDocument);
        Assert.Contains(
            "declare type ArrayMapCallback(Object value, Number index) Object;",
            functionDocument!.Text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltinDefinitionDoesNotOverrideLocalShadow()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            export func run() {
                const Math = { abs: 1 };
                return Math.abs;
            }
            """;
        var service = CreateService();

        var definition = service.GetDefinition(mainPath, main, PositionOfLast(main, "Math"));

        Assert.NotNull(definition);
        Assert.Equal(ScriptPath.NormalizeFullPath(mainPath), definition!.Path);
        Assert.Equal(2, definition.Range.Start.Line);
    }

    [Fact]
    public void LightweightBuiltinFallbackDoesNotOverrideLocalShadow()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            export func run() {
                const String = { fromCharCode: 1 };
                return String.fromCharCode(65);
            }
            @
            """;
        var service = CreateService();

        var stringDefinition = service.GetDefinition(mainPath, main, PositionOfLast(main, "String"));
        var memberDefinition = service.GetDefinition(mainPath, main, PositionOf(main, "fromCharCode"));

        Assert.Null(stringDefinition);
        Assert.Null(memberDefinition);
    }

    [Fact]
    public void LightweightBuiltinFallbackDoesNotTreatMemberNameAsGlobal()
    {
        var mainPath = Path.Combine(_root, "main.as");
        var main =
            """
            @module(MAIN);
            export func run() {
                return value.String;
            }
            @
            """;
        var service = CreateService();

        var definition = service.GetDefinition(mainPath, main, PositionOf(main, "String"));

        Assert.Null(definition);
    }

    [Fact]
    public void ResolvesProjectGlobalDeclarationDefinitionsAndRespectsShadowing()
    {
        var service = new AuroraLanguageService(new AuroraLanguageServiceOptions(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()))
        {
            BaseDirectory = _root
        });
        var mainPath = Path.Combine(_root, "main.as");
        var globalsPath = Path.Combine(_root, "globals.as");
        var main =
            """
            @module(MAIN);
            export func run() {
                INPUT_NUMBER("title", "label", "number", null);
                console.log(global.APP_VERSION);
                {
                    var INPUT_NUMBER = console.log;
                    INPUT_NUMBER("local");
                    var global = {};
                    console.log(global.APP_VERSION);
                }
            }
            """;
        var globals =
            """
            @global();
            declare const APP_VERSION;
            declare func INPUT_NUMBER(title, label, type, callback);
            """;
        service.OpenOrUpdateDocument(mainPath, main);
        service.OpenOrUpdateDocument(globalsPath, globals);

        var callDefinition = service.GetDefinition(mainPath, PositionOf(main, "INPUT_NUMBER"));
        var memberDefinition = service.GetDefinition(mainPath, PositionOf(main, "APP_VERSION"));
        var shadowedCallDefinition = service.GetDefinition(mainPath, PositionOfLast(main, "INPUT_NUMBER"));
        var shadowedMemberDefinition = service.GetDefinition(mainPath, PositionOfLast(main, "APP_VERSION"));

        Assert.NotNull(callDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(globalsPath), ScriptPath.NormalizeFullPath(callDefinition!.Path));
        Assert.Equal(PositionOf(globals, "INPUT_NUMBER"), callDefinition.Range.Start);
        Assert.NotNull(memberDefinition);
        Assert.Equal(ScriptPath.NormalizeFullPath(globalsPath), ScriptPath.NormalizeFullPath(memberDefinition!.Path));
        Assert.Equal(PositionOf(globals, "APP_VERSION"), memberDefinition.Range.Start);
        Assert.NotEqual(ScriptPath.NormalizeFullPath(globalsPath), shadowedCallDefinition == null ? null : ScriptPath.NormalizeFullPath(shadowedCallDefinition.Path));
        Assert.Null(shadowedMemberDefinition);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static AuroraLanguageService CreateService()
    {
        return new AuroraLanguageService(BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
    }

    private static TextPosition PositionOf(string source, string needle)
    {
        return PositionAtOffset(source, source.IndexOf(needle, StringComparison.Ordinal));
    }

    private static TextPosition PositionOfLast(string source, string needle)
    {
        return PositionAtOffset(source, source.LastIndexOf(needle, StringComparison.Ordinal));
    }

    private static string FindRepositoryFile(params string[] segments)
    {
        var directory = AppContext.BaseDirectory;
        for (var i = 0; i < 10; i++)
        {
            var parts = new string[segments.Length + 1];
            parts[0] = directory;
            Array.Copy(segments, 0, parts, 1, segments.Length);
            var candidate = Path.GetFullPath(Path.Combine(parts));
            if (File.Exists(candidate))
            {
                return candidate;
            }

            var parent = Directory.GetParent(directory);
            if (parent == null)
            {
                break;
            }

            directory = parent.FullName;
        }

        throw new FileNotFoundException("Repository file was not found from test output path.", Path.Combine(segments));
    }

    private static TextPosition PositionAtOffset(string source, int offset)
    {
        Assert.True(offset >= 0);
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

    private sealed class InMemoryResolver : IScriptSourceResolver
    {
        private readonly string _baseDirectory;
        private readonly IReadOnlyDictionary<string, string> _sources;

        public InMemoryResolver(string baseDirectory, IReadOnlyDictionary<string, string> sources)
        {
            _baseDirectory = ScriptPath.NormalizeBaseDirectory(baseDirectory);
            _sources = sources;
        }

        public string Root => _baseDirectory;

        public ValueTask<ScriptSourceReference?> ResolveAsync(
            ScriptSourceReference? importer,
            string requestedPath,
            ScriptResolveContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var currentSourcePath = ResolveCurrentPath(importer);
            var currentDirectory = importer == null ? _baseDirectory : ScriptPath.GetDirectoryName(currentSourcePath);
            var fullPath = ScriptPath.EnsureExtension(ScriptPath.Combine(currentDirectory, requestedPath), context.Extension);
            if (!ScriptPath.IsWithinNormalizedRoot(_baseDirectory, fullPath))
            {
                return new ValueTask<ScriptSourceReference?>((ScriptSourceReference?)null);
            }

            if (!_sources.ContainsKey(fullPath))
            {
                return new ValueTask<ScriptSourceReference?>((ScriptSourceReference?)null);
            }

            return new ValueTask<ScriptSourceReference?>(new ScriptSourceReference(_baseDirectory, fullPath));
        }

        public ValueTask<ScriptSource> GetSourceAsync(
            ScriptSourceReference source,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ScriptPath.IsWithinNormalizedRoot(_baseDirectory, source.FullPath))
            {
                throw new FileNotFoundException("Script source not found.", source.FullPath);
            }

            if (!_sources.TryGetValue(source.FullPath, out var text))
            {
                throw new FileNotFoundException("Script source not found.", source.FullPath);
            }

            return new ValueTask<ScriptSource>(new MemorySource(source.BaseDirectory, source.FullPath, text));
        }

        public async IAsyncEnumerable<ScriptSource> GetAllSourcesAsync(
            ScriptSourceQuery query,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var pair in _sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return new MemorySource(_baseDirectory, pair.Key, pair.Value);
            }
        }

        private string ResolveCurrentPath(ScriptSourceReference? importer)
        {
            if (importer == null)
            {
                return _baseDirectory;
            }

            return importer.Value.FullPath;
        }
    }
}
