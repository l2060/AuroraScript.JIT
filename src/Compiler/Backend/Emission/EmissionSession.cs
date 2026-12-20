using AuroraScript.Compiler.Backend.Builders;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed class EmissionSession
    {
        private readonly int _dynamicDelegateCapacity;
        private CallableReturnPredictions _callableReturns;
        internal MethodInfo TypeInitializer { get; private set; }
        private Dictionary<Ast.FunctionTypeDeclaration, CallablePlan> _callables;
        internal CallablePlan GetCallable(Ast.FunctionTypeDeclaration declaration)
        {
            _callables ??= new(ReferenceEqualityComparer.Instance);
            if (!_callables.TryGetValue(declaration, out var plan))
                _callables.Add(declaration, plan = new CallablePlan(declaration, _callables.Count));
            return plan;
        }

        // A session cache avoids retaining host CLR types after the build.
        private Dictionary<Type, MethodInfo> _nativeExtractors;
        internal MethodInfo GetNativeExtractor(Type type)
        {
            if (type == typeof(Runtime.Types.ScriptArray)) return TypedRuntimeMetadata.CheckArrayValue;
            _nativeExtractors ??= new();
            if (!_nativeExtractors.TryGetValue(type, out var method))
            {
                method = typeof(TypeCheckOps).GetMethod(typeof(Runtime.Types.ScriptObject).IsAssignableFrom(type)
                    ? nameof(TypeCheckOps.GetNullableNativeObject)
                    : nameof(TypeCheckOps.GetNativeReference)).MakeGenericMethod(type);
                _nativeExtractors.Add(type, method);
            }
            return method;
        }

        private Dictionary<Type, MethodInfo> _callableThunks;
        internal Dictionary<Type, MethodInfo> CallableThunks => _callableThunks ??= new();

        private readonly Dictionary<(string Module, ConstructorInfo Constructor), MethodInfo> _clrConstructors = new();

        internal MethodInfo GetClrConstructor(string module, ConstructorInfo constructor)
        {
            if (_clrConstructors.TryGetValue((module, constructor), out var cached)) return cached;
            var parameters = constructor.GetParameters().Select(p => p.ParameterType).ToArray();
            var (method, il) = Builder.DefineMethod(module, "__clr_construct_" + _clrConstructors.Count,
                constructor.DeclaringType, parameters);
            var result = il.DeclareLocal(constructor.DeclaringType);
            il.BeginExceptionBlock();
            for (var i = 0; i < parameters.Length; i++) il.Emit(OpCodes.Ldarg, i);
            il.Emit(OpCodes.Newobj, constructor);
            il.Emit(OpCodes.Stloc, result);
            il.BeginCatchBlock(typeof(Exception));
            il.Emit(OpCodes.Newobj, typeof(TargetInvocationException).GetConstructor([typeof(Exception)]));
            il.Emit(OpCodes.Throw);
            il.EndExceptionBlock();
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ret);
            _clrConstructors.Add((module, constructor), method);
            return method;
        }

        internal CallableReturnPredictions CallableReturns => _callableReturns ??=
            CallableReturnPredictions.Build(CompileSession.Modules, CompileSession.HostExports);
        private PendingDynamicDelegate[] _pendingDynamicDelegates;
        private int _pendingDynamicDelegateCount;
        private int[] _registeredDynamicDelegateIds = Array.Empty<int>();

        public EmissionSession(
            CompileSession compileSession,
            AbstractCILBuilder builder,
            bool emitExecutableCode = false,
            bool forceModuleDefinitions = false,
            bool collectDiagnostics = false)
        {
            CompileSession = compileSession ?? throw new ArgumentNullException(nameof(compileSession));
            Builder = builder ?? throw new ArgumentNullException(nameof(builder));
            EmitExecutableCode = emitExecutableCode;
            ForceModuleDefinitions = forceModuleDefinitions;
            CollectDiagnostics = collectDiagnostics;
            _dynamicDelegateCapacity = CountFunctions(compileSession);
        }

        public CompileSession CompileSession { get; }
        public AbstractCILBuilder Builder { get; }
        public bool EmitExecutableCode { get; }
        public bool ForceModuleDefinitions { get; }
        public bool CollectDiagnostics { get; }
        public EngineOptions Options => CompileSession.Options;
        internal int[] RegisteredDynamicDelegateIds => _registeredDynamicDelegateIds;

        public EmissionReport Emit()
        {
            var modules = CompileSession.Modules ?? Array.Empty<ModulePlan>();
            var results = new ModuleEmissionResult[modules.Length];
            var moduleEmitter = new ModuleEmitter(this);
            var states = new ModuleEmitter.ModuleEmissionState[modules.Length];
            for (var i = 0; i < modules.Length; i++)
            {
                CompileSession.CancellationToken.ThrowIfCancellationRequested();
                states[i] = moduleEmitter.Prepare(modules[i]);
            }
            for (var i = 0; i < modules.Length; i++)
            {
                CompileSession.CancellationToken.ThrowIfCancellationRequested();
                results[i] = moduleEmitter.Emit(states[i]);
            }

            CompleteDynamicDelegates();
            return new EmissionReport(results);
        }

        public void EmitAll()
        {
            var modules = CompileSession.Modules ?? Array.Empty<ModulePlan>();
            var moduleEmitter = new ModuleEmitter(this);
            var states = new ModuleEmitter.ModuleEmissionState[modules.Length];
            for (var i = 0; i < modules.Length; i++)
            {
                CompileSession.CancellationToken.ThrowIfCancellationRequested();
                states[i] = moduleEmitter.Prepare(modules[i]);
            }
            for (var i = 0; i < modules.Length; i++)
            {
                CompileSession.CancellationToken.ThrowIfCancellationRequested();
                moduleEmitter.EmitWithoutReport(states[i]);
            }

            if (CompileSession.Structures != null)
                TypeInitializer = new TypedCilEmitter(this, modules[0]).EmitScriptTypes();
            CompleteDynamicDelegates();
        }

        internal int GetDynamicDelegateId(FunctionPlan function, DynamicMethod method)
        {
            if (function.DynamicDelegateId != 0)
            {
                return function.DynamicDelegateId;
            }

            return function.DynamicDelegateId = ReserveDynamicDelegate(method, function.CallConvention, function.NativeEntry);
        }

        internal int ReserveDynamicDelegate(DynamicMethod method, FunctionCallConvention convention, NativeEntry nativeEntry)
        {
            var id = DynamicMethodRegistry.Reserve();
            AddPendingDynamicDelegate(new PendingDynamicDelegate(id, method, convention, nativeEntry));
            return id;
        }

        private void AddPendingDynamicDelegate(PendingDynamicDelegate pending)
        {
            var delegates = _pendingDynamicDelegates;
            if (delegates == null)
            {
                _pendingDynamicDelegates = ArrayPool<PendingDynamicDelegate>.Shared.Rent(Math.Max(4, _dynamicDelegateCapacity));
                delegates = _pendingDynamicDelegates;
            }
            else if (_pendingDynamicDelegateCount == delegates.Length)
            {
                var replacement = ArrayPool<PendingDynamicDelegate>.Shared.Rent(delegates.Length * 2);
                Array.Copy(delegates, replacement, delegates.Length);
                ArrayPool<PendingDynamicDelegate>.Shared.Return(delegates, clearArray: true);
                _pendingDynamicDelegates = replacement;
                delegates = replacement;
            }

            delegates[_pendingDynamicDelegateCount++] = pending;
        }

        internal void CompleteDynamicDelegates()
        {
            if (_pendingDynamicDelegates == null)
            {
                return;
            }

            var registeredIds = new int[_pendingDynamicDelegateCount];
            var count = 0;
            try
            {
                for (; count < _pendingDynamicDelegateCount; count++)
                {
                    var pending = _pendingDynamicDelegates[count];
                    ClosureMaterializer.RegisterDynamicDelegate(pending.Id, pending.Method, pending.Convention, pending.NativeEntry);
                    registeredIds[count] = pending.Id;
                }
                _registeredDynamicDelegateIds = registeredIds;
            }
            catch
            {
                for (var i = 0; i < count; i++) DynamicMethodRegistry.Unregister(registeredIds[i]);
                throw;
            }
            finally
            {
                ArrayPool<PendingDynamicDelegate>.Shared.Return(_pendingDynamicDelegates, clearArray: true);
                _pendingDynamicDelegates = null;
                _pendingDynamicDelegateCount = 0;
            }
        }

        private static int CountFunctions(CompileSession compileSession)
        {
            var modules = compileSession.Modules;
            var count = 0;
            for (var moduleIndex = 0; moduleIndex < modules.Length; moduleIndex++)
            {
                count += modules[moduleIndex].Functions.Count;
            }

            return count;
        }

        private readonly struct PendingDynamicDelegate
        {
            public PendingDynamicDelegate(int id, DynamicMethod method, FunctionCallConvention convention, NativeEntry nativeEntry)
            {
                Id = id;
                Method = method;
                Convention = convention;
                NativeEntry = nativeEntry;
            }

            public NativeEntry NativeEntry { get; }
            public int Id { get; }
            public DynamicMethod Method { get; }
            public FunctionCallConvention Convention { get; }
        }
    }
}
