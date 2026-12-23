using System;
using System.Collections.Generic;

namespace AuroraScript.Runtime.Types.TypeConstruct
{
    /// <summary>
    /// Represents the native 'Object' constructor function in AuroraScript.
    /// Provides fundamental static methods like Object.keys(), Object.assign(), and equality checks.
    /// </summary>
    internal class ScriptObjectConstructor : ScriptType
    {
        /// <summary> The global singleton instance of the Object constructor. </summary>
        internal static ScriptObjectConstructor INSTANCE = new ScriptObjectConstructor();

        internal ScriptObjectConstructor() : base("Object")
        {
            // strict equal
            Define("equal$", ScriptDatum.FromBonding(STRICT_EQUAL), writeable: false, enumerable: false);
            // content equal  
            Define("equal", ScriptDatum.FromBonding(VALUE_EQUAL), writeable: false, enumerable: false);
            // deep content equal 
            Define("deepEqual", ScriptDatum.FromBonding(DEEP_EQUAL), writeable: false, enumerable: false);
            Define("assign", ScriptDatum.FromBonding(ASSIGN), writeable: false, enumerable: false);
            Define("keys", ScriptDatum.FromBonding(KEYS), writeable: false, enumerable: false);
            Define("clone", ScriptDatum.FromBonding(CLONE), writeable: false, enumerable: false);
            Define("deepClone", ScriptDatum.FromBonding(DEEP_CLONE), writeable: false, enumerable: false);
            Define("extends", ScriptDatum.FromBonding(EXTENDS), writeable: false, enumerable: false);
            Define("freeze", ScriptDatum.FromBonding(FREEZE), writeable: false, enumerable: false);
            Frozen();
        }

        public override void Construct(ScriptContext ctx, Span<ScriptDatum> args, ref ScriptDatum result)
        {
            RejectNativePrototype(args);
            if (args.TryGetObject(0, out var scriptObject))
            {
                ScriptDatum.WriteAsObject(ref result, new ScriptObject(scriptObject));
            }
            else
            {
                ScriptDatum.WriteAsObject(ref result, new ScriptObject());
            }
        }

        /// <summary> Native implementation for Object.keys(). Returns an array of enumerable property names. </summary>
        internal static void KEYS(ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)
        {
            if (!args.IsEmpty && args[0].Kind == ValueKind.NativeObject)
            {
                var keys = IterationOps.GetEnumerator(args[0], ctx);
                var array = ScriptArray.CreateWithCapacity(keys.Length);
                while (keys.NextValue(out var key)) array.Push(key);
                ScriptDatum.WriteAsArray(ref result, array);
            }
            else if (args.TryGetObject(0, out var scriptObject))
            {
                var keys = scriptObject.EnumerationKeys();
                var array = ScriptArray.CreateWithCapacity(keys.Count);
                for (var i = 0; i < keys.Count; i++)
                {
                    array.SetElement(i, ScriptDatum.FromString(keys[i]));
                }
                ScriptDatum.WriteAsArray(ref result, array);
            }
            else
            {
                ScriptDatum.WriteAsArray(ref result, new ScriptArray());
            }
        }

        /// <summary> Native implementation for strict equality (===) comparison. </summary>
        internal static void STRICT_EQUAL(ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)
        {
            ScriptDatum var1 = default;
            ScriptDatum var2 = default;
            // NOTE: The index -10 seems unusual, likely a typo or internal convention. 
            // Standardizing or noting it as is for strict equality logic.
            if (args.TryGetRef(0, ref var1) && args.TryGetRef(1, ref var2))
            {
                if (var1.Kind != var2.Kind)
                {
                    ScriptDatum.WriteAsBoolean(ref result, false);
                    return;
                }
                switch (var1.Kind)
                {
                    case ValueKind.Null:
                        ScriptDatum.WriteAsBoolean(ref result, true);
                        return;
                    case ValueKind.Boolean:
                        ScriptDatum.WriteAsBoolean(ref result, var1.Boolean == var2.Boolean);
                        return;
                    case ValueKind.Number or ValueKind.Int32:
                        ScriptDatum.WriteAsBoolean(ref result, var1.Number == var2.Number);
                        return;
                    case ValueKind.Int64:
                        ScriptDatum.WriteAsBoolean(ref result, var1.Int64 == var2.Int64);
                        return;
                    case ValueKind.UInt64:
                        ScriptDatum.WriteAsBoolean(ref result, var1.UInt64 == var2.UInt64);
                        return;
                    case ValueKind.String:
                        ScriptDatum.WriteAsBoolean(ref result, var1.StringText == var2.StringText);
                        return;
                    case ValueKind.Date:
                        ScriptDatum.WriteAsBoolean(ref result, ScriptDatum.TryGetDate(in var1, out var date1) && ScriptDatum.TryGetDate(in var2, out var date2) && date1.DateTime.Equals(date2.DateTime));
                        return;
                    case ValueKind.NativeObject:
                        ScriptDatum.WriteAsBoolean(ref result, ReferenceEquals(var1.Reference, var2.Reference));
                        return;
                    default:
                        ScriptDatum.WriteAsBoolean(ref result, ScriptDatum.TryGetAnyObject(in var1, out var obj1) && ScriptDatum.TryGetAnyObject(in var2, out var obj2) && ReferenceEquals(obj1, obj2));
                        return;
                }
            }
        }

