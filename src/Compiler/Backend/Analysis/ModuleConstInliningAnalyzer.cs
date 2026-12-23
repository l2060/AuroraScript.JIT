using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Binding;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Emission;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Property;
using AuroraScript.Runtime.Types;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Analysis
{
    internal static class ModuleConstInliningAnalyzer
    {
        public static bool TryEvaluateConstant(
            CompileSession session,
            ModulePlan modulePlan,
            Expression expression,
            out ScriptDatum value)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(modulePlan);

            value = default;
            return new Evaluator(
                session,
                modulePlan,
                resolveConstantDeclarations: true).TryEvaluate(
                expression,
                ref value);
        }

        public static void Apply(CompileSession session, ModulePlan modulePlan)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(modulePlan);

            var evaluator = new Evaluator(session, modulePlan);
            for (var i = 0; i < modulePlan.Declaration.Statements.Count; i++)
            {
                if (modulePlan.Declaration.Statements[i] is not VariableDeclaration variable ||
                    variable.IsDeclare ||
                    !variable.IsConst ||
                    variable.Name == null ||
                    !modulePlan.TryGetSymbol(variable.Name.Value, out var symbolId) ||
                    !IsOwnModuleConst(session, modulePlan, symbolId, variable))
                {
                    continue;
                }

                var value = default(ScriptDatum);
                if (variable.Initializer == null)
                {
                    modulePlan.SetInlineConstant(symbolId, ScriptDatum.Null);
                    continue;
                }

                if (evaluator.TryEvaluateDeclaration(variable, ref value))
                {
                    modulePlan.SetInlineConstant(
                        symbolId,
                        value,
                        GetNumericHint(modulePlan, variable.Initializer));
                }
            }
        }

        public static LiteralExpression CreateLiteralExpression(ScriptDatum value, SourceSpan range)
        {
            return CreateLiteralExpression(new InlineConstant(value), range);
        }

        public static LiteralExpression CreateLiteralExpression(
            InlineConstant constant,
            SourceSpan range)
        {
            var expression = new LiteralExpression(CreateToken(constant))
            {
                Range = range
            };
            return expression;
        }

        private static ValueToken CreateToken(InlineConstant constant)
        {
            var value = constant.Value;
            switch (value.Kind)
            {
                case ValueKind.Null:
                    return new NullToken();
                case ValueKind.Boolean:
                    return new BooleanToken(value.Boolean);
                case ValueKind.Number or ValueKind.Int32:
                    return new NumberToken(value.Number, constant.NumericHint);
                case ValueKind.Int64:
                    return new NumberToken(value.Int64, NumericLiteralSuffix.Int64);
                case ValueKind.UInt64:
                    return new NumberToken(value.UInt64, NumericLiteralSuffix.UInt64);
                case ValueKind.String:
                    return new StringToken { Value = value.StringText ?? string.Empty };
                default:
                    throw new ArgumentException("Only primitive const values can be inlined.", nameof(value));
            }
        }

        private static NumericLiteralSuffix GetNumericHint(
            ModulePlan modulePlan,
            Expression expression)
        {
            switch (expression)
            {
                case TypedDocumentExpression tdoc:
                    return GetNumericHint(modulePlan, tdoc.Value);
                case GroupExpression group:
                    return GetNumericHint(modulePlan, group.Expression);
                case LiteralExpression { Token: NumberToken number }:
                    return number.Suffix != NumericLiteralSuffix.None
                        ? number.Suffix
                        : number.HasFractionOrExponent
                            ? NumericLiteralSuffix.Number
                            : NumericLiteralSuffix.None;
                case NameExpression name
                    when !string.IsNullOrEmpty(name.Identifier?.Value) &&
                        modulePlan.TryGetSymbol(name.Identifier.Value, out var symbolId) &&
                        modulePlan.TryGetInlineConstantInfo(symbolId, out var constant):
                    return constant.NumericHint;
                case GetPropertyExpression property
                    when TryResolvePropertyConstantInfo(
                        modulePlan,
                        property,
                        out var propertyConstant):
                    return propertyConstant.NumericHint;
                default:
                    return NumericLiteralSuffix.None;
            }
        }

        private static bool IsOwnModuleConst(
            CompileSession session,
            ModulePlan modulePlan,
            SymbolId symbolId,
            VariableDeclaration declaration)
        {
            var symbol = session.Symbols[symbolId];
            return symbol.Module.Equals(modulePlan.Id) &&
                symbol.Kind == BackendSymbolKind.ModuleProperty &&
                symbol.HasFlag(BackendSymbolFlags.Const) &&
                !symbol.HasFlag(BackendSymbolFlags.DeclaredOnly) &&
                !symbol.HasFlag(BackendSymbolFlags.Imported) &&
                ReferenceEquals(symbol.Declaration, declaration);
        }

        internal static bool TryFoldArithmetic(Operator op, ScriptDatum left, ScriptDatum right, ref ScriptDatum value)
        {
            if (op == Operator.Add)
            {
                value = ValueOps.Add(left, right);
                return true;
            }
            if (op == Operator.Subtract)
            {
                value = ValueOps.Subtract(left, right);
                return true;
            }
            if (op == Operator.Multiply)
            {
                value = ValueOps.Multiply(left, right);
                return true;
            }
            if (op == Operator.Divide)
            {
                value = ValueOps.Divide(left, right);
                return true;
            }
            if (op == Operator.Modulo)
            {
                value = ValueOps.Modulo(left, right);
                return true;
            }
            return false;
        }
        private readonly struct Evaluator
        {
            private readonly CompileSession _session;
            private readonly ModulePlan _modulePlan;
            private readonly HashSet<SymbolId> _evaluating;
            private readonly bool _resolveConstantDeclarations;

            public Evaluator(
                CompileSession session,
                ModulePlan modulePlan,
                bool resolveConstantDeclarations = false)
            {
                _session = session;
                _modulePlan = modulePlan;
                _evaluating = new HashSet<SymbolId>();
                _resolveConstantDeclarations = resolveConstantDeclarations;
            }

            public bool TryEvaluateDeclaration(VariableDeclaration variable, ref ScriptDatum value)
            {
                if (!TryEvaluate(variable.Initializer, ref value)) return false;
                if (variable.DeclaredType == null) return true;
                if (!FlowValueTypeFacts.TryGetCheckedType(variable.DeclaredType.Name, out var type)) return false;
                // Keep the checked representation (in particular, int64 vs Number).
                // If a check fails the normal boundary owns the diagnostic.
                try { value = TypeCheckOps.Check(value, type); }
                catch (AuroraRuntimeException) { return false; }
                return true;
            }

            public bool TryEvaluate(Expression expression, ref ScriptDatum value)
            {
                switch (expression)
                {
                    case null:
                        value = ScriptDatum.Null;
                        return true;
                    case TypedDocumentExpression { TypeName: "Int64" } tdoc:
                        // Share the emitter's exact literal parsing, including
                        // native parameter defaults that require a constant.
                        if (!TypedDocumentLiteralConstants.TryGetInt64(tdoc.Value, out var signed)) return false;
                        value = ScriptDatum.FromInt64(signed);
                        return true;
                    case TypedDocumentExpression { TypeName: "UInt64" } tdoc:
                        if (!TypedDocumentLiteralConstants.TryGetUInt64(tdoc.Value, out var unsigned)) return false;
                        value = ScriptDatum.FromUInt64(unsigned);
                        return true;
                    case TypedDocumentExpression:
                        // The payload alone does not represent the constructed document.
                        return false;
                    case CheckExpression:
                        // Runtime assertions must not disappear during constant
                        // inlining, including mismatches that are required to throw.
                        return false;
                    case GroupExpression group:
                        return TryEvaluate(group.Expression, ref value);
                    case LiteralExpression literal:
                        return literal.TryEvalConst(null, ref value);
                    case TemplateStringExpression template:
                        return TryEvaluateTemplateString(template, ref value);
                    case NameExpression name:
                        return TryEvaluateName(name, ref value);
                    case GetPropertyExpression property:
                        return TryResolvePropertyConstant(
                            _modulePlan,
                            property,
                            out value);
                    case UnaryExpression unary:
                        return TryEvaluateUnary(unary, ref value);
                    case BinaryExpression binary:
                        return TryEvaluateBinary(binary, ref value);
                    default:
                        return false;
                }
            }


            private bool TryEvaluateName(NameExpression name, ref ScriptDatum value)
            {
                var identifier = name.Identifier?.Value;
                if (string.IsNullOrEmpty(identifier) ||
                    !_modulePlan.TryGetSymbol(identifier, out var symbolId))
                {
                    return false;
                }

                var symbol = _session.Symbols[symbolId];
                if (!symbol.Module.Equals(_modulePlan.Id) ||
                    symbol.Kind != BackendSymbolKind.ModuleProperty ||
                    !symbol.HasFlag(BackendSymbolFlags.Const) ||
                    symbol.HasFlag(BackendSymbolFlags.Imported))
                {
                    return false;
                }
                if (_modulePlan.TryGetInlineConstant(symbolId, out value))
                {
                    return true;
                }
                if (!_resolveConstantDeclarations ||
                    symbol.Declaration is not VariableDeclaration
                    {
                        IsConst: true,
                        Initializer: not null
                    } declaration ||
                    !_evaluating.Add(symbolId))
                {
                    return false;
                }

                try
                {
                    return TryEvaluateDeclaration(declaration, ref value);
                }
                finally
                {
                    _evaluating.Remove(symbolId);
                }
            }

            private bool TryEvaluateUnary(UnaryExpression unary, ref ScriptDatum value)
            {
                if (unary.Operator == Operator.Negate &&
                    unary.Expression is LiteralExpression
                    {
                        Token: NumberToken
                        {
                            Suffix: NumericLiteralSuffix.Int64
                        } number
                    } &&
                    number.TryGetNegatedInt64(out var minimum))
                {
                    value = ScriptDatum.FromInt64(minimum);
                    return true;
                }

                var inner = default(ScriptDatum);
                if (!TryEvaluate(unary.Expression, ref inner))
                {
                    return false;
                }

                if (unary.Operator == Operator.Negate)
                {
                    value = ValueOps.Negate(inner);
                    return true;
                }

                if (unary.Operator == Operator.LogicalNot)
                {
                    value = ValueOps.Not(inner);
                    return true;
                }

                return false;
            }

            private bool TryEvaluateBinary(BinaryExpression binary, ref ScriptDatum value)
            {
                if (binary.Operator == Operator.LogicalAnd)
                {
                    return TryEvaluateLogical(binary.Left, binary.Right, branchWhenTrue: false, ref value);
                }

                if (binary.Operator == Operator.LogicalOr)
                {
                    return TryEvaluateLogical(binary.Left, binary.Right, branchWhenTrue: true, ref value);
                }

                var left = default(ScriptDatum);
                var right = default(ScriptDatum);
                if (!TryEvaluate(binary.Left, ref left) ||
                    !TryEvaluate(binary.Right, ref right))
                {
                    return false;
                }

                return TryFoldArithmetic(binary.Operator, left, right, ref value);
            }

            private bool TryEvaluateTemplateString(TemplateStringExpression expression, ref ScriptDatum value)
            {
                var builder = new System.Text.StringBuilder();
                for (var i = 0; i < expression.PartCount; i++)
                {
                    var part = expression.Parts[i];
                    if (part.IsLiteral)
                    {
                        builder.Append(part.Literal);
                        continue;
                    }

                    var inner = default(ScriptDatum);
                    if (!TryEvaluate(part.Expression, ref inner))
                    {
                        return false;
                    }

                    builder.Append(ScriptDatum.ToString(inner));
                }

                value = ScriptDatum.FromString(builder.ToString());
                return true;
            }

            private bool TryEvaluateLogical(
                Expression leftExpression,
                Expression rightExpression,
                bool branchWhenTrue,
                ref ScriptDatum value)
            {
                var left = default(ScriptDatum);
                if (!TryEvaluate(leftExpression, ref left))
                {
                    return false;
                }

                if (ScriptDatum.IsTrue(left) == branchWhenTrue)
                {
                    value = left;
                    return true;
                }

                return TryEvaluate(rightExpression, ref value);
            }
        }

        public static bool TryResolvePropertyConstant(
            ModulePlan modulePlan,
            GetPropertyExpression property,
            out ScriptDatum value)
        {
            if (TryResolvePropertyConstantInfo(
                modulePlan,
                property,
                out var constant))
            {
                value = constant.Value;
                return true;
            }

            value = default;
            return false;
        }

        // Primitive type names do not require runtime objects or prototype lookups.
        internal static bool TryNumericConstant(string type, string name, out InlineConstant constant)
        {
            constant = default;
            if (type is "float32" or "float64")
            {
                var single = type == "float32";
                var safe = single ? (1 << 24) - 1 : TypeCheckOps.MaxSafeInteger;
                double? value = name switch
                {
                    "MAX_VALUE" => single ? float.MaxValue : double.MaxValue,
                    "MIN_VALUE" => single ? float.MinValue : double.MinValue,
                    "MIN_POSITIVE_VALUE" => single ? float.Epsilon : double.Epsilon,
                    "EPSILON" => single ? 1.1920928955078125e-7 : 2.2204460492503131e-16,
                    "MAX_SAFE_INTEGER" => safe,
                    "MIN_SAFE_INTEGER" => -safe,
                    "NaN" => double.NaN,
                    "POSITIVE_INFINITY" => double.PositiveInfinity,
                    "NEGATIVE_INFINITY" => double.NegativeInfinity,
                    _ => null
                };
                if (!value.HasValue) return false;
                constant = new InlineConstant(ScriptDatum.FromNumber(value.Value), NumericLiteralSuffix.Number);
                return true;
            }

            if (name is not ("MAX_VALUE" or "MIN_VALUE")) return false;
            var max = name == "MAX_VALUE";
            constant = type switch
            {
                "int8" => new InlineConstant(ScriptDatum.FromInt32(max ? sbyte.MaxValue : sbyte.MinValue)),
                "uint8" => new InlineConstant(ScriptDatum.FromInt32(max ? byte.MaxValue : byte.MinValue)),
                "int16" => new InlineConstant(ScriptDatum.FromInt32(max ? short.MaxValue : short.MinValue)),
                "uint16" => new InlineConstant(ScriptDatum.FromInt32(max ? ushort.MaxValue : ushort.MinValue)),
                "int32" => new InlineConstant(ScriptDatum.FromInt32(max ? int.MaxValue : int.MinValue)),
                "uint32" => new InlineConstant(ScriptDatum.FromNumber(max ? uint.MaxValue : uint.MinValue), NumericLiteralSuffix.UInt32),
                "int64" => new InlineConstant(ScriptDatum.FromInt64(max ? long.MaxValue : long.MinValue)),
                "uint64" => new InlineConstant(ScriptDatum.FromUInt64(max ? ulong.MaxValue : ulong.MinValue)),
                _ => default
            };
            return constant.Value.IsNumeric;
        }

        public static bool TryResolvePropertyConstantInfo(
            ModulePlan modulePlan,
            GetPropertyExpression property,
            out InlineConstant constant)
        {
            constant = default;
            if (property?.Property is not NameExpression member ||
                string.IsNullOrEmpty(member.Identifier?.Value))
            {
                return false;
            }

            if (property.Object is NameExpression owner)
            {
                var ownerName = owner.Identifier?.Value;
                if (TryResolveEnumMember(
                        modulePlan,
                        ownerName,
                        member.Identifier.Value,
                        requireExport: false,
                        out var enumValue))
                {
                    constant = new InlineConstant(enumValue);
                    return true;
                }

                if (string.IsNullOrEmpty(ownerName)) return false;
                if (!modulePlan.TryGetSymbol(ownerName, out var aliasSymbol))
                    return TryNumericConstant(ownerName, member.Identifier.Value, out constant);
                if (modulePlan.TryGetImportedModule(aliasSymbol, out var imported))
                {
                    if (!imported.TryGetSymbol(member.Identifier.Value, out var symbolId)) return false;
                    var symbol = modulePlan.Symbols[symbolId];
                    return symbol.Module.Equals(imported.Id) &&
                        symbol.Kind == BackendSymbolKind.ModuleProperty &&
                        symbol.HasFlag(BackendSymbolFlags.Const) &&
                        symbol.HasFlag(BackendSymbolFlags.Exported) &&
                        imported.TryGetInlineConstantInfo(symbolId, out constant);
                }
                var loaded = LoadedImport(modulePlan, aliasSymbol);
                if (loaded == null || !loaded.TryGetConstant(member.Identifier.Value, PropertyFlags.FoldedConstant, true, out var value))
                    return false;
                constant = new InlineConstant(value);
                return true;
            }

            if (property.Object is GetPropertyExpression
                {
                    Object: NameExpression alias,
                    Property: NameExpression enumeration
                } &&
                alias.Identifier?.Value is string aliasName &&
                modulePlan.TryGetSymbol(aliasName, out var enumAlias))
            {
                var enumName = enumeration.Identifier.Value;
                var memberName = member.Identifier.Value;
                if (modulePlan.TryGetImportedModule(enumAlias, out var enumModule)
                    ? TryResolveEnumMember(enumModule, enumName, memberName, true, out var enumValue)
                    : TryLoadedEnum(LoadedImport(modulePlan, enumAlias), enumName, memberName, true, out enumValue))
                {
                    constant = new InlineConstant(enumValue);
                    return true;
                }
            }

            return false;
        }

        // A partial patch can omit the alias declaration or skip the dependency entirely.
        // Only reuse constants with a stable runtime binding, never a general read-only export.
        private static ScriptModule LoadedImport(ModulePlan plan, SymbolId id)
        {
            var symbol = plan.Symbols[id];
            if (symbol.Declaration is ImportDeclaration import) return import.LoadedModule;
            if (ReferenceEquals(symbol.Declaration, plan.Declaration) && plan.LoadedModule != null &&
                plan.LoadedModule.TryGetConstant(symbol.Name, PropertyFlags.ImportAlias, false, out var target))
                return target.Reference as ScriptModule;
            return null;
        }

        private static bool TryLoadedEnum(ScriptModule module, string name, string member, bool requireExport, out ScriptDatum value)
        {
            value = default;
            return module != null && module.TryGetConstant(name, PropertyFlags.ModuleEnum, requireExport, out var enumeration) &&
                enumeration.Object.TryGetOwnDataProperty(member, out value);
        }

        private static bool TryResolveEnumMember(
            ModulePlan modulePlan,
            string enumName,
            string memberName,
            bool requireExport,
            out ScriptDatum value)
        {
            value = default;
            if (string.IsNullOrEmpty(enumName) ||
                !modulePlan.TryGetSymbol(enumName, out var symbolId))
            {
                return false;
            }

            var symbol = modulePlan.Symbols[symbolId];
            if (ReferenceEquals(symbol.Declaration, modulePlan.Declaration))
                return TryLoadedEnum(modulePlan.LoadedModule, enumName, memberName, requireExport, out value);
            if (!symbol.Module.Equals(modulePlan.Id) ||
                symbol.Kind != BackendSymbolKind.Enum ||
                requireExport && !symbol.HasFlag(BackendSymbolFlags.Exported) ||
                symbol.Declaration is not EnumDeclaration declaration)
            {
                return false;
            }

            for (var i = 0; i < declaration.Elements.Count; i++)
            {
                var element = declaration.Elements[i];
                if (StringComparer.Ordinal.Equals(element.Name?.Value, memberName))
                {
                    value = ScriptDatum.FromNumber(element.Value);
                    return true;
                }
            }
            return false;
        }

    }
}
