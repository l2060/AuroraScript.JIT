using AuroraScript.Compiler.Ast;
using AuroraScript.Runtime;
using System;
using System.Reflection;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Builders
{
    internal sealed class DynamicBuilder : AbstractCILBuilder
    {
        private MethodInfo _domainInitMethod;

        public DynamicBuilder(EngineOptions options) : base(options)
        {
        }

        public override (MethodInfo Method, ILGenerator IL) DefineDynamicMethod(ModuleDeclaration module)
        {
            var dynamicMethod = new DynamicMethod(
                module.ModuleName ?? module.Source.ModulePath ?? "AuroraModule",
                typeof(ScriptDatum),
                ScriptParameters,
                typeof(DynamicBuilder).Module,
                true
            );

            return (dynamicMethod, dynamicMethod.GetILGenerator());
        }

        public override (MethodInfo Method, ILGenerator IL) DefineBlockMethod(string methodName)
        {
            var dynamicMethod = new DynamicMethod(
                methodName,
                typeof(ScriptDatum),
                ScriptParameters,
                typeof(DynamicBuilder).Module,
                true
            );

            return (dynamicMethod, dynamicMethod.GetILGenerator());
        }

        public override (MethodInfo Method, ILGenerator IL) DefineModuleInitMethod(ModuleDeclaration module)
        {
            var dynamicMethod = new DynamicMethod("Initialize",
                typeof(void),
                ScriptParameters,
                typeof(DynamicBuilder).Module,
                true
            );

            return (dynamicMethod, dynamicMethod.GetILGenerator());
        }


        public override (MethodInfo Method, ILGenerator IL) DefineDomainInitMethod()
        {
            var dynamicMethod = new DynamicMethod(
                EntryPointMethodName,
                typeof(ScriptDatum),
                ScriptParameters,
                typeof(DynamicBuilder).Module,
                true
            );
            _domainInitMethod = dynamicMethod;
            return (dynamicMethod, dynamicMethod.GetILGenerator());
        }

        public override (MethodInfo Method, ILGenerator IL) DefineMethod(
            string moduleKey,
            string methodName,
            Type returnType,
            Type[] parameterTypes,
            bool aggressiveInlining = false)
        {
            var dynamicMethod = new DynamicMethod(methodName,
               returnType,
               parameterTypes,
               typeof(DynamicBuilder).Module,
               true
           );
            return (dynamicMethod, dynamicMethod.GetILGenerator());
        }


        public override MethodInfo GetRuntimeEntryPoint()
        {
            return _domainInitMethod;
        }

    }
}
