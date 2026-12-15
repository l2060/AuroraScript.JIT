using System;
using System.ComponentModel;
using System.Threading;
using System.Runtime.CompilerServices;
using AuroraScript.Runtime.Types;

namespace AuroraScript.Runtime
{
    /// <summary>Small helpers used by compiled entry adapters.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class CallFrameOps
    {
        /// <summary>Temporarily switches the active module without allocating a child context.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int EnterModule(ScriptContext context, ScriptModule module)
        {
            return context.EnterModule(module);
        }

        /// <summary>Temporarily enters a closure while a native callable target runs.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int EnterClosure(
            ScriptContext context,
            ClosureFunction closure)
        {
            return context.EnterClosure(closure);
        }

        /// <summary>Returns the cached strongly typed target of a closure.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Delegate GetNativeTarget(ScriptDatum value, out ClosureFunction closure)
        {
            closure = value.Reference as ClosureFunction;
            return closure?.NativeTarget;
        }

        /// <summary>Restores the context state that preceded a lightweight call frame.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Leave(ScriptContext context, int restoreDepth)
        {
            context.LeaveFrame(restoreDepth);
        }

        /// <summary>Captures the failing script frame before restoring its caller.</summary>
        public static void Abort(ScriptContext context, int restoreDepth)
        {
            context.CaptureExceptionStack();
            context.LeaveFrame(restoreDepth);
        }

        /// <summary>Materializes the checked callable once per domain, contract and target.</summary>
        public static ScriptDatum BindCallable(ScriptDatum value, ScriptContext context, ScriptFunctionDelegate entry, int count, string types)
        {
            TypeCheckOps.CheckCallableSignature(value, count, types);
            if (value.Kind == ValueKind.Null) return value;
            if (context == null)
                throw new AuroraRuntimeException("Assigning a checked callback requires a script context.");
            var contracts = LazyInitializer.EnsureInitialized(ref context.Domain.CallableContracts);
            return contracts.GetValue(entry, static method => new CallableViews(method)).Bind(value, context, count, types);
        }

        internal sealed class CallableViews(ScriptFunctionDelegate entry)
        {
            private readonly ConditionalWeakTable<ScriptObject, ClosureFunction> _targets = new();

            public ScriptDatum Bind(ScriptDatum value, ScriptContext context, int count, string types)
            {
                var target = (ScriptObject)value.Reference;
                if (!_targets.TryGetValue(target, out var view)) view = CreateView(target, value, context, count, types);
                return ScriptDatum.FromFunction(view);
            }

            private ClosureFunction CreateView(ScriptObject target, ScriptDatum value, ScriptContext context, int count, string types)
            {
                return _targets.GetValue(target, _ =>
                {
                    var view = new ClosureFunction(context.Domain, context.Module, entry, [new Upvalue { Value = value }], entry.Method.Name)
                    {
                        ChecksArgumentCount = true
                    };
                    view.SetSignature(count, types);
                    _targets.Add(view, view);
                    return view;
                });
            }
        }

        /// <summary>Gets an argument or the script null value when it is absent.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetArgument(ReadOnlySpan<ScriptDatum> arguments, int index)
        {
            return (uint)index < (uint)arguments.Length ? arguments[index] : default;
        }

        /// <summary>Copies the remaining arguments into the script's mutable rest array.</summary>
        public static ScriptDatum CollectRest(ReadOnlySpan<ScriptDatum> arguments, int index)
        {
            return ScriptDatum.FromArray(new ScriptArray(arguments[Math.Min(index, arguments.Length)..]));
        }

        /// <summary>Gets an argument or a supplied default value when it is absent.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetArgumentOrDefault(
            ReadOnlySpan<ScriptDatum> arguments,
            int index,
            ScriptDatum defaultValue)
        {
            return (uint)index < (uint)arguments.Length ? arguments[index] : defaultValue;
        }
    }
}
