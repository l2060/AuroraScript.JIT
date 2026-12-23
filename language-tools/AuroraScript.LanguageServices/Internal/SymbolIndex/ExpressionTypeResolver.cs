using AuroraScript.Compiler;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Hosting;
using AuroraScript.Runtime.Types;
using AuroraScript.LanguageServices.Builtins;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;

namespace AuroraScript.LanguageServices.Internal.SymbolIndex;

internal sealed class ExpressionTypeResolver
{
    private readonly BuiltinApiCatalog? _builtins;
    private readonly AmbientContractCatalog? _ambient;
    private readonly ModuleDeclaration _module;
    private readonly AuroraWorkspaceIndex? _workspace;
    private readonly string _modulePath;
    private readonly AuroraLocalSymbolIndex _locals;

    public ExpressionTypeResolver(
        ModuleDeclaration module,
        BuiltinApiCatalog? builtins = null,
        AmbientContractCatalog? ambient = null,
        AuroraWorkspaceIndex? workspace = null,
        string? modulePath = null)
    {
        _module = module;
        _builtins = builtins;
        _ambient = ambient;
        _workspace = workspace;
        _modulePath = modulePath ?? string.Empty;
        _locals = AuroraLocalSymbolIndex.Build(
            new AuroraModuleIndex(_modulePath, string.Empty, module));
    }

    public string? InferDocumentContract(Expression expression)
    {
        if (!TryResolve(expression, out var inferred, out _, out _) ||
            inferred.Name is "dynamic" or "void" or "Null") return null;
        return FlowValueTypeFacts.IsCheckedTypeName(inferred.Name) || inferred.Token.Range.StartLine > 0
            ? inferred.DisplayName : null;
    }

    public bool IsLocalReference(NameExpression name)
    {
        return _locals.IsLocalReference(name);
    }

    public bool IsSourceDefinedReference(NameExpression name)
    {
        if (_locals.IsLocalReference(name) ||
            _module.TryGetContext(name.Identifier.Value, out _) ||
            TryFindModuleVariable(name.Identifier.Value, out _) ||
            TryFindFunction(_module, name.Identifier.Value, out _) ||
            _module.TryGetType(name.Identifier.Value, out _))
        {
            return true;
        }

        return false;
    }

    public bool TryResolve(
        Expression expression,
        out TypeReference reference,
        out ModuleDeclaration declaringModule,
        out string declaringPath)
    {
        return TryResolve(
            expression,
            new HashSet<Expression>(),
            out reference,
            out declaringModule,
            out declaringPath);
    }

    public bool TryResolveBuiltinPrototype(
        Expression expression,
        out string prototypeName)
    {
        prototypeName = string.Empty;
        if (_builtins == null ||
            !TryResolve(expression, out var reference, out _, out _))
        {
            return false;
        }

        return TryNormalizeBuiltinType(reference.DisplayName, out prototypeName);
    }

