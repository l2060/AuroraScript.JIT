using AuroraScript.Compiler.Analyzer;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System;
using System.Collections.Generic;
using AuroraScript.Hosting;
using System.Linq;
using System.Reflection;

namespace AuroraScript.Compiler.Backend
{
    internal sealed partial class HostExportCatalog
    {
        // Use the same selected, generated exports as direct calls. Public CLR
        // members alone confer no script visibility.
        internal NativeApi DescribeNativeApi(CompilerOptions.NativeTypeSnapshot types)
        {
            var registrations = types.Registrations;
            var result = new NativeApiType[registrations.Length];
            for (var i = 0; i < registrations.Length; i++)
            {
                var name = registrations[i].Name;
                if (!IsIdentifier(name) || Symbols.FromSpan(name) != null)
                    throw new InvalidOperationException($"Native type '{name}' cannot be declared in script.");

                var members = new List<NativeApiMember>();
                if (TryGetNativeObject(name, out var owner))
                {
                    if (owner.Constructor != null)
                        members.Add(Signature("constructor", owner.Constructor, owner.ConstructorParameterKinds.Length));

                    foreach (var field in owner.Fields.OrderBy(f => f.MemberName, StringComparer.Ordinal))
                        members.Add(Field(field.MemberName, field.Field, field.Field.FieldType, field.IsReadOnly));
                    foreach (var getter in owner.Getters.OrderBy(g => g.MemberName, StringComparer.Ordinal))
                        members.Add(Field(getter.MemberName, getter.Method, getter.Method.ReturnType,
                            !owner.TryGetSetter(getter.MemberName, out _)));
                    foreach (var method in owner.Methods.OrderBy(m => m.MemberName, StringComparer.Ordinal))
                        for (var current = method; current != null; current = current.NextOverload)
                            members.Add(Signature(method.MemberName, current.Method, current.ParameterKinds.Length));
                }

                foreach (var (key, field) in _constants
                    .Where(p => p.Key.GlobalName == name && IsSelectedOwner(name, p.Value.DeclaringType))
                    .OrderBy(p => p.Key.MemberName, StringComparer.Ordinal))
                    members.Add(new NativeApiMember(MemberName(key.MemberName), "const", true, DeclarationType(field.FieldType),
                        Array.Empty<NativeApiParameter>(), Description(field),
                        ConstantLiteral: typeof(IAuroraNativeInstance).IsAssignableFrom(field.FieldType)
                            ? null : NativeLiteral.Format(NativeLiteral.FieldValue(field))));
                var keys = _exports.Keys.AsEnumerable();
                if (_dynamicSignatures != null) keys = keys.Union(_dynamicSignatures.Keys);
                foreach (var key in keys.Where(k => k.GlobalName == name).OrderBy(k => k.MemberName, StringComparer.Ordinal))
                    foreach (var (method, count) in DeclaredGlobals(name, key.MemberName))
                        members.Add(Signature(key.MemberName, method, count, true));
                result[i] = new NativeApiType(name, members.ToArray(), Description(types[i]));
            }
            Array.Sort(result, (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
            return new NativeApi(result);

            NativeApiMember Field(string member, MemberInfo info, Type type, bool readOnly) =>
                new(MemberName(member), readOnly ? "const" : "var", false, DeclarationType(type),
                    Array.Empty<NativeApiParameter>(), Description: Description(info));
        }

        private static string Description(MemberInfo member) =>
            member.GetCustomAttribute<ScriptDocAttribute>(false)?.Text;

        internal IEnumerable<(MethodInfo Method, int Count)> DeclaredGlobals(string owner, string name)
        {
            if (TryGetGlobal(owner, name, out var first))
                for (var current = first; current != null; current = current.NextOverload)
                    yield return (current.Method, current.ParameterKinds.Length);

            if (_dynamicSignatures == null || !_dynamicSignatures.TryGetValue(new ExportKey(owner, name), out var group))
                yield break;
            foreach (var export in group)
            {
                var method = ResolveCoreMethod(export) ?? throw new InvalidOperationException(
                    $"Cannot resolve generated signature for '{owner}.{name}'.");
                yield return (method, export.ParameterKinds.Length);
            }
        }

        private NativeApiMember Signature(string name, MethodBase method, int count, bool isStatic = false)
        {
            var args = new NativeApiParameter[count];
            var parameters = method.GetParameters();
            var used = new HashSet<string>(StringComparer.Ordinal);
            // ScriptContext and thisObject, if present, precede script parameters.
            for (var i = 0; i < count; i++)
            {
                var parameter = parameters[parameters.Length - count + i];
                var type = parameter.ParameterType;
                var id = parameter.Name;
                if (!IsIdentifier(id) || Symbols.FromSpan(id) != null) id = "arg" + i;
                while (!used.Add(id)) id += "_";
                var element = DeclarationParameterType(type, out var variadic);
                args[i] = new NativeApiParameter(id, DeclarationType(element), variadic,
                    parameter.HasDefaultValue ? NativeLiteral.FormatDefault(parameter.DefaultValue) : null,
                    parameter.GetCustomAttribute<ScriptDocAttribute>()?.Text);
            }
            return new NativeApiMember(MemberName(name), method is ConstructorInfo ? "constructor" : "func",
                isStatic, method is MethodInfo info ? DeclarationType(info.ReturnType) : null, args, Description(method),
                (method as MethodInfo)?.ReturnParameter.GetCustomAttribute<ScriptDocAttribute>()?.Text);
        }

        internal static Type DeclarationParameterType(Type type, out bool variadic)
        {
            if (type == typeof(ReadOnlySpan<ScriptDatum>))
            {
                variadic = true;
                return typeof(ScriptDatum);
            }
            variadic = type.IsArray;
            return variadic ? type.GetElementType() : type;
        }

        internal string DeclarationType(Type type)
        {
            if (NarrowIntegerInfo.For(type) is { } narrow) return narrow.Name;
            if (type == typeof(float)) return "float32";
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
                FlowValueType.Number => "float64",
                FlowValueType.Boolean => "Boolean",
                FlowValueType.String => "String",
                _ => null // ScriptDatum or a CLR type with no script contract.
            };
        }

        private static string MemberName(string name) => IsIdentifier(name) ? name :
            throw new InvalidOperationException($"Native member '{name}' cannot be declared in script.");

        internal static bool IsIdentifier(string name) =>
            !string.IsNullOrEmpty(name) && AuroraLexer.IsIdentifierStart(name[0]) && name.All(AuroraLexer.IsIdentifierPart);
    }
}
