using System;

namespace AuroraScript.Runtime.Property
{
    // Own data properties, including readonly TDoc extensions. The shape owns names, slot numbers
    // and enumeration order, including holes left by non-tail deletions.
    internal sealed class NativeDynamicFields
    {
        private HiddenClass _shape;
        private ScriptDatum[] _values;

        internal NativeDynamicFields(string name, ScriptDatum value, bool readOnly)
        {
            _shape = HiddenClass.Root.AddProperty(name, readOnly ? PropertyFlags.Enumerable : PropertyFlags.FullAccess, out var meta);
            _values = new ScriptDatum[2];
            _values[meta.Slot] = value;
        }

        internal ScriptDatum[] Keys => _shape.EnumerableKeys;
        internal ReadOnlySpan<HiddenProperty> Properties => _shape.Properties;
        internal ScriptDatum GetAt(int slot) => _values[slot];

        internal ScriptDatum Get(string name) =>
            _shape.TryGet(name, out var meta) ? _values[meta.Slot] : default;

        internal void Set(string name, ScriptDatum value, bool readOnly)
        {
            var exists = _shape.TryGet(name, out var meta);
            if (exists && !meta.Writable) ThrowHelper.ThrowDisableWritable();
            if (!exists || readOnly)
            {
                var next = _shape.AddProperty(name, readOnly ? PropertyFlags.Enumerable : PropertyFlags.FullAccess, out meta);
                if (meta.Slot >= _values.Length) Array.Resize(ref _values, _values.Length * 2);
                _shape = next;
            }
            _values[meta.Slot].Store(value);
        }

        // The owner may immediately release the whole container when this returns true.
        internal bool RemoveAndIsEmpty(string name)
        {
            if (!_shape.TryGet(name, out var meta)) return false;
            if (!meta.Writable) ThrowHelper.ThrowDisableWritable();
            _values[meta.Slot] = default;
            if (_shape.PropertyCount == 1) return true;
            _shape = _shape.RemoveProperty(name);
            return false;
        }
    }
}