    private bool TryResolve(
        Expression expression,
        HashSet<Expression> visited,
        out TypeReference reference,
        out ModuleDeclaration declaringModule,
        out string declaringPath)
    {
        reference = null!;
        declaringModule = _module;
        declaringPath = _modulePath;
        if (expression == null || !visited.Add(expression))
        {
            return false;
        }

        switch (expression)
        {
            case GroupExpression group when group.Expressions.Count == 1:
                return TryResolve(group.Expressions[0], visited, out reference, out declaringModule, out declaringPath);
            case LiteralExpression { Token: StringToken }:
                reference = CreateTypeReference("String");
                return true;
            case LiteralExpression { Token: RegexToken }:
                reference = CreateTypeReference("Regex");
                return true;
            case UnaryExpression { Expression: LiteralExpression { Token: NumberToken } operand } unary
                when unary.Operator == Operator.Negate:
                return TryResolve(operand, visited, out reference, out declaringModule, out declaringPath);
            case LiteralExpression { Token: NumberToken } number:
                reference = CreateTypeReference(LiteralTypeFacts.GetType(number) switch
                {
                    FlowValueType.Int32 => "int32",
                    FlowValueType.UInt32 => "uint32",
                    FlowValueType.Int64 => "int64",
                    FlowValueType.UInt64 => "uint64",
                    _ => "Number"
                });
                return true;
            case UnaryExpression logical when logical.Operator == Operator.LogicalNot:
            case IsExpression:
            case LiteralExpression { Token: BooleanToken }:
                reference = CreateTypeReference("Boolean");
                return true;
            case ArrayLiteralExpression:
                reference = CreateTypeReference("Array");
                return true;
            case TemplateStringExpression:
                reference = CreateTypeReference("String");
                return true;
            case TypedDocumentExpression document:
                if (document is { TypeName: null or "Object", Kind: TypedDocumentValueKind.Literal, Value: MapExpression map })
                {
                    var shape = TypeDeclaration.Anonymous(_module, map, "Object", field =>
                        TryResolve(field, new HashSet<Expression>(visited), out var type, out _, out _)
                            ? type : CreateTypeReference("dynamic"));
                    reference = new TypeReference(shape.Name) { Declaration = shape };
                    return true;
                }
                if (document.GetScriptType() is { } documentType)
                {
                    reference = documentType;
                    return true;
                }
                return TryResolve(document.Value, visited, out reference, out declaringModule, out declaringPath);
            case MapExpression { ConstructedType: { } constructed }:
                reference = constructed;
                return true;
            case CheckExpression check when check.AssertedType != null:
                reference = check.AssertedType;
                return true;
            case NewExpression { Expression.Target: NameExpression constructor }:
                reference = new TypeReference(constructor.Identifier);
                return true;
            case FunctionCallExpression call:
                return TryResolveCall(
                    call,
                    visited,
                    out reference,
                    out declaringModule,
                    out declaringPath);
            case GetPropertyExpression { Property: NameExpression member } property:
                return TryResolveProperty(property.Object, member.Identifier.Value, visited,
                    out reference, out declaringModule, out declaringPath);
            case GetElementExpression { Index: LiteralExpression { Token: StringToken key } } element:
                return TryResolveProperty(element.Object, key.Value, visited,
                    out reference, out declaringModule, out declaringPath);
            case GetElementExpression element when TryResolve(element.Object, visited, out var container, out _, out _):
                if (FlowValueTypeFacts.TryGetPackedArrayType(container.Name, out var packed))
                {
                    reference = CreateTypeReference(FlowValueTypeFacts.GetPackedElementType(packed) switch
                    {
                        FlowValueType.Boolean => "Boolean",
                        FlowValueType.Int64 => "int64",
                        FlowValueType.UInt64 => "uint64",
                        _ => "Number"
                    });
                    return true;
                }
                if (container.Name == "String")
                {
                    reference = CreateTypeReference("String");
                    return true;
                }
                if (container.Name == "Array" && element.Object is NameExpression arrayName &&
                    TypedDocumentLiteralConstants.TryGetNumber(element.Index, out var index) &&
                    index >= 0 && index == Math.Truncate(index))
                {
                    var variable = _locals.TryGetDeclaration(arrayName, out var local)
                        ? local as VariableDeclaration
                        : TryFindModuleVariable(arrayName.Identifier.Value, out var global) ? global : null;
                    var initializer = variable?.Initializer;
                    if (initializer is TypedDocumentExpression doc) initializer = doc.Value;
                    if (initializer is ArrayLiteralExpression items && index < items.Elements.Count)
                    {
                        for (int i = 0; i <= (int)index; i++)
                            if (items.Elements[i] is SpreadExpression) return false;
                        return TryResolve(items.Elements[(int)index], visited, out reference, out declaringModule, out declaringPath);
                    }
                }
                return false;
            case BinaryExpression binary when FlowValueTypeFacts.IsArithmetic(binary.Operator):
                var lhs = TryResolve(binary.Left, visited, out var left, out _, out _)
                    ? FlowValueTypeFacts.FromCheckedTypeName(left.Name) : FlowValueType.Dynamic;
                var rhs = TryResolve(binary.Right, visited, out var right, out _, out _)
                    ? FlowValueTypeFacts.FromCheckedTypeName(right.Name) : FlowValueType.Dynamic;
                if (lhs == FlowValueType.None || rhs == FlowValueType.None) return false;
                if (binary.Operator == Operator.Add &&
                    (!FlowValueTypeFacts.IsKnownNumeric(lhs) || !FlowValueTypeFacts.IsKnownNumeric(rhs))) return false;
                var result = FlowValueTypeFacts.BinaryResult(binary.Operator, lhs, rhs);
                if (result == FlowValueType.Dynamic) return false;
                reference = CreateTypeReference(result switch
                {
                    FlowValueType.Int64 => "int64",
                    FlowValueType.UInt64 => "uint64",
                    _ => "Number"
                });
                return true;
            case NameExpression name:
                return TryResolveName(
                    name,
                    visited,
                    out reference,
                    out declaringModule,
                    out declaringPath);
            default:
                return false;
        }
    }

