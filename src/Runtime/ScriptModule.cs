using AuroraScript.Runtime.Types;
using AuroraScript.Runtime.Property;
using AuroraScript.Core;
using System.ComponentModel;
using System.Collections.Generic;

namespace AuroraScript.Runtime
{
    /// <summary>
    /// Represents a script module within the AuroraScript runtime.
    /// Modules serve as namespaces that contain their own sets of properties and variables.
    /// </summary>
    /// <remarks>
    /// <see cref="Source"/> identifies the module. <see cref="Name"/> is only the optional
    /// explicit lookup label used by host module APIs and script <c>global.getModule</c>.
    /// </remarks>
    public sealed class ScriptModule : ScriptObject
    {
        /// <summary> Gets the explicit lookup name, or null when the module is anonymous. </summary>
        public readonly string Name;

        /// <summary> Gets the resolved source that identifies this module. </summary>
        public readonly ScriptSourceReference Source;

        internal bool IsNativePackage { get; init; }

        internal bool CanRead(ScriptContext context, string name) =>
            ReferenceEquals(context?.Module, this) ||
            hiddenClass.TryGet(name, out var meta) && (meta.ModuleExport || IsNativePackage);

        /// <inheritdoc />
        protected internal override ScriptDatum GetPropertyDatum(ScriptContext context, string name) =>
            CanRead(context, name) ? base.GetPropertyDatum(context, name) : ScriptDatum.Null;

        // Recorded from declarations when the module is built. Runtime property changes
        // must never change which modules can be patched.
        internal string StableExport = null;

        private Dictionary<string, (string DeclaredType, CheckedType Type, ScriptFunctionDelegate1 Check)> _contracts;

        internal string GetDeclaredType(string name) =>
            _contracts != null && _contracts.TryGetValue(name, out var contract) ? contract.DeclaredType : null;

        internal bool TryGetConstant(string name, PropertyFlags kind, bool requireExport, out ScriptDatum value)
        {
            value = default;
            return hiddenClass.TryGet(name, out var meta) && (meta.Flags & kind) != 0 &&
                (!requireExport || meta.ModuleExport) && TryGetOwnDataProperty(name, out value);
        }

        internal void SetBindingContract(string name, string declaredType, CheckedType type, ScriptFunctionDelegate1 check) =>
            (_contracts ??= new())[name] = (declaredType, type, check);

        internal void DefineConstant(string name, ScriptDatum value, bool exported, PropertyFlags kind)
        {
            var flags = kind | (exported ? PropertyFlags.Enumerable | PropertyFlags.ModuleExport : 0);
            InternalDefine(name, value, flags, force: false);
        }

        internal void PrepareReplacement()
        {
            ClearProperties();
            _contracts?.Clear();
        }

        /// <inheritdoc />
        protected internal override bool DeletePropertyValue(ScriptContext ctx, string key)
        {
            if (_contracts?.ContainsKey(key) == true) ThrowHelper.ThrowDisableWritable();
            return base.DeletePropertyValue(ctx, key);
        }

        /// <inheritdoc />
        protected internal override void SetPropertyDatum(ScriptContext context, string name, ScriptDatum value)
        {
            if (_contracts != null && _contracts.TryGetValue(name, out var contract))
                value = contract.Check == null ? TypeCheckOps.Check(value, contract.Type) : contract.Check(context, value);
            base.SetPropertyDatum(context, name, value);
        }

        internal void SetBoundValue(ScriptContext context, string name, ScriptDatum value) =>
            base.SetPropertyDatum(context, name, value);

        internal bool TryGetExport(string name, out ScriptDatum value, out bool readOnly)
        {
            value = ScriptDatum.Null;
            readOnly = false;
            if (!hiddenClass.TryGet(name, out var meta) || !(meta.ModuleExport || IsNativePackage)) return false;
            var property = GetOwnProperty(meta.Slot);
            if (property.IsAccessor || property.Datum.Reference is BondingAccessor) return false;
            value = property.Datum;
            readOnly = !meta.Writable;
            return true;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ScriptModule"/> class.
        /// </summary>
        /// <param name="moduleName">The explicit module name, or null for an anonymous module.</param>
        /// <param name="source">The resolved source that identifies the module.</param>
        internal ScriptModule(string moduleName, ScriptSourceReference source)
        {
            Name = moduleName;
            Source = source;
        }

        /// <summary>
        /// Defines a compiler-emitted exported module member.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void DefineExport(
            string name,
            ScriptDatum value,
            bool writable,
            bool nativeFunction,
            bool force)
        {
            DefineMember(name, value, exported: true, writable, nativeFunction, force);
        }

        /// <summary>
        /// Defines a compiler-emitted internal module member.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void DefineInternal(
            string name,
            ScriptDatum value,
            bool writable,
            bool nativeFunction,
            bool force)
        {
            DefineMember(name, value, exported: false, writable, nativeFunction, force);
        }

        /// <summary>
        /// Reports whether the module contains a compiler-emitted native function.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public bool IsNativeFunction(string name)
        {
            return !string.IsNullOrEmpty(name) &&
                hiddenClass.TryGet(name, out var meta) &&
                meta.NativeFunction;
        }

        private void DefineMember(
            string name,
            ScriptDatum value,
            bool exported,
            bool writable,
            bool nativeFunction,
            bool force)
        {
            var propertyFlags = (writable ? PropertyFlags.Writable : 0)
                | (exported
                    ? PropertyFlags.Enumerable | PropertyFlags.ModuleExport
                    : 0)
                | (nativeFunction ? PropertyFlags.NativeFunction : 0);
            InternalDefine(name, value, propertyFlags, force);
        }

        /// <summary>
        /// Returns a string that represents the current module.
        /// </summary>
        /// <returns>A string in the format "module: [Name]".</returns>
        public override string ToString()
        {
            return $"module: {Name ?? Source.ModulePath}";
        }
    }
}
