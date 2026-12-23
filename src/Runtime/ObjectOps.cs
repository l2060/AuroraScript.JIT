using AuroraScript.Runtime.Property;
using AuroraScript.Runtime.Types;
using System;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    /// <summary>
    /// Small dynamic boundary for generated property, element, and collection code.
    /// Primitive expressions stay in native CIL and enter here only for object semantics.
    /// </summary>
    internal static class ObjectOps
    {
        // Array indices truncate toward zero. A bitwise cast could turn 2^32
        // into element zero, so check the original precision before narrowing.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int NumberIndex(double value) =>
            value > -2147483649d && value < 2147483648d ? (int)value : InvalidIndex();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int SignedIndex(long value) => value == (int)value ? (int)value : InvalidIndex();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int UnsignedIndex(ulong value) => value <= int.MaxValue ? (int)value : InvalidIndex();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int InvalidIndex() => throw new AuroraRuntimeException("Array index is outside the Int32 range.");

        private static bool TryIndex(ScriptDatum value, out int index)
        {
            if (value.IsNumberStorage) index = NumberIndex(value.Number);
            else if (value.Kind == ValueKind.UInt64) index = UnsignedIndex(value.UInt64);
            else if (ScriptDatum.TryToInteger(in value, out var integer)) index = SignedIndex(integer);
            else
            {
                index = default;
                return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetProperty(ScriptDatum receiver, string name)
        {
            return GetProperty(receiver, null, name);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetProperty(ScriptDatum receiver, ScriptContext context, string name)
        {
            if (receiver.IsNativeObject)
                return NativeMembers.Resolve(receiver, context).Get(receiver.Reference, context, name);
            if (StringComparer.Ordinal.Equals(name, "length"))
            {
                if (receiver.Kind == ValueKind.String)
                {
                    return ScriptDatum.FromNumber(receiver.StringText?.Length ?? 0);
                }
                if (receiver.Kind == ValueKind.Array && receiver.Object is ScriptArray array)
                {
                    return ScriptDatum.FromNumber(array.Length);
                }
                if (receiver.Reference is ScriptPackedArray packedArray)
                {
                    return ScriptDatum.FromNumber(packedArray.Length);
                }
            }

            return TypeCheckOps.CheckVisible(ScriptDatum.ToObject(receiver).GetPropertyDatum(context, name), context);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetProperty(ScriptObject receiver, string name)
        {
            return GetProperty(receiver, null, name);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetProperty(ScriptObject receiver, ScriptContext context, string name)
        {
            return TypeCheckOps.CheckVisible((receiver ?? ScriptObject.Null).GetPropertyDatum(context, name), context);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum SetProperty(
            ScriptDatum receiver,
            ScriptContext context,
            string name,
            ScriptDatum value)
        {
            if (receiver.IsNativeObject)
            {
                NativeMembers.Resolve(receiver, context).Set(receiver.Reference, context, name, value);
                return value;
            }
            return SetProperty(ScriptDatum.ToObject(receiver), context, name, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum SetProperty(
            ScriptObject receiver,
            ScriptContext context,
            string name,
            ScriptDatum value)
        {
            receiver ??= ScriptObject.Null;
            receiver.SetPropertyDatum(context, name, value);
            // A declared field may have rounded or converted its input. Read the
            // checked slot directly so an assignment never invokes a getter.
            if (receiver.hiddenClass.DeclaredType is { } type &&
                receiver.hiddenClass.TryGet(name, out var meta) && type.HasContract(meta.Slot))
                return receiver.propertyValues[meta.Slot];
            return value;
        }

        // Compare and access the same key even when converting it invokes user code.
        // Numeric indices must retain their native indexer semantics.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum NormalizeFieldIndex(ScriptDatum index)
        {
            if (index.Kind is ValueKind.Int64 or ValueKind.UInt64 ||
                index.IsNumberStorage && double.IsFinite(index.Number))
            {
                return index;
            }
            var name = ScriptDatum.ToString(index);
            return index.Kind is ValueKind.String or ValueKind.Boolean ? index : ScriptDatum.FromString(name);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetElement(ScriptDatum receiver, ScriptDatum index) =>
            GetElementContext(receiver, index, null);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetElementContext(ScriptDatum receiver, ScriptDatum index, ScriptContext context)
        {
            if (receiver.IsNativeObject) return GetNativeElement(receiver, index, context);
            if (receiver.Reference is ScriptArray array)
            {
                return TypeCheckOps.CheckVisible(TryIndex(index, out var offset)
                    ? array[offset]
                    : array.GetPropertyDatum(context, ScriptDatum.ToString(index)), context);
            }
            if (receiver.Reference is IAuroraNativeIndexer indexed &&
                TryIndex(index, out var numericIndex))
            {
                return TypeCheckOps.CheckVisible(indexed[numericIndex], context);
            }

            if (receiver.Reference is ScriptPackedArray packedArray &&
                TryIndex(index, out numericIndex))
            {
                return packedArray.GetElementDatum(numericIndex);
            }

            var instance = ScriptDatum.ToObject(receiver);
            return TypeCheckOps.CheckVisible(instance.GetPropertyDatum(context, ScriptDatum.ToString(index)), context);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetElementNumber(ScriptDatum receiver, double index) =>
            GetElementNumber(receiver, index, null);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetElementNumber(ScriptDatum receiver, double index, in ScriptContext context)
        {
            if (receiver.Reference is ScriptArray array) return TypeCheckOps.CheckVisible(array[NumberIndex(index)], context);
            if (receiver.Reference is ScriptPackedArray packedArray)
            {
                return packedArray.GetElementDatum(NumberIndex(index));
            }
            if (receiver.IsNativeObject)
                return GetNativeElement(receiver, ScriptDatum.FromNumber(index), context);
            if (receiver.Reference is IAuroraNativeIndexer indexed)
            {
                return TypeCheckOps.CheckVisible(indexed[NumberIndex(index)], context);
            }
            return GetNumericProperty(receiver, index, context);
        }

        /// <summary>
        /// Reads an element with an index the compiler already proved to be a
        /// native <c>int</c>, so no double round trip is needed.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetElementIndex(ScriptDatum receiver, int index) =>
            GetElementIndex(receiver, index, null);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetElementIndex(ScriptDatum receiver, int index, in ScriptContext context)
        {
            if (receiver.Reference is ScriptArray array) return TypeCheckOps.CheckVisible(array[index], context);
            if (ScriptPackedArray.TryRead(receiver.Reference, index, out var element)) return element;
            if (receiver.IsNativeObject)
                return GetNativeElement(receiver, ScriptDatum.FromNumber(index), context);
            if (receiver.Reference is IAuroraNativeIndexer indexed)
            {
                return TypeCheckOps.CheckVisible(indexed[index], context);
            }
            return GetNumericProperty(receiver, index, context);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum SetElement(ScriptDatum receiver, ScriptDatum index, ScriptDatum value) =>
            SetElementContext(receiver, index, null, value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum SetElementContext(ScriptDatum receiver, ScriptDatum index, ScriptContext context, ScriptDatum value)
        {
            if (receiver.IsNativeObject) return SetNativeElement(receiver, index, context, value);
            if (receiver.Reference is ScriptArray array)
            {
                if (TryIndex(index, out var offset)) array.SetElement(offset, in value);
                else array.SetPropertyDatum(context, ScriptDatum.ToString(index), value);
                return value;
            }
            if (receiver.Reference is IAuroraNativeIndexer indexed && TryIndex(index, out var numericIndex))
            {
                ((ScriptObject)indexed).EnsureWritable();
                indexed[numericIndex] = value;
            }
            else if (receiver.Reference is ScriptPackedArray packedArray &&
                TryIndex(index, out numericIndex))
            {
                packedArray.SetElementDatum(numericIndex, value);
            }
            else
            {
                return SetProperty(ScriptDatum.ToObject(receiver), context, ScriptDatum.ToString(index), value);
            }
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum SetElementNumber(ScriptDatum receiver, double index, ScriptDatum value) =>
            SetElementNumber(receiver, index, null, value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum SetElementNumber(ScriptDatum receiver, double index, in ScriptContext context, ScriptDatum value)
        {
            // ScriptArray checks writability itself. Host indexers still need the boundary check.
            if (receiver.Reference is ScriptArray array)
            {
                array.SetElement(NumberIndex(index), in value);
                return value;
            }
            if (receiver.Reference is ScriptPackedArray packedArray)
            {
                packedArray.SetElementDatum(NumberIndex(index), value);
                return value;
            }
            if (receiver.IsNativeObject)
                return SetNativeElement(receiver, ScriptDatum.FromNumber(index), context, value);
            if (receiver.Reference is IAuroraNativeIndexer indexed)
            {
                ((ScriptObject)indexed).EnsureWritable();
                indexed[NumberIndex(index)] = value;
                return value;
            }
            return SetNumericProperty(receiver, index, context, value);
        }

        /// <summary>
        /// Writes an element with an index the compiler already proved to be a
        /// native <c>int</c>, so no double round trip is needed.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum SetElementIndex(ScriptDatum receiver, int index, ScriptDatum value) =>
            SetElementIndex(receiver, index, null, value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum SetElementIndex(ScriptDatum receiver, int index, in ScriptContext context, ScriptDatum value)
        {
            if (receiver.Reference is ScriptArray array)
            {
                array.SetElement(index, in value);
                return value;
            }
            if (receiver.Reference is ScriptPackedArray packedArray)
            {
                packedArray.SetElementDatum(index, value);
                return value;
            }
            if (receiver.IsNativeObject)
                return SetNativeElement(receiver, ScriptDatum.FromNumber(index), context, value);
            if (receiver.Reference is IAuroraNativeIndexer indexed)
            {
                ((ScriptObject)indexed).EnsureWritable();
                indexed[index] = value;
                return value;
            }
            return SetNumericProperty(receiver, index, context, value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ScriptDatum GetNativeElement(ScriptDatum receiver, ScriptDatum index, ScriptContext context)
        {
            var members = NativeMembers.Resolve(receiver, context);
            return members.Indexable && TryIndex(index, out var i)
                ? TypeCheckOps.CheckVisible(((IAuroraNativeIndexer)receiver.Reference)[i], context)
                : members.Get(receiver.Reference, context, ScriptDatum.ToString(index));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ScriptDatum SetNativeElement(ScriptDatum receiver, ScriptDatum index, ScriptContext context, ScriptDatum value)
        {
            var members = NativeMembers.Resolve(receiver, context);
            if (members.Indexable && TryIndex(index, out var i))
                ((IAuroraNativeIndexer)receiver.Reference)[i] = value;
            else members.Set(receiver.Reference, context, ScriptDatum.ToString(index), value);
            return value;
        }

        // Keep the context by reference until we actually dispatch a property.
        // Numeric property keys use Number formatting, including culture and negative zero.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ScriptDatum GetNumericProperty(ScriptDatum receiver, double index, in ScriptContext context)
        {
            return TypeCheckOps.CheckVisible(ScriptDatum.ToObject(receiver).GetPropertyDatum(context, index.ToString()), context);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ScriptDatum SetNumericProperty(ScriptDatum receiver, double index, in ScriptContext context, ScriptDatum value)
        {
            return SetProperty(ScriptDatum.ToObject(receiver), context, index.ToString(), value);
        }

        // Int32 and its exact Number value have the same General format; integer formatting avoids widening.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ScriptDatum GetNumericProperty(ScriptDatum receiver, int index, in ScriptContext context)
        {
            return TypeCheckOps.CheckVisible(ScriptDatum.ToObject(receiver).GetPropertyDatum(context, index.ToString()), context);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ScriptDatum SetNumericProperty(ScriptDatum receiver, int index, in ScriptContext context, ScriptDatum value)
        {
            return SetProperty(ScriptDatum.ToObject(receiver), context, index.ToString(), value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CompoundAddElement(
            ScriptDatum receiver,
            ScriptDatum index,
            ScriptDatum value)
        {
            var result = ValueOps.Add(GetElement(receiver, index), value);
            return SetElement(receiver, index, result);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CompoundAddElementNumber(
            ScriptDatum receiver,
            double index,
            ScriptDatum value)
        {
            var result = ValueOps.Add(GetElementNumber(receiver, index), value);
            return SetElementNumber(receiver, index, result);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum CompoundAddElementIndex(
            ScriptDatum receiver,
            int index,
            ScriptDatum value)
        {
            var result = ValueOps.Add(GetElementIndex(receiver, index), value);
            return SetElementIndex(receiver, index, result);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum ChangeElement(
            ScriptDatum receiver,
            ScriptDatum index,
            double delta,
            bool postfix)
        {
            var previous = GetElement(receiver, index);
            var current = ValueOps.ChangeByOne(previous, delta);
            current = SetElement(receiver, index, current);
            return postfix ? previous : current;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum ChangeElementNumber(
            ScriptDatum receiver,
            double index,
            double delta,
            bool postfix)
        {
            var previous = GetElementNumber(receiver, index);
            var current = ValueOps.ChangeByOne(previous, delta);
            current = SetElementNumber(receiver, index, current);
            return postfix ? previous : current;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum ChangeElementIndex(
            ScriptDatum receiver,
            int index,
            double delta,
            bool postfix)
        {
            var previous = GetElementIndex(receiver, index);
            var current = ValueOps.ChangeByOne(previous, delta);
            current = SetElementIndex(receiver, index, current);
            return postfix ? previous : current;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum ChangeProperty(
            ScriptDatum receiver,
            ScriptContext context,
            string name,
            double delta,
            bool postfix)
        {
            if (receiver.IsNativeObject)
            {
                var members = NativeMembers.Resolve(receiver, context);
                var previous = members.Get(receiver.Reference, context, name);
                var current = ValueOps.ChangeByOne(previous, delta);
                members.Set(receiver.Reference, context, name, current);
                return postfix ? previous : current;
            }
            return ChangeProperty(ScriptDatum.ToObject(receiver), context, name, delta, postfix);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum ChangeProperty(
            ScriptObject receiver,
            ScriptContext context,
            string name,
            double delta,
            bool postfix)
        {
            var previous = receiver.GetPropertyDatum(context, name);
            var current = ValueOps.ChangeByOne(previous, delta);
            current = SetProperty(receiver, context, name, current);
            return postfix ? previous : current;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptObject CreateObject3(
            string name0,
            ScriptDatum value0,
            string name1,
            ScriptDatum value1,
            string name2,
            ScriptDatum value2)
        {
            var shape = HiddenClass.GetLiteralShape(name0, name1, name2);
            var values = new ScriptDatum[Math.Max(shape._maxSlot, (ushort)4)];
            values[0] = value0;
            values[1] = value1;
            values[2] = value2;
            return new ScriptObject(shape, values);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SpreadInto(ScriptArray target, ScriptDatum source)
        {
            if (source.Kind == ValueKind.Array && source.Object is ScriptArray array)
            {
                target.AddRange(array.Values());
                return;
            }
            if (source.Reference is ScriptPackedArray packedArray)
            {
                for (var i = 0; i < packedArray.Length; i++)
                {
                    target.Push(packedArray.GetElementDatumUnchecked(i));
                }
                return;
            }
            target.Push(source);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void CopyProperties(ScriptObject target, ScriptDatum source) =>
            target.CopyPropertysFrom(ScriptDatum.ToObject(source), force: false);

        internal static void CopyProperties(ScriptObject target, ScriptDatum source, ScriptContext context)
        {
            if (source.Kind == ValueKind.NativeObject)
                CopyNativeProperties(ScriptDatum.FromObject(target), source, context);
            else
                CopyProperties(target, source);
        }

        // Object spread and assign share the same exported view and ordinary write rules.
        internal static void CopyNativeProperties(ScriptDatum target, ScriptDatum source, ScriptContext context)
        {
            var reader = source.Kind == ValueKind.NativeObject ? NativeMembers.Resolve(source, context) : null;
            var writer = target.Kind == ValueKind.NativeObject ? NativeMembers.Resolve(target, context) : null;
            var keys = reader == null ? source.Object.OwnEnumerableKeys() : reader.GetEnumerator(source.Reference);
            while (keys.NextValue(out var key))
            {
                if (key.Kind != ValueKind.String) continue;
                var name = key.StringText;
                var value = reader == null ? GetProperty(source.Object, context, name) :
                    reader.Get(source.Reference, context, name);
                if (writer == null) target.Object.SetPropertyDatum(context, name, value);
                else writer.Set(target.Reference, context, name, value);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Includes(ScriptDatum collection, ScriptDatum value, ScriptContext context)
        {
            if (collection.Kind != ValueKind.NativeObject) return Includes(collection, value);
            var keys = NativeMembers.Resolve(collection, context).GetEnumerator(collection.Reference);
            while (keys.NextValue(out var key))
                if (key.Equals(value)) return true;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Includes(ScriptDatum collection, ScriptDatum value)
        {
            if (collection.Kind == ValueKind.String)
            {
                var text = collection.StringText ?? string.Empty;
                if (value.Kind == ValueKind.String)
                {
                    var needle = value.StringText ?? string.Empty;
                    return needle.Length != 0 && text.IndexOf(needle, StringComparison.Ordinal) >= 0;
                }

                for (var i = 0; i < text.Length; i++)
                {
                    var current = ScriptDatum.FromString(StringValue.TextFromChar(text[i]));
                    if (current.Equals(value)) return true;
                }
                return false;
            }

            var instance = ScriptDatum.ToObject(collection);
            // Both array types have sealed enumerators. Preserve their length snapshot and Equals semantics.
            if (instance is ScriptArray array)
            {
                var length = array.Length;
                for (var i = 0; i < length; i++)
                    if (array._items[i].Equals(value)) return true;
                return false;
            }
            if (instance is ScriptPackedArray packed)
            {
                var length = packed.Length;
                for (var i = 0; i < length; i++)
                    if (packed.GetElementDatumUnchecked(i).Equals(value)) return true;
                return false;
            }
            var enumerator = instance.GetEnumerator();
            while (enumerator.NextValue(out var current))
            {
                if (current.Equals(value)) return true;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeleteProperty(ScriptContext context, ScriptDatum receiver, string name)
        {
            if (receiver.IsNativeObject)
            {
                NativeMembers.Resolve(receiver, context).Delete(receiver.Reference, name);
                return;
            }
            var instance = ScriptDatum.ToObject(receiver);
            if (instance is ScriptArray array && int.TryParse(name, out var index)) array.Remove(index);
            else if (instance is ScriptPackedArray && int.TryParse(name, out _))
                ScriptPackedArray.ThrowDeleteNotSupported();
            else instance.DeletePropertyValue(context, name);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void DeleteElement(ScriptContext context, ScriptDatum receiver, ScriptDatum index)
        {
            if (receiver.IsNativeObject)
            {
                var members = NativeMembers.Resolve(receiver, context);
                if (members.Indexable && TryIndex(index, out _))
                    throw new AuroraRuntimeException("Cannot delete a native index.");
                members.Delete(receiver.Reference, ScriptDatum.ToString(index));
                return;
            }
            var instance = ScriptDatum.ToObject(receiver);
            if (instance is ScriptArray array && TryIndex(index, out var numericIndex))
            {
                array.Remove(numericIndex);
            }
            else if (instance is ScriptPackedArray && TryIndex(index, out _))
            {
                ScriptPackedArray.ThrowDeleteNotSupported();
            }
            else
            {
                instance.DeletePropertyValue(context, ScriptDatum.ToString(index));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetDestructureElement(ScriptDatum source, int index, int trailingCount)
        {
            var instance = ScriptDatum.ToObject(source);
            if (instance is ScriptArray array)
            {
                return array.GetElement(trailingCount > 0 ? array.Length - trailingCount : index);
            }
            if (instance is ScriptPackedArray packedArray)
            {
                return packedArray.GetElementDatum(
                    trailingCount > 0 ? packedArray.Length - trailingCount : index);
            }
            throw new AuroraRuntimeException("Array destructuring requires an array.");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum SliceDestructureArray(ScriptDatum source, int start, int trailingCount)
        {
            var instance = ScriptDatum.ToObject(source);
            if (instance is ScriptArray array)
            {
                var result = default(ScriptDatum);
                array.SliceTo(start, array.Length - trailingCount, ref result);
                return result;
            }
            if (instance is ScriptPackedArray packedArray)
            {
                var end = packedArray.Length - trailingCount;
                var length = Math.Max(0, end - start);
                var result = ScriptArray.CreateWithCapacity(length);
                for (var i = start; i < end; i++)
                {
                    result.Push(packedArray.GetElementDatum(i));
                }
                return ScriptDatum.FromArray(result);
            }
            throw new AuroraRuntimeException("Array destructuring requires an array.");
        }
    }
}
