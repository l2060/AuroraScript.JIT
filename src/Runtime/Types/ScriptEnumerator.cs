using System;
using System.Collections.Generic;

namespace AuroraScript.Runtime.Types
{
    /// <summary>
    /// Represents an enumerator used for iterating over various collection types within AuroraScript.
    /// Supports iteration over <see cref="ScriptArray"/>, <see cref="ScriptDatum"/> arrays, and strings.
    /// </summary>
    /// <remarks>Each loop owns its position. Pass by reference when advancing a caller's enumerator.</remarks>
    public struct ScriptEnumerator
    {
        private enum IteratorKind
        {
            DatumArray,
            KeyArrays,
            ScriptArray,
            PackedArray,
            String
        }

        private readonly IteratorKind _kind;
        private readonly ScriptDatum[] _datumItems;
        private readonly ScriptDatum[] _extensionKeys;
        private readonly ScriptArray _array;
        private readonly ScriptPackedArray _packedArray;
        private readonly string _stringValue;
        private readonly int _length;
        private int _index;

        /// <summary> Initializes a new instance of the <see cref="ScriptEnumerator"/> from a <see cref="ScriptArray"/>. </summary>
        public ScriptEnumerator(ScriptArray array)
        {
            _kind = IteratorKind.ScriptArray;
            _array = array;
            _length = array.Length;
            _index = 0;
        }

        /// <summary>Initializes an enumerator over a fixed-length primitive array.</summary>
        public ScriptEnumerator(ScriptPackedArray array)
        {
            _kind = IteratorKind.PackedArray;
            _packedArray = array ?? throw new ArgumentNullException(nameof(array));
            _length = array.Length;
            _index = 0;
        }

        /// <summary> Initializes a new instance of the <see cref="ScriptEnumerator"/> from a raw <see cref="ScriptDatum"/> array. </summary>
        public ScriptEnumerator(ScriptDatum[] items)
        {
            _kind = IteratorKind.DatumArray;
            _datumItems = items ?? Array.Empty<ScriptDatum>();
            _length = _datumItems.Length;
            _index = 0;
        }

        /// <summary> Initializes a new instance of the <see cref="ScriptEnumerator"/> from a raw <see cref="ScriptDatum"/> list. </summary>
        public ScriptEnumerator(List<ScriptDatum> items)
        {
            _kind = IteratorKind.DatumArray;
            _datumItems = new ScriptDatum[items.Count];
            items.CopyTo(_datumItems, 0);
            _length = _datumItems.Length;
            _index = 0;
        }

        // Shapes expose immutable snapshots. Keep both ranges without copying keys on every loop.
        internal ScriptEnumerator(ScriptDatum[] nativeKeys, ScriptDatum[] extensionKeys)
        {
            _kind = IteratorKind.KeyArrays;
            _datumItems = nativeKeys;
            _extensionKeys = extensionKeys;
            _length = nativeKeys.Length + extensionKeys.Length;
        }

        internal readonly int Length => _length;

        private ScriptEnumerator(string value)
        {
            _kind = IteratorKind.String;
            _stringValue = value ?? string.Empty;
            _length = _stringValue.Length;
            _index = 0;
        }

        /// <summary> Creates a new string-based <see cref="ScriptEnumerator"/>. </summary>
        public static ScriptEnumerator FromString(string value)
        {
            return new ScriptEnumerator(value);
        }

        /// <summary> Returns the current element without advancing the enumerator. </summary>
        public readonly ScriptDatum Value()
        {
            return _kind switch
            {
                IteratorKind.ScriptArray => _array._items[_index],
                IteratorKind.PackedArray => _packedArray.GetElementDatumUnchecked(_index),
                IteratorKind.DatumArray => _datumItems[_index],
                IteratorKind.KeyArrays => _index < _datumItems.Length
                    ? _datumItems[_index] : _extensionKeys[_index - _datumItems.Length],
                IteratorKind.String => ScriptDatum.FromString(StringValue.TextFromChar(_stringValue[_index])),
                _ => throw new InvalidOperationException("Unknown iterator kind."),
            };
        }

        /// <summary> Advances the enumerator to the next element and returns it via an out parameter. </summary>
        /// <param name="data">The next datum in the collection.</param>
        /// <returns>True if an element was successfully retrieved; otherwise, false.</returns>
        public bool NextValue(out ScriptDatum data)
        {
            if (_index < _length)
            {
                data = Value();
                _index++;
                return true;
            }
            data = default;
            return false;
        }

        /// <summary> Checks if there are more elements to iterate over. </summary>
        public readonly bool HasValue()
        {
            return _index < _length;
        }

        /// <summary> Advances the enumerator index by one. </summary>
        public void Next()
        {
            _index++;
        }

        /// <summary> Resets the enumerator index to zero. </summary>
        public void Reset()
        {
            _index = 0;
        }
    }
}
