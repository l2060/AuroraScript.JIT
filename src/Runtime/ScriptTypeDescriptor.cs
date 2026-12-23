using AuroraScript.Runtime.Property;
using AuroraScript.Runtime.Types;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    // One initial layout per declaration, never derived from the untyped root.
    // Added properties can change the hidden class but never the declared prefix.
    internal sealed class ScriptTypeDescriptor
    {
        private readonly record struct Field(string Name, string Contract, CheckedType Builtin,
            int Nested, ScriptFunctionDelegate1 Validate);

        private readonly Field[] _fields;
        private readonly string _identity;
        private readonly bool _anonymous;
        private ScriptTypeDescriptor[] _registry;
        private HiddenClass _initial;
        private Dictionary<ScriptTypeDescriptor, int[]> _mappings;

        // Persisted assemblies also target the two-argument constructor.
        public ScriptTypeDescriptor(string identity, int count) : this(identity, count, false) { }

        public ScriptTypeDescriptor(string identity, int count, bool anonymous)
        {
            _identity = identity;
            _anonymous = anonymous;
            _fields = new Field[count];
        }

        public void Define(int slot, string name, string contract, CheckedType builtin,
            int nested, ScriptFunctionDelegate1 validate)
        {
            _fields[slot] = new Field(name, contract, builtin, nested, validate);
        }

        public static void Install(ScriptGlobal global, ScriptTypeDescriptor[] types)
        {
            int named = types.Length;
            while (named != 0 && types[named - 1]._anonymous) named--;
            var previous = global.ScriptTypes;
            if (previous != null)
            {
                // Existing functions and instances retain their slot numbers on hot reload.
                if (named != 0 && previous.Length != named) throw LayoutChanged();
                for (int i = 0; i < named; i++)
                {
                    var before = previous[i];
                    var after = types[i];
                    if (before._identity != after._identity || before.Count != after.Count) throw LayoutChanged();
                    for (int j = 0; j < before.Count; j++)
                        if (before._fields[j].Name != after._fields[j].Name ||
                            before._fields[j].Contract != after._fields[j].Contract) throw LayoutChanged();
                }
            }
            else if (named != 0)
                global.ScriptTypes = named == types.Length ? types : types[..named];

            for (int index = previous == null ? 0 : named; index < types.Length; index++)
            {
                var type = types[index];
                type._registry = global.ScriptTypes;
                var fields = new HiddenProperty[type.Count];
                for (int i = 0; i < fields.Length; i++)
                    fields[i] = new HiddenProperty(type._fields[i].Name, new PropertyMeta((ushort)i,
                        PropertyFlags.Writable | PropertyFlags.Enumerable));
                type._initial = new HiddenClass(type, fields);
                if (type._anonymous)
                    (global.AnonymousTypes ??= new(StringComparer.Ordinal)).TryAdd(type._identity, type);
            }

            static AuroraRuntimeException LayoutChanged() =>
                new("Script type layout changed. Create a new domain to load the new declarations.");
        }

        public static ScriptTypeDescriptor GetAnonymous(ScriptGlobal global, string key) =>
            global.AnonymousTypes[key];

        internal int Count => _fields.Length;

        internal bool HasContract(int slot) => slot < Count && !string.IsNullOrEmpty(_fields[slot].Contract);

        internal CheckedType BuiltinAt(int slot) => slot < Count ? _fields[slot].Builtin : default;

        public static void MarkReadOnly(ScriptObject owner, string key)
        {
            owner.hiddenClass = owner.hiddenClass.AddProperty(key, PropertyFlags.Enumerable, out _);
        }

        public ScriptObject Create(ScriptDatum[] values) => new(_initial, values);

        public static ScriptDatum RequireData(ScriptDatum value) =>
            value.Reference is BondingAccessor
                ? throw new AuroraRuntimeException("Cannot use an accessor as a declared field.")
                : value;

        public static ScriptDatum CheckInitializer(ScriptObject owner, int slot, ScriptContext context,
            ScriptDatum value, string path)
        {
            try
            {
                var type = owner.hiddenClass.DeclaredType;
                return type.ValidateWrite(slot, context, RequireData(value));
            }
            catch (AuroraRuntimeException error)
            {
                throw new AuroraRuntimeException($"TDoc value at {path}: {error.Message}");
            }
        }

        internal ScriptDatum ValidateWrite(int slot, ScriptContext context, ScriptDatum value)
        {
            ref readonly var field = ref _fields[slot];
            if (field.Nested >= 0) return Check(value, _registry[field.Nested]);
            if (field.Validate == null) return TypeCheckOps.Check(value, field.Builtin);
            return field.Validate(context, value);
        }

        private static ScriptTypeDescriptor DeclaredType(ScriptDatum value) =>
            value.Kind == ValueKind.Object && value.Reference is ScriptObject owner ? owner.hiddenClass.DeclaredType : null;

        public static bool Matches(ScriptDatum value, ScriptTypeDescriptor expected) =>
            DeclaredType(value) is { } actual && (actual == expected || actual.Map(expected) != null);

        public static ScriptDatum Check(ScriptDatum value, ScriptTypeDescriptor expected)
        {
            if (value.Kind == ValueKind.Null || Matches(value, expected)) return value;
            var actual = DeclaredType(value);
            throw new AuroraRuntimeException($"Type check failed: expected {expected._identity}, actual {actual?._identity ?? ScriptDatum.GetTypeName(value)}.");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Read(ScriptDatum receiver, ScriptTypeDescriptor expected, int slot)
        {
            if (receiver.Reference is not ScriptObject owner)
                throw new AuroraRuntimeException("Cannot read a declared field on null.");
            var actual = owner.hiddenClass.DeclaredType;
            if (actual != expected) slot = ResolveSlot(actual, expected, slot);
            return owner.propertyValues[slot];
        }

        // Only emitted after the compiler has applied the declared field boundary.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum Write(ScriptDatum receiver, ScriptTypeDescriptor expected, int slot, ScriptDatum value)
        {
            if (receiver.Reference is not ScriptObject owner)
                throw new AuroraRuntimeException("Cannot write a declared field on null.");
            owner.EnsureWritable();
            var actual = owner.hiddenClass.DeclaredType;
            if (actual != expected) slot = ResolveSlot(actual, expected, slot);
            if (owner.hiddenClass != actual._initial &&
                owner.hiddenClass.TryGet(actual._fields[slot].Name, out var meta) && !meta.Writable)
                ThrowHelper.ThrowDisableWritable();
            owner.propertyValues[slot] = value;
            return value;
        }

        private static int ResolveSlot(ScriptTypeDescriptor actual, ScriptTypeDescriptor expected, int slot)
        {
            var mapping = actual?.Map(expected);
            if (mapping == null) throw new AuroraRuntimeException($"Type check failed: expected {expected._identity}.");
            return mapping[slot];
        }

        // Only declarations participate. A dynamic extension never contributes a slot.
        private int[] Map(ScriptTypeDescriptor target)
        {
            if (_anonymous || target._anonymous || _registry != target._registry || Count < target.Count) return null;
            if (_mappings != null && _mappings.TryGetValue(target, out var cached)) return cached;
            int[] slots = new int[target.Count];
            for (int i = 0; i < slots.Length; i++)
            {
                ref readonly var field = ref target._fields[i];
                if (!_initial.TryGet(field.Name, out var meta) || _fields[meta.Slot].Contract != field.Contract)
                {
                    slots = null;
                    break;
                }
                slots[i] = meta.Slot;
            }
            (_mappings ??= new())[target] = slots;
            return slots;
        }
    }
}
