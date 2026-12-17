using System;
using System.Threading;
using AuroraScript.Runtime.Types;

namespace AuroraScript.Runtime.Property
{
    internal enum PropertyFlags : ushort
    {
        None = 0,
        Writable = 1 << 0,
        Enumerable = 1 << 1,
        Configurable = 1 << 2,
        ModuleExport = 1 << 3,
        NativeFunction = 1 << 4,
        RuntimeConstant = 1 << 5,
        FoldedConstant = 1 << 6,
        ModuleEnum = 1 << 7,
        ImportAlias = 1 << 8,
        ModuleConstant = RuntimeConstant | FoldedConstant | ModuleEnum | ImportAlias,
        FullAccess = Writable | Enumerable | Configurable
    }

    internal readonly struct HiddenProperty
    {
        public readonly string Name;
        public readonly PropertyMeta Meta;
        public readonly ScriptDatum Key;

        public HiddenProperty(string name, PropertyMeta meta)
        {
            Name = name;
            Meta = meta;
            Key = ScriptDatum.FromString(name);
        }
    }

    internal sealed class HiddenClass
    {
        internal readonly ScriptTypeDescriptor DeclaredType;
        private readonly HiddenProperty[] _properties;
        // Monomorphic layouts have a single successor. Branching layouts use
        // a bounded table of immutable successors, published under a local lock.
        // Replacement never mutates a shape already used by a live object.
        private volatile HiddenClass _first;
        private volatile HiddenClass[] _branches;
        private readonly byte _depth;
        private const int MaxDepth = 48;
        internal const int MaxBranches = 64;
        private readonly PropertyFlags _transitionFlags;
        internal int TransitionCapacity => (_first == null ? 0 : 1) + (_branches?.Length ?? 0);

        internal readonly ushort _maxSlot;
        private readonly HiddenClass _parent;
        private readonly string _transitionName;
        private readonly bool _transitionAddedProperty;
        private readonly ScriptDatum[] _enumerableKeys;
        public int PropertyCount => _properties.Length;
        public int EnumerableCount => _enumerableKeys.Length;
        public ScriptDatum[] EnumerableKeys => _enumerableKeys;
        public ReadOnlySpan<HiddenProperty> Properties => _properties;

        public static readonly HiddenClass Root = new();

        private HiddenClass()
        {
            _properties = Array.Empty<HiddenProperty>();
            _maxSlot = 0;
            _parent = null!;
            _transitionName = null!;
            _transitionAddedProperty = false;
            _enumerableKeys = Array.Empty<ScriptDatum>();
        }

        internal HiddenClass(ScriptTypeDescriptor type, HiddenProperty[] fields)
            : this(fields, checked((ushort)fields.Length), null, null, false, type) { }

        private HiddenClass(HiddenProperty[] properties, ushort maxSlot, HiddenClass parent, string transitionName, bool transitionAddedProperty, ScriptTypeDescriptor type, PropertyFlags transitionFlags = default)
        {
            DeclaredType = type;
            _properties = properties;
            _maxSlot = maxSlot;
            _depth = parent == null ? (byte)0 : (byte)(parent._depth + 1);
            _parent = parent;
            _transitionName = transitionName;
            _transitionAddedProperty = transitionAddedProperty;
            _transitionFlags = transitionFlags;
            _enumerableKeys = CreateEnumerableKeys(properties);
        }

        public HiddenClass RemoveProperty(string name)
        {
            var index = IndexOf(name);
            if (index < 0) return this;

            if (_transitionAddedProperty && name == _transitionName && _parent != null) return _parent;

            var newProps = new HiddenProperty[_properties.Length - 1];
            if (index > 0) Array.Copy(_properties, 0, newProps, 0, index);
            var afterCount = _properties.Length - index - 1;
            if (afterCount > 0) Array.Copy(_properties, index + 1, newProps, index, afterCount);

            // A deletion breaks the transition chain. Do not cache arbitrary
            // deletion histories or retain the removed name through a parent.
            return new HiddenClass(newProps, _maxSlot, null, null, false, DeclaredType);
        }

        public bool TryGet(string name, out PropertyMeta meta)
        {
            var index = IndexOf(name);
            if (index >= 0)
            {
                meta = _properties[index].Meta;
                return true;
            }

            meta = default;
            return false;
        }

        // A caller may retain the position across calls, writes and shape
        // changes. Validate the name before using the current slot and flags.
        internal bool TryGet(string name, ref int position, out PropertyMeta meta)
        {
            if ((uint)position >= (uint)_properties.Length || _properties[position].Name != name)
                position = IndexOf(name);
            meta = position >= 0 ? _properties[position].Meta : default;
            return position >= 0;
        }

        public HiddenClass AddProperty(string name, bool writable, bool enumerable, bool configurable, out PropertyMeta meta)
        {
            var flags = (writable ? PropertyFlags.Writable : 0)
                | (enumerable ? PropertyFlags.Enumerable : 0)
                | (configurable ? PropertyFlags.Configurable : 0);
            return AddProperty(name, flags, out meta);
        }

