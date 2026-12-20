using AuroraScript.Runtime.Types;
using System;
using System.Buffers;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    /// <summary>Allocation-free fixed-arity call boundaries used by generated CIL.</summary>
    internal static class CallOps
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Invoke0(ScriptDatum function, ScriptContext context) =>
            function.Reference is ClosureFunction closure ? closure.Invoke0(context) :
                ScriptDatum.ToObject(function).Invoke(context);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Invoke1(ScriptDatum function, ScriptContext context, ScriptDatum arg0) =>
            function.Reference is ClosureFunction closure ? closure.Invoke1(context, arg0) :
                ScriptDatum.ToObject(function).Invoke(context, arg0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Invoke2(ScriptDatum function, ScriptContext context, ScriptDatum arg0, ScriptDatum arg1) =>
            function.Reference is ClosureFunction closure ? closure.Invoke2(context, arg0, arg1) :
                ScriptDatum.ToObject(function).Invoke(context, arg0, arg1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Invoke3(ScriptDatum function, ScriptContext context, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2) =>
            function.Reference is ClosureFunction closure ? closure.Invoke3(context, arg0, arg1, arg2) :
                ScriptDatum.ToObject(function).Invoke(context, arg0, arg1, arg2);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Invoke4(ScriptDatum function, ScriptContext context, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3) =>
            function.Reference is ClosureFunction closure ? closure.Invoke4(context, arg0, arg1, arg2, arg3) :
                ScriptDatum.ToObject(function).Invoke(context, arg0, arg1, arg2, arg3);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Invoke5(ScriptDatum function, ScriptContext context, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4) =>
            function.Reference is ClosureFunction closure ? closure.Invoke5(context, arg0, arg1, arg2, arg3, arg4) :
                ScriptDatum.ToObject(function).Invoke(context, arg0, arg1, arg2, arg3, arg4);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Invoke6(ScriptDatum function, ScriptContext context, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5) =>
            function.Reference is ClosureFunction closure ? closure.Invoke6(context, arg0, arg1, arg2, arg3, arg4, arg5) :
                ScriptDatum.ToObject(function).Invoke(context, arg0, arg1, arg2, arg3, arg4, arg5);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Invoke7(ScriptDatum function, ScriptContext context, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5, ScriptDatum arg6) =>
            function.Reference is ClosureFunction closure ? closure.Invoke7(context, arg0, arg1, arg2, arg3, arg4, arg5, arg6) :
                ScriptDatum.ToObject(function).Invoke(context, arg0, arg1, arg2, arg3, arg4, arg5, arg6);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum InvokeProperty0(ScriptDatum receiver, ScriptContext context, string name)
        {
            if (receiver.IsNativeObject)
                return NativeMembers.Resolve(receiver, context).Invoke(receiver.Reference, context, name, Span<ScriptDatum>.Empty);
            var instance = ScriptDatum.ToObject(receiver);
            if (TryInvokeNative(instance, context, name, Span<ScriptDatum>.Empty, out var result)) return result;
            return instance.GetPropertyValue(context, name).Invoke(context);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum InvokeProperty1(ScriptDatum receiver, ScriptContext context, string name, ScriptDatum arg0)
        {
            DatumBuffer1 args = default;
            args[0] = arg0;
            if (receiver.IsNativeObject)
                return NativeMembers.Resolve(receiver, context).Invoke(receiver.Reference, context, name, args);
            var instance = ScriptDatum.ToObject(receiver);
            if (TryInvokeNative(instance, context, name, args, out var result)) return result;
            return instance.GetPropertyValue(context, name).Invoke(context, arg0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum InvokeProperty2(ScriptDatum receiver, ScriptContext context, string name, ScriptDatum arg0, ScriptDatum arg1)
        {
            DatumBuffer2 args = default;
            args[0] = arg0;
            args[1] = arg1;
            if (receiver.IsNativeObject)
                return NativeMembers.Resolve(receiver, context).Invoke(receiver.Reference, context, name, args);
            var instance = ScriptDatum.ToObject(receiver);
            if (TryInvokeNative(instance, context, name, args, out var result)) return result;
            return instance.GetPropertyValue(context, name).Invoke(context, arg0, arg1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum InvokeProperty3(ScriptDatum receiver, ScriptContext context, string name, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2)
        {
            DatumBuffer3 args = default;
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            if (receiver.IsNativeObject)
                return NativeMembers.Resolve(receiver, context).Invoke(receiver.Reference, context, name, args);
            var instance = ScriptDatum.ToObject(receiver);
            if (TryInvokeNative(instance, context, name, args, out var result)) return result;
            return instance.GetPropertyValue(context, name).Invoke(context, arg0, arg1, arg2);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum InvokeProperty4(ScriptDatum receiver, ScriptContext context, string name, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3)
        {
            DatumBuffer4 args = default;
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            args[3] = arg3;
            if (receiver.IsNativeObject)
                return NativeMembers.Resolve(receiver, context).Invoke(receiver.Reference, context, name, args);
            var instance = ScriptDatum.ToObject(receiver);
            if (TryInvokeNative(instance, context, name, args, out var result)) return result;
            return instance.GetPropertyValue(context, name).Invoke(context, arg0, arg1, arg2, arg3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum InvokeProperty5(ScriptDatum receiver, ScriptContext context, string name, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4)
        {
            DatumBuffer5 args = default;
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            args[3] = arg3;
            args[4] = arg4;
            if (receiver.IsNativeObject)
                return NativeMembers.Resolve(receiver, context).Invoke(receiver.Reference, context, name, args);
            var instance = ScriptDatum.ToObject(receiver);
            if (TryInvokeNative(instance, context, name, args, out var result)) return result;
            return instance.GetPropertyValue(context, name).Invoke(context, arg0, arg1, arg2, arg3, arg4);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum InvokeProperty6(ScriptDatum receiver, ScriptContext context, string name, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5)
        {
            DatumBuffer6 args = default;
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            args[3] = arg3;
            args[4] = arg4;
            args[5] = arg5;
            if (receiver.IsNativeObject)
                return NativeMembers.Resolve(receiver, context).Invoke(receiver.Reference, context, name, args);
            var instance = ScriptDatum.ToObject(receiver);
            if (TryInvokeNative(instance, context, name, args, out var result)) return result;
            return instance.GetPropertyValue(context, name).Invoke(context, arg0, arg1, arg2, arg3, arg4, arg5);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum InvokeProperty7(ScriptDatum receiver, ScriptContext context, string name, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5, ScriptDatum arg6)
        {
            DatumBuffer7 args = default;
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            args[3] = arg3;
            args[4] = arg4;
            args[5] = arg5;
            args[6] = arg6;
            if (receiver.IsNativeObject)
                return NativeMembers.Resolve(receiver, context).Invoke(receiver.Reference, context, name, args);
            var instance = ScriptDatum.ToObject(receiver);
            if (TryInvokeNative(instance, context, name, args, out var result)) return result;
            return instance.GetPropertyValue(context, name).Invoke(context, arg0, arg1, arg2, arg3, arg4, arg5, arg6);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryInvokeNative(
            ScriptObject receiver,
            ScriptContext context,
            string name,
            Span<ScriptDatum> arguments,
            out ScriptDatum result)
        {
            if (receiver is ScriptModule module && !module.CanRead(context, name))
            {
                result = ScriptDatum.Null;
                return true;
            }
            if (receiver.TryResolveProperty(name, out var property) &&
                property.Getter == null &&
                property.Value is BondingFunction { Target: null } native)
            {
                result = default;
                native.DatumMethod.Invoke(context, receiver, arguments, ref result);
                result = TypeCheckOps.CheckVisible(result, context);
                return true;
            }
            result = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum[] RentArguments(int capacity)
        {
            return ArrayPool<ScriptDatum>.Shared.Rent(Math.Max(1, capacity));
        }

        // Acquires the argument buffer owned by a call site.  Keeping the
        // ownership transition here lets the emitter express it as one
        // operation: the first entry (null/zero locals) and a re-entry after a
        // caught exception have identical semantics without branches or
        // placeholder stores in generated methods.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void PrepareArguments(ref ScriptDatum[] arguments, ref int count, int capacity)
        {
            if (arguments != null) ReturnArguments(arguments, count);
            arguments = RentArguments(capacity);
            count = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum[] AppendArgument(ScriptDatum[] arguments, ref int count, ScriptDatum value)
        {
            arguments = EnsureCapacity(arguments, count + 1, count);
            arguments[count++] = value;
            return arguments;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum[] AppendArgumentValueFirst(ScriptDatum value, ScriptDatum[] arguments, ref int count) =>
            AppendArgument(arguments, ref count, value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum[] AppendSpread(ScriptDatum[] arguments, ref int count, ScriptDatum value)
        {
            if (value.Kind == ValueKind.Array && value.Object is ScriptArray array)
            {
                var values = array.Values();
                var end = checked(count + values.Length);
                arguments = EnsureCapacity(arguments, end, count);
                values.CopyTo(arguments.AsSpan(count, values.Length));
                count = end;
                return arguments;
            }
            if (value.Reference is ScriptPackedArray packedArray)
            {
                arguments = EnsureCapacity(arguments, count + packedArray.Length, count);
                for (var i = 0; i < packedArray.Length; i++)
                {
                    arguments[count++] = packedArray.GetElementDatumUnchecked(i);
                }
                return arguments;
            }
            return AppendArgument(arguments, ref count, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum[] AppendSpreadValueFirst(ScriptDatum value, ScriptDatum[] arguments, ref int count) =>
            AppendSpread(arguments, ref count, value);

        public static ScriptObject ResolveElementCall(ScriptDatum receiver, ScriptContext context, ScriptDatum index)
        {
            // CLR null skips a hidden call; script null remains NullValue and still throws when called.
            if (receiver.Reference is ScriptModule module)
            {
                var name = ScriptDatum.ToString(index);
                return module.CanRead(context, name) ? module.GetPropertyValue(context, name) : null;
            }
            return ScriptDatum.ToObject(ObjectOps.GetElementContext(receiver, index, context));
        }

        public static ScriptDatum InvokeElementMany(ScriptObject target, ScriptContext context, ScriptDatum[] arguments, int count) =>
            target == null ? ScriptDatum.Null : target.Invoke(context, arguments.AsSpan(0, count));

        public static ScriptDatum InvokeClosureMany(ScriptDatum target, ScriptContext context, ScriptDatum[] arguments, int count) =>
            ((ClosureFunction)target.Reference).Invoke(context, arguments.AsSpan(0, count));

        public static ScriptDatum InvokeMany(ScriptDatum function, ScriptContext context, ScriptDatum[] arguments, int count)
        {
            return ScriptDatum.ToObject(function).Invoke(context, arguments.AsSpan(0, count));
        }

        public static ScriptDatum InvokePropertyMany(
            ScriptDatum receiver,
            ScriptContext context,
            string name,
            ScriptDatum[] arguments,
            int count)
        {
            var span = arguments.AsSpan(0, count);
            if (receiver.IsNativeObject)
                return NativeMembers.Resolve(receiver, context).Invoke(receiver.Reference, context, name, span);
            var instance = ScriptDatum.ToObject(receiver);
            if (TryInvokeNative(instance, context, name, span, out var result)) return result;
            return instance.GetPropertyValue(context, name).Invoke(context, span);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum New0(ScriptDatum constructor, ScriptContext context) =>
            Construct(ScriptDatum.ToObject(constructor), context, Span<ScriptDatum>.Empty);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum New1(ScriptDatum constructor, ScriptContext context, ScriptDatum arg0)
        {
            DatumBuffer1 args = default;
            args[0] = arg0;
            return Construct(ScriptDatum.ToObject(constructor), context, args);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum New2(ScriptDatum constructor, ScriptContext context, ScriptDatum arg0, ScriptDatum arg1)
        {
            DatumBuffer2 args = default;
            args[0] = arg0;
            args[1] = arg1;
            return Construct(ScriptDatum.ToObject(constructor), context, args);
        }

        public static ScriptDatum NewMany(ScriptDatum constructor, ScriptContext context, ScriptDatum[] arguments, int count)
        {
            return Construct(ScriptDatum.ToObject(constructor), context, arguments.AsSpan(0, count));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ScriptDatum Construct(ScriptObject constructor, ScriptContext context, Span<ScriptDatum> arguments)
        {
            if (constructor is ScriptType type)
            {
                var result = default(ScriptDatum);
                type.Construct(context, arguments, ref result);
                return result;
            }
            ThrowHelper.ThrowNotConstructor(constructor?.ToString() ?? "null");
            return default;
        }

        private static ScriptDatum[] EnsureCapacity(ScriptDatum[] arguments, int capacity, int copyCount)
        {
            if (arguments.Length >= capacity) return arguments;
            var replacement = ArrayPool<ScriptDatum>.Shared.Rent(capacity);
            Array.Copy(arguments, replacement, copyCount);
            ReturnArguments(arguments, copyCount);
            return replacement;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReturnArguments(ScriptDatum[] arguments, int count)
        {
            if (arguments == null) return;
            if (count > 0) Array.Clear(arguments, 0, count);
            ArrayPool<ScriptDatum>.Shared.Return(arguments, clearArray: false);
        }
    }
}
