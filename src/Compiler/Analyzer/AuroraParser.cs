using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Source;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;

namespace AuroraScript.Compiler.Analyzer
{

    internal enum ScopeType { MODULE, FOR, BLOCK, GROUP, FUNCTION, CATCH, SWITCH }

    internal class ScopeStack : IDisposable
    {
        private ScopeType[] scopeStack = new ScopeType[16];
        private int count;
        public ScopeType Current => scopeStack[count - 1];
        public int Count => count;
        public ScopeType this[int index] => scopeStack[index];

        public ScopeStack Scope(ScopeType type)
        {
            if (count == scopeStack.Length)
            {
                Array.Resize(ref scopeStack, scopeStack.Length * 2);
            }
            scopeStack[count++] = type;
            return this;
        }

        public void Dispose()
        {
            count--;
        }
    }

    internal partial class AuroraParser
    {
        private sealed class SourceFileVisitor : IAstVisitor
        {
            private string _fileName;

            public void Apply(AstNode node, string fileName)
            {
                _fileName = fileName;
                node?.Accept(this);
            }

            protected override void BeforeVisitNode(AstNode node)
            {
                var range = node.Range;
                if (String.IsNullOrEmpty(range.FileName))
                {
                    range.FileName = _fileName;
                    node.Range = range;
                }
            }

            protected override void VisitArrayDestructuringPattern(ArrayDestructuringPattern node)
            {
                for (int i = 0; i < node.Elements.Count; i++) node.Elements[i]?.Accept(this);
            }

            protected override void VisitMapExpression(MapExpression node)
            {
                for (int i = 0; i < node.Entries.Count; i++)
                {
                    var entry = node.Entries[i];
                    if (entry is MapKeyValueExpression keyValue)
                    {
                        keyValue.Value?.Accept(this);
                    }
                    else
                    {
                        entry?.Accept(this);
                    }
                }
            }

            protected override void VisitEnumDeclaration(EnumDeclaration node)
            {
                if (node.Elements == null) return;
                for (int i = 0; i < node.Elements.Count; i++)
                {
                    var element = node.Elements[i];
                    var range = element.Range;
                    if (String.IsNullOrEmpty(range.FileName))
                    {
                        range.FileName = _fileName;
                        element.Range = range;
                    }
                }
            }
        }

        public AuroraLexer Lexer { get; private set; }
        public ModuleDeclaration Root { get; private set; }

        private readonly ScopeStack scopeStack = new ScopeStack();
        private readonly SourceFileVisitor _sourceFileVisitor = new SourceFileVisitor();

        private readonly EngineOptions _options;
        private List<TDocPathSegment> _tdocPath;
        private bool _scriptTDoc = true;
        private bool _templateOperand;
        private bool _catchHasRethrow;
        private HashSet<string> _tdocDeclaredTypes;
        private ClrTypeCatalog _tdocClrTypes;
        internal Func<string, bool> IsExternalTDocType { get; init; }
        // Only editor clients opt in. The compiler always stops at the error.
        internal Action<AuroraCompilationDiagnostic> ReportTDocMemberError { get; init; }
        private bool _seenEffectiveModuleStatement;
        private bool _seenExplicitModuleMetadata;

        public AuroraParser(AuroraLexer lexer, EngineOptions options)
        {
            _options = options;
            this.Lexer = lexer;
            this.Root = new ModuleDeclaration(this.Lexer.SourceReference);
        }

        public ModuleDeclaration Parse()
        {
            using (scopeStack.Scope(ScopeType.MODULE))
            {
                while (true)
                {
                    if (this.Lexer.TestNext(Symbols.KW_EOF)) break;
                    var statementSymbol = this.Lexer.PeekSymbol();
                    // Use recursion for statements
                    var node = ParseStatement();

                    if (node == null)
                    {
                        if (statementSymbol == Symbols.PT_SEMICOLON)
                        {
                            _seenEffectiveModuleStatement = true;
                        }
                        continue;
                    }

                    if (node is ModuleMetaStatement meta)
                    {
                        if (meta.Name.Value == "module" && this.Root.IsGlobalDeclarationFile)
                        {
                            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, meta.Name, "@global() declaration files cannot also declare @module metadata.");
                        }

                        if (meta.Name.Value == "module" && _seenEffectiveModuleStatement)
                        {
                            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, meta.Name, "@module metadata must be the first effective statement in a module.");
                        }

                        if (meta.Name.Value == "module")
                        {
                            if (this.Root.IsGlobalDeclarationFile)
                            {
                                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, meta.Name, "@global() declaration files cannot also declare @module metadata.");
                            }

                            _seenExplicitModuleMetadata = true;
                            this.Root.MetaInfos[meta.Name.Value] = meta.Value?.Value;
                            this.Root.ModuleName = meta.Value?.Value;
                        }
                        else if (meta.Name.Value == "global")
                        {
                            if (_seenEffectiveModuleStatement)
                            {
                                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, meta.Name, "@global() metadata must be the first effective statement in a file.");
                            }

                            if (_seenExplicitModuleMetadata)
                            {
                                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, meta.Name, "@global() declaration files cannot also declare @module metadata.");
                            }

                            if (this.Root.MetaInfos.ContainsKey("module"))
                            {
                                this.Root.MetaInfos.Remove("module");
                            }

