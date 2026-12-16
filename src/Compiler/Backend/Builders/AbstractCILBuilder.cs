using AuroraScript.Compiler.Ast;
using AuroraScript.Runtime;
using AuroraScript.Compiler.Backend.Code;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace AuroraScript.Compiler.Backend.Builders
{

    internal enum LoadState
    {
        Constant,
        Struct,
    }

    internal enum ConfuseTarget
    {
        Class,
        Method,
        Local,
    }
    internal abstract class AbstractCILBuilder
    {
        public const String EntryPointTypeName = "AuroraScriptInitializer";
        public const String EntryPointMethodName = "InitializeDomain";
        internal static readonly Type[] ScriptParameters = [typeof(ScriptContext), typeof(ReadOnlySpan<ScriptDatum>)];

        private readonly Dictionary<string, TypeBuilder> _typesToCreate = new();
        private readonly EngineOptions _options;

        public AbstractCILBuilder(EngineOptions options)
        {
            _options = options;
        }

        public virtual (MethodInfo Method, ILGenerator IL) DefineDynamicMethod(ModuleDeclaration module)
        {
            throw new NotSupportedException($"{GetType().Name} does not support hot-patch dynamic methods.");
        }

        public virtual DynamicCallMethod CreatePatchInvoker(MethodInfo method) => method.CreateDelegate<DynamicCallMethod>();

        public virtual (MethodInfo Method, ILGenerator IL) DefineBlockMethod(string methodName)
        {
            throw new NotSupportedException($"{GetType().Name} does not support standalone compiled blocks.");
        }
        public abstract (MethodInfo Method, ILGenerator IL) DefineModuleInitMethod(ModuleDeclaration module);
        public abstract (MethodInfo Method, ILGenerator IL) DefineDomainInitMethod();

        public abstract (MethodInfo Method, ILGenerator IL) DefineMethod(
            string moduleKey,
            string methodName,
            Type returnType,
            Type[] parameterTypes,
            bool aggressiveInlining = false);

        public virtual void SetDebuggerMetadata(MethodInfo method, string metadata)
        {
        }

        public virtual void SetLocalSymInfo(LocalBuilder local, String name)
        {
        }

        public virtual void MarkSequencePoint(AstNode node, ILGenerator il)
        {
        }

        public virtual void MarkSequencePoint(SourceSpan range, ILGenerator il)
        {
        }

        protected bool IsDebugMode => _options.Optimization.Level == OptimizeOptions.Debug;
        protected bool IsReleaseMode => _options.Optimization.Level == OptimizeOptions.Release;
        protected bool IsConfused => _options.Output.EnableConfused;

        public abstract MethodInfo GetRuntimeEntryPoint();

        protected String ConfuseTypeName(String typeName, ConfuseTarget target)
        {
            String name = typeName;
            if (_options.Output.EnableConfused)
            {
                name = "../..//" + GenSymbol();
            }
            return name;
        }


        protected string GenSymbol()
        {
            Char[] symbols = ['/', '.', '\n', '\r', '\t', '&', '|', '-', ' ', '-', (char)1, (char)2, (char)3, (char)4, (char)5, (char)6, (char)7, (char)8, (char)9, (char)10, (char)126, (char)127, (char)128];
            Byte[] bytes = new byte[32];
            int index = 0;
            while (index < bytes.Length)
            {
                var i = Random.Shared.Next(0, symbols.Length);
                bytes[index] = (Byte)symbols[i];
                index++;
            }
            return Encoding.UTF8.GetString(bytes);
        }


        protected void RegisterType(string typeName, TypeBuilder typeBuilder)
        {
            _typesToCreate.Add(typeName, typeBuilder);
        }

        protected bool TryResolveType(string typeName, out TypeBuilder typeBuilder)
        {
            return _typesToCreate.TryGetValue(typeName, out typeBuilder);
        }

        private Dictionary<TypeBuilder, ILGenerator> _delegateInitializers;

        private readonly Dictionary<MethodBuilder, FieldInfo> _delegateFields = new(ReferenceEqualityComparer.Instance);

        internal FieldInfo DefineCachedDelegate(MethodBuilder method, Type delegateType)
        {
            if (_delegateFields.TryGetValue(method, out var cached)) return cached;
            var owner = (TypeBuilder)method.DeclaringType;
            var field = owner.DefineField(method.Name + "$entry" + _delegateFields.Count, delegateType,
                FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.InitOnly);
            _delegateInitializers ??= new();
            if (!_delegateInitializers.TryGetValue(owner, out var il))
                _delegateInitializers.Add(owner, il = owner.DefineTypeInitializer().GetILGenerator());
            if (delegateType == typeof(Delegate))
            {
                il.Emit(OpCodes.Ldtoken, method);
                il.Emit(OpCodes.Call, typeof(MethodBase).GetMethod(nameof(MethodBase.GetMethodFromHandle), [typeof(RuntimeMethodHandle)]));
                il.Emit(OpCodes.Castclass, typeof(MethodInfo));
                il.Emit(OpCodes.Call, typeof(Runtime.Types.ClosureFunction).GetMethod(nameof(Runtime.Types.ClosureFunction.CreateNativeTarget), BindingFlags.NonPublic | BindingFlags.Static));
            }
            else
            {
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, method);
                il.Emit(OpCodes.Newobj, delegateType.GetConstructors()[0]);
            }
            _delegateFields.Add(method, field);
            il.Emit(OpCodes.Stsfld, field);
            return field;
        }

        public void FinalizeBuild()
        {
            if (_delegateInitializers != null)
                foreach (var il in _delegateInitializers.Values) il.Emit(OpCodes.Ret);
            foreach (var typeBuilder in _typesToCreate)
            {
                typeBuilder.Value.CreateType();
            }
        }

        public virtual LoadState LoadNumber(ILGenerator il, Double number)
        {
            il.Emit(OpCodes.Ldc_R8, number);
            return LoadState.Constant;
        }

        public virtual LoadState LoadBoolean(ILGenerator il, Boolean b)
        {
            il.Emit(b ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            return LoadState.Constant;
        }
        public virtual LoadState LoadString(ILGenerator il, String value)
        {
            il.Emit(OpCodes.Ldstr, value);
            return LoadState.Constant;
        }

        private Dictionary<(TypeBuilder, string, string), FieldInfo> _regexFields;

        internal void LoadRegexLiteral(ILGenerator il, string moduleKey, string pattern, string flags)
        {
            LoadStringConstant(il, pattern);
            LoadStringConstant(il, flags);
            if (!TryResolveType(moduleKey, out var owner))
            {
                // DynamicMethod has no declaring type on which to store a literal.
                il.Emit(OpCodes.Call, TypedRuntimeMetadata.ResolveRegex);
                return;
            }
            _regexFields ??= new();
            var key = (owner, pattern, flags);
            if (!_regexFields.TryGetValue(key, out var field))
            {
                field = owner.DefineField("$regex" + _regexFields.Count, typeof(WeakReference<Runtime.Types.ScriptRegex>),
                    FieldAttributes.Assembly | FieldAttributes.Static);
                _regexFields.Add(key, field);
            }
            il.Emit(OpCodes.Ldsflda, field);
            il.Emit(OpCodes.Call, TypedRuntimeMetadata.ResolveRegexLiteral);
        }

        public virtual LoadState LoadStringConstant(ILGenerator il, String value)
        {
            il.Emit(OpCodes.Ldstr, value);
            return LoadState.Constant;
        }

        public LoadState LoadNullableStringConstant(ILGenerator il, String value)
        {
            if (value == null)
            {
                il.Emit(OpCodes.Ldnull);
                return LoadState.Constant;
            }

            return LoadStringConstant(il, value);
        }

        public virtual LoadState LoadNull(ILGenerator il)
        {
            il.Emit(OpCodes.Ldsfld, TypedRuntimeMetadata.DatumNull);
            return LoadState.Struct;
        }

    }



    internal class InternalConstant
    {
        internal const string AssemblyName = "AuroraScript.Generated";
        public readonly static CustomAttributeBuilder Release = new CustomAttributeBuilder(typeof(DebuggableAttribute).GetConstructor([typeof(bool), typeof(bool)]), [false, false]);
        public readonly static CustomAttributeBuilder Debug = new CustomAttributeBuilder(typeof(DebuggableAttribute).GetConstructor([typeof(DebuggableAttribute.DebuggingModes)])!, [DebuggableAttribute.DebuggingModes.DisableOptimizations | DebuggableAttribute.DebuggingModes.Default]);
    }






}
