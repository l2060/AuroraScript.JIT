using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Text;

namespace AuroraScript.Compiler.Backend.Code
{
    /// <summary>
    /// Resolves source contracts into the coarse facts used by the typed
    /// backend. Custom types stay Object facts; their fields supply native
    /// Number/Boolean/packed-array facts after a checked boundary. Host NativeType
    /// names resolve through the engine catalog.
    /// </summary>
    internal static class TypeReferenceFacts
    {
        // A single literal shared by all closures of the same signature. Unannotated
        // slots are wildcards. Nominal references use the defining module.
        internal static string SignatureTypes(CallableSignature signature, out int arity)
        {
            arity = signature.Arity;
            var fixedCount = arity < 0 ? ~arity : arity;
            if (fixedCount > short.MaxValue)
                throw new AuroraCompilationException(AuroraCompilationStage.Emission, signature.Parameters[short.MaxValue],
                    "Callable signature exceeds the supported parameter count.");
            StringBuilder types = null;
            for (var i = 0; i <= fixedCount; i++)
            {
                var type = signature.GetSlot(i);
                if (types != null && i != 0) types.Append('\0');
                if (type == null) continue;
                types ??= new StringBuilder().Append('\0', i);
                if (type.Declaration != null) types.Append(type.Declaration.Range.FileName).Append('#');
                types.Append(type.Name);
            }
            return types?.ToString();
        }

        public static FunctionPlan GetImportedFunction(ModulePlan module,
            IReadOnlyDictionary<NameExpression, BoundName> names, Expression target)
        {
            if (target is GetPropertyExpression { Object: NameExpression owner, Property: NameExpression member } &&
                names.TryGetValue(owner, out var binding) && !binding.IsLocal && binding.ModuleSymbol.IsValid &&
                module.TryGetImportedModule(binding.ModuleSymbol, out var imported) &&
                imported.TryGetExportedFunction(member.Identifier.Value, out var function) && !function.IsReassigned)
                return function;
            return null;
        }

        public static TypeReference GetBindingContract(ModulePlan module, FunctionPlan function, BoundName binding)
        {
            var local = binding.Local;
            var upvalue = binding.Upvalue;
            while (!local.IsValid && upvalue.IsValid)
            {
                var capture = function.UpvalueSlots[upvalue.Value];
                function = module.Functions[module.GetFunctionIndex(capture.SourceFunction)];
                local = capture.SourceLocal;
                upvalue = capture.SourceUpvalue;
            }
            if (binding.ModuleSymbol.IsValid)
                return (module.Symbols[binding.ModuleSymbol].Declaration as VariableDeclaration)?.DeclaredType;
            return local.IsValid ? (function.LocalSlots[local.Value].Declaration as VariableDeclaration)?.DeclaredType : null;
        }

        public static TypeDeclaration GetShape(ModulePlan module, FunctionPlan function,
            IReadOnlyDictionary<NameExpression, BoundName> names, IReadOnlyDictionary<Expression, TypeDeclaration> shapes,
            Expression owner)
        {
            while (owner is GroupExpression { Expressions.Count: 1 } group) owner = group.Expression;
            var shape = shapes?.GetValueOrDefault(owner);
            if (shape == null && owner is NameExpression name && names.TryGetValue(name, out var binding))
                TryGetCustomType(module.Declaration, GetBindingContract(module, function, binding), out shape);
            return shape;
        }

        public static TypeReference GetFieldContract(ModulePlan module, FunctionPlan function,
            IReadOnlyDictionary<NameExpression, BoundName> names, IReadOnlyDictionary<Expression, TypeDeclaration> shapes,
            Expression owner, string fieldName) =>
            GetFieldContract(GetShape(module, function, names, shapes, owner), fieldName);

        public static TypeReference GetFieldContract(TypeDeclaration shape, string fieldName) =>
            shape != null && fieldName != null && shape.TryGetField(fieldName, out var field) ? field.Type : null;

