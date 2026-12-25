using AuroraScript.Compiler;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Core;
using AuroraScript.LanguageServices.Diagnostics;
using AuroraScript.LanguageServices.Text;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System.Collections.Generic;

namespace AuroraScript.LanguageServices.Semantics;

public sealed partial class AuroraSemanticAnalyzer
{
    // Only report facts proven by source contracts. Dynamic values and contracts
    // supplied by another module must not be inferred from a local initializer.
    private sealed partial class DiagnosticWalker
    {
        private FunctionDeclaration? _function;
        private static readonly HostExportCatalog Host = HostExportCatalog.ForCompilation(EngineOptions.Default);

        private void Error(string code, string message, SourceSpan range) =>
            _diagnostics.Add(new LanguageDiagnostic(code, message, TextRange.FromSourceSpan(range),
                LanguageDiagnosticSeverity.Error));

        private void ValidateType(TypeReference? type)
        {
            if (type == null || type.Qualifier != null || type.Declaration != null ||
                FlowValueTypeFacts.IsCheckedTypeName(type.Name) ||
                _module.TryGetType(type.Name, out _) || _module.TryGetFunctionType(type.Name, out _) ||
                _ambient?.Index.IsType(type.Name) == true ||
                TypeReferenceFacts.TryGetNativeObject(Host, type, out _) ||
                TypeReferenceFacts.TryGetClrType(Host, type, out _)) return;
            Error("AS3000", $"Unknown or inaccessible type '{type.DisplayName}'.", type.Token.Range);
        }

        private void ValidateSignature(CallableSignature signature)
        {
            if (!TypeReferenceFacts.IsVoid(signature.ReturnType)) ValidateType(signature.ReturnType);
            foreach (var parameter in signature.Parameters) ValidateType(parameter.DeclaredType);
        }

        private void ValidateValue(TypeReference? target, Expression? value)
        {
            if (target == null || target.Qualifier != null || value == null) return;
            if (value is LiteralExpression literal)
            {
                var expected = FlowValueTypeFacts.FromCheckedTypeName(target.Name);
                var actual = LiteralTypeFacts.GetType(literal);
                if (!FlowValueTypeFacts.CanAssign(expected, actual))
                    Error("AS2108", $"Expected {target.DisplayName}, actual {actual}.", value.Range);
            }
            else if (value is MapExpression { ConstructedType: null } && _module.TryGetType(target.Name, out _))
                Error("AS2101", $"Use new {target.Name} {{ ... }} to construct a {target.Name} instance.", value.Range);
            else if (_module.TryGetFunctionType(target.Name, out var contract) && contract.IsStrong)
            {
                var implementation = value switch
                {
                    NameExpression name => Lookup(name.Identifier.Value) as FunctionDeclaration,
                    LambdaExpression lambda => lambda.Function,
                    _ => null
                };
                if (implementation != null) ValidateCallable(contract, implementation.Signature, value.Range);
            }
        }

        private void ValidateCallable(FunctionTypeDeclaration contract, CallableSignature actual, SourceSpan range)
        {
            var expected = contract.Signature;
            if (!ClosureFunction.AcceptsCount(actual.Arity, expected.Parameters.Count, out var count))
            {
                Error("AS4000", $"Function type '{contract.Name.Value}' expects {expected.Parameters.Count} parameters, found {actual.Parameters.Count}.", range);
                return;
            }
            for (var i = 0; i <= count; i++)
            {
                var source = actual.GetSlot(i);
                var target = expected.GetSlot(i);
                if (source == null || target == null || source.RefersToSameType(target)) continue;
                var slot = i == 0 ? "return type" : $"parameter {i}";
                Error("AS4000", $"Incompatible {slot} for '{contract.Name.Value}', expected {target.DisplayName}, found {source.DisplayName}.", range);
                return;
            }
        }

        private void ValidateCall(FunctionCallExpression call)
        {
            if (call.HasSpread || call.Target is not NameExpression name) return;
            CallableSignature signature;
            switch (Lookup(name.Identifier.Value))
            {
                case FunctionDeclaration function:
                    signature = function.Signature;
                    break;
                case VariableDeclaration { DeclaredType: { Qualifier: null } type }
                    when _module.TryGetFunctionType(type.Name, out var callback) && callback.IsStrong:
                    signature = callback.Signature;
                    if (!ClosureFunction.AcceptsCount(signature.Arity, call.Arguments.Count, out _))
                        Error("AS4000", $"Function type '{type.Name}' expects {signature.Parameters.Count} arguments.", call.Range);
                    break;
                default: return;
            }
            for (int i = 0; i < call.Arguments.Count && i < signature.Parameters.Count; i++)
            {
                var parameter = signature.Parameters[i];
                if (parameter.IsSpreadOperator) break;
                ValidateValue(parameter.DeclaredType, call.Arguments[i]);
            }
        }

        private void ValidateConstruction(MapExpression map)
        {
            var type = map.ConstructedType;
            ValidateType(type);
            if (type.Qualifier != null || !_module.TryGetType(type.Name, out var shape)) return;
            foreach (var field in shape.Fields)
            {
                MapKeyValueExpression? found = null;
                foreach (var item in map.Entries)
                    if (item is MapKeyValueExpression entry && entry.Key.Value == field.Name.Value)
                    {
                        found = entry;
                        break;
                    }
                if (found == null)
                    Error("AS2102", $"Missing field '{field.Name.Value}' on '{type.Name}'.", map.Range);
                else ValidateValue(field.Type, found.Value);
            }
        }

        private sealed class CaseComparer : IEqualityComparer<ScriptDatum>
        {
            public static readonly CaseComparer Instance = new();
            public bool Equals(ScriptDatum left, ScriptDatum right) => ValueOps.StrictEqualBoolean(left, right);
            public int GetHashCode(ScriptDatum value) => value.GetHashCode();
        }

        private void ValidateCases(SwitchStatement statement)
        {
            HashSet<ScriptDatum>? values = null;
            ScriptDatum first = default;
            bool hasFirst = false;
            foreach (var arm in statement.Arms)
                foreach (var label in arm.Labels)
                {
                    var expression = label;
                    if (label is NameExpression name && Lookup(name.Identifier.Value) is VariableDeclaration binding)
                    {
                        if (!binding.IsConst || binding.Parent != _module)
                        {
                            Error("AS2000", "Case label must be a literal, module constant or enum member.", label.Range);
                            continue;
                        }
                        expression = binding.Initializer;
                    }
                    ScriptDatum value = default;
                    if (expression is not LiteralExpression literal || !literal.TryGetConstant(ref value)) continue;
                    if (!hasFirst) { first = value; hasFirst = true; continue; }
                    values ??= new HashSet<ScriptDatum>(CaseComparer.Instance) { first };
                    if (!values.Add(value)) Error("AS2000", "Duplicate case label.", label.Range);
                }
        }
    }
}