                            this.Root.MetaInfos[meta.Name.Value] = true;
                            this.Root.IsGlobalDeclarationFile = true;
                            this.Root.ModuleName = null;
                        }
                        else
                        {
                            this.Root.MetaInfos[meta.Name.Value] = meta.Value?.Value;
                        }
                    }
                    else if (node is FunctionTypeDeclaration functionType)
                    {
                        RejectGlobalNonDeclareStatement(node);
                        if (!this.Root.AddFunctionType(functionType))
                        {
                            throw new AuroraCompilationException(
                                AuroraCompilationStage.Parsing,
                                Lexer.FullPath,
                                functionType.Name,
                                $"Duplicate function type declaration '{functionType.Name.Value}'.");
                        }
                    }
                    else if (node is FunctionDeclaration func)
                    {
                        RejectGlobalNonDeclareStatement(node);
                        this.Root.AddFunction(func);
                        func.Parent = this.Root;
                    }
                    else if (node is ImportDeclaration importDeclaration)
                    {
                        RejectGlobalNonDeclareStatement(node);
                        this.Root.AddImport(importDeclaration);
                        importDeclaration.Parent = Root;
                    }
                    else if (node is TypeDeclaration typeDeclaration)
                    {
                        RejectGlobalNonDeclareStatement(node);
                        if (!this.Root.AddType(typeDeclaration))
                        {
                            throw new AuroraCompilationException(
                                AuroraCompilationStage.Parsing,
                                Lexer.FullPath,
                                typeDeclaration.Name,
                                $"Duplicate type declaration '{typeDeclaration.Name.Value}'.");
                        }
                    }
                    else if (node is AmbientDeclaration ambientDeclaration)
                    {
                        if (!this.Root.AddAmbientDeclaration(ambientDeclaration))
                        {
                            throw new AuroraCompilationException(
                                AuroraCompilationStage.Parsing,
                                Lexer.FullPath,
                                ambientDeclaration.Name,
                                $"Duplicate ambient declaration '{ambientDeclaration.Name.Value}'.");
                        }
                        ValidateAmbientMembers(ambientDeclaration);
                    }
                    else if (node is ContextDeclaration contextDeclaration)
                    {
                        RejectGlobalNonDeclareStatement(node);
                        if (!this.Root.AddContext(contextDeclaration))
                        {
                            throw new AuroraCompilationException(
                                AuroraCompilationStage.Parsing,
                                Lexer.FullPath,
                                contextDeclaration.Name,
                                $"Duplicate context declaration '{contextDeclaration.Name.Value}'.");
                        }
                    }
                    else
                    {
                        RejectGlobalNonDeclareStatement(node);
                        this.Root.AddStatement(node);
                    }

                    _seenEffectiveModuleStatement = true;
                }
                ValidateFunctionTypeNames();
                SetSourceRecursive(this.Root);
            }
            if (scopeStack.Count > 0)
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, Token.EOF, "An premature ending statement.");
            }
            this.Lexer.Dispose();
            return this.Root;
        }

        /// <summary>
        /// Parses a standalone <c>.tdoc</c> document. The document starts
        /// directly with the TDoc root value (for example
        /// <c>Object { name "Aurora" }</c>) and is represented as a synthetic
        /// expression statement so language-service consumers can reuse the
        /// normal AST traversal and source ranges.
        /// </summary>
        public ModuleDeclaration ParseTDocDocument()
        {
            var previousMode = _scriptTDoc;
            _scriptTDoc = false;
            try
            {
                using (scopeStack.Scope(ScopeType.MODULE))
                {
                    var value = ParseTDocValue();
                    if (value == null)
                    {
                        throw new AuroraCompilationException(
                            AuroraCompilationStage.Parsing,
                            Lexer.FullPath,
                            Lexer.LookAtHead(),
                            "A TDoc document requires a root value.");
                    }

                    // A terminator is optional in a standalone document, but
                    // accepting one keeps generated documents convenient.
                    Lexer.TestNext(Symbols.PT_SEMICOLON);
                    if (!Lexer.TestSymbol(Symbols.KW_EOF))
                    {
                        throw new AuroraCompilationException(
                            AuroraCompilationStage.Parsing,
                            Lexer.FullPath,
                            Lexer.LookAtHead(),
                            "A TDoc document must contain exactly one root value.");
                    }

                    var statement = new ExpressionStatement(value)
                    {
                        Range = value.Range
                    };
                    Root.AddStatement(statement);
                    SetSourceRecursive(Root);
                }

                Lexer.Expect(Symbols.KW_EOF);
                Lexer.Dispose();
                return Root;
            }
            finally
            {
                _scriptTDoc = previousMode;
            }
        }

        private bool _parsingBlock;

        public BlockStatement ParseBlockBody()
        {
            _parsingBlock = true;
            using (scopeStack.Scope(ScopeType.FUNCTION))
            {
                var block = new BlockStatement();
                var sawBody = false;
                while (true)
                {
                    if (this.Lexer.TestNext(Symbols.KW_EOF)) break;
                    if (this.Lexer.PeekSymbol() == Symbols.KW_IMPORT && !sawBody)
                    {
                        Root.AddImport((ImportDeclaration)ParseImport());
                        continue;
                    }
                    var node = ParseStatement();
                    if (node == null) continue;
                    sawBody = true;

                    if (node is FunctionDeclaration func)
                    {
                        block.AddFunction(func);
                        func.Parent = block;
                    }
                    else
                    {
                        block.AddStatement(node);
                    }
                }
                if (block.Statements.Count != 0)
                    SetRange(block, block.Statements[0].Range, block.Statements[^1].Range);
                SetSourceRecursive(block);
                this.Lexer.Dispose();
                return block;
            }
        }

        private void RejectModuleOnlyBlockStatement(Symbols symbol)
        {
            if (symbol == Symbols.PT_METAINFO ||
                symbol == Symbols.KW_IMPORT ||
                symbol == Symbols.KW_INCLUDE ||
                symbol == Symbols.KW_EXPORT ||
                symbol == Symbols.KW_DECLARE ||
                symbol == Symbols.KW_CONTEXT)
            {
                var token = this.Lexer.LookAtHead();
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, token, $"CompileBlock does not support module-level statement '{token.Value}'.", "AS1101");
            }
        }

        private Statement ParseStatement()
        {
            var symbol = this.Lexer.PeekSymbol();
            if (this.Lexer.IsAtEnd) return null;
            if (_parsingBlock) RejectModuleOnlyBlockStatement(symbol);

            if (symbol == Symbols.PT_SEMICOLON)
            {
                this.Lexer.Expect(Symbols.PT_SEMICOLON);
                return null;
            }

            if (symbol == Symbols.PT_METAINFO) return ParseMetaInfo();
            if (symbol == Symbols.PT_LEFTBRACE && !StartsDestructuringAssignment(Symbols.PT_RIGHTBRACE)) return ParseBlock();
            if (symbol == Symbols.KW_IMPORT) return ParseImport();
            if (symbol == Symbols.KW_INCLUDE) return ParseInclude();
            if (symbol == Symbols.KW_CONTEXT) return ParseContextDeclaration();
            if (symbol == Symbols.KW_EXPORT) return ParseExportStatement();
            if (symbol == Symbols.KW_FUNC) return ParseFunctionDeclaration(MemberAccess.Internal);
            if (symbol == Symbols.KW_DECLARE) return ParseDeclare(MemberAccess.Internal);
            if (symbol == Symbols.KW_CONST || symbol == Symbols.KW_VAR) return ParseVariableDeclaration(MemberAccess.Internal);
            if (symbol == Symbols.KW_ENUM) return ParseEnumDeclaration(MemberAccess.Internal);
            if (symbol == Symbols.KW_FOR) return ParseForBlock();
            if (symbol == Symbols.KW_WHILE) return ParseWhileBlock();
            if (symbol == Symbols.KW_DO) return ParseDoWhileBlock();
            if (symbol == Symbols.KW_IF) return ParseIfBlock();
            if (symbol == null && PeekSymbol(1) == Symbols.PT_LEFTPARENTHESIS)
            {
                switch (Lexer.PeekIdentifier())
                {
                    case Symbols.CTX_SWITCH when HasControlBlock(): return ParseSwitch();
                    case Symbols.CTX_SYNC when HasControlBlock(): return ParseSync();
                }
            }
            if (symbol == Symbols.KW_CONTINUE) return ParseContinueStatement();
            if (symbol == Symbols.KW_BREAK) return ParseBreakStatement();
            if (symbol == Symbols.KW_RETURN) return ParseReturnStatement();
            if (symbol == Symbols.KW_THROW) return ParseThrowStatement();
            if (symbol == Symbols.KW_TRY) return ParseTryStatement();
            if (symbol == Symbols.KW_DELETE) return ParseDeleteStatement();
            if (symbol == Symbols.KW_DEBUGGER) return ParseDebuggerStatement();

            // Only contextual declarations need materialized identifier tokens.
            if (IsFunctionTypeDeclarationStart()) return ParseFunctionTypeDeclaration(MemberAccess.Internal);
            if (IsTypeDeclarationStart()) return ParseTypeDeclaration(MemberAccess.Internal);
            if (IsNativeFunctionDeclarationStart()) return ParseNativeFunctionDeclaration(MemberAccess.Internal);

            // Expression Statement
            var exp = ParseExpression(0); // 0 is lowest precedence

            if (exp == null)
            {
                // If we are here, we have a token that is not a statement start, and not start of expression.
                // This is a syntax error.
                var token = this.Lexer.LookAtHead();
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, token, $"Unexpected token: {token.Value}");
            }

            var semiRange = this.Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);

            var stmt = new ExpressionStatement(exp);
            SetRange(stmt, exp.Range, semiRange);
            return stmt;
        }

        private void RejectGlobalNonDeclareStatement(Statement node)
        {
            if (!Root.IsGlobalDeclarationFile)
            {
                return;
            }

            if (node is VariableDeclaration { IsDeclare: true } ||
                node is FunctionDeclaration function && (function.Flags & FunctionFlags.Declare) != 0 ||
                node is FunctionTypeDeclaration { IsDeclare: true } ||
                node is AmbientDeclaration)
            {
                return;
            }

            throw new AuroraCompilationException(
                AuroraCompilationStage.Parsing,
                Lexer.FullPath,
                node.Range,
                "@global() declaration files only allow declare statements.");
        }

        // =================================================================================
        // Pratt Parsing for Expressions
        // =================================================================================

        private const int TypeAssertionPrecedence = 14;

        private Expression ParseExpression(int precedence)
        {
            var symbol = this.Lexer.PeekSymbol();
            if (this.Lexer.IsAtEnd || symbol == Symbols.PT_SEMICOLON || symbol == Symbols.PT_RIGHTPARENTHESIS ||
                symbol == Symbols.PT_RIGHTBRACKET || symbol == Symbols.PT_RIGHTBRACE || symbol == Symbols.PT_COMMA)
            {
                return null;
            }

            Expression expression;
            if (symbol == Symbols.PT_LEFTBRACKET && precedence < Operator.Assignment.Precedence &&
                StartsDestructuringAssignment(Symbols.PT_RIGHTBRACKET))
                expression = ParseArrayDestructuringPattern();
            else if (symbol == Symbols.PT_LEFTBRACE && precedence < Operator.Assignment.Precedence &&
                StartsDestructuringAssignment(Symbols.PT_RIGHTBRACE))
                expression = ParseObjectDestructuringPattern();
            else if (CanParsePrefixWithoutToken(symbol))
            {
                var prefixSymbol = this.Lexer.NextSymbol(out var prefixRange);
                expression = ParsePrefix(prefixSymbol, prefixRange);
            }
            else
            {
                var startToken = this.Lexer.Next();
                expression = ParsePrefix(startToken);
            }
            if (expression == null) return null;

            while (true)
            {
                // Only contextual operators need a token. Ordinary infix operators and
                // delimiters already have all their information in the symbol table.
                var next = Lexer.PeekSymbol();
                if (next == null && precedence < TypeAssertionPrecedence && PeekToken(0) is IdentifierToken contextual)
                {
                    if (contextual.Value == "as")
                    {
                        expression = ParseTypeAssertion(expression);
                        continue;
                    }
                    if (contextual.Value == "is" && precedence < Operator.LessThan.Precedence)
                    {
                        expression = ParseTypeMatch(expression);
                        continue;
                    }
                }

                var op = Operator.FromSymbols(next, true);
                if (op == null || precedence >= op.Precedence) break;

                var opSymbol = this.Lexer.NextSymbol(out var opRange);
                expression = ParseInfix(expression, opSymbol, opRange, op);
                if (expression == null) break;
            }

            return expression;
        }

        private Expression ParseTypeMatch(Expression value)
        {
            var keyword = Lexer.Next();
            var negation = PeekToken(0) is IdentifierToken { Value: "not" } ? Lexer.Next() : null;
            var type = ParseTypeReference();
            var name = PeekToken(0) is IdentifierToken { Value: not ("is" or "as") } ? Lexer.Next() : null;
            var test = SetRange(new IsExpression(value, keyword, negation, type, name),
                value.Range, (name ?? type.Token).Range);
            // Lower "is not" to the same logical negation used by !(value is T name).
            return negation == null ? test :
                new UnaryExpression(Operator.LogicalNot, UnaryType.Prefix, test) { Range = test.Range };
        }

        private Expression ParseTypeAssertion(Expression value)
        {
            var asToken = this.Lexer.NextOfKind<IdentifierToken>();
            var type = ParseTypeReference();

            return SetRange(
                new CheckExpression(
                    value,
                    asToken,
                    type.Qualifier,
                    type.Token),
                value.Range,
                type.Token.Range);
        }

        private Expression ParsePrefix(Token token)
        {
            if (token.Symbol == Symbols.KW_TDOC)
            {
                var value = ParseTDocValue();
                if (value == null)
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        this.Lexer.FullPath,
                        token,
                        "tdoc requires a value.");
                }
                return SetRange(value, token.Range, value.Range);
            }
            // Literals
            if (token is ValueToken vt)
            {
                if (vt.Type == Tokens.ValueType.StringTemplate) return ParseStringTemplate((StringTemplateToken)vt);
                if (vt is NumberToken { Suffix: NumericLiteralSuffix.None, HasFractionOrExponent: false } integer)
                {
                    if (!integer.HasIntegerValue)
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, vt,
                            "Integer literal is out of range. Use D for floating-point values.");
                    if (integer.IntegerValue > TypeCheckOps.MaxSafeInteger)
                        vt = new NumberToken(integer.IntegerValue, integer.IntegerValue <= long.MaxValue
                            ? NumericLiteralSuffix.Int64 : NumericLiteralSuffix.UInt64) { Range = vt.Range };
                }
                if (vt is NumberToken { IsInt64MinMagnitude: true })
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        this.Lexer.FullPath,
                        vt,
                        "The Int64 minimum magnitude is only valid with a leading minus.");
                }
                return SetRange(new LiteralExpression(vt), vt.Range, vt.Range);
            }
            if (token is IdentifierToken it) return SetRange(new NameExpression(it), it.Range, it.Range);

            // Grouping (
            if (token.Symbol == Symbols.PT_LEFTPARENTHESIS) return ParseGroupOrCast(token.Range);

            // Array Literal [
            if (token.Symbol == Symbols.PT_LEFTBRACKET)
            {
                var arrayLiteral = new ArrayLiteralExpression();
                if (!this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACKET))
                {
                    while (true)
                    {
                        var exp = ParseExpression(0);
                        if (exp != null)
                            arrayLiteral.AddElement(exp);
                        else
                        {
                            var nullLiteral = new LiteralExpression(new NullToken());
                            arrayLiteral.AddElement(nullLiteral);
                        }

                        if (this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACKET)) break;
                        this.Lexer.Expect(Symbols.PT_COMMA);
                    }
                }
                var rightBracket = this.Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACKET);
                return SetRange(arrayLiteral, token.Range, rightBracket);
            }

            // Object Literal {
            if (token.Symbol == Symbols.PT_LEFTBRACE)
            {
                this.Lexer.RollBack();
                return ParseObjectConstructor();
            }


            // Spread Operator (...)
            if (token.Symbol == Symbols.OP_SPREAD)
            {
                var value = ParseExpression(0); // Lowest precedence
                if (value == null)
                {
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, token, "Spread requires an expression.");
                }
                var spread = new SpreadExpression(value);
                return SetRange(spread, token.Range, (value != null ? value.Range : token.Range));
            }

            // Unary Prefix Operators (!, -, ++, --, ~, typeof, new, ...)
            if (IsPrefixOperator(token.Symbol))
            {
                var op = Operator.FromSymbols(token.Symbol, false);

                // Special case for 'new'
                if (op == Operator.New)
                {
                    return ParseNewExpression(op, token.Range, token);
                }

                if (op == Operator.Negate &&
                    TryParseInt64MinLiteralNegation(token.Range, out var minimum))
                {
                    return minimum;
                }

                // Normal Unary
                var rightUnary = ParseExpression(op.Precedence);
                if (op == Operator.PreIncrement || op == Operator.PreDecrement)
                {
                    EnsureAssignableTarget(rightUnary, op);
                }
                var expression = new UnaryExpression(op, UnaryType.Prefix, rightUnary);
                // SetDebug(expression, token); // Redundant if already handled
                if (rightUnary != null) expression.Range = MergeRanges(token.Range, rightUnary.Range);
                return expression;
            }



            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, token, $"Unknown prefix token: {token.Value}");
        }

        private Expression ParsePrefix(Symbols symbol, SourceSpan range)
        {
            // Grouping (
            if (symbol == Symbols.PT_LEFTPARENTHESIS) return ParseGroupOrCast(range);

            // Array Literal [
            if (symbol == Symbols.PT_LEFTBRACKET)
            {
                var arrayLiteral = new ArrayLiteralExpression();
                if (!this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACKET))
                {
                    while (true)
                    {
                        var exp = ParseExpression(0);
                        if (exp != null)
                            arrayLiteral.AddElement(exp);
                        else
                        {
                            var nullLiteral = new LiteralExpression(new NullToken());
                            arrayLiteral.AddElement(nullLiteral);
                        }

                        if (this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACKET)) break;
                        this.Lexer.Expect(Symbols.PT_COMMA);
                    }
                }
                var rightBracket = this.Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACKET);
                return SetRange(arrayLiteral, range, rightBracket);
            }

            // Object Literal {
            if (symbol == Symbols.PT_LEFTBRACE)
            {
                return ParseObjectConstructor(range);
            }

            // Spread Operator (...)
            if (symbol == Symbols.OP_SPREAD)
            {
                var value = ParseExpression(0); // Lowest precedence
                if (value == null)
                {
                    var token = new OperatorToken { Symbol = symbol, Value = symbol?.Name, Range = range };
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, token, "Spread requires an expression.");
                }
                var spread = new SpreadExpression(value);
                return SetRange(spread, range, (value != null ? value.Range : range));
            }

            // Unary Prefix Operators (!, -, ++, --, ~, typeof, new, ...)
            if (IsPrefixOperator(symbol))
            {
                var op = Operator.FromSymbols(symbol, false);

                if (op == Operator.New)
                {
                    var token = new OperatorToken { Symbol = symbol, Value = symbol?.Name, Range = range };
                    return ParseNewExpression(op, range, token);
                }

                if (op == Operator.Negate &&
                    TryParseInt64MinLiteralNegation(range, out var minimum))
                {
                    return minimum;
                }

                var rightUnary = ParseExpression(op.Precedence);
                if (op == Operator.PreIncrement || op == Operator.PreDecrement)
                {
                    EnsureAssignableTarget(rightUnary, op);
                }
                var expression = new UnaryExpression(op, UnaryType.Prefix, rightUnary);
                if (rightUnary != null) expression.Range = MergeRanges(range, rightUnary.Range);
                return expression;
            }

            var unexpected = new OperatorToken { Symbol = symbol, Value = symbol?.Name, Range = range };
            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, unexpected, $"Unknown prefix token: {unexpected.Value}");
        }

        private Expression ParseGroupOrCast(SourceSpan start)
        {
            if (TryParseNumericCast(start, out var cast)) return cast;
            using var scope = scopeStack.Scope(ScopeType.GROUP);
            var group = new GroupExpression(Operator.Grouping);
            if (!Lexer.TestSymbol(Symbols.PT_RIGHTPARENTHESIS))
            {
                do
                {
                    var item = ParseExpression(0);
                    if (item == null)
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                            Lexer.PeekRange(), "Expected an expression between parentheses.");
                    group.AddExpression(item);
                    if (Lexer.TestSymbol(Symbols.PT_COMMA) && PeekSymbol(1) == Symbols.PT_RIGHTPARENTHESIS &&
                        PeekSymbol(2) == Symbols.PT_LAMBDA)
                    {
                        Lexer.Expect(Symbols.PT_COMMA);
                        break;
                    }
                } while (Lexer.TestNext(Symbols.PT_COMMA));
            }
            return SetRange(group, start, Lexer.NextRangeOfKind(Symbols.PT_RIGHTPARENTHESIS));
        }

        private bool TryParseNumericCast(SourceSpan start, out Expression expression)
        {
            expression = null;
            if (Lexer.LookAtHead() is not IdentifierToken { Value: "int32" or "float32" or "float64" } type)
                return false;
            var snapshot = Lexer.CreateSnapshot();
            Lexer.Next();
            if (!Lexer.TestNext(Symbols.PT_RIGHTPARENTHESIS))
            {
                Lexer.RestoreSnapshot(snapshot);
                return false;
            }
            var value = ParseExpression(Operator.Negate.Precedence);
            if (value == null)
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing,
                    Lexer.FullPath, type, "A numeric cast requires an operand.");
            expression = SetRange(new NumericCastExpression(value, type), start, value.Range);
            return true;
        }

        private bool TryParseInt64MinLiteralNegation(
            SourceSpan prefixRange,
            out Expression expression)
        {
            if (Lexer.LookAtHead() is NumberToken { Suffix: NumericLiteralSuffix.None, HasFractionOrExponent: false,
                    HasIntegerValue: true, IntegerValue: > 0x8000000000000000UL } overflow)
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, overflow,
                    "Negative integer literal is outside the int64 range.");
            if (Lexer.LookAtHead() is not NumberToken number ||
                !number.IsInt64MinMagnitude && number is not
                    { Suffix: NumericLiteralSuffix.None, HasIntegerValue: true, IntegerValue: 0x8000000000000000UL })
            {
                expression = null;
                return false;
            }

            this.Lexer.Next();
            if (number.Suffix == NumericLiteralSuffix.None)
                number = new NumberToken(number.IntegerValue, NumericLiteralSuffix.Int64) { Range = number.Range };
            var literal = SetRange(
                new LiteralExpression(number),
                number.Range,
                number.Range);
            var unary = new UnaryExpression(
                Operator.Negate,
                UnaryType.Prefix,
                literal);
            expression = SetRange(unary, prefixRange, number.Range);
            return true;
        }

        private Expression ParseInfix(Expression left, Symbols opSymbol, SourceSpan opRange, Operator op)
        {
            // Member Access .
            if (opSymbol == Symbols.PT_DOT)
            {
                var identifier = this.Lexer.NextOfToken<IdentifierToken, KeywordToken>();
                var property = SetRange(new NameExpression(identifier), identifier.Range, identifier.Range);
                var dotExp = new GetPropertyExpression(Operator.MemberAccess, left, property);
                return SetRange(dotExp, left.Range, identifier.Range);
            }

            // Index Access [
            // Function Call (
            if (opSymbol == Symbols.PT_LEFTPARENTHESIS)
            {
                var callExp = ParseCallArguments(left);
                var rightParen = this.Lexer.NextRangeOfKind(Symbols.PT_RIGHTPARENTHESIS);
                return SetRange(callExp, left.Range, rightParen);
            }

            // Index Access [
            if (opSymbol == Symbols.PT_LEFTBRACKET)
            {
                var indexExp = ParseExpression(0);
                if (indexExp == null)
                {
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, Lexer.LookAtHead(), "Array index requires an expression.");
                }
                var getElem = new GetElementExpression(Operator.Index, left, indexExp);
                var rightBracket = this.Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACKET);
                return SetRange(getElem, left.Range, rightBracket);
            }

            // Lambda Expression =>
            if (op == Operator.Lambda)
            {
                return CreateLambda(left);
            }

            if (op == Operator.Conditional)
            {
                var whenTrue = ParseExpression(0);
                EnsureRightOperand(opSymbol, whenTrue);
                Lexer.Expect(Symbols.PT_COLON);
                var whenFalse = ParseExpression(0);
                EnsureRightOperand(Symbols.PT_COLON, whenFalse);
                return SetRange(new ConditionalExpression(left, whenTrue, whenFalse), left.Range, whenFalse.Range);
            }

            // Binary/Assignment
            if (op != null && op.Placement == OperatorPlacement.Binary)
            {
                Expression binary;
                Expression right;
                if (op == Operator.Assignment)
                {
                    right = ParseExpression(op.Precedence - 1); // Right-associative
                    EnsureRightOperand(opSymbol, right);
                    if (left is not DestructuringPattern) EnsureAssignableTarget(left, op);
                    binary = left switch
                    {
                        GetPropertyExpression member => new SetPropertyExpression(member.Object, member.Property, right),
                        GetElementExpression element => new SetElementExpression(element.Object, element.Index, right),
                        _ => new AssignmentExpression(op, left, right)
                    };
                }
                else if (op.SimplerOperator != null)
                {
                    right = ParseExpression(op.Precedence - 1);
                    EnsureRightOperand(opSymbol, right);
                    var compound = new CompoundExpression(op, left, right);
                    binary = compound;
                }
                else if (op == Operator.In)
                {
                    right = ParseExpression(op.Precedence);
                    EnsureRightOperand(opSymbol, right);
                    var inExp = new IncludedExpression(op, left, right);
                    binary = inExp;
                }
                else
                {
                    right = ParseExpression(op.Precedence);
                    EnsureRightOperand(opSymbol, right);
                    var bin = new BinaryExpression(op, left, right);
                    binary = bin;
                }

                SetRange(binary, left.Range, right.Range);

                if (binary is CompoundExpression compoundExp) EnsureAssignableTarget(compoundExp.Left, op);

                return binary;
            }

            // Postfix (++, --)
            if (op != null && op.Placement == OperatorPlacement.Postfix)
            {
                EnsureAssignableTarget(left, op);
                var unary = new UnaryExpression(op, UnaryType.Post, left);
                // SetDebug(unary, opToken); // Redundant
                unary.Range = MergeRanges(left.Range, opRange);
                return unary;
            }

            var opToken = new OperatorToken { Symbol = opSymbol, Value = opSymbol?.Name, Range = opRange };
            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, opToken, "Unexpected operator " + opToken.Value);
        }

        private void EnsureRightOperand(Symbols opSymbol, Expression expression)
        {
            if (expression == null)
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, Lexer.LookAtHead(), $"Operator '{opSymbol.Name}' requires a right operand.");
            }
        }

        private Expression ParseStringTemplate(StringTemplateToken token)
        {
            var source = this.Lexer.InputData;
            var raw = source.AsSpan(token.Range.Offset + 1, token.Range.Length - 2);
            var line = token.Range.StartLine;
            var column = token.Range.StartColumn + 1;
            int scanned = 0;

            int i = 0;
            int literalStart = 0;
            StringBuilder escaped = null;
            var parts = new List<TemplateStringPart>();
            var hasExpression = false;

            // Materialize each literal exactly once. Only escape sequences
            // need a buffer, which can be reused across interpolations.
            void AddStringPart(ReadOnlySpan<char> tail)
            {
                if (escaped != null && escaped.Length != 0)
                {
                    escaped.Append(tail);
                    parts.Add(new TemplateStringPart(escaped.ToString()));
                    escaped.Clear();
                }
                else if (!tail.IsEmpty)
                {
                    parts.Add(new TemplateStringPart(tail.ToString()));
                }
            }

            while (i < raw.Length)
            {
                char c = raw[i];
                if (c == '\\' && i + 1 < raw.Length)
                {
                    escaped ??= new StringBuilder();
                    escaped.Append(raw.Slice(literalStart, i - literalStart));
                    escaped.Append(raw[i + 1] switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        var other => other
                    });
                    i += 2;
                    literalStart = i;
                    continue;
                }
                if (c == '$' && i + 1 < raw.Length && raw[i + 1] == '{')
                {
                    AddStringPart(raw.Slice(literalStart, i - literalStart));

                    // Found ${, need to find matching }
                    int exprStart = i + 2;
                    int braceCount = 1;
                    int exprEnd = -1;

                    for (int j = exprStart; j < raw.Length; j++)
                    {
                        if (raw[j] == '\\') { j++; continue; }
                        if (raw[j] == '{') braceCount++;
                        if (raw[j] == '}')
                        {
                            braceCount--;
                            if (braceCount == 0)
                            {
                                exprEnd = j;
                                break;
                            }
                        }
                    }

                    if (exprEnd == -1)
                    {
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, token, "Template string interpolation missing closing brace '}'");
                    }

                    var expressionSource = raw.Slice(exprStart, exprEnd - exprStart);
                    var trimmed = expressionSource.TrimStart();
                    var start = exprEnd - trimmed.Length;
                    if (token.Range.StartLine == token.Range.EndLine)
                        column = token.Range.StartColumn + 1 + start;
                    else
                    {
                        while (scanned < start)
                        {
                            var ch = raw[scanned++];
                            if (ch is not ('\r' or '\n')) { column++; continue; }
                            if (ch == '\r' && scanned < start && raw[scanned] == '\n') scanned++;
                            line++;
                            column = 1;
                        }
                    }
                    var offset = token.Range.Offset + 1 + start;
                    if (!TryParseTemplateIdentifier(trimmed.TrimEnd(), offset, line, column, out var expr))
                    {
                        using var subLexer = new AuroraLexer(Lexer, offset, trimmed.Length, line, column);
                        var subParser = new AuroraParser(subLexer, _options)
                        {
                            IsExternalTDocType = IsKnownTDocType,
                            _templateOperand = true
                        };
                        expr = subParser.ParseExpression(0);
                        if (expr == null)
                        {
                            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, token, "Template string interpolation requires an expression.");
                        }
                        if (!subLexer.IsAtEnd)
                        {
                            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, subLexer.LookAtHead(), "Template string interpolation contains unexpected tokens.");
                        }
                    }

                    parts.Add(new TemplateStringPart(expr));
                    hasExpression = true;
                    literalStart = i = exprEnd + 1;
                    continue;
                }
                i++;
            }

            AddStringPart(raw.Slice(literalStart));

            if (!hasExpression)
            {
                var text = parts.Count == 0 ? string.Empty : parts[0].Literal;
                return SetRange(new LiteralExpression(new StringToken() { Value = text }), token.Range, token.Range);
            }

            return SetRange(new TemplateStringExpression(parts.ToArray()), token.Range, token.Range);
        }

        // ===================================
        // Helpers
        // ===================================

        private bool IsPrefixOperator(Symbols symbol)
        {
            var op = Operator.FromSymbols(symbol, false);
            return op != null && op.Placement == OperatorPlacement.Prefix;
        }

        private bool CanParsePrefixWithoutToken(Symbols symbol)
        {
            return symbol == Symbols.PT_LEFTPARENTHESIS ||
                   symbol == Symbols.PT_LEFTBRACKET ||
                   symbol == Symbols.PT_LEFTBRACE ||
                   symbol == Symbols.OP_SPREAD ||
                   IsPrefixOperator(symbol);
        }

        private bool IsInsideLoop(bool allowSwitch = false)
        {
            for (int i = scopeStack.Count - 1; i >= 0; i--)
            {
                if (allowSwitch && scopeStack[i] == ScopeType.SWITCH) return true;
                if (scopeStack[i] == ScopeType.FOR || scopeStack[i] == ScopeType.FUNCTION)
                {
                    return scopeStack[i] == ScopeType.FOR;
                }
            }
            return false;
        }

        private bool TryParseTemplateIdentifier(ReadOnlySpan<char> source, int offset, int line, int column, out Expression expression)
        {
            expression = null;
            if (source.Length == 0 || !IsIdentifierStart(source[0]) || Symbols.FromSpan(source) != null)
            {
                return false;
            }

            for (int i = 1; i < source.Length; i++)
            {
                if (!IsIdentifierPart(source[i]))
                {
                    return false;
                }
            }

            var range = new SourceSpan
            {
                FileName = Lexer.FullPath, Offset = offset, Length = source.Length,
                StartLine = line, StartColumn = column, EndLine = line, EndColumn = column + source.Length
            };
            var token = new IdentifierToken { Value = source.ToString(), Range = range };
            expression = new NameExpression(token) { Range = range };
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsIdentifierStart(char c)
        {
            return (c >= 'a' && c <= 'z') ||
                   (c >= 'A' && c <= 'Z') ||
                   c == '_' ||
                   c == '$' ||
                   (c >= 0x4e00 && c <= 0x9fbb);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsIdentifierPart(char c)
        {
            return IsIdentifierStart(c) || (c >= '0' && c <= '9');
        }

        private Statement ParseMetaInfo()
        {
            var annotation = ParseAnnotation();
            if (!this.Lexer.TestNext(Symbols.PT_SEMICOLON))
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    this.Lexer.FullPath,
                    annotation.Name,
                    "Function annotations are not supported. Use 'native func' for an explicit native direct call.");
            }

            if (annotation.Name.Value == "global")
            {
                if (annotation.Arguments.Count != 0)
                {
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, annotation.Name, "@global() does not accept arguments.");
                }

                return SetDebug(
                    new ModuleMetaStatement((IdentifierToken)annotation.Name, null),
                    annotation.Name);
            }

            if (annotation.Arguments.Count != 1 ||
                annotation.Arguments[0] is not IdentifierToken)
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, annotation.Name, "Module metadata requires exactly one identifier value.");
            }

            return SetDebug(
                new ModuleMetaStatement(
                    (IdentifierToken)annotation.Name,
                    annotation.Arguments[0]),
                annotation.Name);
        }

        private FunctionAnnotation ParseAnnotation()
        {
            this.Lexer.Expect(Symbols.PT_METAINFO);
            var name = this.Lexer.NextOfKind<IdentifierToken>();
            var arguments = new List<Token>();
            if (this.Lexer.TestNext(Symbols.PT_LEFTPARENTHESIS) &&
                !this.Lexer.TestNext(Symbols.PT_RIGHTPARENTHESIS))
            {
                while (true)
                {
                    arguments.Add(ParseAnnotationArgument());
                    if (this.Lexer.TestNext(Symbols.PT_RIGHTPARENTHESIS))
                    {
                        break;
                    }

                    this.Lexer.Expect(Symbols.PT_COMMA);
                }
            }

            var result = new FunctionAnnotation(name, arguments);
            return SetRange(result, name.Range, this.Lexer.PreviousRange(1));
        }

        private Token ParseAnnotationArgument()
        {
            Token token = this.Lexer.TestNextOfKind<IdentifierToken>();
            token ??= this.Lexer.TestNextOfKind<StringToken>();
            token ??= this.Lexer.TestNextOfKind<NumberToken>();
            token ??= this.Lexer.TestNextOfKind<BooleanToken>();

            if (token == null)
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, this.Lexer.LookAtHead(), "Annotation argument must be an identifier, string, number, or boolean literal.");
            }

            return token;
        }

        private BlockStatement ParseBlock()
        {
            var leftBrace = this.Lexer.NextRangeOfKind(Symbols.PT_LEFTBRACE);
            using (scopeStack.Scope(ScopeType.BLOCK))
            {
                var result = new BlockStatement();
                while (true)
                {
                    var symbol = this.Lexer.PeekSymbol();
                    if (symbol == Symbols.PT_RIGHTBRACE) break;
                    if (symbol == Symbols.KW_EOF) throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, this.Lexer.Previous(), "Unexpected end of file in block");

                    var exp = this.ParseStatement();
                    if (exp is FunctionDeclaration functionDeclaration)
                    {
                        result.AddFunction(functionDeclaration);
                        functionDeclaration.Parent = result;
                    }
                    else if (exp != null)
                    {
                        result.AddStatement(exp);
                    }
                }
                var rightBrace = this.Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACE);
                return SetRange(result, leftBrace, rightBrace);
            }
        }
        private Statement ParseInclude()
        {
            var importRange = this.Lexer.NextRangeOfKind(Symbols.KW_INCLUDE);
            if (!this.Root.IsEmpty())
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, importRange, "The Include statement must be placed at the top of the module.");
            }
            StringToken fileToken = this.Lexer.NextOfKind<StringToken>();
            var closed = this.Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
            var import = new ImportDeclaration() { File = fileToken, Include = true };

            return SetRange(import, importRange, closed);
        }



        private Statement ParseImport()
        {
            var importRange = this.Lexer.NextRangeOfKind(Symbols.KW_IMPORT);
            if (!this.Root.IsEmpty())
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, importRange, "The Import statement must be placed at the top of the module.");
            }
            var module = this.Lexer.NextOfKind<IdentifierToken>();
            this.Lexer.Expect(Symbols.KW_FROM);
            StringToken fileToken = this.Lexer.NextOfKind<StringToken>();
            var closed = this.Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
            var import = new ImportDeclaration() { Name = module, File = fileToken, Include = false };

            return SetRange(import, importRange, closed);
        }

        private Statement ParseExportStatement()
        {
            var exportRange = this.Lexer.NextRangeOfKind(Symbols.KW_EXPORT);

            if (scopeStack.Current != ScopeType.MODULE)
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, exportRange, $"Invalid export keyword in row {exportRange.StartLine}, column {exportRange.StartColumn}, scope not supported.");
            }

            var symbol = this.Lexer.PeekSymbol();
            if (IsFunctionTypeDeclarationStart())
            {
                return ParseFunctionTypeDeclaration(MemberAccess.Export);
            }
            if (symbol == Symbols.KW_FUNC)
            {
                return ParseFunctionDeclaration(MemberAccess.Export);
            }
            if (IsNativeFunctionDeclarationStart())
            {
                return ParseNativeFunctionDeclaration(MemberAccess.Export);
            }
            if (symbol == Symbols.KW_VAR)
            {
                return ParseVariableDeclaration(MemberAccess.Export);
            }
            else if (symbol == Symbols.KW_CONST)
            {
                return ParseVariableDeclaration(MemberAccess.Export);
            }
            else if (symbol == Symbols.KW_DECLARE)
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, exportRange, "export declare is not supported. Use declare inside an @global() file.");
            }
            else if (symbol == Symbols.KW_ENUM)
            {
                return ParseEnumDeclaration(MemberAccess.Export);
            }
            else if (IsTypeDeclarationStart())
            {
                return ParseTypeDeclaration(MemberAccess.Export);
            }
            else if (symbol == Symbols.KW_CONTEXT)
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    Lexer.FullPath,
                    exportRange,
                    "export context is not supported.");
            }

            var token = this.Lexer.LookAtHead();
            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, token, "Invalid keywords appear in export declaration.");
        }

        private Statement ParseFunctionDeclaration(MemberAccess access = MemberAccess.Internal)
        {
            var start = this.Lexer.NextRangeOfKind(Symbols.KW_FUNC);
            var functionName = this.Lexer.NextOfKind<IdentifierToken>();
            var func = this.ParseFunction(functionName, access, FunctionFlags.General);
            return SetRange(func, start, func.Range);
        }

        private Statement ParseFunctionTypeDeclaration(
            MemberAccess access = MemberAccess.Internal,
            SourceSpan? declarationStart = null,
            bool isDeclare = false)
        {
            if (scopeStack.Current != ScopeType.MODULE)
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    Lexer.FullPath,
                    Lexer.LookAtHead(),
                    "Function types are only allowed at module scope.");
            }

            var typeStart = Lexer.NextOfKind<IdentifierToken>().Range;
            var start = declarationStart ?? typeStart;
            var name = Lexer.NextOfKind<IdentifierToken>();
            if (IsCheckTypeName(name.Value) ||
                string.Equals(
                    name.Value,
                    "void",
                    StringComparison.Ordinal))
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    Lexer.FullPath,
                    name,
                    $"Function type '{name.Value}' conflicts with a built-in type.");
            }
            return ParseCallableSignature(name, start, access, isDeclare);
        }

        private FunctionTypeDeclaration ParseCallableSignature(Token name, SourceSpan start,
            MemberAccess access, bool isDeclare)
        {
            Lexer.Expect(Symbols.PT_LEFTPARENTHESIS);
            var parameters = ParseFunctionArguments();
            ValidateSignatureParameters(parameters);
            TypeReference returnType = null;
            if (IsTypeReferenceFollowedBy(Symbols.PT_SEMICOLON))
            {
                returnType = ParseTypeReference(allowVoid: true);
            }
            var end = Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
            var declaration = new FunctionTypeDeclaration(
                access,
                name,
                parameters,
                returnType,
                isDeclare);
            return SetRange(declaration, start, end);
        }

        private void ValidateSignatureParameters(IReadOnlyList<ParameterDeclaration> parameters)
        {
            for (var i = 0; i < parameters.Count; i++)
            {
                if (parameters[i].Initializer != null ||
                    parameters[i].IsSpreadOperator)
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        Lexer.FullPath,
                        parameters[i].Name,
                        "Function type parameters cannot use defaults or rest syntax.");
                }
            }
        }

        private bool IsNativeFunctionDeclarationStart()
        {
            var symbol = PeekSymbol(1);
            return PeekToken(0) is IdentifierToken { Value: "native" } &&
                symbol == Symbols.KW_FUNC;
        }

        private Statement ParseNativeFunctionDeclaration(MemberAccess access)
        {
            if (scopeStack.Current != ScopeType.MODULE)
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    Lexer.FullPath,
                    Lexer.LookAtHead(),
                    "Native functions are only allowed at module scope.");
            }

            var start = Lexer.NextOfKind<IdentifierToken>();
            Lexer.NextRangeOfKind(Symbols.KW_FUNC);
            var functionName = Lexer.NextOfKind<IdentifierToken>();
            var function = ParseFunction(
                functionName,
                access,
                FunctionFlags.Native);
            function.NativeToken = start;
            return SetRange(function, start.Range, function.Range);
        }

        private Statement ParseContextDeclaration()
        {
            if (scopeStack.Current != ScopeType.MODULE)
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    Lexer.FullPath,
                    Lexer.LookAtHead(),
                    "Context declarations are only allowed at module scope.");
            }

            var start = Lexer.NextRangeOfKind(Symbols.KW_CONTEXT);
            var name = Lexer.NextOfKind<IdentifierToken>();
            if (string.Equals(name.Value, "global", StringComparison.Ordinal) ||
                string.Equals(name.Value, "context", StringComparison.Ordinal))
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    Lexer.FullPath,
                    name,
                    $"Context name '{name.Value}' is reserved.");
            }

            TypeReference declaredType = null;
            if (PeekToken(0) is IdentifierToken { Value: "as" })
            {
                Lexer.NextOfKind<IdentifierToken>();
                declaredType = ParseTypeReference();
                if (declaredType.Qualifier != null)
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        Lexer.FullPath,
                        declaredType.Qualifier,
                        "Context types cannot be qualified.");
                }
            }

            var semiRange = Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
            return SetRange(new ContextDeclaration(name, declaredType), start, semiRange);
        }

        private bool IsTypeDeclarationStart()
        {
            return PeekToken(0) is IdentifierToken { Value: "type" } &&
                PeekToken(1) is IdentifierToken &&
                PeekSymbol(2) == Symbols.PT_LEFTBRACE;
        }

        private bool IsFunctionTypeDeclarationStart()
        {
            return PeekToken(0) is IdentifierToken { Value: "type" } &&
                PeekToken(1) is IdentifierToken &&
                PeekSymbol(2) == Symbols.PT_LEFTPARENTHESIS;
        }

        private TypeDeclaration ParseTypeDeclaration(MemberAccess access)
        {
            if (scopeStack.Current != ScopeType.MODULE)
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    Lexer.FullPath,
                    Lexer.LookAtHead(),
                    "Type declarations are only allowed at module scope.");
            }

            var start = Lexer.NextOfKind<IdentifierToken>();
            var name = Lexer.NextOfKind<IdentifierToken>();
            if (IsCheckTypeName(name.Value) ||
                string.Equals(name.Value, "void", StringComparison.Ordinal))
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    Lexer.FullPath,
                    name,
                    $"Type declaration '{name.Value}' conflicts with a built-in type.");
            }
            Lexer.Expect(Symbols.PT_LEFTBRACE);
            var fields = new List<TypeFieldDeclaration>();
            var fieldNames = new Dictionary<string, TypeFieldDeclaration>(StringComparer.Ordinal);
            while (!Lexer.TestSymbol(Symbols.PT_RIGHTBRACE))
            {
                var method = Lexer.TestSymbol(Symbols.KW_FUNC);
                var methodStart = method ? Lexer.NextRangeOfKind(Symbols.KW_FUNC) : default;
                var fieldType = method ? null : ParseTypeReference();
                var fieldName = Lexer.NextOfKind<IdentifierToken>();
                TypeFieldDeclaration field;
                if (method)
                {
                    // The signature belongs to this module but has no top-level symbol.
                    var signature = ParseCallableSignature(fieldName, methodStart, access, false);
                    signature.Parent = Root;
                    field = SetRange(new TypeFieldDeclaration(name, signature), methodStart, signature.Range);
                }
                else
                {
                    var end = Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
                    field = SetRange(new TypeFieldDeclaration(fieldType, fieldName),
                        fieldType.Qualifier?.Range ?? fieldType.Token.Range, end);
                }
                if (!fieldNames.TryAdd(fieldName.Value, field))
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, fieldName,
                        $"Duplicate field '{fieldName.Value}' in type '{name.Value}'.");
                fields.Add(field);
            }
            var close = Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACE);
            return SetRange(
                new TypeDeclaration(access, name, fields, fieldNames),
                start.Range,
                close);
        }

        private FunctionDeclaration ParseFunction(
            IdentifierToken functionName,
            MemberAccess access = MemberAccess.Internal,
            FunctionFlags flags = FunctionFlags.General)
        {
            var leftParenRange = this.Lexer.NextRangeOfKind(Symbols.PT_LEFTPARENTHESIS);
            var arguments = this.ParseFunctionArguments();
            // ParseFunctionArguments consumes the )
            TypeReference returnType = null;

            if (IsTypeReferenceFollowedBy(Symbols.PT_LEFTBRACE) || IsTypeReferenceFollowedBy(Symbols.PT_LAMBDA))
            {
                returnType = ParseTypeReference(allowVoid: true);
            }

            using (scopeStack.Scope(ScopeType.FUNCTION))
            {
                Statement body;
                if (Lexer.TestSymbol(Symbols.PT_LAMBDA))
                {
                    var arrow = Lexer.NextRangeOfKind(Symbols.PT_LAMBDA);
                    body = ParseExpressionBody(returnType?.DisplayName == "void");
                    SetRange(body, arrow, Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON));
                }
                else
                {
                    body = ParseBlock();
                }
                var declaration = new FunctionDeclaration(
                    access,
                    functionName,
                    arguments,
                    body,
                    flags,
                    returnType);
                return SetRange(declaration, (functionName?.Range ?? leftParenRange), body.Range);
            }
        }

        private Statement ParseDeclare(MemberAccess access = MemberAccess.Internal)
        {
            var start = this.Lexer.NextRangeOfKind(Symbols.KW_DECLARE);
            if (!Root.IsGlobalDeclarationFile)
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, start, "declare is only allowed inside @global() declaration files.");
            }

            if (PeekToken(0) is IdentifierToken { Value: "type" })
            {
                if (PeekToken(1) is IdentifierToken &&
                    PeekSymbol(2) == Symbols.PT_LEFTPARENTHESIS)
                {
                    return ParseFunctionTypeDeclaration(
                        access,
                        start,
                        isDeclare: true);
                }
                return ParseAmbientDeclaration(start);
            }

            if (this.Lexer.TestNext(Symbols.KW_FUNC))
            {
                var funcName = this.Lexer.NextOfKind<IdentifierToken>();
                this.Lexer.Expect(Symbols.PT_LEFTPARENTHESIS);
                var arguments = this.ParseFunctionArguments();
                // ParseFunctionArguments consumes the )
                TypeReference returnType = null;
                if (IsTypeReferenceFollowedBy(Symbols.PT_SEMICOLON))
                {
                    returnType = ParseTypeReference(allowVoid: true);
                }
                var semiRange = this.Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
                var declaration = new FunctionDeclaration(
                    access,
                    funcName,
                    arguments,
                    null,
                    FunctionFlags.Declare,
                    returnType: returnType);
                if (declaration.Signature.IsStrong)
                    ValidateSignatureParameters(arguments);
                return SetRange(declaration, start, semiRange);
            }
            if (this.Lexer.TestSymbol(Symbols.KW_VAR) || this.Lexer.TestSymbol(Symbols.KW_CONST))
            {
                var declaration = ParseVariableDeclaration(access);
                if (declaration is VariableDeclaration variable && variable.Name != null && variable.Initializer == null && variable.Pattern == null)
                {
                    variable.IsDeclare = true;
                    return SetRange(variable, start, variable.Range);
                }

                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, declaration.Range, "Declare variables must use a single external variable name without an initializer.");
            }

            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, this.Lexer.LookAtHead(), "The Declare keyword only allows the declaration of external methods, variables, or types");
        }

        private AmbientDeclaration ParseAmbientDeclaration(SourceSpan start)
        {
            Lexer.NextOfKind<IdentifierToken>();
            var name = Lexer.NextOfKind<IdentifierToken>();
            if (string.Equals(name.Value, "void", StringComparison.Ordinal))
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    Lexer.FullPath,
                    name,
                    "Type declaration 'void' conflicts with a built-in type.");
            }
            Lexer.Expect(Symbols.PT_LEFTBRACE);
            var members = new List<AmbientMemberDeclaration>();
            while (!Lexer.TestSymbol(Symbols.PT_RIGHTBRACE))
                members.Add(ParseAmbientMember());

            var close = Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACE);
            Lexer.TestNext(Symbols.PT_SEMICOLON);
            return SetRange(new AmbientDeclaration(AmbientDeclarationKind.Type, name, members), start, close);
        }

        private void ValidateAmbientMembers(AmbientDeclaration type)
        {
            var groups = new Dictionary<(string, bool), AmbientMemberDeclaration>();
            var hasConstructor = false;
            foreach (var member in type.Members)
            {
                if (member.Kind == AmbientMemberKind.Constructor)
                {
                    if (hasConstructor)
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, member.Range,
                            $"Duplicate constructor in ambient type '{type.Name.Value}'.");
                    hasConstructor = true;
                    continue;
                }

                var key = (member.Name.Value, member.IsStatic);
                if (groups.TryAdd(key, member)) continue;
                var previous = groups[key];
                while (true)
                {
                    if (previous.Kind != AmbientMemberKind.Function || member.Kind != AmbientMemberKind.Function ||
                        previous.HasSameParameters(member))
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, member.Name,
                            $"Duplicate ambient member '{member.Name.Value}' in '{type.Name.Value}'.");
                    if (previous.NextOverload == null) break;
                    previous = previous.NextOverload;
                }
                previous.NextOverload = member;
            }
        }

        private AmbientMemberDeclaration ParseAmbientMember()
        {
            var start = Lexer.LookAtHead().Range;
            var isStatic = false;
            if (PeekToken(0) is IdentifierToken { Value: "static" })
            {
                Lexer.Next();
                isStatic = true;
            }

            if (PeekToken(0) is IdentifierToken { Value: "constructor" })
            {
                var constructor = Lexer.NextOfKind<IdentifierToken>();
                if (isStatic)
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        Lexer.FullPath,
                        constructor,
                        "Constructors are only valid as instance members of ambient types.");
                }
                Lexer.Expect(Symbols.PT_LEFTPARENTHESIS);
                var parameters = ParseAmbientFunctionArguments();
                var end = Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
                return SetRange(
                    new AmbientMemberDeclaration(
                        AmbientMemberKind.Constructor,
                        constructor,
                        false,
                        parameters),
                    start,
                    end);
            }

            if (Lexer.TestNext(Symbols.KW_FUNC))
            {
                var name = NextAmbientMemberName();
                Lexer.Expect(Symbols.PT_LEFTPARENTHESIS);
                var parameters = ParseAmbientFunctionArguments();
                TypeReference returnType = null;
                if (IsTypeReferenceFollowedBy(Symbols.PT_SEMICOLON))
                {
                    returnType = ParseTypeReference(allowVoid: true);
                }
                if (Lexer.TestSymbol(Symbols.PT_LEFTBRACE))
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        Lexer.FullPath,
                        Lexer.LookAtHead(),
                        "Ambient functions cannot have bodies.");
                }
                var end = Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
                return SetRange(
                    new AmbientMemberDeclaration(
                        AmbientMemberKind.Function,
                        name,
                        isStatic,
                        parameters,
                        returnType),
                    start,
                    end);
            }

            if (Lexer.TestSymbol(Symbols.KW_CONST) || Lexer.TestSymbol(Symbols.KW_VAR))
            {
                var isConst = Lexer.TestNext(Symbols.KW_CONST);
                if (!isConst)
                {
                    Lexer.Expect(Symbols.KW_VAR);
                }
                TypeReference declaredType = null;
                if (IsAmbientFieldType())
                {
                    declaredType = ParseTypeReference();
                }
                var name = NextAmbientMemberName();
                object constant = null;
                var hasConstant = Lexer.TestNext(Symbols.OP_ASSIGNMENT);
                if (hasConstant)
                {
                    if (!isStatic || !isConst)
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                            name, "Instance and writable ambient fields cannot have initializers.");
                    if (!NativeLiteral.TryReadConstant(ParseExpression(0), declaredType?.DisplayName, out constant))
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                            name, "Static constants require a literal compatible with the declared type.");
                }
                var end = Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
                return SetRange(
                    new AmbientMemberDeclaration(
                        isConst ? AmbientMemberKind.Const : AmbientMemberKind.Var,
                        name,
                        isStatic,
                        returnType: declaredType) { HasConstantValue = hasConstant, ConstantValue = constant },
                    start,
                    end);
            }

            if (!isStatic &&
                IsAmbientFieldType())
            {
                var declaredType = ParseTypeReference();
                var name = NextAmbientMemberName();
                if (Lexer.TestSymbol(Symbols.OP_ASSIGNMENT))
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        Lexer.FullPath,
                        Lexer.LookAtHead(),
                        "Ambient fields cannot have initializers.");
                }
                var end = Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
                return SetRange(
                    new AmbientMemberDeclaration(
                        AmbientMemberKind.Var,
                        name,
                        false,
                        returnType: declaredType),
                    start,
                    end);
            }

            throw new AuroraCompilationException(
                AuroraCompilationStage.Parsing,
                Lexer.FullPath,
                Lexer.LookAtHead(),
                "Ambient types only allow constructors, fields, methods, and static const/var/func members.");
        }

        private Token NextAmbientMemberName()
        {
            return Lexer.NextOfToken<IdentifierToken, KeywordToken>();
        }

        private IReadOnlyList<ParameterDeclaration> ParseAmbientFunctionArguments()
        {
            var parameters = ParseFunctionArguments();
            var optional = false;
            foreach (var parameter in parameters)
            {
                if (parameter.Initializer != null)
                {
                    if (!NativeLiteral.IsValid(NativeLiteral.Read(parameter.Initializer), parameter.DeclaredType?.DisplayName))
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                            parameter.Range, "Ambient parameter defaults must be literals compatible with the declared type.");
                    optional = true;
                }
                else if (optional && !parameter.IsSpreadOperator)
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                        parameter.Range, "Required parameters cannot follow an optional parameter.");
            }
            return parameters;
        }

        private bool IsAmbientFieldType()
        {
            return IsTypeReferenceFollowedByIdentifier();
        }

        private bool IsTypeReferenceFollowedByIdentifier()
        {
            return PeekToken(0) is IdentifierToken &&
                (PeekToken(1) is IdentifierToken ||
                    (PeekSymbol(1) == Symbols.PT_DOT &&
                        PeekToken(2) is IdentifierToken &&
                        PeekToken(3) is IdentifierToken));
        }

        // Patterns are flat. Stop at the first expression-only token, without
        // materializing tokens or speculatively parsing a block or literal.
        private bool StartsDestructuringAssignment(Symbols closing)
        {
            for (var i = Lexer.Position + 1; i + 1 < Lexer.TokenCount; i++)
            {
                var symbol = Lexer.GetSymbolAt(i);
                if (symbol == closing) return Lexer.GetSymbolAt(i + 1) == Symbols.OP_ASSIGNMENT;
                if (symbol != null && symbol != Symbols.PT_COMMA && symbol != Symbols.PT_COLON &&
                    symbol != Symbols.OP_SPREAD) return false;
            }
            return false;
        }

        private Expression ParseObjectDestructuringPattern()
        {
            var token = this.Lexer.NextRangeOfKind(Symbols.PT_LEFTBRACE);
            var pattern = new ObjectDestructuringPattern();

            while (true)
            {
                if (this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACE)) break;

                var rest = Lexer.TestNext(Symbols.OP_SPREAD);
                var key = rest ? null : Lexer.NextOfKind<IdentifierToken>();
                var target = rest || Lexer.TestNext(Symbols.PT_COLON) ? Lexer.NextOfKind<IdentifierToken>() : key;
                pattern.Properties.Add(new(key, new NameExpression(target) { Range = target.Range, Parent = pattern }));

                if (this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACE)) break;
                this.Lexer.Expect(Symbols.PT_COMMA);
                if (rest && !Lexer.TestSymbol(Symbols.PT_RIGHTBRACE))
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                        target, "Object rest must be the final binding.");
            }
            var rightBrace = this.Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACE);

            return SetRange(pattern, token, rightBrace);
        }

        private Expression ParseArrayDestructuringPattern()
        {
            var token = this.Lexer.NextRangeOfKind(Symbols.PT_LEFTBRACKET);
            var pattern = new ArrayDestructuringPattern();
            var hasRest = false;

            while (true)
            {
                if (this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACKET)) break;

                if (Lexer.TestNext(Symbols.PT_COMMA))
                {
                    pattern.Elements.Add(null);
                    continue;
                }

                var start = Lexer.PeekRange();
                var rest = Lexer.TestNext(Symbols.OP_SPREAD);
                var elemName = this.Lexer.NextOfKind<IdentifierToken>();
                Expression target = new NameExpression(elemName) { Range = elemName.Range };
                if (rest)
                {
                    if (hasRest)
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                            elemName, "Array destructuring allows only one rest binding.");
                    hasRest = true;
                    target = SetRange(new SpreadExpression(target), start, elemName.Range);
                }
                target.Parent = pattern;
                pattern.Elements.Add(target);

                if (this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACKET)) break;
                this.Lexer.Expect(Symbols.PT_COMMA);
            }
            var rightBracket = this.Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACKET);

            return SetRange(pattern, token, rightBracket);
        }

        private Statement ParseVariableDeclaration(MemberAccess access = MemberAccess.Internal)
        {
            var isConst = false;
            SourceSpan start;
            if (this.Lexer.TestSymbol(Symbols.KW_CONST))
            {
                start = this.Lexer.NextRangeOfKind(Symbols.KW_CONST);
                isConst = true;
            }
            else if (this.Lexer.TestSymbol(Symbols.KW_VAR)) start = this.Lexer.NextRangeOfKind(Symbols.KW_VAR);
            else throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, this.Lexer.LookAtHead(), "Variable declaration should be placed after var/const");

            VariableDeclarationGroup group = null;
            var itemStart = start;
            while (true)
            {
                VariableDeclaration variable;
                var symbol = Lexer.PeekSymbol();
                if (symbol == Symbols.PT_LEFTBRACE || symbol == Symbols.PT_LEFTBRACKET)
                {
                    var isObject = symbol == Symbols.PT_LEFTBRACE;
                    Expression pattern = isObject ? ParseObjectDestructuringPattern() : ParseArrayDestructuringPattern();
                    Lexer.Expect(Symbols.OP_ASSIGNMENT);
                    var init = ParseRequiredExpression(isObject ? "Object destructuring initializer" : "Array destructuring initializer");
                    variable = new VariableDeclaration(access, isConst, pattern, init);
                }
                else
                {
                    var type = IsTypeReferenceFollowedByIdentifier() ? ParseTypeReference() : null;
                    var name = Lexer.NextOfKind<IdentifierToken>();
                    var init = Lexer.TestNext(Symbols.OP_ASSIGNMENT) ? ParseRequiredExpression("Variable initializer") : null;
                    variable = new VariableDeclaration(access, isConst, name, init) { DeclaredType = type };
                }

                var more = Lexer.TestSymbol(Symbols.PT_COMMA);
                var end = Lexer.NextRangeOfKind(more ? Symbols.PT_COMMA : Symbols.PT_SEMICOLON);
                SetRange(variable, itemStart, end);
                if (!more && group == null) return variable;
                (group ??= new VariableDeclarationGroup()).AddStatement(variable);
                if (!more) return SetRange(group, start, end);
                itemStart = Lexer.PeekRange();
            }
        }

        private Expression ParseRequiredExpression(string context)
        {
            var expression = ParseExpression(0);
            if (expression != null)
            {
                return expression;
            }

            var token = Lexer.LookAtHead();
            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, token, $"{context} requires an expression.");
        }

        private Statement ParseEnumDeclaration(MemberAccess access)
        {
            var start = this.Lexer.NextRangeOfKind(Symbols.KW_ENUM);
            var enumName = this.Lexer.NextOfKind<IdentifierToken>();
            var elements = this.ParseEnumBody();
            var enumDecl = new EnumDeclaration() { Elements = elements, Identifier = enumName, Access = access };
            return SetRange(enumDecl, start, this.Lexer.PreviousRange(1));
        }

        private List<EnumElement> ParseEnumBody()
        {
            this.Lexer.Expect(Symbols.PT_LEFTBRACE);
            var result = new List<EnumElement>(4);
            var elementValue = 0;
            while (true)
            {
                if (this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACE)) break;
                var elementName = this.Lexer.NextOfKind<IdentifierToken>();
                if (this.Lexer.TestNext(Symbols.OP_ASSIGNMENT))
                {
                    var token = this.Lexer.NextOfKind<ValueToken>();
                    if (token is not NumberToken numberToken) throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, token, "Enumeration types only apply to integers");
                    if (numberToken.NumberValue % 1 != 0 ||
                        numberToken.NumberValue < int.MinValue ||
                        numberToken.NumberValue > int.MaxValue)
                    {
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, token, "Enumeration values must be 32-bit integers.");
                    }
                    elementValue = (int)numberToken.NumberValue;
                }
                var enumElement = new EnumElement() { Name = elementName, Value = elementValue };
                result.Add(enumElement);
                elementValue++;
                this.Lexer.TestNext(Symbols.PT_COMMA);
            }
            this.Lexer.Expect(Symbols.PT_RIGHTBRACE);
            return result;
        }

        private Statement ParseForBlock()
        {
            using var scope = scopeStack.Scope(ScopeType.FOR);
            var start = Lexer.NextRangeOfKind(Symbols.KW_FOR);
            Lexer.Expect(Symbols.PT_LEFTPARENTHESIS);

            AstNode initializer;
            var keyword = Lexer.PeekSymbol();
            if (keyword == Symbols.KW_VAR || keyword == Symbols.KW_CONST)
            {
                var snapshot = Lexer.CreateSnapshot();
                var declaration = Lexer.NextRangeOfKind(keyword);
                var declaredType = IsTypeReferenceFollowedByIdentifier() ? ParseTypeReference() : null;
                if (PeekToken(0) is IdentifierToken name && PeekSymbol(1) == Symbols.OP_IN)
                {
                    Lexer.Next();
                    Lexer.Expect(Symbols.OP_IN);
                    var right = ParseExpression(0) ?? throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing, Lexer.FullPath, Lexer.LookAtHead(), "for-in expression requires a collection.");
                    var variable = new VariableDeclaration(MemberAccess.Internal, keyword == Symbols.KW_CONST, name, null)
                    {
                        DeclaredType = declaredType
                    };
                    return ParseForInBody(start, SetRange(variable, declaration, name.Range), SetDebug(new NameExpression(name), name), right);
                }
                Lexer.RestoreSnapshot(snapshot);
                initializer = ParseStatement();
            }
            else
            {
                initializer = ParseExpression(0);
                if (initializer is IncludedExpression membership && Lexer.TestSymbol(Symbols.PT_RIGHTPARENTHESIS))
                {
                    if (membership.Left is not NameExpression target)
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                            membership.Left.Range, "A for-in target must be a binding name.");
                    return ParseForInBody(start, null, target, membership.Right);
                }
                Lexer.Expect(Symbols.PT_SEMICOLON);
            }

            var condition = ParseExpression(0);
            Lexer.Expect(Symbols.PT_SEMICOLON);
            var increment = ParseExpression(0);
            if (increment != null && Lexer.TestSymbol(Symbols.PT_COMMA))
            {
                var group = new GroupExpression(Operator.Grouping);
                group.AddExpression(increment);
                while (Lexer.TestNext(Symbols.PT_COMMA))
                {
                    increment = ParseExpression(0) ?? throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing, Lexer.FullPath, Lexer.LookAtHead(), "Expected an expression after ',' in for increment.");
                    group.AddExpression(increment);
                }
                increment = SetRange(group, group.Expression.Range, increment.Range);
            }
            Lexer.Expect(Symbols.PT_RIGHTPARENTHESIS);
            var body = ParseStatement() ?? throw new AuroraCompilationException(
                AuroraCompilationStage.Parsing, Lexer.FullPath, start, "for body statement should not be empty");
            return SetRange(new ForStatement(condition, initializer, increment, body), start, body.Range);
        }

        private Statement ParseForInBody(SourceSpan start, VariableDeclaration declaration, NameExpression target, Expression collection)
        {
            Lexer.Expect(Symbols.PT_RIGHTPARENTHESIS);
            var iterator = SetRange(new InExpression(Operator.In, target, collection), target.Range, collection.Range);
            var body = ParseStatement() ?? throw new AuroraCompilationException(
                AuroraCompilationStage.Parsing, Lexer.FullPath, start, "for body statement should not be empty");
            // The iteration constant belongs to the body, including an unbraced single statement.
            if (declaration?.IsConst == true && (body is not BlockStatement || body is VariableDeclarationGroup))
            {
                var block = new BlockStatement { Range = body.Range };
                block.AddStatement(body);
                body = block;
            }
            return SetRange(new ForInStatement(declaration, iterator, body), start, body.Range);
        }

        private Statement ParseDoWhileBlock()
        {
            using var scope = scopeStack.Scope(ScopeType.FOR);
            var start = Lexer.NextRangeOfKind(Symbols.KW_DO);
            var body = ParseStatement() ?? throw new AuroraCompilationException(
                AuroraCompilationStage.Parsing, Lexer.FullPath, start, "do body statement should not be empty");
            Lexer.Expect(Symbols.KW_WHILE);
            Lexer.Expect(Symbols.PT_LEFTPARENTHESIS);
            var condition = ParseExpression(0) ?? throw new AuroraCompilationException(
                AuroraCompilationStage.Parsing, Lexer.FullPath, start, "do-while condition requires an expression.");
            Lexer.Expect(Symbols.PT_RIGHTPARENTHESIS);
            var end = Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
            return SetRange(new WhileStatement(condition, body, isDoWhile: true), start, end);
        }

        private Statement ParseWhileBlock()
        {
            using (scopeStack.Scope(ScopeType.FOR))
            {
                var range = this.Lexer.NextRangeOfKind(Symbols.KW_WHILE);
                this.Lexer.Expect(Symbols.PT_LEFTPARENTHESIS);
                var condition = this.ParseExpression(0);
                if (condition == null)
                {
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, range, "while condition requires an expression.");
                }
                this.Lexer.Expect(Symbols.PT_RIGHTPARENTHESIS);
                var body = this.ParseStatement();
                if (body == null) throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, range, "while body statement should not be empty");
                return SetRange(new WhileStatement(condition, body), range, body.Range);
            }
        }



        private Statement ParseIfBlock()
        {
            var range = this.Lexer.NextRangeOfKind(Symbols.KW_IF);
            this.Lexer.Expect(Symbols.PT_LEFTPARENTHESIS);
            var condition = this.ParseExpression(0);
            if (condition == null)
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, range, "if condition requires an expression.");
            }
            this.Lexer.Expect(Symbols.PT_RIGHTPARENTHESIS);

            var body = this.ParseStatement();
            if (body == null) throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, range, "if body statement should not be empty");

            Statement elseStatement = null;
            if (this.Lexer.TestSymbol(Symbols.KW_ELSE))
            {
                elseStatement = this.ParseElseBlock();
            }

            return SetRange(new IfStatement(condition, body, elseStatement), range, (elseStatement ?? body).Range);
        }

        private Statement ParseElseBlock()
        {
            var start = this.Lexer.NextRangeOfKind(Symbols.KW_ELSE);
            var body = this.Lexer.TestSymbol(Symbols.KW_IF) ? ParseIfBlock() : ParseStatement();
            if (body == null) throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, this.Lexer.Previous(), "else body statement should not be empty");

            var block = new BlockStatement();
            block.AddStatement(body);
            return SetRange(block, start, body.Range);
        }

        // A contextual control word followed by a call without a block is an ordinary identifier.
        private bool HasControlBlock()
        {
            var depth = 1;
            for (var i = Lexer.Position + 2; i + 1 < Lexer.TokenCount; i++)
            {
                var symbol = Lexer.GetSymbolAt(i);
                if (symbol == Symbols.PT_LEFTPARENTHESIS) depth++;
                if (symbol == Symbols.PT_RIGHTPARENTHESIS && --depth == 0)
                    return Lexer.GetSymbolAt(i + 1) == Symbols.PT_LEFTBRACE;
            }
            return false;
        }

        private SyncStatement ParseSync()
        {
            Lexer.NextSymbol(out var start);
            Lexer.Expect(Symbols.PT_LEFTPARENTHESIS);
            var target = ParseRequiredExpression("Sync target");
            var timeout = Lexer.TestNext(Symbols.PT_COMMA) ? ParseRequiredExpression("Sync timeout") : null;
            Lexer.Expect(Symbols.PT_RIGHTPARENTHESIS);
            var body = ParseBlock();
            var keyword = SourceSpan.None;
            BlockStatement failed = null;
            if (PeekSymbol(1) == Symbols.PT_LEFTBRACE && Lexer.PeekIdentifier() == Symbols.CTX_FAILED)
            {
                Lexer.NextSymbol(out keyword);
                if (timeout == null)
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, keyword,
                        "A failed block requires a sync timeout.");
                failed = ParseBlock();
            }
            return SetRange(new SyncStatement(target, timeout, body, keyword, failed), start, (failed ?? body).Range);
        }

        private TryStatement ParseTryStatement()
        {
            var range = this.Lexer.NextRangeOfKind(Symbols.KW_TRY);

            var body = this.ParseBlock();
            Token catchVar = null;
            Statement catchBody = null;
            Statement finallyBody = null;
            var hasRethrow = false;

            if (this.Lexer.TestSymbol(Symbols.KW_CATCH))
            {
                this.Lexer.Expect(Symbols.KW_CATCH);
                if (this.Lexer.TestSymbol(Symbols.PT_LEFTPARENTHESIS))
                {
                    this.Lexer.Expect(Symbols.PT_LEFTPARENTHESIS);
                    catchVar = this.Lexer.NextOfKind<IdentifierToken>();
                    this.Lexer.Expect(Symbols.PT_RIGHTPARENTHESIS);
                }
                var outerRethrow = _catchHasRethrow;
                _catchHasRethrow = false;
                try
                {
                    using (scopeStack.Scope(ScopeType.CATCH))
                        catchBody = ParseBlock();
                    hasRethrow = _catchHasRethrow;
                }
                finally { _catchHasRethrow = outerRethrow; }
            }

            if (this.Lexer.TestSymbol(Symbols.KW_FINALLY))
            {
                this.Lexer.Expect(Symbols.KW_FINALLY);
                finallyBody = this.ParseBlock();
            }

            return SetRange(new TryStatement(body, catchVar, catchBody, finallyBody, hasRethrow), range, (finallyBody ?? catchBody ?? body).Range);
        }

        private ThrowStatement ParseThrowStatement()
        {
            var range = this.Lexer.NextRangeOfKind(Symbols.KW_THROW);

            if (Lexer.TestSymbol(Symbols.PT_SEMICOLON))
            {
                for (var i = scopeStack.Count - 1; i >= 0 && scopeStack[i] != ScopeType.FUNCTION; i--)
                {
                    if (scopeStack[i] == ScopeType.CATCH)
                    {
                        _catchHasRethrow = true;
                        return SetRange(new ThrowStatement(null), range, Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON));
                    }
                }
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, range, "A bare throw is only valid inside a catch block.");
            }
            var exp = ParseExpression(0) ?? throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, range, "throw requires an expression.");
            var semi = this.Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);

            return SetRange(new ThrowStatement(exp), range, semi);
        }

        private Statement ParseContinueStatement()
        {
            var range = this.Lexer.NextRangeOfKind(Symbols.KW_CONTINUE);
            if (!IsInsideLoop())
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, range, "continue statement must be inside a loop.");
            }
            var semi = this.Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
            return SetRange(new ContinueStatement(), range, semi);
        }


        private Statement ParseBreakStatement()
        {
            var range = this.Lexer.NextRangeOfKind(Symbols.KW_BREAK);
            if (!IsInsideLoop(allowSwitch: true))
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, range, "break statement must be inside a loop or switch.");
            }
            var semi = this.Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
            return SetRange(new BreakStatement(), range, semi);
        }


        private Statement ParseDebuggerStatement()
        {
            var range = this.Lexer.NextRangeOfKind(Symbols.KW_DEBUGGER);
            var semi = this.Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
            return SetRange(new DebuggerStatement(), range, semi);
        }




        private Statement ParseReturnStatement()
        {
            var range = this.Lexer.NextRangeOfKind(Symbols.KW_RETURN);
            // Check if next is ; (void return)
            if (this.Lexer.TestSymbol(Symbols.PT_SEMICOLON))
            {
                var semi = this.Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
                return SetRange(new ReturnStatement(null), range, semi);
            }
            var exp = this.ParseExpression(0);
            var endSemi = this.Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
            return SetRange(new ReturnStatement(exp), range, endSemi);
        }

        private Statement ParseDeleteStatement()
        {
            var range = this.Lexer.NextRangeOfKind(Symbols.KW_DELETE);
            var exp = this.ParseExpression(0);
            if (exp == null)
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, range, "delete requires an expression.");
            }
            var semi = this.Lexer.NextRangeOfKind(Symbols.PT_SEMICOLON);
            return SetRange(new DeleteStatement(exp), range, semi);
        }
        private Expression ParseObjectConstructor()
        {
            return ParseObjectConstructor(this.Lexer.NextRangeOfKind(Symbols.PT_LEFTBRACE));
        }

        private Expression ParseObjectConstructor(SourceSpan token)
        {
            var constructExpression = new MapExpression(Operator.ObjectLiteral);
            while (true)
            {
                if (this.Lexer.IsAtEnd) throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, this.Lexer.LookAtHead(), "Unexpected end of file in object constructor");
                if (this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACE)) break;

                // Spread ...
                if (this.Lexer.TestNext(Symbols.OP_SPREAD))
                {
                    var value = ParseExpression(0);
                    if (value == null)
                    {
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, this.Lexer.LookAtHead(), "Spread requires an expression.");
                    }
                    var spread = new SpreadExpression(value);
                    constructExpression.AddEntry(spread);
                    this.Lexer.TestNext(Symbols.PT_COMMA);
                    continue;
                }

                Token varName = this.Lexer.TestNextOfKind<IdentifierToken>();
                if (varName == null) varName = this.Lexer.TestNextOfKind<StringToken>();
                if (varName == null) varName = this.Lexer.TestNextOfKind<NumberToken>();
                if (varName == null) varName = this.Lexer.TestNextOfKind<BooleanToken>();
                if (varName == null) varName = this.Lexer.TestNextOfKind<NullToken>();

                if (varName == null) throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, this.Lexer.Next(), "Invalid Map construction syntax");

                if (this.Lexer.TestNext(Symbols.PT_COLON))
                {
                    var value = ParseExpression(0);
                    if (value == null)
                    {
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, varName, "Object property value requires an expression.");
                    }
                    var newExp = new MapKeyValueExpression(varName, value);
                    SetRange(newExp, varName.Range, value.Range);
                    constructExpression.AddEntry(newExp);
                }
                else
                {
                    // Shorthand { x } -> { x: x }
                    var nameToken = new NameExpression(varName);
                    SetRange(nameToken, varName.Range, varName.Range);
                    var kv = new MapKeyValueExpression(varName, nameToken);
                    SetRange(kv, varName.Range, varName.Range);
                    constructExpression.AddEntry(kv);
                }

                if (this.Lexer.TestNext(Symbols.PT_COMMA))
                {
                    if (this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACE)) break;
                }
            }
            var rightBrace = this.Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACE);
            return SetRange(constructExpression, token, rightBrace);
        }

        // =================================================================================
        // Native TDoc literal syntax
        // =================================================================================

        private enum TDocPosition { Root, Member, Element }

        private TypedDocumentExpression ParseTDocValue(TDocPosition position = TDocPosition.Root,
            TypeReference memberType = null, bool ambiguous = false)
        {
            var first = Lexer.LookAtHead();
            var start = first.Range;
            RejectTDocInterpolation();
            var type = memberType;
            if (first is IdentifierToken && IsTDocTypePrefix(position, first.Value))
            {
                type = _scriptTDoc ? ParseTypeReference() : new TypeReference(Lexer.Next());
                RejectTDocInterpolation();
            }

            if (_scriptTDoc && position == TDocPosition.Root && Lexer.TestNext(Symbols.PT_LEFTPARENTHESIS))
            {
                var operand = ParseTDocOperand();
                var end = Lexer.NextRangeOfKind(Symbols.PT_RIGHTPARENTHESIS);
                return SetRange(new TypedDocumentExpression(operand, type, type == null
                    ? TypedDocumentValueKind.Expression : TypedDocumentValueKind.Construction), start, end);
            }

            // Keep the exact text of standalone numeric tokens for wide integers and dates.
            if (_scriptTDoc && position != TDocPosition.Root && type == memberType && !IsTDocLiteralValue(first))
            {
                if (first.Symbol == Symbols.OP_ASSIGNMENT)
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, first,
                        TDocPathMessage("TDoc members use '[Type] name value' without '='."));
                var operand = ParseTDocOperand();
                return SetRange(new TypedDocumentExpression(operand, type, TypedDocumentValueKind.Expression),
                    operand.Range, operand.Range);
            }

            var value = ParseTDocRawValue();
            ValidateTDocType(type?.Name, value, first, ambiguous ? memberType?.Token : null);
            if (memberType != null && type != memberType)
            {
                ValidateTDocType(memberType.Name, value, first);
                type = memberType;
            }
            return SetRange(new TypedDocumentExpression(value, type, TypedDocumentValueKind.Literal), start, value.Range);
        }

        private bool IsTDocLiteralValue(Token first)
        {
            if (first.Symbol == Symbols.PT_LEFTBRACE || first.Symbol == Symbols.PT_LEFTBRACKET) return true;
            int length;
            if (first is ValueToken { Type: not Tokens.ValueType.StringTemplate }) length = 1;
            else if (first.Symbol == Symbols.OP_SUBTRACT && PeekToken(1) is NumberToken) length = 2;
            else return false;
            var next = PeekSymbol(length);
            return next == Symbols.PT_COMMA || next == Symbols.PT_RIGHTBRACKET || next == Symbols.PT_RIGHTBRACE;
        }

        private void RejectTDocInterpolation()
        {
            if (!IsTDocInterpolationStart()) return;
            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, Lexer.LookAtHead(),
                _scriptTDoc ? "Use 'name expression', an array expression, or 'tdoc (expression)' instead of $(expression)."
                            : "Standalone TDoc documents do not support $(expression); use a literal value.");
        }

        private Expression ParseTDocOperand()
        {
            RejectTDocInterpolation();
            return ParseExpression(0) ?? throw new AuroraCompilationException(AuroraCompilationStage.Parsing,
                Lexer.FullPath, Lexer.LookAtHead(), TDocPathMessage("A TDoc value requires an expression."));
        }

        private Expression ParseTDocRawValue()
        {
            var token = this.Lexer.LookAtHead();
            if (token.Symbol == Symbols.PT_LEFTBRACE)
            {
                return ParseTDocObject(this.Lexer.NextRangeOfKind(Symbols.PT_LEFTBRACE));
            }
            if (token.Symbol == Symbols.PT_LEFTBRACKET)
            {
                return ParseTDocArray(this.Lexer.NextRangeOfKind(Symbols.PT_LEFTBRACKET));
            }
            if (token is ValueToken valueToken)
            {
                if (valueToken.Type == Tokens.ValueType.StringTemplate)
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        this.Lexer.FullPath,
                        token,
                        "TDoc string values must be quoted literals.");
                }
                if (valueToken is NumberToken numeric) numeric.ReadDocumentInteger(Lexer.InputData);
                this.Lexer.Next();
                return SetRange(new LiteralExpression(valueToken), valueToken.Range, valueToken.Range);
            }

            // TDoc numbers are still AuroraScript Number values, including a
            // leading minus. Do not admit arbitrary unary expressions here.
            if (token.Symbol == Symbols.OP_SUBTRACT && PeekToken(1) is NumberToken number)
            {
                number.ReadDocumentInteger(Lexer.InputData);
                var minus = this.Lexer.Next();
                this.Lexer.Next();
                var literal = SetRange(new LiteralExpression(number), number.Range, number.Range);
                var unary = new UnaryExpression(Operator.Negate, UnaryType.Prefix, literal);
                return SetRange(unary, minus.Range, number.Range);
            }

            throw new AuroraCompilationException(
                AuroraCompilationStage.Parsing,
                this.Lexer.FullPath,
                token,
                _scriptTDoc ? "Use a TDoc literal or 'name expression' for a computed member."
                            : "TDoc values must be literals, arrays or objects.");
        }

        private Expression ParseTDocArray(SourceSpan start)
        {
            var array = new ArrayLiteralExpression();
            while (!this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACKET))
            {
                if (this.Lexer.IsAtEnd)
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        this.Lexer.FullPath,
                        this.Lexer.LookAtHead(),
                        "Unexpected end of file in TDoc array.");
                }

                PushTDocIndex(array.Elements.Count);
                try
                {
                    array.AddElement(ParseTDocValue(TDocPosition.Element));
                }
                finally
                {
                    PopTDocPath();
                }
                if (this.Lexer.TestNext(Symbols.PT_COMMA))
                {
                    if (this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACKET)) break;
                    continue;
                }
                if (!this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACKET))
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        this.Lexer.FullPath,
                        this.Lexer.LookAtHead(),
                        "TDoc array elements require a comma.");
                }
            }

            var end = this.Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACKET);
            return SetRange(array, start, end);
        }

        private Expression ParseTDocObject(SourceSpan start)
        {
            var map = new MapExpression(Operator.ObjectLiteral);
            var names = new HashSet<string>(StringComparer.Ordinal);

            while (!this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACE))
            {
                if (this.Lexer.IsAtEnd)
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        this.Lexer.FullPath,
                        this.Lexer.LookAtHead(),
                        "Unexpected end of file in TDoc object.");
                }

                var readOnly = false;
                Token readOnlyToken = null;
                var first = this.Lexer.LookAtHead();
                if (IsIdentifier(first, "readonly"))
                {
                    readOnly = true;
                    readOnlyToken = this.Lexer.Next();
                    first = this.Lexer.LookAtHead();
                }

                if (!IsTDocPropertyName(first))
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        this.Lexer.FullPath,
                        first,
                        "TDoc object property names must be identifiers or quoted strings.");
                }

                TypeReference memberType = null;
                bool ambiguous = false;
                if (_scriptTDoc && first is IdentifierToken && HasTDocMemberType(out ambiguous))
                {
                    if (ambiguous && !IsKnownTDocType(first.Value))
                    {
                        // A missing type never turns this into a legal untyped member.
                        // Editors can preview the quoted-key interpretation for fixes.
                        RejectTDocMember(first, $"Unknown TDoc type '{first.Value}'.");
                    }
                    else
                        memberType = ParseTypeReference();
                }

                var key = Lexer.Next();
                if (!_scriptTDoc && key is IdentifierToken)
                {
                    var next = Lexer.LookAtHead();
                    if ((next is IdentifierToken && !IsIdentifier(next, "$")) ||
                        (next is StringToken && IsTDocValueStart(PeekToken(1))))
                    {
                        memberType = new TypeReference(key);
                        key = Lexer.Next();
                    }
                }

                // An editor preview has no valid key to reserve. Keep reporting
                // independent errors even if two invalid declarations share a prefix.
                var invalidMemberName = ambiguous && memberType == null ? Lexer.LookAtHead() : null;
                var keyName = key.Value ?? string.Empty;
                if (invalidMemberName == null && !names.Add(keyName))
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        this.Lexer.FullPath,
                        key,
                        $"Duplicate TDoc property '{keyName}'.");
                }

                if (this.Lexer.TestNext(Symbols.PT_COLON))
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        this.Lexer.FullPath,
                        key,
                        "TDoc object members use 'name value' syntax; ':' is not supported.");
                }

                PushTDocProperty(keyName);
                Expression value;
                try
                {
                    var startsWithGroup = _scriptTDoc && memberType == null && key is IdentifierToken &&
                        Lexer.TestSymbol(Symbols.PT_LEFTPARENTHESIS);
                    var document = ParseTDocValue(TDocPosition.Member, memberType, ambiguous && !_templateOperand);
                    if (startsWithGroup && document.Value is not (LambdaExpression or NumericCastExpression))
                        RejectTDocMember(key, "Parentheses cannot disambiguate a TDoc member.");
                    value = document;
                    if (memberType != null) SetRange(value, memberType.Qualifier?.Range ?? memberType.Token.Range, value.Range);
                }
                finally
                {
                    PopTDocPath();
                }

                var entry = new MapKeyValueExpression(key, value, readOnly, readOnlyToken)
                {
                    InvalidTDocMemberName = invalidMemberName
                };
                SetRange(entry, memberType?.Qualifier?.Range ?? memberType?.Token.Range ?? key.Range, value.Range);
                map.AddEntry(entry);

                if (this.Lexer.TestNext(Symbols.PT_COMMA))
                {
                    if (this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACE)) break;
                    continue;
                }
                if (!this.Lexer.TestSymbol(Symbols.PT_RIGHTBRACE))
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        this.Lexer.FullPath,
                        this.Lexer.LookAtHead(),
                        "TDoc object members require a comma.");
                }
            }

            var end = this.Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACE);
            return SetRange(map, start, end);
        }

        private void ValidateTDocType(string typeName, Expression value, Token token, Token ambiguousType = null)
        {
            if (string.IsNullOrEmpty(typeName) || value == null) return;
            var raw = UnwrapTDocValue(value);
            var valid = typeName switch
            {
                "Null" => raw is LiteralExpression { Token: NullToken },
                "Object" => raw is MapExpression,
                "Array" => raw is ArrayLiteralExpression,
                "Int32Array" or "Int8Array" or "Float32Array" or "Float64Array" or "BooleanArray" or
                    "UInt8Array" or "Int16Array" or "UInt16Array" or "UInt32Array" or
                    "Int64Array" or "UInt64Array" => ValidateTDocPackedArray(typeName, raw, token),
                "String" => IsTDocScalar(raw, typeof(StringToken)),
                "Number" => TypedDocumentLiteralConstants.TryGetNumber(raw, out var number) && double.IsFinite(number),
                "Int64" or "int64" => TypedDocumentLiteralConstants.TryGetInt64(raw, out _),
                "UInt64" or "uint64" => TypedDocumentLiteralConstants.TryGetUInt64(raw, out _),
                "Float32" or "float32" => TypedDocumentLiteralConstants.TryGetNumber(raw, out var single) && float.IsFinite((float)single),
                "Float64" or "float64" => TypedDocumentLiteralConstants.TryGetNumber(raw, out var scalar) && double.IsFinite(scalar),
                _ when TypedDocumentNumbers.Resolve(typeName) is { } integerType =>
                    TypedDocumentLiteralConstants.TryGetInt64(raw, out var integer) &&
                    TypedDocumentNumbers.FitsInteger(integerType, integer) &&
                    TypedDocumentLiteralConstants.TryGetNumber(raw, out var numeric) && TypeCheckOps.IsInt64(numeric),
                "Boolean" => IsTDocScalar(raw, typeof(BooleanToken)),
                "StringBuffer" or "Path" => IsTDocScalar(raw, typeof(StringToken)),
                "Date" => ValidateTDocDate(raw),
                "Regex" => raw is MapExpression,
                "HashMap" => raw is ArrayLiteralExpression,
                _ => true // A host-registered alias is resolved by the backend.
            };
            if (!valid)
            {
                if (ambiguousType != null)
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, ambiguousType,
                        TDocPathMessage($"'{typeName}' is read as a type and does not accept this value shape. " +
                            $"To use it as the member name, add an explicit type before it or write \"{typeName}\"."), "AS2110");
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, token,
                    TDocPathMessage($"TDoc type '{typeName}' does not accept this value shape."));
            }
        }

        private bool ValidateTDocPackedArray(string typeName, Expression raw, Token token)
        {
            if (raw is not ArrayLiteralExpression array)
            {
                return false;
            }

            for (var index = 0; index < array.Elements.Count; index++)
            {
                var element = array.Elements[index];
                if (element is TypedDocumentExpression { IsComputed: true })
                {
                    continue;
                }

                var value = UnwrapTDocValue(element);
                if (TypedDocumentLiteralConstants.PackedElementError(typeName, value) is { } error)
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                        value.Range, TDocPathMessage(error, index));
            }
            return true;
        }

        private bool ValidateTDocDate(Expression raw)
        {
            if (TypedDocumentLiteralConstants.TryGetNumber(raw, out _))
            {
                var valid = TypedDocumentLiteralConstants.TryGetDateTicks(raw, out _);
                if (!valid)
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Parsing,
                        this.Lexer.FullPath,
                        raw.Range,
                        TDocPathMessage($"Date ticks must be an exactly representable integer in the range 0..{DateTimeOffset.MaxValue.Ticks}."));
                }
                return true;
            }
            if (raw is not LiteralExpression { Token: StringToken text }) return false;
            var format = _options.Runtime.DateTimeFormat;
            if (string.IsNullOrEmpty(format))
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    this.Lexer.FullPath,
                    raw.Range,
                    TDocPathMessage("EngineOptions.Runtime.DateTimeFormat cannot be null or empty."));
            }
            try
            {
                if (TypedDocumentBinder.TryParseDate(text.Value, format, out _))
                {
                    return true;
                }
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Parsing,
                    this.Lexer.FullPath,
                    raw.Range,
                    TDocPathMessage($"Invalid EngineOptions.Runtime.DateTimeFormat '{format}'."));
            }
            throw new AuroraCompilationException(
                AuroraCompilationStage.Parsing,
                this.Lexer.FullPath,
                raw.Range,
                TDocPathMessage($"Date value must match EngineOptions.Runtime.DateTimeFormat '{format}'."));
        }

        private void PushTDocProperty(string name)
        {
            (_tdocPath ??= new List<TDocPathSegment>(4)).Add(new TDocPathSegment(name));
        }

        private void PushTDocIndex(int index)
        {
            (_tdocPath ??= new List<TDocPathSegment>(4)).Add(new TDocPathSegment(index));
        }

        private void PopTDocPath()
        {
            if (_tdocPath is { Count: > 0 }) _tdocPath.RemoveAt(_tdocPath.Count - 1);
        }

        private string TDocPathMessage(string message, int? childIndex = null)
        {
            var path = FormatTDocPath(childIndex);
            return message + " (data path " + path + ")";
        }

        private string FormatTDocPath(int? childIndex = null)
        {
            var builder = new StringBuilder("$");
            var count = _tdocPath?.Count ?? 0;
            for (var i = 0; i < count; i++)
            {
                var segment = _tdocPath[i];
                if (segment.IsIndex)
                {
                    builder.Append('[').Append(segment.Index).Append(']');
                }
                else if (IsTDocPathIdentifier(segment.Property))
                {
                    builder.Append('.').Append(segment.Property);
                }
                else
                {
                    builder.Append("[\"");
                    foreach (var value in segment.Property ?? string.Empty)
                    {
                        if (value is '\\' or '"') builder.Append('\\');
                        builder.Append(value);
                    }
                    builder.Append("\"]");
                }
            }
            if (childIndex.HasValue) builder.Append('[').Append(childIndex.Value).Append(']');
            return builder.ToString();
        }

        private static bool IsTDocPathIdentifier(string value)
        {
            if (string.IsNullOrEmpty(value) || !IsTDocPathIdentifierStart(value[0])) return false;
            for (var i = 1; i < value.Length; i++)
            {
                var current = value[i];
                if (!IsTDocPathIdentifierStart(current) && !char.IsDigit(current)) return false;
            }
            return true;
        }

        private static bool IsTDocPathIdentifierStart(char value)
        {
            return value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' or '$' ||
                   value is >= '\u4e00' and <= '\u9fbb';
        }

        private readonly struct TDocPathSegment
        {
            internal TDocPathSegment(string property)
            {
                Property = property;
                Index = 0;
                IsIndex = false;
            }

            internal TDocPathSegment(int index)
            {
                Property = null;
                Index = index;
                IsIndex = true;
            }

            internal string Property { get; }
            internal int Index { get; }
            internal bool IsIndex { get; }
        }

        private static bool IsTDocScalar(Expression expression, Type tokenType)
        {
            return expression is LiteralExpression literal && tokenType.IsInstanceOfType(literal.Token);
        }

        private static Expression UnwrapTDocValue(Expression expression)
        {
            return expression is TypedDocumentExpression tdoc ? tdoc.Value : expression;
        }

        private void RejectTDocMember(Token key, string reason)
        {
            var message = $"{reason} Declare the member type explicitly or quote the name \"{key.Value}\".";
            var diagnostic = new AuroraCompilationDiagnostic(AuroraCompilationStage.Parsing, message, key.Range, code: "AS2109");
            if (ReportTDocMemberError == null) throw new AuroraCompilationException(new[] { diagnostic });
            ReportTDocMemberError(diagnostic);
        }

        // Two bare identifiers followed by an index, minus or single argument
        // always start a declaration. Neither whitespace nor type lookup selects
        // the grammar. Once a key is explicit, parse its value as an expression.
        private bool HasTDocMemberType(out bool ambiguous)
        {
            ambiguous = false;
            var second = PeekToken(1);
            if (second.Symbol == Symbols.PT_DOT)
                return PeekToken(2) is IdentifierToken && IsTDocPropertyName(PeekToken(3));
            if (!IsTDocPropertyName(second) || IsIdentifier(second, "$")) return false;

            var third = PeekToken(2);
            var symbol = third.Symbol;
            if (symbol == Symbols.PT_LEFTBRACKET || symbol == Symbols.PT_LEFTPARENTHESIS ||
                symbol == Symbols.OP_SUBTRACT)
            {
                if (symbol != Symbols.OP_SUBTRACT && !HasSingleTDocArgument(Lexer.Position + 2))
                    return symbol == Symbols.PT_LEFTBRACKET;
                ambiguous = second is IdentifierToken;
                return true;
            }
            if (symbol == Symbols.OP_ASSIGNMENT) return true; // Reject a legacy typed initializer at '='.
            if (symbol == Symbols.OP_INCREMENT || symbol == Symbols.OP_DECREMENT)
                return PeekToken(3) is IdentifierToken || PeekSymbol(3) == Symbols.PT_LEFTPARENTHESIS;
            if (third is IdentifierToken) return third.Value is not ("as" or "is");
            return third is ValueToken || symbol == Symbols.KW_TDOC || symbol == Symbols.PT_LEFTBRACE ||
                IsPrefixOperator(symbol);
        }

        // Empty/multiple array elements cannot be an index. Empty/multiple call
        // arguments cannot be a single grouped operand. Ignore nested delimiters.
        private bool HasSingleTDocArgument(int open)
        {
            int depth = 0;
            for (int i = open + 1; i < Lexer.TokenCount; i++)
            {
                var symbol = Lexer.GetSymbolAt(i);
                if (symbol == Symbols.PT_LEFTBRACKET || symbol == Symbols.PT_LEFTPARENTHESIS || symbol == Symbols.PT_LEFTBRACE)
                    depth++;
                else if (symbol == Symbols.PT_RIGHTBRACKET || symbol == Symbols.PT_RIGHTPARENTHESIS || symbol == Symbols.PT_RIGHTBRACE)
                {
                    if (depth == 0) return i != open + 1;
                    depth--;
                }
                else if (depth == 0 && symbol == Symbols.PT_COMMA) return false;
            }
            return true;
        }

        private bool IsTDocTypePrefix(TDocPosition position, string name)
        {
            if (_scriptTDoc && position == TDocPosition.Member) return false;
            var next = PeekToken(1);
            if (!_scriptTDoc) return IsTDocValueStart(next);
            if (position == TDocPosition.Root)
                return next.Symbol == Symbols.PT_LEFTPARENTHESIS ||
                    next.Symbol == Symbols.PT_DOT && PeekToken(2) is IdentifierToken || IsTDocValueStart(next);
            if (next.Symbol == Symbols.PT_LEFTBRACKET || next.Symbol == Symbols.OP_SUBTRACT)
                return IsTDocValueStart(next) && (IsKnownTDocType(name) ||
                    next.Symbol == Symbols.PT_LEFTBRACKET && !HasSingleTDocArgument(Lexer.Position + 1));
            return IsTDocValueStart(next);
        }

        private bool IsKnownTDocType(string name)
        {
            if (IsCheckTypeName(name) || TypedDocumentNumbers.Resolve(name) != null || name is "StringBuffer" or "Path" or "Date" or "Regex" or "HashMap" ||
                HostExportCatalog.Metadata(_options).TryGetNativeObject(name, out _) ||
                IsExternalTDocType?.Invoke(name) == true)
                return true;
            if (_options.Runtime.CLRTypes.Count != 0 &&
                (_tdocClrTypes ??= new ClrTypeCatalog(_options.Runtime)).TryGetType(name, 0, out _))
                return true;

            // Index module declarations only on the first ambiguous prefix. No value
            // lookup or speculative expression parse, including for forward references.
            if (!Lexer.ContainsIdentifier("type")) return false;
            if (_tdocDeclaredTypes == null)
            {
                _tdocDeclaredTypes = new HashSet<string>(StringComparer.Ordinal);
                int depth = 0;
                for (int i = 0; i + 2 < Lexer.TokenCount; i++)
                {
                    var token = Lexer.GetTokenInfo(i);
                    if (token.Symbol == Symbols.PT_LEFTBRACE) depth++;
                    else if (token.Symbol == Symbols.PT_RIGHTBRACE) depth--;
                    else if (depth == 0 && token.Kind == AuroraLexer.LexTokenKind.Identifier && token.Value == "type")
                    {
                        var id = Lexer.GetTokenInfo(i + 1);
                        var open = Lexer.GetTokenInfo(i + 2).Symbol;
                        if (id.Kind == AuroraLexer.LexTokenKind.Identifier &&
                            (open == Symbols.PT_LEFTBRACE || open == Symbols.PT_LEFTPARENTHESIS))
                            _tdocDeclaredTypes.Add(id.Value);
                    }
                }
            }
            return _tdocDeclaredTypes.Contains(name);
        }

        private bool IsTDocInterpolationStart()
        {
            var token = this.Lexer.LookAtHead();
            return IsIdentifier(token, "$") && PeekSymbol(1) == Symbols.PT_LEFTPARENTHESIS;
        }

        private bool IsTDocValueStart(Token token)
        {
            if (token is ValueToken || token.Symbol == Symbols.PT_LEFTBRACE || token.Symbol == Symbols.PT_LEFTBRACKET)
            {
                return true;
            }
            if (token.Symbol == Symbols.OP_SUBTRACT)
            {
                return PeekToken(2) is NumberToken;
            }
            return IsIdentifier(token, "$") && PeekSymbol(2) == Symbols.PT_LEFTPARENTHESIS;
        }

        private static bool IsTDocPropertyName(Token token)
        {
            return token is IdentifierToken or StringToken;
        }

        private static bool IsIdentifier(Token token, string value)
        {
            return token is IdentifierToken && StringComparer.Ordinal.Equals(token.Value, value);
        }

        private Token PeekToken(int offset) => Lexer.PeekToken(offset);

        private Symbols PeekSymbol(int offset)
        {
            return Lexer.GetSymbolAt(Math.Min(Lexer.Position + offset, Lexer.TokenCount - 1));
        }

        private IReadOnlyList<ParameterDeclaration> ParseFunctionArguments()
        {
            if (this.Lexer.TestSymbol(Symbols.PT_RIGHTPARENTHESIS))
            {
                this.Lexer.Expect(Symbols.PT_RIGHTPARENTHESIS);
                return Array.Empty<ParameterDeclaration>();
            }

            var arguments = new List<ParameterDeclaration>(4);
            var argumentNames = new HashSet<string>(StringComparer.Ordinal);
            var seenSpread = false;
            while (true)
            {
                TypeReference declaredType = null;
                if (PeekToken(0) is IdentifierToken &&
                    (PeekToken(1) is IdentifierToken ||
                        PeekSymbol(1) == Symbols.OP_SPREAD))
                {
                    declaredType = ParseTypeReference();
                }
                else if (PeekToken(0) is IdentifierToken &&
                    PeekSymbol(1) == Symbols.PT_DOT &&
                    PeekToken(2) is IdentifierToken &&
                    (PeekToken(3) is IdentifierToken ||
                        PeekSymbol(3) == Symbols.OP_SPREAD))
                {
                    declaredType = ParseTypeReference();
                }
                // Check for spread operator
                bool isSpread = this.Lexer.TestNext(Symbols.OP_SPREAD);
                if (seenSpread)
                {
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, this.Lexer.LookAtHead(), "Rest parameter must be the last parameter.");
                }
                seenSpread = isSpread;

                var varname = this.Lexer.NextOfKind<IdentifierToken>();
                if (!argumentNames.Add(varname.Value))
                {
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, varname, $"Duplicate parameter name '{varname.Value}'.");
                }
                Expression defaultValue = null;

                if (this.Lexer.TestNext(Symbols.OP_ASSIGNMENT))
                {
                    if (isSpread)
                    {
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, varname, "Rest parameter cannot have a default value.");
                    }
                    defaultValue = ParseExpression(0);
                    if (defaultValue == null)
                    {
                        throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, varname, "Parameter default value requires an expression.");
                    }
                }

                var param = SetRange(
                    new ParameterDeclaration((Byte)arguments.Count, varname, defaultValue),
                    declaredType?.Qualifier?.Range ??
                        declaredType?.Token.Range ??
                        varname.Range,
                    defaultValue?.Range ?? varname.Range);
                ValidateParameterDefault(defaultValue);
                param.IsSpreadOperator = isSpread;
                param.DeclaredType = declaredType;
                arguments.Add(param);

                if (Lexer.TestSymbol(Symbols.PT_RIGHTPARENTHESIS)) break;
                Lexer.Expect(Symbols.PT_COMMA);
                if (Lexer.TestSymbol(Symbols.PT_RIGHTPARENTHESIS)) break;
            }
            this.Lexer.Expect(Symbols.PT_RIGHTPARENTHESIS);
            return arguments;
        }

        private bool IsTypeReferenceFollowedBy(Symbols terminal)
        {
            return PeekToken(0) is IdentifierToken &&
                (PeekSymbol(1) == terminal ||
                    (PeekSymbol(1) == Symbols.PT_DOT &&
                        PeekToken(2) is IdentifierToken &&
                        PeekSymbol(3) == terminal));
        }

        private TypeReference ParseTypeReference(bool allowVoid = false)
        {
            var first = this.Lexer.NextOfKind<IdentifierToken>();
            if (!this.Lexer.TestNext(Symbols.PT_DOT))
            {
                if (!allowVoid && first.Value == "void")
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                        first, "Unknown type 'void'.");
                return new TypeReference(first);
            }
            return new TypeReference(
                first,
                this.Lexer.NextOfKind<IdentifierToken>());
        }

        private static bool IsCheckTypeName(string typeName)
        {
            return FlowValueTypeFacts.IsCheckedTypeName(typeName);
        }

        private void ValidateParameterDefault(Expression value)
        {
            if (value != null && value is not LiteralExpression)
                value.Accept(_defaultValidator ??= new DefaultValueValidator(Lexer.FullPath));
        }

        private DefaultValueValidator _defaultValidator;

        private sealed class DefaultValueValidator(string source) : IAstVisitor
        {
            protected override void VisitCallExpression(FunctionCallExpression node)
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, source, node.Range,
                    "A parameter default cannot contain a function call.");
            }
        }

        private Expression CreateLambda(Expression left)
        {
            var args = new List<ParameterDeclaration>();
            if (left is GroupExpression group)
            {
                foreach (var item in group.Expressions)
                {
                    var parameter = item as NameExpression;
                    Expression defaultValue = null;
                    if (item is AssignmentExpression { Left: NameExpression name } assignment)
                    {
                        parameter = name;
                        defaultValue = assignment.Right;
                        ValidateParameterDefault(defaultValue);
                    }
                    if (parameter == null) throw InvalidLambdaParameter(item);
                    foreach (var previous in args)
                        if (previous.Name.Value == parameter.Identifier.Value)
                            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                                parameter.Range, $"Duplicate parameter name '{parameter.Identifier.Value}'.");
                    args.Add(SetRange(new ParameterDeclaration((byte)args.Count, parameter.Identifier, defaultValue),
                        parameter.Range, item.Range));
                }
            }
            else if (left is NameExpression single)
                args.Add(SetRange(new ParameterDeclaration(0, single.Identifier, null), single.Range, single.Range));
            else throw InvalidLambdaParameter(left);

            // Ensure unique name
            var position = this.Lexer.PeekRange();
            var nameStr = "lambda_" + position.StartLine + "_" + position.StartColumn;
            var nameToken = new IdentifierToken() { Value = nameStr, LineNumber = position.StartLine };

            Statement bodyStmt;
            using (scopeStack.Scope(ScopeType.FUNCTION))
            {
                bodyStmt = Lexer.TestSymbol(Symbols.PT_LEFTBRACE)
                    ? ParseBlock()
                    : ParseExpressionBody(discardResult: false);
            }

            var funcDecl = new FunctionDeclaration(MemberAccess.Internal, nameToken, args, bodyStmt, FunctionFlags.Lambda);
            SetRange(funcDecl, left.Range, bodyStmt.Range);
            var lambda = new LambdaExpression(funcDecl);
            return SetRange(lambda, left.Range, bodyStmt.Range);
        }

        private BlockStatement ParseExpressionBody(bool discardResult)
        {
            var expression = ParseExpression(0);
            if (expression == null)
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath,
                    Lexer.PeekRange(), "Expected a function body expression.");

            var block = new BlockStatement { Range = expression.Range };
            Statement statement = discardResult ? new ExpressionStatement(expression) : new ReturnStatement(expression);
            statement.Range = expression.Range;
            block.AddStatement(statement);
            return block;
        }

        private AuroraCompilationException InvalidLambdaParameter(Expression expression) =>
            new(AuroraCompilationStage.Parsing, Lexer.FullPath, expression.Range,
                "Expected a lambda parameter name or a parameter with a default value.");

        private FunctionCallExpression ParseCallArguments(Expression target)
        {
            var call = new FunctionCallExpression(Operator.FunctionCall, target);
            while (!Lexer.TestSymbol(Symbols.PT_RIGHTPARENTHESIS))
            {
                call.AddArgument(ParseRequiredExpression("Function argument"));
                if (!Lexer.TestNext(Symbols.PT_COMMA)) break;
            }
            return call;
        }

        private Expression ParseNewExpression(Operator op, SourceSpan newRange, Token token)
        {
            if (IsTypeReferenceFollowedBy(Symbols.PT_LEFTBRACE))
            {
                var type = ParseTypeReference();
                var initializer = (MapExpression)ParseObjectConstructor();
                initializer.ConstructedType = type;
                return SetRange(initializer, newRange, initializer.Range);
            }

            var target = ParseExpression(Operator.FunctionCall.Precedence);
            if (target == null || !Lexer.TestSymbol(Symbols.PT_LEFTPARENTHESIS))
            {
                throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, token, $"Uncaught TypeError: {target} is not a constructor");
            }

            Lexer.NextRangeOfKind(Symbols.PT_LEFTPARENTHESIS);
            var callExp = ParseCallArguments(target);
            var rightParen = this.Lexer.NextRangeOfKind(Symbols.PT_RIGHTPARENTHESIS);
            SetRange(callExp, target.Range, rightParen);
            var newExp = new NewExpression(op, callExp);
            return SetRange(newExp, newRange, rightParen);
        }

        private void EnsureAssignableTarget(Expression target, Operator op)
        {
            if (target is NameExpression || target is GetPropertyExpression || target is GetElementExpression)
            {
                return;
            }

            throw new AuroraCompilationException(AuroraCompilationStage.Parsing, this.Lexer.FullPath, target?.Range ?? this.Lexer.PeekRange(), $"Operator '{op?.Symbol?.Name}' requires an assignable target.");
        }

        private T SetDebug<T>(T node, Token token) where T : AstNode
        {
            if (node == null) return null;
            if (token != null)
            {
                node.Range = token.Range;
            }
            else
            {
                node.Range = new SourceSpan
                {
                    FileName = this.Lexer.FullPath,
                    StartLine = this.Lexer.LineNumber,
                    StartColumn = this.Lexer.ColumnNumber,
                    EndLine = this.Lexer.LineNumber,
                    EndColumn = this.Lexer.ColumnNumber,
                    Offset = this.Lexer.Offset,
                    Length = 0
                };
            }
            return node;
        }

        private void SetSourceRecursive(AstNode node)
        {
            _sourceFileVisitor.Apply(node, this.Lexer.FullPath);
        }

        private void ValidateFunctionTypeNames()
        {
            if (Root.FunctionTypes.Count == 0) return;
            var functions = Root.Functions;
            for (var i = 0; i < functions.Count; i++)
            {
                var function = functions[i];
                if (function.Name != null && Root.TryGetFunctionType(function.Name.Value, out _))
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, function.Name,
                        $"Function type '{function.Name.Value}' conflicts with function body '{function.Name.Value}'.");
            }
        }

        private SourceSpan MergeRanges(SourceSpan start, SourceSpan end)
        {
            if (start.StartLine == -1) return end;
            if (end.StartLine == -1) return start;

            return new SourceSpan
            {
                FileName = start.FileName,
                StartLine = start.StartLine,
                StartColumn = start.StartColumn,
                EndLine = end.EndLine,
                EndColumn = end.EndColumn,
                Offset = start.Offset,
                Length = (end.Offset + end.Length) - start.Offset
            };
        }

        private T SetRange<T>(T node, SourceSpan start, SourceSpan end) where T : AstNode
        {
            if (node != null) node.Range = MergeRanges(start, end);
            return node;
        }
    }
}
