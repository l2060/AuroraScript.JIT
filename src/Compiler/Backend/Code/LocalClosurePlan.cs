using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Tokens;
using System.Collections.Generic;
using FunctionBinding = AuroraScript.Compiler.Backend.Code.TypedFunctionBuilder.FunctionBinding;

namespace AuroraScript.Compiler.Backend.Code
{
    // A local factory and its result must both be unobservable as values.
    // Only closed, non-throwing arithmetic is eligible, so removing the
    // call frames cannot hide callbacks, stack inspection or exceptions.
    internal sealed class LocalClosurePlan
    {
        internal sealed class Instance
        {
            public List<Expression> Initializers { get; } = new();
            public List<(int Cell, Expression Value)> Body { get; } = new();
            public Dictionary<NameExpression, int> Cells { get; } = new();
            public Expression Result;
        }

        internal readonly Dictionary<VariableDeclaration, Instance> Variables = new();
        internal readonly Dictionary<FunctionCallExpression, Instance> Calls = new();
        internal readonly HashSet<FunctionDeclaration> Factories = new();

        internal static LocalClosurePlan Analyze(FunctionBinding owner, FunctionBinding[] bindings)
        {
            LocalClosurePlan result = null;
            var definitions = owner.LocalDefinitions;
            foreach (var (variable, slot) in owner.Declarations)
            {
                if (variable is not { DeclaredType: null, Parent: BlockStatement,
                    Initializer: FunctionCallExpression { Target: NameExpression target, Arguments.Count: 0 } } ||
                    !definitions.Candidates[slot.Value] || definitions.WrittenLocals[slot.Value] != LocalWriteKind.None ||
                    !owner.Names.TryGetValue(target, out var name) || !name.IsLocal ||
                    owner.Function.LocalSlots[name.Local.Value].Declaration is not FunctionDeclaration factory ||
                    definitions.IsCaptured(name.Local) || definitions.WrittenLocals[name.Local.Value] != LocalWriteKind.None ||
                    !owner.Module.TryGetFunction(factory, out var plan) ||
                    factory is not { Parameters.Count: 0, ReturnType: null, Body: BlockStatement { Functions.Count: 0 } block } ||
                    block.Statements.Count is < 2 or > 9 ||
                    block.Statements[^1] is not ReturnStatement { Expression: LambdaExpression lambda } ||
                    !owner.Module.TryGetFunction(lambda.Function, out var inner) ||
                    lambda.Function is not { Parameters.Count: 0, ReturnType: null, Body: BlockStatement { Functions.Count: 0 } body } ||
                    body.Statements.Count is < 1 or > 9 || body.Statements[^1] is not ReturnStatement last)
                    continue;

                var sites = new List<FunctionCallExpression>();
                bool escapes = false, factoryEscapes = false;
                foreach (var (use, bound) in owner.Names)
                {
                    if (!bound.IsLocal) continue;
                    if (bound.Local.Equals(name.Local) && use != target) factoryEscapes = true;
                    if (!bound.Local.Equals(slot)) continue;
                    if (use.Parent is FunctionCallExpression { Arguments.Count: 0, Parent: not NewExpression } call && call.Target == use)
                        sites.Add(call);
                    else { escapes = true; break; }
                }
                if (escapes || sites.Count is 0 or > 8) continue;
                var instance = new Instance();
                var cells = new Dictionary<int, int>();
                int budget = 48;
                var init = bindings[plan.Id.Value];
                var invoke = bindings[inner.Id.Value];

                bool Resolve(NameExpression reference, FunctionBinding scope, out int cell)
                {
                    cell = -1;
                    if (!scope.Names.TryGetValue(reference, out var symbol)) return false;
                    if (scope == init) return symbol.IsLocal && cells.TryGetValue(symbol.Local.Value, out cell);
                    if (!symbol.Upvalue.IsValid) return false;
                    var capture = inner.UpvalueSlots[symbol.Upvalue.Value];
                    return !capture.IsInherited && capture.SourceFunction.Equals(plan.Id) &&
                        cells.TryGetValue(capture.SourceLocal.Value, out cell);
                }

                bool Numeric(Expression expression, FunctionBinding scope)
                {
                    budget -= scope == invoke ? sites.Count : 1;
                    if (budget < 0) return false;
                    switch (expression)
                    {
                        case LiteralExpression { Token: NumberToken { Suffix: NumericLiteralSuffix.None } }: return true;
                        case NameExpression read when Resolve(read, scope, out int index):
                            instance.Cells[read] = index;
                            return true;
                        case BinaryExpression binary:
                            var op = binary.Operator;
                            return (op == Operator.Add || op == Operator.Subtract || op == Operator.Multiply || op == Operator.Divide) &&
                                Numeric(binary.Left, scope) && Numeric(binary.Right, scope);
                        default: return false;
                    }
                }

                for (int i = 0; i < block.Statements.Count - 1; i++)
                {
                    if (block.Statements[i] is not VariableDeclaration { Pattern: null, DeclaredType: null, IsConst: false } local ||
                        !init.Declarations.TryGetValue(local, out var id) || !Numeric(local.Initializer, init)) break;
                    cells.Add(id.Value, i);
                    instance.Initializers.Add(local.Initializer);
                }
                if (cells.Count != block.Statements.Count - 1) continue;
                for (int i = 0; i < body.Statements.Count - 1; i++)
                {
                    if (body.Statements[i] is not ExpressionStatement { Expression: AssignmentExpression { Left: NameExpression write } set } ||
                        !Resolve(write, invoke, out int cell) || !Numeric(set.Right, invoke)) break;
                    instance.Body.Add((cell, set.Right));
                }
                if (instance.Body.Count != body.Statements.Count - 1 || !Numeric(last.Expression, invoke)) continue;
                instance.Result = last.Expression;
                result ??= new();
                result.Variables.Add(variable, instance);
                foreach (var call in sites) result.Calls.Add(call, instance);
                if (!factoryEscapes) result.Factories.Add(factory);
            }
            return result;
        }
    }
}
