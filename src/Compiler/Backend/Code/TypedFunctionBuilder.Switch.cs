using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Backend.Analysis;
using AuroraScript.Runtime;
using AuroraScript.Tokens;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Code
{
    internal static partial class TypedFunctionBuilder
    {
        private sealed partial class NameBinder
        {
            private sealed class CaseComparer : IEqualityComparer<ScriptDatum>
            {
                public static readonly CaseComparer Instance = new();
                public bool Equals(ScriptDatum x, ScriptDatum y) => ValueOps.StrictEqualBoolean(x, y);
                public int GetHashCode(ScriptDatum value) => value.GetHashCode();
            }

            private void BindSwitch(SwitchStatement selection)
            {
                BindExpression(selection.Selector);
                var previous = (_breakTarget, _breakFinallyDepth);
                _breakTarget = selection;
                _breakFinallyDepth = _finallyDepth;
                var plan = (_function.Switches ??= new())[selection] = new SwitchPlan();
                var seen = new Dictionary<ScriptDatum, Expression>(CaseComparer.Instance);
                for (var i = 0; i < selection.Arms.Count; i++)
                {
                    var arm = selection.Arms[i];
                    foreach (var label in arm.Labels)
                    {
                        BindExpression(label);
                        var value = CaseValue(label);
                        if (value.IsNumberStorage && !double.IsFinite(value.Number))
                            throw new AuroraCompilationException(AuroraCompilationStage.Binding, label, "Case numbers must be finite.");
                        if (!seen.TryAdd(value, label))
                        {
                            var first = seen[value];
                            throw new AuroraCompilationException(AuroraCompilationStage.Binding, label,
                                $"Duplicate case label. First defined at {first.LineNumber}:{first.ColumnNumber}.");
                        }
                        plan.Cases.Add((value, i));
                    }
                    BindStatement(arm.Body);
                }
                (_breakTarget, _breakFinallyDepth) = previous;
            }

            private bool TryLoadedLabel(GetPropertyExpression property, out ScriptDatum value)
            {
                value = default;
                if (property.Property is not NameExpression member) return false;
                var parent = property.Object as GetPropertyExpression;
                if ((parent?.Object ?? property.Object) is not NameExpression alias) return false;
                var import = LoadedImportFacts.Resolve(_module, _function, Names[alias]);
                var name = (parent?.Property as NameExpression ?? member).Identifier.Value;
                if (!LoadedImportFacts.TryGetStatic(import, name, out var export)) return false;
                if (parent == null)
                {
                    if (!export.IsNumeric && export.Kind is not (ValueKind.Null or ValueKind.Boolean or ValueKind.String)) return false;
                    value = export;
                }
                else if (!ModuleConstInliningAnalyzer.TryLoadedEnum(import.LoadedModule, name, member.Identifier.Value, true, out value))
                    return false;
                LoadedImportFacts.Record(import, name, export);
                return true;
            }

            private ScriptDatum CaseValue(Expression label)
            {
                var value = default(ScriptDatum);
                switch (label)
                {
                    case LiteralExpression literal when literal.TryGetConstant(ref value):
                        return value;
                    case NameExpression name when Names[name] is { HasConstant: true } binding:
                        return binding.Constant;
                    case GetPropertyExpression member when _function.TryGetConstantProperty(member, out var constant):
                        return constant.Value;
                    case GetPropertyExpression property when TryLoadedLabel(property, out value):
                        return value;
                    case UnaryExpression unary when unary.Operator == Operator.Negate:
                        if (unary.Expression is LiteralExpression { Token: NumberToken { Suffix: NumericLiteralSuffix.Int64 } token }
                            && token.TryGetNegatedInt64(out var signed))
                            return ScriptDatum.FromInt64(signed);
                        var operand = CaseValue(unary.Expression);
                        if (operand.IsNumeric) return ValueOps.Negate(operand);
                        break;
                }
                throw new AuroraCompilationException(AuroraCompilationStage.Binding, label,
                    "Case label must be a literal, module constant or enum member.");
            }
        }

        private sealed partial class TypeAnalyzer
        {
            private Fallthrough AnalyzeSwitch(SwitchStatement selection)
            {
                AnalyzeExpression(selection.Selector);
                var plan = _function.Switches[selection];
                var exit = selection.HasDefault && !plan.HasBreak ? Fallthrough.Never : Fallthrough.Normal;
                var bounds = IndexBoundCount;
                foreach (var arm in selection.Arms)
                {
                    var shapes = CopyShapes(_localShapes);
                    var integers = SnapshotIntegerRanges();
                    var armExit = AnalyzeStatement(arm.Body);
                    if (armExit > exit) exit = armExit;
                    RestoreShapes(shapes);
                    RestoreIntegerRanges(integers);
                    RestoreIndexBounds(bounds);
                    if (_function.IsModuleInitializer) InvalidateModuleValues();
                }
                // A break can expose a write from any point in an arm.
                InvalidateLoopWrites(selection);
                return exit;
            }
        }
    }
}
