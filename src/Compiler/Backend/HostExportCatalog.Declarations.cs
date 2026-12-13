using AuroraScript.Compiler.Analyzer;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Hosting;
using AuroraScript.Runtime.Types;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;

namespace AuroraScript.Compiler.Backend
{
    internal sealed partial class HostExportCatalog
    {
        // Use the same selected, generated exports as direct calls. Public CLR
        // members alone confer no script visibility.
        internal string GenerateDeclarations(ReadOnlySpan<NativeExportType.Registration> registrations)
        {
            var text = new StringBuilder("@global();\n");
            var names = new string[registrations.Length];
            for (var i = 0; i < names.Length; i++) names[i] = registrations[i].Name;
            Array.Sort(names, StringComparer.Ordinal);
            foreach (var name in names)
            {
                if (!IsIdentifier(name) || Symbols.FromSpan(name) != null)
                    throw new InvalidOperationException($"Native type '{name}' cannot be declared in script.");

                text.Append("\ndeclare type ").Append(name).Append(" {\n");
                if (TryGetNativeObject(name, out var owner))
                {
                    if (owner.Constructor != null)
                        AppendSignature(text, "constructor", owner.Constructor, owner.ConstructorParameterKinds.Length);

                    foreach (var field in owner.Fields.OrderBy(f => f.MemberName, StringComparer.Ordinal))
                        AppendField(field.IsReadOnly ? "const " : "var ", field.MemberName, field.Field.FieldType);
                    foreach (var getter in owner.Getters.OrderBy(g => g.MemberName, StringComparer.Ordinal))
                        AppendField(owner.TryGetSetter(getter.MemberName, out _) ? "var " : "const ",
                            getter.MemberName, getter.Method.ReturnType);
                    foreach (var method in owner.Methods.OrderBy(m => m.MemberName, StringComparer.Ordinal))
                        AppendMethod("func ", method.MemberName, method.Method, method.ParameterKinds.Length, method.NextOverload != null);
                }

                foreach (var (key, field) in _constants.Where(p => p.Key.GlobalName == name)
                    .OrderBy(p => p.Key.MemberName, StringComparer.Ordinal))
                    AppendField("static const ", key.MemberName, field.FieldType);
                foreach (var (key, export) in _exports.Where(p => p.Key.GlobalName == name)
                    .OrderBy(p => p.Key.MemberName, StringComparer.Ordinal))
                    AppendMethod("static func ", key.MemberName, export.Method, export.ParameterKinds.Length, export.NextOverload != null);
                if (_dynamicSignatures != null)
                {
                    foreach (var (key, export) in _dynamicSignatures.Where(p => p.Key.GlobalName == name && !_exports.ContainsKey(p.Key))
                        .OrderBy(p => p.Key.MemberName, StringComparer.Ordinal))
                    {
                        var method = ResolveCoreMethod(export) ?? throw new InvalidOperationException(
                            $"Cannot resolve generated signature for '{name}.{key.MemberName}'.");
                        AppendMethod("static func ", key.MemberName, method, export.ParameterKinds.Length, false);
                    }
                }
                text.Append("}\n");
            }
            return text.ToString();

            void AppendField(string prefix, string member, Type type)
            {
                text.Append("    ").Append(prefix);
                if (DeclarationType(type) is { } kind) text.Append(kind).Append(' ');
                text.Append(MemberName(member)).Append(";\n");
            }

            void AppendMethod(string prefix, string member, MethodInfo method, int count, bool overloaded)
            {
                // Ambient declarations allow one signature per member and scope.
                if (overloaded) text.Append("    // Primary overload only.\n");
                AppendSignature(text, prefix + MemberName(member), method, count);
            }
        }

        internal bool TryGetDeclaredGlobal(string owner, string name, out MethodInfo method, out int count)
        {
            if (TryGetGlobal(owner, name, out var direct))
            {
                method = direct.Method;
                count = direct.ParameterKinds.Length;
                return true;
            }
            if (_dynamicSignatures != null && _dynamicSignatures.TryGetValue(new ExportKey(owner, name), out var export))
            {
                method = ResolveCoreMethod(export);
                count = export.ParameterKinds.Length;
                return method != null;
            }
            method = null;
            count = 0;
            return false;
        }

        private void AppendSignature(StringBuilder text, string name, MethodBase method, int count)
        {
            text.Append("    ").Append(name).Append('(');
            var parameters = method.GetParameters();
            var used = new HashSet<string>(StringComparer.Ordinal);
            // ScriptContext and thisObject, if present, precede script parameters.
            for (var i = 0; i < count; i++)
            {
                if (i != 0) text.Append(", ");
                var parameter = parameters[parameters.Length - count + i];
                var type = parameter.ParameterType;
                if (DeclarationType(type.IsArray ? type.GetElementType() : type) is { } kind)
                    text.Append(kind).Append(' ');
                if (type.IsArray) text.Append("...");
                var id = parameter.Name;
                if (!IsIdentifier(id) || Symbols.FromSpan(id) != null) id = "arg" + i;
                while (!used.Add(id)) id += "_";
                text.Append(id);
            }
            text.Append(')');
            if (method is MethodInfo info && DeclarationType(info.ReturnType) is { } result)
                text.Append(' ').Append(result);
            text.Append(";\n");
        }

        private string DeclarationType(Type type)
        {
            if (type == typeof(void)) return "void";
            if (type == typeof(ScriptObject)) return "Object";
            if (type == typeof(ScriptArray)) return "Array";
            if (TryGetNativeObject(type, out var native)) return native.TypeName;
            if (typeof(ScriptPackedArray).IsAssignableFrom(type))
            {
                var packed = TypedRuntimeMetadata.GetPackedArrayType(type);
                return packed == FlowValueType.None ? null : packed.ToString();
            }
            return ClrTypeCatalog.GetFlowType(type) switch
            {
                FlowValueType.Int32 => "int32",
                FlowValueType.UInt32 => "uint32",
                FlowValueType.Int64 => "int64",
                FlowValueType.UInt64 => "uint64",
                FlowValueType.Number => "Number",
                FlowValueType.Boolean => "Boolean",
                FlowValueType.String => "String",
                _ => null // ScriptDatum or a CLR type with no script contract.
            };
        }

        private static string MemberName(string name) => IsIdentifier(name) ? name :
            throw new InvalidOperationException($"Native member '{name}' cannot be declared in script.");

        private static bool IsIdentifier(string name) =>
            !string.IsNullOrEmpty(name) && AuroraLexer.IsIdentifierStart(name[0]) && name.All(AuroraLexer.IsIdentifierPart);
    }
}