    private bool TryResolveName(
        NameExpression name,
        HashSet<Expression> visited,
        out TypeReference reference,
        out ModuleDeclaration declaringModule,
        out string declaringPath)
    {
        reference = null!;
        declaringModule = _module;
        declaringPath = _modulePath;
        if (!_locals.TryGetDeclaration(name, out var declaration))
        {
            if (_module.TryGetContext(name.Identifier.Value, out var context) &&
                context.DeclaredType != null)
            {
                reference = context.DeclaredType;
                return true;
            }

            if (TryFindModuleVariable(name.Identifier.Value, out var moduleVariable))
                declaration = moduleVariable;
            else if (_ambient != null && _ambient.TryGetRoot(name.Identifier.Value, out var global) &&
                global.Symbol is VariableDeclaration variableSymbol && !IsSourceDefinedReference(name))
            {
                declaration = variableSymbol;
                declaringModule = variableSymbol.Parent as ModuleDeclaration ?? _module;
                declaringPath = global.FilePath;
            }
            else return false;
        }

        if (declaration is not VariableDeclaration variable)
        {
            return false;
        }

        if (variable.DeclaredType != null)
        {
            reference = variable.DeclaredType;
            return true;
        }

        if (variable is ParameterDeclaration parameter &&
            TryResolveLambdaParameterType(parameter, out reference, out declaringModule, out declaringPath))
        {
            return true;
        }

        return variable.Initializer != null &&
            TryResolve(
                variable.Initializer,
                visited,
                out reference,
                out declaringModule,
                out declaringPath);
    }

    public ParameterDeclaration? GetParameter(AstQueryContext context)
    {
        if (context.Parameter != null) return context.Parameter;
        return context.Name != null && _locals.TryGetDeclaration(context.Name, out var declaration)
            ? declaration as ParameterDeclaration
            : null;
    }

    public bool TryResolveLambdaParameterType(ParameterDeclaration parameter, out TypeReference reference,
        out ModuleDeclaration declaringModule, out string declaringPath)
    {
        reference = null!;
        declaringModule = _module;
        declaringPath = _modulePath;
        if (parameter.Parent is not FunctionDeclaration { Parent: LambdaExpression lambda } function ||
            lambda.Parent is not MapKeyValueExpression { Parent: MapExpression { ConstructedType: { } owner } } entry)
            return false;

        // Resolve the field and its signature in their own modules. Lambda parameter names can differ.
        string? path = _modulePath;
        var module = _module;
        if (!TryResolveShapeField(owner, entry.Key.Value, ref module, ref path, out var field) ||
            !TryResolveCallable(field.Type, ref module, ref path, out var signature) ||
            signature.Parameters.Count != function.Parameters.Count ||
            signature.Parameters[parameter.Index].DeclaredType is not { } type)
            return false;

        reference = type;
        declaringModule = module;
        declaringPath = path!;
        return true;
    }

