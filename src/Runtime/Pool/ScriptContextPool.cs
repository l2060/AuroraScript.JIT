using AuroraScript.Runtime.Types;
using System;

namespace AuroraScript.Runtime.Pool
{
    internal static class ScriptContextPool
    {
        // Only idle contexts are linked. A synchronous reentry rents its own root.
        // Cap idle storage per thread independently of the number of domains.
        private const int Capacity = 8;
        [ThreadStatic] private static ScriptContext s_head;
        [ThreadStatic] private static int s_count;

        internal static ScriptContext Rent(ScriptDomain domain, object userState, ScriptModule module = null, ClosureFunction closure = null)
        {
            // An invalid state must not consume a cached context.
            if (!ReferenceEquals(userState, domain.UserState)) domain.Engine.ValidateUserState(userState);
            var ctx = s_head;
            if (ctx == null) return new ScriptContext(domain, userState, module, closure);

            s_head = ctx.PoolNext;
            ctx.PoolNext = null;
            s_count--;
            ctx.Reset(domain, userState, module, closure);
            return ctx;
        }

        internal static void Return(ScriptContext ctx)
        {
            if (s_count >= Capacity) return;
            ctx.PoolNext = s_head;
            s_head = ctx;
            s_count++;
        }
    }
}
