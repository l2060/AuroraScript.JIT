using AuroraScript.Hosting;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AuroraScript.Runtime.Types
{
    /// <summary>
    /// Represents a dynamic array in AuroraScript.
    /// Manages an internal buffer of <see cref="ScriptDatum"/> and provides methods for manipulation.
    /// </summary>
    [NativeType("Array")]
    public sealed partial class ScriptArray : ScriptObject, IAuroraNativeIndexer
    {
        internal ScriptDatum[] _items;
        private int _count;

        /// <inheritdoc />
        protected internal override ScriptDatum TypeOfValue => TypeNames.Array;

        /// <summary>Reads or writes an element, supporting negative indices and sparse growth.</summary>
        public ScriptDatum this[int index]
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (uint)index < (uint)_count ? _items[index] : GetElementSlow(index);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetElement(index, in value);
        }

        /// <summary>
        /// Initializes a new <see cref="ScriptArray"/> by copying another array.
        /// </summary>
        /// <param name="array">The source array to copy from.</param>
        public ScriptArray(ScriptArray array) : base(NativePrototype)
        {
            var capacity = array._count;
            _items = new ScriptDatum[Math.Max(4, capacity)];
            _count = capacity;
            if (capacity > 0)
            {
                Array.Copy(array._items, _items, capacity);
            }
        }

        /// <summary>
        /// Initializes a new <see cref="ScriptArray"/> with the specified initial capacity.
        /// </summary>
        /// <param name="capacity">The initial capacity of the array.</param>
        [Export(DynamicAdapter = nameof(CREATE))]
        public ScriptArray(int capacity) : base(NativePrototype)
        {
            if (capacity <= 0)
            {
                _items = Array.Empty<ScriptDatum>();
                _count = 0;
            }
            else
            {
                _items = new ScriptDatum[Math.Max(4, capacity)];
                _count = capacity;
            }
        }

        /// <summary>
        /// Initializes a new <see cref="ScriptArray"/> from a list of script objects.
        /// </summary>
        /// <param name="list">The source list.</param>
        public ScriptArray(List<ScriptObject> list) : base(NativePrototype)
        {
            if (list == null || list.Count == 0)
            {
                _items = Array.Empty<ScriptDatum>();
                _count = 0;
            }
            else
            {
                _items = new ScriptDatum[Math.Max(4, list.Count)];
                _count = list.Count;
                for (int i = 0; i < _count; i++)
                {
                    ScriptDatum.WriteObject(ref _items[i], list[i]);
                }
            }
        }

        /// <summary>
        /// Initializes a new <see cref="ScriptArray"/> from a span of <see cref="ScriptDatum"/>.
        /// </summary>
        /// <param name="array">The source span.</param>
        public ScriptArray(ReadOnlySpan<ScriptDatum> array) : base(NativePrototype)
        {
            if (array.Length == 0)
            {
                _items = Array.Empty<ScriptDatum>();
                _count = 0;
            }
            else
            {
                _items = new ScriptDatum[Math.Max(4, array.Length)];
                _count = array.Length;
                array.CopyTo(_items);
            }
        }

        /// <summary>
        /// Initializes a new <see cref="ScriptArray"/> from an array of <see cref="ScriptDatum"/>.
        /// </summary>
        /// <param name="array">The source array.</param>
        public ScriptArray(ScriptDatum[] array) : base(NativePrototype)
        {
            if (array.Length == 0)
            {
                _items = Array.Empty<ScriptDatum>();
                _count = 0;
            }
            else
            {
                _items = new ScriptDatum[Math.Max(4, array.Length)];
                _count = array.Length;
                for (int i = 0; i < _count; i++)
                {
                    _items[i] = array[i];
                }
            }
        }

        /// <summary>
        /// Initializes a new <see cref="ScriptArray"/> from an array of <see cref="ScriptObject"/>.
        /// </summary>
        /// <param name="array">The source array.</param>
        public ScriptArray(ScriptObject[] array) : base(NativePrototype)
        {
            if (array == null || array.Length == 0)
            {
                _items = Array.Empty<ScriptDatum>();
                _count = 0;
            }
            else
            {
                _items = new ScriptDatum[Math.Max(4, array.Length)];
                _count = array.Length;
                for (int i = 0; i < _count; i++)
                {
                    ScriptDatum.WriteObject(ref _items[i], array[i]);
                }
            }
        }

        /// <summary>
        /// Initializes an empty <see cref="ScriptArray"/>.
        /// </summary>
        public ScriptArray() : base(NativePrototype)
        {
            this._items = Array.Empty<ScriptDatum>();
            this._count = 0;
        }

        internal static ScriptArray CreateWithCapacity(int capacity)
        {
            var array = new ScriptArray();
            if (capacity > 0)
            {
                array._items = new ScriptDatum[Math.Max(4, capacity)];
            }
            return array;
        }

        /// <summary>Creates reserved storage using a native capacity.</summary>
        [return: System.Diagnostics.CodeAnalysis.NotNull]
        [Export("withCapacity", DynamicAdapter = nameof(WITH_CAPACITY))]
        public static ScriptArray CreateEmptyWithCapacity(int capacity)
        {
            return CreateWithCapacity(capacity);
        }

        /// <summary>Clamps a signed reservation to the range accepted by array storage.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int NormalizeCapacity(long requested) =>
            requested <= 0 ? 0 : requested > int.MaxValue ? int.MaxValue : (int)requested;

        /// <summary>Creates reserved storage using script numeric truncation.</summary>
        [return: System.Diagnostics.CodeAnalysis.NotNull]
        [Export("withCapacity", DynamicAdapter = nameof(WITH_CAPACITY))]
        public static ScriptArray CreateEmptyWithCapacity(double value) => CreateEmptyWithCapacity(NormalizeCapacity(value));

        /// <summary>Applies Number truncation and validates the reservation.</summary>
        public static int NormalizeCapacity(double value)
        {
            if (double.IsPositiveInfinity(value)) throw new AuroraRuntimeException("Invalid array capacity.");
            return NormalizeCapacity((long)value);
        }

        /// <summary>Creates reserved storage using native 64-bit capacity.</summary>
        [return: System.Diagnostics.CodeAnalysis.NotNull]
        [Export("withCapacity", DynamicAdapter = nameof(WITH_CAPACITY))]
        public static ScriptArray CreateEmptyWithCapacity(long value) => CreateEmptyWithCapacity(NormalizeCapacity(value));

        /// <summary>Creates reserved array storage with the script's weak capacity conversions.</summary>
        [return: System.Diagnostics.CodeAnalysis.NotNull]
        [Export("withCapacity", DynamicAdapter = nameof(WITH_CAPACITY))]
        public static ScriptArray CreateEmptyWithCapacity(ScriptDatum value) => CreateEmptyWithCapacity(NormalizeCapacity(value));

        /// <summary>Applies weak integer conversion to an array reservation.</summary>
        public static int NormalizeCapacity(ScriptDatum value)
        {
            // Floating-point casts outside Int64 differ between supported CLR versions.
            if (value.Kind == ValueKind.Number && double.IsPositiveInfinity(value.Number))
                throw new AuroraRuntimeException("Invalid array capacity.");
            return ScriptDatum.TryToInteger(in value, out var requested) ? NormalizeCapacity(requested) : 0;
        }

        /// <summary> Gets the element at the specified index. </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ScriptDatum GetElement(int index) => (uint)index < (uint)_count ? _items[index] : default;

        /// <summary> Gets the element at the specified index and writes it to the provided datum. </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void GetElement(int index, ref ScriptDatum scriptDatum) => scriptDatum = this[index];

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ScriptDatum GetElementSlow(int index) => index < 0 ? GetElement(index + _count) : default;

        /// <summary>
        /// Slices the array from start to end and writes the resulting <see cref="ScriptArray"/> to the provided datum.
        /// Supports negative indices.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SliceTo(int start, int end, ref ScriptDatum scriptDatum)
        {
            int count = _count;
            // Support negative indexing
            if (start < 0) start += count;
            if (end < 0) end += count;

            // Clamp boundaries
            if (start < 0) start = 0;
            if (end > count) end = count;
            if (end == 0) end = count;

            int len = end - start;
            if (len <= 0)
            {
                ScriptDatum.MarkAsNull(ref scriptDatum);
                return;
            }

            var result = CreateWithCapacity(len);
            var dst = result._items;
            var src = _items;
            // High speed copy
            Array.Copy(src, start, dst, 0, len);
            result._count = len;
            scriptDatum = ScriptDatum.FromArray(result);
        }

        /// <summary>
        /// Slices the array from start to the end of the array.
        /// </summary>
        public void SliceTo(int start, ref ScriptDatum scriptDatum)
        {
            SliceTo(start, _count, ref scriptDatum);
        }

        /// <summary> Sets the element at the specified index. Expands the buffer if necessary. </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetElement(int index, in ScriptDatum datum)
        {
            EnsureWritable();
            if ((uint)index < (uint)_count)
            {
                _items[index].Store(in datum);
                return;
            }
            SetElementSlow(index, datum);
        }

        // A by-ref slow call forces a stack home for the datum even on in-range writes.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void SetElementSlow(int index, ScriptDatum datum)
        {
            if (index < 0) index += _count;
            if (index < 0) return;
            if (index >= Array.MaxLength) throw new AuroraRuntimeException("Invalid array length.");
            if (index >= _items.Length) EnsureCapacity(index + 1);
            if (index >= _count)
            {
                _count = index + 1;
            }
            _items[index] = datum;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetElementValue(int index, ScriptDatum datum)
        {
            SetElement(index, in datum);
        }

        // Compiler-only: a fresh, unexposed literal has its final length allocated,
        // and the emitter guarantees 0 <= index < Length. Never use for general writes.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void InitializeElementUnchecked(int index, ScriptDatum datum)
        {
            System.Diagnostics.Debug.Assert((uint)index < (uint)_count && _count <= _items.Length);
            Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_items), index) = datum;
        }

        /// <summary> Determines whether the array contains a specific element. </summary>
        /// <param name="element">The element to locate in the array.</param>
        /// <returns>True if the element is found; otherwise, false.</returns>
        public Boolean Has(in ScriptDatum element)
        {
            for (int i = 0; i < _count; i++)
            {
                if (element.Equals(_items[i])) return true;
            }
            return false;
        }

        /// <summary> Searches for the specified element and returns the index of the first occurrence within the array. </summary>
        /// <param name="searchElement">The element to locate.</param>
        /// <param name="fromIndex">The optional starting index for the search.</param>
        /// <returns>The zero-based index of the first occurrence of the element if found; otherwise, -1.</returns>
        public int IndexOf(in ScriptDatum searchElement, int? fromIndex)
        {
            var from = 0;
            if (fromIndex.HasValue) from = fromIndex.Value;
            for (int i = from; i < _count; i++)
            {
                if (searchElement.Equals(_items[i])) return i;
            }
            return -1;
        }

        /// <summary> Searches for the specified element and returns the index of the last occurrence within the array. </summary>
        /// <param name="searchElement">The element to locate.</param>
        /// <param name="fromIndex">The optional starting index for the search (searches backwards from this index).</param>
        /// <returns>The zero-based index of the last occurrence of the element if found; otherwise, -1.</returns>
        public int LastIndexOf(in ScriptDatum searchElement, int? fromIndex)
        {
            int start = fromIndex ?? (_count - 1);
            if ((uint)start >= (uint)_count) start = _count - 1;
            for (int i = start; i >= 0; i--)
            {
                ref var item = ref _items[i];
                if (item.Equals(searchElement)) return i;
            }
            return -1;
        }

        /// <summary> Appends a datum to the end of the array. </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Push(ScriptDatum datum)
        {
            EnsureWritable();
            var index = _count;
            if ((uint)index < (uint)_items.Length)
            {
                _items[index] = datum;
                _count = index + 1;
                return;
            }
            PushSlow(datum);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void PushSlow(ScriptDatum datum)
        {
            EnsureCapacity(_count + 1);
            _items[_count++] = datum;
        }

        internal int AddRange(ReadOnlySpan<ScriptDatum> items)
        {
            if (items.Length == 0)
            {
                return _count;
            }

            EnsureWritable();
            var count = checked(_count + items.Length);
            EnsureCapacity(count);
            items.CopyTo(_items.AsSpan(_count));
            _count = count;
            return _count;
        }

        /// <summary> Removes the reference at the specified index by setting it to default. </summary>
        public void Remove(int index)
        {
            if (index < 0 || index >= _count) return;
            EnsureWritable();
            _items[index] = default;
        }

        /// <summary>Returns a read-only view of the active elements.</summary>
        public ReadOnlySpan<ScriptDatum> Values()
        {
            return _items.AsSpan(0, _count);
        }

        /// <summary> Convers the active elements of the array into a new <see cref="ScriptDatum"/> array. </summary>
        public ScriptDatum[] ToDatumArray()
        {
            if (_count == 0) return Array.Empty<ScriptDatum>();
            var result = new ScriptDatum[_count];
            Array.Copy(_items, result, _count);
            return result;
        }

        /// <summary> Returns a JSON-like string representation of the array. </summary>
        public override string ToString()
        {
            if (_count == 0) return "[]";
            var builder = new System.Text.StringBuilder();
            builder.Append('[');
            for (int i = 0; i < _count; i++)
            {
                if (i > 0)
                {
                    builder.Append(", ");
                }
                builder.Append(ScriptDatum.ToString(_items[i]));
            }
            builder.Append(']');
            return builder.ToString();
        }

        /// <summary> Returns an enumerator capable of iterating over the array. </summary>
        public sealed override ScriptEnumerator GetEnumerator()
        {
            return new ScriptEnumerator(this);
        }

        /// <summary> Gets the number of elements in the array. </summary>
        public int Length
        {
            [Export("length", IsGetter = true)]
            get
            {
                return _count;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetLength(int length)
        {
            EnsureWritable();
            if ((uint)length > Array.MaxLength)
            {
                throw new AuroraRuntimeException("Invalid array length.");
            }
            if (length < _count)
            {
                Array.Clear(_items, length, _count - length);
            }
            else if (length > _count)
            {
                EnsureCapacity(length);
                Array.Clear(_items, _count, length - _count);
            }
            _count = length;
        }

        /// <summary> Removes the last element and writes it to the provided datum. </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void PopTo(ref ScriptDatum datum)
        {
            EnsureWritable();
            if (_count > 0)
            {
                ref var last = ref _items[--_count];
                datum = last;
                ScriptDatum.MarkAsNull(ref last);
            }
        }

        internal ScriptArray MapInternal(ScriptContext ctx, ClosureFunction callback)
        {
            var count = _count;
            var newArray = CreateWithCapacity(count);
            var srcItems = _items;
            var destItems = newArray._items;
            for (int i = 0; i < count; i++)
            {
                destItems[i] = callback.Invoke(ctx, srcItems[i], i);
            }
            newArray._count = count;
            return newArray;
        }

        internal ScriptDatum FindInternal(ScriptContext ctx, ClosureFunction callback)
        {
            var count = _count;
            var items = _items;
            for (int i = 0; i < count; i++)
            {
                var result = callback.Invoke(ctx, items[i], i);
                if (ScriptDatum.IsTrue(result)) return items[i];
            }
            return ScriptDatum.Null;
        }

        internal int FindIndexInternal(ScriptContext ctx, ClosureFunction callback)
        {
            var count = _count;
            var items = _items;
            for (int i = 0; i < count; i++)
            {
                var result = callback.Invoke(ctx, items[i], i);
                if (ScriptDatum.IsTrue(result)) return i;
            }
            return -1;
        }

        internal ScriptDatum FindLastInternal(ScriptContext ctx, ClosureFunction callback)
        {
            var count = _count;
            var items = _items;
            for (int i = count - 1; i >= 0; i--)
            {
                var item = items[i];
                var result = callback.Invoke(ctx, item, i);
                if (ScriptDatum.IsTrue(result)) return item;
            }
            return ScriptDatum.Null;
        }

        internal int FindLastIndexInternal(ScriptContext ctx, ClosureFunction callback)
        {
            var count = _count;
            var items = _items;
            for (int i = count - 1; i >= 0; i--)
            {
                var result = callback.Invoke(ctx, items[i], i);
                if (ScriptDatum.IsTrue(result)) return i;
            }
            return -1;
        }

        internal ScriptArray FilterInternal(ScriptContext ctx, ClosureFunction callback)
        {
            var newArray = new ScriptArray();
            // The callback can grow the array. Read the selected value from the current storage.
            for (int i = 0; i < _count; i++)
            {
                var ok = callback.Invoke(ctx, _items[i], i);
                if (ScriptDatum.IsTrue(ok)) newArray.Push(_items[i]);
            }
            return newArray;
        }

        internal Boolean SomeInternal(ScriptContext ctx, ClosureFunction callback)
        {
            var count = _count;
            var items = _items;
            for (int i = 0; i < count; i++)
            {
                var ok = callback.Invoke(ctx, items[i], i);
                if (ScriptDatum.IsTrue(ok)) return true;
            }
            return false;
        }

        internal Boolean EveryInternal(ScriptContext ctx, ClosureFunction callback)
        {
            var count = _count;
            var items = _items;
            for (int i = 0; i < count; i++)
            {
                var ok = callback.Invoke(ctx, items[i], i);
                if (!ScriptDatum.IsTrue(ok)) return false;
            }
            return true;
        }

        internal ScriptArray FlatInternal(int maxDeep)
        {
            var newArray = new ScriptArray();
            void DoFlatten(ScriptArray source, int depth)
            {
                for (int i = 0; i < source._count; i++)
                {
                    var item = source._items[i];
                    if (depth > 0 && item.Kind == ValueKind.Array)
                    {
                        DoFlatten(item.Object as ScriptArray, depth - 1);
                    }
                    else
                    {
                        newArray.Push(item);
                    }
                }
            }
            DoFlatten(this, maxDeep);
            return newArray;
        }

        internal ScriptDatum ReduceInternal(ScriptContext ctx, ClosureFunction callback)
        {
            var count = _count;
            var items = _items;
            if (count == 0) return ScriptDatum.Null;
            ScriptDatum accumulator = items[0];
            for (int i = 1; i < count; i++)
            {
                accumulator = callback.Invoke(ctx, accumulator, items[i], i);
            }
            return accumulator;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnsureCapacity(int min)
        {
            if (_items.Length >= min) return;
            var newCapacity = _items.Length == 0 ? 4 : _items.Length * 2;
            if (newCapacity < min) newCapacity = min;
            var newArray = new ScriptDatum[newCapacity];
            if (_count > 0)
            {
                Array.Copy(_items, newArray, _count);
            }
            _items = newArray;
        }
    }
}