    // No CLR metadata is available in the editor. Rank only conversions proven
    // by script types, retaining all candidates for signature help on a tie.
    internal AmbientMemberDeclaration? SelectOverload(AmbientMemberDeclaration first, FunctionCallExpression call,
        HashSet<Expression>? visited = null)
    {
        if (first.NextOverload == null) return first;
        if (call.HasSpread) return null;
        var arguments = new string?[call.Arguments.Count];
        for (var i = 0; i < arguments.Length; i++)
        {
            var path = visited == null ? new HashSet<Expression>() : new HashSet<Expression>(visited);
            if (TryResolve(call.Arguments[i], path, out var type, out _, out _))
                arguments[i] = type.DisplayName;
        }

        AmbientMemberDeclaration? best = null;
        var bestCost = int.MaxValue;
        for (var candidate = first; candidate != null; candidate = candidate.NextOverload)
        {
            var cost = MatchCost(candidate, arguments);
            if (cost == int.MaxValue || cost > bestCost) continue;
            best = cost == bestCost ? null : candidate;
            bestCost = cost;
        }
        return best;
    }

    private int MatchCost(AmbientMemberDeclaration member, string?[] arguments)
    {
        var parameters = member.Parameters;
        var rest = parameters.Count != 0 && parameters[^1].IsSpreadOperator;
        if (!rest && arguments.Length > parameters.Count) return int.MaxValue;
        if (arguments.Length < parameters.Count &&
            parameters[arguments.Length] is { Initializer: null, IsSpreadOperator: false }) return int.MaxValue;

        // A fixed match beats a variadic fallback even when every argument needs conversion.
        var cost = rest ? arguments.Length * 2 + 1 : 0;
        for (var i = 0; i < arguments.Length; i++)
        {
            var parameter = parameters[Math.Min(i, parameters.Count - 1)].DeclaredType?.DisplayName;
            var actual = arguments[i];
            if (parameter == actual || actual == null) continue;
            var kind = parameter switch
            {
                null => AuroraExportValueKind.Datum,
                "float32" => AuroraExportValueKind.Float32,
                "Number" or "float64" => AuroraExportValueKind.Number,
                "Object" => AuroraExportValueKind.Object,
                _ => (AuroraExportValueKind?)null
            };
            if (!kind.HasValue) return int.MaxValue;
            var flow = FlowValueTypeFacts.FromCheckedTypeName(actual);
            if (flow == FlowValueType.None && _ambient?.TryGetContainer(actual, out _) == true)
                flow = FlowValueType.Object;
            if (!HostExportArgumentFacts.CanPass(kind.Value, typeof(ScriptObject), flow)) return int.MaxValue;
            cost += HostExportArgumentFacts.ConversionCost(kind.Value, flow);
        }
        return cost;
    }

    private bool TryResolveCall(
        FunctionCallExpression call,
        HashSet<Expression> visited,
        out TypeReference reference,
        out ModuleDeclaration declaringModule,
        out string declaringPath)
    {
        reference = null!;
        declaringModule = _module;
        declaringPath = _modulePath;

        if (call.Target is NameExpression callable)
        {
            if (_locals.TryGetDeclaration(callable, out var declaration) &&
                declaration is FunctionDeclaration localFunction &&
                localFunction.ReturnType != null)
            {
                reference = localFunction.ReturnType;
                return true;
            }

            if (!_locals.IsLocalReference(callable) &&
                TryFindFunction(_module, callable.Identifier.Value, out var function) &&
                function.ReturnType != null)
            {
                reference = function.ReturnType;
                return true;
            }

            if (_ambient != null && !IsSourceDefinedReference(callable) &&
                _ambient.TryGetRoot(callable.Identifier.Value, out var ambient) &&
                ambient.FunctionSignature?.ReturnType is { } returnType)
            {
                reference = returnType;
                declaringPath = ambient.FilePath;
                return true;
            }

            if (_builtins != null &&
                !_locals.IsLocalReference(callable) &&
                _builtins.TryGetGlobal(callable.Identifier.Value, out var global))
            {
                var type = global.Kind == BuiltinApiKind.Constructor &&
                    global.Constructors.Count != 0
                    ? global.Constructors[0].ReturnType
                    : global.Name;
                reference = CreateTypeReference(type);
                return true;
            }
        }

        if (call.Target is not GetPropertyExpression
            {
                Object: var receiver,
                Property: NameExpression property
            })
        {
            return false;
        }

        if (receiver is NameExpression owner &&
            !IsSourceDefinedReference(owner) &&
            TryResolveStaticCall(
                call, visited, owner.Identifier.Value,
                property.Identifier.Value,
                out reference,
                out declaringModule,
                out declaringPath))
        {
            return true;
        }

        return TryResolveProperty(receiver, property.Identifier.Value, visited,
            out reference, out declaringModule, out declaringPath, call);
    }

