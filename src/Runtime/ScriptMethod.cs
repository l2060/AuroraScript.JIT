using AuroraScript.Runtime.Property;
using AuroraScript.Runtime.Types;
using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace AuroraScript.Runtime
{
    /// <summary>A reusable export bound to one <see cref="ScriptDomain"/>.</summary>
    /// <remarks>
    /// Keep the binding for the lifetime of its domain. Calls read the current function,
    /// including replacements made by hot patches. A binding never owns an execution context.
    /// </remarks>
    public sealed class ScriptMethod
    {
        /// <summary>The domain that supplies the module and default user state.</summary>
        public readonly ScriptDomain Domain;
        /// <summary>The explicit module name.</summary>
        public readonly string ModuleName;
        /// <summary>The exported method name.</summary>
        public readonly string MethodName;

        // Publish both slots and their immutable layout guards together for concurrent readers.
        // No cached module or closure can outlive its removal from the registry through this entry.
        private sealed class Slots(ScriptObject registry, ushort moduleSlot, ScriptModule module, ushort methodSlot)
        {
            internal readonly HiddenClass Registry = registry.hiddenClass;
            internal readonly ushort Module = moduleSlot;
            internal readonly string RegisteredName = module.Name;
            internal readonly HiddenClass Members = module.hiddenClass;
            internal readonly ushort Method = methodSlot;
        }

        private volatile Slots _slots;

        internal ScriptMethod(ScriptDomain domain, string moduleName, string methodName, ScriptMethodSymbol symbol = null)
        {
            Domain = domain;
            ModuleName = moduleName;
            MethodName = methodName;
            Refresh(out _, binding: true, symbol);
        }

        /// <summary>Invokes the current export without arguments.</summary>
        public ScriptDatum Invoke() => Invoke(ReadOnlySpan<ScriptDatum>.Empty);

        /// <summary>Invokes the current export with raw arguments and the domain's default state.</summary>
        public ScriptDatum Invoke(params ReadOnlySpan<ScriptDatum> arguments) =>
            InvokeWithState(Domain.UserState, arguments);

        /// <summary>Invokes the current export with script objects and the domain's default state.</summary>
        public ScriptDatum Invoke(params ReadOnlySpan<ScriptObject> arguments) =>
            InvokeWithState(Domain.UserState, arguments);

        /// <summary>Invokes the current export with an explicit state and no arguments.</summary>
        public ScriptDatum InvokeWithState(object userState) =>
            InvokeWithState(userState, ReadOnlySpan<ScriptDatum>.Empty);

        /// <summary>Invokes the current export with an explicit state and raw arguments.</summary>
        public ScriptDatum InvokeWithState(object userState, params ReadOnlySpan<ScriptDatum> arguments)
        {
            var closure = Resolve(out var module);
            return closure == null ? ScriptDatum.Null : Domain.Invoke(module, closure, userState, arguments);
        }

        /// <summary>Invokes the current export with an explicit state and script object arguments.</summary>
        public ScriptDatum InvokeWithState(object userState, params ReadOnlySpan<ScriptObject> arguments)
        {
            var closure = Resolve(out var module);
            return Domain.InvokeObjects(module, closure, userState, arguments);
        }

        /// <summary>Invokes synchronously on an active, exclusively used context from the bound domain.</summary>
        public ScriptDatum Invoke(ScriptContext context, ReadOnlySpan<ScriptDatum> arguments)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!ReferenceEquals(context.Domain, Domain))
                throw new AuroraException("The script context must belong to the bound method's domain.");
            var closure = Resolve(out _);
            return closure == null ? ScriptDatum.Null : closure.InvokeClr(context, arguments);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ClosureFunction Resolve(out ScriptModule module)
        {
            var slots = _slots;
            var registry = Domain.Global.Modules;
            if (slots != null && registry.CanSkipRegistryEntries &&
                ReferenceEquals(registry.hiddenClass, slots.Registry) &&
                registry.propertyValues[slots.Module].Reference is ScriptModule current &&
                ReferenceEquals(current.Name, slots.RegisteredName) &&
                ReferenceEquals(current.hiddenClass, slots.Members))
            {
                module = current;
                // A write can change the value or install a getter without changing the layout.
                var property = current.GetOwnProperty(slots.Method);
                if (!property.IsAccessor && property.Datum.Reference is ClosureFunction closure)
                    return closure;
                return ScriptDomain.ResolveExportSlow(current, MethodName);
            }
            return Refresh(out module, binding: false);
        }

        private ClosureFunction Refresh(out ScriptModule module, bool binding, ScriptMethodSymbol symbol = null)
        {
            var global = Domain.Global;
            var registry = global.Modules;
            module = null;
            // A registry getter can replace later entries. Do not execute user code at bind time.
            if (binding && !registry.CanSkipRegistryEntries) return null;

            // Validate local copies. Another domain can update the symbol during binding.
            int oldModule = symbol == null ? -1 : Volatile.Read(ref symbol.ModulePosition);
            int oldMethod = symbol == null ? -1 : Volatile.Read(ref symbol.MethodPosition);
            int position = oldModule, methodPosition = oldMethod;
            if (!global.TryGetModule(ModuleName, ref position, out module))
                throw new AuroraException($"The module named {ModuleName} was not found");
            if (!module.hiddenClass.TryGet(MethodName, ref methodPosition, out var meta))
                throw new AuroraException($"The method {MethodName} of the module {ModuleName} does not exist");
            if (!meta.ModuleExport && !module.IsNativePackage)
            {
                if (binding) throw new AuroraException($"The method {MethodName} of the module {ModuleName} is not exported");
                return null;
            }

            if (symbol != null)
            {
                if (position != oldModule) Volatile.Write(ref symbol.ModulePosition, position);
                if (methodPosition != oldMethod) Volatile.Write(ref symbol.MethodPosition, methodPosition);
            }

            // Only explicit exports have their visibility fully encoded in the layout.
            if (position >= 0 && registry.CanSkipRegistryEntries && meta.ModuleExport)
                _slots = new Slots(registry, registry.OwnProperties[position].Meta.Slot, module, meta.Slot);

            var property = module.GetOwnProperty(meta.Slot);
            if (binding && (property.Getter != null || property.Datum.Reference is BondingAccessor { Getter: not null }))
                return null;
            if (!property.IsAccessor && property.Datum.Reference is ClosureFunction closure)
                return closure;
            return ScriptDomain.ResolveExportSlow(module, MethodName);
        }
    }
}
