using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Binding;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Property;
using System.Collections.Generic;

namespace AuroraScript.Compiler.Backend.Analysis
{
    internal static class ModulePatchRules
    {
        // This decision depends only on declarations. An include copies exports,
        // whereas an import merely binds a module reference.
        internal static string StableExport(ModuleDeclaration module, HashSet<ModuleDeclaration> visited = null)
        {
            foreach (var statement in module.Statements)
            {
                if (statement is VariableDeclaration { IsDeclare: false, IsConst: true, Access: MemberAccess.Export } variable)
                    return "export const " + variable.Name?.Value;
                if (statement is EnumDeclaration { Access: MemberAccess.Export } enumeration)
                    return "export enum " + enumeration.Identifier.Value;
            }
            foreach (var function in module.Functions)
                if (function.IsNative && function.Access == MemberAccess.Export && function.Flags != FunctionFlags.Declare)
                    return "export native func " + function.Name.Value;
            foreach (var import in module.Imports)
            {
                if (!import.Include) continue;
                if (import.LoadedModule != null)
                {
                    if (import.LoadedModule.StableExport is { } loaded) return loaded;
                    continue;
                }
                if (import.Module != null && (visited ??= new()).Add(import.Module) &&
                    StableExport(import.Module, visited) is { } reason) return reason;
            }
            return null;
        }

        internal static AuroraCompilationException StableModule(string path, string reason) =>
            new(AuroraCompilationStage.Binding, path, 1, 1,
                $"Module '{path}' cannot be hot updated because of '{reason}'. Rebuild and create a new domain.");

        internal static void Validate(ModulePlan plan, ScriptModule existing, HotPatchType patchType)
        {
            bool replace = (patchType & HotPatchType.Replace) != 0;
            foreach (var property in existing.OwnProperties)
            {
                var name = property.Name;
                var declaredType = existing.GetDeclaredType(name);
                if (!plan.TryGetSymbol(name, out var id) || plan.Symbols[id].HasFlag(BackendSymbolFlags.DeclaredOnly))
                {
                    if (replace && declaredType != null) throw Conflict(plan.Declaration, name);
                    continue;
                }

                var symbol = plan.Symbols[id];
                var node = symbol.Declaration;
                var variable = node as VariableDeclaration;
                if (declaredType != null && (variable == null || variable.IsConst ||
                    variable.DeclaredType?.DisplayName != declaredType ||
                    property.Meta.ModuleExport != (symbol.Access == MemberAccess.Export) ||
                    !ReferenceEquals(node.Parent, plan.Declaration)))
                    throw Conflict(node, name);
                if (replace) continue;

                if ((property.Meta.Flags & PropertyFlags.ImportAlias) != 0 &&
                    node is ImportDeclaration import &&
                    existing.TryGetOwnDataProperty(name, out var target) && target.Reference is ScriptModule dependency &&
                    ScriptPath.Comparer.Equals(dependency.Source.FullPath, import.Reference.FullPath))
                {
                    import.ReuseAlias = true;
                    continue;
                }

                if (property.Meta.ModuleConstant || property.Meta.NativeFunction ||
                    node is EnumDeclaration or ImportDeclaration or FunctionDeclaration { IsNative: true } ||
                    variable?.IsConst == true || variable?.DeclaredType?.DisplayName != declaredType)
                    throw Conflict(node, name);
            }
        }

        private static AuroraCompilationException Conflict(AstNode node, string name) =>
            new(AuroraCompilationStage.Binding, node,
                $"Cannot redefine module binding '{name}' in this patch. Reference existing constants, enums and native functions by name in incremental patches.");
    }
}