        public HiddenClass AddProperty(string name, PropertyFlags flags, out PropertyMeta meta)
        {
            var index = IndexOf(name);
            if (index >= 0)
            {
                var oldMeta = _properties[index].Meta;
                if (oldMeta.Flags == flags)
                {
                    meta = oldMeta;
                    return this;
                }
            }

            var first = _first;
            if (first != null)
            {
                if (first._transitionFlags == flags && first._transitionName == name)
                {
                    meta = first._properties[index < 0 ? _properties.Length : index].Meta;
                    return first;
                }
                var branches = _branches;
                if (branches != null)
                {
                    var hit = Volatile.Read(ref branches[Bucket(name, flags, branches.Length)]);
                    if (hit != null && hit._transitionFlags == flags && hit._transitionName == name)
                    {
                        meta = hit._properties[index < 0 ? _properties.Length : index].Meta;
                        return hit;
                    }
                }
            }
            return CreateTransition(index, name, flags, out meta);
        }

        private static int Bucket(string name, PropertyFlags flags, int length) =>
            (name.GetHashCode() ^ (int)flags) & (length - 1);

        // Enumeration follows insertion order independently of storage.
        // Reuse holes left by non-tail deletes without remapping live slots.
        private ushort FindFreeSlot()
        {
            var words = (_maxSlot + 31) / 32;
            Span<uint> occupied = words <= 64 ? stackalloc uint[words] : new uint[words];
            occupied.Clear();
            foreach (var property in _properties)
            {
                int slot = property.Meta.Slot;
                occupied[slot >> 5] |= 1u << (slot & 31);
            }
            for (int i = 0; i < words; i++)
                if (occupied[i] != uint.MaxValue)
                    return (ushort)(i * 32 + System.Numerics.BitOperations.TrailingZeroCount(~occupied[i]));
            throw new InvalidOperationException("No free property slot.");
        }

        private HiddenClass CreateTransition(int index, string name, PropertyFlags flags, out PropertyMeta meta)
        {
            ushort slot;
            ushort nextMaxSlot;
            HiddenProperty[] newProps;

            if (index >= 0)
            {
                slot = _properties[index].Meta.Slot;
                nextMaxSlot = _maxSlot;
                meta = new PropertyMeta(slot, flags);
                newProps = (HiddenProperty[])_properties.Clone();
                newProps[index] = new HiddenProperty(name, meta);
            }
            else
            {
                slot = _properties.Length == _maxSlot ? _maxSlot : FindFreeSlot();
                nextMaxSlot = slot < _maxSlot ? _maxSlot : checked((ushort)(_maxSlot + 1));
                meta = new PropertyMeta(slot, flags);
                newProps = new HiddenProperty[_properties.Length + 1];
                if (_properties.Length > 0) Array.Copy(_properties, newProps, _properties.Length);
                newProps[^1] = new HiddenProperty(name, meta);
            }

            if (_depth >= MaxDepth)
                return new HiddenClass(newProps, nextMaxSlot, null, null, false, DeclaredType);

            var next = new HiddenClass(newProps, nextMaxSlot, this, name, index < 0, DeclaredType, flags);
            lock (this)
            {
                if (_first == null) return _first = next;
                if (_first._transitionFlags == flags && _first._transitionName == name) return _first;
                var table = _branches ??= new HiddenClass[4];
                var bucket = Bucket(name, flags, table.Length);
                var old = table[bucket];
                if (old != null && old._transitionFlags == flags && old._transitionName == name) return old;
                if (old != null && table.Length < MaxBranches)
                {
                    // Keep all existing successors when growing. On saturation
                    // the displaced layout lives only as long as its owners.
                    var size = table.Length;
                    do size *= 2;
                    while (size < MaxBranches && Bucket(old._transitionName, old._transitionFlags, size) == Bucket(name, flags, size));
                    var larger = new HiddenClass[size];
                    foreach (var child in table)
                        if (child != null) larger[Bucket(child._transitionName, child._transitionFlags, size)] = child;
                    table = larger;
                    bucket = Bucket(name, flags, size);
                    _branches = table;
                }
                Volatile.Write(ref table[bucket], next);
                return next;
            }
        }

        public static HiddenClass GetLiteralShape(string name0, string name1, string name2)
        {
            var shape = Root;
            shape = shape.AddProperty(name0, writable: true, enumerable: true, configurable: false, out _);
            shape = shape.AddProperty(name1, writable: true, enumerable: true, configurable: false, out _);
            shape = shape.AddProperty(name2, writable: true, enumerable: true, configurable: false, out _);
            return shape;
        }

        public static HiddenClass GetLiteralShape(params string[] names)
        {
            var shape = Root;
            foreach (var name in names)
            {
                shape = shape.AddProperty(name, writable: true, enumerable: true, configurable: false, out _);
            }
            return shape;
        }

        private int IndexOf(string name)
        {
            for (int i = _properties.Length - 1; i >= 0; i--)
            {
                if (StringComparer.Ordinal.Equals(_properties[i].Name, name)) return i;
            }
            return -1;
        }

        private static ScriptDatum[] CreateEnumerableKeys(HiddenProperty[] properties)
        {
            var count = 0;
            for (var i = 0; i < properties.Length; i++)
            {
                if (properties[i].Meta.Enumerable) count++;
            }
            if (count == 0) return Array.Empty<ScriptDatum>();

            var keys = new ScriptDatum[count];
            var index = 0;
            for (var i = 0; i < properties.Length; i++)
            {
                if (properties[i].Meta.Enumerable)
                {
                    keys[index++] = properties[i].Key;
                }
            }
            return keys;
        }
    }
}
