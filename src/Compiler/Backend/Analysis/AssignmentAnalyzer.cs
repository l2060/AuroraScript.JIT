using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Binding;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Backend.Traversal;
using System;

namespace AuroraScript.Compiler.Backend.Analysis
{
    internal static class AssignmentAnalyzer
    {
        public static void Apply(CompileSession session, ModulePlan modulePlan)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(modulePlan);

            var analyzer = new Analyzer(session, modulePlan);
            analyzer.VisitModule();
        }

        private sealed class Analyzer
        {
            private readonly CompileSession _session;
            private readonly ModulePlan _modulePlan;
            private FunctionPlan _function;
            private int _scope;

            public Analyzer(CompileSession session, ModulePlan modulePlan)
            {
                _session = session;
                _modulePlan = modulePlan;
            }

            public void VisitModule()
            {
                var declaration = _modulePlan.Declaration;
                _function = _modulePlan.InitializerFunction;
                for (var i = 0; i < declaration.Statements.Count; i++) Visit(declaration.Statements[i]);

                for (var i = 0; i < declaration.Functions.Count; i++)
                {
                    VisitFunction(declaration.Functions[i]);
                }
            }

            public void Visit(AstNode node)
            {
                if (node == null)
                {
                    return;
                }

                switch (node)
                {
                    case NameExpression or LiteralExpression:
                        return;
                    case FunctionDeclaration function:
                        VisitFunction(function);
                        return;
                    case LambdaExpression lambda:
                        VisitFunction(lambda.Function);
                        return;
                    case BlockStatement block:
                        var previous = _scope;
                        _scope = GetScopeId(_function, block, previous);
                        for (var i = 0; i < block.Functions.Count; i++) Visit(block.Functions[i]);
                        for (var i = 0; i < block.Statements.Count; i++) Visit(block.Statements[i]);
                        _scope = previous;
                        return;
                    case VariableDeclaration variable:
                        Visit(variable.Initializer);
                        return;
                    case TryStatement tryStatement:
                        Visit(tryStatement.Body);
                        VisitCatch(tryStatement);
                        Visit(tryStatement.FinallyBody);
                        return;
                    case ForInStatement { Initializer: null } loop:
                        ValidateNameAssignment(loop.Iterator.Left);
                        Visit(loop.Iterator.Right);
                        Visit(loop.Body);
                        return;
                    case AssignmentExpression assignment:
                        ValidateAssignmentTarget(assignment.Left);
                        Visit(assignment.Right);
                        return;
                    case CompoundExpression compound:
                        ValidateAssignmentTarget(compound.Left);
                        Visit(compound.Right);
                        return;
                    case UnaryExpression unary when IsIncrementOrDecrement(unary.Operator):
                        ValidateAssignmentTarget(unary.Expression);
                        return;
                    case SetPropertyExpression setProperty:
                        Visit(setProperty.Object);
                        Visit(setProperty.Property);
                        Visit(setProperty.Value);
                        return;
                    case SetElementExpression setElement:
                        Visit(setElement.Object);
                        Visit(setElement.Index);
                        Visit(setElement.Value);
                        return;
                    case TypedDocumentExpression tdoc:
                        Visit(tdoc.Value);
                        return;
                    case CheckExpression check:
                        Visit(check.Value);
                        return;
                    case MapKeyValueExpression mapEntry:
                        Visit(mapEntry.Value);
                        return;
                }

                var visitor = new ChildVisitor(this);
                AstTraversal.VisitChildren(node, ref visitor);
            }

            private void VisitCatch(TryStatement statement)
            {
                if (statement.CatchBody == null)
                {
                    return;
                }

                var previous = _scope;
                if (statement.CatchBody is not BlockStatement)
                    _scope = GetScopeId(_function, statement, previous);
                Visit(statement.CatchBody);
                _scope = previous;
            }

            private void VisitFunction(FunctionDeclaration declaration)
            {
                if (declaration == null ||
                    declaration.Flags == FunctionFlags.Declare ||
                    !_modulePlan.TryGetFunction(declaration, out var function))
                {
                    return;
                }

                var previous = (_function, _scope);
                _function = function;
                _scope = GetScopeId(function, declaration.Body ?? declaration, 0);
                for (var i = 0; i < declaration.Parameters.Count; i++)
                    Visit(declaration.Parameters[i].Initializer);
                Visit(declaration.Body);
                (_function, _scope) = previous;
            }

