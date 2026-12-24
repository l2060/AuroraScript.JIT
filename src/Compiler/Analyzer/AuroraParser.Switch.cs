using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Tokens;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Analyzer
{
    internal partial class AuroraParser
    {
        private bool IsSwitchStart()
        {
            if (PeekSymbol(1) != Symbols.PT_LEFTPARENTHESIS || !IsIdentifier(PeekToken(0), "switch")) return false;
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

        private bool AtSwitchLabel()
        {
            if (Lexer.PeekSymbol() != null) return false;
            var token = PeekToken(0);
            if (IsIdentifier(token, "default")) return PeekSymbol(1) == Symbols.PT_COLON;
            if (!IsIdentifier(token, "case")) return false;
            // Keep calls, member access and assignments to a variable named case valid.
            return PeekToken(1) is IdentifierToken or ValueToken || PeekSymbol(1) == Symbols.OP_SUBTRACT;
        }

        private SwitchStatement ParseSwitch()
        {
            var start = Lexer.Next().Range;
            Lexer.Expect(Symbols.PT_LEFTPARENTHESIS);
            var selector = ParseRequiredExpression("Switch selector");
            Lexer.Expect(Symbols.PT_RIGHTPARENTHESIS);
            Lexer.Expect(Symbols.PT_LEFTBRACE);
            using var scope = scopeStack.Scope(ScopeType.SWITCH);
            var statement = new SwitchStatement(selector);
            do
            {
                if (!AtSwitchLabel() || statement.HasDefault)
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, Lexer.FullPath, Lexer.PeekRange(),
                        "Expected a case label. A single default must follow all cases.");
                var keyword = Lexer.Next();
                var labels = new List<Expression>();
                if (keyword.Value == "case")
                {
                    do
                    {
                        var label = ParseRequiredExpression("Case label");
                        label.Parent = statement;
                        labels.Add(label);
                    } while (Lexer.TestNext(Symbols.PT_COMMA));
                }
                else if (statement.Arms.Count == 0)
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, keyword, "Switch requires at least one case.");
                Lexer.Expect(Symbols.PT_COLON);
                var body = new BlockStatement { Parent = statement };
                while (!Lexer.TestSymbol(Symbols.PT_RIGHTBRACE) && !AtSwitchLabel() && !Lexer.IsAtEnd)
                {
                    var item = ParseStatement();
                    if (item is FunctionDeclaration function) body.AddFunction(function);
                    else if (item != null) body.AddStatement(item);
                }
                if (body.Statements.Count == 0 && body.Functions.Count == 0)
                    throw new AuroraCompilationException(AuroraCompilationStage.Parsing, keyword,
                        "Empty switch branch. Combine labels with a comma or use an explicit empty block.");
                statement.Arms.Add(new(labels, SetRange(body, keyword.Range, Lexer.PreviousRange(1))));
            } while (!Lexer.TestSymbol(Symbols.PT_RIGHTBRACE));
            return SetRange(statement, start, Lexer.NextRangeOfKind(Symbols.PT_RIGHTBRACE));
        }
    }
}
