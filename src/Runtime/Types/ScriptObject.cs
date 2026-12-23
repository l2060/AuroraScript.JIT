using AuroraScript.Runtime.Debugging;
using AuroraScript.Runtime.Interop;
using AuroraScript.Runtime.Property;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime.Types
{
    /// <summary>
    /// Specifies flags for controlling object behavior, such as immutability and freezing.
    /// </summary>
    [Flags]
    public enum ObjectFlags
    {
        /// <summary> No flags set. </summary>
        None = 0,
        /// <summary> The object is frozen and no further modifications are allowed. </summary>
        Frozen = 1,
        /// <summary> The object is immutable (typically used for built-in constants). </summary>
        Immutable = 2,
        /// <summary> The object participates in custom value equality for == and Object.equal. </summary>
        ValueEquality = 4,
    }

    /// <summary>
    /// Represents the base object type in the AuroraScript runtime.
    /// Supports prototype-based inheritance and dynamic property management.
    /// </summary>
    [DebuggerTypeProxy(typeof(ScriptObjectDebugView))]
    [DebuggerDisplay("{DebuggerDisplayValue,nq}", Type = "{DebuggerDisplayType,nq}")]
    public partial class ScriptObject
    {
        private ScriptObject prototype;
        /// <summary> Prototype object. </summary>
        public ScriptObject Prototype => prototype;

        internal ScriptDatum[] propertyValues = Array.Empty<ScriptDatum>();
        private PropertyAccessor[] propertyAccessors;

        internal HiddenClass hiddenClass = HiddenClass.Root;

        /// <summary>Returns whether a dynamic definition would shadow a protected member.</summary>
        protected internal virtual bool IsNativeMember(string key) => false;

        /// <summary>Shared immutable keys for the generated enumerable instance members.</summary>
        protected internal virtual ScriptDatum[] NativeEnumerableKeys => Array.Empty<ScriptDatum>();

        /// <summary>Checks the script freeze boundary before invoking a native writer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        protected internal void EnsureWritable()
        {
            if (IsFrozen) throw ThrowHelper.Frozen();
        }

        internal bool TryGetOwnDataProperty(string name, out ScriptDatum value)
        {
            if (hiddenClass.TryGet(name, out var meta) &&
                (propertyAccessors == null || meta.Slot >= propertyAccessors.Length ||
                 propertyAccessors[meta.Slot] == null))
            {
                value = propertyValues[meta.Slot];
                if (value.Reference is not BondingGetter && value.Reference is not BondingAccessor) return true;
            }
            value = default;
            return false;
        }

        private ObjectFlags flags = ObjectFlags.None;
        private ClrInstanceObject clrFallback;

        // Only registries opt in. Reuse a private bit so ordinary script objects and their
        // derived types keep the same layout. Once a getter can intercept a read, scan in order.
        private const ObjectFlags DataRegistry = (ObjectFlags)(1 << 30);
        internal static ScriptObject CreateDataRegistry() => new ScriptObject { flags = DataRegistry };
        internal bool CanSkipRegistryEntries => (flags & DataRegistry) != 0 && propertyAccessors == null;

        /// <summary>
        /// Gets a value indicating whether the object is frozen (read-only).
        /// </summary>
        public bool IsFrozen => (flags & ObjectFlags.Frozen) == ObjectFlags.Frozen;

        /// <summary>
        /// Gets a value indicating whether the object is immutable.
        /// </summary>
        public bool Immutable => (flags & ObjectFlags.Immutable) == ObjectFlags.Immutable;

        internal bool HasValueEquality => (flags & ObjectFlags.ValueEquality) == ObjectFlags.ValueEquality;

        /// <summary>
        /// Interned <c>typeof</c> result for this object. Native types override this
        /// instead of consuming a <see cref="ValueKind"/> bit.
        /// </summary>
        protected internal virtual ScriptDatum TypeOfValue => TypeNames.Object;

        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        internal string DebuggerDisplayValue => ScriptDebugView.FormatValue(this);

        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        internal string DebuggerDisplayType => ScriptDebugView.GetTypeName(this);

        /// <summary>
        /// Initializes an internal immutable object with a specific prototype.
        /// </summary>
        /// <param name="prototype">The prototype object.</param>
        /// <param name="placeholder">A placeholder flag to distinguish this constructor.</param>
        internal ScriptObject(ScriptObject prototype, bool placeholder)
        {
            this.prototype = prototype;
            flags = ObjectFlags.Immutable;
        }

        /// <summary>
        /// Initializes a derived or runtime-internal object with a specific prototype.
        /// </summary>
        /// <param name="prototype">The prototype object.</param>
        protected internal ScriptObject(ScriptObject prototype)
        {
            this.prototype = prototype;
        }

        internal ScriptObject(HiddenClass hiddenClass, ScriptDatum[] propertyValues)
        {
            prototype = Prototypes.ObjectPrototype;
            this.hiddenClass = hiddenClass;
            this.propertyValues = propertyValues;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ScriptObject"/> class with the default object prototype.
        /// </summary>
        public ScriptObject()
        {
            prototype = Prototypes.ObjectPrototype;
        }

        /// <summary>
        /// Freezes the object, preventing any further changes to its properties.
        /// Packed arrays share mutable CLR storage and cannot be frozen.
        /// </summary>
        [DebuggerHidden]
        public void Frozen()
        {
            if (this is ScriptPackedArray)
                throw new AuroraRuntimeException("Packed arrays cannot be frozen.");
            flags |= ObjectFlags.Frozen;
        }

        /// <summary>
        /// Enables custom value equality for this object when compared by == and Object.equal.
        /// </summary>
        protected void EnableValueEquality()
        {
            flags |= ObjectFlags.ValueEquality;
        }

        internal virtual bool ValueEquals(ScriptObject other)
        {
            return false;
        }

        /// <summary>
        /// Invokes the object. Built-in objects throw an exception unless overridden (e.g., for functions).
        /// </summary>
        /// <param name="ctx">The script context.</param>
        /// <param name="args">The arguments for invocation.</param>
        /// <returns>The result of the invocation.</returns>
        /// <exception cref="AuroraRuntimeException">Thrown if the object is not a function.</exception>
        internal virtual ScriptDatum Invoke(ScriptContext ctx, Span<ScriptDatum> args)
        {
            throw new AuroraRuntimeException("Object cannot be called.");
        }



        internal virtual ScriptDatum Invoke(ScriptContext ctx)
        {
            return Invoke(ctx, Span<ScriptDatum>.Empty);
        }

        internal virtual ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1)
        {
            DatumBuffer1 buffer = default;
            buffer[0] = arg1;
            return Invoke(ctx, buffer);
        }

        internal virtual ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2)
        {
            DatumBuffer2 buffer = default;
            buffer[0] = arg1;
            buffer[1] = arg2;
            return Invoke(ctx, buffer);
        }

        internal virtual ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3)
        {
            DatumBuffer3 buffer = default;
            buffer[0] = arg1;
            buffer[1] = arg2;
            buffer[2] = arg3;
            return Invoke(ctx, buffer);
        }

        internal virtual ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4)
        {
            DatumBuffer4 buffer = default;
            buffer[0] = arg1;
            buffer[1] = arg2;
            buffer[2] = arg3;
            buffer[3] = arg4;
            return Invoke(ctx, buffer);
        }

        internal virtual ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5)
        {
            DatumBuffer5 buffer = default;
            buffer[0] = arg1;
            buffer[1] = arg2;
            buffer[2] = arg3;
            buffer[3] = arg4;
            buffer[4] = arg5;
            return Invoke(ctx, buffer);
        }

        internal virtual ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5, ScriptDatum arg6)
        {
            DatumBuffer6 buffer = default;
            buffer[0] = arg1;
            buffer[1] = arg2;
            buffer[2] = arg3;
            buffer[3] = arg4;
            buffer[4] = arg5;
            buffer[5] = arg6;
            return Invoke(ctx, buffer);
        }

        internal virtual ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5, ScriptDatum arg6, ScriptDatum arg7)
        {
            DatumBuffer7 buffer = default;
            buffer[0] = arg1;
            buffer[1] = arg2;
            buffer[2] = arg3;
            buffer[3] = arg4;
            buffer[4] = arg5;
            buffer[5] = arg6;
            buffer[6] = arg7;
            return Invoke(ctx, buffer);
        }

        internal virtual ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5, ScriptDatum arg6, ScriptDatum arg7, ScriptDatum arg8)
        {
            DatumBuffer8 buffer = default;
            buffer[0] = arg1;
            buffer[1] = arg2;
            buffer[2] = arg3;
            buffer[3] = arg4;
            buffer[4] = arg5;
            buffer[5] = arg6;
            buffer[6] = arg7;
            buffer[7] = arg8;
            return Invoke(ctx, buffer);
        }

        /// <summary>
        /// Retrieves the value of a property by its key.
        /// </summary>
        /// <param name="key">The property key.</param>
        /// <returns>The property value, or Null if not found.</returns>
        public ScriptObject GetPropertyValue(string key)
        {
            return GetPropertyValue(null, key);
        }

        /// <summary>
        /// Sets the value of a property by its key.
        /// </summary>
        /// <param name="key">The property key.</param>
        /// <param name="value">The value to set.</param>
        public void SetPropertyValue(string key, ScriptObject value)
        {
            SetPropertyValue(null, key, value);
        }

        /// <summary>
        /// Deletes a property from the object.
        /// </summary>
        /// <param name="key">The property key to delete.</param>
        /// <returns>True if the property was found and deleted; otherwise, false.</returns>
        public bool DeletePropertyValue(string key)
        {
            return DeletePropertyValue(null, key);
        }

        /// <summary>
        /// Internal implementation of property deletion.
        /// </summary>
        /// <param name="ctx">The current script context.</param>
        /// <param name="key">The property key to delete.</param>
        /// <returns>True if the property was found and deleted; otherwise, false.</returns>
        protected internal virtual bool DeletePropertyValue(ScriptContext ctx, string key)
        {
            return InternalDeletePropertyValue(key);
        }

        /// <summary>
        /// Internal implementation of property retrieval, supporting inheritance through the prototype chain.
        /// </summary>
        internal virtual ScriptObject GetPropertyValue(ScriptContext ctx, string key)
        {
            return ScriptDatum.ToObject(GetPropertyDatum(ctx, key));
        }

        /// <summary>Gets a property as a <see cref="ScriptDatum"/>, including prototype lookup.</summary>
        protected internal virtual ScriptDatum GetPropertyDatum(ScriptContext ctx, string key)
        {
            return InternalGetPropertyDatum(ctx, key);
        }

        internal virtual void SetPropertyValue(ScriptContext ctx, string key, ScriptObject value)
        {
            SetPropertyDatum(ctx, key, ScriptDatum.FromObject(value));
        }

        /// <summary>Sets a property from a <see cref="ScriptDatum"/>.</summary>
        protected internal virtual void SetPropertyDatum(ScriptContext ctx, string key, ScriptDatum value)
        {
            if (TryResolveProperty(key, out var property))
            {
                if (property.Setter != null)
                {
                    EnsureWritable();
                    property.Setter.Invoke(ctx, value);
                    return;
                }
                if (property.Datum.Reference is BondingAccessor { Setter: { } setter })
                {
                    EnsureWritable();
                    setter(ctx, this, value);
                    return;
                }
            }
            InternalDefine(key, value, context: ctx);
        }

        /// <summary>
        /// Resolves a property by searching this object and its prototype chain.
        /// </summary>
        /// <param name="key">The property key.</param>
        /// <param name="property">The resolved property descriptor.</param>
        /// <returns>True if the property was found; otherwise, false.</returns>
        internal bool TryResolveProperty(string key, out PropertyDescriptor property)
        {
            if (hiddenClass.TryGet(key, out var meta))
            {
                property = GetOwnProperty(meta.Slot);
                return true;
            }
            var currentPrototype = Prototype;
            if (currentPrototype != null)
            {
                return currentPrototype.TryResolveProperty(key, out property);
            }
            property = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool HasOwnProperty(string key)
        {
            return hiddenClass.TryGet(key, out _);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal PropertyDescriptor GetOwnProperty(ushort slot)
        {
            var accessor = propertyAccessors != null && slot < propertyAccessors.Length
                ? propertyAccessors[slot]
                : null;
            return new PropertyDescriptor(propertyValues[slot], accessor);
        }

        internal bool TryGetOwnProperty(ushort slot, out PropertyDescriptor property)
        {
            if (slot >= propertyValues.Length)
            {
                property = default;
                return false;
            }

            property = GetOwnProperty(slot);
            return true;
        }

        /// <summary>
        /// Copies all properties from another object to this one.
        /// </summary>
        /// <param name="scriptObject">The source object.</param>
        /// <param name="force">If true, overrides read-only properties.</param>
        public void CopyPropertysFrom(ScriptObject scriptObject, bool force = false)
        {
            scriptObject.CopyProperties(this, force);
        }

        /// <summary>
        /// Copies enumerable own properties from another object to this one.
        /// </summary>
        /// <param name="scriptObject">The source object.</param>
        /// <param name="force">If true, overrides read-only properties.</param>
        public void CopyEnumerablePropertysFrom(ScriptObject scriptObject, bool force = false)
        {
            scriptObject.CopyProperties(this, force, enumerableOnly: true);
        }

        /// <summary>
        /// Defines an object property with specific attributes.
        /// Typically called from host (C#) code.
        /// </summary>
        /// <param name="key">The property name.</param>
        /// <param name="value">The property value.</param>
        /// <param name="writeable">Indicates if the property can be modified after definition.</param>
        /// <param name="enumerable">Indicates if the property appears in enumerations (e.g., for-in loops).</param>
        public virtual void Define(string key, ScriptObject value, bool writeable = true, bool enumerable = true)
        {
            InternalDefine(key, value, writeable, enumerable, false);
        }

        /// <summary>
        /// Defines a datum property with specific attributes.
        /// Typically called from host (C#) code when the value is already in script representation.
        /// </summary>
        /// <param name="key">The property name.</param>
        /// <param name="value">The property value.</param>
        /// <param name="writeable">Indicates if the property can be modified after definition.</param>
        /// <param name="enumerable">Indicates if the property appears in enumerations (e.g., for-in loops).</param>
        public virtual void Define(string key, ScriptDatum value, bool writeable = true, bool enumerable = true)
        {
            InternalDefine(key, value, writeable, enumerable, false);
        }

        /// <summary>
        /// Directly updates or defines a property, potentially bypassing some safety checks.
        /// </summary>
        internal void Patch(string key, ScriptObject value, bool writeable = true, bool enumerable = true)
        {
            InternalDefine(key, value, writeable, enumerable, true);
        }

        internal void InternalDefine(string key, ScriptObject value, bool writeable = true, bool enumerable = true, bool force = false)
        {
            InternalDefine(key, ScriptDatum.FromObject(value), writeable, enumerable, force);
        }

        internal void InternalDefine(string key, ScriptDatum value, bool writeable = true, bool enumerable = true, bool force = false, ScriptContext context = null)
        {
            var propertyFlags = (writeable ? PropertyFlags.Writable : 0)
                | (enumerable ? PropertyFlags.Enumerable : 0);
            InternalDefine(key, value, propertyFlags, force, context,
                preserve: PropertyFlags.ModuleExport | PropertyFlags.NativeFunction);
        }

        internal void InternalDefine(
            string key,
            ScriptDatum value,
            PropertyFlags propertyFlags,
            bool force = false, ScriptContext context = null,
            PropertyFlags preserve = PropertyFlags.None)
        {
            if (Immutable) return;
            EnsureWritable();
            if (IsNativeMember(key)) ThrowHelper.ThrowProtectedMember(key);
            if ((flags & DataRegistry) != 0 && value.Reference is BondingAccessor)
                flags &= ~DataRegistry;

            if (hiddenClass.TryGet(key, out var meta))
            {
                if (!meta.Writable && (!force || meta.ModuleConstant))
                    ThrowHelper.ThrowDisableWritable();
                propertyFlags |= meta.Flags & preserve;
                if (hiddenClass.DeclaredType is { } type && type.HasContract(meta.Slot))
                {
                    if (propertyFlags != meta.Flags || value.Reference is BondingAccessor)
                        throw new AuroraRuntimeException($"Cannot redefine declared field '{key}'.");
                    value = type.ValidateWrite(meta.Slot, context, value);
                }
                if (propertyFlags == meta.Flags)
                {
                    propertyValues[meta.Slot] = value;
                    return;
                }
            }

            hiddenClass = hiddenClass.AddProperty(key, propertyFlags, out meta);

            if (meta.Slot >= propertyValues.Length) Resize();

            propertyValues[meta.Slot] = value;
        }







        private void Resize()
        {
            var cap = propertyValues.Length == 0 ? 2 : propertyValues.Length * 2;
            Array.Resize(ref this.propertyValues, cap);
            if (propertyAccessors != null)
            {
                Array.Resize(ref propertyAccessors, cap);
            }
        }



        private ScriptDatum InternalGetPropertyDatum(ScriptContext ctx, string key)
        {
            if (TryResolveProperty(key, out var property))
            {
                // ECMA-style Getter support
                if (property.Getter != null)
                {
                    return property.Getter.Invoke(ctx);
                }

                var value = property.Datum;
                // Inspect only the stored managed payload here. Calling the public
                // Object compatibility view would materialize a StringValue wrapper
                // every time a CLR string property is read.
                var valueObject = value.Reference as ScriptObject;
                if (valueObject is BondingAccessor { Getter: { } getter })
                {
                    ScriptDatum datum = default;
                    getter(this, ref datum);
                    return datum;
                }
                if (valueObject is BondingFunction clrFunc)
                {
                    return ScriptDatum.FromObject(clrFunc.Bind(this));
                }
                return value;
            }
            if (TryGetClrFallback(out var clrInstance))
            {
                var value = clrInstance.GetPropertyDatum(ctx, key);
                if (value.Kind != ValueKind.Null || value.Object != null)
                {
                    return value;
                }
            }
            return ScriptDatum.Null;
        }

        private bool TryGetClrFallback(out ClrInstanceObject clrInstance)
        {
            clrInstance = clrFallback;
            if (clrInstance != null)
            {
                return true;
            }

            var type = GetType();
            if (type == typeof(ScriptObject) ||
                type.Assembly == typeof(ScriptObject).Assembly ||
                this is IAuroraNativeInstance)
            {
                return false;
            }

            if (!ClrTypeResolver.ResolveType(type, out var descriptor))
            {
                return false;
            }

            clrInstance = new ClrInstanceObject(descriptor, this);
            clrFallback = clrInstance;
            return true;
        }

        private bool InternalDeletePropertyValue(string key)
        {
            if (hiddenClass.TryGet(key, out var meta))
            {
                EnsureWritable();
                if (!meta.Writable) ThrowHelper.ThrowDisableWritable();
                if (hiddenClass.DeclaredType is { } type && type.HasContract(meta.Slot))
                    throw new AuroraRuntimeException($"Cannot delete declared field '{key}'.");
                hiddenClass = hiddenClass.RemoveProperty(key);
                propertyValues[meta.Slot] = default;
                if (propertyAccessors != null && meta.Slot < propertyAccessors.Length)
                {
                    propertyAccessors[meta.Slot] = null;
                }
                return true;
            }
            var currentPrototype = Prototype;
            if (currentPrototype != null)
            {
                return currentPrototype.DeletePropertyValue(key);
            }
            return false;
        }

        /// <summary>
        /// Clears all properties from the object if it is not immutable or frozen.
        /// </summary>
        internal void ClearProperties()
        {
            if (Immutable || IsFrozen) return;
            if (hiddenClass.DeclaredType != null)
                throw new AuroraRuntimeException("Cannot clear declared fields.");
            hiddenClass = HiddenClass.Root;
            propertyValues = Array.Empty<ScriptDatum>();
            propertyAccessors = null;
        }

        /// <summary>
        /// Returns a string representation of the object.
        /// </summary>
        /// <returns>A string "[object]".</returns>
        public override string ToString()
        {
            return "[object]";
        }

        /// <summary>
        /// Determines if the object is considered "truthy" in conditional evaluations.
        /// </summary>
        /// <returns>Always returns true for standard objects.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public virtual bool IsTrue()
        {
            return true;
        }

        /// <summary>
        /// Gets an enumerator for the object's properties, traversing the prototype chain.
        /// </summary>
        /// <returns>A <see cref="ScriptEnumerator"/> containing enumerable property keys.</returns>
        public virtual ScriptEnumerator GetEnumerator()
        {
            if (!Immutable && !HasEnumerablePrototypeProperties()) return OwnEnumerableKeys();

            var result = new List<ScriptDatum>();
            var seenKeys = new HashSet<string>();
            var current = this;
            while (current != null)
            {
                if (!current.Immutable)
                {
                    if (current is IAuroraNativeInstance)
                    {
                        foreach (var key in current.NativeEnumerableKeys)
                            if (seenKeys.Add(key.StringText)) result.Add(key);
                    }
                    var hc = current.hiddenClass;
                    foreach (var item in hc.Properties)
                    {
                        if (item.Meta.Enumerable && seenKeys.Add(item.Name))
                        {
                            result.Add(ScriptDatum.FromString(item.Name));
                        }
                    }
                }
                current = current.Prototype;
            }
            return new ScriptEnumerator(result);
        }

        internal bool HasEnumerablePrototypeProperties()
        {
            var current = Prototype;
            while (current != null)
            {
                if (!current.Immutable && (current.hiddenClass.EnumerableCount > 0 ||
                    current is IAuroraNativeInstance && current.NativeEnumerableKeys.Length != 0))
                {
                    return true;
                }
                current = current.Prototype;
            }
            return false;
        }

        /// <summary>
        /// Retrieves a list of all enumerable property keys from this object and its prototypes.
        /// </summary>
        /// <returns>A list of property keys.</returns>
        public List<string> EnumerationKeys()
        {
            if (Immutable) return new List<string>();
            var list = new List<string>(8);
            CollectEnumerationKeys(list);
            return list;
        }

        // Property copying never treats array elements or map entries as property names.
        internal ScriptEnumerator OwnEnumerableKeys()
        {
            if (Immutable) return default;
            var dynamicKeys = hiddenClass.EnumerableKeys;
            if (this is not IAuroraNativeInstance) return new ScriptEnumerator(dynamicKeys);
            var nativeKeys = NativeEnumerableKeys;
            if (dynamicKeys.Length == 0) return new ScriptEnumerator(nativeKeys);
            if (nativeKeys.Length == 0) return new ScriptEnumerator(dynamicKeys);
            return new ScriptEnumerator(nativeKeys, dynamicKeys);
        }

        internal ReadOnlySpan<HiddenProperty> OwnProperties => hiddenClass.Properties;

        private void CollectEnumerationKeys(List<string> list)
        {
            if (Immutable) return;
            if (this is IAuroraNativeInstance)
            {
                foreach (var key in NativeEnumerableKeys) list.Add(key.StringText);
            }
            foreach (var item in hiddenClass.Properties)
            {
                if (item.Meta.Enumerable)
                {
                    list.Add(item.Name);
                }
            }
            var currentPrototype = Prototype;
            if (currentPrototype != null)
            {
                currentPrototype.CollectEnumerationKeys(list);
            }
        }

        /// <summary>
        /// Serves as the default hash function.
        /// </summary>
        /// <returns>A hash code for the current object.</returns>
        public override int GetHashCode()
        {
            return base.GetHashCode();
        }


        /// <summary>
        /// Copies all own properties from this object to a target object.
        /// </summary>
        /// <param name="target">The destination object to copy properties to.</param>
        /// <param name="force">If true, overrides target properties even if they are marked as non-writable.</param>
        /// <param name="enumerableOnly">If true, copies only enumerable properties.</param>
        public void CopyProperties(ScriptObject target, bool force = false, bool enumerableOnly = false)
        {
            CopyProperties(target, force, enumerableOnly, moduleExportsOnly: false);
        }

        internal void CopyModuleExportsFrom(ScriptObject source, bool force = false)
        {
            source.CopyProperties(this, force, enumerableOnly: false, moduleExportsOnly: true);
        }

        internal void CopyProperties(
            ScriptObject target,
            bool force,
            bool enumerableOnly,
            bool moduleExportsOnly,
            ScriptContext context = null)
        {
            if (Immutable) return;
            if (!moduleExportsOnly && this is IAuroraNativeInstance)
            {
                foreach (var key in NativeEnumerableKeys)
                {
                    var name = key.StringText;
                    target.SetPropertyDatum(context, name, GetPropertyDatum(context, name));
                }
            }
            foreach (var item in hiddenClass.Properties)
            {
                var key = item.Name;
                var meta = item.Meta;
                if (enumerableOnly && !meta.Enumerable ||
                    moduleExportsOnly && !meta.ModuleExport)
                {
                    continue;
                }
                if (target.IsNativeMember(key))
                {
                    target.SetPropertyDatum(context, key, GetPropertyDatum(context, key));
                    continue;
                }
                var property = propertyValues[meta.Slot];
                var descriptor = GetOwnProperty(meta.Slot);
                if (target.hiddenClass.TryGet(key, out var targetMeta))
                {
                    if (target.hiddenClass.DeclaredType is { } type && type.HasContract(targetMeta.Slot))
                    {
                        if (descriptor.IsAccessor) throw new AuroraRuntimeException($"Cannot redefine declared field '{key}'.");
                        target.SetPropertyDatum(context, key, property);
                        continue;
                    }
                    if (targetMeta.Writable || force)
                    {
                        target.InternalDefine(key, property, meta.Flags & ~PropertyFlags.ModuleConstant, force);
                        target.SetPropertyAccessors(targetMeta.Slot, descriptor.Getter, descriptor.Setter);
                    }
                }
                else
                {
                    target.InternalDefine(key, property, meta.Flags & ~PropertyFlags.ModuleConstant, force);
                    if (target.hiddenClass.TryGet(key, out targetMeta))
                    {
                        target.SetPropertyAccessors(targetMeta.Slot, descriptor.Getter, descriptor.Setter);
                    }
                }
            }
        }
        /// <summary>
        /// Creates a deep copy of the current script object, including all its own properties and nested objects.
        /// </summary>
        /// <returns>A new <see cref="ScriptObject"/> that is a deep copy of this instance.</returns>
        public ScriptObject DeepClone()
        {
            switch (this)
            {
                case ScriptDate:
                case ClrInstanceObject:
                case ScriptRegex:
                case ClosureFunction:
                case ScriptType:
                case ClrMethodBinding:
                case BondingFunction:
                    return this;
                case ScriptArray array:
                    {
                        var newArray = ScriptArray.CreateWithCapacity(array.Length);
                        for (int i = 0; i < array.Length; i++)
                        {
                            newArray.SetElement(i, ScriptDatum.Clone(array.GetElement(i), true));
                        }
                        // Optimization: Ensure custom properties on the array object are also cloned
                        array.CopyProperties(newArray, true);
                        return newArray;
                    }
                case ScriptPackedArray packedArray:
                    {
                        var clone = packedArray.ClonePackedArray();
                        packedArray.CopyProperties(clone, true);
                        return clone;
                    }
                default:
                    return DeepCloneObject();
            }
        }

        private ScriptObject DeepCloneObject()
        {
            var target = new ScriptObject(Prototype);

            // Optimization: Share the HiddenClass and pre-allocate the value array
            target.hiddenClass = this.hiddenClass;
            target.propertyValues = new ScriptDatum[this.propertyValues.Length];
            if (propertyAccessors != null)
            {
                target.propertyAccessors = new PropertyAccessor[propertyAccessors.Length];
            }

            foreach (var item in hiddenClass.Properties)
            {
                var meta = item.Meta;
                var property = GetOwnProperty(meta.Slot);
                target.propertyValues[meta.Slot] = ScriptDatum.Clone(property.Datum, true);
                target.SetPropertyAccessors(meta.Slot, property.Getter, property.Setter);
            }
            return target;
        }

        private void SetPropertyAccessors(ushort slot, ClosureFunction getter, ClosureFunction setter)
        {
            if (getter == null && setter == null)
            {
                if (propertyAccessors != null && slot < propertyAccessors.Length)
                {
                    propertyAccessors[slot] = null;
                }
                return;
            }

            if (propertyAccessors == null)
            {
                propertyAccessors = new PropertyAccessor[propertyValues.Length];
            }
            else if (slot >= propertyAccessors.Length)
            {
                Array.Resize(ref propertyAccessors, propertyValues.Length);
            }

            propertyAccessors[slot] = new PropertyAccessor
            {
                Getter = getter,
                Setter = setter
            };
        }

    }
}