            private void ValidateAssignmentTarget(Expression target)
            {
                if (target is DestructuringPattern pattern)
                {
                    for (var i = 0; i < pattern.Count; i++)
                        ValidateNameAssignment(pattern.TargetAt(i), requireBinding: true);
                    return;
                }

                if (target is GroupExpression group)
                {
                    ValidateAssignmentTarget(group.Expression);
                    return;
                }

                if (target is NameExpression name)
                {
                    ValidateNameAssignment(name);
                    return;
                }

                Visit(target);
            }

            private void ValidateNameAssignment(NameExpression name, bool requireBinding = false)
            {
                var value = name?.Identifier?.Value;
                if (string.IsNullOrEmpty(value))
                {
                    return;
                }

                var id = _function.ResolveLocal(value, _scope, name);
                if (id.IsValid)
                {
                    var local = _function.LocalSlots[id.Value];
                    if ((local.Flags & BackendSymbolFlags.Const) != 0)
                    {
                        ThrowConstAssignment(value, name);
                    }
                    return;
                }

                if (TryGetUpvalue(_function, value, out var upvalue))
                {
                    if (IsConstUpvalue(upvalue))
                    {
                        ThrowConstAssignment(value, name);
                    }
                    return;
                }

                if (!_modulePlan.TryGetSymbol(value, out var symbolId))
                {
                    if (requireBinding && !_modulePlan.Declaration.TryGetContext(value, out _))
                        throw new AuroraCompilationException(AuroraCompilationStage.Binding, name,
                            $"Destructuring target '{value}' is not declared.");
                    return;
                }
                var symbol = _session.Symbols[symbolId];
                if (symbol.HasFlag(BackendSymbolFlags.Const)) ThrowConstAssignment(value, name);
                if (symbol.Declaration is FunctionDeclaration declaration &&
                    _modulePlan.TryGetFunction(declaration, out var target))
                {
                    if (target.IsNativeDeclared)
                        throw new AuroraCompilationException(AuroraCompilationStage.Binding, name,
                            $"Native function '{value}' cannot be assigned.");
                    target.IsReassigned = true;
                }
            }

            private static int GetScopeId(FunctionPlan function, AstNode node, int fallback)
            {
                return node != null &&
                    function.LocalScopeByNode != null &&
                    function.LocalScopeByNode.TryGetValue(node, out var scopeId)
                    ? scopeId
                    : fallback;
            }

            private static bool TryGetUpvalue(FunctionPlan function, string name, out UpvalueSlot slot)
            {
                var upvalues = function.UpvalueSlots;
                for (var i = 0; i < upvalues.Length; i++)
                {
                    if (upvalues[i].Name == name)
                    {
                        slot = upvalues[i];
                        return true;
                    }
                }

                slot = default;
                return false;
            }

            private bool IsConstUpvalue(UpvalueSlot upvalue)
            {
                var sourceFunction = _modulePlan.CaptureOwner(upvalue.SourceFunction);
                if (upvalue.SourceLocal.IsValid)
                {
                    return IsConstLocal(sourceFunction, upvalue.SourceLocal);
                }

                if (upvalue.SourceUpvalue.IsValid &&
                    (uint)upvalue.SourceUpvalue.Value < (uint)sourceFunction.UpvalueSlots.Length)
                {
                    return IsConstUpvalue(sourceFunction.UpvalueSlots[upvalue.SourceUpvalue.Value]);
                }

                return false;
            }

            private static bool IsConstLocal(FunctionPlan function, LocalSlotId slot)
            {
                var locals = function.LocalSlots;
                for (var i = 0; i < locals.Length; i++)
                {
                    if (locals[i].Id.Equals(slot))
                    {
                        return (locals[i].Flags & BackendSymbolFlags.Const) != 0;
                    }
                }

                return false;
            }

            private static bool IsIncrementOrDecrement(Operator op)
            {
                return op == Operator.PreIncrement ||
                    op == Operator.PostIncrement ||
                    op == Operator.PreDecrement ||
                    op == Operator.PostDecrement;
            }

            private static void ThrowConstAssignment(string name, NameExpression target)
            {
                throw new AuroraCompilationException(
                    AuroraCompilationStage.Binding,
                    target,
                    $"Cannot assign to constant '{name}'.", "AS2202");
            }

        }

        private readonly struct ChildVisitor : IAstChildVisitor
        {
            private readonly Analyzer _analyzer;

            public ChildVisitor(Analyzer analyzer)
            {
                _analyzer = analyzer;
            }

            public void Visit(AstNode node)
            {
                _analyzer.Visit(node);
            }
        }
    }
}
