using AuroraScript.Compiler;
using AuroraScript.Compiler.Analyzer;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Syntax;
using AuroraScript.Core;
using AuroraScript.LanguageServices.Builtins;
using AuroraScript.LanguageServices.Features.SemanticTokens;
using AuroraScript.LanguageServices.Parsing;
using AuroraScript.Source;
using System;
using System.Collections.Generic;
using System.IO;

namespace AuroraScript.LanguageServices.Internal;

internal static class SemanticTokenScanner
{
    private const int BraceLevelCount = 6;

    private static readonly HashSet<string> LanguageVariables = new(StringComparer.Ordinal)
    {
        "$arg"
    };

    public static SemanticTokensResult Scan(
        string sourceName,
        string sourceText,
        string? baseDirectory,
        BuiltinApiCatalog builtins,
        SemanticExternalSymbols? externalSymbols = null)
    {
        baseDirectory ??= Directory.GetCurrentDirectory();
        var fullPath = ScriptPath.GetFullPath(baseDirectory, sourceName);
        try
        {
            using var lexer = new AuroraLexer(baseDirectory, new MemorySource(baseDirectory, fullPath, sourceText));
            var tokenInfos = new AuroraLexer.LexerTokenInfo[lexer.TokenCount];
            for (var i = 0; i < tokenInfos.Length; i++)
            {
                tokenInfos[i] = lexer.GetTokenInfo(i);
            }

            var builder = new SemanticTokenBuilder(sourceText, tokenInfos.Length - 1);
            AddLexerTokens(sourceText, tokenInfos, builder);
            AddAstTokens(lexer, fullPath, builtins, externalSymbols, builder);

            return new SemanticTokensResult(builder.ToSemanticTokens());
        }
        catch (AuroraCompilationException)
        {
            return new SemanticTokensResult(Array.Empty<SemanticToken>());
        }
    }

    private static void AddLexerTokens(
        string sourceText,
        IReadOnlyList<AuroraLexer.LexerTokenInfo> tokens,
        SemanticTokenBuilder builder)
    {
        var braceDepth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Range.Length <= 0 || token.Kind == AuroraLexer.LexTokenKind.EndOfFile)
            {
                continue;
            }

            if (token.Kind == AuroraLexer.LexTokenKind.String)
            {
                if (!TryAddStringBlockTokens(sourceText, token, builder))
                {
                    AddStringLiteralTokens(sourceText, token, builder);
                }
                continue;
            }

            var type = GetLexerSemanticType(token, ref braceDepth);
            if (type < 0)
            {
                continue;
            }

