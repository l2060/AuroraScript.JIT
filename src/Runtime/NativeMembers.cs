using AuroraScript.Hosting;
using AuroraScript.Runtime.Property;
using AuroraScript.Runtime.Types;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;

namespace AuroraScript.Runtime
{
    /// <summary>
    /// Dynamic view of one selected plain type. Adapters and enumeration order are
    /// resolved once, alongside the direct-call metadata. No instance wrapper.
    /// </summary>
    internal sealed class NativeMembers
    {
        private delegate ref object ExtensionSlot(object receiver);
        private delegate void Adapter(ScriptContext ctx, object receiver, Span<ScriptDatum> args, ref ScriptDatum result);

        private const BindingFlags Generated = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
        internal readonly Type ClrType;
        private readonly Dictionary<string, Member> _members = new(StringComparer.Ordinal);
        private List<ScriptDatum> _declaredKeys = new();
        private ExtensionSlot _slot;
        private ScriptDatum[] _keys;
        internal bool IsComplete => _keys != null;
        internal bool Extensible => _slot != null;
        internal bool Indexable { get; }
        internal bool Contains(string name) => _members.ContainsKey(name);

        internal static NativeMembers Resolve(ScriptDatum receiver, ScriptContext context) =>
            context?.Engine.GetNativeMembers(receiver.Reference) ??
            throw new AuroraRuntimeException("Reading a NativeType requires an engine context.");

        private readonly record struct Member(Adapter Read, Adapter Write, Adapter Call);

        internal NativeMembers(Type type)
        {
            ClrType = type;
            Indexable = typeof(IAuroraNativeIndexer).IsAssignableFrom(type);
            _slot = type.GetMethod("__GetExtensionSlot", Generated)?.CreateDelegate<ExtensionSlot>();
        }

        private Adapter Bind(string method) =>
            ClrType.GetMethod(method, Generated)?.CreateDelegate<Adapter>() ??
            throw new InvalidOperationException($"Missing generated adapter '{ClrType}.{method}'.");

        internal void AddField(AuroraGeneratedNativeFieldAttribute attribute, FieldInfo field)
        {
            var adapter = Bind("__AuroraField_" + field.Name);
            _members.Add(attribute.MemberName, new Member(adapter, attribute.IsReadOnly || field.IsInitOnly ? null : adapter, null));
            if (attribute.Enumerable) _declaredKeys.Add(ScriptDatum.FromString(attribute.MemberName));
        }

        internal void AddMethod(AuroraGeneratedNativeMethodAttribute attribute)
        {
            var name = attribute.MemberName;
            var adapter = Bind(attribute.AdapterName);
            var exists = _members.TryGetValue(name, out var member);
            _members[name] = attribute.IsGetter ? member with { Read = adapter } :
                attribute.IsSetter ? member with { Write = adapter } : member with { Call = adapter };
            if (!exists && attribute.Enumerable) _declaredKeys.Add(ScriptDatum.FromString(name));
        }

        internal void Inherit(NativeMembers parent)
        {
            foreach (var pair in parent._members)
                if (!_members.TryAdd(pair.Key, pair.Value))
                    throw new InvalidOperationException($"Native export '{ClrType}.{pair.Key}' hides '{parent.ClrType}.{pair.Key}'.");
            _declaredKeys.InsertRange(0, parent._keys);
            if (parent._slot != null)
            {
                if (_slot != null) throw new InvalidOperationException($"Duplicate IDynamicExtensible storage on '{ClrType}'.");
                _slot = parent._slot;
            }
        }

        internal void Complete()
        {
            if (Extensible != typeof(IDynamicExtensible).IsAssignableFrom(ClrType))
                throw new InvalidOperationException($"Invalid IDynamicExtensible storage on '{ClrType}'.");
            _keys = _declaredKeys.ToArray();
            _declaredKeys = null;
        }

        internal NativeDynamicFields Extensions(object receiver) =>
            _slot == null ? null : (NativeDynamicFields)_slot(receiver);

        internal void Clear(object receiver)
        {
            if (_slot == null) throw new AuroraRuntimeException($"NativeType '{ClrType.Name}' does not support dynamic properties.");
            _slot(receiver) = null;
        }

        internal ScriptDatum Get(object receiver, ScriptContext ctx, string name)
        {
            if (!_members.TryGetValue(name, out var member))
                return TypeCheckOps.CheckVisible(Extensions(receiver)?.Get(name) ?? default, ctx);
            if (member.Call != null) return BindMethod(receiver, member.Call);
            ScriptDatum result = default;
            member.Read?.Invoke(ctx, receiver, Span<ScriptDatum>.Empty, ref result);
            return TypeCheckOps.CheckVisible(result, ctx);
        }

        // A first-class method can outlive the engine in which it was obtained.
        private static ScriptDatum BindMethod(object receiver, Adapter method) =>
            ScriptDatum.FromBonding((ScriptContext ctx, ScriptObject _, Span<ScriptDatum> args, ref ScriptDatum result) =>
            {
                ctx.Engine.GetNativeMembers(receiver);
                method(ctx, receiver, args, ref result);
            });

        internal ScriptDatum Invoke(object receiver, ScriptContext ctx, string name, Span<ScriptDatum> args)
        {
            if (_members.TryGetValue(name, out var member) && member.Call != null)
            {
                ScriptDatum result = default;
                member.Call(ctx, receiver, args, ref result);
                return TypeCheckOps.CheckVisible(result, ctx);
            }
            return ScriptDatum.ToObject(Get(receiver, ctx, name)).Invoke(ctx, args);
        }

        internal void Set(object receiver, ScriptContext ctx, string name, ScriptDatum value)
        {
            if (_members.TryGetValue(name, out var member))
            {
                if (member.Write == null)
                    throw new AuroraRuntimeException($"Native member '{ClrType.Name}.{name}' is read-only.");
                ScriptDatum ignored = default;
                member.Write(ctx, receiver, MemoryMarshal.CreateSpan(ref value, 1), ref ignored);
                return;
            }
            SetExtension(receiver, name, value, readOnly: false);
        }

        // The caller has ruled out a declared member, including inherited names.
        internal void SetExtension(object receiver, string name, ScriptDatum value, bool readOnly)
        {
            if (_slot == null)
                throw new AuroraRuntimeException($"NativeType '{ClrType.Name}' cannot add property '{name}'.");
            ref var storage = ref _slot(receiver);
            if (storage == null)
                storage = new NativeDynamicFields(name, value, readOnly);
            else
                ((NativeDynamicFields)storage).Set(name, value, readOnly);
        }

        internal void Delete(object receiver, string name)
        {
            if (_members.ContainsKey(name))
                throw new AuroraRuntimeException($"Cannot delete native member '{ClrType.Name}.{name}'.");
            if (_slot == null) return;
            ref var storage = ref _slot(receiver);
            if (storage is NativeDynamicFields fields && fields.RemoveAndIsEmpty(name)) storage = null;
        }

        internal ScriptEnumerator GetEnumerator(object receiver)
        {
            var dynamicKeys = Extensions(receiver)?.Keys;
            if (dynamicKeys == null) return new ScriptEnumerator(_keys);
            if (_keys.Length == 0) return new ScriptEnumerator(dynamicKeys);
            return new ScriptEnumerator(_keys, dynamicKeys);
        }
    }
}