        /// <summary> Native implementation for value equality (==) comparison. </summary>
        internal static void VALUE_EQUAL(ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)
        {
            ScriptDatum var1 = default;
            ScriptDatum var2 = default;
            if (args.TryGetRef(0, ref var1) && args.TryGetRef(1, ref var2))
            {
                ScriptDatum.WriteAsBoolean(ref result, ShallowEqualDatums(var1, var2));
                return;
            }

            ScriptDatum.WriteAsBoolean(ref result, false);
        }

        private static bool ShallowEqualDatums(ScriptDatum left, ScriptDatum right)
        {
            if (left.Kind != right.Kind)
            {
                return ValueOps.EqualBoolean(left, right);
            }

            switch (left.Kind)
            {
                case ValueKind.Null:
                    return true;
                case ValueKind.Boolean:
                    return left.Boolean == right.Boolean;
                case ValueKind.Number or ValueKind.Int32:
                    return left.Number == right.Number;
                case ValueKind.Int64:
                    return left.Int64 == right.Int64;
                case ValueKind.UInt64:
                    return left.UInt64 == right.UInt64;
                case ValueKind.String:
                    return left.StringText == right.StringText;
                default:
                    return left.Kind == ValueKind.NativeObject ? ReferenceEquals(left.Reference, right.Reference) :
                        ShallowEqualObjects(left.Object, right.Object);
            }
        }

        private static bool ShallowEqualObjects(ScriptObject left, ScriptObject right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left == null || right == null)
            {
                return false;
            }

            if (left.HasValueEquality)
            {
                return left.ValueEquals(right);
            }

            if (left.GetType() != right.GetType())
            {
                return false;
            }

            if (left is ScriptArray leftArray && right is ScriptArray rightArray && leftArray.Length != rightArray.Length)
            {
                return false;
            }

            if (left is ScriptPackedArray leftPacked &&
                right is ScriptPackedArray rightPacked &&
                leftPacked.Length != rightPacked.Length)
            {
                return false;
            }

            var leftKeys = left.EnumerationKeys();
            var rightKeys = right.EnumerationKeys();
            if (leftKeys.Count != rightKeys.Count)
            {
                return false;
            }

            leftKeys.Sort(StringComparer.Ordinal);
            rightKeys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < leftKeys.Count; i++)
            {
                if (!StringComparer.Ordinal.Equals(leftKeys[i], rightKeys[i]))
                {
                    return false;
                }

                if (!ValueOps.EqualBoolean(left.GetPropertyDatum(null, leftKeys[i]), right.GetPropertyDatum(null, rightKeys[i])))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary> Native implementation for deep equality comparison. </summary>
        internal static void DEEP_EQUAL(ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)
        {
            ScriptDatum var1 = default;
            ScriptDatum var2 = default;
            if (args.TryGetRef(0, ref var1) && args.TryGetRef(1, ref var2))
            {
                ScriptDatum.WriteAsBoolean(ref result, DeepEqualDatums(var1, var2, new HashSet<(ScriptObject, ScriptObject)>()));
                return;
            }

            ScriptDatum.WriteAsBoolean(ref result, false);
        }

        private static bool DeepEqualDatums(ScriptDatum left, ScriptDatum right, HashSet<(ScriptObject, ScriptObject)> seen)
        {
            if (left.Kind != right.Kind)
            {
                return ValueOps.EqualBoolean(left, right);
            }

            switch (left.Kind)
            {
                case ValueKind.Null:
                    return true;
                case ValueKind.Boolean:
                    return left.Boolean == right.Boolean;
                case ValueKind.Number or ValueKind.Int32:
                    return left.Number == right.Number;
                case ValueKind.Int64:
                    return left.Int64 == right.Int64;
                case ValueKind.UInt64:
                    return left.UInt64 == right.UInt64;
                case ValueKind.String:
                    return left.StringText == right.StringText;
                default:
                    return left.Kind == ValueKind.NativeObject ? ReferenceEquals(left.Reference, right.Reference) :
                        DeepEqualObjects(left.Object, right.Object, seen);
            }
        }

        private static bool DeepEqualObjects(ScriptObject left, ScriptObject right, HashSet<(ScriptObject, ScriptObject)> seen)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left == null || right == null)
            {
                return false;
            }

            if (left.HasValueEquality)
            {
                return left.ValueEquals(right);
            }

            if (left.GetType() != right.GetType())
            {
                return false;
            }

            if (!seen.Add((left, right)))
            {
                return true;
            }