            builder.Add(token.Range, type, SemanticTokenPriority.Lexer);
        }
    }

    private static int GetLexerSemanticType(
        AuroraLexer.LexerTokenInfo token,
        ref int braceDepth)
    {
        if (token.Kind == AuroraLexer.LexTokenKind.Keyword)
        {
            return GetKeywordSemanticType(token.Value);
        }

        if (token.Kind == AuroraLexer.LexTokenKind.Punctuator ||
            token.Kind == AuroraLexer.LexTokenKind.Operator)
        {
            return GetPunctuationOrOperatorSemanticType(token.Value, ref braceDepth);
        }

        return token.Kind switch
        {
            AuroraLexer.LexTokenKind.Number => AuroraSemanticTokenTypes.Number,
            AuroraLexer.LexTokenKind.Regex => AuroraSemanticTokenTypes.Regexp,
            AuroraLexer.LexTokenKind.Boolean => AuroraSemanticTokenTypes.Keyword,
            AuroraLexer.LexTokenKind.Null => AuroraSemanticTokenTypes.Keyword,
            AuroraLexer.LexTokenKind.StringTemplate => -1,
            _ => -1
        };
    }

    private static int GetKeywordSemanticType(string value)
    {
        return value switch
        {
            "if" or "else" or "for" or "do" or "while" or "break" or "continue" => AuroraSemanticTokenTypes.ControlFlow,
            "return" => AuroraSemanticTokenTypes.Return,
            "throw" => AuroraSemanticTokenTypes.Throw,
            "try" or "catch" or "finally" => AuroraSemanticTokenTypes.Exception,
            "import" or "include" or "from" or "export" => AuroraSemanticTokenTypes.ImportExport,
            _ => AuroraSemanticTokenTypes.Keyword
        };
    }

    private static int GetPunctuationOrOperatorSemanticType(string value, ref int braceDepth)
    {
        switch (value)
        {
            case "{":
                var leftLevel = BraceLevelType(braceDepth);
                braceDepth++;
                return leftLevel;
            case "}":
                if (braceDepth > 0)
                {
                    braceDepth--;
                }
                return BraceLevelType(braceDepth);
            case "(":
            case ")":
                return AuroraSemanticTokenTypes.Parenthesis;
            case "[":
            case "]":
                return AuroraSemanticTokenTypes.Bracket;
            case ",":
                return AuroraSemanticTokenTypes.Comma;
            case ";":
                return AuroraSemanticTokenTypes.Semicolon;
            case ".":
                return AuroraSemanticTokenTypes.Dot;
            case ":":
                return AuroraSemanticTokenTypes.Colon;
            case "in":
            case "typeof":
                return AuroraSemanticTokenTypes.Keyword;
            default:
                return AuroraSemanticTokenTypes.Operator;
        }
    }

    private static int BraceLevelType(int depth)
    {
        return AuroraSemanticTokenTypes.BraceLevel1 + (Math.Max(depth, 0) % BraceLevelCount);
    }

    private static bool TryAddStringBlockTokens(
        string sourceText,
        AuroraLexer.LexerTokenInfo token,
        SemanticTokenBuilder builder)
    {
        if (token.Range.Length < 3 ||
            token.Range.Offset < 0 ||
            token.Range.Offset + token.Range.Length > sourceText.Length ||
            !BlockStringSyntax.HasPrefix(sourceText.AsSpan(token.Range.Offset, token.Range.Length)))
        {
            return false;
        }

        var line = token.Range.StartLine - 1;
        var character = token.Range.StartColumn - 1;
        var offset = token.Range.Offset;
        var end = token.Range.Offset + token.Range.Length;

        while (offset < end)
        {
            var lineStart = offset;
            while (offset < end && sourceText[offset] != '\r' && sourceText[offset] != '\n')
            {
                offset++;
            }

            AddStringBlockLineToken(sourceText, lineStart, offset, line, character, builder);

            if (offset < end)
            {
                if (sourceText[offset] == '\r' && offset + 1 < end && sourceText[offset + 1] == '\n')
                {
                    offset += 2;
                }
                else
                {
                    offset++;
                }

                line++;
                character = 0;
                while (offset < end && (sourceText[offset] == ' ' || sourceText[offset] == '\t'))
                {
                    offset++;
                    character++;
                }
            }
        }

        return true;
    }

    private static void AddStringBlockLineToken(
        string sourceText,
        int lineStart,
        int lineEnd,
        int line,
        int character,
        SemanticTokenBuilder builder)
    {
        if (!BlockStringSyntax.HasPrefix(sourceText.AsSpan(lineStart, lineEnd - lineStart)))
        {
            return;
        }

        var textStart = lineStart + 3;
        var length = lineEnd - textStart;
        if (length <= 0)
        {
            return;
        }

        builder.Add(
            line,
            character + 3,
            length,
            textStart,
            AuroraSemanticTokenTypes.String,
            SemanticTokenPriority.Lexer);
    }

    private static void AddStringLiteralTokens(
        string sourceText,
        AuroraLexer.LexerTokenInfo token,
        SemanticTokenBuilder builder)
    {
        var range = token.Range;
        if (range.Offset < 0 || range.Length <= 0 || range.Offset + range.Length > sourceText.Length)
        {
            return;
        }

        var start = range.Offset;
        var end = range.Offset + range.Length;
        if (end - start < 2)
        {
            builder.Add(range, AuroraSemanticTokenTypes.String, SemanticTokenPriority.Lexer);
            return;
        }

        var segmentStart = start;
        for (var offset = start + 1; offset < end - 1; offset++)
        {
            if (sourceText[offset] != '\\' || offset + 1 >= end)
            {
                continue;
            }

            AddSingleLineSegment(sourceText, segmentStart, offset, AuroraSemanticTokenTypes.String, builder);
            AddSingleLineSegment(sourceText, offset, Math.Min(offset + 2, end), AuroraSemanticTokenTypes.Character, builder);
            offset++;
            segmentStart = offset + 1;
        }

        AddSingleLineSegment(sourceText, segmentStart, end, AuroraSemanticTokenTypes.String, builder);
    }

    private static void AddSingleLineSegment(
        string sourceText,
        int startOffset,
        int endOffset,
        int type,
        SemanticTokenBuilder builder)
    {
        if (endOffset <= startOffset)
        {
            return;
        }

        var offset = startOffset;
        while (offset < endOffset)
        {
            var segmentStart = offset;
            while (offset < endOffset && sourceText[offset] != '\r' && sourceText[offset] != '\n')
            {
                offset++;
            }

            if (offset > segmentStart)
            {
                var position = PositionFromOffset(sourceText, segmentStart);
                builder.Add(
                    position.Line,
                    position.Character,
                    offset - segmentStart,
                    segmentStart,
                    type,
                    SemanticTokenPriority.Lexer);
            }

            if (offset < endOffset)
            {
                if (sourceText[offset] == '\r' && offset + 1 < endOffset && sourceText[offset + 1] == '\n')
                {
                    offset += 2;
                }
                else
                {
                    offset++;
                }
            }
        }
    }

    private static void AddAstTokens(
        AuroraLexer lexer,
        string fullPath,
        BuiltinApiCatalog builtins,
        SemanticExternalSymbols? externalSymbols,
        SemanticTokenBuilder builder)
    {
        var parser = new AuroraParser(lexer, EngineOptions.Default)
        {
            ReportTDocMemberError = static _ => { },
            IsExternalTDocType = name => externalSymbols != null &&
                externalSymbols.TryResolveGlobal(name, out var kind) && kind == AuroraSemanticTokenTypes.Type
        };
        var module = AuroraParseService.IsTypedDocumentPath(fullPath)
            ? parser.ParseTDocDocument()
            : parser.Parse();
        var visitor = new SemanticAstVisitor(builtins, externalSymbols ?? SemanticExternalSymbols.Empty, builder);
        visitor.Visit(module);
    }

    private static (int Line, int Character) PositionFromOffset(string sourceText, int targetOffset)
    {
        var line = 0;
        var character = 0;
        var limit = Math.Min(Math.Max(targetOffset, 0), sourceText.Length);
        for (var offset = 0; offset < limit; offset++)
        {
            if (sourceText[offset] == '\r')
            {
                if (offset + 1 < limit && sourceText[offset + 1] == '\n')
                {
                    offset++;
                }

                line++;
                character = 0;
            }
            else if (sourceText[offset] == '\n')
            {
                line++;
                character = 0;
            }
            else
            {
                character++;
            }
        }

        return (line, character);
    }

    private enum SemanticTokenPriority
    {
        Lexer = 0,
        Identifier = 1,
        Declaration = 2,
        Ast = 3
    }

    private readonly record struct SemanticTokenEntry(
        int Line,
        int Character,
        int Length,
        int Offset,
        int Type,
        SemanticTokenPriority Priority);

    private sealed class SemanticTokenBuilder
    {
        private readonly string _sourceText;
        private readonly Dictionary<(int Offset, int Length), SemanticTokenEntry> _byRange;

        public SemanticTokenBuilder(string sourceText, int tokenCount)
        {
            _sourceText = sourceText;
            _byRange = new(Math.Max(0, tokenCount));
        }

        public void Add(SourceSpan range, int type, SemanticTokenPriority priority)
        {
            if (range.Length <= 0 || range.StartLine <= 0 || range.StartColumn <= 0 || range.StartLine != range.EndLine)
            {
                return;
            }

            Add(
                range.StartLine - 1,
                range.StartColumn - 1,
                range.Length,
                range.Offset,
                type,
                priority);
        }

        public void AddToken(Token token, int type, SemanticTokenPriority priority)
        {
            if (token == null)
            {
                return;
            }

            Add(token.Range, type, priority);
        }

        public void Add(
            int line,
            int character,
            int length,
            int offset,
            int type,
            SemanticTokenPriority priority)
        {
            if (line < 0 || character < 0 || length <= 0 || offset < 0 || offset + length > _sourceText.Length)
            {
                return;
            }

            var entry = new SemanticTokenEntry(line, character, length, offset, type, priority);
            var key = (offset, length);
            if (_byRange.TryGetValue(key, out var existing) && existing.Priority > priority)
            {
                return;
            }

            _byRange[key] = entry;
        }

        public IReadOnlyList<SemanticToken> ToSemanticTokens()
        {
            var entries = new List<SemanticTokenEntry>(_byRange.Values);
            entries.Sort(static (left, right) =>
            {
                var priorityCompare = ((int)right.Priority).CompareTo((int)left.Priority);
                if (priorityCompare != 0)
                {
                    return priorityCompare;
                }

                var lengthCompare = right.Length.CompareTo(left.Length);
                if (lengthCompare != 0)
                {
                    return lengthCompare;
                }

                var lineCompare = left.Line.CompareTo(right.Line);
                if (lineCompare != 0)
                {
                    return lineCompare;
                }

                return left.Character.CompareTo(right.Character);
            });

            // Compact in priority order. Accepted entries only overwrite already visited slots.
            var count = 0;
            for (var index = 0; index < entries.Count; index++)
            {
                var entry = entries[index];
                var overlaps = false;
                for (var i = 0; i < count; i++)
                {
                    var existing = entries[i];
                    if (entry.Offset < existing.Offset + existing.Length &&
                        existing.Offset < entry.Offset + entry.Length)
                    {
                        overlaps = true;
                        break;
                    }
                }

                if (!overlaps)
                {
                    entries[count++] = entry;
                }
            }

            entries.RemoveRange(count, entries.Count - count);
            entries.Sort(static (left, right) =>
            {
                var lineCompare = left.Line.CompareTo(right.Line);
                if (lineCompare != 0)
                {
                    return lineCompare;
                }

                var characterCompare = left.Character.CompareTo(right.Character);
                if (characterCompare != 0)
                {
                    return characterCompare;
                }

                return left.Length.CompareTo(right.Length);
            });

            var result = new List<SemanticToken>(entries.Count);
            foreach (var entry in entries)
            {
                result.Add(new SemanticToken(entry.Line, entry.Character, entry.Length, entry.Type, 0));
            }

            return result;
        }
    }

    private sealed class SemanticAstVisitor : IAstVisitor
    {
        private readonly BuiltinApiCatalog _builtins;
        private readonly SemanticExternalSymbols _externalSymbols;
        private readonly SemanticTokenBuilder _builder;
        private readonly Stack<Dictionary<string, int>> _scopes = new();
        private readonly Stack<Dictionary<string, string>> _constructedClasses = new();
        private readonly HashSet<string> _moduleEnums = new(StringComparer.Ordinal);

        public SemanticAstVisitor(
            BuiltinApiCatalog builtins,
            SemanticExternalSymbols externalSymbols,
            SemanticTokenBuilder builder)
        {
            _builtins = builtins;
            _externalSymbols = externalSymbols;
            _builder = builder;
        }

        public void Visit(AstNode? node)
        {
            node?.Accept(this);
        }

        protected override void VisitModule(ModuleDeclaration node)
        {
            PushScope();
            try
            {
                for (var i = 0; i < node.Imports.Count; i++)
                {
                    var importName = node.Imports[i].Name;
                    if (importName != null)
                    {
                        Declare(importName.Value, AuroraSemanticTokenTypes.Namespace);
                        _builder.AddToken(importName, AuroraSemanticTokenTypes.Namespace, SemanticTokenPriority.Declaration);
                    }
                }

                for (var i = 0; i < node.Statements.Count; i++)
                {
                    Predeclare(node.Statements[i]);
                }

                for (var i = 0; i < node.Functions.Count; i++)
                {
                    Predeclare(node.Functions[i]);
                }
                for (var i = 0; i < node.Types.Count; i++)
                {
                    Declare(
                        node.Types[i].Name.Value,
                        AuroraSemanticTokenTypes.Type);
                }
                for (var i = 0; i < node.FunctionTypes.Count; i++)
                {
                    Declare(
                        node.FunctionTypes[i].Name.Value,
                        AuroraSemanticTokenTypes.Type);
                }

                for (var i = 0; i < node.Imports.Count; i++)
                {
                    node.Imports[i].Accept(this);
                }

                for (var i = 0; i < node.Statements.Count; i++)
                {
                    node.Statements[i].Accept(this);
                }

                for (var i = 0; i < node.Functions.Count; i++)
                {
                    node.Functions[i].Accept(this);
                }
                for (var i = 0; i < node.Types.Count; i++)
                {
                    node.Types[i].Accept(this);
                }
                for (var i = 0; i < node.FunctionTypes.Count; i++)
                {
                    node.FunctionTypes[i].Accept(this);
                }

                for (var i = 0; i < node.AmbientDeclarations.Count; i++)
                {
                    node.AmbientDeclarations[i].Accept(this);
                }
            }
            finally
            {
                PopScope();
            }
        }

        protected override void VisitForInStatement(ForInStatement node)
        {
            PushScope();
            try
            {
                node.Iterator.Right.Accept(this);
                if (node.Initializer != null)
                {
                    Predeclare(node.Initializer);
                    node.Initializer.Accept(this);
                }
                else node.Iterator.Left.Accept(this);
                node.Body.Accept(this);
            }
            finally { PopScope(); }
        }

        protected override void VisitTryStatement(TryStatement node)
        {
            node.Body.Accept(this);
            if (node.CatchBody != null)
            {
                PushScope();
                try
                {
                    if (node.CatchIdentifier != null)
                    {
                        Declare(node.CatchVariable, AuroraSemanticTokenTypes.Variable);
                        _builder.AddToken(node.CatchIdentifier, AuroraSemanticTokenTypes.Variable, SemanticTokenPriority.Declaration);
                    }
                    node.CatchBody.Accept(this);
                }
                finally { PopScope(); }
            }
            node.FinallyBody?.Accept(this);
        }

        protected override void VisitBlock(BlockStatement node)
        {
            PushScope();
            try
            {
                for (var i = 0; i < node.Statements.Count; i++)
                {
                    Predeclare(node.Statements[i]);
                }

                for (var i = 0; i < node.Functions.Count; i++)
                {
                    Predeclare(node.Functions[i]);
                }

                for (var i = 0; i < node.Statements.Count; i++)
                {
                    node.Statements[i].Accept(this);
                }

                for (var i = 0; i < node.Functions.Count; i++)
                {
                    node.Functions[i].Accept(this);
                }
            }
            finally
            {
                PopScope();
            }
        }

        protected override void VisitFunction(FunctionDeclaration node)
        {
            if (node.NativeToken != null)
            {
                _builder.AddToken(
                    node.NativeToken,
                    AuroraSemanticTokenTypes.Keyword,
                    SemanticTokenPriority.Ast);
            }
            if (node.Name != null)
            {
                var type = IsDeclareFunction(node)
                    ? AuroraSemanticTokenTypes.DeclaredGlobalFunction
                    : AuroraSemanticTokenTypes.Function;
                _builder.AddToken(node.Name, type, SemanticTokenPriority.Declaration);
            }
            if (node.ReturnType != null)
            {
                _builder.AddToken(
                    node.ReturnType.Token,
                    AuroraSemanticTokenTypes.Type,
                    SemanticTokenPriority.Ast);
            }

            PushScope();
            try
            {
                for (var i = 0; i < node.Parameters.Count; i++)
                {
                    if (node.Parameters[i].Name != null)
                    {
                        Declare(node.Parameters[i].Name.Value, AuroraSemanticTokenTypes.Parameter);
                    }
                }

                for (var i = 0; i < node.Parameters.Count; i++)
                {
                    node.Parameters[i].Accept(this);
                }

                node.Body?.Accept(this);
            }
            finally
            {
                PopScope();
            }
        }

        protected override void VisitFunctionTypeDeclaration(
            FunctionTypeDeclaration node)
        {
            AddSignature(node, AuroraSemanticTokenTypes.Type);
        }

        private void AddSignature(FunctionTypeDeclaration node, int nameKind)
        {
            _builder.AddToken(node.Name, nameKind, SemanticTokenPriority.Declaration);
            if (node.ReturnType != null)
            {
                _builder.AddToken(
                    node.ReturnType.Token,
                    AuroraSemanticTokenTypes.Type,
                    SemanticTokenPriority.Ast);
            }
            for (var i = 0; i < node.Parameters.Count; i++)
            {
                node.Parameters[i].Accept(this);
            }
        }

        protected override void VisitParameterDeclaration(ParameterDeclaration node)
        {
            _builder.AddToken(
                node.CheckedTypeToken,
                AuroraSemanticTokenTypes.Type,
                SemanticTokenPriority.Ast);
            if (node.Name != null)
            {
                _builder.AddToken(node.Name, AuroraSemanticTokenTypes.Parameter, SemanticTokenPriority.Declaration);
            }

            node.Initializer?.Accept(this);
        }

        protected override void VisitTypeDeclaration(TypeDeclaration node)
        {
            _builder.AddToken(
                node.Name,
                AuroraSemanticTokenTypes.Type,
                SemanticTokenPriority.Declaration);
            for (var i = 0; i < node.Fields.Count; i++)
            {
                node.Fields[i].Accept(this);
            }
        }

        protected override void VisitTypeFieldDeclaration(
            TypeFieldDeclaration node)
        {
            if (node.Method != null)
            {
                AddSignature(node.Method, AuroraSemanticTokenTypes.Method);
                return;
            }
            _builder.AddToken(
                node.Type.Token,
                AuroraSemanticTokenTypes.Type,
                SemanticTokenPriority.Ast);
            _builder.AddToken(
                node.Name,
                AuroraSemanticTokenTypes.Property,
                SemanticTokenPriority.Declaration);
        }

        protected override void VisitContextDeclaration(ContextDeclaration node)
        {
            _builder.AddToken(
                node.Name,
                AuroraSemanticTokenTypes.Variable,
                SemanticTokenPriority.Declaration);
            if (node.DeclaredType != null)
            {
                _builder.AddToken(
                    node.DeclaredType.Token,
                    AuroraSemanticTokenTypes.Type,
                    SemanticTokenPriority.Ast);
            }
        }

        protected override void VisitAmbientDeclaration(AmbientDeclaration node)
        {
            if (node.Name != null)
            {
                _builder.AddToken(
                    node.Name,
                    AuroraSemanticTokenTypes.Type,
                    SemanticTokenPriority.Declaration);
            }

            for (var i = 0; i < node.Members.Count; i++)
            {
                node.Members[i].Accept(this);
            }
        }

        protected override void VisitAmbientMemberDeclaration(AmbientMemberDeclaration node)
        {
            if (node.ReturnType != null)
            {
                _builder.AddToken(
                    node.ReturnType.Token,
                    AuroraSemanticTokenTypes.Type,
                    SemanticTokenPriority.Ast);
            }

            if (node.Name != null)
            {
                var type = node.Kind switch
                {
                    AmbientMemberKind.Function => AuroraSemanticTokenTypes.DeclaredGlobalFunction,
                    AmbientMemberKind.Constructor => AuroraSemanticTokenTypes.Method,
                    AmbientMemberKind.Const => AuroraSemanticTokenTypes.DeclaredGlobal,
                    _ => AuroraSemanticTokenTypes.Property
                };
                _builder.AddToken(node.Name, type, SemanticTokenPriority.Declaration);
            }

            for (var i = 0; i < node.Parameters.Count; i++)
            {
                node.Parameters[i].Accept(this);
            }
        }

        protected override void VisitSyncStatement(SyncStatement node)
        {
            MarkControl(node.Range, Symbols.CTX_SYNC);
            if (node.Failed != null) MarkControl(node.FailedKeyword, Symbols.CTX_FAILED);
            base.VisitSyncStatement(node);
        }

        protected override void VisitSwitchStatement(SwitchStatement node)
        {
            // These words are contextual. Only color actual statement and arm headers.
            MarkControl(node.Range, Symbols.CTX_SWITCH);
            foreach (var arm in node.Arms)
                MarkControl(arm.Body.Range, arm.Labels.Count == 0 ? "default" : "case");
            base.VisitSwitchStatement(node);
        }

        private void MarkControl(SourceSpan range, string word) =>
            _builder.Add(range.StartLine - 1, range.StartColumn - 1, word.Length, range.Offset,
                AuroraSemanticTokenTypes.ControlFlow, SemanticTokenPriority.Ast);

        protected override void VisitArrayDestructuringPattern(ArrayDestructuringPattern node) => VisitTargets(node);
        protected override void VisitObjectDestructuringPattern(ObjectDestructuringPattern node) => VisitTargets(node);

        private void VisitTargets(DestructuringPattern pattern)
        {
            for (var i = 0; i < pattern.Count; i++)
            {
                if (pattern.TargetAt(i) is not { } target) continue;
                if (pattern.Parent is VariableDeclaration)
                    _builder.AddToken(target.Identifier, AuroraSemanticTokenTypes.Variable, SemanticTokenPriority.Declaration);
                else target.Accept(this);
            }
        }

        protected override void VisitVarDeclaration(VariableDeclaration node)
        {
            if (node.DeclaredType != null)
                _builder.AddToken(node.DeclaredType.Token, AuroraSemanticTokenTypes.Type, SemanticTokenPriority.Ast);
            if (node.Name != null)
            {
                var type = node.IsDeclare
                    ? AuroraSemanticTokenTypes.DeclaredGlobal
                    : AuroraSemanticTokenTypes.Variable;
                _builder.AddToken(node.Name, type, SemanticTokenPriority.Declaration);
                if (TryGetConstructedClassName(node.Initializer, out var className) &&
                    _externalSymbols.IsClass(className) &&
                    _constructedClasses.Count != 0)
                {
                    _constructedClasses.Peek()[node.Name.Value] = className;
                }
            }

            node.Pattern?.Accept(this);
            node.Initializer?.Accept(this);
        }

        protected override void VisitEnumDeclaration(EnumDeclaration node)
        {
            if (node.Identifier != null)
            {
                _builder.AddToken(node.Identifier, AuroraSemanticTokenTypes.Enum, SemanticTokenPriority.Declaration);
            }

            if (node.Elements == null)
            {
                return;
            }

            for (var i = 0; i < node.Elements.Count; i++)
            {
                _builder.AddToken(node.Elements[i].Name, AuroraSemanticTokenTypes.EnumMember, SemanticTokenPriority.Declaration);
            }
        }

        protected override void VisitName(NameExpression node)
        {
            var value = node.Identifier.Value;
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            if (LanguageVariables.Contains(value))
            {
                _builder.AddToken(node.Identifier, AuroraSemanticTokenTypes.BuiltinVariable, SemanticTokenPriority.Identifier);
                return;
            }

            if (TryResolveSymbolType(value, out var symbolType))
            {
                if (symbolType is AuroraSemanticTokenTypes.Variable or AuroraSemanticTokenTypes.Parameter ||
                    IsDeclaredExternalType(symbolType))
                {
                    _builder.AddToken(node.Identifier, symbolType, SemanticTokenPriority.Identifier);
                }
                else if (_moduleEnums.Contains(value))
                {
                    _builder.AddToken(node.Identifier, AuroraSemanticTokenTypes.Enum, SemanticTokenPriority.Identifier);
                }

                return;
            }

            if (_externalSymbols.TryResolveGlobal(value, out var externalType))
            {
                _builder.AddToken(node.Identifier, externalType, SemanticTokenPriority.Identifier);
                return;
            }

            if (_builtins != null && _builtins.TryGetGlobal(value, out var global))
            {
                _builder.AddToken(node.Identifier, GetBuiltinGlobalSemanticType(value, global), SemanticTokenPriority.Identifier);
            }
        }

        protected override void VisitCallExpression(FunctionCallExpression node)
        {
            for (var i = 0; i < node.Arguments.Count; i++)
            {
                node.Arguments[i].Accept(this);
            }

            AddCallTargetToken(node.Target);
            VisitCallTargetChildren(node.Target);
        }

        protected override void VisitGetPropertyExpression(GetPropertyExpression node)
        {
            AddMemberAccessTokens(node.Object, node.Property, isCall: false);
            node.Object.Accept(this);
        }

        protected override void VisitSetPropertyExpression(SetPropertyExpression node)
        {
            AddMemberAccessTokens(node.Object, node.Property, isCall: false);
            node.Object.Accept(this);
            node.Value.Accept(this);
        }

        protected override void VisitTypedDocumentExpression(TypedDocumentExpression node)
        {
            _builder.AddToken(node.TypeToken, AuroraSemanticTokenTypes.Type, SemanticTokenPriority.Ast);
            node.Value?.Accept(this);
        }

        protected override void VisitIsExpression(IsExpression node)
        {
            _builder.AddToken(node.IsToken, AuroraSemanticTokenTypes.Keyword, SemanticTokenPriority.Ast);
            _builder.AddToken(node.NotToken, AuroraSemanticTokenTypes.Keyword, SemanticTokenPriority.Ast);
            _builder.AddToken(node.TargetType.Token, AuroraSemanticTokenTypes.Type, SemanticTokenPriority.Ast);
            if (node.Binding != null)
                _builder.AddToken(node.Binding.Name, AuroraSemanticTokenTypes.Variable, SemanticTokenPriority.Declaration);
            node.Value.Accept(this);
        }

        protected override void VisitCheckExpression(CheckExpression node)
        {
            _builder.AddToken(
                node.AsToken,
                AuroraSemanticTokenTypes.Keyword,
                SemanticTokenPriority.Ast);
            _builder.AddToken(
                node.TypeToken,
                AuroraSemanticTokenTypes.Type,
                SemanticTokenPriority.Ast);
            node.Value?.Accept(this);
        }

        protected override void VisitMapExpression(MapExpression node)
        {
            if (node.ConstructedType is { } type)
                _builder.AddToken(type.Token, AuroraSemanticTokenTypes.Type, SemanticTokenPriority.Ast);
            for (var i = 0; i < node.Entries.Count; i++)
            {
                var entry = node.Entries[i];
                if (entry is MapKeyValueExpression property)
                {
                    _builder.AddToken(property.ReadOnlyToken, AuroraSemanticTokenTypes.Keyword, SemanticTokenPriority.Ast);
                    property.Value.Accept(this);
                    // A recovered expression serves quick fixes only. Color the
                    // original tokens as a declaration, even for an unknown type.
                    if (property.InvalidTDocMemberName != null)
                        _builder.AddToken(property.Key, AuroraSemanticTokenTypes.Type, SemanticTokenPriority.Ast);
                    _builder.AddToken(property.InvalidTDocMemberName ?? property.Key,
                        AuroraSemanticTokenTypes.MapKey, SemanticTokenPriority.Ast);
                }
                else
                {
                    entry.Accept(this);
                }
            }
        }

        protected override void VisitTemplateStringExpression(TemplateStringExpression node)
        {
        }

        private void AddCallTargetToken(Expression target)
        {
            if (target is NameExpression name)
            {
                var value = name.Identifier.Value;
                var type = AuroraSemanticTokenTypes.FunctionCall;
                if (TryResolveSymbolType(value, out var symbolType))
                {
                    if (IsDeclaredExternalType(symbolType))
                    {
                        type = symbolType;
                    }
                }
                else if (_externalSymbols.TryResolveGlobal(value, out var externalType))
                {
                    type = externalType;
                }
                else if (!IsDeclared(value) && _builtins != null && _builtins.TryGetGlobal(value, out var global))
                {
                    type = global.Kind is BuiltinApiKind.Constructor or BuiltinApiKind.Type
                        ? AuroraSemanticTokenTypes.Type
                        : global.Kind == BuiltinApiKind.Object
                            ? AuroraSemanticTokenTypes.Object
                            : AuroraSemanticTokenTypes.FunctionCall;
                }

                _builder.AddToken(name.Identifier, type, SemanticTokenPriority.Ast);
                return;
            }

            if (target is GetPropertyExpression getProperty)
            {
                AddMemberAccessTokens(getProperty.Object, getProperty.Property, isCall: true);
            }
        }

        private void VisitCallTargetChildren(Expression target)
        {
            if (target is NameExpression)
            {
                return;
            }

            if (target is GetPropertyExpression getProperty)
            {
                getProperty.Object.Accept(this);
                return;
            }

            target.Accept(this);
        }

        private void AddMemberAccessTokens(Expression owner, Expression property, bool isCall)
        {
            if (owner is NameExpression ownerName)
            {
                var ownerValue = ownerName.Identifier.Value;
                if (!string.IsNullOrEmpty(ownerValue))
                {
                    if (_moduleEnums.Contains(ownerValue))
                    {
                        _builder.AddToken(ownerName.Identifier, AuroraSemanticTokenTypes.Enum, SemanticTokenPriority.Ast);
                    }
                    else if (!IsDeclared(ownerValue) && _builtins != null && _builtins.TryGetGlobal(ownerValue, out var global))
                    {
                        _builder.AddToken(ownerName.Identifier, GetBuiltinGlobalSemanticType(ownerValue, global), SemanticTokenPriority.Ast);
                    }
                }
            }

            if (property is not NameExpression propertyName)
            {
                property.Accept(this);
                return;
            }

            var memberType = isCall
                ? AuroraSemanticTokenTypes.MethodCall
                : AuroraSemanticTokenTypes.Property;

            if (owner is NameExpression { Identifier.Value: "global" } &&
                !IsDeclared("global") &&
                _externalSymbols.TryResolveGlobal(propertyName.Identifier.Value, out var globalExternalType))
            {
                memberType = globalExternalType;
            }
            else if (owner is NameExpression enumOwner && _moduleEnums.Contains(enumOwner.Identifier.Value))
            {
                memberType = AuroraSemanticTokenTypes.EnumMember;
            }
            else if (owner is NameExpression builtinOwner &&
                !IsDeclared(builtinOwner.Identifier.Value) &&
                _builtins != null &&
                _builtins.TryGetGlobalMember(builtinOwner.Identifier.Value, propertyName.Identifier.Value, out var member))
            {
                memberType = GetBuiltinMemberSemanticType(member, isCall);
            }
            else if (owner is NameExpression ambientOwner &&
                !IsDeclared(ambientOwner.Identifier.Value) &&
                _externalSymbols.TryResolveMember(ambientOwner.Identifier.Value, propertyName.Identifier.Value, out var ambientMemberType))
            {
                memberType = isCall ? AuroraSemanticTokenTypes.MethodCall : ambientMemberType;
            }
            else if (owner is NameExpression constructedOwner &&
                TryResolveConstructedClass(constructedOwner.Identifier.Value, out var className) &&
                _externalSymbols.TryResolveInstanceMember(className, propertyName.Identifier.Value, out var instanceMemberType))
            {
                memberType = isCall ? AuroraSemanticTokenTypes.MethodCall : instanceMemberType;
            }

            _builder.AddToken(propertyName.Identifier, memberType, SemanticTokenPriority.Ast);
        }

        private void Predeclare(Statement statement)
        {
            switch (statement)
            {
                case VariableDeclaration { Pattern: DestructuringPattern pattern }:
                    for (var i = 0; i < pattern.Count; i++)
                        if (pattern.TargetAt(i) is { } target)
                            Declare(target.Identifier.Value, AuroraSemanticTokenTypes.Variable);
                    break;
                case VariableDeclaration variable when variable.Name != null:
                    Declare(
                        variable.Name.Value,
                        variable.IsDeclare
                            ? AuroraSemanticTokenTypes.DeclaredGlobal
                            : AuroraSemanticTokenTypes.Variable);
                    break;
                case FunctionDeclaration function:
                    Predeclare(function);
                    break;
                case EnumDeclaration enumDeclaration when enumDeclaration.Identifier != null:
                    Declare(enumDeclaration.Identifier.Value, AuroraSemanticTokenTypes.Enum);
                    _moduleEnums.Add(enumDeclaration.Identifier.Value);
                    break;
            }
        }

        private void Predeclare(FunctionDeclaration function)
        {
            if (function.Name != null)
            {
                Declare(
                    function.Name.Value,
                    IsDeclareFunction(function)
                        ? AuroraSemanticTokenTypes.DeclaredGlobalFunction
                        : AuroraSemanticTokenTypes.Function);
            }
        }

        private void PushScope()
        {
            _scopes.Push(new Dictionary<string, int>(StringComparer.Ordinal));
            _constructedClasses.Push(new Dictionary<string, string>(StringComparer.Ordinal));
        }

        private void PopScope()
        {
            _scopes.Pop();
            _constructedClasses.Pop();
        }

        private void Declare(string name, int type)
        {
            if (!string.IsNullOrEmpty(name) && _scopes.Count != 0)
            {
                _scopes.Peek()[name] = type;
            }
        }

        private bool IsDeclared(string name)
        {
            foreach (var scope in _scopes)
            {
                if (scope.ContainsKey(name))
                {
                    return true;
                }
            }

            return false;
        }

        private bool TryResolveSymbolType(string name, out int type)
        {
            foreach (var scope in _scopes)
            {
                if (scope.TryGetValue(name, out type))
                {
                    return true;
                }
            }

            type = -1;
            return false;
        }

        private bool TryResolveConstructedClass(string variableName, out string className)
        {
            foreach (var scope in _constructedClasses)
            {
                if (scope.TryGetValue(variableName, out className!))
                {
                    return true;
                }
            }

            className = string.Empty;
            return false;
        }

        private static bool TryGetConstructedClassName(Expression? initializer, out string className)
        {
            className = string.Empty;
            if (initializer is NewExpression { Expression.Target: NameExpression typeName } &&
                !string.IsNullOrEmpty(typeName.Identifier.Value))
            {
                className = typeName.Identifier.Value;
                return true;
            }

            return false;
        }

        private static bool IsDeclaredExternalType(int type)
        {
            return type == AuroraSemanticTokenTypes.DeclaredGlobal ||
                type == AuroraSemanticTokenTypes.DeclaredGlobalFunction;
        }

        private static bool IsDeclareFunction(FunctionDeclaration function)
        {
            return (function.Flags & FunctionFlags.Declare) != 0;
        }

        private static int GetBuiltinGlobalSemanticType(string value, BuiltinApiSymbol global)
        {
            if (string.Equals(value, "global", StringComparison.Ordinal))
            {
                return AuroraSemanticTokenTypes.BuiltinVariable;
            }

            return global.Kind switch
            {
                BuiltinApiKind.Constructor => AuroraSemanticTokenTypes.Type,
                BuiltinApiKind.Type => AuroraSemanticTokenTypes.Type,
                BuiltinApiKind.Object => AuroraSemanticTokenTypes.Object,
                BuiltinApiKind.Function => AuroraSemanticTokenTypes.Function,
                _ => AuroraSemanticTokenTypes.BuiltinVariable
            };
        }

        private static int GetBuiltinMemberSemanticType(BuiltinApiMember member, bool isCall)
        {
            return member.Kind switch
            {
                BuiltinApiKind.Method => isCall ? AuroraSemanticTokenTypes.MethodCall : AuroraSemanticTokenTypes.Method,
                BuiltinApiKind.Function => isCall ? AuroraSemanticTokenTypes.FunctionCall : AuroraSemanticTokenTypes.Function,
                BuiltinApiKind.Constant => AuroraSemanticTokenTypes.Property,
                BuiltinApiKind.Property => AuroraSemanticTokenTypes.Property,
                _ => isCall ? AuroraSemanticTokenTypes.MethodCall : AuroraSemanticTokenTypes.Property
            };
        }
    }
}
