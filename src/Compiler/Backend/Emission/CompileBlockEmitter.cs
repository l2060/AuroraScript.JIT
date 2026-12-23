using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using System;
using System.Linq;
using System.Reflection;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed class CompileBlockEmitter
    {
        private readonly EmissionSession _session;
        private readonly CompileBlockPlan _plan;

        public CompileBlockEmitter(EmissionSession session, CompileBlockPlan plan)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _plan = plan ?? throw new ArgumentNullException(nameof(plan));
        }

        public ScriptFunctionDelegate Emit()
        {
            var module = _plan.Module ?? throw new InvalidOperationException("CompileBlock module plan is missing.");
            var function = _plan.Function ?? throw new InvalidOperationException("CompileBlock function plan is missing.");
            var typed = new TypedCilEmitter(_session, module);
            typed.Prepare();
            MethodInfo entryMethod = null;
            for (var i = 0; i < module.Functions.Count; i++)
            {
                var current = module.Functions[i];
                var emitted = typed.TryEmit(current, out var method, out _);
                if (emitted &&
                    current.Id.Equals(function.Id))
                {
                    entryMethod = method;
                }
            }

            if (entryMethod == null)
            {
                throw new AuroraException("The compiler did not produce a compiled block entry point.");
            }

            var structures = _session.CompileSession.Structures;
            var initializer = structures == null ? null : typed.EmitScriptTypes();
            _session.CompleteDynamicDelegates();
            var target = entryMethod.CreateDelegate<ScriptFunctionDelegate>();
            return initializer == null ? target : WithDocumentTypes(target,
                initializer.CreateDelegate<Action<ScriptContext>>(), structures.Values.Select(plan => plan.Identity).ToArray());
        }

        // A block can run in more than one domain and has no module initializer.
        private static ScriptFunctionDelegate WithDocumentTypes(ScriptFunctionDelegate target,
            Action<ScriptContext> install, string[] keys)
        {
            return (context, arguments) =>
            {
                foreach (var key in keys)
                {
                    if (context.Global.AnonymousTypes?.ContainsKey(key) == true) continue;
                    install(context);
                    break;
                }
                return target(context, arguments);
            };
        }
    }
}