        public static bool TryGetCallableType(ModulePlan module, FunctionPlan function,
            IReadOnlyDictionary<NameExpression, BoundName> names, IReadOnlyDictionary<Expression, TypeDeclaration> shapes,
            Expression expression, out FunctionTypeDeclaration declaration, out ModuleDeclaration declarationModule)
        {
            while (expression is GroupExpression { Expressions.Count: 1 } group) expression = group.Expression;
            var contract = expression switch
            {
                NameExpression name when names.TryGetValue(name, out var binding) => GetBindingContract(module, function, binding),
                CheckExpression check => check.AssertedType,
                GetElementExpression { Index: LiteralExpression { Token: StringToken text } } element =>
                    GetFieldContract(module, function, names, shapes, element.Object, text.Value),
                GetPropertyExpression { Property: NameExpression key } property =>
                    GetFieldContract(module, function, names, shapes, property.Object, key.Identifier.Value),
                _ => null
            };
            declarationModule = null;
            if (!TryGetFunctionType(module.Declaration, contract, out declaration)) return false;
            declarationModule = declaration.Parent as ModuleDeclaration ?? module.Declaration;
            return true;
        }

        public static FlowValueType GetFlowType(
            ModuleDeclaration module,
            TypeReference type,
            HostExportCatalog hostExports = null) =>
            GetFlowType(module, type, hostExports, out _);

        public static FlowValueType GetFlowType(ModuleDeclaration module, TypeReference type,
            HostExportCatalog hostExports, out HostNativeObjectDescriptor native)
        {
            native = null;
            if (type == null)
            {
                return FlowValueType.None;
            }

            if (IsVoid(type))
            {
                return FlowValueType.Null;
            }

            var builtin = FlowValueTypeFacts.FromCheckedTypeName(type.Name);
            if (builtin != FlowValueType.None)
            {
                // Array has Object flow but a ScriptArray native entry. Keep
                // the storage descriptor separate from the language-level kind.
                if ((builtin & FlowValueTypeFacts.References) != 0)
                    TryGetNativeObject(hostExports, type, out native);
                return builtin;
            }

            if (type.Declaration is TypeDeclaration or FunctionTypeDeclaration ||
                TryGetNativeObject(hostExports, type, out native))
            {
                return FlowValueType.Object;
            }

            if (TryGetClrType(hostExports, type, out _))
            {
                return FlowValueType.Object;
            }

            if (TryGetFunctionType(module, type, out _))
            {
                return FlowValueType.Object;
            }

            return module != null && module.TryResolveType(type, out _)
                ? FlowValueType.Object
                : FlowValueType.None;
        }

        public static bool TryGetCustomType(
            ModuleDeclaration module,
            TypeReference type,
            out TypeDeclaration declaration)
        {
            declaration = null;
            return type != null &&
                module != null &&
                module.TryResolveType(type, out declaration);
        }

        public static bool TryGetFunctionType(
            ModuleDeclaration module,
            TypeReference type,
            out FunctionTypeDeclaration declaration)
        {
            declaration = null;
            return type != null &&
                module != null &&
                module.TryResolveFunctionType(type, out declaration);
        }

        public static bool TryGetNativeObject(
            HostExportCatalog hostExports,
            TypeReference type,
            out HostNativeObjectDescriptor descriptor)
        {
            descriptor = null;
            return hostExports != null &&
                type != null &&
                type.Qualifier == null &&
                hostExports.TryGetNativeObject(type.Name, out descriptor);
        }

        public static bool TryGetClrType(
            HostExportCatalog hostExports,
            TypeReference type,
            out Type clrType)
        {
            clrType = null;
            return hostExports != null &&
                type != null &&
                type.Qualifier == null &&
                hostExports.ClrTypes.TryGetType(type.Name, 0, out clrType);
        }

        public static bool IsVoid(TypeReference type)
        {
            return type != null &&
                type.Qualifier == null &&
                string.Equals(type.Name, "void", System.StringComparison.Ordinal);
        }
    }
}