    private bool TryResolveStaticCall(
        FunctionCallExpression call, HashSet<Expression> visited, string ownerName,
        string memberName,
        out TypeReference reference,
        out ModuleDeclaration declaringModule,
        out string declaringPath)
    {
        reference = null!;
        declaringModule = _module;
        declaringPath = _modulePath;

        if (_builtins != null)
        {
            if (BuiltinModuleQuery.TryResolve(_builtins, _module, ownerName, out var module) &&
                module.TryGetMember(memberName, out var moduleMember))
            {
                reference = CreateTypeReference(moduleMember.ReturnType);
                return true;
            }

            if (_builtins.TryGetGlobalMember(ownerName, memberName, out var builtinMember))
            {
                reference = CreateTypeReference(builtinMember.ReturnType);
                return true;
            }
        }

        if (_ambient != null &&
            _ambient.TryGetMember(
                ownerName,
                memberName,
                instanceMembers: false,
                out var ambientMember) &&
            SelectOverload(ambientMember, call, visited)?.ReturnType is { } result)
        {
            reference = result;
            return true;
        }

        if (_workspace == null ||
            string.IsNullOrEmpty(_modulePath))
        {
            return false;
        }

        var indexed = _workspace.TryGetModule(_modulePath);
        if (indexed == null ||
            !indexed.ImportsByAlias.TryGetValue(ownerName, out var import))
        {
            return false;
        }

        var target = _workspace.TryGetModule(import.TargetPath);
        if (target == null ||
            !TryFindFunction(target.Module, memberName, out var imported) ||
            imported.Access != MemberAccess.Export ||
            imported.ReturnType == null)
        {
            return false;
        }

        reference = imported.ReturnType;
        declaringModule = target.Module;
        declaringPath = target.Path;
        return true;
    }

    private bool TryResolveProperty(
        Expression receiver, string name,
        HashSet<Expression> visited,
        out TypeReference reference,
        out ModuleDeclaration declaringModule,
        out string declaringPath,
        FunctionCallExpression? call = null)
    {
        reference = null!;
        declaringModule = _module;
        declaringPath = _modulePath;
        if (call == null && receiver is NameExpression owner && _ambient != null &&
            !IsSourceDefinedReference(owner) &&
            _ambient.TryGetMember(owner.Identifier.Value, name, instanceMembers: false, out var member) &&
            member.Kind is AmbientMemberKind.Const or AmbientMemberKind.Var && member.ReturnType != null)
        {
            reference = member.ReturnType;
            return true;
        }
        if (!TryResolve(
                receiver,
                visited,
                out var ownerReference,
                out var ownerModule,
                out var ownerPath))
        {
            return false;
        }

        if (_builtins != null &&
            TryNormalizeBuiltinType(ownerReference.DisplayName, out var prototypeName) &&
            _builtins.TryGetPrototypeMember(
                prototypeName,
                name,
                out var prototypeMember))
        {
            reference = CreateTypeReference(prototypeMember.ReturnType);
            return true;
        }

        if (_ambient != null &&
            _ambient.TryGetMember(
                ownerReference.Name,
                name,
                instanceMembers: true,
                out var ambientMember) &&
            (call == null ? ambientMember : SelectOverload(ambientMember, call, visited))?.ReturnType is { } result)
        {
            reference = result;
            return true;
        }

        string? path = ownerPath;
        if (!TryResolveShapeField(ownerReference, name, ref ownerModule, ref path, out var field)) return false;

        if (call == null)
        {
            reference = field.Type;
        }
        else
        {
            if (!TryResolveCallable(field.Type, ref ownerModule, ref path, out var signature) ||
                signature.ReturnType == null) return false;
            reference = signature.ReturnType;
        }
        declaringModule = ownerModule;
        declaringPath = path!;
        return true;
    }

