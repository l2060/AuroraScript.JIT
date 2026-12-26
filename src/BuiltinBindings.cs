using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Builtin;
using AuroraScript.Runtime.Types;
using System;
using System.Reflection;

namespace AuroraScript
{
    internal static class BuiltinBindings
    {
        // Registration and direct binding share the same protected globals.
        // List only signatures equivalent to the adapter for exact, non-null inputs.
        private static readonly Binding[] Bindings =
        [
            new(ScriptHashMap.Type, Type.EmptyTypes, [typeof(int)]),
            new(ScriptRegex.Type),
            new(StringBuffer.Type, Type.EmptyTypes, [typeof(string)])
        ];

        // Only deterministic, non-throwing operations with the same result on
        // every target. Never execute a host-provided method during compilation.
        private static readonly Func<double, double>[] PureUnary =
        [
            MathSupport.AbsCore, MathSupport.CeilCore, MathSupport.FloorCore, MathSupport.RoundCore
        ];

        internal static bool TryEvaluate(MethodInfo method, double argument, out double result)
        {
            foreach (var function in PureUnary)
            {
                if (function.Method != method) continue;
                result = function(argument);
                return true;
            }
            result = default;
            return false;
        }

        internal sealed class Binding
        {
            internal readonly ScriptType Global;
            internal readonly FieldInfo Field;
            private readonly (ConstructorInfo Target, Type[] Parameters)[] _constructors;

            internal Binding(ScriptType global, params Type[][] signatures)
            {
                Global = global;
                // NativeConstructor is nested in its owner. The generator publishes
                // the same singleton through a public static readonly Type field.
                var owner = global.GetType().DeclaringType;
                Field = owner.GetField("Type", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (Field is not { IsInitOnly: true } || Field.GetValue(null) != global)
                    throw new InvalidOperationException($"Missing readonly native type for {global.Name}.");
                _constructors = new (ConstructorInfo, Type[])[signatures.Length];
                for (int i = 0; i < signatures.Length; i++)
                {
                    var target = owner.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.ExactBinding,
                        null, signatures[i], null) ?? throw new MissingMethodException(owner.Name, ".ctor");
                    _constructors[i] = (target, signatures[i]);
                }
            }

            internal ConstructorInfo Resolve(FunctionCallExpression call, ExpressionFacts facts, out Type[] parameters)
            {
                parameters = null;
                if (call.HasSpread) return null;
                foreach (var (target, signature) in _constructors)
                {
                    if (signature.Length != call.Arguments.Count) continue;
                    int i = 0;
                    for (; i < signature.Length; i++)
                    {
                        var value = call.Arguments[i];
                        var expected = ClrTypeCatalog.GetFlowType(signature[i]);
                        if (expected == FlowValueType.Object || !facts.TryGetType(value, out var actual) ||
                            actual != expected || expected == FlowValueType.String && !facts.IsNonNull(value)) break;
                    }
                    if (i != signature.Length) continue;
                    parameters = signature;
                    return target;
                }
                return null;
            }
        }

        internal static void Register(ScriptObject global)
        {
            foreach (var binding in Bindings)
                global.Define(binding.Global.Name, binding.Global, writeable: false, enumerable: false);
        }

        internal static Binding Find(HostNativeObjectDescriptor owner)
        {
            if (owner == null) return null;
            foreach (var binding in Bindings)
                if (binding.Field.DeclaringType == owner.ClrType && binding.Global.Name == owner.TypeName) return binding;
            return null;
        }
    }
}
