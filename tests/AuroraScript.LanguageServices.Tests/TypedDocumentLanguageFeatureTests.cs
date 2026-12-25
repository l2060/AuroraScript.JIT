using AuroraScript.LanguageServices.Diagnostics;
using AuroraScript.LanguageServices.Builtins;
using AuroraScript.LanguageServices.Features.Completion;
using AuroraScript.LanguageServices.Text;
using AuroraScript.LanguageServices.Features.SemanticTokens;
using System;
using System.IO;
using Xunit;

namespace AuroraScript.LanguageServices.Tests;

public sealed class TypedDocumentLanguageFeatureTests
{
    [Fact]
    public void VariableAnnotationsUseTypeTokensAndAllowUntypedNeighbors()
    {
        const string source = "var Number rate = 1.5; func f(v) { const String text = v; var x = rate; return text; }";
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        Assert.Empty(service.GetDiagnostics("main.as", source));
        var result = service.GetSemanticTokens("main.as", source);
        AssertToken(source, result, "Number", AuroraSemanticTokenTypes.Type);
        AssertToken(source, result, "String", AuroraSemanticTokenTypes.Type);
        AssertToken(source, result, "rate", AuroraSemanticTokenTypes.Variable);
        Assert.Contains("var Number rate", service.GetHover("main.as", source, PositionOf(source, "rate ="))!.Contents);
        Assert.Contains("const String text", service.GetHover("main.as", source, PositionOf(source, "text ="))!.Contents);
        Assert.Contains("var Number rate", service.GetHover("main.as", source, PositionOf(source, "rate;"))!.Contents);
        Assert.Contains("const String text", service.GetHover("main.as", source, PositionOf(source, "text;"))!.Contents);
    }

    [Fact]
    public void TypedModuleBindingsProvideMembersAndLoopDeclarationsShowTheirContracts()
    {
        const string source = """
            const Array values = [];
            func f() {
                values.push(1);
                for (var Number item in values) { var Number n = item; }
            }
            """;
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        var items = service.GetCompletions("main.as", source, PositionAfter(source, "values.")).Items;
        Assert.Contains(items, item => item.Label == "push");
        Assert.Contains("var Number item", service.GetHover("main.as", source, PositionOf(source, "item in"))!.Contents);
        Assert.Contains("var Number n", service.GetHover("main.as", source, PositionOf(source, "n ="))!.Contents);
    }

