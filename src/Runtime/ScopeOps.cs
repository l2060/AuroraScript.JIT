using AuroraScript.Runtime.Types;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    /// <summary>Lexical boundary for module/global state used by generated code.</summary>
    internal static class ScopeOps
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetModule(ScriptContext context, string name, ref int position)
        {
            var module = context.Module;
            if (module.hiddenClass.TryGet(name, ref position, out var meta))
            {
                var property = module.GetOwnProperty(meta.Slot);
                if (property.Getter == null && property.Datum.Reference is not (BondingAccessor or BondingFunction))
                    return property.Datum;
            }
            return module.GetPropertyDatum(context, name);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum SetModule(ScriptContext context, string name, ScriptDatum value, ref int position)
        {
            var module = context.Module;
            // InternalDefine may change flags on the first write. Only replace
            // an ordinary value in place when those flags already agree.
            if (!module.Immutable && !module.IsFrozen &&
                module.hiddenClass.TryGet(name, ref position, out var meta) &&
                meta.Writable && meta.Enumerable && !meta.Configurable)
            {
                var property = module.GetOwnProperty(meta.Slot);
                if (property.Setter == null && property.Datum.Reference is not BondingAccessor)
                {
                    module.propertyValues[meta.Slot] = value;
                    return value;
                }
            }
            module.SetBoundValue(context, name, value);
            return value;
        }

        public static ScriptDatum SetExistingModule(ScriptContext context, string name, ScriptDatum value)
        {
            context.Module.SetPropertyDatum(context, name, value);
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetGlobal(ScriptContext context, string name) =>
            context.Global.GetPropertyDatum(context, name);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum SetGlobal(ScriptContext context, string name, ScriptDatum value)
        {
            context.Global.SetPropertyDatum(context, name, value);
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetGlobalObject(ScriptContext context) =>
            ScriptDatum.FromObject(context.Global);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptDatum GetUserState(ScriptContext context) =>
            ScriptDatum.FromObject(context.UserState);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ScriptObject GetUserStateObject(ScriptContext context) =>
            context.UserState ?? ScriptObject.Null;
    }
}