    private bool TryResolveShapeField(TypeReference owner, string name, ref ModuleDeclaration module,
        ref string? path, out TypeFieldDeclaration field)
    {
        field = null!;
        if (owner.Declaration is TypeDeclaration { IsAnonymous: true } anonymous)
            return anonymous.TryGetField(name, out field);
        return AuroraShapeQuery.TryResolveScope(owner, _workspace, ref module, ref path) &&
            module.TryGetType(owner.Name, out var shape) &&
            (owner.Qualifier == null || shape.Access == MemberAccess.Export) &&
            shape.TryGetField(name, out field);
    }

    public bool TryResolveCallable(Expression expression, out FunctionTypeDeclaration signature)
    {
        signature = null!;
        if (!TryResolve(expression, out var type, out var module, out var declaringPath)) return false;
        string? path = declaringPath;
        return TryResolveCallable(type, ref module, ref path, out signature);
    }

    private bool TryResolveCallable(TypeReference type, ref ModuleDeclaration module, ref string? path,
        out FunctionTypeDeclaration signature)
    {
        signature = null!;
        if (!AuroraShapeQuery.TryResolveScope(type, _workspace, ref module, ref path)) return false;
        if (type.Qualifier != null)
            return module.TryGetFunctionType(type.Name, out signature) && signature.Access == MemberAccess.Export;
        return module.TryResolveFunctionType(type, out signature) ||
            (_ambient != null && _ambient.TryGetFunctionType(type.Name, out signature));
    }

    private bool TryResolveBuiltinPrototype(
        Expression expression,
        HashSet<Expression> visited,
        out string prototypeName)
    {
        prototypeName = string.Empty;
        return _builtins != null &&
            TryResolve(expression, visited, out var reference, out _, out _) &&
            TryNormalizeBuiltinType(reference.DisplayName, out prototypeName);
    }

    private bool TryNormalizeBuiltinType(string rawType, out string prototypeName)
    {
        prototypeName = string.Empty;
        var parts = rawType.Split(
            '|',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string? resolved = null;
        for (var i = 0; i < parts.Length; i++)
        {
            if (IsNullType(parts[i]))
            {
                continue;
            }

            var normalized = NormalizeSingleType(parts[i]);
            if (resolved != null &&
                !string.Equals(resolved, normalized, StringComparison.Ordinal))
            {
                return false;
            }

            resolved = normalized;
        }

        if (resolved == null || _builtins == null ||
            !_builtins.TryGetGlobal(resolved, out _))
        {
            return false;
        }

        prototypeName = resolved;
        return true;
    }

    private static bool TryFindFunction(
        ModuleDeclaration module,
        string name,
        out FunctionDeclaration function)
    {
        for (var i = 0; i < module.Functions.Count; i++)
        {
            var candidate = module.Functions[i];
            if (candidate.Name != null &&
                StringComparer.Ordinal.Equals(candidate.Name.Value, name))
            {
                function = candidate;
                return true;
            }
        }

        function = null!;
        return false;
    }

    private bool TryFindModuleVariable(
        string name,
        out VariableDeclaration variable)
    {
        for (var i = 0; i < _module.Statements.Count; i++)
        {
            if (_module.Statements[i] is VariableDeclaration candidate &&
                candidate.Name != null &&
                StringComparer.Ordinal.Equals(candidate.Name.Value, name))
            {
                variable = candidate;
                return true;
            }
        }

        variable = null!;
        return false;
    }

    private static TypeReference CreateTypeReference(string typeName)
    {
        var token = new IdentifierToken
        {
            Value = NormalizeSingleType(typeName)
        };
        return new TypeReference(token);
    }

    private static string NormalizeSingleType(string rawType)
    {
        var type = rawType.Trim();
        if (type.EndsWith("[]", StringComparison.Ordinal))
        {
            return "Array";
        }

        return type.ToLowerInvariant() switch
        {
            "array" => "Array",
            "boolean" or "bool" => "Boolean",
            "date" => "Date",
            "function" or "func" => "Function",
            "number" => "Number",
            "object" => "Object",
            "regex" or "regexp" => "Regex",
            "string" => "String",
            _ => type
        };
    }

    private static bool IsNullType(string type)
    {
        return string.Equals(type, "null", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "undefined", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "void", StringComparison.OrdinalIgnoreCase);
    }
}