    [Fact]
    public void TypeAssertionsAndTypedParametersUseSemanticTokens()
    {
        const string source =
            "export func convert(Number value) { return value as Number; }";
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));

        Assert.Empty(service.GetDiagnostics("main.as", source));
        var result = service.GetSemanticTokens("main.as", source);

        AssertToken(source, result, "as", AuroraSemanticTokenTypes.Keyword);
        AssertToken(source, result, "Number", AuroraSemanticTokenTypes.Type);
    }

    [Fact]
    public void TypedParameterAndAssertionTypesResolveToBuiltinTypes()
    {
        const string source =
            "// Adds a scalar to the first packed element.\n" +
            "export func add(Number value, Float64Array items) {\n" +
            "\tvar buffer = items as Float64Array;\n" +
            "\treturn value + buffer[0];\n" +
            "}\n";
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));

        Assert.Empty(service.GetDiagnostics("main.as", source));

        var parameterTypeHover = service.GetHover("main.as", source, PositionOf(source, "Number value"));
        Assert.NotNull(parameterTypeHover);
        Assert.Contains("Number", parameterTypeHover!.Contents, StringComparison.Ordinal);

        var packedTypeHover = service.GetHover("main.as", source, PositionOf(source, "Float64Array items"));
        Assert.NotNull(packedTypeHover);
        Assert.Contains("Float64Array", packedTypeHover!.Contents, StringComparison.Ordinal);

        var assertionTypeHover = service.GetHover("main.as", source, PositionOf(source, "Float64Array;"));
        Assert.NotNull(assertionTypeHover);
        Assert.Contains("Float64Array", assertionTypeHover!.Contents, StringComparison.Ordinal);

        Assert.NotNull(service.GetDefinition("main.as", source, PositionOf(source, "Number value")));
        Assert.NotNull(service.GetDefinition("main.as", source, PositionOf(source, "Float64Array;")));

        var functionHover = service.GetHover("main.as", source, PositionOf(source, "add("));
        Assert.NotNull(functionHover);
        Assert.Contains(
            "func add(Number value, Float64Array items)",
            functionHover!.Contents,
            StringComparison.Ordinal);
    }

    [Fact]
    public void StructuralTypesProvideSemanticTokensHoverAndDefinitions()
    {
        const string source =
            "export type Point {\n" +
            "    Number x;\n" +
            "    Number y;\n" +
            "}\n" +
            "// Creates a point.\n" +
            "export func make(Number x, Number y) Point {\n" +
            "    return new Point { x: x, y: y };\n" +
            "}\n" +
            "export func accept(Point value) {\n" +
            "    return value as Point;\n" +
            "}\n";
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));

        Assert.Empty(service.GetDiagnostics("main.as", source));
        var tokens = service.GetSemanticTokens("main.as", source);
        AssertToken(source, tokens, "Point", AuroraSemanticTokenTypes.Type);
        AssertToken(source, tokens, "x", AuroraSemanticTokenTypes.Property);

        var returnType = PositionOf(source, "Point {\n    return");
        var hover = service.GetHover("main.as", source, returnType);
        Assert.NotNull(hover);
        Assert.Contains("type Point", hover!.Contents, StringComparison.Ordinal);
        Assert.NotNull(service.GetDefinition("main.as", source, returnType));

        var functionHover = service.GetHover(
            "main.as",
            source,
            PositionOf(source, "make("));
        Assert.NotNull(functionHover);
        Assert.Contains(
            "func make(Number x, Number y) Point",
            functionHover!.Contents,
            StringComparison.Ordinal);
    }

    [Fact]
    public void InlineMethodsExposeTheirContractSignaturesAndDefinitions()
    {
        const string source = """
            type Task {
                func method(Number id) void;
            }
            export func run(Task t) { t.method(1); }
            """;
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        var position = PositionAfter(source, "t.");
        var items = service.GetCompletions("main.as", source, position).Items;
        Assert.Contains(items, item => item.Label == "method" && item.Kind == CompletionItemKind.Method &&
            item.Detail == "func method(Number id) void");
        Assert.Contains("func method(Number id) void", service.GetHover("main.as", source, position)!.Contents);
        Assert.Equal("func method(Number id) void",
            service.GetSignatureHelp("main.as", source, PositionAfter(source, "t.method("))?.Signatures[0].Label);
        Assert.Equal(PositionOf(source, "method(Number").Line,
            service.GetDefinition("main.as", source, position)!.Range.Start.Line);
    }

    [Fact]
    public void ShapeFieldsProvideHoverDefinitionAndCompletions()
    {
        const string source =
            "export type Point {\n" +
            "    Number x;\n" +
            "    Number y;\n" +
            "}\n" +
            "export type Rect {\n" +
            "    Point origin;\n" +
            "    Number width;\n" +
            "}\n" +
            "export func add(Point p) Number {\n" +
            "    return p.x + p.y;\n" +
            "}\n" +
            "export func left(Rect rect) Number {\n" +
            "    return rect.origin.x + rect.width;\n" +
            "}\n";
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));

        var fieldHover = service.GetHover("main.as", source, PositionAfter(source, "return p."));
        Assert.NotNull(fieldHover);
        Assert.Contains("Number x", fieldHover!.Contents, StringComparison.Ordinal);

        var nestedHover = service.GetHover(
            "main.as",
            source,
            PositionAfter(source, "rect.origin."));
        Assert.NotNull(nestedHover);
        Assert.Contains("Number x", nestedHover!.Contents, StringComparison.Ordinal);

        var originHover = service.GetHover("main.as", source, PositionAfter(source, "rect."));
        Assert.NotNull(originHover);
        Assert.Contains("Point origin", originHover!.Contents, StringComparison.Ordinal);

        var definition = service.GetDefinition("main.as", source, PositionAfter(source, "return p."));
        Assert.NotNull(definition);
        Assert.Equal(
            PositionOf(source, "Number x;").Line,
            definition!.Range.Start.Line);

        var nestedDefinition = service.GetDefinition(
            "main.as",
            source,
            PositionAfter(source, "rect.origin."));
        Assert.NotNull(nestedDefinition);
        Assert.Equal(
            PositionOf(source, "Number x;").Line,
            nestedDefinition!.Range.Start.Line);

        var pointCompletions = service.GetCompletions(
            "main.as",
            source,
            PositionAfter(source, "return p."));
        Assert.Contains(pointCompletions.Items, item => item.Label == "x" && item.Kind == CompletionItemKind.Property);
        Assert.Contains(pointCompletions.Items, item => item.Label == "y");
        Assert.DoesNotContain(pointCompletions.Items, item => item.Label == "Math");

        var originCompletions = service.GetCompletions(
            "main.as",
            source,
            PositionAfter(source, "return rect.origin."));
        Assert.Contains(originCompletions.Items, item => item.Label == "x");
        Assert.Contains(originCompletions.Items, item => item.Label == "y");
        Assert.DoesNotContain(originCompletions.Items, item => item.Label == "width");
    }

    [Fact]
    public void ReturnedCustomTypesProvideMemberCompletions()
    {
        const string source =
            "export type Point {\n" +
            "    Number x;\n" +
            "    Number y;\n" +
            "}\n" +
            "export func make(Number x, Number y) Point {\n" +
            "    return { x: x, y: y };\n" +
            "}\n" +
            "export func run() {\n" +
            "    var p = make(1, 2);\n" +
            "    return p.\n" +
            "}\n";
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));

        var completions = service.GetCompletions("main.as", source, PositionAfter(source, "return p."));
        Assert.Contains(completions.Items, item => item.Label == "x");
        Assert.Contains(completions.Items, item => item.Label == "y");
        Assert.DoesNotContain(completions.Items, item => item.Label == "Math");
    }

    [Fact]
    public void InfersExportedTypesForModuleVariablesAndLocalFunctionResults()
    {
        const string source =
            """
            export type Point {
                Number x;
                Number y;
            }
            func make() Point {
                return { x: 1, y: 2 };
            }
            var modulePoint = make();
            export func run() Number {
                func localMake() Point {
                    return { x: 3, y: 4 };
                }
                var localPoint = localMake();
                return modulePoint.x + localPoint.y;
            }
            """;
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));

        var moduleHover = service.GetHover(
            "main.as",
            source,
            PositionOf(source, "modulePoint.x") with
            {
                Character = PositionOf(source, "modulePoint.x").Character + "modulePoint.".Length
            });
        Assert.NotNull(moduleHover);
        Assert.Contains("Number x", moduleHover!.Contents, StringComparison.Ordinal);

        var localHover = service.GetHover(
            "main.as",
            source,
            PositionOf(source, "localPoint.y") with
            {
                Character = PositionOf(source, "localPoint.y").Character + "localPoint.".Length
            });
        Assert.NotNull(localHover);
        Assert.Contains("Number y", localHover!.Contents, StringComparison.Ordinal);
    }

    [Fact]
    public void QualifiedImportedTypesProvideHoverAndDefinition()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "aurora-type-index-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var modelsPath = Path.Combine(root, "models.as");
            var mainPath = Path.Combine(root, "main.as");
            const string models =
                "export type Point { Number x; Number y; }\n" +
                "export func make() Point { return { x: 1, y: 2 }; }\n" +
                "export func text() String { return \"abc\"; }\n";
            const string main =
                "import models from './models';\n" +
                "export func add(models.Point p) Number {\n" +
                "    return p.x + p.y;\n" +
                "}\n" +
                "export func inferred() Number {\n" +
                "    var factoryPoint = models.make();\n" +
                "    return factoryPoint.x;\n" +
                "}\n" +
                "export func importedBuiltin() String {\n" +
                "    var text = models.text();\n" +
                "    return text.replace(\"a\", \"b\");\n" +
                "}\n";
            File.WriteAllText(modelsPath, models);

            var service = new AuroraLanguageService(
                new AuroraLanguageServiceOptions(
                    BuiltinApiLoader.LoadFromFile(
                        BuiltinApiCatalogTests.GetRuntimeApiPath()))
                {
                    BaseDirectory = root,
                    IndexWorkspaceFiles = true
                });
            service.OpenOrUpdateDocument(modelsPath, models);
            service.OpenOrUpdateDocument(mainPath, main);

            var pointPosition = PositionOf(main, "Point p");
            var hover = service.GetHover(mainPath, pointPosition);
            Assert.NotNull(hover);
            Assert.Contains("export type Point", hover!.Contents, StringComparison.Ordinal);

            var definition = service.GetDefinition(mainPath, pointPosition);
            Assert.NotNull(definition);
            Assert.Equal(
                Path.GetFullPath(modelsPath),
                Path.GetFullPath(definition!.Path));

            var qualifierDefinition = service.GetDefinition(
                mainPath,
                PositionOf(main, "models.Point"));
            Assert.NotNull(qualifierDefinition);
            Assert.Equal(
                Path.GetFullPath(mainPath),
                Path.GetFullPath(qualifierDefinition!.Path));

            var fieldHover = service.GetHover(mainPath, PositionAfter(main, "return p."));
            Assert.NotNull(fieldHover);
            Assert.Contains("Number x", fieldHover!.Contents, StringComparison.Ordinal);

            var fieldCompletions = service.GetCompletions(
                mainPath,
                PositionAfter(main, "return p."));
            Assert.Contains(fieldCompletions.Items, item => item.Label == "x");
            Assert.Contains(fieldCompletions.Items, item => item.Label == "y");

            var inferredHover = service.GetHover(
                mainPath,
                PositionOf(main, "factoryPoint.x") with
                {
                    Character = PositionOf(main, "factoryPoint.x").Character + "factoryPoint.".Length
                });
            Assert.NotNull(inferredHover);
            Assert.Contains("Number x", inferredHover!.Contents, StringComparison.Ordinal);

            var inferredDefinition = service.GetDefinition(
                mainPath,
                PositionOf(main, "factoryPoint.x") with
                {
                    Character = PositionOf(main, "factoryPoint.x").Character + "factoryPoint.".Length
                });
            Assert.NotNull(inferredDefinition);
            Assert.Equal(Path.GetFullPath(modelsPath), Path.GetFullPath(inferredDefinition!.Path));

            var builtinHover = service.GetHover(mainPath, PositionOf(main, "replace"));
            Assert.NotNull(builtinHover);
            Assert.Contains("func replace(", builtinHover!.Contents, StringComparison.Ordinal);

            var builtinDefinition = service.GetDefinition(
                mainPath,
                PositionOf(main, "replace"));
            Assert.NotNull(builtinDefinition);
            Assert.Equal("aurora-builtin:/String.as", builtinDefinition!.Path);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("first arr[0]", "Number")]
    [InlineData("first arr [0]", "Number")]
    [InlineData("first (arr[0])", "Number")]
    [InlineData("result (value - 1)", "Number")]
    [InlineData("point (make(value))", "Vec2")]
    [InlineData("first arr /* kept */ [0]", "Number")]
    [InlineData("first flags[1]", "Boolean")]
    [InlineData("first ids[0]", "uint64")]
    [InlineData("first words[0]", "String")]
    [InlineData("result value - 1", "Number")]
    [InlineData("result value-1", "Number")]
    [InlineData("result dynamicValue - 1", "Number")]
    [InlineData("point make(value)", "Vec2")]
    public void AmbiguousMembersPreferAnExplicitTypeAndBothEditsReparse(string member, string expectedType)
    {
        var service = new AuroraLanguageService(BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        var source = "type Vec2 { Number x; Number y; } func make(Number n) Vec2 { return tdoc Vec2 { x n, y n }; } " +
            "func f(Int32Array arr, Number value, BooleanArray flags, UInt64Array ids, dynamicValue) { " +
            "var words = ['hello']; return tdoc { readonly " + member + " }; }";
        var diagnostic = Assert.Single(service.GetDiagnostics("a.as", source));
        Assert.Equal("AS2109", diagnostic.Code);
        Assert.Equal(LanguageDiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(2, diagnostic.QuickFixes.Count);
        Assert.True(diagnostic.QuickFixes[0].IsPreferred);
        Assert.Equal(expectedType + " ", diagnostic.QuickFixes[0].Edit.NewText);
        Assert.Equal("\"" + member.Split(' ')[0] + "\"", diagnostic.QuickFixes[1].Edit.NewText);
        foreach (var fix in diagnostic.QuickFixes)
        {
            var edit = fix.Edit;
            Assert.Equal(source.IndexOf(member, StringComparison.Ordinal), edit.Range.Start.Character);
            var edited = source[..edit.Range.Start.Character] + edit.NewText + source[edit.Range.End.Character..];
            Assert.Empty(service.GetDiagnostics("a.as", edited));
        }
    }

    [Fact]
    public void UnresolvedValuesDoNotInventATypeAndUnambiguousMembersStayQuiet()
    {
        var service = new AuroraLanguageService(BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        const string source = """
            func getScore() Number { return 1; }
            func f(arr, Number value) {
                return tdoc {
                    first arr[0], Number result value - 1, Number n -1, Int32Array data [1],
                    score getScore(), multi sum(1, 2), direct value, next value + 1,
                    "String" value - 1, "quoted name" arr[0], nested { Number next arr[0] }
                };
            }
            """;
        var diagnostic = Assert.Single(service.GetDiagnostics("a.as", source));
        Assert.Equal("AS2109", diagnostic.Code);
        Assert.Equal("\"first\"", Assert.Single(diagnostic.QuickFixes).Edit.NewText);
        Assert.Empty(service.GetDiagnostics("file.tdoc", "Object { Int32Array data [1], Number n -1 }"));
        Assert.Equal("AS2109", Assert.Single(service.GetDiagnostics("a.as",
            "type Foo { Number result; } func f(Number n) { return tdoc Foo { result n-1 }; }")).Code);
    }

    [Fact]
    public void VisibleVariablesDoNotChangeValidDeclarations()
    {
        using var service = new AuroraLanguageService(BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        const string source = "func f(Number value, Array arr) { return tdoc { Number value - 1, Int32Array arr[0] }; }";
        Assert.Empty(service.GetDiagnostics("a.as", source));
    }

    [Theory]
    [InlineData("arr[0]")]
    [InlineData("arr [0]")]
    [InlineData("arr  /* gap */ [0]")]
    [InlineData("arr\n[0]")]
    public void SpacingNeverChangesInvalidTypeColorOrDiagnostic(string index)
    {
        using var service = new AuroraLanguageService(BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        var source = "func f(Int32Array arr) { return tdoc { first " + index + ", Number next arr[1] }; }";
        Assert.False(service.ParseText("a.as", source).Success);
        var error = Assert.Single(service.GetDiagnostics("a.as", source));
        Assert.Equal("AS2109", error.Code);
        Assert.Equal(LanguageDiagnosticSeverity.Error, error.Severity);
        Assert.Equal(PositionOf(source, "first"), error.Range.Start);
        Assert.Equal(PositionAfter(source, "first"), error.Range.End);
        var tokens = service.GetSemanticTokens("a.as", source);
        AssertToken(source, tokens, "first", AuroraSemanticTokenTypes.Type);
        AssertToken(source, tokens, "next", AuroraSemanticTokenTypes.MapKey);
    }

    [Fact]
    public void MultipleAmbiguitiesInOneDocumentGetIndependentEdits()
    {
        using var service = new AuroraLanguageService(BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        const string source = "func f(Number value) { var array = [0,1]; return tdoc { Player array [0], first array[1], result value - 1 }; }";
        var errors = service.GetDiagnostics("a.as", source);
        Assert.Equal(3, errors.Count);
        Assert.All(errors, error =>
        {
            Assert.Equal("AS2109", error.Code);
            Assert.Equal(LanguageDiagnosticSeverity.Error, error.Severity);
            Assert.Equal(2, error.QuickFixes.Count);
            Assert.True(error.QuickFixes[0].IsPreferred);
        });
        Assert.Equal("int32 ", errors[0].QuickFixes[0].Edit.NewText);
        Assert.Equal("\"Player\"", errors[0].QuickFixes[1].Edit.NewText);
        var edited = source;
        for (var i = errors.Count - 1; i >= 0; i--)
        {
            var edit = errors[i].QuickFixes[0].Edit;
            edited = edited.Insert(edit.Range.Start.Character, edit.NewText);
        }
        Assert.Empty(service.GetDiagnostics("a.as", edited));
    }

    [Fact]
    public void InvalidTypedShapePointsAtTheAmbiguousPrefix()
    {
        using var service = new AuroraLanguageService(BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        const string source = "func f(Int32Array arr) { return tdoc { Number arr[0] }; }";
        var diagnostic = Assert.Single(service.GetDiagnostics("a.as", source));
        Assert.Equal("AS2110", diagnostic.Code);
        Assert.Contains("explicit type", diagnostic.Message);
        Assert.Equal(2, diagnostic.QuickFixes.Count);
        Assert.True(diagnostic.QuickFixes[0].IsPreferred);
        Assert.Equal("Number ", diagnostic.QuickFixes[0].Edit.NewText);
        var edit = diagnostic.QuickFixes[1].Edit;
        Assert.Equal("\"Number\"", edit.NewText);
        Assert.Empty(service.GetDiagnostics("a.as", source[..edit.Range.Start.Character] +
            edit.NewText + source[edit.Range.End.Character..]));
        Assert.Empty(service.GetDiagnostics("a.as", source.Insert(edit.Range.Start.Character, "Number ")));
        var unknown = Assert.Single(service.GetDiagnostics("a.as", source.Replace("Int32Array arr", "arr")));
        Assert.Equal(edit.NewText, Assert.Single(unknown.QuickFixes).Edit.NewText);
    }

    [Fact]
    public void PreferredTypeCanComeFromAHostFunctionContract()
    {
        using var service = new AuroraLanguageService(BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        service.OpenOrUpdateDocument("host.global.as", "@global(); declare type Vector { Number x; } declare func point(Number n) Vector;");
        const string source = "func f(Number n) { return tdoc { position point(n) }; }";
        service.OpenOrUpdateDocument("main.as", source);
        var diagnostic = Assert.Single(service.GetDiagnostics("main.as"));
        var fix = diagnostic.QuickFixes[0];
        Assert.True(fix.IsPreferred);
        Assert.Equal("Vector ", fix.Edit.NewText);
        service.OpenOrUpdateDocument("main.as", source.Insert(fix.Edit.Range.Start.Character, fix.Edit.NewText));
        Assert.Empty(service.GetDiagnostics("main.as"));
    }

    [Fact]
    public void AmbientTypesDetermineWhetherADeclarationIsValid()
    {
        using var service = new AuroraLanguageService(BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        const string source = "func f(Array values) { var d = tdoc { Vector point [1] }; return d.point; }";
        service.OpenOrUpdateDocument("main.as", source);
        Assert.Equal("AS2109", Assert.Single(service.GetDiagnostics("main.as")).Code);
        service.OpenOrUpdateDocument("host.global.as", "@global(); declare type Vector { Number x; }");
        Assert.Empty(service.GetDiagnostics("main.as"));
        AssertToken(source, service.GetSemanticTokens("main.as"), "Vector", AuroraSemanticTokenTypes.Type);
        Assert.Contains("Vector", service.GetHover("main.as", PositionAfter(source, "return d."))!.Contents);
        service.OpenOrUpdateDocument("host.global.as", "@global();");
        Assert.Equal("AS2109", Assert.Single(service.GetDiagnostics("main.as")).Code);
    }

    [Fact]
    public void ScriptDocumentsResolveNamedAndInferredFields()
    {
        const string source = """
            type Point { Number x; Number y; }
            func make(Number n) {
                var p = tdoc Point { x n, y n + 1 };
                var record = tdoc Object { readonly String label "hello", point p };
                return [p.x, record.label, record.point.y];
            }
            """;
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        Assert.Empty(service.GetDiagnostics("main.as", source));
        Assert.Contains("Number x", service.GetHover("main.as", source, PositionAfter(source, "[p."))!.Contents);
        Assert.Contains("String label", service.GetHover("main.as", source, PositionAfter(source, "record."))!.Contents);
        Assert.Contains("Number y", service.GetHover("main.as", source, PositionAfter(source, "record.point."))!.Contents);
        Assert.Contains(service.GetCompletions("main.as", source, PositionAfter(source, "record.")).Items,
            item => item.Label == "point" && item.Detail == "Point");
        Assert.NotNull(service.GetDefinition("main.as", source, PositionAfter(source, "tdoc ")));
        Assert.NotEmpty(service.GetDiagnostics("main.as", "var d = tdoc Object { x $(v) };"));
        Assert.Contains(service.GetDiagnostics("main.as", "var d = tdoc { Number x 'bad' };"),
            diagnostic => diagnostic.Severity == LanguageDiagnosticSeverity.Error);
        Assert.Contains(service.GetDiagnostics("main.as", "type A { Number x; } var d = tdoc A { x false };"),
            diagnostic => diagnostic.Code == "AS2108");
    }

    [Theory]
    [InlineData("Object { x = 1 }")]
    [InlineData("Object { x = foo() }")]
    [InlineData("Object { x [foo(), 2] }")]
    [InlineData("Object { x (3) }")]
    public void StandaloneTDocRejectsScriptExpressions(string text)
    {
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        Assert.NotEmpty(service.GetDiagnostics("config.tdoc", text));
    }

    [Fact]
    public void StandaloneTDocDocumentsUseTDocParserAndSemanticTokens()
    {
        const string source =
            "Object { readonly String id \"UX01\", tags [String \"system\", Number 4], " +
            "Object nested { Boolean enabled true, }, }";
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));

        Assert.Empty(service.GetDiagnostics("config.tdoc", source));
        var result = service.GetSemanticTokens("config.tdoc", source);

        AssertToken(source, result, "Object", AuroraSemanticTokenTypes.Type);
        AssertToken(source, result, "String", AuroraSemanticTokenTypes.Type);
        AssertToken(source, result, "Number", AuroraSemanticTokenTypes.Type);
        AssertToken(source, result, "readonly", AuroraSemanticTokenTypes.Keyword);
        AssertToken(source, result, "id", AuroraSemanticTokenTypes.MapKey);
        AssertToken(source, result, "tags", AuroraSemanticTokenTypes.MapKey);
        AssertToken(source, result, "nested", AuroraSemanticTokenTypes.MapKey);
        AssertToken(source, result, "enabled", AuroraSemanticTokenTypes.MapKey);
        AssertToken(source, result, "\"UX01\"", AuroraSemanticTokenTypes.String);
        AssertToken(source, result, "4", AuroraSemanticTokenTypes.Number);
    }

    [Fact]
    public void StandaloneTDocDocumentsRejectScriptInterpolation()
    {
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));

        var diagnostics = service.GetDiagnostics("config.tdoc", "Object { id $(value) }");

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("Standalone TDoc", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfigNativeMembersAndInt64ValuesHaveSemanticColors()
    {
        const string source = """
            Object {
                Vec2 vec { x 1000, y 2000 }, // native type
                numbers { Int64 i64 9007199254740993, UInt64 ui64 9807199254740993 }
            }
            """;
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));
        Assert.Empty(service.GetDiagnostics("config.tdoc", source));
        var result = service.GetSemanticTokens("config.tdoc", source);
        foreach (var name in new[] { "Object", "Vec2", "Int64", "UInt64" })
        {
            AssertToken(source, result, name, AuroraSemanticTokenTypes.Type);
        }
        foreach (var name in new[] { "vec", "numbers", "i64", "ui64", "x", "y" })
        {
            AssertToken(source, result, name, AuroraSemanticTokenTypes.MapKey);
        }
        AssertToken(source, result, "9007199254740993", AuroraSemanticTokenTypes.Number);
        AssertToken(source, result, "9807199254740993", AuroraSemanticTokenTypes.Number);
    }

    [Fact]
    public void StandaloneTDocDiagnosticsCoverBuiltinShapesRangesDatesAndScientificNotation()
    {
        var service = new AuroraLanguageService(
            BuiltinApiLoader.LoadFromFile(BuiltinApiCatalogTests.GetRuntimeApiPath()));

        const string valid =
            "Object { String \"display name\" \"Aurora\", Float64Array values [-2.5e2, 1e3], User user { name \"Hanks\" }, }";
        Assert.Empty(service.GetDiagnostics("config.tdoc", valid));

        var range = Assert.Single(service.GetDiagnostics(
            "config.tdoc",
            "Object { UInt8Array bytes [0, 256] }"));
        Assert.Contains("$.bytes[1]", range.Message, StringComparison.Ordinal);

        var shape = Assert.Single(service.GetDiagnostics(
            "config.tdoc",
            "Object { String name 42 }"));
        Assert.Contains("$.name", shape.Message, StringComparison.Ordinal);

        var date = Assert.Single(service.GetDiagnostics(
            "config.tdoc",
            "Object { Date createdAt \"2026-08-19 21:08:07 123\" }"));
        Assert.Contains("$.createdAt", date.Message, StringComparison.Ordinal);
        Assert.Contains("DateTimeFormat", date.Message, StringComparison.Ordinal);
    }

    private static TextPosition PositionOf(string source, string text)
    {
        var offset = source.IndexOf(text, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Source does not contain '{text}'.");
        return PositionAtOffset(source, offset);
    }

    private static TextPosition PositionAfter(string source, string text)
    {
        var offset = source.IndexOf(text, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Source does not contain '{text}'.");
        return PositionAtOffset(source, offset + text.Length);
    }

    private static TextPosition PositionAtOffset(string source, int offset)
    {
        var line = 0;
        var character = 0;
        for (var i = 0; i < offset; i++)
        {
            if (source[i] == '\n')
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

    private static void AssertToken(string source, SemanticTokensResult result, string text, int type)
    {
        Assert.Contains(result.Tokens, token =>
            token.Type == type &&
            TokenText(source, token) == text);
    }

    private static string TokenText(string source, SemanticToken token)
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

        return offset + token.Length <= source.Length
            ? source.Substring(offset, token.Length)
            : string.Empty;
    }
}
