using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    // State belongs to one boundary, including when a getter re-enters script.
    // Small graphs and shallow returns stay entirely in generated method locals.
    internal struct StructureTraversal
    {
        private const int InlineCapacity = 4;

        private readonly struct VisitKey(object owner, int type) : IEquatable<VisitKey>
        {
            private readonly object _owner = owner;
            private readonly int _type = type;

            public bool Equals(VisitKey other) => ReferenceEquals(_owner, other._owner) && _type == other._type;
            public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(_owner), _type);
        }

        [InlineArray(InlineCapacity)]
        private struct Visits { private VisitKey _first; }

        private Visits _visits;
        private int _count;
        private HashSet<VisitKey> _seen;

        public bool Visit(ScriptDatum value, int type)
        {
            var key = new VisitKey(value.Reference, type);
            if (_seen != null) return _seen.Add(key);
            for (var i = 0; i < _count; i++)
                if (_visits[i].Equals(key)) return false;
            if (_count < InlineCapacity)
            {
                _visits[_count++] = key;
                return true;
            }

            _seen = new(8);
            for (var i = 0; i < _count; i++) _seen.Add(_visits[i]);
            return _seen.Add(key);
        }

        [InlineArray(InlineCapacity)]
        private struct Frames { private (ScriptDatum Parent, int Label) _first; }

        private Frames _frames;
        private int _depth;
        private Stack<(ScriptDatum Parent, int Label)> _overflow;

        public void Push(ScriptDatum parent, int label)
        {
            if (_depth < InlineCapacity) _frames[_depth++] = (parent, label);
            else (_overflow ??= new()).Push((parent, label));
        }

        public int Resume(out ScriptDatum parent)
        {
            if (_overflow != null && _overflow.TryPop(out var frame))
            {
                parent = frame.Parent;
                return frame.Label;
            }
            if (_depth > 0)
            {
                var saved = _frames[--_depth];
                parent = saved.Parent;
                return saved.Label;
            }
            parent = default;
            return -1;
        }
    }
}
