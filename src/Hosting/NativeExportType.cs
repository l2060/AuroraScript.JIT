using AuroraScript.Runtime.Types;
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace AuroraScript.Hosting
{
    /// <summary>
    /// Shared shape checks for host <see cref="NativeTypeAttribute"/> types and
    /// <see cref="NativePackageAttribute"/> types. Compiler options and package
    /// definitions must agree on what is selectable.
    /// </summary>
    internal static class NativeExportType
    {
        internal readonly record struct Registration(string Name, Action<ScriptObject, bool, bool> Register);

        // Unmarked subclasses inherit the nearest declared contract. No engine-specific
        // registration or access decision is shared by this cache.
        private static readonly ConditionalWeakTable<Type, Declaration> Declarations = new();
        internal sealed record Declaration(Type Type, string Name);

        internal static Declaration GetDeclaration(Type type) => Declarations.GetValue(type, static actual =>
        {
            for (var current = actual; current != null; current = current.BaseType)
                if (current.GetCustomAttribute<NativeTypeAttribute>(inherit: false) is { } attribute)
                    return new Declaration(current, attribute.TypeName);
            return new Declaration(null, null);
        });

        public static Registration RequireHostNativeType(Type type, string paramName)
        {
            ArgumentNullException.ThrowIfNull(type, paramName);
            if (!IsHostClass(type))
                throw new ArgumentException(
                    $"Type '{type.FullName}' must be a generated NativeType or a sealed ScriptObject host class.", paramName);
            var native = RequireNativeTypeAttribute(type, paramName);
            if (type.GetCustomAttribute<NativePackageAttribute>() != null)
            {
                throw new ArgumentException(
                    $"Native package '{type.FullName}' cannot be listed in NativeTypes. Enable it with WithPackages.",
                    paramName);
            }

            if (type.IsDefined(typeof(NativeReceiverAttribute), inherit: false))
            {
                throw new ArgumentException(
                    $"Native value receiver '{type.FullName}' cannot replace an engine-owned immutable prototype.",
                    paramName);
            }

            if (type.Assembly == typeof(AuroraEngine).Assembly)
            {
                throw new ArgumentException(
                    $"Engine infrastructure type '{type.FullName}' is always available and cannot be listed in NativeTypes.",
                    paramName);
            }

            if (!type.IsPublic)
                throw new ArgumentException(
                    $"Native type '{type.FullName}' must be public for generated script access.", paramName);

            var register = RequireMethod(type, "Register", typeof(ScriptObject), typeof(bool), typeof(bool));
            return new Registration(native.TypeName, register.CreateDelegate<Action<ScriptObject, bool, bool>>());
        }

        public static NativeTypeAttribute RequireNativePackageType(Type type, string paramName)
        {
            ArgumentNullException.ThrowIfNull(type, paramName);
            RequireGeneratedClass(type, paramName);
            var native = RequireNativeTypeAttribute(type, paramName);
            if (type.GetCustomAttribute<NativePackageAttribute>() == null)
            {
                throw new ArgumentException(
                    $"Type '{type.FullName}' is not marked with NativePackageAttribute.",
                    paramName);
            }

            if (type.IsDefined(typeof(NativeReceiverAttribute), inherit: false))
            {
                throw new ArgumentException(
                    $"Native package '{type.FullName}' cannot declare a native receiver.",
                    paramName);
            }

            RequireMethod(type, "RegisterPackage", typeof(ScriptObject));
            return native;
        }

        public static bool IsSelectableHostNativeType(Type type)
        {
            return type != null &&
                type.IsPublic && type.Assembly != typeof(AuroraEngine).Assembly &&
                IsHostClass(type) &&
                type.IsDefined(typeof(NativeTypeAttribute), inherit: false) &&
                !type.IsDefined(typeof(NativeReceiverAttribute), inherit: false) &&
                type.GetCustomAttribute<NativePackageAttribute>() == null &&
                FindMethod(type, "Register", typeof(ScriptObject), typeof(bool), typeof(bool)) !=
                    null;
        }

        private static NativeTypeAttribute RequireNativeTypeAttribute(Type type, string paramName)
        {
            return type.GetCustomAttribute<NativeTypeAttribute>(inherit: false) ??
                throw new ArgumentException(
                    $"Type '{type.FullName}' is not marked with NativeTypeAttribute.",
                    paramName);
        }

        private static void RequireGeneratedClass(Type type, string paramName)
        {
            if (IsGeneratedClass(type))
            {
                return;
            }

            throw new ArgumentException(
                $"Type '{type.FullName}' must be a sealed, non-generic, top-level ScriptObject class.",
                paramName);
        }

        private static bool IsGeneratedClass(Type type)
        {
            return type.IsClass &&
                type.IsSealed &&
                !type.IsAbstract &&
                !type.IsGenericType &&
                !type.IsNested &&
                typeof(ScriptObject).IsAssignableFrom(type);
        }

        private static bool IsHostClass(Type type) =>
            typeof(ScriptObject).IsAssignableFrom(type) ? IsGeneratedClass(type) :
            type.IsClass && !type.IsGenericType && !type.IsNested && !(type.IsAbstract && type.IsSealed) &&
            typeof(IAuroraNativeInstance).IsAssignableFrom(type);

        private static MethodInfo RequireMethod(Type type, string name, params Type[] parameterTypes)
        {
            var method = FindMethod(type, name, parameterTypes);
            if (method != null) return method;

            throw new InvalidOperationException(
                name == "RegisterPackage"
                    ? $"Native package '{type.FullName}' does not expose its generated RegisterPackage method."
                    : $"Native type '{type.FullName}' does not expose its generated Register method.");
        }

        private static MethodInfo FindMethod(Type type, string name, params Type[] parameterTypes)
        {
            var method = type.GetMethod(
                name,
                BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly | BindingFlags.ExactBinding,
                binder: null,
                types: parameterTypes,
                modifiers: null);
            return method is { IsGenericMethod: false } && method.ReturnType == typeof(void) ? method : null;
        }
    }
}