            if (left is ScriptArray leftArray && right is ScriptArray rightArray)
            {
                if (leftArray.Length != rightArray.Length)
                {
                    return false;
                }

                for (int i = 0; i < leftArray.Length; i++)
                {
                    if (!DeepEqualDatums(leftArray.GetElement(i), rightArray.GetElement(i), seen))
                    {
                        return false;
                    }
                }
            }

            if (left is ScriptPackedArray leftPacked && right is ScriptPackedArray rightPacked &&
                !PackedArrayElementsEqual(leftPacked, rightPacked))
            {
                return false;
            }

            var leftKeys = left.EnumerationKeys();
            var rightKeys = right.EnumerationKeys();
            if (leftKeys.Count != rightKeys.Count)
            {
                return false;
            }

            leftKeys.Sort(StringComparer.Ordinal);
            rightKeys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < leftKeys.Count; i++)
            {
                if (!StringComparer.Ordinal.Equals(leftKeys[i], rightKeys[i]))
                {
                    return false;
                }

                if (!DeepEqualDatums(left.GetPropertyDatum(null, leftKeys[i]), right.GetPropertyDatum(null, rightKeys[i]), seen))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool PackedArrayElementsEqual(
            ScriptPackedArray left,
            ScriptPackedArray right)
        {
            return (left, right) switch
            {
                (ScriptInt32Array first, ScriptInt32Array second) =>
                    first._items.AsSpan().SequenceEqual(second._items),
                (ScriptInt8Array first, ScriptInt8Array second) =>
                    first._items.AsSpan().SequenceEqual(second._items),
                (ScriptFloat32Array first, ScriptFloat32Array second) =>
                    first._items.AsSpan().SequenceEqual(second._items),
                (ScriptFloat64Array first, ScriptFloat64Array second) =>
                    first._items.AsSpan().SequenceEqual(second._items),
                (ScriptBooleanArray first, ScriptBooleanArray second) =>
                    first._items.AsSpan().SequenceEqual(second._items),
                (ScriptUInt8Array first, ScriptUInt8Array second) =>
                    first._items.AsSpan().SequenceEqual(second._items),
                (ScriptInt16Array first, ScriptInt16Array second) =>
                    first._items.AsSpan().SequenceEqual(second._items),
                (ScriptUInt16Array first, ScriptUInt16Array second) =>
                    first._items.AsSpan().SequenceEqual(second._items),
                (ScriptUInt32Array first, ScriptUInt32Array second) =>
                    first._items.AsSpan().SequenceEqual(second._items),
                (ScriptInt64Array first, ScriptInt64Array second) =>
                    first._items.AsSpan().SequenceEqual(second._items),
                (ScriptUInt64Array first, ScriptUInt64Array second) =>
                    first._items.AsSpan().SequenceEqual(second._items),
                _ => false
            };
        }

        /// <summary> Native implementation for Object.assign(). Copies properties from source objects to a target object. </summary>
        internal static void ASSIGN(ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)
        {
            if (args.IsEmpty || !args[0].Kind.Include(ValueKind.Object))
            {
                ScriptDatum.MarkAsNull(ref result);
                return;
            }
            var target = args[0];
            for (var i = 1; i < args.Length && args[i].Kind.Include(ValueKind.Object); i++)
            {
                var source = args[i];
                if (target.Kind == ValueKind.NativeObject || source.Kind == ValueKind.NativeObject)
                    ObjectOps.CopyNativeProperties(target, source, ctx);
                else
                    source.Object.CopyProperties(target.Object, force: true, enumerableOnly: false, moduleExportsOnly: false, context: ctx);
            }
            result = target;
        }

        /// <summary> Object.freeze protects an object or ordinary array and rejects packed arrays. </summary>
        internal static void FREEZE(ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)
        {
            if (!args.IsEmpty && args[0].Kind == ValueKind.NativeObject)
                throw new AuroraRuntimeException("Object.freeze does not support plain NativeType instances.");
            if (args.TryGetObject(0, out var prototype))
            {
                prototype.Frozen();
            }
        }
        /// <summary> Native implementation for shallow cloning an object. </summary>
        internal static void CLONE(ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)
        {
            if (args.TryGetRef(0, ref result))
            {
                result = ScriptDatum.Clone(in result, false);
            }
        }

        /// <summary> Native implementation for deep cloning an object. </summary>
        internal static void DEEP_CLONE(ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)
        {
            if (args.TryGetRef(0, ref result))
            {
                result = ScriptDatum.Clone(in result, true);
            }
        }

        /// <summary> Native implementation for creating an object that extends another prototype. </summary>
        internal static void EXTENDS(ScriptContext ctx, ScriptObject thisObject, Span<ScriptDatum> args, ref ScriptDatum result)
        {
            RejectNativePrototype(args);
        }

        private static void RejectNativePrototype(Span<ScriptDatum> args)
        {
            if (!args.IsEmpty && args[0].Kind == ValueKind.NativeObject)
                throw new AuroraRuntimeException("A plain NativeType instance cannot be used as a prototype.");
        }
    }
}
