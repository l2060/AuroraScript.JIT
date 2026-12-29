
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Analysis;
using AuroraScript.Compiler.Backend.Binding;
using AuroraScript.Compiler.Backend.Builders;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Compiler.Backend.Traversal;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Interop;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Runtime.Types;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace AuroraScript.Compiler.Backend.Emission
{
    internal sealed class NativeEntry(MethodInfo method, DirectParameterType[] parameterTypes,
        StackValueKind returnKind, Type callableDelegateType)
    {
        public Type CallableDelegateType { get; } = callableDelegateType;
        public MethodInfo Method { get; } = method;
        public DirectParameterType[] ParameterTypes { get; } = parameterTypes;
        public StackValueKind ReturnKind { get; } = returnKind;
    }

    internal enum StackValueKind : byte
    {
        Void,
        Datum,
        Int32,
        UInt32,
        Int64,
        UInt64,
        Number,
        NumberInt64,
        Boolean,
        String,
        Object,
        NativeObject,
        // Packed wrappers and buffers each occupy a contiguous range.
        Int32Array,
        Int8Array,
        Float32Array,
        Float64Array,
        BooleanArray,
        UInt8Array,
        Int16Array,
        UInt16Array,
        UInt32Array,
        Int64Array,
        UInt64Array,
        Int32Buffer,
        Int8Buffer,
        Float32Buffer,
        Float64Buffer,
        BooleanBuffer,
        UInt8Buffer,
        Int16Buffer,
        UInt16Buffer,
        UInt32Buffer,
        Int64Buffer,
        UInt64Buffer,
        // No consumer preference. Never describes an actual IL stack value.
        Any
    }

    /// <summary>
    /// Emits typed locals and native primitive CIL. Dynamic values are created only
    /// when an expression crosses a dynamic runtime boundary.
    /// </summary>
    internal sealed partial class TypedCilEmitter
    {
        private static readonly Type[][] s_fastParameters =
        [
            [typeof(ScriptContext)],
            [typeof(ScriptContext), typeof(ScriptDatum)],
            [typeof(ScriptContext), typeof(ScriptDatum), typeof(ScriptDatum)],
            [typeof(ScriptContext), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum)],
            [typeof(ScriptContext), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum)],
            [typeof(ScriptContext), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum)],
            [typeof(ScriptContext), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum)],
            [typeof(ScriptContext), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptDatum)]
        ];

        private readonly EmissionSession _session;
        private readonly IEmissionObserver _observer;
        private readonly ModulePlan _module;
        private readonly PreparedMethod[] _methods;
        private readonly PreparedDirectMethod[] _directMethods;
        private readonly Stack<LoopTarget> _breakLabels = new();
        private readonly Stack<LoopTarget> _continueLabels = new();
        private FunctionPlan _function;
        private TypedFunctionCode _code;
        private ILGenerator _il;
        private LocalBuilder[] _locals;
        private LocalBuilder[] _integerReadLocals;
        private LocalBuilder[] _parameterNumbers;
        private LocalBuilder[] _parameterNumberValid;
        private LocalBuilder[] _parameterBooleans;
        private int _localCount;
        private bool _prepared;
        private bool _directMode;
        private StackValueKind _methodReturnKind;
        private HostNativeObjectDescriptor _methodNativeReturn;
        private DirectParameterType[] _directParameterTypes;
        private TypedModuleCode _moduleCode;
        private Label _returnLabel;
        private LocalBuilder _returnValue;
        private int _protectedRegionDepth;
        private LocalBuilder _caughtStack;
        private int _finallyDepth;
        private bool _usesReturnEpilogue;
        private bool _handlesFinallyReturn;
        private Dictionary<int, int> _capturedLocalBySlot;
        private LocalBuilder _capturedUpvalues;
        private LocalBuilder _contextUpvalues;
        private LocalBuilder _inlineArguments;
        private bool _hasArgumentBufferCleanup;
        private List<(LocalBuilder Arguments, LocalBuilder Count)> _argumentBuffers;
        private string _typedDocumentPath;

        public TypedCilEmitter(EmissionSession session, ModulePlan module)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _observer = session.Options.EmissionObserver;
            _module = module ?? throw new ArgumentNullException(nameof(module));
            _methods = new PreparedMethod[module.Functions.Count];
            _directMethods = new PreparedDirectMethod[module.Functions.Count];
        }

        public void Prepare()
        {
            if (_prepared) return;
            _prepared = true;

            if (_session.CollectDiagnostics)
            {
                return;
            }

            _moduleCode = TypedModuleCode.Build(
                _module,
                _session.CompileSession.HostExports,
                _session.CallableReturns);
            PrepareDirectMethods();
            for (var i = 0; i < _module.Functions.Count; i++)
            {
                var function = _module.Functions[i];
                if (function.Method != null) continue;
                if (function.IsNativeDeclared)
                {
                    if (!HasDirectMethod(function.Id))
                    {
                        throw new AuroraCompilationException(
                            AuroraCompilationStage.Emission,
                            function.Declaration,
                            $"Native function '{function.Name}' cannot be emitted with a native signature.");
                    }

                    ref var native = ref _directMethods[function.ModuleIndex];
                    var nativeName = string.IsNullOrEmpty(function.Name)
                        ? "lambda_" + function.Id.Value
                        : function.Name;
                    var (shell, shellIl) = _session.Builder.DefineMethod(
                        _module.Source.FullPath,
                        nativeName + "$typed",
                        typeof(ScriptDatum),
                        AbstractCILBuilder.ScriptParameters);
                    EmitNativeDatumShell(shellIl, native.Entry, function);
                    function.CallConvention = FunctionCallConvention.Span;
                    function.Method = shell;
                    function.DynamicDelegateId = 0;
                    continue;
                }
                var code = _moduleCode.GetGeneric(function.Id);
                if (!TypedSubsetValidator.CanEmit(code, directMode: false)) continue;

                var convention = SelectConvention(function);
                var name = string.IsNullOrEmpty(function.Name)
                    ? "lambda_" + function.Id.Value
                    : function.Name;
                var methodName = convention == FunctionCallConvention.Span || !function.IsDirectCallCandidate
                    ? name + "$typed"
                    : name + "$typed" + GetFastArity(convention);
                var (method, il) = _session.Builder.DefineMethod(
                    _module.Source.FullPath,
                    methodName,
                    typeof(ScriptDatum),
                    GetParameterTypes(convention));

                function.CallConvention = convention;
                function.Method = method;
                function.DynamicDelegateId = 0;
                _methods[function.ModuleIndex] = new PreparedMethod(method, il, convention, code);
            }

            EmitDirectMethods();
        }

        private static Type GetDeclaredNumericType(string name) =>
            name == "float32" ? typeof(float) : NarrowIntegerInfo.For(name)?.ClrType;

        private void PrepareDirectMethods()
        {
            for (var i = 0; i < _module.Functions.Count; i++)
            {
                var function = _module.Functions[i];
                if (!function.IsDirectCallCandidate || function.HasRestParameter ||
                    (function.HasDefaultParameters &&
                        !function.IsNativeDeclared))
                {
                    continue;
                }

                var code = _moduleCode.GetDirect(function.Id);
                if (code == null ||
                    code.ReturnType == FlowValueType.None ||
                    (FlowValueTypeFacts.ContainsPackedArray(code.ReturnType) &&
                        !(function.IsNativeDeclared && FlowValueTypeFacts.IsPackedArray(code.ReturnType))) ||
                    (function.BodyFallthrough == Fallthrough.Normal &&
                        !TypeReferenceFacts.IsVoid(function.Declaration.ReturnType)))
                {
                    continue;
                }

                System.Diagnostics.Debug.Assert(function.IsNativeDeclared || function.CallableType != null || function.IsLambda);
                if (!TypedSubsetValidator.CanEmit(code, directMode: true)) continue;
                var callable = function.CallableType == null ? null : GetCallablePlan(function.CallableType, function.CallableTypeModule);
                var parameterTypes = callable?.ParameterTypes ?? (DirectParameterType[])_moduleCode.GetDirectParameters(function.Id).Clone();
                var nativeParameters = new Type[parameterTypes.Length + 1];
                nativeParameters[0] = typeof(ScriptContext);
                for (var parameterIndex = 0; parameterIndex < parameterTypes.Length; parameterIndex++)
                {
                    if (callable == null)
                        parameterTypes[parameterIndex] = WithNativeObjectParameter(
                            parameterTypes[parameterIndex], function.Declaration.Parameters[parameterIndex]);
                    // Keep the declared width in the exported signature. A separately
                    // compiled caller reconstructs its checks from this CLR method.
                    var contract = (function.CallableType?.Parameters ?? function.Declaration.Parameters)[parameterIndex].DeclaredType;
                    nativeParameters[parameterIndex + 1] = GetDeclaredNumericType(contract?.Name)
                        ?? GetNativeParameterType(parameterTypes[parameterIndex]);
                }

                var name = string.IsNullOrEmpty(function.Name)
                    ? "lambda_" + function.Id.Value
                    : function.Name;
                var resultType = callable?.ReturnType.Type ?? code.ReturnType;
                var returnsVoid = TypeReferenceFacts.IsVoid(function.Declaration.ReturnType);
                TypeReferenceFacts.TryGetNativeObject(
                    _session.CompileSession.HostExports,
                    function.Declaration.ReturnType,
                    out var nativeReturn);
                var returnKind = returnsVoid ? StackValueKind.Void
                    : FlowValueTypeFacts.IsPackedArray(resultType) ? TypedRuntimeMetadata.PackedArray(resultType).BufferKind
                    : GetCallableReturnKind(new DirectParameterType(resultType, nativeObject: nativeReturn));
                var resultContract = function.CallableType?.ReturnType ?? function.Declaration.ReturnType;
                var returnType = nativeReturn?.ClrType ?? GetDeclaredNumericType(resultContract?.Name)
                    ?? GetStackClrType(returnKind);
                var native = _session.Builder.DefineMethod(
                    _module.Source.FullPath,
                    name + "$native",
                    returnType,
                    nativeParameters,
                    aggressiveInlining: true);
                var callableDelegateType = callable == null ? null : callable.DelegateType ?? typeof(Delegate);
                var entry = new NativeEntry(native.Method, parameterTypes, returnKind, callableDelegateType);
                _directMethods[function.ModuleIndex] = new PreparedDirectMethod(entry, native.IL, code, nativeReturn);
                if (function.IsNativeDeclared || callable != null) function.NativeEntry = entry;
            }
        }

        private bool HasDirectMethod(FunctionId function)
        {
            var index = _module.GetFunctionIndex(function);
            return index >= 0 && _directMethods[index].IsDefined;
        }


        private void EmitNativeDatumShell(
            ILGenerator il,
            NativeEntry native,
            FunctionPlan function)
        {
            il.Emit(OpCodes.Ldarg_0);
            for (var i = 0; i < native.ParameterTypes.Length; i++)
            {
                if (_session.Options.Optimization.StackTrace || _session.Options.Optimization.Level == OptimizeOptions.Debug)
                {
                    var line = function.Declaration.Parameters[i].Range.StartLine;
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I8, ((long)_module.PathHash & 0xffffffffL) | ((long)line << 32));
                    il.Emit(OpCodes.Stfld, TypedRuntimeMetadata.ContextLocation);
                }
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4, i);
                var defaultValue =
                    function.Declaration.Parameters[i].Initializer;
                if (defaultValue == null)
                {
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetArgument);
                }
                else
                {
                    ClosureMaterializer.EmitNativeDefaultDatum(_session, il, defaultValue);
                    il.Emit(
                        OpCodes.Call,
                        TypedRuntimeMetadata.GetArgumentOrDefault);
                }

                var parameter = native.ParameterTypes[i];
                // The external shell accepts untrusted arguments. Direct CIL calls
                // already prove script type compatibility before calling the body.
                if (function.Declaration.Parameters[i].DeclaredType?.Declaration is TypeDeclaration shape)
                {
                    var previous = _il;
                    _il = il;
                    EmitStructuralCheck(shape);
                    _il = previous;
                }
                else if (GetNativeParameterType(parameter) != typeof(ScriptDatum))
                    EmitCheckedNativeValue(il, function.Declaration.Parameters[i].DeclaredType, parameter);
            }

            il.Emit(OpCodes.Call, native.Method);
            if (native.ReturnKind == StackValueKind.Void)
                il.Emit(OpCodes.Ldsfld, TypedRuntimeMetadata.DatumNull);
            else
                ConvertToDatum(il, native.ReturnKind);
            il.Emit(OpCodes.Ret);
        }

        private StackValueKind EmitCheckedNativeValue(ILGenerator il, TypeReference declared,
            DirectParameterType parameter, ModuleDeclaration scope = null, bool keepPackedDatum = false)
        {
            if (declared?.Name == "float32")
            {
                il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckFloat32Value);
                return StackValueKind.Number;
            }
            if (NarrowIntegerInfo.For(declared?.Name) is { } narrow)
            {
                il.Emit(OpCodes.Call, narrow.Read);
                return StackValueKind.Int32;
            }
            if (declared != null && !parameter.IsCoercion &&
                TypedRuntimeMetadata.GetScalarCheck(parameter.Type) is { } scalarCheck)
            {
                il.Emit(OpCodes.Call, scalarCheck);
                return GetScalarStackKind(parameter.Type);
            }

            if (!keepPackedDatum && parameter.NativeObject == null && FlowValueTypeFacts.IsPackedArray(parameter.Type))
            {
                il.Emit(OpCodes.Call, GetPackedToStorageMethod(parameter.Type, typeof(ScriptDatum)));
                return TypedRuntimeMetadata.PackedArray(parameter.Type).BufferKind;
            }

            // Native extractors validate both the value and its representation.
            if (declared != null && (parameter.NativeObject == null ||
                parameter.NativeObject.ClrType != typeof(ScriptArray) && FlowValueTypeFacts.IsCheckedTypeName(declared.Name)))
            {
                var previous = _il;
                _il = il;
                try { EmitDatumBoundary(declared, scope); }
                finally { _il = previous; }
            }
            if (keepPackedDatum && parameter.NativeObject == null && FlowValueTypeFacts.IsPackedArray(parameter.Type))
                return StackValueKind.Datum;
            EmitDatumToNativeParameter(il, parameter);
            return GetCallableReturnKind(parameter);
        }

        private void EmitDatumToNativeParameter(
            ILGenerator il,
            DirectParameterType parameter)
        {
            // Weak arguments require the same conversion as a direct call.
            // Reading the numeric/boolean payload only works for checked values.
            if (parameter.Coercion is NativeCoercionKind.ArithmeticNumber or NativeCoercionKind.Boolean)
            {
                il.Emit(OpCodes.Call, parameter.Coercion == NativeCoercionKind.Boolean
                    ? TypedRuntimeMetadata.ToBooleanDatum : TypedRuntimeMetadata.ToArithmeticNumber);
                return;
            }
            if (parameter.NativeObject is { } native)
            {
                EmitArgumentCheck(il, _session.GetNativeExtractor(native.ClrType));
                return;
            }
            var type = parameter.Type;
            if (type == FlowValueType.Int32)
            {
                il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                if (parameter.IsInt32Coercion) il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToInt32Bits);
                else il.Emit(OpCodes.Conv_I4);
                return;
            }
            if (type == FlowValueType.UInt32)
            {
                il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                il.Emit(OpCodes.Conv_U4);
                return;
            }
            if (type is FlowValueType.Int64 or FlowValueType.UInt64 or FlowValueType.Number or FlowValueType.Boolean)
            {
                var datum = il.DeclareLocal(typeof(ScriptDatum));
                il.Emit(OpCodes.Stloc, datum);
                EmitScalarDatumGetter(il, type, datum);
                return;
            }
            if (type == FlowValueType.String)
            {
                il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetStringValue);
                return;
            }

            if (FlowValueTypeFacts.IsPackedArray(type))
            {
                il.Emit(
                    OpCodes.Call,
                    GetPackedToStorageMethod(type, typeof(ScriptDatum)));
                return;
            }

            // Object, custom shapes, and untyped slots intentionally
            // remain ScriptDatum in a mixed native signature.
        }

        private void EmitDirectMethods()
        {
            _directModuleState = new bool[_directMethods.Length];
            _directModuleStateCalls = new List<FunctionId>[_directMethods.Length];
            for (var i = 0; i < _directMethods.Length; i++)
            {
                ref var direct = ref _directMethods[i];
                if (!direct.IsDefined || direct.Emitted) continue;
                var function = direct.Code.Function;
                BeginModuleStateTracking(i);
                EmitMethodBody(
                    function,
                    direct.Code,
                    direct.IL,
                    FunctionCallConvention.Span,
                    directMode: true,
                    direct.Entry.ParameterTypes,
                    direct.Entry.ReturnKind,
                    direct.NativeReturn,
                    out _);
                EndModuleStateTracking(i);
                direct.Emitted = true;
            }

            PublishNativeEntryModuleState();
        }

        public bool TryEmit(FunctionPlan function, out MethodInfo method, out int localCount)
        {
            method = null;
            localCount = 0;
            if (!_prepared) Prepare();
            if (function == null || _module.GetFunctionIndex(function.Id) < 0) return false;
            if (function.IsNativeDeclared && function.Method != null)
            {
                method = function.Method;
                return true;
            }

            ref var prepared = ref _methods[function.ModuleIndex];
            if (!prepared.IsDefined || prepared.Emitted) return false;
            prepared.Emitted = true;

            EmitMethodBody(
                function,
                prepared.Code,
                prepared.IL,
                prepared.Convention,
                directMode: false,
                directParameterTypes: null,
                StackValueKind.Datum,
                nativeReturn: null,
                out localCount);
            method = prepared.Method;
            return true;
        }

        private void EmitMethodBody(
            FunctionPlan function,
            TypedFunctionCode code,
            ILGenerator il,
            FunctionCallConvention convention,
            bool directMode,
            DirectParameterType[] directParameterTypes,
            StackValueKind returnKind,
            HostNativeObjectDescriptor nativeReturn,
            out int localCount,
            Action emitBody = null)
        {
            _observer?.Function(_module, function, code, directMode);
            _function = function;
            _code = code;
            _il = il;
            _directMode = directMode;
            _directParameterTypes = directParameterTypes;
            _methodReturnKind = returnKind;
            _methodNativeReturn = nativeReturn;
            _localCount = 0;
            _capturedLocalBySlot = BuildCapturedLocalMap(function);
            _locals = DeclareLocals();
            try
            {
                var body = function.Declaration.Body as Statement;
                _handlesFinallyReturn = function.HasReturnInFinally;
                _hasArgumentBufferCleanup = NeedsArgumentBufferCleanup();
                _argumentBuffers = _hasArgumentBufferCleanup
                    ? new List<(LocalBuilder Arguments, LocalBuilder Count)>()
                    : null;
                _usesReturnEpilogue = _handlesFinallyReturn ||
                    _hasArgumentBufferCleanup ||
                    function.HasProtectedRegion;
                if (_usesReturnEpilogue)
                {
                    _returnLabel = _il.DefineLabel();
                    if (returnKind != StackValueKind.Void)
                    {
                        _returnValue = DeclareLocal(nativeReturn?.ClrType ?? GetStackClrType(returnKind));
                    }
                }
                if (_handlesFinallyReturn)
                {
                    _il.BeginExceptionBlock();
                    _protectedRegionDepth++;
                }
                if (_hasArgumentBufferCleanup)
                {
                    _il.BeginExceptionBlock();
                    _protectedRegionDepth++;
                }
                // A closure's first read may be in a branch that never executes.
                if (function.UpvalueSlots.Length != 0)
                {
                    _contextUpvalues = DeclareLocal(typeof(Upvalue[]));
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldfld, TypedRuntimeMetadata.ContextUpvalues);
                    _il.Emit(OpCodes.Stloc, _contextUpvalues);
                }
                if (directMode) InitializeDirectParameters();
                else
                {
                    InitializeCapturedLocals();
                    _session.Builder.SetDebuggerMetadata(
                        function.Method,
                        CreateDebuggerMetadata(function, convention));
                    InitializeParameters(convention);
                }
                InitializeContextLocals();
                if (emitBody != null) emitBody();
                else EmitStatement(body);
                if (emitBody == null && !_usesReturnEpilogue &&
                    body is BlockStatement { Statements: [.., ReturnStatement] })
                {
                    localCount = _localCount;
                    return;
                }
                if (function.Declaration.ReturnType != null && function.BodyFallthrough != Fallthrough.Never)
                    EmitReturnValue(null);
                else if (returnKind is StackValueKind.Int32 or StackValueKind.UInt32 or
                    StackValueKind.Boolean) _il.Emit(OpCodes.Ldc_I4_0);
                else if (returnKind is StackValueKind.Int64 or StackValueKind.UInt64)
                    _il.Emit(OpCodes.Ldc_I8, 0L);
                else if (returnKind == StackValueKind.Number) _il.Emit(OpCodes.Ldc_R8, double.NaN);
                else if (returnKind == StackValueKind.String || IsPackedStackKind(returnKind)) _il.Emit(OpCodes.Ldnull);
                else if (returnKind is StackValueKind.Object or StackValueKind.NativeObject && nativeReturn != null) _il.Emit(OpCodes.Ldnull);
                else if (returnKind != StackValueKind.Void) EmitNull();
                if (_usesReturnEpilogue &&
                    returnKind != StackValueKind.Void)
                {
                    _il.Emit(OpCodes.Stloc, _returnValue);
                }
                if (_hasArgumentBufferCleanup)
                {
                    _protectedRegionDepth--;
                    _il.BeginFinallyBlock();
                    for (var i = 0; i < _argumentBuffers.Count; i++)
                    {
                        _il.Emit(OpCodes.Ldloc, _argumentBuffers[i].Arguments);
                        _il.Emit(OpCodes.Ldloc, _argumentBuffers[i].Count);
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ReturnArguments);
                    }
                    _il.EndExceptionBlock();
                }
                if (_handlesFinallyReturn)
                {
                    _il.Emit(OpCodes.Leave, _returnLabel);
                    _protectedRegionDepth--;
                    _il.BeginCatchBlock(TypedRuntimeMetadata.ReturnSignalType);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetReturnValue);
                    if (returnKind == StackValueKind.Void)
                    {
                        _il.Emit(OpCodes.Pop);
                    }
                    else
                    {
                        ConvertReturnStack(StackValueKind.Datum);
                        _il.Emit(OpCodes.Stloc, _returnValue);
                    }
                    _il.EndExceptionBlock();
                    _il.MarkLabel(_returnLabel);
                    if (returnKind != StackValueKind.Void)
                    {
                        _il.Emit(OpCodes.Ldloc, _returnValue);
                    }
                }
                else if (_usesReturnEpilogue)
                {
                    _il.MarkLabel(_returnLabel);
                    if (returnKind != StackValueKind.Void)
                    {
                        _il.Emit(OpCodes.Ldloc, _returnValue);
                    }
                }
                _il.Emit(OpCodes.Ret);
                localCount = _localCount;
            }
            finally
            {
                _function = null;
                _code = null;
                _il = null;
                _locals = null;
                _integerReadLocals = null;
                _modulePositions?.Clear();
                _parameterNumbers = null;
                _parameterNumberValid = null;
                _parameterBooleans = null;
                _directParameterTypes = null;
                _directMode = false;
                _returnValue = null;
                _protectedRegionDepth = 0;
                _finallyDepth = 0;
                _usesReturnEpilogue = false;
                _handlesFinallyReturn = false;
                _capturedLocalBySlot = null;
                _capturedUpvalues = null;
                _contextUpvalues = null;
                _inlineArguments = null;
                _hasArgumentBufferCleanup = false;
                _argumentBuffers = null;
                _typedDocumentPath = null;
                _methodReturnKind = StackValueKind.Datum;
                _methodNativeReturn = null;
                _breakLabels.Clear();
                _continueLabels.Clear();
            }
        }

        private LocalBuilder[] DeclareLocals()
        {
            var result = new LocalBuilder[_function.LocalSlots.Length];
            if (result.Length == 0) return result;
            Span<LocalUses> uses = result.Length <= 256 ? stackalloc LocalUses[result.Length] : new LocalUses[result.Length];
            uses.Clear();
            CollectLocalUses(uses);
            // Only generic dynamic slots can use these conversion caches.
            ParameterCacheCollector caches = null;
            if (!_directMode && Array.IndexOf(_code.LocalTypes, FlowValueType.Dynamic) >= 0)
            {
                caches = new ParameterCacheCollector(_module, _code, _directMethods);
                caches.Visit(_function.Declaration?.Body);
            }
            for (var i = 0; i < result.Length; i++)
            {
                var nativeObject = _capturedLocalBySlot == null ||
                    !_capturedLocalBySlot.ContainsKey(i)
                        ? _code.GetLocalNativeObjectType(_function.LocalSlots[i].Id)
                        : null;
                var type = _code.NumericArrays?.TryGetValue(i, out var element) == true
                    ? NumericList.For(element).Storage
                    : uses[i].Datum && !uses[i].Other && CanForwardLocal(_function.LocalSlots[i])
                    ? typeof(ScriptDatum)
                    : nativeObject?.ClrType
                    ?? (_code.LocalTypes[i] switch
                        {
                            FlowValueType.Int32 => typeof(int),
                            FlowValueType.UInt32 => typeof(uint),
                            FlowValueType.Int64 => typeof(long),
                            FlowValueType.UInt64 => typeof(ulong),
                            FlowValueType.Number => _code.UsesWideIntegerStorage(new LocalSlotId(i)) ? typeof(long) : typeof(double),
                            FlowValueType.Boolean => typeof(bool),
                            FlowValueType.String => typeof(string),
                            var packed when FlowValueTypeFacts.IsPackedArray(packed) => GetPackedLocalClrType(packed),
                            _ => typeof(ScriptDatum),
                        });
                result[i] = DeclareLocal(type);
                _session.Builder.SetLocalSymInfo(result[i], _function.LocalSlots[i].Name);
                if (caches == null || _code.LocalTypes[i] != FlowValueType.Dynamic ||
                    _capturedLocalBySlot?.ContainsKey(i) == true) continue;

                if (caches.NumericUses[i] >= (_function.LocalSlots[i].IsParameter ? 1 : 2))
                {
                    (_parameterNumbers ??= new LocalBuilder[result.Length])[i] = DeclareLocal(typeof(double));
                    (_parameterNumberValid ??= new LocalBuilder[result.Length])[i] = DeclareLocal(typeof(bool));
                }
                if (caches.BooleanUses[i] && _code.WrittenLocals[i] == LocalWriteKind.None)
                    (_parameterBooleans ??= new LocalBuilder[result.Length])[i] = DeclareLocal(typeof(bool));
            }
            for (var i = 0; i < result.Length; i++)
                if (uses[i].IntegerReads > 1 && result[i].LocalType != typeof(ScriptDatum) && !TryGetCapturedIndex(new LocalSlotId(i), out _))
                    (_integerReadLocals ??= new LocalBuilder[result.Length])[i] = DeclareLocal(typeof(int));
            return result;
        }

        private struct LocalUses
        {
            public int CopySourcePlusOne;
            public byte IntegerReads;
            public bool Datum;
            public bool Other;
        }

        // Select storage only after inference. A forwarding local retains its
        // logical contract even when all of its readers accept a checked datum.
        private bool CanForwardLocal(LocalSlot slot)
        {
            if (_function.IsModuleInitializer ||
                TryGetCapturedIndex(slot.Id, out _) || _code.UsesWideIntegerStorage(slot.Id) ||
                slot.Declaration is not VariableDeclaration { Pattern: null } variable) return false;
            var writes = _code.WrittenLocals[slot.Id.Value];
            if (writes == LocalWriteKind.Other || writes != LocalWriteKind.None && variable.DeclaredType == null)
                return false;
            if (slot.IsParameter) return !_directMode && variable.DeclaredType != null;
            return variable.Initializer != null && (variable.DeclaredType != null ||
                variable.Initializer is NameExpression or CheckExpression or GetPropertyExpression or GetElementExpression or NewExpression);
        }

        private void CollectLocalUses(Span<LocalUses> uses)
        {
            foreach (var pair in _code.Expressions.Entries)
            {
                if (pair.Key is not NameExpression name) continue;
                var binding = _code.GetName(name);
                if (!binding.IsLocal) continue;
                ref var use = ref uses[binding.Local.Value];
                if (use.IntegerReads < 2 && pair.Value.Type == FlowValueType.Int32 &&
                    _code.GetLocalType(binding.Local) == FlowValueType.Number &&
                    !(name.Parent is AssignmentExpression assignment && ReferenceEquals(assignment.Left, name)) &&
                    !(name.Parent is UnaryExpression mutation &&
                        (mutation.Operator == Operator.PreIncrement || mutation.Operator == Operator.PostIncrement ||
                            mutation.Operator == Operator.PreDecrement || mutation.Operator == Operator.PostDecrement)))
                    use.IntegerReads++;
                if (use.Other || name.Parent is AssignmentExpression store && store.Left == name) continue;
                AstNode read = name;
                while (read.Parent is GroupExpression { Expressions.Count: 1 } group) read = group;
                if (read.Parent is VariableDeclaration { Pattern: null } declaration &&
                    declaration is not ParameterDeclaration && declaration.Initializer == name &&
                    _code.GetDeclarationSlot(declaration) is { IsValid: true } destination &&
                    destination.Value > binding.Local.Value)
                {
                    uses[destination.Value].CopySourcePlusOne = binding.Local.Value + 1;
                    continue;
                }
                if (ConsumesDatum(read)) use.Datum = true;
                else use.Other = true;
            }

            // A simple copy can only refer to an earlier slot. Propagate its
            // consumers backwards once, stopping at mixed-use locals.
            for (var i = uses.Length - 1; i >= 0; i--)
            {
                var source = uses[i].CopySourcePlusOne - 1;
                if (source < 0) continue;
                if (uses[i].Datum && !uses[i].Other && CanForwardLocal(_function.LocalSlots[i]))
                    uses[source].Datum = true;
                else uses[source].Other = true;
            }
        }

        private bool ConsumesDatum(AstNode read)
        {
            switch (read.Parent)
            {
                case ArrayLiteralExpression or MapKeyValueExpression:
                    return true;
                case ReturnStatement:
                    return _methodReturnKind == StackValueKind.Datum;
                case AssignmentExpression { Left: NameExpression target } assignment when assignment.Right == read:
                    var binding = _code.GetName(target);
                    return !binding.IsLocal || _code.GetLocalType(binding.Local) == FlowValueType.Dynamic ||
                        TryGetCapturedIndex(binding.Local, out _);
                case SetPropertyExpression property when property.Value == read:
                    return _code.GetNativeObjectType(property.Object) == null && !_code.TryGetClrMember(property, out _);
                case SetElementExpression element when element.Value == read:
                    return !FlowValueTypeFacts.IsPackedArray(_code.GetExpressionType(element.Object)) &&
                        !TryGetNativeIndexer(element.Object, element.Index, out _);
                case FunctionCallExpression { Target: GetPropertyExpression } call
                    when _code.TryGetHostCall(call, out var export) && export != null:
                    if (export.TakesDatumSpan) return true;
                    for (var i = 0; i < export.ParameterKinds.Length && i < call.Arguments.Count; i++)
                        if (call.Arguments[i] == read)
                            return export.ParameterKinds[i] == AuroraExportValueKind.Datum;
                    return false;
                case FunctionCallExpression { Target: NameExpression } call when call.Target != read:
                    if (TryGetNativeCall(call, out _, out var entry))
                    {
                        // A mixed direct signature can still forward individual
                        // arguments as data, including script object contracts.
                        for (int i = 0; i < entry.ParameterTypes.Length && i < call.Arguments.Count; i++)
                            if (call.Arguments[i] == read)
                                return GetNativeParameterType(entry.ParameterTypes[i]) == typeof(ScriptDatum);
                        return false;
                    }
                    return !_code.TryGetCallableType(_module, call.Target, out _, out _) &&
                        _code.TryGetHostCall(call, out var host) && host == null &&
                        !_code.TryGetClrCall(call, out _);
                default:
                    return false;
            }
        }

        private static Dictionary<int, int> BuildCapturedLocalMap(FunctionPlan function)
        {
            if (function.CapturedLocalSlots.Length == 0) return null;
            var result = new Dictionary<int, int>(function.CapturedLocalSlots.Length);
            for (var i = 0; i < function.CapturedLocalSlots.Length; i++)
            {
                var slot = function.CapturedLocalSlots[i];
                if (slot.SourceLocal.IsValid) result[slot.SourceLocal.Value] = slot.Id.Value;
            }
            return result;
        }

        private bool TryGetCapturedIndex(LocalSlotId slot, out int index)
        {
            if (slot.IsValid && _capturedLocalBySlot != null &&
                _capturedLocalBySlot.TryGetValue(slot.Value, out index))
            {
                return true;
            }
            index = -1;
            return false;
        }

        private void InitializeCapturedLocals()
        {
            if (_function.CapturedLocalSlots.Length == 0) return;
            _capturedUpvalues = DeclareLocal(typeof(Upvalue[]));
            EmitInt32(_function.CapturedLocalSlots.Length);
            _il.Emit(OpCodes.Newarr, typeof(Upvalue));
            _il.Emit(OpCodes.Stloc, _capturedUpvalues);
            for (var i = 0; i < _function.CapturedLocalSlots.Length; i++)
            {
                var slot = _function.CapturedLocalSlots[i].SourceLocal;
                var declaration = _function.LocalSlots[slot.Value].Declaration;
                if (declaration.Parent is not IsExpression && declaration is not VariableDeclaration { IsConst: true, Parent: ForInStatement })
                    InitializeCapturedCell(i);
            }
        }

        private void InitializeCapturedCell(int index)
        {
            _il.Emit(OpCodes.Ldloc, _capturedUpvalues);
            EmitInt32(index);
            _il.Emit(OpCodes.Newobj, TypedRuntimeMetadata.UpvalueConstructor);
            _il.Emit(OpCodes.Stelem_Ref);
        }

        private void InitializeBlockCapturedLocals(BlockStatement block)
        {
            if (_capturedLocalBySlot == null || ReferenceEquals(block, _function.Declaration.Body)) return;
            for (var i = 0; i < _function.LocalSlots.Length; i++)
            {
                var local = _function.LocalSlots[i];
                if (!ReferenceEquals(local.Declaration?.Parent, block) &&
                    !ReferenceEquals(local.Declaration, block))
                {
                    continue;
                }
                if (TryGetCapturedIndex(local.Id, out var captured)) InitializeCapturedCell(captured);
            }
        }

        private void EmitLoadCapturedCell(int index)
        {
            _il.Emit(OpCodes.Ldloc, _capturedUpvalues);
            EmitInt32(index);
            _il.Emit(OpCodes.Ldelem_Ref);
        }

        private void EmitLoadContextCell(int index)
        {
            _il.Emit(OpCodes.Ldloc, _contextUpvalues);
            EmitInt32(index);
            _il.Emit(OpCodes.Ldelem_Ref);
        }

        private void EmitLoadLocal(LocalSlotId slot)
        {
            if (TryGetCapturedIndex(slot, out var captured))
            {
                EmitLoadCapturedCell(captured);
                _il.Emit(OpCodes.Ldfld, TypedRuntimeMetadata.UpvalueValue);
                return;
            }
            _il.Emit(OpCodes.Ldloc, _locals[slot.Value]);
        }

        private void EmitStoreLocalFromStack(LocalSlotId slot)
        {
            if (_integerReadLocals?[slot.Value] != null || _code.UsesWideIntegerStorage(slot))
            {
                EmitStoreNumberLocal(slot, GetLocalStackKind(slot));
                return;
            }
            if (TryGetCapturedIndex(slot, out var captured))
            {
                var value = DeclareLocal(typeof(ScriptDatum));
                _il.Emit(OpCodes.Stloc, value);
                EmitLoadCapturedCell(captured);
                _il.Emit(OpCodes.Ldloc, value);
                _il.Emit(OpCodes.Stfld, TypedRuntimeMetadata.UpvalueValue);
                return;
            }
            if (HasNumericCache(slot))
            {
                var value = DeclareLocal(typeof(ScriptDatum));
                _il.Emit(OpCodes.Stloc, value);
                _il.Emit(OpCodes.Ldloc, value);
                _il.Emit(OpCodes.Stloc, _locals[slot.Value]);
                UpdateNumericCache(slot, value);
                return;
            }
            _il.Emit(OpCodes.Stloc, _locals[slot.Value]);
        }

        private void EmitStoreNumberLocal(LocalSlotId slot, StackValueKind kind)
        {
            if (kind is not (StackValueKind.Number or StackValueKind.NumberInt64 or StackValueKind.Int32 or StackValueKind.UInt32))
            {
                ConvertStackToNumber(kind);
                kind = StackValueKind.Number;
            }
            // Keep both representations current on every write. The integer
            // view is read only where range analysis proves an exact int32;
            // other paths retain the original Number, including overflow/NaN.
            if (_integerReadLocals?[slot.Value] is { } integerView)
            {
                _il.Emit(OpCodes.Dup);
                if (kind == StackValueKind.NumberInt64) _il.Emit(OpCodes.Conv_I4);
                else ConvertStackToInt32(kind);
                _il.Emit(OpCodes.Stloc, integerView);
            }
            if (_code.UsesWideIntegerStorage(slot)) ConvertStackToIntegerNumber(kind);
            else ConvertStackToNumber(kind);
            _il.Emit(OpCodes.Stloc, _locals[slot.Value]);
        }

        private bool HasNumericCache(LocalSlotId slot)
        {
            return _parameterNumbers != null && slot.IsValid &&
                (uint)slot.Value < (uint)_parameterNumbers.Length &&
                _parameterNumbers[slot.Value] != null;
        }

        private void UpdateNumericCache(LocalSlotId slot, LocalBuilder value)
        {
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Ldloca, _parameterNumbers[slot.Value]);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.TryToNumber);
            _il.Emit(OpCodes.Stloc, _parameterNumberValid[slot.Value]);

            var numericReady = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _parameterNumberValid[slot.Value]);
            _il.Emit(OpCodes.Brtrue, numericReady);
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
            _il.Emit(OpCodes.Stloc, _parameterNumbers[slot.Value]);
            _il.MarkLabel(numericReady);
        }

        private void EmitLoadUpvalue(UpvalueSlotId slot)
        {
            EmitLoadContextCell(slot.Value);
            _il.Emit(OpCodes.Ldfld, TypedRuntimeMetadata.UpvalueValue);
        }

        private void EmitStoreUpvalue(UpvalueSlotId slot, LocalBuilder value)
        {
            EmitLoadContextCell(slot.Value);
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Stfld, TypedRuntimeMetadata.UpvalueValue);
        }

        // A nested block can replace a cell on re-entry. Only the complete,
        // ordered set of function-scope cells is stable for the whole call.
        private LocalBuilder SharedCells(FunctionPlan child)
        {
            var slots = child.UpvalueSlots;
            if (_capturedUpvalues == null || slots.Length != _function.CapturedLocalSlots.Length) return null;
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                if (slot.IsInherited || !slot.SourceFunction.Equals(_function.Id) ||
                    !slot.SourceLocal.Equals(_function.CapturedLocalSlots[i].SourceLocal)) return null;
                var local = _function.LocalSlots[slot.SourceLocal.Value];
                if (!local.IsParameter && local.Declaration?.Parent != _function.Declaration.Body) return null;
            }
            return _capturedUpvalues;
        }

        private void EmitClosureUpvalue(UpvalueSlot slot)
        {
            if (slot.IsInherited)
            {
                EmitLoadContextCell(slot.SourceUpvalue.Value);
                return;
            }
            if (TryGetCapturedIndex(slot.SourceLocal, out var captured))
            {
                EmitLoadCapturedCell(captured);
                return;
            }
            throw new NotSupportedException("Unresolved closure upvalue '" + slot.Name + "'.");
        }

        private void InitializeContextLocals()
        {
            for (var i = 0; i < _function.LocalSlots.Length; i++)
            {
                var slot = _function.LocalSlots[i];
                if (slot.Declaration is not ContextDeclaration)
                {
                    continue;
                }

                _il.Emit(OpCodes.Ldarg_0);
                var native = _code.GetLocalNativeObjectType(slot.Id);
                if (native != null)
                {
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ContextUserState);
                    _il.Emit(OpCodes.Castclass, native.ClrType);
                    if (_locals[i].LocalType == typeof(ScriptDatum))
                        ConvertToDatum(NativeReferenceKind(native));
                }
                else
                {
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetUserState);
                }
                EmitStoreLocalFromStack(slot.Id);
            }
        }

        private void InitializeDirectParameters()
        {
            for (var parameterIndex = 0; parameterIndex < _function.ParameterCount; parameterIndex++)
            {
                var slot = _function.LocalSlots[_function.FirstParameterSlot + parameterIndex];
                _il.Emit(
                    OpCodes.Ldarg,
                    parameterIndex + 1);
                var storageType = _locals[slot.Id.Value].LocalType;
                var argumentType = GetNativeParameterType(
                    _directParameterTypes[parameterIndex]);
                if (argumentType == typeof(ScriptDatum))
                {
                    if (slot.Declaration is ParameterDeclaration { DeclaredType: null } &&
                        (typeof(ScriptObject).IsAssignableFrom(storageType) || typeof(IAuroraNativeInstance).IsAssignableFrom(storageType)))
                        EmitArgumentCheck(_il, _session.GetNativeExtractor(storageType));
                    else
                        ConvertArgumentToLocalStorage(slot.Id);
                }
                else if (_function.CallableType != null && argumentType != storageType)
                {
                    var incoming = _directParameterTypes[parameterIndex];
                    var kind = FlowValueTypeFacts.IsPackedArray(incoming.Type)
                        ? TypedRuntimeMetadata.PackedArray(incoming.Type).BufferKind : GetCallableReturnKind(incoming);
                    ConvertBoundaryToLocal(slot.Id, kind);
                }
                EmitStoreLocalFromStack(slot.Id);
            }
        }

        private void ConvertArgumentToLocalStorage(LocalSlotId slot)
        {
            var declaredType = _function.LocalSlots[slot.Value].Declaration is
                ParameterDeclaration parameter
                    ? parameter.DeclaredType
                    : null;
            if (declaredType != null)
            {
                var kind = _directMode && _function.IsNativeDeclared && declaredType.Declaration is TypeDeclaration
                    ? StackValueKind.Datum : EmitDatumBoundaryValue(declaredType, GetLocalStackKind(slot), materializeCallable: false);
                ConvertBoundaryToLocal(slot, kind);
                return;
            }
            switch (_code.GetLocalType(slot))
            {
                case FlowValueType.Int32:
                    ConvertStackToInt32(StackValueKind.Datum);
                    return;
                case FlowValueType.UInt32:
                    ConvertStackToUInt32(StackValueKind.Datum);
                    return;
                case FlowValueType.Int64:
                    ConvertStackToInt64(StackValueKind.Datum);
                    return;
                case FlowValueType.UInt64:
                    ConvertStackToUInt64(StackValueKind.Datum);
                    return;
                case FlowValueType.Number:
                    ConvertStackToNumber(StackValueKind.Datum);
                    return;
                case FlowValueType.Boolean:
                    ConvertStackToBoolean(StackValueKind.Datum);
                    return;
                case FlowValueType.String:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumToString);
                    return;
            }
        }

        private void InitializeParameters(FunctionCallConvention convention)
        {
            for (var parameterIndex = 0; parameterIndex < _function.ParameterCount; parameterIndex++)
            {
                var slot = _function.LocalSlots[_function.FirstParameterSlot + parameterIndex];

                if (convention == FunctionCallConvention.Span)
                {
                    EmitSpanArgument(parameterIndex, _function.Declaration.Parameters[parameterIndex]);
                }
                else
                {
                    _il.Emit(OpCodes.Ldarg, parameterIndex + 1);
                }

                ConvertArgumentToLocalStorage(slot.Id);
                EmitStoreLocalFromStack(slot.Id);
                if (_parameterBooleans?[slot.Id.Value] != null)
                {
                    EmitLoadLocal(slot.Id);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToBooleanDatum);
                    _il.Emit(OpCodes.Stloc, _parameterBooleans[slot.Id.Value]);
                }
            }
        }

        private void EmitSpanArgument(int index, ParameterDeclaration parameter)
        {
            if (parameter.Initializer == null)
            {
                _il.Emit(OpCodes.Ldarg_1);
                EmitInt32(index);
                _il.Emit(OpCodes.Call, parameter.IsSpreadOperator ? TypedRuntimeMetadata.CollectRest : TypedRuntimeMetadata.GetArgument);
                return;
            }

            ValidateBoundary(parameter.Initializer, parameter.DeclaredType);
            var supplied = _il.DefineLabel();
            var done = _il.DefineLabel();
            _il.Emit(OpCodes.Ldarga_S, (byte)1);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ArgumentCount);
            EmitInt32(index);
            _il.Emit(OpCodes.Bgt, supplied);
            EmitDatum(parameter.Initializer);
            _il.Emit(OpCodes.Br, done);
            _il.MarkLabel(supplied);
            _il.Emit(OpCodes.Ldarg_1);
            EmitInt32(index);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetArgument);
            _il.MarkLabel(done);
        }

        private void EmitStatement(Statement statement)
        {
            if (statement is not null and not BlockStatement)
            {
                EmitLocation(statement);
                _session.Builder.MarkSequencePoint(statement.Range, _il);
            }
            switch (statement)
            {
                case null:
                    return;
                case BlockStatement block:
                    InitializeBlockCapturedLocals(block);
                    for (var i = 0; i < block.Functions.Count; i++) EmitFunctionDeclaration(block.Functions[i]);
                    for (var i = 0; i < block.Statements.Count; i++)
                        EmitStatement(block.Statements[i]);
                    return;
                case FunctionDeclaration function:
                    EmitFunctionDeclaration(function);
                    return;
                case VariableDeclaration variable:
                    EmitVariable(variable);
                    return;
                case ExpressionStatement expression:
                    EmitExpressionDiscarded(expression.Expression);
                    return;
                case ReturnStatement @return:
                    EmitReturnValue(@return.Expression);
                    if (!_usesReturnEpilogue)
                    {
                        _il.Emit(OpCodes.Ret);
                        return;
                    }
                    if (_finallyDepth != 0)
                    {
                        if (!_handlesFinallyReturn)
                        {
                            throw new NotSupportedException("Missing return handler for finally.");
                        }
                        if (_methodReturnKind == StackValueKind.Void)
                        {
                            EmitNull();
                        }
                        else
                        {
                            ConvertToDatum(_methodReturnKind);
                        }
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ReturnFromFinally);
                        return;
                    }
                    if (_methodReturnKind != StackValueKind.Void)
                    {
                        _il.Emit(OpCodes.Stloc, _returnValue);
                    }
                    _il.Emit(_protectedRegionDepth == 0 ? OpCodes.Br : OpCodes.Leave, _returnLabel);
                    return;
                case SyncStatement sync:
                    EmitSync(sync);
                    return;
                case SwitchStatement selection:
                    EmitSwitch(selection);
                    return;
                case IfStatement @if:
                    EmitIf(@if);
                    return;
                case WhileStatement @while:
                    EmitWhile(@while);
                    return;
                case ForStatement @for:
                    EmitFor(@for);
                    return;
                case ForInStatement forIn:
                    EmitForIn(forIn);
                    return;
                case TryStatement @try:
                    EmitTry(@try);
                    return;
                case ThrowStatement { Expression: null }:
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _caughtStack);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.RestoreExceptionStack);
                    _il.Emit(OpCodes.Rethrow);
                    return;
                case ThrowStatement @throw:
                    EmitDatumOrNull(@throw.Expression);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Throw);
                    return;
                case DeleteStatement delete:
                    EmitDelete(delete);
                    return;
                case BreakStatement:
                    EmitLoopTransfer(_breakLabels.Peek(), isContinue: false);
                    return;
                case ContinueStatement:
                    EmitLoopTransfer(_continueLabels.Peek(), isContinue: true);
                    return;
                case DebuggerStatement:
                    EmitDebugger();
                    return;
                default:
                    throw new NotSupportedException("Typed statement: " + statement.GetType().Name);
            }
        }

        private void EmitReturnValue(Expression expression)
        {
            if (_methodReturnKind == StackValueKind.Void)
            {
                if (expression != null)
                {
                    throw new InvalidOperationException(
                        "A native void function cannot return a value.");
                }
                return;
            }

            var returnReference = _function.Declaration?.ReturnType;
            if (returnReference != null && !TypeReferenceFacts.IsVoid(returnReference))
            {
                if (_methodNativeReturn != null && TypeReferenceFacts.TryGetNativeObject(
                    _session.CompileSession.HostExports, returnReference, out var nativeReturn) &&
                    ReferenceEquals(_methodNativeReturn, nativeReturn))
                {
                    ValidateBoundary(expression, returnReference);
                    if (expression == null) _il.Emit(OpCodes.Ldnull);
                    else EmitNativeObjectReference(expression, nativeReturn);
                }
                else ConvertReturnStack(EmitBoundary(expression, returnReference, _methodReturnKind));
                return;
            }
            if (_methodReturnKind == StackValueKind.Int32)
            {
                if (expression == null) _il.Emit(OpCodes.Ldc_I4_0);
                else EmitInt32Value(expression);
            }
            else if (_methodReturnKind == StackValueKind.UInt32)
            {
                if (expression == null) _il.Emit(OpCodes.Ldc_I4_0);
                else EmitUInt32Value(expression);
            }
            else if (_methodReturnKind == StackValueKind.Int64)
            {
                if (expression == null) _il.Emit(OpCodes.Ldc_I8, 0L);
                else EmitInt64Value(expression);
            }
            else if (_methodReturnKind == StackValueKind.UInt64)
            {
                if (expression == null) _il.Emit(OpCodes.Ldc_I8, 0L);
                else EmitUInt64Value(expression);
            }
            else if (_methodReturnKind == StackValueKind.Number)
            {
                if (expression == null) _il.Emit(OpCodes.Ldc_R8, double.NaN);
                else EmitNumber(expression);
            }
            else if (_methodReturnKind == StackValueKind.Boolean)
            {
                if (expression == null) _il.Emit(OpCodes.Ldc_I4_0);
                else EmitCondition(expression);
            }
            else if (_methodReturnKind == StackValueKind.String)
            {
                if (expression == null) _il.Emit(OpCodes.Ldnull);
                else EmitString(expression);
            }
            else
            {
                if (expression == null) EmitNull();
                else EmitDatum(expression);
            }
        }

        private void ConvertReturnStack(StackValueKind kind)
        {
            if (_methodReturnKind == kind) return;
            if (_methodReturnKind == StackValueKind.Int32)
            {
                ConvertStackToInt32(kind);
                return;
            }
            if (_methodReturnKind == StackValueKind.UInt32)
            {
                ConvertStackToUInt32(kind);
                return;
            }
            if (_methodReturnKind == StackValueKind.Int64)
            {
                ConvertStackToInt64(kind);
                return;
            }
            if (_methodReturnKind == StackValueKind.UInt64)
            {
                ConvertStackToUInt64(kind);
                return;
            }
            if (_methodReturnKind == StackValueKind.Number)
            {
                ConvertStackToNumber(kind);
                return;
            }
            if (_methodReturnKind == StackValueKind.Boolean)
            {
                ConvertStackToBoolean(kind);
                return;
            }
            ConvertToDatum(kind);
            if (_methodNativeReturn != null)
                EmitArgumentCheck(_il, _session.GetNativeExtractor(_methodNativeReturn.ClrType));
            else if (IsPackedStackKind(_methodReturnKind))
                _il.Emit(OpCodes.Call, GetPackedToStorageMethod(_code.ReturnType, typeof(ScriptDatum)));
            else if (_methodReturnKind == StackValueKind.String)
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetStringValue);
        }

        private void EmitDebugger()
        {
#if NET9_0_OR_GREATER
            if (_session.Builder is Builders.PersistedBuilder &&
                _session.Options.Optimization.Level == OptimizeOptions.Debug)
            {
                _il.Emit(OpCodes.Break);
            }
#endif
        }

        private bool CanOmitLocalClosure(List<FunctionCallExpression> sites)
        {
            foreach (var call in sites)
                if (!TryGetNativeCall(call, out _, out _)) return false;
            return true;
        }

        private void EmitVariable(VariableDeclaration variable)
        {
            if (_code.Closures?.Variables.TryGetValue(variable, out var closure) == true)
            {
                var locals = new LocalBuilder[closure.Initializers.Count];
                (_closureCells ??= new())[closure] = locals;
                for (int i = 0; i < locals.Length; i++)
                {
                    locals[i] = DeclareLocal(typeof(double));
                    EmitCellExpression(closure, closure.Initializers[i]);
                    _il.Emit(OpCodes.Stloc, locals[i]);
                }
                return;
            }
            if (variable.IsDeclare || _code.UnusedStores?.Contains(variable) == true) return;
            if (variable.Pattern is DestructuringPattern pattern)
            {
                EmitDestructuring(pattern, variable.Initializer, resultUsed: false);
                return;
            }
            var slot = _code.GetDeclarationSlot(variable);
            if (!slot.IsValid) throw new InvalidOperationException("Unbound local declaration.");

            if (_code.ScalarFields?.ContainsKey(slot.Value) == true)
            {
                foreach (MapKeyValueExpression entry in ((MapExpression)variable.Initializer).Entries)
                    EmitScalarDefinition(entry.Value);
                return;
            }

            if (_code.NumericArrays?.TryGetValue(slot.Value, out var element) == true)
            {
                EmitNumericList(slot, variable.Initializer, NumericList.For(element));
                return;
            }

            if (variable.DeclaredType != null)
            {
                // A for-in binding receives its first value at MoveNext.
                if (variable.Initializer == null && variable.Parent is ForInStatement) return;
                EmitLocalBoundary(slot, variable.Initializer, variable.DeclaredType, _function.IsModuleInitializer);
                EmitStoreLocalFromStack(slot);
                return;
            }

            if (_function.DirectLambdaCalls != null)
            {
                var initializer = variable.Initializer;
                while (initializer is GroupExpression { Expressions.Count: 1 } group) initializer = group.Expression;
                if (initializer is LambdaExpression literal && _module.TryGetFunction(literal.Function, out var lambda) &&
                    lambda.LocalInvocationSites is { } sites && CanOmitLocalClosure(sites)) return;
            }
            if (_locals[slot.Value].LocalType == typeof(ScriptDatum))
            {
                EmitDatumOrNull(variable.Initializer);
                EmitStoreLocalFromStack(slot);
                return;
            }
            var nativeObject = _code.GetLocalNativeObjectType(slot);
            if (nativeObject != null)
            {
                if (variable.Initializer == null) _il.Emit(OpCodes.Ldnull);
                else EmitNativeObjectReference(variable.Initializer, nativeObject);
                EmitStoreLocalFromStack(slot);
                return;
            }

            switch (_code.GetLocalType(slot))
            {
                case FlowValueType.Int32:
                    if (variable.Initializer == null) _il.Emit(OpCodes.Ldc_I4_0);
                    else EmitInt32Operand(variable.Initializer);
                    break;
                case FlowValueType.UInt32:
                    if (variable.Initializer == null) _il.Emit(OpCodes.Ldc_I4_0);
                    else EmitUInt32Value(variable.Initializer);
                    break;
                case FlowValueType.Int64:
                    if (variable.Initializer == null) _il.Emit(OpCodes.Ldc_I8, 0L);
                    else EmitInt64Value(variable.Initializer);
                    break;
                case FlowValueType.UInt64:
                    if (variable.Initializer == null) _il.Emit(OpCodes.Ldc_I8, 0L);
                    else EmitUInt64Value(variable.Initializer);
                    break;
                case FlowValueType.Number:
                    if ((_integerReadLocals?[slot.Value] != null || _code.UsesWideIntegerStorage(slot)) && variable.Initializer != null)
                    {
                        if (_code.UsesWideIntegerStorage(slot) && _integerReadLocals?[slot.Value] == null)
                        {
                            EmitIntegerNumber(variable.Initializer);
                            EmitStoreNumberLocal(slot, StackValueKind.NumberInt64);
                        }
                        else EmitStoreNumberLocal(slot, EmitExpression(variable.Initializer));
                        return;
                    }
                    if (_code.UsesWideIntegerStorage(slot))
                    {
                        _il.Emit(OpCodes.Ldc_I8, 0L);
                        break;
                    }
                    if (variable.Initializer == null) _il.Emit(OpCodes.Ldc_R8, 0d);
                    else EmitNumber(variable.Initializer);
                    break;
                case FlowValueType.Boolean:
                    if (variable.Initializer == null) _il.Emit(OpCodes.Ldc_I4_0);
                    else EmitCondition(variable.Initializer);
                    break;
                case FlowValueType.String:
                    if (variable.Initializer == null) _session.Builder.LoadStringConstant(_il, string.Empty);
                    else EmitString(variable.Initializer);
                    break;
                case FlowValueType.Int32Array:
                case FlowValueType.Int8Array:
                case FlowValueType.Float32Array:
                case FlowValueType.Float64Array:
                case FlowValueType.BooleanArray:
                case FlowValueType.UInt8Array:
                case FlowValueType.Int16Array:
                case FlowValueType.UInt16Array:
                case FlowValueType.UInt32Array:
                case FlowValueType.Int64Array:
                case FlowValueType.UInt64Array:
                    if (variable.Initializer == null)
                    {
                        _il.Emit(OpCodes.Ldnull);
                    }
                    else
                    {
                        EmitPackedArrayReference(variable.Initializer, _code.GetLocalType(slot));
                    }
                    break;
                default:
                    throw new InvalidOperationException("Unsupported local representation.");
            }
            EmitStoreLocalFromStack(slot);
        }

        private StackValueKind EmitDestructuring(DestructuringPattern pattern, Expression initializer, bool resultUsed)
        {
            if (!resultUsed && TryEmitLiteralDestructuring(initializer, pattern)) return StackValueKind.Void;
            var source = DeclareLocal(typeof(ScriptDatum));
            EmitDatum(initializer);
            _il.Emit(OpCodes.Stloc, source);
            if (pattern is ObjectDestructuringPattern obj) EmitObjectDestructuring(source, obj);
            else EmitArrayDestructuring(source, (ArrayDestructuringPattern)pattern);
            if (!resultUsed) return StackValueKind.Void;
            _il.Emit(OpCodes.Ldloc, source);
            return StackValueKind.Datum;
        }

        private void EmitDestructuringStore(DestructuringPattern pattern, int index)
        {
            var target = pattern.TargetAt(index);
            if (pattern.Parent is AssignmentExpression)
            {
                var binding = _code.GetName(target);
                if (binding.IsLocal)
                {
                    EmitStoreLocalDatum(binding, GetBindingContract(binding));
                    return;
                }
                var value = DeclareLocal(typeof(ScriptDatum));
                _il.Emit(OpCodes.Stloc, value);
                EmitStoreBoundName(binding, value);
                return;
            }
            var slot = FindLocal(target.Identifier.Value, pattern.Parent);
            if (!slot.IsValid) throw new InvalidOperationException("Unbound destructuring name '" + target.Identifier.Value + "'.");
            EmitStoreLocalFromStack(slot);
        }

        private void EmitObjectDestructuring(LocalBuilder source, ObjectDestructuringPattern pattern)
        {
            for (var i = 0; i < pattern.Properties.Count; i++)
            {
                _il.Emit(OpCodes.Ldloc, source);
                _il.Emit(OpCodes.Ldarg_0);
                if (pattern.Properties[i].Key is { } key)
                {
                    _session.Builder.LoadStringConstant(_il, key.Value);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetProperty);
                }
                else
                {
                    // Identifiers cannot contain NUL. Embed the keys once in IL
                    // instead of building an exclusion array on each execution.
                    var keys = new System.Text.StringBuilder();
                    for (var j = 0; j < i; j++) keys.Append(pattern.Properties[j].Key.Value).Append('\0');
                    _session.Builder.LoadStringConstant(_il, keys.ToString());
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DestructureObjectRest);
                }
                EmitDestructuringStore(pattern, i);
            }
        }

        private void EmitArrayDestructuring(LocalBuilder source, ArrayDestructuringPattern pattern)
        {
            var restIndex = -1;
            var hasTarget = false;
            for (var i = 0; i < pattern.Elements.Count; i++)
            {
                if (pattern.Elements[i] == null) continue;
                hasTarget = true;
                if (pattern.Elements[i] is SpreadExpression)
                {
                    restIndex = i;
                    break;
                }
            }
            if (!hasTarget)
            {
                _il.Emit(OpCodes.Ldloc, source);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ValidateDestructureArray);
                return;
            }
            var restTrailing = restIndex >= 0 ? pattern.Elements.Count - restIndex - 1 : 0;
            for (var i = 0; i < pattern.Elements.Count; i++)
            {
                var element = pattern.Elements[i];
                if (element == null) continue;
                var isRest = element is SpreadExpression;
                if (isRest && _code.UnusedStores?.Contains(element) == true) continue;
                _il.Emit(OpCodes.Ldloc, source);
                EmitInt32(i);
                EmitInt32(isRest ? restTrailing : restIndex >= 0 && i > restIndex ? pattern.Elements.Count - i : 0);
                _il.Emit(OpCodes.Call, isRest
                    ? TypedRuntimeMetadata.SliceDestructureArray
                    : TypedRuntimeMetadata.GetDestructureElement);
                EmitDestructuringStore(pattern, i);
            }
        }

        private LocalSlotId FindLocal(string name, AstNode node)
        {
            var scope = 0;
            var current = node;
            while (current != null)
            {
                if (_function.LocalScopeByNode != null &&
                    _function.LocalScopeByNode.TryGetValue(current, out scope))
                {
                    break;
                }
                current = current.Parent;
            }
            return _function.ResolveLocal(name, scope);
        }

        private void EmitIf(IfStatement statement)
        {
            var elseLabel = _il.DefineLabel();
            var endLabel = _il.DefineLabel();
            EmitConditionBranch(statement.Condition, elseLabel, whenTrue: false);
            EmitStatement(statement.Body);
            if (statement.Else != null) _il.Emit(OpCodes.Br, endLabel);
            _il.MarkLabel(elseLabel);
            EmitStatement(statement.Else);
            if (statement.Else != null) _il.MarkLabel(endLabel);
        }

        // Only stable local values can be read before the first condition.
        // A captured cell can be changed by an otherwise unrelated call.
        private LocalBuilder EmitLoopBound(Expression condition)
        {
            if (condition is not BinaryExpression binary ||
                !FlowValueTypeFacts.IsRelationalComparison(binary.Operator)) return null;
            if (binary.Left is NameExpression && _code.GetExpressionType(binary.Left) == FlowValueType.Int32 &&
                binary.Right is GetPropertyExpression { Object: NameExpression receiver } length &&
                FlowValueTypeFacts.IsPackedArray(_code.GetExpressionType(receiver)) &&
                TryGetStaticPropertyName(length.Property, out var key) && key == "length" &&
                _code.GetName(receiver) is { IsLocal: true } owner &&
                _code.WrittenLocals[owner.Local.Value] == LocalWriteKind.None && !TryGetCapturedIndex(owner.Local, out _))
            {
                var limit = DeclareLocal(typeof(int));
                EmitInt32Value(length);
                _il.Emit(OpCodes.Stloc, limit);
                return limit;
            }
            var numberFirst = _code.GetExpressionType(binary.Left) == FlowValueType.Number;
            var operand = numberFirst ? binary.Right : binary.Left;
            if ((!numberFirst && _code.GetExpressionType(binary.Right) != FlowValueType.Number) ||
                operand is not NameExpression name ||
                _code.GetExpressionType(name) != FlowValueType.Dynamic) return null;
            var binding = _code.GetName(name);
            if (!binding.IsLocal || _code.WrittenLocals[binding.Local.Value] != LocalWriteKind.None ||
                _capturedLocalBySlot?.ContainsKey(binding.Local.Value) == true) return null;

            var bound = DeclareLocal(typeof(double));
            var up = binary.Operator == Operator.LessThan || binary.Operator == Operator.GreaterThanOrEqual;
            EmitDatum(name);
            _il.Emit(up == numberFirst ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetComparisonBound);
            _il.Emit(OpCodes.Stloc, bound);
            return bound;
        }

        private void EmitLoopExit(Expression condition, LocalBuilder bound, Label exit)
        {
            if (bound == null)
            {
                EmitConditionBranch(condition, exit, whenTrue: false);
                return;
            }
            var binary = (BinaryExpression)condition;
            if (bound.LocalType == typeof(int))
            {
                EmitInt32Value(binary.Left);
                _il.Emit(OpCodes.Ldloc, bound);
                EmitComparisonBranch(binary.Operator, ComparisonOperands.Signed, exit, whenTrue: false);
                return;
            }
            if (_code.GetExpressionType(binary.Left) == FlowValueType.Number)
            {
                EmitNumber(binary.Left);
                _il.Emit(OpCodes.Ldloc, bound);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, bound);
                EmitNumber(binary.Right);
            }
            EmitComparisonBranch(binary.Operator, ComparisonOperands.FloatingPoint, exit, whenTrue: false);
        }

        private void EmitWhile(WhileStatement statement)
        {
            if (statement.IsDoWhile || !TryEmitGuardedLoop(statement)) EmitWhileCore(statement);
        }

        private void EmitWhileCore(WhileStatement statement)
        {
            var outerView = _listView;
            // A do body may break before the condition has ever been evaluated.
            if (!statement.IsDoWhile) BeginListView(statement, statement.Condition);
            var bound = statement.IsDoWhile ? null : EmitLoopBound(statement.Condition);
            var conditionLabel = _il.DefineLabel();
            var bodyLabel = statement.IsDoWhile ? _il.DefineLabel() : default;
            var endLabel = _il.DefineLabel();
            _continueLabels.Push(new LoopTarget(conditionLabel, _protectedRegionDepth, _finallyDepth));
            _breakLabels.Push(new LoopTarget(endLabel, _protectedRegionDepth, _finallyDepth));
            try
            {
                if (statement.IsDoWhile) _il.MarkLabel(bodyLabel);
                else
                {
                    _il.MarkLabel(conditionLabel);
                    EmitLoopExit(statement.Condition, bound, endLabel);
                }
                EmitLoopBody(
                    statement.Body,
                    conditionLabel,
                    endLabel,
                    _code.Function.LoopsWithFinallyTransfer?.Contains(statement) == true);
                if (statement.IsDoWhile)
                {
                    _il.MarkLabel(conditionLabel);
                    EmitConditionBranch(statement.Condition, bodyLabel, whenTrue: true);
                }
                else _il.Emit(OpCodes.Br, conditionLabel);
                _il.MarkLabel(endLabel);
            }
            finally
            {
                _listView = outerView;
                _breakLabels.Pop();
                _continueLabels.Pop();
            }
        }

        private void EmitFor(ForStatement statement)
        {
            if (statement.Initializer is Statement initializerStatement)
            {
                EmitStatement(initializerStatement);
            }
            else if (statement.Initializer is Expression initializerExpression)
            {
                EmitExpressionDiscarded(initializerExpression);
            }
            if (!TryEmitGuardedLoop(statement)) EmitForCore(statement);
        }

        private void EmitForCore(ForStatement statement)
        {
            var outerView = _listView;
            BeginListView(statement, statement.Condition);
            var bound = EmitLoopBound(statement.Condition);
            var conditionLabel = _il.DefineLabel();
            var incrementLabel = _il.DefineLabel();
            var endLabel = _il.DefineLabel();
            _continueLabels.Push(new LoopTarget(incrementLabel, _protectedRegionDepth, _finallyDepth));
            _breakLabels.Push(new LoopTarget(endLabel, _protectedRegionDepth, _finallyDepth));
            try
            {
                _il.MarkLabel(conditionLabel);
                if (statement.Condition != null)
                {
                    EmitLoopExit(statement.Condition, bound, endLabel);
                }
                EmitLoopBody(
                    statement.Body,
                    incrementLabel,
                    endLabel,
                    _code.Function.LoopsWithFinallyTransfer?.Contains(statement) == true);
                _il.MarkLabel(incrementLabel);
                if (statement.Incrementor != null)
                {
                    EmitExpressionDiscarded(statement.Incrementor);
                }
                _il.Emit(OpCodes.Br, conditionLabel);
                _il.MarkLabel(endLabel);
            }
            finally
            {
                _listView = outerView;
                _breakLabels.Pop();
                _continueLabels.Pop();
            }
        }

        private void EmitForIn(ForInStatement statement)
        {
            if (statement.Initializer?.IsConst != true) EmitStatement(statement.Initializer);
            var kind = EmitExpression(statement.Iterator.Right);
            if (kind == StackValueKind.Object)
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetEnumerator);
            }
            else
            {
                ConvertToDatum(kind);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetDatumEnumerator);
            }
            var iterator = DeclareLocal(typeof(ScriptEnumerator));
            _il.Emit(OpCodes.Stloc, iterator);
            var current = DeclareLocal(typeof(ScriptDatum));

            var conditionLabel = _il.DefineLabel();
            var continueLabel = _il.DefineLabel();
            var endLabel = _il.DefineLabel();
            _continueLabels.Push(new LoopTarget(continueLabel, _protectedRegionDepth, _finallyDepth));
            _breakLabels.Push(new LoopTarget(endLabel, _protectedRegionDepth, _finallyDepth));
            try
            {
                _il.MarkLabel(conditionLabel);
                _il.Emit(OpCodes.Ldloca, iterator);
                _il.Emit(OpCodes.Ldloca, current);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.MoveNext);
                _il.Emit(OpCodes.Brfalse, endLabel);
                var binding = _code.GetName(statement.Iterator.Left);
                if (statement.Initializer?.IsConst == true && binding.IsLocal && TryGetCapturedIndex(binding.Local, out var captured))
                    InitializeCapturedCell(captured);
                EmitStoreBoundName(binding, current);
                EmitLoopBody(
                    statement.Body,
                    continueLabel,
                    endLabel,
                    _code.Function.LoopsWithFinallyTransfer?.Contains(statement) == true);
                _il.MarkLabel(continueLabel);
                _il.Emit(OpCodes.Br, conditionLabel);
                _il.MarkLabel(endLabel);
            }
            finally
            {
                _breakLabels.Pop();
                _continueLabels.Pop();
            }
        }

        private void EmitTry(TryStatement statement)
        {
            var hasCatch = statement.CatchBody != null || !string.IsNullOrEmpty(statement.CatchVariable);
            if (!hasCatch && statement.FinallyBody == null)
            {
                EmitStatement(statement.Body);
                return;
            }

            _il.BeginExceptionBlock();
            _protectedRegionDepth++;
            try
            {
                EmitStatement(statement.Body);
            }
            finally
            {
                _protectedRegionDepth--;
            }

            // A try/finally without a catch consumes exceptions too. Control
            // signals from nested finally blocks must still reach their handler.
            _il.BeginCatchBlock(typeof(Exception));
            if (_handlesFinallyReturn || _function.LoopsWithFinallyTransfer is { Count: > 0 })
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.PrepareCatch);
            var outerStack = _caughtStack;
            if (statement.HasRethrow)
            {
                _caughtStack = DeclareLocal(typeof(AuroraStackTrace[]));
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.PeekExceptionStack);
                _il.Emit(OpCodes.Stloc, _caughtStack);
            }
            if (!string.IsNullOrEmpty(statement.CatchVariable))
            {
                var slot = FindLocal(statement.CatchVariable, statement.CatchBody ?? statement);
                if (!slot.IsValid) throw new InvalidOperationException("Unbound catch variable.");
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToScriptError);
                EmitStoreLocalFromStack(slot);
            }
            else
            {
                _il.Emit(OpCodes.Pop);
                // Abort may have captured frames. Do not leak them to the next error.
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ClearExceptionStack);
            }
            if (statement.CatchBody != null)
            {
                _protectedRegionDepth++;
                try { EmitStatement(statement.CatchBody); }
                finally
                {
                    _caughtStack = outerStack;
                    _protectedRegionDepth--;
                }
            }

            if (statement.FinallyBody != null)
            {
                _il.BeginFinallyBlock();
                _protectedRegionDepth++;
                _finallyDepth++;
                try
                {
                    // A throw from catch can be in flight. Give finally a clean slot for its own
                    // errors and restore the pending stack only when cleanup completes normally.
                    LocalBuilder pending = null;
                    if (statement.CatchBody != null)
                    {
                        pending = DeclareLocal(typeof(AuroraStackTrace[]));
                        _il.Emit(OpCodes.Ldarg_0);
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DetachExceptionStack);
                        _il.Emit(OpCodes.Stloc, pending);
                    }
                    EmitStatement(statement.FinallyBody);
                    if (pending != null)
                    {
                        _il.Emit(OpCodes.Ldarg_0);
                        _il.Emit(OpCodes.Ldloc, pending);
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.RestoreExceptionStack);
                    }
                }
                finally
                {
                    _finallyDepth--;
                    _protectedRegionDepth--;
                }
            }
            _il.EndExceptionBlock();
        }

        private void EmitLoopBody(
            Statement body,
            Label continueLabel,
            Label breakLabel,
            bool catchesFinallyTransfer)
        {
            if (!catchesFinallyTransfer)
            {
                EmitStatement(body);
                return;
            }

            _il.BeginExceptionBlock();
            _protectedRegionDepth++;
            try
            {
                EmitStatement(body);
            }
            finally
            {
                _protectedRegionDepth--;
            }

            _il.BeginCatchBlock(TypedRuntimeMetadata.LoopTransferSignalType);
            var breakTransfer = _il.DefineLabel();
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.IsContinue);
            _il.Emit(OpCodes.Brfalse, breakTransfer);
            _il.Emit(OpCodes.Leave, continueLabel);
            _il.MarkLabel(breakTransfer);
            _il.Emit(OpCodes.Leave, breakLabel);
            _il.EndExceptionBlock();
        }

        private void EmitLoopTransfer(LoopTarget target, bool isContinue)
        {
            if (_finallyDepth > target.FinallyDepth)
            {
                _il.Emit(
                    OpCodes.Call,
                    isContinue
                        ? TypedRuntimeMetadata.ContinueFromFinally
                        : TypedRuntimeMetadata.BreakFromFinally);
                return;
            }
            _il.Emit(
                _protectedRegionDepth > target.ProtectedDepth ? OpCodes.Leave : OpCodes.Br,
                target.Label);
        }

        private void EmitDelete(DeleteStatement statement)
        {
            if (statement.Expression is GetPropertyExpression property &&
                TryGetStaticPropertyName(property.Property, out var name))
            {
                if (GetStructuralFieldType(property) != null) RejectFieldDelete(statement, name);
                _il.Emit(OpCodes.Ldarg_0);
                EmitDatum(property.Object);
                _session.Builder.LoadStringConstant(_il, name);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DeleteProperty);
                return;
            }
            if (statement.Expression is GetElementExpression element)
            {
                if (_code.GetShape(_module, element.Object) is { } shape)
                {
                    EmitIndexedField(shape, element.Object, element.Index, statement);
                    return;
                }
                _il.Emit(OpCodes.Ldarg_0);
                EmitDatum(element.Object);
                EmitDatum(element.Index);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DeleteElement);
                return;
            }
            throw new NotSupportedException("Typed delete target.");
        }

        // The consumer requests a representation. A producer can keep its natural
        // representation and report it instead (e.g. a direct call has a fixed ABI).
        private StackValueKind EmitExpression(Expression expression, StackValueKind preferred = StackValueKind.Any, bool memberReceiver = false)
        {
            var materializeVoid = preferred != StackValueKind.Void;
            if (TryEmitSavedOperand(expression, out var savedKind, preferred)) return savedKind;
            if (expression != null && _code.Constants?.TryGetValue(expression, out var folded) == true)
                return EmitConstant(folded, _code.GetExpressionType(expression));
            if (expression != null && TryEmitGuardedExpression(expression, preferred, out var guardedKind))
                return guardedKind;
            switch (expression)
            {
                case IsExpression test:
                    var failed = _il.DefineLabel();
                    var done = _il.DefineLabel();
                    EmitTypeMatch(test, failed);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Br, done);
                    _il.MarkLabel(failed);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.MarkLabel(done);
                    return StackValueKind.Boolean;
                case CheckExpression check:
                    return EmitCheck(check, preferred);
                case TypedDocumentExpression tdoc:
                    return EmitTypedDocument(tdoc);
                case LiteralExpression literal:
                    return EmitLiteral(literal);
                case NameExpression name:
                    return EmitName(name, memberReceiver: memberReceiver, preferred: preferred);
                case ConditionalExpression conditional:
                    return EmitConditional(conditional);
                case BinaryExpression binary:
                    return EmitBinary(binary);
                case AssignmentExpression assignment:
                    return EmitAssignment(assignment, materializeVoid);
                case CompoundExpression compound:
                    return EmitCompound(compound, materializeVoid);
                case UnaryExpression unary:
                    return EmitUnary(unary, materializeVoid, preferred);
                case FunctionCallExpression call:
                    ValidateCallBoundary(call);
                    if (TryGetNativeCall(call, out var targetFunction, out var entry))
                        return EmitDirectCall(call, targetFunction, entry, materializeVoid);
                    if (TryEmitCallableCall(
                            call,
                            preferred,
                            out var callableKind))
                        return callableKind;
                    if (materializeVoid && TryInlinePrimitive(call, asCondition: false)) return StackValueKind.Datum;
                    return EmitCall(call, materializeVoid);
                case GetPropertyExpression property:
                    return EmitGetProperty(property, preferred);
                case SetPropertyExpression property:
                    return EmitSetProperty(property);
                case GetElementExpression element:
                    return EmitGetElement(element, preferred);
                case SetElementExpression element:
                    return EmitSetElement(element, materializeVoid);
                case ArrayLiteralExpression array:
                    return EmitArrayLiteral(array);
                case MapExpression map:
                    return EmitMap(map);
                case IncludedExpression included:
                    return EmitIncluded(included.Left, included.Right);
                case InExpression @in:
                    return EmitIncluded(@in.Left, @in.Right);
                case TemplateStringExpression template:
                    return EmitTemplateString(template);
                case NewExpression @new:
                    return EmitNew(@new, preferred);
                case LambdaExpression lambda:
                    return EmitLambda(lambda);
                case GroupExpression group:
                    if (group.Expressions.Count == 0)
                    {
                        EmitNull();
                        return StackValueKind.Datum;
                    }
                    for (var i = 0; i < group.Expressions.Count - 1; i++)
                    {
                        EmitExpressionDiscarded(group.Expressions[i]);
                    }
                    return EmitExpression(group.Expressions[^1], preferred, memberReceiver);
                default:
                    throw new NotSupportedException("Typed expression: " + expression.GetType().Name);
            }
        }

        private StackValueKind EmitCheck(CheckExpression expression, StackValueKind preferred)
        {
            if (expression is NumericCastExpression && expression.AssertedType.Name != "float32")
            {
                var actual = _code.GetExpressionType(expression.Value);
                if (expression.AssertedType.Name == "float64")
                {
                    if (FlowValueTypeFacts.IsNumeric(actual)) EmitNumber(expression.Value);
                    else
                    {
                        EmitDatum(expression.Value);
                        _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.CheckNumberValue)));
                    }
                    return StackValueKind.Number;
                }
                if (TypedDocumentLiteralConstants.TryGetNumber(expression.Value, out var constant))
                {
                    var integer = Math.Truncate(constant);
                    if (!(integer >= int.MinValue && integer <= int.MaxValue))
                        throw new AuroraCompilationException(AuroraCompilationStage.Emission, expression,
                            "Cannot convert number to int32: value is not finite or is out of range.");
                    EmitInt32((int)integer);
                    return StackValueKind.Int32;
                }
                if (actual is FlowValueType.Boolean or FlowValueType.String or FlowValueType.Null)
                    throw new AuroraCompilationException(AuroraCompilationStage.Emission, expression,
                        "An int32 cast requires a numeric value.");
                if (actual == FlowValueType.Int32)
                    EmitInt32Value(expression.Value);
                else if (FlowValueTypeFacts.IsNumeric(actual))
                {
                    EmitNumber(expression.Value);
                    _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.CastInt32Number)));
                }
                else
                {
                    EmitDatum(expression.Value);
                    _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.CastInt32Value)));
                }
                return StackValueKind.Int32;
            }
            return EmitBoundary(expression.Value, expression.AssertedType, preferred, assertion: true);
        }

        /// <summary>
        /// Emits an assertion whose result flow analysis already proved, without
        /// the ScriptDatum round trip the runtime check would need.
        /// </summary>
        private bool TryEmitProvenCheck(
            Expression value,
            FlowValueType type,
            out StackValueKind kind)
        {
            var actual = _code.GetExpressionType(value);
            if (type == FlowValueType.Int32 && actual == FlowValueType.Int32)
            {
                EmitInt32Value(value);
                kind = StackValueKind.Int32;
                return true;
            }
            if (type == FlowValueType.Int32 && actual == FlowValueType.Number)
            {
                // The range/integrality check still runs, but native double
                // storage does not need to become a ScriptDatum to do it.
                EmitCheckedInt32(value);
                kind = StackValueKind.Int32;
                return true;
            }
            if (type == FlowValueType.UInt32 && actual == FlowValueType.UInt32)
            {
                EmitUInt32Value(value);
                kind = StackValueKind.UInt32;
                return true;
            }
            if (type == FlowValueType.UInt32 &&
                actual is FlowValueType.Number or FlowValueType.Int32)
            {
                EmitNumber(value);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckUInt32Number);
                kind = StackValueKind.UInt32;
                return true;
            }
            if (type == FlowValueType.Number &&
                actual is FlowValueType.Number or FlowValueType.Int32 or
                    FlowValueType.UInt32)
            {
                kind = EmitExpression(value);
                return true;
            }
            if (type == FlowValueType.Int64 && FlowValueTypeFacts.IsNumeric(actual))
            {
                EmitInt64Value(value);
                kind = StackValueKind.Int64;
                return true;
            }
            if (type == FlowValueType.UInt64 && FlowValueTypeFacts.IsNumeric(actual))
            {
                EmitUInt64Value(value);
                kind = StackValueKind.UInt64;
                return true;
            }
            if (type == FlowValueType.Boolean && actual == FlowValueType.Boolean)
            {
                EmitCondition(value);
                kind = StackValueKind.Boolean;
                return true;
            }
            if (type == FlowValueType.String && actual == FlowValueType.String)
            {
                kind = EmitExpression(value);
                return true;
            }
            kind = StackValueKind.Datum;
            return false;
        }

        private StackValueKind EmitCheckedDatumConversion(FlowValueType type, StackValueKind preferred = StackValueKind.Any)
        {
            if (type is FlowValueType.Null or FlowValueType.Object or FlowValueType.Numeric) return StackValueKind.Datum;
            if (type == FlowValueType.String)
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetStringValue);
                return StackValueKind.String;
            }
            if (FlowValueTypeFacts.IsPackedArray(type))
            {
                var destination = PackedDestination(type, preferred);
                _il.Emit(OpCodes.Call, destination == TypedRuntimeMetadata.PackedArray(type).BufferKind
                    ? GetPackedToStorageMethod(type, typeof(ScriptDatum))
                    : GetPackedToWrapperMethod(type, typeof(ScriptDatum)));
                return destination;
            }

            // Only instance getters need the address of a temporary datum.
            var value = DeclareLocal(typeof(ScriptDatum));
            _il.Emit(OpCodes.Stloc, value);
            return EmitScalarDatumGetter(_il, type, value);
        }

        private static StackValueKind EmitScalarDatumGetter(ILGenerator il, FlowValueType type, LocalBuilder value)
        {
            var getter = type switch
            {
                FlowValueType.Number or FlowValueType.Int32 or FlowValueType.UInt32 => TypedRuntimeMetadata.DatumNumber,
                FlowValueType.Int64 => TypedRuntimeMetadata.DatumInt64,
                FlowValueType.UInt64 => TypedRuntimeMetadata.DatumUInt64,
                FlowValueType.Boolean => TypedRuntimeMetadata.DatumBoolean,
                _ => throw new NotSupportedException("Unsupported check flow type.")
            };
            il.Emit(OpCodes.Ldloca, value);
            il.Emit(OpCodes.Call, getter);
            if (type == FlowValueType.Int32) il.Emit(OpCodes.Conv_I4);
            if (type == FlowValueType.UInt32) il.Emit(OpCodes.Conv_U4);
            return GetScalarStackKind(type);
        }

        private Dictionary<Expression, (LocalBuilder Local, StackValueKind Kind)> _scalarFields;

        private void EmitScalarDefinition(Expression value)
        {
            var kind = EmitExpression(value);
            var local = DeclareLocal(GetStackClrType(kind));
            _il.Emit(OpCodes.Stloc, local);
            (_scalarFields ??= new())[value] = (local, kind);
        }

        private bool TryGetScalarDefinition(PropertyAccessExpression property, out Expression value)
        {
            value = null;
            return _code.ScalarFields != null && property.Object is NameExpression name &&
                _code.GetName(name) is { IsLocal: true } target &&
                _code.ScalarFields.TryGetValue(target.Local.Value, out var fields) &&
                TryGetStaticPropertyName(property.Property, out var key) && fields.TryGetValue(key, out value);
        }

        private StackValueKind EmitGetProperty(GetPropertyExpression expression, StackValueKind preferred)
        {
            if (TryGetScalarDefinition(expression, out var definition))
            {
                var field = _scalarFields[definition];
                _il.Emit(OpCodes.Ldloc, field.Local);
                return field.Kind;
            }
            if (TryLoadNumericList(expression.Object, out var list, out var view))
            {
                if (view) _il.Emit(OpCodes.Call, list.SpanLength);
                else _il.Emit(OpCodes.Callvirt, list.Count);
                return StackValueKind.Int32;
            }
            if (TryGetStaticPropertyName(expression.Property, out var fieldName) &&
                GetStructuralFieldType(expression.Object, fieldName) is { } structuralField)
                return EmitStructuralField(expression.Object, fieldName, structuralField, preferred);

            if (_code.Function.TryGetConstantProperty(
                    expression,
                    out var constant))
            {
                return EmitConstant(
                    constant.Value,
                    _code.GetExpressionType(expression));
            }
            if (!TryGetStaticPropertyName(expression.Property, out var name))
            {
                throw new NotSupportedException("Dynamic dot-property name.");
            }
            if (TryEmitLiteralRead(expression.Object, name, null)) return StackValueKind.Datum;
            var receiverType = _code.GetExpressionType(expression.Object);
            if (FlowValueTypeFacts.IsPackedArray(receiverType) &&
                StringComparer.Ordinal.Equals(name, "length"))
            {
                var items = EmitPackedReceiver(expression.Object, receiverType);
                if (items != null) _il.Emit(OpCodes.Ldfld, items);
                _il.Emit(OpCodes.Ldlen);
                return StackValueKind.Int32;
            }
            var stringMember = _session.CompileSession.HostExports.TryGetNativeValue(receiverType, out var valueOwner)
                ? valueOwner.GetValueGetter(name) : null;
            if (stringMember != null)
            {
                EmitNativeValueReceiver(expression.Object, stringMember.ReceiverType);
                _il.Emit(OpCodes.Call, stringMember.Method);
                return GetNativeStackKind(stringMember.ReturnKind);
            }
            if (TryEmitHostExportConstant(expression.Object, name, out var constantKind))
            {
                return constantKind;
            }
            if (TryGetClrMember(
                    expression.Object,
                    name,
                    false,
                    out var clrOwner,
                    out var clrStatic,
                    out var clrMember,
                    expression))
            {
                return EmitProvenClrMemberRead(
                    expression.Object,
                    name,
                    clrOwner,
                    clrStatic,
                    clrMember);
            }
            if (TryGetNativeField(expression.Object, name, out var nativeOwner, out var nativeField))
            {
                return EmitNativeFieldRead(expression.Object, nativeOwner, nativeField);
            }
            if (TryGetNativeGetter(expression.Object, name, out var getterOwner, out var getter))
            {
                return EmitNativeGetter(expression.Object, getterOwner, getter);
            }
            _observer?.Site(_function, EmissionSite.DynamicPropertyRead, expression, name);
            var receiverKind = EmitExpression(expression.Object, memberReceiver: true);
            if (receiverKind != StackValueKind.Object) ConvertToDatum(receiverKind);
            _il.Emit(OpCodes.Ldarg_0);
            _session.Builder.LoadStringConstant(_il, name);
            _il.Emit(OpCodes.Call, receiverKind == StackValueKind.Object
                ? TypedRuntimeMetadata.GetObjectProperty : TypedRuntimeMetadata.GetProperty);

            if (preferred == StackValueKind.Datum) return StackValueKind.Datum;
            var fieldType = _code.GetExpressionType(expression);
            if (fieldType == FlowValueType.Number)
            {
                ConvertStackToNumber(StackValueKind.Datum);
                return StackValueKind.Number;
            }
            if (fieldType == FlowValueType.Int32)
            {
                ConvertStackToInt32(StackValueKind.Datum);
                return StackValueKind.Int32;
            }
            if (fieldType == FlowValueType.UInt32)
            {
                ConvertStackToUInt32(StackValueKind.Datum);
                return StackValueKind.UInt32;
            }
            if (fieldType == FlowValueType.Int64)
            {
                ConvertStackToInt64(StackValueKind.Datum);
                return StackValueKind.Int64;
            }
            if (fieldType == FlowValueType.UInt64)
            {
                ConvertStackToUInt64(StackValueKind.Datum);
                return StackValueKind.UInt64;
            }
            if (fieldType == FlowValueType.Boolean)
            {
                ConvertStackToBoolean(StackValueKind.Datum);
                return StackValueKind.Boolean;
            }
            if (fieldType == FlowValueType.String)
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumToString);
                return StackValueKind.String;
            }
            return StackValueKind.Datum;
        }

        private StackValueKind EmitSetProperty(SetPropertyExpression expression)
        {
            if (!TryGetStaticPropertyName(expression.Property, out var name))
            {
                throw new NotSupportedException("Dynamic dot-property name.");
            }
            if (_code.GetShape(_module, expression.Object) is { } shape && shape.TryGetField(name, out var field))
                return EmitDeclaredStore(shape, expression.Object, name, field.Type, expression.Value);
            if (TryGetClrMember(
                    expression.Object,
                    name,
                    true,
                    out var clrOwner,
                    out var clrStatic,
                    out var clrMember,
                    expression))
            {
                var clrValueType = clrMember is PropertyInfo clrProperty
                    ? clrProperty.PropertyType
                    : ((FieldInfo)clrMember).FieldType;
                if (ClrTypeCatalog.CanPassPrimitive(
                        _code.GetExpressionType(expression.Value),
                        clrValueType))
                {
                    return EmitProvenClrMemberWrite(
                        expression.Object,
                        expression.Value,
                        clrOwner,
                        clrStatic,
                        clrMember);
                }
                var clrReceiver = SaveClrOperand(expression.Object);
                var clrValue = SaveClrOperand(expression.Value);
                EmitClrMemberWrite(clrReceiver, clrValue, name, clrOwner, clrStatic, clrMember);
                return StackValueKind.Datum;
            }
            if (TryEmitNativeFieldWrite(expression, name, out var nativeKind))
            {
                return nativeKind;
            }
            if (TryEmitNativeSetterWrite(expression, name, out nativeKind))
            {
                return nativeKind;
            }

            var receiverKind = EmitExpression(expression.Object, memberReceiver: true);
            if (receiverKind == StackValueKind.Object)
            {
                var objectReceiver = DeclareLocal(typeof(ScriptObject));
                var objectValue = DeclareLocal(typeof(ScriptDatum));
                _il.Emit(OpCodes.Stloc, objectReceiver);
                EmitDatum(expression.Value);
                _il.Emit(OpCodes.Stloc, objectValue);
                _il.Emit(OpCodes.Ldloc, objectReceiver);
                _il.Emit(OpCodes.Ldarg_0);
                _session.Builder.LoadStringConstant(_il, name);
                _il.Emit(OpCodes.Ldloc, objectValue);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SetObjectProperty);
                return StackValueKind.Datum;
            }

            ConvertToDatum(receiverKind);
            var receiver = DeclareLocal(typeof(ScriptDatum));
            var value = DeclareLocal(typeof(ScriptDatum));
            _il.Emit(OpCodes.Stloc, receiver);
            EmitDatum(expression.Value);
            _il.Emit(OpCodes.Stloc, value);

            _il.Emit(OpCodes.Ldloc, receiver);
            _il.Emit(OpCodes.Ldarg_0);
            _session.Builder.LoadStringConstant(_il, name);
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SetProperty);
            return StackValueKind.Datum;
        }

        private StackValueKind EmitGetElement(GetElementExpression expression, StackValueKind preferred)
        {
            if (TryLoadNumericList(expression.Object, out var list, out var view))
            {
                EmitInt32Value(expression.Index);
                if (view)
                {
                    _il.Emit(OpCodes.Call, list.SpanItem);
                    _il.Emit(list.ItemKind == StackValueKind.Int32 ? OpCodes.Ldind_I4 : OpCodes.Ldind_R8);
                }
                else _il.Emit(OpCodes.Callvirt, list.Item);
                return list.ItemKind;
            }
            if (TryEmitLiteralRead(expression.Object, null, expression.Index)) return StackValueKind.Datum;
            if (TryGetNativeIndexer(expression.Object, expression.Index, out var nativeOwner))
                return EmitNativeIndexRead(expression.Object, expression.Index, nativeOwner);
            if (_code.GetShape(_module, expression.Object) is { } shape)
            {
                if (expression.Index is LiteralExpression { Token: StringToken key } &&
                    shape.TryGetField(key.Value, out var field))
                    return EmitStructuralField(expression.Object, key.Value, field.Type, preferred);
                return EmitIndexedField(shape, expression.Object, expression.Index, expression);
            }
            var receiverType = _code.GetExpressionType(expression.Object);

            if (FlowValueTypeFacts.IsPackedArray(receiverType) &&
                FlowValueTypeFacts.IsKnownNumeric(_code.GetExpressionType(expression.Index)))
            {
                return EmitPackedGetElement(expression.Object, expression.Index, receiverType);
            }

            EmitDatum(expression.Object);
            var nativeIndex = IsNativeIndex(expression.Index);
            var numberIndex = !nativeIndex && FlowValueTypeFacts.IsNumberCompatible(_code.GetExpressionType(expression.Index));
            if (nativeIndex) EmitInt32Value(expression.Index);
            else if (numberIndex) EmitNumber(expression.Index);
            else EmitDatum(expression.Index);
            EmitIndexContext(nativeIndex || numberIndex);
            _il.Emit(OpCodes.Call, ElementGetter(nativeIndex, numberIndex));
            return StackValueKind.Datum;
        }

        // Numeric array and native indexer paths never need the context.
        // Pass its address through to the cold property helpers so the JIT
        // can keep the loop index in a register across array writes.
        private void EmitIndexContext(bool numeric)
        {
            if (numeric) _il.Emit(OpCodes.Ldarga_S, (byte)0);
            else _il.Emit(OpCodes.Ldarg_0);
        }

        private static MethodInfo ElementGetter(bool nativeIndex, bool numberIndex) =>
            nativeIndex ? TypedRuntimeMetadata.GetElementIndex :
            numberIndex ? TypedRuntimeMetadata.GetElementNumber : TypedRuntimeMetadata.GetElementContext;

        private static MethodInfo ElementSetter(bool nativeIndex, bool numberIndex) =>
            nativeIndex ? TypedRuntimeMetadata.SetElementIndex :
            numberIndex ? TypedRuntimeMetadata.SetElementNumber : TypedRuntimeMetadata.SetElementContext;

        /// <summary>
        /// Reports whether an index is already a native <c>int</c>. The runtime
        /// element helpers truncate their double index anyway, so an integer
        /// index can skip the widen-then-truncate pair entirely.
        /// </summary>
        private bool IsNativeIndex(Expression index)
        {
            return _code.GetExpressionType(index) == FlowValueType.Int32;
        }

        private StackValueKind EmitSetElement(SetElementExpression expression, bool materializeVoid)
        {
            if (TryGetNativeIndexer(expression.Object, expression.Index, out var nativeOwner))
                return EmitNativeIndexWrite(expression, nativeOwner, materializeVoid);
            if (_code.GetShape(_module, expression.Object) is { } shape)
                return EmitIndexedField(shape, expression.Object, expression.Index, expression);
            var receiverType = _code.GetExpressionType(expression.Object);

            if (FlowValueTypeFacts.IsPackedArray(receiverType) &&
                FlowValueTypeFacts.IsKnownNumeric(_code.GetExpressionType(expression.Index)))
            {
                return EmitPackedSetElement(expression, receiverType, materializeVoid);
            }

            EmitDatum(expression.Object);
            var nativeIndex = IsNativeIndex(expression.Index);
            var numberIndex = !nativeIndex &&
                FlowValueTypeFacts.IsNumberCompatible(_code.GetExpressionType(expression.Index));
            if (nativeIndex) EmitInt32Value(expression.Index);
            else if (numberIndex) EmitNumber(expression.Index);
            else EmitDatum(expression.Index);
            EmitIndexContext(nativeIndex || numberIndex);
            EmitDatum(expression.Value);
            _il.Emit(OpCodes.Call, ElementSetter(nativeIndex, numberIndex));
            return StackValueKind.Datum;
        }

        private StackValueKind EmitPackedGetElement(
            Expression receiver,
            Expression index,
            FlowValueType arrayType)
        {
            _observer?.Site(_function, EmissionSite.PackedRead, receiver.Parent ?? receiver);
            var items = EmitPackedReceiver(receiver, arrayType);
            EmitArrayIndex(index);
            EmitDeferredPackedStorage(items);
            return EmitPackedElementLoad(arrayType);
        }

        private StackValueKind EmitPackedElementLoad(FlowValueType arrayType)
        {
            switch (arrayType)
            {
                case FlowValueType.Int32Array:
                    _il.Emit(OpCodes.Ldelem_I4);
                    return StackValueKind.Int32;
                case FlowValueType.Int8Array:
                    _il.Emit(OpCodes.Ldelem_I1);
                    return StackValueKind.Int32;
                case FlowValueType.Float32Array:
                    _il.Emit(OpCodes.Ldelem_R4);
                    _il.Emit(OpCodes.Conv_R8);
                    return StackValueKind.Number;
                case FlowValueType.Float64Array:
                    _il.Emit(OpCodes.Ldelem_R8);
                    return StackValueKind.Number;
                case FlowValueType.BooleanArray:
                    _il.Emit(OpCodes.Ldelem_U1);
                    return StackValueKind.Boolean;
                case FlowValueType.UInt8Array:
                    _il.Emit(OpCodes.Ldelem_U1);
                    return StackValueKind.Int32;
                case FlowValueType.Int16Array:
                    _il.Emit(OpCodes.Ldelem_I2);
                    return StackValueKind.Int32;
                case FlowValueType.UInt16Array:
                    _il.Emit(OpCodes.Ldelem_U2);
                    return StackValueKind.Int32;
                case FlowValueType.UInt32Array:
                    _il.Emit(OpCodes.Ldelem_U4);
                    return StackValueKind.UInt32;
                case FlowValueType.Int64Array:
                    _il.Emit(OpCodes.Ldelem_I8);
                    return StackValueKind.Int64;
                case FlowValueType.UInt64Array:
                    _il.Emit(OpCodes.Ldelem_I8);
                    return StackValueKind.UInt64;
                default:
                    throw new NotSupportedException("Unknown packed-array element type.");
            }
        }

        private static bool UsesNumericArrayCoercion(FlowValueType type) =>
            FlowValueTypeFacts.IsNumberCompatible(FlowValueTypeFacts.GetPackedElementType(type));

        private StackValueKind EmitPackedSetElement(
            SetElementExpression expression,
            FlowValueType arrayType,
            bool materializeValue)
        {
            _observer?.Site(_function, EmissionSite.PackedWrite, expression);
            // A Boolean store requires truthiness, and exact integers must check
            // the original datum including its tag, even when a double is cached.
            LocalBuilder cachedNumber = null;
            if (UsesNumericArrayCoercion(arrayType))
                TryGetCachedParameter(expression.Value, out cachedNumber, out _);
            var items = EmitPackedReceiver(expression.Object, arrayType);
            var indexKind = EmitExpression(expression.Index);
            var valueKind = EmitExpression(expression.Value);
            // A checked 64-bit conversion can throw. Resolve the element address
            // after evaluating the RHS but before converting it, even for null buffers.
            bool byAddress = arrayType is FlowValueType.Int64Array or FlowValueType.UInt64Array &&
                !MatchesExact64(valueKind, FlowValueTypeFacts.GetPackedElementType(arrayType));
            if (items == null && indexKind == StackValueKind.Int32 && !materializeValue && cachedNumber == null && !byAddress)
            {
                EmitPackedElementStore(arrayType, valueKind);
                return StackValueKind.Void;
            }

            var value = DeclareLocal(GetStackClrType(valueKind));
            _il.Emit(OpCodes.Stloc, value);
            EmitIndexConversion(indexKind);
            EmitDeferredPackedStorage(items);
            if (byAddress)
                _il.Emit(OpCodes.Ldelema, TypedRuntimeMetadata.PackedArray(arrayType).Items.FieldType.GetElementType());
            bool useNumber = valueKind == StackValueKind.Datum && cachedNumber != null;
            _il.Emit(OpCodes.Ldloc, useNumber ? cachedNumber : value);
            EmitPackedElementStore(arrayType, useNumber ? StackValueKind.Number : valueKind, byAddress);

            if (!materializeValue) return StackValueKind.Void;
            _il.Emit(OpCodes.Ldloc, value);
            return valueKind;
        }

        private void EmitPackedElementStore(FlowValueType arrayType, StackValueKind storedKind, bool byAddress = false)
        {
            if (arrayType == FlowValueType.Float32Array)
            {
                ConvertStackToNumber(storedKind);
                _il.Emit(OpCodes.Conv_R4);
                _il.Emit(OpCodes.Stelem_R4);
            }
            else if (arrayType == FlowValueType.Float64Array)
            {
                ConvertStackToNumber(storedKind);
                _il.Emit(OpCodes.Stelem_R8);
            }
            else if (arrayType == FlowValueType.BooleanArray)
            {
                ConvertStackToBoolean(storedKind);
                _il.Emit(OpCodes.Stelem_I1);
            }
            else if (arrayType is FlowValueType.Int64Array or FlowValueType.UInt64Array)
            {
                if (arrayType == FlowValueType.Int64Array)
                {
                    ConvertStackToInt64(storedKind);
                }
                else
                {
                    ConvertStackToUInt64(storedKind);
                }
                _il.Emit(byAddress ? OpCodes.Stind_I8 : OpCodes.Stelem_I8);
            }
            else
            {
                ConvertStackToBits(storedKind);
                _il.Emit(arrayType switch
                {
                    FlowValueType.Int8Array or FlowValueType.UInt8Array => OpCodes.Stelem_I1,
                    FlowValueType.Int16Array or FlowValueType.UInt16Array => OpCodes.Stelem_I2,
                    FlowValueType.Int32Array or FlowValueType.UInt32Array => OpCodes.Stelem_I4,
                    _ => throw new NotSupportedException("Unknown packed-array storage type.")
                });
            }
        }

        private void EmitArrayIndex(Expression expression)
        {
            var type = _code.GetExpressionType(expression);
            if (type == FlowValueType.Int32 ||
                (_code.TryGetIntegerRange(expression, out var range) &&
                 range.Min >= int.MinValue && range.Max <= int.MaxValue))
            {
                EmitInt32Value(expression);
                return;
            }
            EmitIndexConversion(EmitExpression(expression));
        }

        // A simple write evaluates its RHS before the indexer runs. Store
        // unproven indices at their original precision until that point.
        private LocalBuilder SaveIndex(Expression expression, out StackValueKind kind)
        {
            kind = EmitExpression(expression);
            var index = DeclareLocal(GetStackClrType(kind));
            _il.Emit(OpCodes.Stloc, index);
            return index;
        }

        private void EmitIndexConversion(StackValueKind kind)
        {
            string method;
            switch (kind)
            {
                case StackValueKind.Int32: return;
                case StackValueKind.UInt32:
                    _il.Emit(OpCodes.Conv_U8);
                    goto case StackValueKind.UInt64;
                case StackValueKind.UInt64: method = nameof(ObjectOps.UnsignedIndex); break;
                case StackValueKind.NumberInt64:
                case StackValueKind.Int64: method = nameof(ObjectOps.SignedIndex); break;
                default:
                    ConvertStackToNumber(kind);
                    method = nameof(ObjectOps.NumberIndex);
                    break;
            }
            _il.Emit(OpCodes.Call, typeof(ObjectOps).GetMethod(method));
        }

        private StackValueKind EmitArrayLiteral(ArrayLiteralExpression expression)
        {
            _observer?.Site(_function, EmissionSite.ArrayConstruction, expression);
            var hasSpread = false;
            for (var i = 0; i < expression.Elements.Count; i++)
            {
                if (expression.Elements[i] is SpreadExpression)
                {
                    hasSpread = true;
                    break;
                }
            }

            EmitInt32(hasSpread ? 0 : expression.Elements.Count);
            _il.Emit(OpCodes.Newobj, TypedRuntimeMetadata.ScriptArrayCapacity);
            for (var i = 0; i < expression.Elements.Count; i++)
            {
                _il.Emit(OpCodes.Dup);
                if (expression.Elements[i] is SpreadExpression spread)
                {
                    EmitDatumAtTDocIndex(spread.Expression, i);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SpreadIntoArray);
                }
                else if (hasSpread)
                {
                    EmitDatumOrNullAtTDocIndex(expression.Elements[i], i);
                    _il.Emit(OpCodes.Callvirt, TypedRuntimeMetadata.ScriptArrayPush);
                }
                else
                {
                    EmitInt32(i);
                    EmitDatumOrNullAtTDocIndex(expression.Elements[i], i);
                    _il.Emit(OpCodes.Callvirt, TypedRuntimeMetadata.ScriptArrayInitializeElement);
                }
            }
            return StackValueKind.Object;
        }

        private StackValueKind EmitMap(MapExpression expression)
        {
            _observer?.Site(_function, EmissionSite.ObjectConstruction, expression, expression.ConstructedType?.DisplayName);
            if (expression.ConstructedType?.Declaration is TypeDeclaration shape)
                return EmitTypedInitializer(expression, _session.CompileSession.Structures[shape]);

            var hasReadOnly = false;
            for (var i = 0; i < expression.Entries.Count; i++)
            {
                if (expression.Entries[i] is MapKeyValueExpression { ReadOnly: true })
                {
                    hasReadOnly = true;
                    break;
                }
            }

            if (!hasReadOnly && TryGetFastObject3(expression, out var first, out var second, out var third))
            {
                EmitFastMapEntryAtTDocPath(first);
                EmitFastMapEntryAtTDocPath(second);
                EmitFastMapEntryAtTDocPath(third);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CreateObject3);
                return StackValueKind.Object;
            }

            _il.Emit(OpCodes.Newobj, TypedRuntimeMetadata.ScriptObjectConstructor);
            for (var i = 0; i < expression.Entries.Count; i++)
            {
                var entry = expression.Entries[i];
                _il.Emit(OpCodes.Dup);
                if (entry is SpreadExpression spread)
                {
                    EmitDatum(spread.Expression);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CopyProperties);
                    continue;
                }

                if (entry is MapKeyValueExpression { ReadOnly: true })
                {
                    _session.Builder.LoadStringConstant(_il, GetMapEntryKey(entry));
                    EmitDatumAtTDocProperty(GetMapEntryValue(entry), GetMapEntryKey(entry));
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Callvirt, TypedRuntimeMetadata.ScriptObjectDefineDatum);
                }
                else
                {
                    _il.Emit(OpCodes.Ldarg_0);
                    _session.Builder.LoadStringConstant(_il, GetMapEntryKey(entry));
                    EmitDatumAtTDocProperty(GetMapEntryValue(entry), GetMapEntryKey(entry));
                    _il.Emit(OpCodes.Callvirt, TypedRuntimeMetadata.ScriptObjectSetProperty);
                }
            }
            return StackValueKind.Object;
        }

        private StackValueKind EmitTypedDocument(TypedDocumentExpression expression)
        {
            var ownsPath = _typedDocumentPath == null;
            if (ownsPath) _typedDocumentPath = "$";
            try
            {
                return EmitTypedDocumentCore(expression);
            }
            finally
            {
                if (ownsPath) _typedDocumentPath = null;
            }
        }

        private StackValueKind EmitTypedDocumentCore(TypedDocumentExpression expression)
        {
            var typeName = expression.TypeName;
            if (string.IsNullOrEmpty(typeName))
            {
                return EmitExpression(expression.Value);
            }

            // Wide integer literals must reach the exact token readers below.
            if (expression.Kind == TypedDocumentValueKind.Literal)
                typeName = typeName switch { "int64" => "Int64", "uint64" => "UInt64", _ => typeName };
            if (expression.Kind == TypedDocumentValueKind.Expression ||
                !IsBuiltInTDocTypeName(typeName) && FlowValueTypeFacts.IsCheckedTypeName(expression.Contract?.Name ?? typeName))
                return EmitBoundary(expression.Value, expression.Contract, StackValueKind.Datum);
            if (expression.Kind == TypedDocumentValueKind.Construction)
            {
                EmitBoundTypedLiteral(typeName, expression.Value);
                return StackValueKind.Datum;
            }
            if (expression.Value is MapExpression { ConstructedType: not null } initializer)
                return EmitMap(initializer);

            // Keep the factory result as the declared CLR reference until an actual Datum boundary.
            if (!IsBuiltInTDocTypeName(typeName) &&
                _session.CompileSession.HostExports.TryGetNativeObject(typeName, out var native) &&
                !native.ClrType.IsAbstract && typeof(INativeTypedDocument).IsAssignableFrom(native.ClrType) &&
                (expression.Value is MapExpression ||
                 expression.Value is ArrayLiteralExpression nativeArray && !HasSpread(nativeArray.Elements) ||
                 IsNativeScalarTDocValue(expression.Value)))
            {
                return EmitTypedNativeDocument(native, expression.Value);
            }

            // A registered CLR alias is built member-by-member.  This avoids
            // allocating a temporary ScriptObject only to immediately reflect
            // it back into the CLR instance.
            if (!IsBuiltInTDocTypeName(typeName) && expression.Value is MapExpression clrObject)
            {
                EmitTypedClrObject(typeName, clrObject);
                return StackValueKind.Datum;
            }

            // A packed literal still has a known target and known length when only
            // one of its elements is dynamic.  Validate that element through the
            // shared binder, but write it straight into the final packed storage
            // instead of first building a ScriptArray of ScriptDatum values.
            if (ContainsTDocExpression(expression.Value) &&
                FlowValueTypeFacts.TryGetPackedArrayType(typeName, out var packedArrayType) &&
                expression.Value is ArrayLiteralExpression packedArrayValue &&
                !HasSpread(packedArrayValue.Elements))
            {
                return EmitBoundTypedPackedArray(packedArrayValue, packedArrayType);
            }

            // Other nested expressions build their natural runtime shape and
            // pass through the shared binder.  This keeps the outer explicit type
            // contract intact and prevents unchecked CIL narrowing.
            if (ContainsTDocExpression(expression.Value) &&
                typeName is not ("Regex" or "HashMap" or "Object" or "Array"))
            {
                EmitBoundTypedLiteral(typeName, expression.Value);
                return StackValueKind.Datum;
            }

            switch (typeName)
            {
                case "Null":
                    EmitNull();
                    return StackValueKind.Datum;
                case "String":
                    return EmitTypedString(expression.Value);
                case "Number":
                    EmitNumber(expression.Value);
                    return StackValueKind.Number;
                case "Int64":
                    if (TypedDocumentLiteralConstants.TryGetInt64(
                        expression.Value,
                        out var int64))
                    {
                        _il.Emit(OpCodes.Ldc_I8, int64);
                    }
                    else
                    {
                        EmitInt64Value(expression.Value);
                    }
                    return StackValueKind.Int64;
                case "UInt64":
                    if (TypedDocumentLiteralConstants.TryGetUInt64(
                        expression.Value,
                        out var uint64))
                    {
                        _il.Emit(OpCodes.Ldc_I8, unchecked((long)uint64));
                    }
                    else
                    {
                        EmitUInt64Value(expression.Value);
                    }
                    return StackValueKind.UInt64;
                case "Boolean":
                    EmitCondition(expression.Value);
                    return StackValueKind.Boolean;
                case "Object":
                    if (expression.Value is not MapExpression objectValue)
                    {
                        throw new NotSupportedException("TDoc Object requires an object value.");
                    }
                    return EmitMap(objectValue);
                case "Array":
                    if (expression.Value is not ArrayLiteralExpression arrayValue)
                    {
                        throw new NotSupportedException("TDoc Array requires an array value.");
                    }
                    return EmitArrayLiteral(arrayValue);
                case "Int32Array":
                    return EmitTypedPackedArray(expression.Value, FlowValueType.Int32Array);
                case "Int8Array":
                    return EmitTypedPackedArray(expression.Value, FlowValueType.Int8Array);
                case "Float32Array":
                    return EmitTypedPackedArray(expression.Value, FlowValueType.Float32Array);
                case "Float64Array":
                    return EmitTypedPackedArray(expression.Value, FlowValueType.Float64Array);
                case "BooleanArray":
                    return EmitTypedPackedArray(expression.Value, FlowValueType.BooleanArray);
                case "UInt8Array":
                    return EmitTypedPackedArray(expression.Value, FlowValueType.UInt8Array);
                case "Int16Array":
                    return EmitTypedPackedArray(expression.Value, FlowValueType.Int16Array);
                case "UInt16Array":
                    return EmitTypedPackedArray(expression.Value, FlowValueType.UInt16Array);
                case "UInt32Array":
                    return EmitTypedPackedArray(expression.Value, FlowValueType.UInt32Array);
                case "Int64Array":
                    return EmitTypedPackedArray(expression.Value, FlowValueType.Int64Array);
                case "UInt64Array":
                    return EmitTypedPackedArray(expression.Value, FlowValueType.UInt64Array);
                case "StringBuffer":
                case "Path":
                    EmitTypedGlobalConstructor(typeName, expression.Value);
                    return StackValueKind.Datum;
                case "Date":
                    if (TypedDocumentLiteralConstants.TryGetDateTicks(expression.Value, out var ticks))
                    {
                        _il.Emit(OpCodes.Ldc_I8, ticks);
                        _il.Emit(OpCodes.Newobj, TypedRuntimeMetadata.ScriptDateTicksConstructor);
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromObject);
                        return StackValueKind.Datum;
                    }
                    EmitBoundTypedLiteral(typeName, expression.Value);
                    return StackValueKind.Datum;
                case "Regex":
                    EmitTypedRegex(expression.Value);
                    return StackValueKind.Datum;
                case "HashMap":
                    EmitTypedHashMap(expression.Value);
                    return StackValueKind.Datum;
                default:
                    // Host aliases use the same binding contract as standalone
                    // TDoc and are resolved against the current engine registry.
                    EmitBoundTypedLiteral(typeName, expression.Value);
                    return StackValueKind.Datum;
            }
        }

        private void EmitBoundTypedLiteral(string typeName, Expression value)
        {
            var path = _typedDocumentPath ?? "$";
            _il.Emit(OpCodes.Ldarg_0);
            _session.Builder.LoadStringConstant(_il, typeName);
            EmitDatum(value);
            _session.Builder.LoadStringConstant(_il, path);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.BindTypedDocumentAtPath);
        }

        private void EmitTypedClrObject(string alias, MapExpression expression)
        {
            var target = DeclareLocal(typeof(ClrInstanceObject));
            _il.Emit(OpCodes.Ldarg_0);
            _session.Builder.LoadStringConstant(_il, alias);
            _session.Builder.LoadStringConstant(_il, _typedDocumentPath ?? "$");
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CreateTypedDocumentClrObject);
            _il.Emit(OpCodes.Stloc, target);

            for (var i = 0; i < expression.Entries.Count; i++)
            {
                if (expression.Entries[i] is not MapKeyValueExpression entry)
                {
                    throw new NotSupportedException("TDoc CLR aliases require named members.");
                }

                _il.Emit(OpCodes.Ldloc, target);
                _session.Builder.LoadStringConstant(_il, alias);
                _session.Builder.LoadStringConstant(_il, entry.Key.Value);
                _il.Emit(entry.ReadOnly ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                EmitDatumAtTDocProperty(entry.Value, entry.Key.Value);
                _session.Builder.LoadStringConstant(
                    _il,
                    AppendTDocPropertyPath(_typedDocumentPath ?? "$", entry.Key.Value));
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SetTypedDocumentClrMember);
            }

            _il.Emit(OpCodes.Ldloc, target);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromObject);
        }

        private StackValueKind EmitTypedNativeDocument(HostNativeObjectDescriptor native, Expression body)
        {
            var target = DeclareLocal(typeof(INativeTypedDocument));
            _il.Emit(OpCodes.Ldarg_0);
            _session.Builder.LoadStringConstant(_il, native.TypeName);
            _session.Builder.LoadStringConstant(_il, _typedDocumentPath ?? "$");
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CreateTypedDocumentNativeObject);
            _il.Emit(OpCodes.Stloc, target);

            if (body is MapExpression map)
            {
                for (var i = 0; i < map.Entries.Count; i++)
                {
                    if (map.Entries[i] is not MapKeyValueExpression entry)
                    {
                        throw new NotSupportedException("TDoc native types require named members.");
                    }

                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldfld, TypedRuntimeMetadata.ContextEngine);
                    _il.Emit(OpCodes.Ldloc, target);
                    _session.Builder.LoadStringConstant(_il, entry.Key.Value);
                    _il.Emit(entry.ReadOnly ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    EmitDatumAtTDocProperty(entry.Value, entry.Key.Value);
                    _session.Builder.LoadStringConstant(
                        _il,
                        AppendTDocPropertyPath(_typedDocumentPath ?? "$", entry.Key.Value));
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ReadTypedDocumentNativeMember);
                }
            }
            else if (body is ArrayLiteralExpression array)
            {
                for (var i = 0; i < array.Elements.Count; i++)
                {
                    _il.Emit(OpCodes.Ldloc, target);
                    _il.Emit(OpCodes.Ldc_I4, i);
                    EmitDatumAtTDocIndex(array.Elements[i], i);
                    _session.Builder.LoadStringConstant(
                        _il,
                        (_typedDocumentPath ?? "$") + "[" + i + "]");
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ReadTypedDocumentNativeElement);
                }
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, target);
                EmitDatum(body);
                _session.Builder.LoadStringConstant(_il, _typedDocumentPath ?? "$");
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ReadTypedDocumentNativeValue);
            }

            _il.Emit(OpCodes.Ldloc, target);
            _il.Emit(OpCodes.Castclass, native.ClrType);
            return NativeReferenceKind(native);
        }

        private static bool IsNativeScalarTDocValue(Expression value)
        {
            if (value is LiteralExpression literal)
            {
                return literal.Token is NullToken or BooleanToken or NumberToken or StringToken;
            }

            return value is UnaryExpression unary &&
                unary.Operator == Operator.Negate &&
                unary.Expression is LiteralExpression { Token: NumberToken };
        }

        private static bool IsBuiltInTDocTypeName(string typeName)
        {
            return typeName is "Null" or "Object" or "Array" or "String" or "Number" or
                "Int64" or "UInt64" or "Boolean" or "StringBuffer" or "Date" or "Regex" or "Path" or "HashMap" or
                "Int32Array" or "Int8Array" or "Float32Array" or "Float64Array" or "BooleanArray" or
                "UInt8Array" or "Int16Array" or "UInt16Array" or "UInt32Array" or
                "Int64Array" or "UInt64Array";
        }

        private static bool ContainsTDocExpression(Expression value)
        {
            if (value is TypedDocumentExpression tdoc)
            {
                return tdoc.IsComputed || ContainsTDocExpression(tdoc.Value);
            }
            if (value is ArrayLiteralExpression array)
            {
                for (var i = 0; i < array.Elements.Count; i++)
                {
                    if (ContainsTDocExpression(array.Elements[i])) return true;
                }
            }
            else if (value is MapExpression map)
            {
                for (var i = 0; i < map.Entries.Count; i++)
                {
                    if (ContainsTDocExpression(map.Entries[i])) return true;
                }
            }
            else if (value is MapKeyValueExpression entry)
            {
                return ContainsTDocExpression(entry.Value);
            }
            else if (value is SpreadExpression spread)
            {
                return ContainsTDocExpression(spread.Expression);
            }
            return false;
        }

        private StackValueKind EmitTypedString(Expression expression)
        {
            var kind = EmitExpression(expression);
            if (kind == StackValueKind.String) return kind;
            ConvertToDatum(kind);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumToString);
            return StackValueKind.String;
        }

        private void EmitTypedGlobalConstructor(string typeName, Expression value)
        {
            _il.Emit(OpCodes.Ldarg_0);
            _session.Builder.LoadStringConstant(_il, typeName);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetGlobal);
            _il.Emit(OpCodes.Ldarg_0);
            EmitDatum(value);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.New1);
        }

        private void EmitTypedRegex(Expression value)
        {
            if (value is not MapExpression map)
            {
                throw new NotSupportedException("TDoc Regex requires an object value.");
            }

            Expression pattern = null;
            Expression flags = null;
            for (var i = 0; i < map.Entries.Count; i++)
            {
                if (map.Entries[i] is not MapKeyValueExpression entry) continue;
                if (StringComparer.Ordinal.Equals(entry.Key.Value, "pattern")) pattern = entry.Value;
                else if (StringComparer.Ordinal.Equals(entry.Key.Value, "flags")) flags = entry.Value;
            }
            if (pattern == null) throw new NotSupportedException("TDoc Regex requires 'pattern'.");

            _il.Emit(OpCodes.Ldarg_0);
            _session.Builder.LoadStringConstant(_il, "Regex");
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetGlobal);
            _il.Emit(OpCodes.Ldarg_0);
            EmitDatum(pattern);
            if (flags == null) EmitNull();
            else EmitDatum(flags);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.New2);
        }

        private void EmitTypedHashMap(Expression value)
        {
            if (value is not ArrayLiteralExpression entries)
            {
                throw new NotSupportedException("TDoc HashMap requires an array value.");
            }

            EmitInt32(entries.Elements.Count);
            _il.Emit(OpCodes.Newobj, TypedRuntimeMetadata.ScriptHashMapConstructor);
            for (var i = 0; i < entries.Elements.Count; i++)
            {
                var pair = entries.Elements[i] is TypedDocumentExpression pairTDoc
                    ? pairTDoc.Value
                    : entries.Elements[i];
                if (pair is not ArrayLiteralExpression pairArray || pairArray.Elements.Count != 2)
                {
                    throw new NotSupportedException("TDoc HashMap entries must contain two values.");
                }
                _il.Emit(OpCodes.Dup);
                EmitDatum(pairArray.Elements[0]);
                EmitDatum(pairArray.Elements[1]);
                _il.Emit(OpCodes.Callvirt, TypedRuntimeMetadata.ScriptHashMapPut);
            }
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromObject);
        }

        private StackValueKind EmitTypedPackedArray(Expression expression, FlowValueType arrayType)
        {
            if (expression is not ArrayLiteralExpression array)
            {
                throw new NotSupportedException("TDoc packed array requires an array value.");
            }

            var elementType = TypedRuntimeMetadata.PackedArray(arrayType).Items.FieldType.GetElementType();
            EmitInt32(array.Elements.Count);
            if (_directMode)
            {
                _il.Emit(OpCodes.Newarr, elementType);
            }
            else
            {
                _il.Emit(OpCodes.Newobj, TypedRuntimeMetadata.PackedArray(arrayType).Constructor);
            }

            for (var i = 0; i < array.Elements.Count; i++)
            {
                _il.Emit(OpCodes.Dup);
                if (!_directMode)
                {
                    _il.Emit(OpCodes.Ldfld, TypedRuntimeMetadata.PackedArray(arrayType).Items);
                }
                EmitInt32(i);
                EmitTypedPackedArrayElementStore(arrayType, array.Elements[i]);
            }
            return GetPackedLocalStackKind(arrayType);
        }

        private StackValueKind EmitBoundTypedPackedArray(
            ArrayLiteralExpression array,
            FlowValueType arrayType)
        {
            // Even in a native-direct method, an array containing expressions is
            // a dynamic boundary.  Keep the wrapper here so it can be converted to
            // a ScriptDatum without rebuilding a temporary ScriptArray.
            var target = DeclareLocal(TypedRuntimeMetadata.PackedArray(arrayType).Items.DeclaringType);
            var basePath = _typedDocumentPath ?? "$";
            EmitInt32(array.Elements.Count);
            _il.Emit(OpCodes.Newobj, TypedRuntimeMetadata.PackedArray(arrayType).Constructor);
            _il.Emit(OpCodes.Stloc, target);

            for (var i = 0; i < array.Elements.Count; i++)
            {
                var value = array.Elements[i];
                if (!ContainsTDocExpression(value))
                {
                    _il.Emit(OpCodes.Ldloc, target);
                    _il.Emit(OpCodes.Ldfld, TypedRuntimeMetadata.PackedArray(arrayType).Items);
                    EmitInt32(i);
                    EmitTypedPackedArrayElementStore(arrayType, value);
                    continue;
                }

                var input = value is TypedDocumentExpression { Kind: TypedDocumentValueKind.Expression } element
                    ? element.Value : value;
                var accepted = arrayType switch
                {
                    FlowValueType.BooleanArray => FlowValueTypeFacts.NumberStorage | FlowValueType.Boolean,
                    FlowValueType.Float32Array or FlowValueType.Float64Array => FlowValueTypeFacts.NumberStorage,
                    _ => FlowValueTypeFacts.NumberStorage | FlowValueType.Int64 | FlowValueType.UInt64
                };
                var actual = GetDocumentInputType(input);
                if (actual != FlowValueType.None && (accepted & actual) == 0)
                    throw new AuroraCompilationException(AuroraCompilationStage.Emission, input,
                        $"TDoc type mismatch at {basePath}[{i}]: {arrayType} cannot store {actual}.", "AS2108");
                _il.Emit(OpCodes.Ldloc, target);
                EmitInt32(i);
                EmitDatumAtTDocIndex(value, i);
                _session.Builder.LoadStringConstant(_il, basePath);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SetTypedDocumentPackedElement);
            }

            _il.Emit(OpCodes.Ldloc, target);
            return TypedRuntimeMetadata.PackedArray(arrayType).WrapperKind;
        }

        private void EmitTypedPackedArrayElementStore(FlowValueType arrayType, Expression value)
        {
            if (arrayType == FlowValueType.BooleanArray)
            {
                EmitCondition(value);
                _il.Emit(OpCodes.Stelem_I1);
                return;
            }
            if (arrayType == FlowValueType.Float32Array)
            {
                EmitNumber(value);
                _il.Emit(OpCodes.Conv_R4);
                _il.Emit(OpCodes.Stelem_R4);
                return;
            }
            if (arrayType == FlowValueType.Float64Array)
            {
                EmitNumber(value);
                _il.Emit(OpCodes.Stelem_R8);
                return;
            }
            if (arrayType == FlowValueType.UInt8Array)
            {
                EmitInt32Value(value);
                _il.Emit(OpCodes.Stelem_I1);
                return;
            }
            if (arrayType == FlowValueType.Int16Array)
            {
                EmitInt32Value(value);
                _il.Emit(OpCodes.Stelem_I2);
                return;
            }
            if (arrayType == FlowValueType.UInt16Array)
            {
                EmitInt32Value(value);
                _il.Emit(OpCodes.Stelem_I2);
                return;
            }
            if (arrayType == FlowValueType.UInt32Array)
            {
                EmitNumber(value);
                _il.Emit(OpCodes.Conv_U4);
                _il.Emit(OpCodes.Stelem_I4);
                return;
            }
            if (arrayType == FlowValueType.Int64Array)
            {
                if (TypedDocumentLiteralConstants.TryGetInt64(value, out var int64))
                {
                    _il.Emit(OpCodes.Ldc_I8, int64);
                }
                else
                {
                    EmitNumber(value);
                    _il.Emit(OpCodes.Conv_I8);
                }
                _il.Emit(OpCodes.Stelem_I8);
                return;
            }
            if (arrayType == FlowValueType.UInt64Array)
            {
                if (TypedDocumentLiteralConstants.TryGetUInt64(value, out var uint64))
                {
                    _il.Emit(OpCodes.Ldc_I8, unchecked((long)uint64));
                }
                else
                {
                    EmitNumber(value);
                    _il.Emit(OpCodes.Conv_U8);
                }
                _il.Emit(OpCodes.Stelem_I8);
                return;
            }

            EmitInt32Value(value);
            _il.Emit(arrayType == FlowValueType.Int8Array
                ? OpCodes.Stelem_I1
                : OpCodes.Stelem_I4);
        }

        private void EmitFastMapEntryAtTDocPath(MapKeyValueExpression entry)
        {
            _session.Builder.LoadStringConstant(_il, entry.Key.Value);
            EmitDatumAtTDocProperty(entry.Value, entry.Key.Value);
        }

        private void EmitDatumAtTDocProperty(Expression expression, string propertyName)
        {
            if (_typedDocumentPath == null)
            {
                EmitDatum(expression);
                return;
            }

            var previous = _typedDocumentPath;
            _typedDocumentPath = AppendTDocPropertyPath(previous, propertyName);
            try { EmitDatum(expression); }
            finally { _typedDocumentPath = previous; }
        }

        private void EmitDatumAtTDocIndex(Expression expression, int index)
        {
            if (_typedDocumentPath == null)
            {
                EmitDatum(expression);
                return;
            }

            var previous = _typedDocumentPath;
            _typedDocumentPath = previous + "[" + index + "]";
            try { EmitDatum(expression); }
            finally { _typedDocumentPath = previous; }
        }

        private void EmitDatumOrNullAtTDocIndex(Expression expression, int index)
        {
            if (expression == null)
            {
                EmitNull();
                return;
            }
            EmitDatumAtTDocIndex(expression, index);
        }

        private static string AppendTDocPropertyPath(string path, string propertyName)
        {
            if (TypedDocumentPath.IsIdentifier(propertyName))
            {
                return path + "." + propertyName;
            }

            var builder = new StringBuilder(path.Length + (propertyName?.Length ?? 0) + 4);
            builder.Append(path).Append("[\"");
            foreach (var value in propertyName ?? string.Empty)
            {
                if (value is '\\' or '"') builder.Append('\\');
                builder.Append(value);
            }
            return builder.Append("\"]").ToString();
        }

        private StackValueKind EmitIncluded(Expression value, Expression collection)
        {
            EmitDatum(collection);
            EmitDatum(value);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Includes);
            return StackValueKind.Boolean;
        }

        private StackValueKind EmitTemplateString(TemplateStringExpression expression)
        {
            var elementCount = 0;
            for (var i = 0; i < expression.Parts.Count; i++)
            {
                var part = expression.Parts[i];
                if (!part.IsLiteral || part.Literal.Length != 0) elementCount++;
            }

            if (elementCount == 0)
            {
                _session.Builder.LoadStringConstant(_il, string.Empty);
                return StackValueKind.String;
            }
            if (elementCount <= 4)
            {
                for (var i = 0; i < expression.Parts.Count; i++)
                {
                    EmitTemplatePart(expression.Parts[i]);
                }
                if (elementCount == 2) _il.Emit(OpCodes.Call, TypedRuntimeMetadata.StringConcat2);
                else if (elementCount == 3) _il.Emit(OpCodes.Call, TypedRuntimeMetadata.StringConcat3);
                else if (elementCount == 4) _il.Emit(OpCodes.Call, TypedRuntimeMetadata.StringConcat4);
                return StackValueKind.String;
            }

            var values = new LocalBuilder[expression.Parts.Count];
            var literalLength = 0;
            for (var i = 0; i < expression.Parts.Count; i++)
            {
                var part = expression.Parts[i];
                if (part.IsLiteral)
                {
                    literalLength += part.Literal.Length;
                    continue;
                }
                EmitFormattedString(part.Expression);
                values[i] = DeclareLocal(typeof(string));
                _il.Emit(OpCodes.Stloc, values[i]);
            }

            EmitInt32(literalLength);
            for (var i = 0; i < values.Length; i++)
            {
                if (values[i] == null) continue;
                _il.Emit(OpCodes.Ldloc, values[i]);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.StringLength);
                _il.Emit(OpCodes.Add);
            }
            _il.Emit(OpCodes.Newobj, TypedRuntimeMetadata.StringBuilderCapacity);
            for (var i = 0; i < expression.Parts.Count; i++)
            {
                var part = expression.Parts[i];
                if (part.IsLiteral)
                {
                    if (part.Literal.Length == 0) continue;
                    _session.Builder.LoadStringConstant(_il, part.Literal);
                }
                else
                {
                    _il.Emit(OpCodes.Ldloc, values[i]);
                }
                _il.Emit(OpCodes.Callvirt, TypedRuntimeMetadata.StringBuilderAppend);
            }
            _il.Emit(OpCodes.Callvirt, TypedRuntimeMetadata.StringBuilderToString);
            return StackValueKind.String;
        }

        private void EmitTemplatePart(TemplateStringPart part)
        {
            if (part.IsLiteral)
            {
                if (part.Literal.Length != 0) _session.Builder.LoadStringConstant(_il, part.Literal);
                return;
            }
            EmitFormattedString(part.Expression);
        }

        private void EmitFormattedString(Expression expression)
        {
            EmitString(expression);
            if (!_code.Expressions.IsNonNull(expression))
                _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.FormatString)));
        }
        private void EmitString(Expression expression)
        {
            var kind = EmitExpression(expression, StackValueKind.String);
            if (kind == StackValueKind.String) return;
            ConvertToDatum(kind);
            _il.Emit(OpCodes.Call, _code.GetExpressionType(expression) is FlowValueType.String or FlowValueType.Null
                ? TypedRuntimeMetadata.GetStringValue
                : TypedRuntimeMetadata.DatumToString);
        }

        private void EmitDatumOrNull(Expression expression)
        {
            if (expression == null) EmitNull();
            else EmitDatum(expression);
        }

        private void EmitExpressionDiscarded(Expression expression)
        {
            if (_code.UnusedStores?.Contains(expression) == true) return;
            if (expression is SetPropertyExpression set && TryGetScalarDefinition(set, out var value))
            {
                EmitScalarDefinition(value);
                return;
            }
            if (expression != null && EmitExpression(expression, StackValueKind.Void) != StackValueKind.Void)
                _il.Emit(OpCodes.Pop);
        }

        // Delay potentially failing checks until all argument expressions have run.
        // Keep the first operand on the stack, spilling only its successors.
        private static void EmitArgumentCheck(ILGenerator il, MethodInfo method)
        {
            if (method.IsGenericMethod && method.Name == nameof(TypeCheckOps.GetNativeReference))
                il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, method);
        }

        private struct ArgumentChecks
        {
            private MethodInfo _first;
            private (LocalBuilder Value, MethodInfo Check)[] _tail;
            private int _start;
            public readonly bool Pending => _first != null;

            public void Record(TypedCilEmitter emitter, int index, int count, Type type, MethodInfo check)
            {
                if (_first == null)
                {
                    _first = check;
                    _start = index + 1;
                    return;
                }
                _tail ??= new (LocalBuilder, MethodInfo)[count - _start];
                var local = emitter.DeclareLocal(type);
                emitter._il.Emit(OpCodes.Stloc, local);
                _tail[index - _start] = (local, check);
            }

            public readonly void Apply(ILGenerator il)
            {
                if (_first == null) return;
                EmitArgumentCheck(il, _first);
                if (_tail == null) return;
                foreach (var (local, check) in _tail)
                {
                    il.Emit(OpCodes.Ldloc, local);
                    if (check != null) EmitArgumentCheck(il, check);
                }
            }
        }

        private (Type Source, MethodInfo Check) Float32ArgumentCheck(Expression argument) =>
            FlowValueTypeFacts.IsNumberCompatible(_code.GetExpressionType(argument))
                ? (typeof(double), TypedRuntimeMetadata.RoundFloat32)
                : (typeof(ScriptDatum), TypedRuntimeMetadata.CheckFloat32Value);

        private (Type Source, MethodInfo Check) NarrowArgumentCheck(Expression argument, NarrowIntegerInfo narrow) =>
            _code.GetExpressionType(argument) switch
            {
                FlowValueType.Int32 => (typeof(int), narrow.FromInt32),
                FlowValueType.Number or FlowValueType.UInt32 => (typeof(double), narrow.FromNumber),
                _ => (typeof(ScriptDatum), narrow.Read)
            };

        private void EmitUncheckedArgument(Expression argument, Type source)
        {
            if (source == typeof(int)) EmitInt32Value(argument);
            else if (source == typeof(double)) EmitNumber(argument);
            else EmitDatum(argument);
        }

        private StackValueKind EmitDirectCall(
            FunctionCallExpression call, FunctionPlan function, NativeEntry prepared, bool materializeVoid)
        {
            _observer?.Site(_function, EmissionSite.DirectCall, call, function.Name);
            if (function.Module.Equals(_module.Id))
                RecordModuleStateCall(function.Id);
            var parameterCount = prepared.ParameterTypes.Length;
            var argumentCount = call.Arguments.Count;
            var commonCount = Math.Min(parameterCount, argumentCount);
            _il.Emit(OpCodes.Ldarg_0);
            // Only a later observable evaluation requires delaying a failing
            // contract. Plain local reads and literals cannot throw or write.
            var lastEffect = argumentCount - 1;
            while (lastEffect > 0 && (call.Arguments[lastEffect] is LiteralExpression ||
                call.Arguments[lastEffect] is NameExpression name && _code.GetName(name).IsLocal &&
                OperationEffects.IsPrimitive(_code.GetExpressionType(name))))
                lastEffect--;

            ArgumentChecks checks = default;
            for (var i = 0; i < commonCount; i++)
            {
                var argument = call.Arguments[i];
                var parameter = prepared.ParameterTypes[i];
                Type source = null;
                MethodInfo check = null;
                var contract = (function.CallableType?.Parameters ?? function.Declaration.Parameters)[i].DeclaredType;
                if (contract?.Name == "float32" && !HasCheckedContract(argument, contract))
                    (source, check) = Float32ArgumentCheck(argument);
                else if (NarrowIntegerInfo.For(contract?.Name) is { } narrow &&
                    !FitsNarrowInteger(argument, narrow))
                {
                    (source, check) = NarrowArgumentCheck(argument, narrow);
                }
                else if (!parameter.IsCoercion && FlowValueTypeFacts.IsNativeDirectParameter(parameter) &&
                    _code.GetExpressionType(argument) == FlowValueType.Dynamic)
                {
                    source = typeof(ScriptDatum);
                    check = TypedRuntimeMetadata.GetScalarCheck(parameter.Type) ??
                        GetPackedToStorageMethod(parameter.Type, source);
                }
                else if (checks.Pending || i < lastEffect)
                    check = GetArgumentCheck(argument, parameter, out source);
                if (check == null) EmitDirectArgument(argument, parameter);
                else EmitUncheckedArgument(argument, source);
                if (checks.Pending || check != null)
                    checks.Record(this, i, commonCount, check == null ? GetNativeParameterType(parameter) : source, check);
            }
            for (var i = parameterCount; i < argumentCount; i++)
                EmitExpressionDiscarded(call.Arguments[i]);
            checks.Apply(_il);

            for (var i = commonCount; i < parameterCount; i++)
            {
                var defaultValue =
                    function.Declaration.Parameters[i].Initializer;
                if (defaultValue == null)
                {
                    // Missing required script arguments are null. A parameter
                    // inferred as native cannot reach this path.
                    EmitNull();
                    if (prepared.ParameterTypes[i].NativeObject != null)
                        EmitDatumToNativeParameter(_il, prepared.ParameterTypes[i]);
                }
                else
                {
                    EmitDirectArgument(
                        defaultValue,
                        prepared.ParameterTypes[i]);
                }
            }

            _il.Emit(OpCodes.Call, prepared.Method);
            if (prepared.Method.ReturnType == typeof(float)) _il.Emit(OpCodes.Conv_R8);
            if (prepared.ReturnKind == StackValueKind.Void &&
                materializeVoid)
            {
                EmitNull();
                return StackValueKind.Datum;
            }
            return prepared.ReturnKind;
        }

        // Both local and imported calls must use the ABI chosen for the callee,
        // including coercions and any narrower machine return type.
        private bool TryGetNativeCall(FunctionCallExpression call, out FunctionPlan function, out NativeEntry entry)
        {
            entry = null;
            if (_function.DirectLambdaCalls?.TryGetValue(call, out function) == true)
            {
                entry = _directMethods[function.ModuleIndex].Entry;
                return entry != null &&
                    FlowValueTypeFacts.CanPassArguments(call, function, entry.ParameterTypes, _code, scalarLambda: true);
            }
            if (_function.ImportedNativeCalls.TryGetValue(call, out function))
            {
                if (!function.NativeEntryModuleStateResolved || function.NativeEntryUsesModuleState)
                    return false;
                entry = function.NativeEntry;
            }
            else if (call.Target is NameExpression name && !call.HasSpread)
            {
                var index = _module.GetFunctionIndex(_code.GetName(name).DirectFunction);
                if (index < 0) return false;
                function = _module.Functions[index];
                entry = _directMethods[index].Entry;
            }
            return entry != null && FlowValueTypeFacts.CanPassArguments(call, function, entry.ParameterTypes, _code);
        }

        private MethodInfo GetArgumentCheck(Expression argument, DirectParameterType parameter, out Type source)
        {
            source = typeof(ScriptDatum);
            if (parameter.NativeObject is { } native)
                return IsNativeAssignable(argument, native) ? null :
                    _session.GetNativeExtractor(native.ClrType);
            if (parameter.IsCoercion || parameter.Type is not
                (FlowValueType.Int32 or FlowValueType.UInt32 or FlowValueType.Int64 or FlowValueType.UInt64))
                return null;
            var actual = _code.GetExpressionType(argument);
            if (actual == parameter.Type) return null;
            // Keep exact 64-bit operands out of the double conversion path.
            if (actual == FlowValueType.Int64) return TypedRuntimeMetadata.CheckUInt64Value;
            if (actual == FlowValueType.UInt64) return TypedRuntimeMetadata.CheckInt64Value;
            source = typeof(double);
            return parameter.Type switch
            {
                FlowValueType.Int32 => TypedRuntimeMetadata.CheckInt32Number,
                FlowValueType.UInt32 => TypedRuntimeMetadata.CheckUInt32Number,
                FlowValueType.Int64 when actual == FlowValueType.Number => TypedRuntimeMetadata.CheckInt64Number,
                FlowValueType.UInt64 when actual != FlowValueType.UInt32 => TypedRuntimeMetadata.CheckUInt64Number,
                _ => null // Widening conversions cannot fail.
            };
        }

        private void EmitDirectArgument(
            Expression argument,
            DirectParameterType parameter)
        {
            if (parameter.NativeObject is { } native)
            {
                if (IsNativeAssignable(argument, native))
                    EmitNativeObjectReference(argument, native);
                else
                {
                    EmitDatum(argument);
                    EmitDatumToNativeParameter(_il, parameter);
                }
                return;
            }
            if (parameter.IsInt32Coercion)
            {
                EmitInt32Operand(argument);
            }
            else if (parameter.Type == FlowValueType.Int32)
            {
                if (_code.GetExpressionType(argument) == FlowValueType.Int32)
                {
                    EmitInt32Value(argument);
                }
                else
                {
                    // The declared int32 boundary rejects fractions and
                    // out-of-range values instead of truncating them.
                    EmitCheckedInt32(argument);
                }
            }
            else if (parameter.Type == FlowValueType.UInt32)
            {
                if (_code.GetExpressionType(argument) == FlowValueType.UInt32)
                {
                    EmitUInt32Value(argument);
                }
                else
                {
                    EmitNumber(argument);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckUInt32Number);
                }
            }
            else if (parameter.Type == FlowValueType.Int64)
            {
                EmitInt64Value(argument);
            }
            else if (parameter.Type == FlowValueType.UInt64)
            {
                EmitUInt64Value(argument);
            }
            else if (parameter.Type == FlowValueType.Number)
            {
                EmitNumber(argument);
            }
            else if (parameter.Type == FlowValueType.Boolean)
            {
                EmitCondition(argument);
            }
            else if (parameter.Type == FlowValueType.String)
            {
                EmitString(argument);
            }
            else if (FlowValueTypeFacts.IsPackedArray(parameter.Type))
            {
                EmitPackedBoundary(argument, parameter.Type, TypedRuntimeMetadata.PackedArray(parameter.Type).BufferKind);
            }
            else
            {
                EmitDatum(argument);
            }
        }

        // Binding already enumerates each call in this function, including
        // parameter defaults and constructors, excluding nested functions.
        private bool NeedsArgumentBufferCleanup()
        {
            var calls = _code.Calls;
            for (var i = 0; i < calls.Count; i++)
            {
                var call = calls[i];
                if (CallUsesArgumentBuffer(call)) return true;
            }
            return false;
        }

        private bool CallUsesArgumentBuffer(FunctionCallExpression call)
        {
            if (call.Parent is NewExpression) return call.HasSpread || call.Arguments.Count > 2;
            if (!call.HasSpread && call.Arguments.Count <= FixedArgumentLimit) return false;
            var target = call.Target;
            while (target is GroupExpression group) target = group.Expression;
            if (target is GetElementExpression) return true;
            if (TryGetNativeCall(call, out _, out _))
            {
                return false;
            }
            if (call.Target is GetPropertyExpression property &&
                TryGetStaticPropertyName(property.Property, out var name))
            {
                if (TryGetNativeMethodCall(call, property.Object, name, out _, out _)) return false;
                if (TryGetHostExportCall(call, property.Object, name, out var export))
                    return export.TakesDatumSpan && call.Arguments.Count > DatumBuffer8.Capacity;
            }
            return true;
        }

        private static StackValueKind GetCallableReturnKind(
            DirectParameterType type)
        {
            if (type.NativeObject != null)
                return NativeReferenceKind(type.NativeObject);
            return GetScalarStackKind(type.Type);
        }

        private static StackValueKind GetScalarStackKind(FlowValueType type)
        {
            return type switch
            {
                FlowValueType.Int32 => StackValueKind.Int32,
                FlowValueType.UInt32 => StackValueKind.UInt32,
                FlowValueType.Int64 => StackValueKind.Int64,
                FlowValueType.UInt64 => StackValueKind.UInt64,
                FlowValueType.Number => StackValueKind.Number,
                FlowValueType.Boolean => StackValueKind.Boolean,
                FlowValueType.String => StackValueKind.String,
                _ => StackValueKind.Datum
            };
        }

        private const int FixedArgumentLimit = 7;

        [System.Runtime.CompilerServices.InlineArray(FixedArgumentLimit)]
        private struct FixedArgumentLocals
        {
            private LocalBuilder _first;
        }

        private void SaveArguments(FunctionCallExpression call, int start, ref FixedArgumentLocals values)
        {
            for (var i = start; i < call.Arguments.Count; i++)
            {
                values[i] = DeclareLocal(typeof(ScriptDatum));
                EmitDatum(call.Arguments[i]);
                _il.Emit(OpCodes.Stloc, values[i]);
            }
        }

        private TypeReference ArgumentContract(FunctionCallExpression call, FunctionTypeDeclaration contract, int index)
        {
            var type = contract?.Parameters[index].DeclaredType;
            // Spread changes the mapping from source operands to parameter slots.
            return type != null && !call.HasSpread && FlowValueTypeFacts.IsCheckedTypeName(type.Name)
                && HasCheckedContract(call.Arguments[index], type) ? null : type;
        }

        private void EmitFixedArguments(FunctionCallExpression call, FunctionTypeDeclaration contract)
        {
            // All expressions must run before any contract check. Leave the
            // untyped prefix and the first checked value on the evaluation stack.
            var count = call.Arguments.Count;
            for (var i = 0; i < count; i++)
            {
                EmitDatum(call.Arguments[i]);
                if (ArgumentContract(call, contract, i) is not { } first) continue;
                var scope = contract.Parent as ModuleDeclaration;
                FixedArgumentLocals values = default;
                SaveArguments(call, i + 1, ref values);
                EmitDatumBoundary(first, scope);
                for (var j = i + 1; j < count; j++)
                {
                    _il.Emit(OpCodes.Ldloc, values[j]);
                    EmitDatumBoundary(ArgumentContract(call, contract, j), scope);
                }
                return;
            }
        }

        private Dictionary<LocalClosurePlan.Instance, LocalBuilder[]> _closureCells;

        private void EmitCellExpression(LocalClosurePlan.Instance closure, Expression expression)
        {
            switch (expression)
            {
                case NameExpression name:
                    _il.Emit(OpCodes.Ldloc, _closureCells[closure][closure.Cells[name]]);
                    break;
                case LiteralExpression { Token: NumberToken number }:
                    _il.Emit(OpCodes.Ldc_R8, number.NumberValue);
                    break;
                case BinaryExpression binary:
                    EmitCellExpression(closure, binary.Left);
                    EmitCellExpression(closure, binary.Right);
                    EmitArithmeticOperator(binary.Operator);
                    break;
                default: throw new InvalidOperationException("Invalid closure expression.");
            }
        }

        private StackValueKind EmitCall(FunctionCallExpression call, bool materializeVoid = true, bool fixedClosure = false,
            FunctionTypeDeclaration contract = null)
        {
            if (_code.Closures?.Calls.TryGetValue(call, out var closure) == true)
            {
                foreach (var (cell, value) in closure.Body)
                {
                    EmitCellExpression(closure, value);
                    _il.Emit(OpCodes.Stloc, _closureCells[closure][cell]);
                }
                EmitCellExpression(closure, closure.Result);
                return StackValueKind.Number;
            }
            if (TryGetValueFactoryCall(call, out var factory)) return EmitHostExportCall(call, null, factory, materializeVoid);

            var callTarget = call.Target;
            while (callTarget is GroupExpression group) callTarget = group.Expression;
            if (!fixedClosure && callTarget is GetElementExpression element && _code.GetShape(_module, element.Object) == null)
                return EmitElementCall(call, element);
            if (!fixedClosure && callTarget is GetPropertyExpression property &&
                TryGetStaticPropertyName(property.Property, out var name) && GetStructuralFieldType(property) == null)
            {
                return EmitPropertyCall(call, property.Object, name, materializeVoid);
            }

            _observer?.Site(_function, EmissionSite.ValueCall, call);
            var hasSpread = call.HasSpread;
            if (!hasSpread && call.Arguments.Count <= FixedArgumentLimit)
            {
                EmitCallTarget(call.Target, contract);
                if (fixedClosure)
                {
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumToObject);
                    _il.Emit(OpCodes.Castclass, typeof(ClosureFunction));
                }
                _il.Emit(OpCodes.Ldarg_0);
                EmitFixedArguments(call, contract);
                _il.Emit(OpCodes.Call, fixedClosure
                    ? typeof(ClosureFunction).GetMethod("Invoke" + call.Arguments.Count, BindingFlags.Instance | BindingFlags.NonPublic)
                    : TypedRuntimeMetadata.Invoke[call.Arguments.Count]);
                return StackValueKind.Datum;
            }

            var target = DeclareLocal(typeof(ScriptDatum));
            EmitCallTarget(call.Target, contract);
            _il.Emit(OpCodes.Stloc, target);
            var arguments = DeclareLocal(typeof(ScriptDatum[]));
            var count = DeclareLocal(typeof(int));
            var result = DeclareLocal(typeof(ScriptDatum));
            InitializeArgumentBuffer(arguments, count);
            EmitArgumentBuffer(call.Arguments, arguments, count);
            if (contract != null)
            {
                _il.Emit(OpCodes.Ldloc, count);
                EmitInt32(contract.Parameters.Count);
                _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.CheckArgumentCount)));
                for (var i = 0; i < contract.Parameters.Count; i++)
                {
                    if (ArgumentContract(call, contract, i) is not { } parameter) continue;
                    _il.Emit(OpCodes.Ldloc, arguments);
                    EmitInt32(i);
                    _il.Emit(OpCodes.Ldloc, arguments);
                    EmitInt32(i);
                    _il.Emit(OpCodes.Ldelem, typeof(ScriptDatum));
                    EmitDatumBoundary(parameter, contract.Parent as ModuleDeclaration);
                    _il.Emit(OpCodes.Stelem, typeof(ScriptDatum));
                }
            }
            _il.Emit(OpCodes.Ldloc, target);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, arguments);
            _il.Emit(OpCodes.Ldloc, count);
            _il.Emit(OpCodes.Call, fixedClosure ? typeof(CallOps).GetMethod(nameof(CallOps.InvokeClosureMany)) : TypedRuntimeMetadata.InvokeMany);
            _il.Emit(OpCodes.Stloc, result);
            ReleaseArgumentBuffer(arguments, count);
            _il.Emit(OpCodes.Ldloc, result);
            return StackValueKind.Datum;
        }

        private StackValueKind EmitElementCall(FunctionCallExpression call, GetElementExpression element)
        {
            var target = DeclareLocal(typeof(ScriptObject));
            EmitDatum(element.Object);
            _il.Emit(OpCodes.Ldarg_0);
            EmitDatum(element.Index);
            _il.Emit(OpCodes.Call, typeof(CallOps).GetMethod(nameof(CallOps.ResolveElementCall)));
            _il.Emit(OpCodes.Stloc, target);
            if (!call.HasSpread && call.Arguments.Count <= FixedArgumentLimit)
            {
                FixedArgumentLocals values = default;
                SaveArguments(call, 0, ref values);
                var invoke = _il.DefineLabel();
                var done = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, target);
                _il.Emit(OpCodes.Brtrue, invoke);
                EmitNull();
                _il.Emit(OpCodes.Br, done);
                _il.MarkLabel(invoke);
                _il.Emit(OpCodes.Ldloc, target);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromObject);
                _il.Emit(OpCodes.Ldarg_0);
                for (var i = 0; i < call.Arguments.Count; i++) _il.Emit(OpCodes.Ldloc, values[i]);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Invoke[call.Arguments.Count]);
                _il.MarkLabel(done);
                return StackValueKind.Datum;
            }
            var arguments = DeclareLocal(typeof(ScriptDatum[]));
            var count = DeclareLocal(typeof(int));
            var result = DeclareLocal(typeof(ScriptDatum));
            InitializeArgumentBuffer(arguments, count);
            EmitArgumentBuffer(call.Arguments, arguments, count);
            _il.Emit(OpCodes.Ldloc, target);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, arguments);
            _il.Emit(OpCodes.Ldloc, count);
            _il.Emit(OpCodes.Call, typeof(CallOps).GetMethod(nameof(CallOps.InvokeElementMany)));
            _il.Emit(OpCodes.Stloc, result);
            ReleaseArgumentBuffer(arguments, count);
            _il.Emit(OpCodes.Ldloc, result);
            return StackValueKind.Datum;
        }

        private StackValueKind EmitPropertyCall(
            FunctionCallExpression call,
            Expression receiver,
            string name,
            bool materializeVoid = true)
        {
            if (TryLoadNumericList(receiver, out var list, out _))
            {
                if (materializeVoid) _il.Emit(OpCodes.Dup);
                EmitNumericAppend(list, call.Arguments[0]);
                if (!materializeVoid) return StackValueKind.Void;
                _il.Emit(OpCodes.Callvirt, list.Count);
                return StackValueKind.Int32;
            }
            if (TryGetClrCall(call, receiver, name, out var clrOwner, out var clrStatic, out var clrMethod))
                return EmitClrCall(call, receiver, name, clrOwner, clrStatic, clrMethod);

            if (TryGetNativeMethodCall(
                    call,
                    receiver,
                    name,
                    out var nativeOwner,
                    out var nativeMethod))
            {
                return EmitNativeMethodCall(call, receiver, nativeOwner, nativeMethod, materializeVoid);
            }

            if (TryGetHostExportCall(
                    call,
                    receiver,
                    name,
                    out var hostExport))
            {
                return EmitHostExportCall(call, receiver, hostExport, materializeVoid);
            }

            if (receiver is NameExpression importedName)
            {
                var import = LoadedImportFacts.Resolve(_module, _function, _code.GetName(importedName));
                if (LoadedImportFacts.TryGetStatic(import, name, out var value) && value.Reference is ClosureFunction)
                {
                    LoadedImportFacts.Record(import, name, value);
                    return EmitCall(call, materializeVoid, fixedClosure: true);
                }
            }

            var valueBinding = GetNativeValueCall(call, receiver, name);
            if (valueBinding != null)
            {
                if (_code.GetExpressionType(call) == FlowValueType.Int32 && _code.IsIntegerNumber(call) &&
                    valueBinding.Method.DeclaringType == typeof(StringValue) && valueBinding.Method.Name == nameof(StringValue.CharCodeAtCore))
                {
                    EmitNativeValueReceiver(receiver, typeof(string));
                    EmitInt32Value(call.Arguments[0]);
                    _il.Emit(OpCodes.Callvirt, typeof(string).GetProperty("Chars").GetMethod);
                    return StackValueKind.Int32;
                }
                if (valueBinding.TakesContext) _il.Emit(OpCodes.Ldarg_0);
                EmitNativeValueReceiver(receiver, valueBinding.ReceiverType);
                ArgumentChecks checks = default;
                for (var i = 0; i < call.Arguments.Count; i++)
                {
                    EmitCheckedHostArgument(call.Arguments[i], valueBinding.ParameterKinds[i],
                        valueBinding.GetScriptParameterType(i), i, call.Arguments.Count, ref checks);
                }
                checks.Apply(_il);
                _il.Emit(OpCodes.Call, valueBinding.Method);
                if (valueBinding.ReturnKind == AuroraExportValueKind.Void)
                {
                    if (!materializeVoid) return StackValueKind.Void;
                    EmitNull();
                }
                return GetNativeStackKind(valueBinding.ReturnKind);
            }

            var hasSpread = call.HasSpread;
            if (!hasSpread && call.Arguments.Count <= FixedArgumentLimit)
            {
                EmitDatum(receiver);
                _il.Emit(OpCodes.Ldarg_0);
                _session.Builder.LoadStringConstant(_il, name);
                for (var i = 0; i < call.Arguments.Count; i++) EmitDatum(call.Arguments[i]);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.InvokeProperty[call.Arguments.Count]);
                return StackValueKind.Datum;
            }

            var receiverLocal = DeclareLocal(typeof(ScriptDatum));
            EmitDatum(receiver);
            _il.Emit(OpCodes.Stloc, receiverLocal);
            var arguments = DeclareLocal(typeof(ScriptDatum[]));
            var count = DeclareLocal(typeof(int));
            var result = DeclareLocal(typeof(ScriptDatum));
            InitializeArgumentBuffer(arguments, count);
            EmitArgumentBuffer(call.Arguments, arguments, count);
            _il.Emit(OpCodes.Ldloc, receiverLocal);
            _il.Emit(OpCodes.Ldarg_0);
            _session.Builder.LoadStringConstant(_il, name);
            _il.Emit(OpCodes.Ldloc, arguments);
            _il.Emit(OpCodes.Ldloc, count);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.InvokePropertyMany);
            _il.Emit(OpCodes.Stloc, result);
            ReleaseArgumentBuffer(arguments, count);
            _il.Emit(OpCodes.Ldloc, result);
            return StackValueKind.Datum;
        }

        private HostNativeMethodDescriptor GetNativeValueCall(
            FunctionCallExpression call, Expression receiver, string name)
        {
            if (!_code.TryGetNativeCall(call, out var valueBinding))
            {
                // A guarded receiver/argument can select a value method even
                // though the original, unguarded graph could not bind it.
                if (_session.CompileSession.HostExports.TryGetNativeValue(
                    _code.GetExpressionType(receiver), out var valueOwner))
                    valueBinding = valueOwner.BindValueMethod(name, call.Arguments, _code, _code.GetExpressionType(receiver));
                _code.SetNativeCall(call, valueBinding);
            }
            return valueBinding;
        }

        private void EmitNativeValueReceiver(Expression expression, Type receiverType)
        {
            if (receiverType == typeof(string))
            {
                EmitString(expression);
                if (!_code.Expressions.IsNonNull(expression))
                    _il.Emit(OpCodes.Call, typeof(TypeCheckOps).GetMethod(nameof(TypeCheckOps.RequireStringReceiver)));
            }
            else if (receiverType == typeof(bool)) EmitCondition(expression);
            else if (receiverType == typeof(double)) EmitNumber(expression);
            else if (receiverType == typeof(int)) EmitInt32Value(expression);
            else if (receiverType == typeof(uint)) EmitUInt32Value(expression);
            else if (receiverType == typeof(long)) EmitInt64Value(expression);
            else if (receiverType == typeof(ulong)) EmitUInt64Value(expression);
            else throw new InvalidOperationException($"Unsupported native value receiver '{receiverType}'.");
        }

        private bool TryEmitHostExportConstant(Expression receiver, string memberName, out StackValueKind kind)
        {
            kind = default;
            if (receiver is not NameExpression global)
            {
                return false;
            }

            var binding = _code.GetName(global);
            if (!_session.CompileSession.HostExports.TryResolveExportOwner(
                    binding,
                    global.Identifier?.Value,
                    _module.Declaration.Imports,
                    out var ownerName) ||
                !_session.CompileSession.HostExports.TryGetConstant(
                    ownerName,
                    memberName,
                    out var field))
            {
                return false;
            }

            if (field.IsLiteral) EmitClrConstant(field.GetRawConstantValue(), field.FieldType);
            else _il.Emit(OpCodes.Ldsfld, field);
            if (field.FieldType == typeof(float)) _il.Emit(OpCodes.Conv_R8);
            var flow = ClrTypeCatalog.GetFlowType(field.FieldType);
            kind = flow != FlowValueType.Object ? GetScalarStackKind(flow) :
                typeof(ScriptObject).IsAssignableFrom(field.FieldType) ? StackValueKind.Object :
                EmitNativeResult(AuroraExportValueKind.NativeObject, field.FieldType);
            return true;
        }

        private bool TryGetValueFactoryCall(FunctionCallExpression call, out HostExportDescriptor factory, bool constructing = false)
        {
            factory = null;
            return call?.Target is NameExpression name && _code.GetName(name).IsUnshadowedGlobal &&
                _session.CompileSession.HostExports.TryGetValueFactory(_code.GetName(name).Name, out factory) &&
                (constructing || ScriptType.IsPrimitiveConversion(factory.Method.DeclaringType)) &&
                HostExportArgumentFacts.CanBindArguments(call, factory.ParameterKinds, factory.RequiredScriptParameterCount,
                    factory.Parameters, factory.TakesContext ? 1 : 0, _code,
                    factory.UseDynamicForExtraArguments);
        }

        private bool TryGetHostExportCall(
            FunctionCallExpression call,
            Expression receiver,
            string memberName,
            out HostExportDescriptor descriptor)
        {
            if (_code.TryGetHostCall(call, out descriptor)) return descriptor != null;
            descriptor = null;
            var binding = receiver is NameExpression global
                ? _code.GetName(global)
                : BoundName.Unbound;
            if (call.HasSpread ||
                receiver is not NameExpression owner ||
                !_session.CompileSession.HostExports.TryResolveExportOwner(
                    binding,
                    owner.Identifier?.Value,
                    _module.Declaration.Imports,
                    out var ownerName) ||
                !_session.CompileSession.HostExports.TryGetGlobal(
                    ownerName, memberName, out descriptor))
            {
                descriptor = null;
                _code.SetHostCall(call, null);
                return false;
            }

            HostExportArgumentFacts.TrySelectOverload(
                descriptor, call.Arguments, _code, out descriptor);
            _code.SetHostCall(call, descriptor);
            return descriptor != null;
        }

        private StackValueKind EmitHostExportCall(
            FunctionCallExpression call,
            Expression receiver,
            HostExportDescriptor descriptor,
            bool materializeVoid = true)
        {
            if (descriptor.Method.DeclaringType == typeof(NumberValue) &&
                descriptor.Method.Name == nameof(NumberValue.CreateCore) && call.Arguments.Count == 1 &&
                _code.GetExpressionType(call.Arguments[0]) == FlowValueType.Int32)
            {
                EmitInt32Value(call.Arguments[0]);
                return StackValueKind.Int32;
            }
            if (descriptor.Method.DeclaringType == typeof(NumberValue) &&
                descriptor.Method.Name == nameof(NumberValue.IsIntegerDatum) &&
                call.Arguments.Count == 1 && FlowValueTypeFacts.IsNumberCompatible(_code.GetExpressionType(call.Arguments[0])))
            {
                EmitNumber(call.Arguments[0]);
                _il.Emit(OpCodes.Call, typeof(NumberValue).GetMethod(nameof(NumberValue.IsIntegerCore)));
                return StackValueKind.Boolean;
            }
            if (descriptor.TakesContext)
            {
                _il.Emit(OpCodes.Ldarg_0);
            }
            if (descriptor.TakesThisObject)
            {
                EmitObjectReference(descriptor.ImportedNative ? call.Target : receiver);
            }

            if (descriptor.TakesDatumSpan)
                EmitDatumSpanCall(call, descriptor.Method);
            else
            {
                EmitFixedHostArguments(call, descriptor);
                _il.Emit(OpCodes.Call, descriptor.Method);
            }
            if (descriptor.ReturnKind == AuroraExportValueKind.Void)
            {
                if (!materializeVoid) return StackValueKind.Void;
                EmitNull();
                return StackValueKind.Datum;
            }
            return EmitNativeResult(descriptor.ReturnKind, descriptor.Method.ReturnType);
        }

        private void EmitDatumSpanCall(FunctionCallExpression call, MethodInfo method)
        {
            var length = call.Arguments.Count;
            if (length <= DatumBuffer8.Capacity)
            {
                // Reuse a local across calls, but keep it unavailable to nested arguments.
                var buffer = _inlineArguments ?? DeclareLocal(typeof(DatumBuffer8));
                _inlineArguments = null;
                for (var i = 0; i < length; i++)
                {
                    EmitDatum(call.Arguments[i]);
                    _il.Emit(OpCodes.Ldloca, buffer);
                    EmitInt32(i);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SetInlineArgument);
                }
                _il.Emit(OpCodes.Ldloca, buffer);
                EmitInt32(length);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.InlineArgumentSpan);
                _il.Emit(OpCodes.Call, method);
                _inlineArguments = buffer;
                return;
            }

            var arguments = DeclareLocal(typeof(ScriptDatum[]));
            var count = DeclareLocal(typeof(int));
            InitializeArgumentBuffer(arguments, count);
            EmitArgumentBuffer(call.Arguments, arguments, count);
            _il.Emit(OpCodes.Ldloc, arguments);
            EmitInt32(0);
            _il.Emit(OpCodes.Ldloc, count);
            _il.Emit(OpCodes.Newobj, TypedRuntimeMetadata.ArgumentSpan);
            _il.Emit(OpCodes.Call, method);
            ReleaseArgumentBuffer(arguments, count);
        }

        private void EmitFixedHostArguments(FunctionCallExpression call, HostExportDescriptor descriptor)
        {
            ArgumentChecks checks = default;
            for (var i = 0; i < descriptor.ParameterKinds.Length; i++)
            {
                var parameter = descriptor.GetScriptParameter(i);
                var kind = descriptor.ParameterKinds[i];
                Expression argument;
                if (i < call.Arguments.Count) argument = call.Arguments[i];
                else if (descriptor.RuntimeDefaults != null)
                {
                    var value = descriptor.RuntimeDefaults[i - descriptor.RequiredScriptParameterCount];
                    // Null is a CLR null reference at a native boundary, never the
                    // string "null" or the script's NullValue sentinel.
                    if (value.Kind == ValueKind.Null && kind is AuroraExportValueKind.Object or AuroraExportValueKind.NativeObject or AuroraExportValueKind.String)
                    {
                        _il.Emit(OpCodes.Ldnull);
                        continue;
                    }
                    argument = ModuleConstInliningAnalyzer.CreateLiteralExpression(value, call.Range);
                }
                else
                {
                    EmitHostExportDefault(parameter);
                    if (checks.Pending) checks.Record(this, i, descriptor.ParameterKinds.Length, parameter.ParameterType, null);
                    continue;
                }
                if (descriptor.ImportedNative && kind is AuroraExportValueKind.Object or AuroraExportValueKind.NativeObject &&
                    _session.CompileSession.HostExports.TryGetNativeObject(parameter.ParameterType, out var native))
                {
                    EmitNativeObjectReference(argument, native);
                    if (checks.Pending) checks.Record(this, i, descriptor.ParameterKinds.Length, parameter.ParameterType, null);
                }
                else EmitCheckedHostArgument(argument, kind, parameter.ParameterType, i, descriptor.ParameterKinds.Length, ref checks);
            }

            // Script calls evaluate surplus arguments before invoking the target.
            for (var i = descriptor.ParameterKinds.Length;
                i < call.Arguments.Count;
                i++)
            {
                EmitExpressionDiscarded(call.Arguments[i]);
            }
            checks.Apply(_il);
        }

        private void EmitCheckedHostArgument(Expression argument, AuroraExportValueKind kind, Type type,
            int index, int count, ref ArgumentChecks checks)
        {
            var check = EmitHostOperand(argument, kind, ref type);
            if (checks.Pending || check != null) checks.Record(this, index, count, type, check);
        }

        private void EmitHostExportArgument(Expression argument, AuroraExportValueKind kind, Type type)
        {
            var check = EmitHostOperand(argument, kind, ref type);
            if (check != null) _il.Emit(OpCodes.Call, check);
        }

        private MethodInfo EmitHostOperand(Expression argument, AuroraExportValueKind parameterKind, ref Type parameterType)
        {
            switch (parameterKind)
            {
                case AuroraExportValueKind.Float32:
                    (parameterType, var singleCheck) = Float32ArgumentCheck(argument);
                    EmitUncheckedArgument(argument, parameterType);
                    return singleCheck;
                case AuroraExportValueKind.Number:
                    if (!FlowValueTypeFacts.IsNumberCompatible(_code.GetExpressionType(argument)))
                    {
                        EmitDatum(argument);
                        parameterType = typeof(ScriptDatum);
                        return TypedRuntimeMetadata.GetScalarCheck(FlowValueType.Number);
                    }
                    EmitNumber(argument);
                    return null;
                case AuroraExportValueKind.Int8:
                case AuroraExportValueKind.UInt8:
                case AuroraExportValueKind.Int16:
                case AuroraExportValueKind.UInt16:
                    var narrow = NarrowIntegerInfo.For(parameterType);
                    if (FitsNarrowInteger(argument, narrow))
                    {
                        EmitInt32Value(argument);
                        return null;
                    }
                    (parameterType, var check) = NarrowArgumentCheck(argument, narrow);
                    EmitUncheckedArgument(argument, parameterType);
                    return check;
                case AuroraExportValueKind.UInt32:
                    if (_code.GetExpressionType(argument) == FlowValueType.UInt32 ||
                        _code.TryGetIntegerRange(argument, out var range) && range.Min >= 0 && range.Max <= uint.MaxValue)
                    {
                        EmitUInt32Value(argument);
                        return null;
                    }
                    EmitNumber(argument);
                    parameterType = typeof(double);
                    return TypedRuntimeMetadata.CheckUInt32Number;
                case AuroraExportValueKind.Int32:
                    if (_code.GetExpressionType(argument) != FlowValueType.Int32)
                    {
                        EmitDatum(argument);
                        parameterType = typeof(ScriptDatum);
                        return TypedRuntimeMetadata.CheckInt32Value;
                    }
                    EmitInt32Value(argument);
                    return null;
                case AuroraExportValueKind.Int64:
                    EmitInt64Value(argument);
                    return null;
                case AuroraExportValueKind.UInt64:
                    EmitUInt64Value(argument);
                    return null;
                case AuroraExportValueKind.Boolean:
                    EmitCondition(argument);
                    return null;
                case AuroraExportValueKind.String:
                    EmitString(argument);
                    return null;
                case AuroraExportValueKind.NativeObject:
                    EmitNativeObjectReference(argument, _code.GetNativeObjectType(argument));
                    return null;
                case AuroraExportValueKind.Object:
                    if (_code.GetNativeObjectType(argument) is { } native && native.ClrType == parameterType)
                    {
                        EmitNativeObjectReference(argument, native);
                        return null;
                    }
                    EmitObjectReference(argument);
                    if (parameterType != typeof(ScriptObject))
                    {
                        _il.Emit(OpCodes.Castclass, parameterType);
                    }
                    return null;
                case AuroraExportValueKind.Datum:
                    EmitDatum(argument);
                    return null;
                default:
                    throw new NotSupportedException(
                        "Unsupported generated host export parameter type.");
            }
        }

        private void EmitHostExportDefault(ParameterInfo parameter)
        {
            var value = parameter.DefaultValue;
            if (parameter.ParameterType == typeof(bool))
            {
                _il.Emit((bool)value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                return;
            }
            if (parameter.ParameterType == typeof(uint))
            {
                EmitInt32(unchecked((int)(uint)value));
                return;
            }
            if (parameter.ParameterType == typeof(int) || NarrowIntegerInfo.For(parameter.ParameterType) != null)
            {
                EmitInt32(Convert.ToInt32(value));
                return;
            }
            if (parameter.ParameterType == typeof(float))
            {
                _il.Emit(OpCodes.Ldc_R4, Convert.ToSingle(value));
                return;
            }
            if (parameter.ParameterType == typeof(double))
            {
                _il.Emit(OpCodes.Ldc_R8, Convert.ToDouble(value));
                return;
            }
            if (parameter.ParameterType == typeof(string))
            {
                if (value == null)
                {
                    _il.Emit(OpCodes.Ldnull);
                    return;
                }

                _session.Builder.LoadStringConstant(_il, (string)value);
                return;
            }
            if (parameter.ParameterType == typeof(ScriptDatum))
            {
                EmitNull();
                return;
            }
            if ((typeof(ScriptObject).IsAssignableFrom(parameter.ParameterType) ||
                typeof(IAuroraNativeInstance).IsAssignableFrom(parameter.ParameterType)) &&
                value == null)
            {
                _il.Emit(OpCodes.Ldnull);
                return;
            }

            throw new NotSupportedException(
                "Unsupported generated host export default argument.");
        }

        private void EmitArgumentBuffer(
            IReadOnlyList<Expression> source,
            LocalBuilder arguments,
            LocalBuilder count)
        {
            if (_breakLabels.Count == 0)
            {
                EmitInt32(source.Count);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.RentArguments);
                _il.Emit(OpCodes.Stloc, arguments);
                EmitInt32(0);
                _il.Emit(OpCodes.Stloc, count);
            }
            else
            {
                _il.Emit(OpCodes.Ldloca, arguments);
                _il.Emit(OpCodes.Ldloca, count);
                EmitInt32(source.Count);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.PrepareArguments);
            }

            for (var i = 0; i < source.Count; i++)
            {
                if (source[i] is SpreadExpression spread)
                {
                    EmitDatum(spread.Expression);
                    _il.Emit(OpCodes.Ldloc, arguments);
                    _il.Emit(OpCodes.Ldloca, count);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.AppendSpreadValueFirst);
                }
                else
                {
                    EmitDatum(source[i]);
                    _il.Emit(OpCodes.Ldloc, arguments);
                    _il.Emit(OpCodes.Ldloca, count);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.AppendArgumentValueFirst);
                }
                _il.Emit(OpCodes.Stloc, arguments);
            }
        }

        private void InitializeArgumentBuffer(LocalBuilder arguments, LocalBuilder count)
        {
            if (!_hasArgumentBufferCleanup || _argumentBuffers == null)
            {
                throw new InvalidOperationException("Missing function-level argument-buffer cleanup region.");
            }
            _argumentBuffers.Add((arguments, count));

            // PrepareArguments owns the complete transition.  This keeps the
            // first-entry and caught-exception re-entry paths equivalent while
            // avoiding redundant stores and a null-check in every call site.
        }

        private void ReleaseArgumentBuffer(LocalBuilder arguments, LocalBuilder count)
        {
            _il.Emit(OpCodes.Ldloc, arguments);
            _il.Emit(OpCodes.Ldloc, count);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ReturnArguments);
            _il.Emit(OpCodes.Ldnull);
            _il.Emit(OpCodes.Stloc, arguments);
        }

        private StackValueKind EmitNew(NewExpression expression, StackValueKind preferred)
        {
            var call = expression.Expression;
            if (TryGetClrCall(call, call.Target, null, out var clrOwner, out var clrStatic, out var clrConstructor))
                return EmitClrCall(call, call.Target, null, clrOwner, clrStatic, clrConstructor);
            if (TryGetValueFactoryCall(call, out var factory, constructing: true)) return EmitHostExportCall(call, null, factory);
            var resultType = _code.GetExpressionType(expression);
            BuiltinBindings.Binding builtin = null;
            if (_code.GetBoundConstructor(expression) is { } nativeObject)
            {
                if (nativeObject.Constructor != null)
                    return EmitNativeConstruction(expression, nativeObject);
                builtin = BuiltinBindings.Find(nativeObject);
                if (builtin?.Resolve(call, _code.Expressions, out var parameters) is { } target)
                {
                    for (var i = 0; i < parameters.Length; i++)
                        EmitProvenClrValue(call.Arguments[i], parameters[i]);
                    _il.Emit(OpCodes.Newobj, target);
                    return NativeReferenceKind(nativeObject);
                }
            }
            if (FlowValueTypeFacts.IsPackedArray(resultType) &&
                call.Arguments.Count <= 1 &&
                !call.HasSpread)
            {
                if (call.Arguments.Count == 0)
                {
                    EmitInt32(0);
                }
                else if (_code.GetExpressionType(call.Arguments[0]) == FlowValueType.Int32)
                {
                    EmitInt32Value(call.Arguments[0]);
                }
                else
                {
                    EmitNumber(call.Arguments[0]);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ValidatePackedArrayLength);
                }
                var packed = TypedRuntimeMetadata.PackedArray(resultType);
                // Fresh storage has no aliases. A script consumer can own the
                // wrapper immediately, without entering the identity table.
                if (preferred == packed.BufferKind ||
                    _directMode && preferred is StackValueKind.Any or StackValueKind.Void)
                {
                    _il.Emit(OpCodes.Newarr, packed.Items.FieldType.GetElementType());
                    return packed.BufferKind;
                }
                _il.Emit(OpCodes.Newobj, packed.Constructor);
                return packed.WrapperKind;
            }

            var hasSpread = call.HasSpread;
            if (builtin == null) EmitDatum(call.Target);
            else
            {
                // The global is immutable even when argument conversion still
                // requires the dynamic constructor.
                _il.Emit(OpCodes.Ldsfld, builtin.Field);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromObject);
            }
            if (!hasSpread && call.Arguments.Count <= 2)
            {
                _il.Emit(OpCodes.Ldarg_0);
                for (var i = 0; i < call.Arguments.Count; i++) EmitDatum(call.Arguments[i]);
                _il.Emit(OpCodes.Call, call.Arguments.Count == 0
                    ? TypedRuntimeMetadata.New0
                    : call.Arguments.Count == 1
                        ? TypedRuntimeMetadata.New1
                        : TypedRuntimeMetadata.New2);
                return StackValueKind.Datum;
            }

            var constructor = DeclareLocal(typeof(ScriptDatum));
            _il.Emit(OpCodes.Stloc, constructor);
            var arguments = DeclareLocal(typeof(ScriptDatum[]));
            var count = DeclareLocal(typeof(int));
            var result = DeclareLocal(typeof(ScriptDatum));
            InitializeArgumentBuffer(arguments, count);
            EmitArgumentBuffer(call.Arguments, arguments, count);
            _il.Emit(OpCodes.Ldloc, constructor);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, arguments);
            _il.Emit(OpCodes.Ldloc, count);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.NewMany);
            _il.Emit(OpCodes.Stloc, result);
            ReleaseArgumentBuffer(arguments, count);
            _il.Emit(OpCodes.Ldloc, result);
            return StackValueKind.Datum;
        }

        private void EmitFunctionDeclaration(FunctionDeclaration declaration)
        {
            if (declaration == null || declaration.Flags == FunctionFlags.Declare ||
                _code.Closures?.Factories.Contains(declaration) == true) return;
            if (!_module.TryGetFunction(declaration, out var function) ||
                !ClosureMaterializer.CanMaterialize(function, requireName: false))
            {
                throw new NotSupportedException("Nested function is not materialized.");
            }
            var slot = FindLocal(declaration.Name?.Value, declaration);
            if (!slot.IsValid) throw new InvalidOperationException("Unbound nested function.");
            ClosureMaterializer.EmitClosure(_session, _il, function, EmitClosureUpvalue, SharedCells(function));
            if (GetLocalStackKind(slot) != StackValueKind.Object)
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromObject);
            EmitStoreLocalFromStack(slot);
        }

        private StackValueKind EmitLambda(LambdaExpression expression)
        {
            if (expression?.Function == null ||
                !_module.TryGetFunction(expression.Function, out var function) ||
                !ClosureMaterializer.CanMaterialize(function, requireName: false))
            {
                throw new NotSupportedException("Lambda is not materialized.");
            }
            // The closure is left as a raw reference so an object consumer does
            // not have to unwrap a ScriptDatum this method just wrapped.
            _observer?.Site(_function, EmissionSite.ClosureConstruction, expression);
            ClosureMaterializer.EmitClosure(_session, _il, function, EmitClosureUpvalue, SharedCells(function));
            return StackValueKind.Object;
        }

        private static bool HasSpread(IReadOnlyList<Expression> expressions)
        {
            for (var i = 0; i < expressions.Count; i++)
            {
                if (expressions[i] is SpreadExpression) return true;
            }
            return false;
        }

        private StackValueKind EmitLiteral(LiteralExpression literal)
        {
            switch (literal.Token)
            {
                case NumberToken number:
                    // A callee's folded defaults have no flow entry in the caller.
                    // Exact integer suffixes still determine their primitive kind.
                    var type = number.Suffix switch
                    {
                        NumericLiteralSuffix.Int64 => FlowValueType.Int64,
                        NumericLiteralSuffix.UInt64 => FlowValueType.UInt64,
                        _ => _code.GetExpressionType(literal)
                    };
                    if (type == FlowValueType.Int32)
                    {
                        EmitInt32((int)number.NumberValue);
                        return StackValueKind.Int32;
                    }
                    if (type == FlowValueType.UInt32)
                    {
                        EmitInt32(unchecked((int)(uint)number.NumberValue));
                        return StackValueKind.UInt32;
                    }
                    if (type == FlowValueType.Int64 && number.TryGetInt64(out var int64))
                    {
                        _il.Emit(OpCodes.Ldc_I8, int64);
                        return StackValueKind.Int64;
                    }
                    if (type == FlowValueType.UInt64 && number.TryGetUInt64(out var uint64))
                    {
                        _il.Emit(OpCodes.Ldc_I8, unchecked((long)uint64));
                        return StackValueKind.UInt64;
                    }
                    if (_code.IsIntegerNumber(literal))
                    {
                        _il.Emit(OpCodes.Ldc_I8, (long)number.NumberValue);
                        return StackValueKind.NumberInt64;
                    }
                    _il.Emit(OpCodes.Ldc_R8, number.NumberValue);
                    return StackValueKind.Number;
                case BooleanToken boolean:
                    _il.Emit(boolean.BoolValue ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    return StackValueKind.Boolean;
                case StringToken text:
                    _session.Builder.LoadStringConstant(_il, text.Value ?? string.Empty);
                    return StackValueKind.String;
                case NullToken:
                    EmitNull();
                    return StackValueKind.Datum;
                case RegexToken regex:
                    _session.Builder.LoadRegexLiteral(_il, _module.Source.FullPath, regex.Pattern, regex.Flags);
                    return StackValueKind.Object;
                default:
                    throw new NotSupportedException("Typed literal: " + literal.Token.GetType().Name);
            }
        }

        private StackValueKind EmitName(NameExpression expression, bool materializeCallable = true, bool memberReceiver = false,
            StackValueKind preferred = StackValueKind.Any)
        {
            var binding = _code.GetName(expression);
            if (materializeCallable && (binding.IsLocal || binding.Upvalue.IsValid) &&
                TypeReferenceFacts.TryGetFunctionType(_module.Declaration, GetBindingContract(binding), out var callable) &&
                callable.IsStrong)
            {
                if (binding.IsLocal) ConvertToDatum(EmitLocalValue(binding.Local));
                else EmitLoadUpvalue(binding.Upvalue);
                EmitCallableView(callable);
                return StackValueKind.Datum;
            }
            if (binding.IsContext)
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetUserState);
                return StackValueKind.Datum;
            }
            if (binding.HasConstant)
            {
                return EmitConstant(binding.Constant, _code.GetExpressionType(expression));
            }
            if (!binding.IsLocal)
            {
                if (StringComparer.Ordinal.Equals(binding.Name, "global"))
                {
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetGlobalObject);
                    return StackValueKind.Datum;
                }
                if (binding.Upvalue.IsValid)
                {
                    EmitLoadUpvalue(binding.Upvalue);
                    return StackValueKind.Datum;
                }

                if (_savedOperands.Count != 0 && binding.ModuleSymbol.IsValid &&
                    _module.Symbols[binding.ModuleSymbol].Declaration is VariableDeclaration declaration &&
                    _savedOperands.TryGetValue(declaration, out var saved))
                {
                    _il.Emit(OpCodes.Ldloc, saved.Local);
                    return saved.Kind;
                }
                _observer?.Site(_function, EmissionSite.ModuleRead, expression, binding.Name);
                if (TryEmitModuleCachedRead(expression, out var cachedKind)) return cachedKind;

                _il.Emit(OpCodes.Ldarg_0);
                _session.Builder.LoadStringConstant(_il, binding.Name);
                EmitScopeAccess(binding, write: false);
                // An early call, a host replacement or a getter may bypass a script store.
                var contract = GetBindingContract(binding);
                if (contract == null) return StackValueKind.Datum;
                // A direct member access checks the consumed field. Revalidating the entire
                // object here would invoke unrelated getters, including recursive ones.
                if (memberReceiver && TypeReferenceFacts.TryGetCustomType(_module.Declaration, contract, out _))
                {
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetTypeCheck(CheckedType.Object));
                    return StackValueKind.Datum;
                }
                return EmitDatumBoundaryValue(contract, preferred, materializeCallable);
            }

            if (_code.GetExpressionType(expression) == FlowValueType.Int32 &&
                _integerReadLocals?[binding.Local.Value] is { } integerView)
            {
                _il.Emit(OpCodes.Ldloc, integerView);
                return StackValueKind.Int32;
            }
            var kind = EmitLocalValue(binding.Local);
            if (kind is StackValueKind.Number or StackValueKind.NumberInt64 && _code.GetExpressionType(expression) == FlowValueType.Int32)
            {
                _il.Emit(OpCodes.Conv_I4);
                return StackValueKind.Int32;
            }
            return kind;
        }

        private StackValueKind EmitLocalValue(LocalSlotId slot)
        {
            EmitLoadLocal(slot);
            return GetLocalStackKind(slot);
        }

        private StackValueKind GetLocalStackKind(LocalSlotId slot)
        {
            if (_locals[slot.Value].LocalType == typeof(ScriptDatum) || TryGetCapturedIndex(slot, out _))
                return StackValueKind.Datum;
            if (_code.GetLocalNativeObjectType(slot) is { } native)
                return NativeReferenceKind(native);
            var type = _code.GetLocalType(slot);
            if (type == FlowValueType.Number && _code.UsesWideIntegerStorage(slot)) return StackValueKind.NumberInt64;
            if (FlowValueTypeFacts.IsPackedArray(type)) return GetPackedLocalStackKind(type);
            return GetScalarStackKind(type);
        }

        private StackValueKind EmitConstant(ScriptDatum value, FlowValueType type)
        {
            switch (value.Kind)
            {
                case ValueKind.Null:
                    EmitNull();
                    return StackValueKind.Datum;
                case ValueKind.Boolean:
                    _il.Emit(value.Boolean ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    return StackValueKind.Boolean;
                case ValueKind.Number or ValueKind.Int32:
                    if (type == FlowValueType.Int32)
                    {
                        EmitInt32((int)value.Number);
                        return StackValueKind.Int32;
                    }
                    if (type == FlowValueType.UInt32)
                    {
                        EmitInt32(unchecked((int)(uint)value.Number));
                        return StackValueKind.UInt32;
                    }
                    if (type == FlowValueType.Int64)
                    {
                        _il.Emit(OpCodes.Ldc_I8, (long)value.Number);
                        return StackValueKind.Int64;
                    }
                    if (type == FlowValueType.UInt64)
                    {
                        _il.Emit(OpCodes.Ldc_I8, unchecked((long)(ulong)value.Number));
                        return StackValueKind.UInt64;
                    }
                    _il.Emit(OpCodes.Ldc_R8, value.Number);
                    return StackValueKind.Number;
                case ValueKind.Int64:
                    _il.Emit(OpCodes.Ldc_I8, value.Int64);
                    return StackValueKind.Int64;
                case ValueKind.UInt64:
                    _il.Emit(OpCodes.Ldc_I8, unchecked((long)value.UInt64));
                    return StackValueKind.UInt64;
                case ValueKind.String:
                    _session.Builder.LoadStringConstant(_il, value.StringText ?? string.Empty);
                    return StackValueKind.String;
                default:
                    throw new NotSupportedException("Object constants require a runtime slot.");
            }
        }

        private StackValueKind EmitConditional(ConditionalExpression expression)
        {
            var otherwise = _il.DefineLabel();
            var end = _il.DefineLabel();
            var kind = GetScalarStackKind(_code.GetExpressionType(expression));
            EmitConditionBranch(expression.Condition, otherwise, whenTrue: false);
            EmitBranchValue(expression.WhenTrue);
            _il.Emit(OpCodes.Br, end);
            _il.MarkLabel(otherwise);
            EmitBranchValue(expression.WhenFalse);
            _il.MarkLabel(end);
            return kind;

            void EmitBranchValue(Expression branch)
            {
                switch (kind)
                {
                    case StackValueKind.Boolean: EmitCondition(branch); break;
                    case StackValueKind.Int32: EmitInt32Value(branch); break;
                    case StackValueKind.UInt32: EmitUInt32Value(branch); break;
                    case StackValueKind.Number: EmitNumber(branch); break;
                    case StackValueKind.Int64: EmitInt64Value(branch); break;
                    case StackValueKind.UInt64: EmitUInt64Value(branch); break;
                    case StackValueKind.String: EmitString(branch); break;
                    default: EmitDatum(branch); break;
                }
            }
        }

        // Keep the original datum on the non-null edge. The null edge starts
        // with an empty stack so the RHS and any write are both conditional.
        private Label BranchIfNotNull()
        {
            var end = _il.DefineLabel();
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumIsNull);
            _il.Emit(OpCodes.Brfalse, end);
            _il.Emit(OpCodes.Pop);
            return end;
        }

        private StackValueKind EmitBinary(BinaryExpression binary)
        {
            var op = binary.Operator;
            if (op == Operator.Coalesce)
            {
                EmitDatum(binary.Left);
                var end = BranchIfNotNull();
                EmitDatum(binary.Right);
                _il.MarkLabel(end);
                return StackValueKind.Datum;
            }
            if (op == Operator.LogicalAnd || op == Operator.LogicalOr)
            {
                return EmitLogical(binary, op == Operator.LogicalOr);
            }

            if (op == Operator.Add && TryEmitStringAddition(binary))
            {
                return StackValueKind.String;
            }

            if (FlowValueTypeFacts.IsArithmetic(op))
            {
                var result = _code.GetExpressionType(binary);
                var left = binary.Left;
                var right = binary.Right;
                if (op == Operator.Divide && _code.ReducedDividends?.TryGetValue(binary, out var reduced) == true &&
                    !_savedOperands.ContainsKey(left)) left = reduced;

                if (result == FlowValueType.UInt32 && op != Operator.Divide)
                {
                    EmitUInt32Binary(op, left, right);
                    _observer?.Site(_function, EmissionSite.NumericArithmetic, binary);
                    return StackValueKind.UInt32;
                }
                if (result == FlowValueType.Int32 && _code.GetExpressionType(left) == FlowValueType.Int32 &&
                    _code.GetExpressionType(right) == FlowValueType.Int32 &&
                    (op != Operator.Divide || _code.IsIntegerNumber(binary)))
                {
                    EmitInt32Value(left);
                    EmitInt32Value(right);
                    EmitInt32ArithmeticOperator(op);
                    _observer?.Site(_function, EmissionSite.NumericArithmetic, binary);
                    return StackValueKind.Int32;
                }
                if (_code.IsExactIntegerNumber(binary) && CanEmitIntegerNumber(left) && CanEmitIntegerNumber(right))
                {
                    EmitIntegerNumber(left);
                    EmitIntegerNumber(right);
                    EmitArithmeticOperator(op);
                    _observer?.Site(_function, EmissionSite.NumericArithmetic, binary);
                    if (result != FlowValueType.Int32) return StackValueKind.NumberInt64;
                    _il.Emit(OpCodes.Conv_I4);
                    return StackValueKind.Int32;
                }
                var leftType = _code.GetExpressionType(left);
                if (result is FlowValueType.Int64 or FlowValueType.UInt64)
                {
                    _observer?.Site(_function, EmissionSite.NumericArithmetic, binary);
                    return EmitExact64Binary(op, left, right, result);
                }
                if (result == FlowValueType.Number)
                {
                    // Only integer division may omit a proven redundant remainder.
                    EmitArithmeticNumber(binary.Left);
                    EmitArithmeticNumber(right);
                    EmitArithmeticOperator(op);
                    _observer?.Site(_function, EmissionSite.NumericArithmetic, binary);
                    return StackValueKind.Number;
                }
            }

            if (FlowValueTypeFacts.IsComparison(op))
            {
                EmitComparisonValue(op, EmitComparisonOperands(binary));
                return StackValueKind.Boolean;
            }

            if (FlowValueTypeFacts.IsBitwise(op))
            {
                return EmitBitwise(op, binary.Left, binary.Right, _code.GetExpressionType(binary));
            }

            EmitDatum(binary.Left);
            EmitDatum(binary.Right);
            _observer?.Site(_function, EmissionSite.DynamicBinary, binary);
            _il.Emit(OpCodes.Call, GetDynamicBinary(op));
            return StackValueKind.Datum;
        }

        private bool TryEmitStringAddition(BinaryExpression expression)
        {
            if (_code.GetExpressionType(expression) != FlowValueType.String) return false;
            var emptyLeft = expression.Left is LiteralExpression { Token: StringToken { Value: "" } };
            if (emptyLeft || expression.Right is LiteralExpression { Token: StringToken { Value: "" } })
            {
                var value = emptyLeft ? expression.Right : expression.Left;
                if (_code.GetExpressionType(value) == FlowValueType.String) EmitFormattedString(value);
                else
                {
                    EmitDatum(value);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToStringForConcat);
                }
                return true;
            }
            if (!_savedOperands.ContainsKey(expression.Left) &&
                expression.Left is BinaryExpression left && left.Operator == Operator.Add &&
                _code.GetExpressionType(left) == FlowValueType.String &&
                _code.GetExpressionType(left.Left) == FlowValueType.String &&
                _code.GetExpressionType(left.Right) == FlowValueType.String &&
                _code.GetExpressionType(expression.Right) == FlowValueType.String)
            {
                // Pure strings need no observable coercion between evaluations.
                EmitFormattedString(left.Left);
                EmitFormattedString(left.Right);
                EmitFormattedString(expression.Right);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.StringConcat3);
                return true;
            }
            if (_code.GetExpressionType(expression.Left) != FlowValueType.String &&
                _code.GetExpressionType(expression.Right) != FlowValueType.String)
                return false;
            EmitStringAddition(expression.Left, expression.Right);
            return true;
        }

        private void EmitStringAddition(Expression left, Expression right)
        {
            // Keep each binary operation in evaluation order: object string
            // conversion may have side effects, so do not flatten mixed chains.
            var leftString = _code.GetExpressionType(left) == FlowValueType.String;
            var rightString = _code.GetExpressionType(right) == FlowValueType.String;
            if (leftString) EmitFormattedString(left);
            else EmitDatum(left);
            if (rightString) EmitFormattedString(right);
            else EmitDatum(right);
            _il.Emit(OpCodes.Call, leftString && rightString
                ? TypedRuntimeMetadata.StringConcat2
                : leftString ? TypedRuntimeMetadata.ConcatStringLeft
                : TypedRuntimeMetadata.ConcatStringRight);
        }

        private StackValueKind EmitLogical(BinaryExpression binary, bool branchWhenTrue)
        {
            if (_code.GetExpressionType(binary) == FlowValueType.Boolean)
            {
                var booleanResult = DeclareLocal(typeof(bool));
                var booleanEnd = _il.DefineLabel();
                EmitCondition(binary.Left);
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, booleanResult);
                _il.Emit(branchWhenTrue ? OpCodes.Brtrue : OpCodes.Brfalse, booleanEnd);
                EmitCondition(binary.Right);
                _il.Emit(OpCodes.Stloc, booleanResult);
                _il.MarkLabel(booleanEnd);
                _il.Emit(OpCodes.Ldloc, booleanResult);
                return StackValueKind.Boolean;
            }

            var result = DeclareLocal(typeof(ScriptDatum));
            var end = _il.DefineLabel();
            EmitDatum(binary.Left);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, result);
            if (TryGetCachedBoolean(binary.Left, out var cachedBoolean))
            {
                _il.Emit(OpCodes.Pop);
                _il.Emit(OpCodes.Ldloc, cachedBoolean);
            }
            else
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToBooleanDatum);
            }
            _il.Emit(branchWhenTrue ? OpCodes.Brtrue : OpCodes.Brfalse, end);
            EmitDatum(binary.Right);
            _il.Emit(OpCodes.Stloc, result);
            _il.MarkLabel(end);
            _il.Emit(OpCodes.Ldloc, result);
            return StackValueKind.Datum;
        }

        private enum ComparisonOperands { BooleanResult, Signed, Unsigned, FloatingPoint }

        // Leave a pair of CLR operands for the consumer when possible. Dynamic
        // comparisons and paths that merge control flow already produce a bool.
        private ComparisonOperands EmitComparisonOperands(BinaryExpression binary)
        {
            var op = binary.Operator;
            var leftType = _code.GetExpressionType(binary.Left);
            var rightType = _code.GetExpressionType(binary.Right);
            if (op == Operator.StrictEqual || op == Operator.StrictNotEqual)
            {
                // Only already-typed operands may use a primitive comparison.
                // The ordinary comparison caches can coerce strings and booleans.
                if (FlowValueTypeFacts.IsNumberCompatible(leftType) && FlowValueTypeFacts.IsNumberCompatible(rightType))
                {
                    EmitNumber(binary.Left);
                    EmitNumber(binary.Right);
                    _il.Emit(OpCodes.Ceq);
                }
                else if (leftType == rightType && leftType == FlowValueType.Boolean)
                {
                    EmitCondition(binary.Left);
                    EmitCondition(binary.Right);
                    _il.Emit(OpCodes.Ceq);
                }
                else
                {
                    EmitDatum(binary.Left);
                    EmitDatum(binary.Right);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.StrictEqualBoolean);
                }
                if (op == Operator.StrictNotEqual) EmitBooleanNot();
                return ComparisonOperands.BooleanResult;
            }
            if ((op == Operator.Equal || op == Operator.NotEqual) &&
                leftType == FlowValueType.String && rightType == FlowValueType.String)
            {
                EmitString(binary.Left);
                EmitString(binary.Right);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.StringEqual);
                if (op == Operator.NotEqual) EmitBooleanNot();
                return ComparisonOperands.BooleanResult;
            }
            // A double cache can collapse distinct integers above 2^53. Keep
            // the original operand until we know its exact kind.
            if (leftType == FlowValueType.Number && FlowValueTypeFacts.ContainsExact64(rightType))
            {
                EmitMixedNumberComparison(binary, rightType, numberFirst: true);
                return ComparisonOperands.BooleanResult;
            }
            if (rightType == FlowValueType.Number && FlowValueTypeFacts.ContainsExact64(leftType))
            {
                EmitMixedNumberComparison(binary, leftType, numberFirst: false);
                return ComparisonOperands.BooleanResult;
            }
            if (TryEmitCachedParameterComparison(binary))
            {
                return ComparisonOperands.BooleanResult;
            }
            if (TryEmitNativeNullComparison(
                binary,
                leftType,
                rightType))
            {
                return ComparisonOperands.BooleanResult;
            }
            if (leftType == FlowValueType.Int32 && rightType == FlowValueType.Int32 &&
                CanEmitIntegerNumber(binary.Left) && CanEmitIntegerNumber(binary.Right))
            {
                EmitInt32Value(binary.Left);
                EmitInt32Value(binary.Right);
                return ComparisonOperands.Signed;
            }
            if (CanEmitIntegerNumber(binary.Left) && CanEmitIntegerNumber(binary.Right))
            {
                EmitIntegerNumber(binary.Left);
                EmitIntegerNumber(binary.Right);
                return ComparisonOperands.Signed;
            }
            if (leftType == FlowValueType.UInt32 && rightType == FlowValueType.UInt32)
            {
                EmitUInt32Value(binary.Left);
                EmitUInt32Value(binary.Right);
                return ComparisonOperands.Unsigned;
            }
            if (leftType == FlowValueType.Int64 && rightType == FlowValueType.Int64)
            {
                EmitInt64Value(binary.Left);
                EmitInt64Value(binary.Right);
                return ComparisonOperands.Signed;
            }
            if (leftType == FlowValueType.UInt64 && rightType == FlowValueType.UInt64)
            {
                EmitUInt64Value(binary.Left);
                EmitUInt64Value(binary.Right);
                return ComparisonOperands.Unsigned;
            }
            if (leftType == FlowValueType.Int64 && rightType == FlowValueType.UInt64)
            {
                EmitInt64UInt64Comparison(binary.Left, binary.Right, op);
                return ComparisonOperands.BooleanResult;
            }
            if (leftType == FlowValueType.UInt64 && rightType == FlowValueType.Int64)
            {
                EmitUInt64Int64Comparison(binary.Left, binary.Right, op);
                return ComparisonOperands.BooleanResult;
            }
            if (FlowValueTypeFacts.IsNumeric(leftType) &&
                FlowValueTypeFacts.IsNumeric(rightType))
            {
                EmitNumber(binary.Left);
                EmitNumber(binary.Right);
                return ComparisonOperands.FloatingPoint;
            }
            if (TryEmitPartiallyNativeComparison(binary, leftType, rightType))
            {
                return ComparisonOperands.BooleanResult;
            }

            EmitDatum(binary.Left);
            EmitDatum(binary.Right);
            _il.Emit(OpCodes.Call, GetComparison(op));
            return ComparisonOperands.BooleanResult;
        }

        private void EmitMixedNumberComparison(BinaryExpression binary, FlowValueType other, bool numberFirst)
        {
            // Preserve left-to-right evaluation even when reversing the comparison.
            LocalBuilder saved = null;
            if (numberFirst)
            {
                saved = DeclareLocal(typeof(double));
                EmitNumber(binary.Left);
                _il.Emit(OpCodes.Stloc, saved);
            }
            var operand = numberFirst ? binary.Right : binary.Left;
            MethodInfo compare;
            switch (other)
            {
                case FlowValueType.Int64:
                    EmitInt64Value(operand);
                    compare = TypedRuntimeMetadata.CompareInt64Number;
                    break;
                case FlowValueType.UInt64:
                    EmitUInt64Value(operand);
                    compare = TypedRuntimeMetadata.CompareUInt64Number;
                    break;
                default:
                    EmitDatum(operand);
                    compare = TypedRuntimeMetadata.CompareDatumNumber;
                    break;
            }
            if (numberFirst) _il.Emit(OpCodes.Ldloc, saved);
            else EmitNumber(binary.Right);
            _il.Emit(OpCodes.Call, compare);
            if (numberFirst) _il.Emit(OpCodes.Neg);
            _il.Emit(OpCodes.Ldc_R8, 0d);
            EmitComparisonValue(binary.Operator, ComparisonOperands.FloatingPoint);
        }

        private bool TryEmitNativeNullComparison(
            BinaryExpression binary,
            FlowValueType leftType,
            FlowValueType rightType)
        {
            if (binary.Operator != Operator.Equal &&
                binary.Operator != Operator.NotEqual)
            {
                return false;
            }

            Expression reference;
            FlowValueType referenceType;
            if (leftType == FlowValueType.Null)
            {
                reference = binary.Right;
                referenceType = rightType;
            }
            else if (rightType == FlowValueType.Null)
            {
                reference = binary.Left;
                referenceType = leftType;
            }
            else
            {
                return false;
            }

            // A plain local and a null literal cannot trigger getters or writes.
            if (reference is NameExpression name && _code.GetName(name).IsLocal &&
                (leftType == FlowValueType.Null ? binary.Left : binary.Right) is LiteralExpression { Token: NullToken } &&
                _code.Expressions.IsNonNull(reference))
            {
                EmitInt32(binary.Operator == Operator.NotEqual ? 1 : 0);
                return true;
            }
            // Native strings, ScriptArray/packed wrappers, and direct packed
            // buffers are managed references. Comparing those references with
            // null preserves ScriptDatum equality without boxing both operands.
            if (leftType == FlowValueType.Null) EmitKnownNullEffects(binary.Left);
            var kind = EmitExpression(reference);
            if (leftType != FlowValueType.Null) EmitKnownNullEffects(binary.Right);
            if (kind == StackValueKind.Datum ||
                kind == StackValueKind.Object && _code.GetNativeObjectType(reference) == null)
            {
                // Untyped host results may also carry the script NullValue singleton.
                ConvertToDatum(kind);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumIsNull);
            }
            else if (kind is StackValueKind.String or StackValueKind.Object or StackValueKind.NativeObject ||
                     FlowValueTypeFacts.IsPackedArray(referenceType))
            {
                _il.Emit(OpCodes.Ldnull);
                _il.Emit(OpCodes.Ceq);
            }
            else
            {
                _il.Emit(OpCodes.Pop);
                EmitInt32(0);
            }
            if (binary.Operator == Operator.NotEqual)
            {
                EmitBooleanNot();
            }
            return true;
        }

        /// <summary>
        /// Emits a comparison where exactly one operand is statically numeric.
        /// The runtime guard is then only needed on the dynamic operand, which
        /// mirrors <see cref="ValueOps.LessBoolean"/> and
        /// <see cref="ValueOps.EqualBoolean"/>: a value that cannot be coerced to
        /// a number never orders against, nor equals, a number.
        /// </summary>
        private bool TryEmitPartiallyNativeComparison(
            BinaryExpression binary,
            FlowValueType leftType,
            FlowValueType rightType)
        {
            var op = binary.Operator;
            if (!FlowValueTypeFacts.IsRelationalComparison(op) &&
                op != Operator.Equal &&
                op != Operator.NotEqual)
            {
                return false;
            }
            var leftIsNative = IsAlwaysNumericOperand(leftType);
            var rightIsNative = IsAlwaysNumericOperand(rightType);
            if (leftIsNative == rightIsNative)
            {
                return false;
            }

            var left = DeclareLocal(typeof(double));
            var right = DeclareLocal(typeof(double));
            var unordered = _il.DefineLabel();
            var end = _il.DefineLabel();

            if (leftIsNative)
            {
                EmitNumber(binary.Left);
                _il.Emit(OpCodes.Stloc, left);
                EmitDatum(binary.Right);
                _il.Emit(OpCodes.Ldloca, right);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.TryToNumber);
                _il.Emit(OpCodes.Brfalse, unordered);
            }
            else
            {
                var convertible = DeclareLocal(typeof(bool));
                EmitDatum(binary.Left);
                _il.Emit(OpCodes.Ldloca, left);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.TryToNumber);
                _il.Emit(OpCodes.Stloc, convertible);
                EmitNumber(binary.Right);
                _il.Emit(OpCodes.Stloc, right);
                _il.Emit(OpCodes.Ldloc, convertible);
                _il.Emit(OpCodes.Brfalse, unordered);
            }

            _il.Emit(OpCodes.Ldloc, left);
            _il.Emit(OpCodes.Ldloc, right);
            EmitComparisonValue(op, ComparisonOperands.FloatingPoint);
            _il.Emit(OpCodes.Br, end);
            _il.MarkLabel(unordered);
            _il.Emit(op == Operator.NotEqual ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            _il.MarkLabel(end);
            return true;
        }

        private static bool IsAlwaysNumericOperand(FlowValueType type)
        {
            // TryToNumber never fails for these kinds, so the runtime guard is
            // only required on the opposite operand.
            return FlowValueTypeFacts.IsNumberCompatible(type) ||
                type == FlowValueType.Boolean;
        }

        // A rounded 64-bit integer compares exactly against a 32-bit operand.
        // A Number operand can distinguish adjacent integers around 2^53.
        private static bool CanUseComparisonCache(FlowValueType source, FlowValueType other) =>
            source == FlowValueType.Dynamic && other is FlowValueType.Int32 or FlowValueType.UInt32;

        private bool TryEmitCachedParameterComparison(BinaryExpression binary)
        {
            var left = _code.GetExpressionType(binary.Left);
            var right = _code.GetExpressionType(binary.Right);
            var first = CanUseComparisonCache(left, right);
            if (!first && !CanUseComparisonCache(right, left)) return false;
            if (!TryGetCachedParameter(first ? binary.Left : binary.Right, out var number, out var valid))
                return false;

            // Evaluate both operands even for an invalid conversion. The right
            // operand may assign to the local whose old value we are comparing.
            var inequality = binary.Operator == Operator.NotEqual;
            if (first)
            {
                _il.Emit(OpCodes.Ldloc, valid);
                if (inequality) EmitBooleanNot();
                _il.Emit(OpCodes.Ldloc, number);
                EmitNumber(binary.Right);
            }
            else
            {
                EmitNumber(binary.Left);
                _il.Emit(OpCodes.Ldloc, number);
            }
            EmitComparisonValue(binary.Operator, ComparisonOperands.FloatingPoint);
            if (!first)
            {
                _il.Emit(OpCodes.Ldloc, valid);
                if (inequality) EmitBooleanNot();
            }
            _il.Emit(inequality ? OpCodes.Or : OpCodes.And);
            return true;
        }

        private bool TryGetCachedParameter(
            Expression expression,
            out LocalBuilder value,
            out LocalBuilder valid)
        {
            if (expression is NameExpression name && !_savedOperands.ContainsKey(expression))
            {
                var binding = _code.GetName(name);
                if (binding.IsLocal && HasNumericCache(binding.Local))
                {
                    value = _parameterNumbers[binding.Local.Value];
                    valid = _parameterNumberValid[binding.Local.Value];
                    return true;
                }
            }

            value = null;
            valid = null;
            return false;
        }

        private bool TryEmitCachedNumber(Expression expression)
        {
            if (!TryGetCachedParameter(expression, out var value, out _))
            {
                return false;
            }
            _il.Emit(OpCodes.Ldloc, value);
            return true;
        }

        private bool TryGetCachedBoolean(Expression expression, out LocalBuilder value)
        {
            if (expression is NameExpression name && !_savedOperands.ContainsKey(expression))
            {
                var binding = _code.GetName(name);
                if (binding.IsLocal && _parameterBooleans != null &&
                    (uint)binding.Local.Value < (uint)_parameterBooleans.Length &&
                    _parameterBooleans[binding.Local.Value] != null)
                {
                    value = _parameterBooleans[binding.Local.Value];
                    return true;
                }
            }
            value = null;
            return false;
        }

        private void EmitComparisonValue(Operator op, ComparisonOperands operands)
        {
            if (operands == ComparisonOperands.BooleanResult) return;
            var unsigned = operands == ComparisonOperands.Unsigned;
            if (op == Operator.Equal || op == Operator.NotEqual)
                _il.Emit(OpCodes.Ceq);
            else if (op == Operator.LessThan)
                _il.Emit(unsigned ? OpCodes.Clt_Un : OpCodes.Clt);
            else if (op == Operator.GreaterThan)
                _il.Emit(unsigned ? OpCodes.Cgt_Un : OpCodes.Cgt);
            else if (op == Operator.LessThanOrEqual)
                _il.Emit(operands == ComparisonOperands.Signed ? OpCodes.Cgt : OpCodes.Cgt_Un);
            else
                _il.Emit(operands == ComparisonOperands.Signed ? OpCodes.Clt : OpCodes.Clt_Un);

            if (op == Operator.NotEqual || op == Operator.LessThanOrEqual || op == Operator.GreaterThanOrEqual)
                EmitBooleanNot();
        }

        private void EmitComparisonBranch(Operator op, ComparisonOperands operands, Label target, bool whenTrue)
        {
            // For floating point, a false relational condition includes unordered
            // operands (NaN). For integers, .un depends only on signedness.
            var un = operands == ComparisonOperands.Unsigned ||
                (operands == ComparisonOperands.FloatingPoint && !whenTrue);
            OpCode branch;
            if (operands == ComparisonOperands.BooleanResult)
                branch = whenTrue ? OpCodes.Brtrue : OpCodes.Brfalse;
            else if (op == Operator.Equal || op == Operator.NotEqual)
                branch = (op == Operator.Equal) == whenTrue ? OpCodes.Beq : OpCodes.Bne_Un;
            else if (op == Operator.LessThan)
                branch = whenTrue ? (un ? OpCodes.Blt_Un : OpCodes.Blt) : (un ? OpCodes.Bge_Un : OpCodes.Bge);
            else if (op == Operator.GreaterThan)
                branch = whenTrue ? (un ? OpCodes.Bgt_Un : OpCodes.Bgt) : (un ? OpCodes.Ble_Un : OpCodes.Ble);
            else if (op == Operator.LessThanOrEqual)
                branch = whenTrue ? (un ? OpCodes.Ble_Un : OpCodes.Ble) : (un ? OpCodes.Bgt_Un : OpCodes.Bgt);
            else
                branch = whenTrue ? (un ? OpCodes.Bge_Un : OpCodes.Bge) : (un ? OpCodes.Blt_Un : OpCodes.Blt);
            _il.Emit(branch, target);
        }

        private void EmitInt64UInt64Comparison(
            Expression leftExpression,
            Expression rightExpression,
            Operator op)
        {
            var left = DeclareLocal(typeof(long));
            var right = DeclareLocal(typeof(ulong));
            EmitInt64Value(leftExpression);
            _il.Emit(OpCodes.Stloc, left);
            EmitUInt64Value(rightExpression);
            _il.Emit(OpCodes.Stloc, right);

            var nonNegative = _il.DefineLabel();
            var end = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, left);
            _il.Emit(OpCodes.Ldc_I8, 0L);
            _il.Emit(OpCodes.Bge, nonNegative);
            _il.Emit(
                op == Operator.NotEqual ||
                    op == Operator.LessThan ||
                    op == Operator.LessThanOrEqual
                    ? OpCodes.Ldc_I4_1
                    : OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Br, end);
            _il.MarkLabel(nonNegative);
            _il.Emit(OpCodes.Ldloc, left);
            _il.Emit(OpCodes.Ldloc, right);
            EmitComparisonValue(op, ComparisonOperands.Unsigned);
            _il.MarkLabel(end);
        }

        private void EmitUInt64Int64Comparison(
            Expression leftExpression,
            Expression rightExpression,
            Operator op)
        {
            var left = DeclareLocal(typeof(ulong));
            var right = DeclareLocal(typeof(long));
            EmitUInt64Value(leftExpression);
            _il.Emit(OpCodes.Stloc, left);
            EmitInt64Value(rightExpression);
            _il.Emit(OpCodes.Stloc, right);

            var nonNegative = _il.DefineLabel();
            var end = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, right);
            _il.Emit(OpCodes.Ldc_I8, 0L);
            _il.Emit(OpCodes.Bge, nonNegative);
            _il.Emit(
                op == Operator.NotEqual ||
                    op == Operator.GreaterThan ||
                    op == Operator.GreaterThanOrEqual
                    ? OpCodes.Ldc_I4_1
                    : OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Br, end);
            _il.MarkLabel(nonNegative);
            _il.Emit(OpCodes.Ldloc, left);
            _il.Emit(OpCodes.Ldloc, right);
            EmitComparisonValue(op, ComparisonOperands.Unsigned);
            _il.MarkLabel(end);
        }

        private StackValueKind EmitBitwise(Operator op, Expression left, Expression right, FlowValueType resultType)
        {
            var leftType = _code.GetExpressionType(left);
            var rightType = _code.GetExpressionType(right);
            if (leftType == rightType && leftType is FlowValueType.Int64 or FlowValueType.UInt64)
                return EmitExact64Binary(op, left, right, leftType);
            if (FlowValueTypeFacts.IsNumeric(leftType) && FlowValueTypeFacts.IsNumeric(rightType))
            {
                EmitInt32Operand(left);
                EmitInt32Operand(right);
                EmitBitwiseOperator(op);
                if (resultType == FlowValueType.UInt32)
                {
                    return StackValueKind.UInt32;
                }
                if (op == Operator.UnSignedRightShift)
                {
                    _il.Emit(OpCodes.Conv_U4);
                    _il.Emit(OpCodes.Conv_R_Un);
                    return StackValueKind.Number;
                }
                if (resultType == FlowValueType.Int32)
                {
                    return StackValueKind.Int32;
                }
                _il.Emit(OpCodes.Conv_R8);
                return StackValueKind.Number;
            }

            EmitDatum(left);
            EmitDatum(right);
            _il.Emit(OpCodes.Call, GetDynamicBinary(op));
            if (resultType == FlowValueType.Int32)
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                _il.Emit(OpCodes.Conv_I8);
                _il.Emit(OpCodes.Conv_I4);
                return StackValueKind.Int32;
            }
            if (resultType == FlowValueType.Number)
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                return StackValueKind.Number;
            }
            return StackValueKind.Datum;
        }

        private void EmitInt32Operand(Expression expression)
        {
            if (TryEmitSavedOperand(expression, out var savedKind))
                ConvertStackToBits(savedKind);
            else if (!TryEmitInt32AdditiveCoercion(expression))
                ConvertStackToBits(TryEmitCachedNumber(expression) || TryEmitAddAsNumber(expression)
                    ? StackValueKind.Number : EmitExpression(expression));
        }

        private void ConvertStackToBits(StackValueKind kind)
        {
            if (kind is StackValueKind.Int32 or StackValueKind.UInt32 or StackValueKind.Boolean) return;
            if (kind == StackValueKind.NumberInt64)
            {
                _il.Emit(OpCodes.Conv_I4);
                return;
            }
            ConvertStackToNumber(kind);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToInt32Bits);
        }

        private void EmitBitwiseOperator(Operator op, bool unsigned = false)
        {
            _il.Emit(op == Operator.BitwiseAnd ? OpCodes.And :
                op == Operator.BitwiseOr ? OpCodes.Or :
                op == Operator.BitwiseXor ? OpCodes.Xor :
                op == Operator.LeftShift ? OpCodes.Shl :
                op == Operator.SignedRightShift && !unsigned ? OpCodes.Shr : OpCodes.Shr_Un);
        }

        private StackValueKind EmitAssignment(AssignmentExpression assignment, bool resultUsed)
        {
            if (assignment.Left is DestructuringPattern pattern)
                return EmitDestructuring(pattern, assignment.Right, resultUsed);
            if (assignment.Left is not NameExpression name)
            {
                throw new NotSupportedException("Typed assignment target.");
            }
            return EmitNameAssignment(name, assignment.Right, resultUsed);
        }

        private StackValueKind EmitNameAssignment(NameExpression name, Expression right, bool resultUsed)
        {
            if (!resultUsed && _savedOperands.TryGetValue(name, out var target) && target.Kind == StackValueKind.Number)
            {
                EmitNumber(right);
                _il.Emit(OpCodes.Stloc, target.Local);
                return StackValueKind.Void;
            }
            var binding = _code.GetName(name);
            var contract = GetBindingContract(binding);
            if (!binding.IsLocal)
            {
                if (!binding.Upvalue.IsValid)
                {
                    _il.Emit(OpCodes.Ldarg_0);
                    _session.Builder.LoadStringConstant(_il, binding.Name);
                }
                if (contract == null) EmitDatum(right);
                else ConvertToDatum(EmitBoundary(right, contract, StackValueKind.Datum, materializeCallable: !binding.Upvalue.IsValid));
                if (binding.Upvalue.IsValid)
                {
                    var value = DeclareLocal(typeof(ScriptDatum));
                    _il.Emit(OpCodes.Stloc, value);
                    EmitStoreUpvalue(binding.Upvalue, value);
                    _il.Emit(OpCodes.Ldloc, value);
                    if (resultUsed && TypeReferenceFacts.TryGetFunctionType(_module.Declaration, contract, out var signature) &&
                        signature.IsStrong) EmitCallableView(signature);
                }
                else EmitScopeAccess(binding, write: true);
                return StackValueKind.Datum;
            }
            if (contract != null)
            {
                EmitLocalBoundary(binding.Local, right, contract, materializeCallable: false);
                if (resultUsed) _il.Emit(OpCodes.Dup);
                EmitStoreLocalFromStack(binding.Local);
                if (resultUsed && TypeReferenceFacts.TryGetFunctionType(_module.Declaration, contract, out var signature) &&
                    signature.IsStrong) EmitCallableView(signature);
                return resultUsed ? GetLocalStackKind(binding.Local) : StackValueKind.Void;
            }

            var localType = _code.GetLocalType(binding.Local);
            var nativeObject = _code.GetLocalNativeObjectType(binding.Local);
            if (nativeObject != null)
            {
                EmitNativeObjectReference(right, nativeObject);
                if (resultUsed) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? NativeReferenceKind(nativeObject) : StackValueKind.Void;
            }
            if (localType == FlowValueType.Int32)
            {
                EmitInt32Operand(right);
                if (resultUsed) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.Int32 : StackValueKind.Void;
            }
            if (localType == FlowValueType.UInt32)
            {
                EmitUInt32Value(right);
                if (resultUsed) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.UInt32 : StackValueKind.Void;
            }
            if (localType == FlowValueType.Int64)
            {
                EmitInt64Value(right);
                if (resultUsed) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.Int64 : StackValueKind.Void;
            }
            if (localType == FlowValueType.UInt64)
            {
                EmitUInt64Value(right);
                if (resultUsed) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.UInt64 : StackValueKind.Void;
            }
            if (localType == FlowValueType.Number)
            {
                if (_integerReadLocals?[binding.Local.Value] != null || _code.UsesWideIntegerStorage(binding.Local))
                {
                    var valueKind = EmitExpression(right);
                    if (resultUsed) _il.Emit(OpCodes.Dup);
                    EmitStoreNumberLocal(binding.Local, valueKind);
                    return resultUsed ? valueKind : StackValueKind.Void;
                }
                EmitNumber(right);
                if (resultUsed) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.Number : StackValueKind.Void;
            }
            if (localType == FlowValueType.Boolean)
            {
                EmitCondition(right);
                if (resultUsed) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.Boolean : StackValueKind.Void;
            }
            if (localType == FlowValueType.String)
            {
                EmitString(right);
                if (resultUsed) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.String : StackValueKind.Void;
            }

            if (FlowValueTypeFacts.IsPackedArray(localType))
            {
                EmitPackedArrayReference(right, localType);
                if (resultUsed) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? GetPackedLocalStackKind(localType) : StackValueKind.Void;
            }
            if (HasNumericCache(binding.Local))
            {
                var valueKind = EmitExpression(right);
                var value = DeclareLocal(GetStackClrType(valueKind));
                _il.Emit(OpCodes.Stloc, value);

                // Preserve the exact ScriptDatum assignment result while
                // refreshing the numeric shadow directly for native RHS
                // values. This avoids FromNumber -> TryToNumber round-trips
                // on branches that replace a dynamic local with a number.
                _il.Emit(OpCodes.Ldloc, value);
                ConvertToDatum(valueKind);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                if (valueKind is StackValueKind.Number or StackValueKind.NumberInt64 or StackValueKind.Int64 or
                    StackValueKind.UInt64 or StackValueKind.Int32 or StackValueKind.UInt32 or
                    StackValueKind.Boolean)
                {
                    _il.Emit(OpCodes.Ldloc, value);
                    ConvertStackToNumber(valueKind);
                    _il.Emit(OpCodes.Stloc, _parameterNumbers[binding.Local.Value]);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Stloc, _parameterNumberValid[binding.Local.Value]);
                }
                else
                {
                    var datum = DeclareLocal(typeof(ScriptDatum));
                    _il.Emit(OpCodes.Ldloc, _locals[binding.Local.Value]);
                    _il.Emit(OpCodes.Stloc, datum);
                    UpdateNumericCache(binding.Local, datum);
                }
                if (resultUsed) _il.Emit(OpCodes.Ldloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.Datum : StackValueKind.Void;
            }

            EmitDatum(right);
            if (resultUsed) _il.Emit(OpCodes.Dup);
            EmitStoreLocalFromStack(binding.Local);
            return resultUsed ? StackValueKind.Datum : StackValueKind.Void;
        }

        private StackValueKind EmitCompound(CompoundExpression expression, bool resultUsed)
        {
            var op = expression.Operator.SimplerOperator;
            if (expression.Left is NameExpression name)
            {
                var binding = _code.GetName(name);
                if (op == Operator.Coalesce)
                {
                    EmitDatum(name);
                    var end = BranchIfNotNull();
                    ConvertToDatum(EmitNameAssignment(name, expression.Right, resultUsed: true));
                    _il.MarkLabel(end);
                    return StackValueKind.Datum;
                }
                var localType = binding.IsLocal ? _code.GetLocalType(binding.Local) : FlowValueType.None;
                var resultType = _code.GetExpressionType(expression);
                if (FlowValueTypeFacts.IsBitwise(op))
                {
                    var contract = GetBindingContract(binding);
                    ValidateBoundary(expression, contract);
                    if (binding.IsLocal && !TryGetCapturedIndex(binding.Local, out _) &&
                        (contract == null || contract.Name is "int32" or "uint32" or "int64" or "uint64") &&
                        FlowValueTypeFacts.IsNumeric(localType) && localType == resultType &&
                        resultType == FlowValueTypeFacts.BinaryResult(op, _code.GetExpressionType(name), _code.GetExpressionType(expression.Right)))
                    {
                        var kind = EmitBitwise(op, name, expression.Right, resultType);
                        if (resultUsed) _il.Emit(OpCodes.Dup);
                        if (localType == FlowValueType.Number) EmitStoreNumberLocal(binding.Local, kind);
                        else EmitStoreLocalFromStack(binding.Local);
                        return resultUsed ? kind : StackValueKind.Void;
                    }
                    return EmitDynamicNameCompound(expression, binding, resultUsed);
                }
                if (TryEmitContractCompound(expression, binding, out var contractKind)) return contractKind;
                if (op == Operator.Add && localType == FlowValueType.String)
                {
                    EmitStringAddition(name, expression.Right);
                    if (resultUsed) _il.Emit(OpCodes.Dup);
                    _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                    return resultUsed ? StackValueKind.String : StackValueKind.Void;
                }
                if (localType == resultType && localType is FlowValueType.Int32 or FlowValueType.UInt32)
                {
                    if (localType == FlowValueType.Int32) EmitInt32Binary(op, name, expression.Right);
                    else EmitUInt32Binary(op, name, expression.Right);
                    if (resultUsed) _il.Emit(OpCodes.Dup);
                    _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                    return resultUsed ? GetScalarStackKind(localType) : StackValueKind.Void;
                }
                if (localType == resultType && localType is FlowValueType.Int64 or FlowValueType.UInt64)
                {
                    var signed = localType == FlowValueType.Int64;
                    if (_code.GetExpressionType(expression.Right) == localType)
                        EmitExact64Binary(op, name, expression.Right, localType);
                    else
                    {
                        EmitNumericBinary(op, name, expression.Right);
                        _il.Emit(OpCodes.Call, signed ? TypedRuntimeMetadata.CheckInt64Number : TypedRuntimeMetadata.CheckUInt64Number);
                    }
                    if (resultUsed) _il.Emit(OpCodes.Dup);
                    _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                    return resultUsed ? GetScalarStackKind(localType) : StackValueKind.Void;
                }
                if (localType == FlowValueType.Number)
                {
                    if ((_integerReadLocals?[binding.Local.Value] != null || _code.UsesWideIntegerStorage(binding.Local)) &&
                        resultType == FlowValueType.Int32)
                    {
                        EmitInt32Binary(op, name, expression.Right);
                        if (resultUsed) _il.Emit(OpCodes.Dup);
                        EmitStoreNumberLocal(binding.Local, StackValueKind.Int32);
                        return resultUsed ? StackValueKind.Int32 : StackValueKind.Void;
                    }
                    if (FlowValueTypeFacts.IsArithmetic(op) && op != Operator.Divide &&
                        _code.UsesWideIntegerStorage(binding.Local) && _code.IsExactIntegerNumber(expression) &&
                        CanEmitIntegerNumber(name) && CanEmitIntegerNumber(expression.Right))
                    {
                        EmitIntegerNumber(name);
                        EmitIntegerNumber(expression.Right);
                        EmitArithmeticOperator(op);
                        if (resultUsed) _il.Emit(OpCodes.Dup);
                        EmitStoreNumberLocal(binding.Local, StackValueKind.NumberInt64);
                        return resultUsed ? StackValueKind.NumberInt64 : StackValueKind.Void;
                    }
                    EmitNumericBinary(op, name, expression.Right);
                    if (resultUsed) _il.Emit(OpCodes.Dup);
                    EmitStoreNumberLocal(binding.Local, StackValueKind.Number);
                    return resultUsed ? StackValueKind.Number : StackValueKind.Void;
                }

                return EmitDynamicNameCompound(expression, binding, resultUsed);
            }

            if (expression.Left is GetPropertyExpression property &&
                TryGetStaticPropertyName(property.Property, out var propertyName))
            {
                if (TryEmitNativeFieldCompoundWrite(expression, property, propertyName, out var nativeKind))
                    return nativeKind;
                if (TryGetClrMember(
                        property.Object,
                        propertyName,
                        false,
                        out var clrOwner,
                        out var clrStatic,
                        out var clrRead,
                        property) &&
                    TryGetClrMember(
                        property.Object,
                        propertyName,
                        true,
                        out _,
                        out _,
                        out var clrWrite,
                        property))
                {
                    var clrReceiver = SaveClrOperand(property.Object);
                    var fieldKind = EmitClrMemberRead(clrReceiver, propertyName, clrOwner, clrStatic, clrRead);
                    var clrEnd = EmitMemberCompoundValue(expression, fieldKind, null);
                    var clrValue = DeclareLocal(typeof(ScriptDatum));
                    _il.Emit(OpCodes.Stloc, clrValue);
                    EmitClrMemberWrite(clrReceiver, clrValue, propertyName, clrOwner, clrStatic, clrWrite);
                    if (clrEnd.HasValue) _il.MarkLabel(clrEnd.Value);
                    return StackValueKind.Datum;
                }
                if (GetStructuralFieldType(property) is { } contract)
                    return EmitDeclaredUpdate(property.Object, propertyName, contract, expression);
                var receiverKind = EmitExpression(property.Object, memberReceiver: true);
                var objectReceiver = receiverKind == StackValueKind.Object;
                if (!objectReceiver) ConvertToDatum(receiverKind);
                var receiver = DeclareLocal(objectReceiver ? typeof(ScriptObject) : typeof(ScriptDatum));
                _il.Emit(OpCodes.Stloc, receiver);
                _il.Emit(OpCodes.Ldloc, receiver);
                _il.Emit(OpCodes.Ldarg_0);
                _session.Builder.LoadStringConstant(_il, propertyName);
                _il.Emit(OpCodes.Call, objectReceiver ? TypedRuntimeMetadata.GetObjectProperty : TypedRuntimeMetadata.GetProperty);
                var end = EmitMemberCompoundValue(expression, StackValueKind.Datum, null);
                var result = DeclareLocal(typeof(ScriptDatum));
                _il.Emit(OpCodes.Stloc, result);
                _il.Emit(OpCodes.Ldloc, receiver);
                _il.Emit(OpCodes.Ldarg_0);
                _session.Builder.LoadStringConstant(_il, propertyName);
                _il.Emit(OpCodes.Ldloc, result);
                _il.Emit(OpCodes.Call, objectReceiver ? TypedRuntimeMetadata.SetObjectProperty : TypedRuntimeMetadata.SetProperty);
                if (end.HasValue) _il.MarkLabel(end.Value);
                return StackValueKind.Datum;
            }

            if (expression.Left is GetElementExpression element)
            {
                if (TryGetNativeIndexer(element.Object, element.Index, out var nativeOwner))
                    return EmitNativeIndexCompound(expression, element, nativeOwner);
                if (_code.GetShape(_module, element.Object) is { } shape)
                    return EmitIndexedField(shape, element.Object, element.Index, expression);
                var arrayType = _code.GetExpressionType(element.Object);

                if (op != Operator.Coalesce && FlowValueTypeFacts.IsPackedArray(arrayType) &&
                    FlowValueTypeFacts.IsNumeric(_code.GetExpressionType(element.Index)) &&
                    FlowValueTypeFacts.IsNumeric(_code.GetExpressionType(expression)) &&
                    (!FlowValueTypeFacts.IsBitwise(op) ||
                        FlowValueTypeFacts.IsNumeric(_code.GetExpressionType(element)) &&
                        FlowValueTypeFacts.IsNumeric(_code.GetExpressionType(expression.Right))))
                {
                    return EmitPackedCompound(expression, element, arrayType, op, resultUsed);
                }

                var receiver = DeclareLocal(typeof(ScriptDatum));
                var nativeIndex = IsNativeIndex(element.Index);
                var numberIndex = !nativeIndex &&
                    FlowValueTypeFacts.IsNumberCompatible(_code.GetExpressionType(element.Index));
                var index = DeclareLocal(nativeIndex
                    ? typeof(int)
                    : numberIndex ? typeof(double) : typeof(ScriptDatum));
                EmitDatum(element.Object);
                _il.Emit(OpCodes.Stloc, receiver);
                if (nativeIndex) EmitInt32Value(element.Index);
                else if (numberIndex) EmitNumber(element.Index);
                else EmitDatum(element.Index);
                _il.Emit(OpCodes.Stloc, index);
                _il.Emit(OpCodes.Ldloc, receiver);
                _il.Emit(OpCodes.Ldloc, index);
                EmitIndexContext(nativeIndex || numberIndex);
                _il.Emit(OpCodes.Call, ElementGetter(nativeIndex, numberIndex));
                var end = EmitMemberCompoundValue(expression, StackValueKind.Datum, null);
                var result = DeclareLocal(typeof(ScriptDatum));
                _il.Emit(OpCodes.Stloc, result);
                _il.Emit(OpCodes.Ldloc, receiver);
                _il.Emit(OpCodes.Ldloc, index);
                EmitIndexContext(nativeIndex || numberIndex);
                _il.Emit(OpCodes.Ldloc, result);
                _il.Emit(OpCodes.Call, ElementSetter(nativeIndex, numberIndex));
                if (end.HasValue) _il.MarkLabel(end.Value);
                return StackValueKind.Datum;
            }

            throw new NotSupportedException("Typed compound target.");
        }

        private StackValueKind EmitDynamicNameCompound(CompoundExpression expression, BoundName binding, bool resultUsed)
        {
            var result = DeclareLocal(typeof(ScriptDatum));
            EmitDatum(expression.Left);
            EmitDatum(expression.Right);
            _il.Emit(OpCodes.Call, GetDynamicBinary(expression.Operator.SimplerOperator));
            _il.Emit(OpCodes.Stloc, result);
            EmitStoreBoundName(binding, result);
            if (resultUsed) _il.Emit(OpCodes.Ldloc, result);
            return resultUsed ? StackValueKind.Datum : StackValueKind.Void;
        }

        private Label? EmitMemberCompoundValue(CompoundExpression expression, StackValueKind left, TypeReference contract)
        {
            var op = expression.Operator.SimplerOperator;
            if (op == Operator.Coalesce)
            {
                ConvertToDatum(left);
                var end = BranchIfNotNull();
                EmitDatum(expression.Right);
                return end;
            }
            var right = _code.GetExpressionType(expression.Right);
            if (left is StackValueKind.Number or StackValueKind.Int32 or StackValueKind.UInt32 &&
                FlowValueTypeFacts.IsNumberCompatible(right) && FlowValueTypeFacts.IsArithmetic(op))
            {
                ConvertStackToNumber(left);
                EmitNumericBinaryRight(op, expression.Right);
                if (contract?.Name == "float32")
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.RoundFloat32);
                if (NarrowIntegerInfo.For(contract?.Name) is { } narrow)
                {
                    _il.Emit(OpCodes.Call, narrow.FromNumber);
                    ConvertToDatum(StackValueKind.Int32);
                }
                else if (contract?.Name is "int32" or "uint32")
                {
                    var signed = contract.Name == "int32";
                    _il.Emit(OpCodes.Call, signed ? TypedRuntimeMetadata.CheckInt32Number : TypedRuntimeMetadata.CheckUInt32Number);
                    ConvertToDatum(signed ? StackValueKind.Int32 : StackValueKind.UInt32);
                }
                else ConvertToDatum(StackValueKind.Number);
                return null;
            }
            if (FlowValueTypeFacts.IsArithmetic(op) && MatchesExact64(left, right))
            {
                EmitExact64BinaryRight(op, expression.Right, right);
                ConvertToDatum(left);
                return null;
            }
            ConvertToDatum(left);
            EmitDatum(expression.Right);
            _il.Emit(OpCodes.Call, GetDynamicBinary(op));
            EmitDatumBoundary(contract);
            return null;
        }

        private StackValueKind EmitPackedCompound(CompoundExpression expression,
            GetElementExpression element, FlowValueType arrayType, Operator op, bool resultUsed)
        {
            var kind = EmitPackedUpdateTarget(element, arrayType, out var receiver, out var index);
            var right = _code.GetExpressionType(expression.Right);
            if (MatchesExact64(kind, right))
            {
                EmitExact64BinaryRight(op, expression.Right, right);
                if (op == Operator.UnSignedRightShift) kind = StackValueKind.UInt64;
            }
            else if (FlowValueTypeFacts.IsBitwise(op))
            {
                ConvertStackToBits(kind);
                EmitInt32Operand(expression.Right);
                EmitBitwiseOperator(op);
                kind = op == Operator.UnSignedRightShift ? StackValueKind.UInt32 : StackValueKind.Int32;
            }
            else if (!resultUsed && (op == Operator.Add || op == Operator.Subtract) &&
                kind is StackValueKind.Int32 or StackValueKind.UInt32 &&
                right is FlowValueType.Int32 or FlowValueType.UInt32)
            {
                // Only the stored low bits are observed. Two 32-bit operands
                // add/subtract exactly in Number, so native wrapping is safe.
                EmitInt32Value(expression.Right);
                _il.Emit(op == Operator.Add ? OpCodes.Add : OpCodes.Sub);
            }
            else
            {
                ConvertStackToNumber(kind);
                EmitNumericBinaryRight(op, expression.Right);
                kind = StackValueKind.Number;
            }
            return EmitPackedUpdateStore(arrayType, kind, receiver, index, resultUsed);
        }

        private void EmitNumericBinary(Operator op, Expression left, Expression right)
        {
            EmitNumber(left);
            EmitNumericBinaryRight(op, right);
        }

        private void EmitNumericBinaryRight(Operator op, Expression right)
        {
            EmitNumber(right);
            EmitArithmeticOperator(op);
        }

        private void EmitArithmeticOperator(Operator op)
        {
            _il.Emit(op == Operator.Add ? OpCodes.Add :
                op == Operator.Subtract ? OpCodes.Sub :
                op == Operator.Multiply ? OpCodes.Mul :
                op == Operator.Divide ? OpCodes.Div :
                op == Operator.Modulo ? OpCodes.Rem : throw new NotSupportedException("Native arithmetic operator."));
        }

        /// <summary>
        /// Emits the native operator for Int32 arithmetic. Remainder goes
        /// through a helper so a zero divisor reports a script error instead of
        /// a CLR one, and <c>MinValue % -1</c> does not overflow.
        /// </summary>
        private void EmitInt32ArithmeticOperator(Operator op)
        {
            if (op == Operator.Modulo)
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ModuloInt32);
                return;
            }
            EmitArithmeticOperator(op);
        }

        private void EmitUInt32ArithmeticOperator(Operator op)
        {
            if (op == Operator.Modulo)
            {
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ModuloUInt32);
                return;
            }
            EmitArithmeticOperator(op);
        }

        private void EmitUInt32Binary(Operator op, Expression left, Expression right)
        {
            EmitUInt32Value(left);
            if (FlowValueTypeFacts.IsArithmetic(op) && op != Operator.Divide)
            {
                EmitUInt32Value(right);
                EmitUInt32ArithmeticOperator(op);
                return;
            }
            throw new NotSupportedException("Native UInt32 compound operator.");
        }

        private void EmitInt32Binary(Operator op, Expression left, Expression right)
        {
            if (FlowValueTypeFacts.IsArithmetic(op) && op != Operator.Divide)
            {
                if ((_code.GetExpressionType(left) != FlowValueType.Int32 || _code.GetExpressionType(right) != FlowValueType.Int32) &&
                    _code.IsIntegerNumber(left) && _code.IsIntegerNumber(right))
                {
                    EmitIntegerNumber(left);
                    EmitIntegerNumber(right);
                    EmitArithmeticOperator(op);
                    _il.Emit(OpCodes.Conv_I4);
                    return;
                }
                EmitInt32Value(left);
                EmitInt32Value(right);
                EmitInt32ArithmeticOperator(op);
                return;
            }
            throw new NotSupportedException("Native Int32 compound operator.");
        }

        private static bool MatchesExact64(StackValueKind left, FlowValueType right) =>
            left == StackValueKind.Int64 && right == FlowValueType.Int64 ||
            left == StackValueKind.UInt64 && right == FlowValueType.UInt64;

        private StackValueKind EmitExact64Binary(Operator op, Expression left, Expression right, FlowValueType type)
        {
            EmitExact64Operand(left, type == FlowValueType.UInt64);
            EmitExact64BinaryRight(op, right, type);
            return type == FlowValueType.UInt64 || op == Operator.UnSignedRightShift
                ? StackValueKind.UInt64 : StackValueKind.Int64;
        }

        private void EmitExact64Operand(Expression operand, bool unsigned)
        {
            // Arithmetic sign-extends int32, including negative operands in wrapping uint64 operations.
            if (_code.GetExpressionType(operand) == FlowValueType.Int32)
            {
                EmitInt32Value(operand);
                _il.Emit(OpCodes.Conv_I8);
            }
            else if (unsigned) EmitUInt64Value(operand);
            else EmitInt64Value(operand);
        }

        private void EmitExact64BinaryRight(Operator op, Expression right, FlowValueType type)
        {
            var unsigned = type == FlowValueType.UInt64;
            EmitExact64Operand(right, unsigned);

            if (FlowValueTypeFacts.IsBitwise(op))
            {
                if (op == Operator.LeftShift || op == Operator.SignedRightShift || op == Operator.UnSignedRightShift)
                    _il.Emit(OpCodes.Conv_I4);
                EmitBitwiseOperator(op, unsigned);
            }
            else if (op == Operator.Divide)
                _il.Emit(OpCodes.Call, unsigned ? TypedRuntimeMetadata.DivideUInt64 : TypedRuntimeMetadata.DivideInt64);
            else if (op == Operator.Modulo)
                _il.Emit(OpCodes.Call, unsigned ? TypedRuntimeMetadata.ModuloUInt64 : TypedRuntimeMetadata.ModuloInt64);
            else EmitArithmeticOperator(op);
        }

        // Destructuring consumes the value on the stack. Operators which also
        // return the converted value supply a local to retain it.
        private void EmitStoreLocalDatum(BoundName binding, TypeReference contract, LocalBuilder result = null)
        {
            if (contract != null)
            {
                var kind = EmitDatumBoundaryValue(contract, GetLocalStackKind(binding.Local));
                if (result != null)
                {
                    _il.Emit(OpCodes.Dup);
                    ConvertToDatum(kind);
                    _il.Emit(OpCodes.Stloc, result);
                }
                ConvertBoundaryToLocal(binding.Local, kind);
            }
            else
            {
                switch (_code.GetLocalType(binding.Local))
                {
                    case FlowValueType.Int32:
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                        _il.Emit(OpCodes.Conv_I4);
                        break;
                    case FlowValueType.UInt32:
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                        _il.Emit(OpCodes.Conv_U4);
                        break;
                    case FlowValueType.Int64:
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckInt64Value);
                        break;
                    case FlowValueType.UInt64:
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckUInt64Value);
                        break;
                    case FlowValueType.Number:
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                        if (_code.UsesWideIntegerStorage(binding.Local)) ConvertStackToIntegerNumber(StackValueKind.Number);
                        break;
                    case FlowValueType.Boolean:
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToBooleanDatum);
                        break;
                    case FlowValueType.String:
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumToString);
                        break;
                    case FlowValueType.Int32Array:
                    case FlowValueType.Int8Array:
                    case FlowValueType.Float32Array:
                    case FlowValueType.Float64Array:
                    case FlowValueType.BooleanArray:
                    case FlowValueType.UInt8Array:
                    case FlowValueType.Int16Array:
                    case FlowValueType.UInt16Array:
                    case FlowValueType.UInt32Array:
                    case FlowValueType.Int64Array:
                    case FlowValueType.UInt64Array:
                        EmitCheckedDatumConversion(_code.GetLocalType(binding.Local));
                        break;
                }
            }
            EmitStoreLocalFromStack(binding.Local);
        }

        private void EmitStoreBoundName(BoundName binding, LocalBuilder value)
        {
            var contract = GetBindingContract(binding);
            if (binding.IsLocal)
            {
                _il.Emit(OpCodes.Ldloc, value);
                EmitStoreLocalDatum(binding, contract, value);
                return;
            }
            if (contract != null)
            {
                _il.Emit(OpCodes.Ldloc, value);
                EmitDatumBoundary(contract);
                _il.Emit(OpCodes.Stloc, value);
            }
            if (binding.Upvalue.IsValid)
            {
                EmitStoreUpvalue(binding.Upvalue, value);
                return;
            }
            _il.Emit(OpCodes.Ldarg_0);
            _session.Builder.LoadStringConstant(_il, binding.Name);
            _il.Emit(OpCodes.Ldloc, value);
            EmitScopeAccess(binding, write: true);
            _il.Emit(OpCodes.Pop);
        }

        private bool IsModuleBinding(BoundName binding)
        {
            return binding.ModuleSymbol.IsValid &&
                !_session.CompileSession.Symbols[binding.ModuleSymbol].HasFlag(BackendSymbolFlags.DeclaredOnly);
        }

        private StackValueKind EmitUnary(UnaryExpression unary, bool resultUsed, StackValueKind preferred)
        {
            var op = unary.Operator;
            if (op == Operator.PreIncrement || op == Operator.PostIncrement ||
                op == Operator.PreDecrement || op == Operator.PostDecrement)
            {
                return EmitNumericMutation(unary, resultUsed);
            }
            if (op == Operator.Negate)
            {
                if (_code.GetExpressionType(unary) == FlowValueType.Int64 &&
                    unary.Expression is LiteralExpression
                    {
                        Token: NumberToken
                        {
                            Suffix: NumericLiteralSuffix.Int64
                        } number
                    } &&
                    number.TryGetNegatedInt64(out var negated))
                {
                    _il.Emit(OpCodes.Ldc_I8, negated);
                    return StackValueKind.Int64;
                }
                if (_code.GetExpressionType(unary) == FlowValueType.Int32)
                {
                    EmitInt32Value(unary.Expression);
                    _il.Emit(OpCodes.Neg);
                    return StackValueKind.Int32;
                }
                if (_code.GetExpressionType(unary) == FlowValueType.Int64)
                {
                    EmitInt64Value(unary.Expression);
                    _il.Emit(OpCodes.Neg);
                    return StackValueKind.Int64;
                }
                if (_code.GetExpressionType(unary) == FlowValueType.UInt64)
                {
                    EmitUInt64Value(unary.Expression);
                    _il.Emit(OpCodes.Neg);
                    return StackValueKind.UInt64;
                }
                if (_code.GetExpressionType(unary) == FlowValueType.Number)
                {
                    if (_code.IsExactIntegerNumber(unary) && CanEmitIntegerNumber(unary.Expression))
                    {
                        EmitIntegerNumber(unary.Expression);
                        _il.Emit(OpCodes.Neg);
                        return StackValueKind.NumberInt64;
                    }
                    EmitArithmeticNumber(unary.Expression);
                    _il.Emit(OpCodes.Neg);
                    return StackValueKind.Number;
                }
                EmitDatum(unary.Expression);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.Negate);
                return StackValueKind.Datum;
            }
            if (op == Operator.LogicalNot)
            {
                EmitCondition(unary.Expression);
                EmitBooleanNot();
                return StackValueKind.Boolean;
            }
            if (op == Operator.BitwiseNot)
            {
                if (_code.GetExpressionType(unary) == FlowValueType.Int64)
                {
                    EmitInt64Value(unary.Expression);
                    _il.Emit(OpCodes.Not);
                    return StackValueKind.Int64;
                }
                if (_code.GetExpressionType(unary) == FlowValueType.UInt64)
                {
                    EmitUInt64Value(unary.Expression);
                    _il.Emit(OpCodes.Not);
                    return StackValueKind.UInt64;
                }
                if (FlowValueTypeFacts.IsNumeric(_code.GetExpressionType(unary.Expression)))
                {
                    if (_code.GetExpressionType(unary) == FlowValueType.UInt32)
                    {
                        EmitUInt32Value(unary.Expression);
                    }
                    else
                    {
                        EmitInt32Operand(unary.Expression);
                    }
                    _il.Emit(OpCodes.Not);
                }
                else
                {
                    EmitDatum(unary.Expression);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.BitwiseNot);
                    if (_code.GetExpressionType(unary) == FlowValueType.Int32)
                    {
                        _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                        _il.Emit(OpCodes.Conv_I8);
                        _il.Emit(OpCodes.Conv_I4);
                        return StackValueKind.Int32;
                    }
                    return StackValueKind.Datum;
                }
                return _code.GetExpressionType(unary) == FlowValueType.UInt32
                    ? StackValueKind.UInt32
                    : StackValueKind.Int32;
            }
            if (op == Operator.TypeOf)
            {
                EmitDatum(unary.Expression);
                if (preferred == StackValueKind.String)
                {
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.TypeOfString);
                    return StackValueKind.String;
                }
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.TypeOf);
                return StackValueKind.Datum;
            }
            throw new NotSupportedException("Typed unary operator.");
        }

        private StackValueKind EmitNumericMutation(UnaryExpression unary, bool resultUsed)
        {
            if (unary.Expression is GetPropertyExpression property)
            {
                if (TryGetStaticPropertyName(property.Property, out var fieldName) &&
                    GetStructuralFieldType(property.Object, fieldName) is { } contract)
                    return EmitDeclaredUpdate(property.Object, fieldName, contract, unary);
                var nativeKind = TryEmitNativeFieldMutation(unary, property);
                if (nativeKind.HasValue)
                {
                    return nativeKind.Value;
                }
                return EmitDynamicMutation(unary);
            }
            if (unary.Expression is GetElementExpression element)
            {
                if (_code.GetShape(_module, element.Object) is { } shape)
                    return EmitIndexedField(shape, element.Object, element.Index, unary);
                var arrayType = _code.GetExpressionType(element.Object);

                if (FlowValueTypeFacts.IsPackedArray(arrayType) &&
                    FlowValueTypeFacts.IsNumeric(_code.GetExpressionType(element.Index)))
                {
                    return EmitPackedMutation(unary, element, arrayType, resultUsed);
                }
                return EmitDynamicMutation(unary);
            }
            if (unary.Expression is not NameExpression name)
            {
                return EmitDynamicMutation(unary);
            }
            var binding = _code.GetName(name);
            if (!binding.IsLocal)
            {
                return EmitDynamicMutation(unary);
            }

            var increment = unary.Operator == Operator.PreIncrement || unary.Operator == Operator.PostIncrement;
            var postfix = unary.Operator == Operator.PostIncrement || unary.Operator == Operator.PostDecrement;
            var integerContract = GetBindingContract(binding)?.Name;
            if (_code.GetLocalType(binding.Local) == FlowValueType.Int32 &&
                _code.GetExpressionType(unary) == FlowValueType.Int32)
            {
                _il.Emit(OpCodes.Ldloc, _locals[binding.Local.Value]);
                if (resultUsed && postfix) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(integerContract == "int32"
                    ? increment ? OpCodes.Add_Ovf : OpCodes.Sub_Ovf
                    : increment ? OpCodes.Add : OpCodes.Sub);
                if (NarrowIntegerInfo.For(integerContract) is { } narrow)
                    _il.Emit(OpCodes.Call, narrow.FromInt32);
                if (resultUsed && !postfix) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.Int32 : StackValueKind.Void;
            }
            if (_code.GetLocalType(binding.Local) == FlowValueType.UInt32 &&
                _code.GetExpressionType(unary) == FlowValueType.UInt32)
            {
                _il.Emit(OpCodes.Ldloc, _locals[binding.Local.Value]);
                if (resultUsed && postfix) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(integerContract == "uint32"
                    ? increment ? OpCodes.Add_Ovf_Un : OpCodes.Sub_Ovf_Un
                    : increment ? OpCodes.Add : OpCodes.Sub);
                if (resultUsed && !postfix) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.UInt32 : StackValueKind.Void;
            }
            if (_code.GetLocalType(binding.Local) == FlowValueType.Int64 &&
                _code.GetExpressionType(unary) == FlowValueType.Int64)
            {
                _il.Emit(OpCodes.Ldloc, _locals[binding.Local.Value]);
                if (resultUsed && postfix) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldc_I8, 1L);
                _il.Emit(increment ? OpCodes.Add : OpCodes.Sub);
                if (resultUsed && !postfix) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.Int64 : StackValueKind.Void;
            }
            if (_code.GetLocalType(binding.Local) == FlowValueType.UInt64 &&
                _code.GetExpressionType(unary) == FlowValueType.UInt64)
            {
                _il.Emit(OpCodes.Ldloc, _locals[binding.Local.Value]);
                if (resultUsed && postfix) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldc_I8, 1L);
                _il.Emit(increment ? OpCodes.Add : OpCodes.Sub);
                if (resultUsed && !postfix) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _locals[binding.Local.Value]);
                return resultUsed ? StackValueKind.UInt64 : StackValueKind.Void;
            }
            if (_code.GetLocalType(binding.Local) != FlowValueType.Number)
            {
                if (!resultUsed && GetLocalStackKind(binding.Local) == StackValueKind.Datum)
                {
                    EmitDatum(name);
                    _il.Emit(OpCodes.Ldc_R8, increment ? 1d : -1d);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ChangeByOne);
                    EmitStoreLocalDatum(binding, GetBindingContract(binding));
                    return StackValueKind.Void;
                }
                return EmitDynamicMutation(unary);
            }
            if (_code.UsesWideIntegerStorage(binding.Local))
            {
                _il.Emit(OpCodes.Ldloc, _locals[binding.Local.Value]);
                if (resultUsed && postfix) _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldc_I8, 1L);
                _il.Emit(increment ? OpCodes.Add : OpCodes.Sub);
                if (resultUsed && !postfix) _il.Emit(OpCodes.Dup);
                EmitStoreNumberLocal(binding.Local, StackValueKind.NumberInt64);
                return resultUsed ? StackValueKind.NumberInt64 : StackValueKind.Void;
            }
            _il.Emit(OpCodes.Ldloc, _locals[binding.Local.Value]);
            if (resultUsed && postfix) _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Ldc_R8, 1d);
            _il.Emit(increment ? OpCodes.Add : OpCodes.Sub);
            if (integerContract == "float32") _il.Emit(OpCodes.Call, TypedRuntimeMetadata.RoundFloat32);
            if (resultUsed && !postfix) _il.Emit(OpCodes.Dup);
            EmitStoreLocalFromStack(binding.Local);
            return resultUsed ? StackValueKind.Number : StackValueKind.Void;
        }

        private StackValueKind EmitPackedUpdateTarget(GetElementExpression element, FlowValueType arrayType,
            out LocalBuilder receiver, out LocalBuilder index)
        {
            receiver = DeclareLocal(TypedRuntimeMetadata.PackedArray(arrayType).Items.FieldType);
            var items = EmitPackedReceiver(element.Object, arrayType);
            index = DeclareLocal(typeof(int));
            EmitArrayIndex(element.Index);
            _il.Emit(OpCodes.Stloc, index);
            if (items != null) _il.Emit(OpCodes.Ldfld, items);
            _il.Emit(OpCodes.Stloc, receiver);
            _il.Emit(OpCodes.Ldloc, receiver);
            _il.Emit(OpCodes.Ldloc, index);
            return EmitPackedElementLoad(arrayType);
        }

        private StackValueKind EmitPackedUpdateStore(FlowValueType arrayType, StackValueKind kind,
            LocalBuilder receiver, LocalBuilder index, bool resultUsed)
        {
            var value = DeclareLocal(GetStackClrType(kind));
            _il.Emit(OpCodes.Stloc, value);
            _il.Emit(OpCodes.Ldloc, receiver);
            _il.Emit(OpCodes.Ldloc, index);
            _il.Emit(OpCodes.Ldloc, value);
            EmitPackedElementStore(arrayType, kind);
            if (!resultUsed) return StackValueKind.Void;
            _il.Emit(OpCodes.Ldloc, value);
            return kind;
        }

        private StackValueKind EmitPackedMutation(UnaryExpression unary,
            GetElementExpression element, FlowValueType arrayType, bool resultUsed)
        {
            var operand = EmitPackedUpdateTarget(element, arrayType, out var receiver, out var index);
            var postfix = unary.Operator == Operator.PostIncrement || unary.Operator == Operator.PostDecrement;
            var increment = unary.Operator == Operator.PreIncrement || unary.Operator == Operator.PostIncrement;
            LocalBuilder previous = null;
            if (resultUsed && postfix)
            {
                previous = DeclareLocal(GetStackClrType(operand));
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, previous);
            }
            var kind = operand;
            if (operand is StackValueKind.Int64 or StackValueKind.UInt64)
                _il.Emit(OpCodes.Ldc_I8, 1L);
            else if (operand is StackValueKind.Int32 or StackValueKind.UInt32)
            {
                // A prefix result can exceed the element width by one. Widen only
                // when the caller observes it, then store the low bits as usual.
                if (resultUsed && !postfix)
                {
                    _il.Emit(operand == StackValueKind.UInt32 ? OpCodes.Conv_U8 : OpCodes.Conv_I8);
                    _il.Emit(OpCodes.Ldc_I8, 1L);
                    kind = StackValueKind.NumberInt64;
                }
                else _il.Emit(OpCodes.Ldc_I4_1);
            }
            else
            {
                ConvertStackToNumber(operand);
                _il.Emit(OpCodes.Ldc_R8, 1d);
                kind = StackValueKind.Number;
            }
            _il.Emit(increment ? OpCodes.Add : OpCodes.Sub);
            var result = EmitPackedUpdateStore(arrayType, kind, receiver, index, resultUsed && !postfix);
            if (previous == null) return result;
            _il.Emit(OpCodes.Ldloc, previous);
            return operand;
        }

        private StackValueKind EmitDynamicMutation(UnaryExpression unary)
        {
            var delta = unary.Operator == Operator.PreIncrement || unary.Operator == Operator.PostIncrement
                ? 1d
                : -1d;
            var postfix = unary.Operator == Operator.PostIncrement || unary.Operator == Operator.PostDecrement;
            var oldValue = DeclareLocal(typeof(ScriptDatum));
            var newValue = DeclareLocal(typeof(ScriptDatum));

            if (unary.Expression is NameExpression name)
            {
                var binding = _code.GetName(name);
                EmitDatum(name);
                _il.Emit(OpCodes.Stloc, oldValue);
                EmitChangedValue(oldValue, newValue, delta);
                EmitStoreBoundName(binding, newValue);
            }
            else if (unary.Expression is GetPropertyExpression property &&
                TryGetStaticPropertyName(property.Property, out var propertyName))
            {
                if (TryGetClrMember(
                        property.Object,
                        propertyName,
                        false,
                        out var clrOwner,
                        out var clrStatic,
                        out var clrRead,
                        property) &&
                    TryGetClrMember(
                        property.Object,
                        propertyName,
                        true,
                        out _,
                        out _,
                        out var clrWrite,
                        property))
                {
                    var clrReceiver = SaveClrOperand(property.Object);
                    ConvertToDatum(EmitClrMemberRead(clrReceiver, propertyName, clrOwner, clrStatic, clrRead));
                    _il.Emit(OpCodes.Stloc, oldValue);
                    EmitChangedValue(oldValue, newValue, delta);
                    EmitClrMemberWrite(clrReceiver, newValue, propertyName, clrOwner, clrStatic, clrWrite);
                    _il.Emit(OpCodes.Pop);
                    _il.Emit(OpCodes.Ldloc, postfix ? oldValue : newValue);
                    return StackValueKind.Datum;
                }
                var receiverKind = EmitExpression(property.Object, memberReceiver: true);
                if (receiverKind == StackValueKind.Object)
                {
                    var objectReceiver = DeclareLocal(typeof(ScriptObject));
                    _il.Emit(OpCodes.Stloc, objectReceiver);
                    _il.Emit(OpCodes.Ldloc, objectReceiver);
                    _il.Emit(OpCodes.Ldarg_0);
                    _session.Builder.LoadStringConstant(_il, propertyName);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetObjectProperty);
                    _il.Emit(OpCodes.Stloc, oldValue);
                    EmitChangedValue(oldValue, newValue, delta);
                    _il.Emit(OpCodes.Ldloc, objectReceiver);
                    _il.Emit(OpCodes.Ldarg_0);
                    _session.Builder.LoadStringConstant(_il, propertyName);
                    _il.Emit(OpCodes.Ldloc, newValue);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SetObjectProperty);
                    _il.Emit(OpCodes.Stloc, newValue);
                }
                else
                {
                    ConvertToDatum(receiverKind);
                    var receiver = DeclareLocal(typeof(ScriptDatum));
                    _il.Emit(OpCodes.Stloc, receiver);
                    _il.Emit(OpCodes.Ldloc, receiver);
                    _il.Emit(OpCodes.Ldarg_0);
                    _session.Builder.LoadStringConstant(_il, propertyName);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.GetProperty);
                    _il.Emit(OpCodes.Stloc, oldValue);
                    EmitChangedValue(oldValue, newValue, delta);
                    _il.Emit(OpCodes.Ldloc, receiver);
                    _il.Emit(OpCodes.Ldarg_0);
                    _session.Builder.LoadStringConstant(_il, propertyName);
                    _il.Emit(OpCodes.Ldloc, newValue);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.SetProperty);
                    _il.Emit(OpCodes.Stloc, newValue);
                }
            }
            else if (unary.Expression is GetElementExpression nativeElement &&
                TryGetNativeIndexer(nativeElement.Object, nativeElement.Index, out var nativeOwner))
            {
                EmitNativeIndexTarget(nativeElement.Object, nativeElement.Index, nativeOwner,
                    out var receiver, out var index);
                if (!_code.Expressions.IsNonNull(nativeElement.Object)) EmitNativeIndexCheck(receiver, index, write: false);
                _il.Emit(OpCodes.Ldloc, receiver);
                _il.Emit(OpCodes.Ldloc, index);
                _il.Emit(OpCodes.Callvirt, nativeOwner.IndexGetter);
                _il.Emit(OpCodes.Stloc, oldValue);
                EmitChangedValue(oldValue, newValue, delta);
                EmitNativeIndexStore(nativeOwner, receiver, index, newValue, nonNull: true);
            }
            else if (unary.Expression is GetElementExpression element)
            {
                var receiver = DeclareLocal(typeof(ScriptDatum));
                var nativeIndex = IsNativeIndex(element.Index);
                var numberIndex = !nativeIndex &&
                    FlowValueTypeFacts.IsNumberCompatible(_code.GetExpressionType(element.Index));
                var index = DeclareLocal(nativeIndex
                    ? typeof(int)
                    : numberIndex ? typeof(double) : typeof(ScriptDatum));
                EmitDatum(element.Object);
                _il.Emit(OpCodes.Stloc, receiver);
                if (nativeIndex) EmitInt32Value(element.Index);
                else if (numberIndex) EmitNumber(element.Index);
                else EmitDatum(element.Index);
                _il.Emit(OpCodes.Stloc, index);
                _il.Emit(OpCodes.Ldloc, receiver);
                _il.Emit(OpCodes.Ldloc, index);
                EmitIndexContext(nativeIndex || numberIndex);
                _il.Emit(OpCodes.Call, ElementGetter(nativeIndex, numberIndex));
                _il.Emit(OpCodes.Stloc, oldValue);
                EmitChangedValue(oldValue, newValue, delta);
                _il.Emit(OpCodes.Ldloc, receiver);
                _il.Emit(OpCodes.Ldloc, index);
                EmitIndexContext(nativeIndex || numberIndex);
                _il.Emit(OpCodes.Ldloc, newValue);
                _il.Emit(OpCodes.Call, ElementSetter(nativeIndex, numberIndex));
                _il.Emit(OpCodes.Stloc, newValue);
            }
            else
            {
                throw new NotSupportedException("Typed mutation target.");
            }

            _il.Emit(OpCodes.Ldloc, postfix ? oldValue : newValue);
            return StackValueKind.Datum;
        }

        private void EmitChangedValue(LocalBuilder oldValue, LocalBuilder newValue, double delta)
        {
            _il.Emit(OpCodes.Ldloc, oldValue);
            _il.Emit(OpCodes.Ldc_R8, delta);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ChangeByOne);
            _il.Emit(OpCodes.Stloc, newValue);
        }

        private void EmitDatum(Expression expression)
        {
            if (_code.GetExpressionType(expression) is not (FlowValueType.Int64 or FlowValueType.UInt64) &&
                !_savedOperands.ContainsKey(expression) && TryGetNumericConstant(expression, out var constant))
            {
                if (_code.GetExpressionType(expression) == FlowValueType.Int32 && constant >= int.MinValue && constant <= int.MaxValue &&
                    Math.Truncate(constant) == constant &&
                    (constant != 0d ||
                        BitConverter.DoubleToInt64Bits(constant) >= 0))
                {
                    EmitInt32((int)constant);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromInt32);
                }
                else if (constant >= -9_007_199_254_740_991d &&
                    constant <= 9_007_199_254_740_991d &&
                    Math.Truncate(constant) == constant &&
                    (constant != 0d || BitConverter.DoubleToInt64Bits(constant) >= 0))
                {
                    _il.Emit(OpCodes.Ldc_I8, (long)constant);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromNumberInt64);
                }
                else
                {
                    _il.Emit(OpCodes.Ldc_R8, constant);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromNumber);
                }
                return;
            }
            var kind = EmitExpression(expression, StackValueKind.Datum);
            if (kind == StackValueKind.String && _code.Expressions.IsNonNull(expression))
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromNonNullString);
            else ConvertToDatum(kind);
        }

        private void EmitPackedArrayReference(Expression expression, FlowValueType type) =>
            EmitPackedBoundary(expression, type, GetPackedLocalStackKind(type));

        private void EmitObjectReference(Expression expression)
        {
            var kind = EmitExpression(expression);
            if (kind == StackValueKind.Object) return;
            ConvertToDatum(kind);
            _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumToObject);
        }

        private void EmitKnownNullEffects(Expression expression)
        {
            if (expression is not LiteralExpression { Token: NullToken })
                EmitExpressionDiscarded(expression);
        }

        private void ConvertToDatum(StackValueKind kind) => ConvertToDatum(_il, kind);

        private static void ConvertToDatum(ILGenerator il, StackValueKind kind)
        {
            switch (kind)
            {
                case StackValueKind.Datum:
                    return;
                case StackValueKind.Int32:
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromInt32);
                    return;
                case StackValueKind.UInt32:
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromUInt32);
                    return;
                case StackValueKind.Int64:
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromInt64);
                    return;
                case StackValueKind.UInt64:
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromUInt64);
                    return;
                case StackValueKind.NumberInt64:
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromNumberInt64);
                    return;
                case StackValueKind.Number:
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromNumber);
                    return;
                case StackValueKind.Boolean:
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromBoolean);
                    return;
                case StackValueKind.String:
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromString);
                    return;
                case StackValueKind.Object:
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromObject);
                    return;
                case StackValueKind.NativeObject:
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromNative);
                    return;
                case >= StackValueKind.Int32Array and <= StackValueKind.UInt64Array:
                    il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromPackedArray);
                    return;
                case >= StackValueKind.Int32Buffer and <= StackValueKind.UInt64Buffer:
                    il.Emit(OpCodes.Call, GetPackedFromStorageMethod(TypedRuntimeMetadata.PackedArray(kind).Type));
                    return;
            }
        }

        // Range facts establish correctness; the existing representation also
        // matters. Do not convert floating operands to long just to perform an
        // operation that their native Number representation already supports.
        private bool CanEmitIntegerNumber(Expression expression)
        {
            if (!_code.IsIntegerNumber(expression)) return false;
            if (_savedOperands.TryGetValue(expression, out var saved))
                return saved.Kind is StackValueKind.Int32 or StackValueKind.UInt32 or StackValueKind.NumberInt64;
            if (expression is GroupExpression group) return CanEmitIntegerNumber(group.Expression);
            if (expression is NameExpression name)
            {
                var binding = _code.GetName(name);
                if (binding.IsLocal && GetLocalStackKind(binding.Local) == StackValueKind.Number)
                    return _code.GetExpressionType(name) == FlowValueType.Int32 &&
                        _integerReadLocals?[binding.Local.Value] != null;
            }
            if (_code.GetExpressionType(expression) != FlowValueType.Number) return true;
            if (!_code.IsExactIntegerNumber(expression)) return false;
            return expression switch
            {
                BinaryExpression binary => CanEmitIntegerNumber(binary.Left) && CanEmitIntegerNumber(binary.Right),
                UnaryExpression unary => CanEmitIntegerNumber(unary.Expression),
                _ => true
            };
        }

        private void EmitIntegerNumber(Expression expression)
        {
            if (TryGetNumericConstant(expression, out var value))
            {
                _il.Emit(OpCodes.Ldc_I8, (long)value);
                return;
            }
            ConvertStackToIntegerNumber(EmitExpression(expression));
        }

        private void ConvertStackToIntegerNumber(StackValueKind kind)
        {
            if (kind == StackValueKind.NumberInt64) return;
            if (kind == StackValueKind.UInt32) _il.Emit(OpCodes.Conv_U8);
            else
            {
                if (kind != StackValueKind.Int32) ConvertStackToNumber(kind);
                _il.Emit(OpCodes.Conv_I8);
            }
        }

        private void EmitNumber(Expression expression)
        {
            if (TryEmitSavedOperand(expression, out var savedKind))
            {
                ConvertStackToNumber(savedKind);
                return;
            }
            if (TryEmitCachedNumber(expression)) return;
            if (TryGetNumericConstant(expression, out var constant))
            {
                _il.Emit(OpCodes.Ldc_R8, constant);
                return;
            }
            if (expression is NameExpression name)
            {
                var binding = _code.GetName(name);
                if (binding.IsLocal && _code.GetLocalType(binding.Local) == FlowValueType.Number)
                {
                    // A narrowed read may use int32 in an integer context; a
                    // Number consumer can load the original storage directly.
                    ConvertStackToNumber(EmitLocalValue(binding.Local));
                    return;
                }
            }
            if (TryEmitAddAsNumber(expression)) return;
            var kind = EmitExpression(expression, StackValueKind.Number);
            ConvertStackToNumber(kind);
        }

        /// <summary>
        /// Folds a compile-time numeric operand so a number context loads the
        /// double directly. Without this an integer-typed constant is pushed as
        /// an <c>int</c> and widened again at run time on every evaluation.
        /// </summary>
        private bool TryGetNumericConstant(Expression expression, out double value)
        {
            while (expression is GroupExpression group &&
                group.Expressions.Count == 1)
            {
                expression = group.Expression;
            }
            switch (expression)
            {
                case LiteralExpression literal when literal.Token is NumberToken number &&
                    number.Suffix is not (NumericLiteralSuffix.Int64 or NumericLiteralSuffix.UInt64):
                    value = number.NumberValue;
                    return true;
                case NameExpression name:
                    var binding = _code.GetName(name);
                    if (binding.HasConstant &&
                        binding.Constant.IsNumberStorage)
                    {
                        value = binding.Constant.Number;
                        return true;
                    }
                    break;
                case UnaryExpression unary when unary.Operator == Operator.Negate &&
                    TryGetNumericConstant(unary.Expression, out var inner) &&
                    inner != 0:
                    value = -inner;
                    return true;
            }
            value = 0;
            return false;
        }

        /// <summary>
        /// Emits <c>a + b</c> straight to a native number when one side is
        /// statically numeric and the result is consumed as a number. The
        /// runtime helper still concatenates for a string operand, so this only
        /// collapses the dynamic addition and its coercion into one call.
        /// </summary>
        private bool TryEmitAddAsNumber(Expression expression)
        {
            if (expression is not BinaryExpression binary ||
                binary.Operator != Operator.Add ||
                FlowValueTypeFacts.IsNumeric(_code.GetExpressionType(binary)))
            {
                return false;
            }
            var leftIsNative = IsAlwaysNumericOperand(_code.GetExpressionType(binary.Left));
            var rightIsNative = IsAlwaysNumericOperand(_code.GetExpressionType(binary.Right));
            if (leftIsNative == rightIsNative || FlowValueTypeFacts.MayPromoteInteger(binary.Operator,
                _code.GetExpressionType(binary.Left), _code.GetExpressionType(binary.Right)))
            {
                return false;
            }
            if (leftIsNative)
            {
                EmitNumber(binary.Left);
                EmitDatum(binary.Right);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.AddToNumberLeft);
            }
            else
            {
                EmitDatum(binary.Left);
                EmitNumber(binary.Right);
                _il.Emit(OpCodes.Call, TypedRuntimeMetadata.AddToNumberRight);
            }
            return true;
        }

        private void ConvertStackToNumber(StackValueKind kind)
        {
            switch (kind)
            {
                case StackValueKind.Number:
                    return;
                case StackValueKind.Int32:
                    _il.Emit(OpCodes.Conv_R8);
                    return;
                case StackValueKind.UInt32:
                    _il.Emit(OpCodes.Conv_R_Un);
                    return;
                case StackValueKind.Int64:
                case StackValueKind.NumberInt64:
                    _il.Emit(OpCodes.Conv_R8);
                    return;
                case StackValueKind.UInt64:
                    _il.Emit(OpCodes.Conv_R_Un);
                    return;
                case StackValueKind.Boolean:
                    _il.Emit(OpCodes.Conv_R8);
                    return;
                case StackValueKind.Datum:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                    return;
                default:
                    ConvertToDatum(kind);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                    return;
            }
        }

        private void EmitInt32Value(Expression expression)
        {
            if (TryEmitSavedOperand(expression, out var savedKind))
            {
                ConvertStackToInt32(savedKind);
                return;
            }
            if (TryEmitCachedNumber(expression) || TryEmitAddAsNumber(expression))
            {
                ConvertStackToInt32(StackValueKind.Number);
                return;
            }
            var kind = EmitExpression(expression);
            ConvertStackToInt32(kind);
        }

        private bool TryEmitInt32AdditiveCoercion(Expression expression)
        {
            while (expression is GroupExpression group &&
                group.Expressions.Count == 1)
            {
                expression = group.Expression;
            }
            if (expression is not BinaryExpression binary ||
                (binary.Operator != Operator.Add &&
                    binary.Operator != Operator.Subtract) ||
                _code.GetExpressionType(binary.Left) is not (FlowValueType.Int32 or FlowValueType.UInt32) ||
                _code.GetExpressionType(binary.Right) is not (FlowValueType.Int32 or FlowValueType.UInt32))
            {
                return false;
            }

            // Int32 operands sum exactly in a double. When the consumer already
            // requires script ToInt32 semantics, native wrapping add/sub is the
            // same result without int -> double -> int conversions.
            EmitInt32Value(binary.Left);
            EmitInt32Value(binary.Right);
            _il.Emit(binary.Operator == Operator.Add ? OpCodes.Add : OpCodes.Sub);
            return true;
        }

        private void EmitInt64Value(Expression expression)
        {
            if (FlowValueTypeFacts.IsNumberCompatible(
                    _code.GetExpressionType(expression)) &&
                TryGetNumericConstant(expression, out var constant) &&
                TypeCheckOps.IsInt64(constant))
            {
                _il.Emit(OpCodes.Ldc_I8, (long)constant);
                return;
            }
            var kind = EmitExpression(expression);
            ConvertStackToInt64(kind);
        }

        private void EmitUInt64Value(Expression expression)
        {
            var kind = EmitExpression(expression);
            ConvertStackToUInt64(kind);
        }

        private void EmitUInt32Value(Expression expression)
        {
            var kind = EmitExpression(expression);
            ConvertStackToUInt32(kind);
        }

        private void ConvertStackToUInt32(StackValueKind kind)
        {
            if (kind == StackValueKind.NumberInt64)
            {
                _il.Emit(OpCodes.Conv_R8);
                kind = StackValueKind.Number;
            }
            switch (kind)
            {
                case StackValueKind.UInt32:
                case StackValueKind.Int32:
                case StackValueKind.Boolean:
                    return;
                case StackValueKind.Int64:
                case StackValueKind.Number:
                    _il.Emit(OpCodes.Conv_U4);
                    return;
                case StackValueKind.Datum:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                    _il.Emit(OpCodes.Conv_U4);
                    return;
                default:
                    ConvertToDatum(kind);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToArithmeticNumber);
                    _il.Emit(OpCodes.Conv_U4);
                    return;
            }
        }

        private void ConvertStackToInt64(StackValueKind kind)
        {
            switch (kind)
            {
                case StackValueKind.Int64:
                case StackValueKind.NumberInt64:
                    return;
                case StackValueKind.Int32:
                    _il.Emit(OpCodes.Conv_I8);
                    return;
                case StackValueKind.UInt32:
                    _il.Emit(OpCodes.Conv_U8);
                    return;
                case StackValueKind.Number:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckInt64Number);
                    return;
                case StackValueKind.UInt64:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromUInt64);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckInt64Value);
                    return;
                case StackValueKind.Datum:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckInt64Value);
                    return;
                default:
                    ConvertToDatum(kind);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckInt64Value);
                    return;
            }
        }

        private void ConvertStackToUInt64(StackValueKind kind)
        {
            if (kind == StackValueKind.NumberInt64)
            {
                _il.Emit(OpCodes.Conv_R8);
                kind = StackValueKind.Number;
            }
            switch (kind)
            {
                case StackValueKind.UInt64:
                    return;
                case StackValueKind.UInt32:
                    _il.Emit(OpCodes.Conv_U8);
                    return;
                case StackValueKind.Int32:
                    _il.Emit(OpCodes.Conv_R8);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckUInt64Number);
                    return;
                case StackValueKind.Number:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckUInt64Number);
                    return;
                case StackValueKind.Int64:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.DatumFromInt64);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckUInt64Value);
                    return;
                case StackValueKind.Datum:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckUInt64Value);
                    return;
                default:
                    ConvertToDatum(kind);
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.CheckUInt64Value);
                    return;
            }
        }

        private void ConvertStackToInt32(StackValueKind kind)
        {
            if (kind is StackValueKind.Int32 or StackValueKind.UInt32 or StackValueKind.Boolean) return;
            // Index conversion must never wrap a wide Number into a valid index.
            if (kind is not (StackValueKind.Int64 or StackValueKind.UInt64)) ConvertStackToNumber(kind);
            _il.Emit(OpCodes.Conv_I4);
        }

        private void EmitLocation(AstNode node)
        {
            if ((_directMode && !_function.IsNativeDeclared) ||
                node == null ||
                node.Range.StartLine <= 0 ||
                (!_session.Options.Optimization.StackTrace &&
                    _session.Options.Optimization.Level != OptimizeOptions.Debug))
            {
                return;
            }
            var location = ((long)_module.PathHash & 0xffffffffL) |
                ((long)node.Range.StartLine << 32);
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldc_I8, location);
            _il.Emit(OpCodes.Stfld, TypedRuntimeMetadata.ContextLocation);
        }

        private void EmitArithmeticNumber(Expression expression)
        {
            EmitNumber(expression);
        }

        // Only a control-flow consumer can discard the selected operand.
        private void EmitConditionBranch(Expression expression, Label target, bool whenTrue)
        {
            if (expression is UnaryExpression { Expression: IsExpression } unary && unary.Operator == Operator.LogicalNot)
            {
                expression = unary.Expression;
                whenTrue = !whenTrue;
            }
            if (expression is IsExpression test)
            {
                var failed = whenTrue ? _il.DefineLabel() : target;
                EmitTypeMatch(test, failed);
                if (whenTrue)
                {
                    _il.Emit(OpCodes.Br, target);
                    _il.MarkLabel(failed);
                }
                return;
            }
            if (expression is BinaryExpression binary &&
                (binary.Operator == Operator.LogicalAnd || binary.Operator == Operator.LogicalOr) &&
                !_savedOperands.ContainsKey(expression) && _code.Constants?.ContainsKey(expression) != true)
            {
                bool shortCircuit = binary.Operator == Operator.LogicalOr;
                var skip = shortCircuit == whenTrue ? target : _il.DefineLabel();
                EmitConditionBranch(binary.Left, skip, shortCircuit);
                EmitConditionBranch(binary.Right, target, whenTrue);
                if (shortCircuit != whenTrue) _il.MarkLabel(skip);
                return;
            }
            if (expression is BinaryExpression comparison && FlowValueTypeFacts.IsComparison(comparison.Operator) &&
                !_savedOperands.ContainsKey(expression) && _code.Constants?.ContainsKey(expression) != true)
            {
                if (!TryEmitGuardedExpression(expression, StackValueKind.Any, out var guarded))
                {
                    EmitComparisonBranch(comparison.Operator, EmitComparisonOperands(comparison), target, whenTrue);
                    return;
                }
                ConvertStackToBoolean(guarded);
            }
            else EmitCondition(expression);
            _il.Emit(whenTrue ? OpCodes.Brtrue : OpCodes.Brfalse, target);
        }

        private void EmitCondition(Expression expression)
        {
            if (TryEmitSavedOperand(expression, out var savedKind))
            {
                ConvertStackToBoolean(savedKind);
                return;
            }
            if (TryGetCachedBoolean(expression, out var value))
            {
                _il.Emit(OpCodes.Ldloc, value);
                return;
            }
            if (expression is FunctionCallExpression call && TryInlinePrimitive(call, asCondition: true)) return;
            if (expression is BinaryExpression binary &&
                TryEmitLogicalCondition(binary))
            {
                return;
            }
            var kind = EmitExpression(expression);
            ConvertStackToBoolean(kind);
        }

        private bool TryEmitLogicalCondition(BinaryExpression expression)
        {
            if (expression.Operator == Operator.LogicalAnd)
            {
                var falseLabel = _il.DefineLabel();
                var endLabel = _il.DefineLabel();
                EmitCondition(expression.Left);
                _il.Emit(OpCodes.Brfalse, falseLabel);
                EmitCondition(expression.Right);
                _il.Emit(OpCodes.Br, endLabel);
                _il.MarkLabel(falseLabel);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.MarkLabel(endLabel);
                return true;
            }
            if (expression.Operator == Operator.LogicalOr)
            {
                var trueLabel = _il.DefineLabel();
                var endLabel = _il.DefineLabel();
                EmitCondition(expression.Left);
                _il.Emit(OpCodes.Brtrue, trueLabel);
                EmitCondition(expression.Right);
                _il.Emit(OpCodes.Br, endLabel);
                _il.MarkLabel(trueLabel);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.MarkLabel(endLabel);
                return true;
            }
            return false;
        }

        private void ConvertStackToBoolean(StackValueKind kind)
        {
            switch (kind)
            {
                case StackValueKind.Boolean:
                    return;
                case StackValueKind.Int32:
                case StackValueKind.UInt32:
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Ceq);
                    EmitBooleanNot();
                    return;
                case StackValueKind.Int64:
                case StackValueKind.UInt64:
                case StackValueKind.NumberInt64:
                    _il.Emit(OpCodes.Ldc_I8, 0L);
                    _il.Emit(OpCodes.Ceq);
                    EmitBooleanNot();
                    return;
                case StackValueKind.Number:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToBooleanNumber);
                    return;
                case StackValueKind.String:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.IsNullOrEmpty);
                    EmitBooleanNot();
                    return;
                case StackValueKind.Object:
                case >= StackValueKind.Int32Array and <= StackValueKind.UInt64Array:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToBooleanObject);
                    return;
                case StackValueKind.NativeObject:
                case >= StackValueKind.Int32Buffer and <= StackValueKind.UInt64Buffer:
                    _il.Emit(OpCodes.Ldnull);
                    _il.Emit(OpCodes.Ceq);
                    EmitBooleanNot();
                    return;
                case StackValueKind.Datum:
                    _il.Emit(OpCodes.Call, TypedRuntimeMetadata.ToBooleanDatum);
                    return;
            }
        }

        private static bool IsPackedStackKind(StackValueKind kind) =>
            kind is >= StackValueKind.Int32Array and <= StackValueKind.UInt64Buffer;

        private StackValueKind GetPackedLocalStackKind(FlowValueType type)
        {
            var info = TypedRuntimeMetadata.PackedArray(type);
            return _directMode ? info.BufferKind : info.WrapperKind;
        }

        private Type GetPackedLocalClrType(FlowValueType type)
        {
            return _directMode ? TypedRuntimeMetadata.PackedArray(type).Items.FieldType : TypedRuntimeMetadata.PackedArray(type).Items.DeclaringType;
        }

        private DirectParameterType WithNativeObjectParameter(
            DirectParameterType parameter, ParameterDeclaration declaration)
        {
            return TypeReferenceFacts.TryGetNativeObject(
                _session.CompileSession.HostExports, declaration.DeclaredType, out var native)
                ? new DirectParameterType(FlowValueType.Object, nativeObject: native) : parameter;
        }

        private static Type GetNativeParameterType(DirectParameterType parameter)
        {
            if (parameter.NativeObject != null) return parameter.NativeObject.ClrType;
            var type = parameter.Type;
            if (FlowValueTypeFacts.IsPackedArray(type)) return TypedRuntimeMetadata.PackedArray(type).Items.FieldType;
            return GetStackClrType(GetScalarStackKind(type));
        }

        private static Type GetStackClrType(StackValueKind kind)
        {
            return kind switch
            {
                StackValueKind.Void => typeof(void),
                StackValueKind.Datum => typeof(ScriptDatum),
                StackValueKind.Int32 => typeof(int),
                StackValueKind.UInt32 => typeof(uint),
                StackValueKind.Int64 => typeof(long),
                StackValueKind.UInt64 => typeof(ulong),
                StackValueKind.Number => typeof(double),
                StackValueKind.NumberInt64 => typeof(long),
                StackValueKind.Boolean => typeof(bool),
                StackValueKind.String => typeof(string),
                StackValueKind.Object => typeof(ScriptObject),
                StackValueKind.NativeObject => typeof(object),
                >= StackValueKind.Int32Array and <= StackValueKind.UInt64Array => TypedRuntimeMetadata.PackedArray(kind).Items.DeclaringType,
                >= StackValueKind.Int32Buffer and <= StackValueKind.UInt64Buffer => TypedRuntimeMetadata.PackedArray(kind).Items.FieldType,
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }

        private static MethodInfo GetPackedToStorageMethod(
            FlowValueType type,
            Type inputType)
        {
            return TypedRuntimeMetadata.PackedArrayBoundary(
                type, inputType, TypedRuntimeMetadata.PackedBoundaryConversion.ToStorage);
        }

        private static MethodInfo GetPackedToWrapperMethod(
            FlowValueType type,
            Type inputType)
        {
            return TypedRuntimeMetadata.PackedArrayBoundary(
                type, inputType, TypedRuntimeMetadata.PackedBoundaryConversion.ToWrapper);
        }

        private static MethodInfo GetPackedFromStorageMethod(
            FlowValueType type)
        {
            return TypedRuntimeMetadata.PackedArrayBoundary(
                type, TypedRuntimeMetadata.PackedArray(type).Items.FieldType, TypedRuntimeMetadata.PackedBoundaryConversion.FromStorage);
        }

        private void EmitNull()
        {
            _il.Emit(OpCodes.Ldsfld, TypedRuntimeMetadata.DatumNull);
        }

        private void EmitBooleanNot()
        {
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Ceq);
        }

        private LocalBuilder DeclareLocal(Type type)
        {
            _localCount++;
            return _il.DeclareLocal(type);
        }

        private static bool TryGetStaticPropertyName(Expression expression, out string name)
        {
            if (expression is NameExpression property && !string.IsNullOrEmpty(property.Identifier?.Value))
            {
                name = property.Identifier.Value;
                return true;
            }
            if (expression is LiteralExpression { Token: StringToken text })
            {
                name = text.Value;
                return true;
            }
            name = null;
            return false;
        }

        private static bool TryGetFastObject3(
            MapExpression expression,
            out MapKeyValueExpression first,
            out MapKeyValueExpression second,
            out MapKeyValueExpression third)
        {
            first = null;
            second = null;
            third = null;
            if (expression.Entries.Count != 3 ||
                expression.Entries[0] is not MapKeyValueExpression firstEntry ||
                expression.Entries[1] is not MapKeyValueExpression secondEntry ||
                expression.Entries[2] is not MapKeyValueExpression thirdEntry ||
                firstEntry.Key == null || secondEntry.Key == null || thirdEntry.Key == null ||
                firstEntry.Value == null || secondEntry.Value == null || thirdEntry.Value == null)
            {
                return false;
            }

            var firstName = firstEntry.Key.Value;
            var secondName = secondEntry.Key.Value;
            var thirdName = thirdEntry.Key.Value;
            if (StringComparer.Ordinal.Equals(firstName, secondName) ||
                StringComparer.Ordinal.Equals(firstName, thirdName) ||
                StringComparer.Ordinal.Equals(secondName, thirdName))
            {
                return false;
            }
            first = firstEntry;
            second = secondEntry;
            third = thirdEntry;
            return true;
        }

        private static string GetMapEntryKey(Expression entry)
        {
            if (entry is MapKeyValueExpression keyValue) return keyValue.Key.Value;
            if (entry is NameExpression name) return name.Identifier?.Value;
            throw new NotSupportedException("Object literal entry key.");
        }

        private static Expression GetMapEntryValue(Expression entry)
        {
            return entry is MapKeyValueExpression keyValue ? keyValue.Value : entry;
        }

        private static MethodInfo GetDynamicBinary(Operator op)
        {
            if (op == Operator.Add) return TypedRuntimeMetadata.Add;
            if (op == Operator.Subtract) return TypedRuntimeMetadata.Subtract;
            if (op == Operator.Multiply) return TypedRuntimeMetadata.Multiply;
            if (op == Operator.Divide) return TypedRuntimeMetadata.Divide;
            if (op == Operator.Modulo) return TypedRuntimeMetadata.Modulo;
            if (op == Operator.BitwiseAnd) return TypedRuntimeMetadata.BitwiseAnd;
            if (op == Operator.BitwiseOr) return TypedRuntimeMetadata.BitwiseOr;
            if (op == Operator.BitwiseXor) return TypedRuntimeMetadata.BitwiseXor;
            if (op == Operator.LeftShift) return TypedRuntimeMetadata.LeftShift;
            if (op == Operator.SignedRightShift) return TypedRuntimeMetadata.RightShift;
            if (op == Operator.UnSignedRightShift) return TypedRuntimeMetadata.UnsignedRightShift;
            throw new NotSupportedException("Dynamic binary operator.");
        }

        private static MethodInfo GetComparison(Operator op)
        {
            if (op == Operator.Equal) return TypedRuntimeMetadata.EqualBoolean;
            if (op == Operator.NotEqual) return TypedRuntimeMetadata.NotEqualBoolean;
            if (op == Operator.LessThan) return TypedRuntimeMetadata.LessBoolean;
            if (op == Operator.LessThanOrEqual) return TypedRuntimeMetadata.LessEqualBoolean;
            if (op == Operator.GreaterThan) return TypedRuntimeMetadata.GreaterBoolean;
            if (op == Operator.GreaterThanOrEqual) return TypedRuntimeMetadata.GreaterEqualBoolean;
            throw new NotSupportedException("Comparison operator.");
        }

        private FunctionCallConvention SelectConvention(FunctionPlan function)
        {
            return (function.IsDirectCallCandidate ||
                    function.HasFixedModuleCall && _session.CompileSession.Capabilities.CanUseModuleDirectCall) &&
                !function.HasDefaultParameters && !function.HasRestParameter &&
                function.ParameterCount <= 7
                    ? GetFastConvention(function.ParameterCount)
                    : FunctionCallConvention.Span;
        }

        private static Type[] GetParameterTypes(FunctionCallConvention convention)
        {
            return convention == FunctionCallConvention.Span
                ? AbstractCILBuilder.ScriptParameters
                : s_fastParameters[GetFastArity(convention)];
        }

        private static FunctionCallConvention GetFastConvention(int arity)
        {
            return arity switch
            {
                0 => FunctionCallConvention.Fast0,
                1 => FunctionCallConvention.Fast1,
                2 => FunctionCallConvention.Fast2,
                3 => FunctionCallConvention.Fast3,
                4 => FunctionCallConvention.Fast4,
                5 => FunctionCallConvention.Fast5,
                6 => FunctionCallConvention.Fast6,
                7 => FunctionCallConvention.Fast7,
                _ => FunctionCallConvention.Span
            };
        }

        private static int GetFastArity(FunctionCallConvention convention)
        {
            return convention switch
            {
                FunctionCallConvention.Fast0 => 0,
                FunctionCallConvention.Fast1 => 1,
                FunctionCallConvention.Fast2 => 2,
                FunctionCallConvention.Fast3 => 3,
                FunctionCallConvention.Fast4 => 4,
                FunctionCallConvention.Fast5 => 5,
                FunctionCallConvention.Fast6 => 6,
                FunctionCallConvention.Fast7 => 7,
                _ => -1
            };
        }

        private string CreateDebuggerMetadata(
            FunctionPlan function,
            FunctionCallConvention convention)
        {
            if (_session.Options.Compiler.Mode != CompilationMode.Persistence ||
                _session.Options.Optimization.Level != OptimizeOptions.Debug)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            builder.Append("v=1;cc=");
            builder.Append(convention == FunctionCallConvention.Span ? "span" : "fast");
            builder.Append(";arity=");
            builder.Append(convention == FunctionCallConvention.Span
                ? function.ParameterCount
                : GetFastArity(convention));

            var parameterIndex = 0;
            for (var i = 0; i < function.LocalSlots.Length; i++)
            {
                var slot = function.LocalSlots[i];
                if (slot.Id.IsValid &&
                    _capturedLocalBySlot != null &&
                    _capturedLocalBySlot.ContainsKey(slot.Id.Value))
                {
                    if (slot.IsParameter) parameterIndex++;
                    continue;
                }

                if (slot.IsParameter)
                {
                    builder.Append(";p:");
                    AppendEscaped(builder, slot.Name);
                    builder.Append(':');
                    builder.Append((uint)i < (uint)_locals.Length ? _locals[i].LocalIndex : -1);
                    builder.Append(':');
                    builder.Append(parameterIndex++);
                    // Typed emission always copies parameters into their inferred CIL local.
                    builder.Append(":0");
                    continue;
                }

                if ((uint)i >= (uint)_locals.Length || _locals[i] == null)
                {
                    continue;
                }

                builder.Append(";l:");
                AppendEscaped(builder, slot.Name);
                builder.Append(':');
                builder.Append(_locals[i].LocalIndex);
            }

            for (var i = 0; i < function.UpvalueSlots.Length; i++)
            {
                builder.Append(";u:");
                AppendEscaped(builder, function.UpvalueSlots[i].Name);
                builder.Append(':');
                builder.Append(i);
            }

            for (var i = 0; i < function.CapturedLocalSlots.Length; i++)
            {
                builder.Append(";c:");
                AppendEscaped(builder, function.CapturedLocalSlots[i].Name);
                builder.Append(':');
                builder.Append(i);
                builder.Append(':');
                builder.Append(_capturedUpvalues?.LocalIndex ?? -1);
            }

            AppendModuleSymbols(builder, function);
            return builder.ToString();
        }

        private void AppendModuleSymbols(StringBuilder builder, FunctionPlan function)
        {
            if (!_module.ModuleScope.IsValid) return;
            var moduleScope = _session.CompileSession.Scopes[_module.ModuleScope];
            var symbols = _session.CompileSession.Symbols;
            for (var i = 0; i < moduleScope.SymbolCount; i++)
            {
                var symbol = symbols[new SymbolId(moduleScope.FirstSymbol.Value + i)];
                if (!CanShowModuleSymbolInDebugger(function, symbol)) continue;
                builder.Append(";m:");
                AppendEscaped(builder, symbol.Name);
            }
        }

        private static bool CanShowModuleSymbolInDebugger(FunctionPlan function, SymbolInfo symbol)
        {
            if (symbol.Kind is not (BackendSymbolKind.ModuleProperty or
                BackendSymbolKind.ImportAlias or
                BackendSymbolKind.Function or
                BackendSymbolKind.Enum))
            {
                return false;
            }

            for (var i = 0; i < function.LocalSlots.Length; i++)
            {
                if (string.Equals(function.LocalSlots[i].Name, symbol.Name, StringComparison.Ordinal)) return false;
            }
            for (var i = 0; i < function.UpvalueSlots.Length; i++)
            {
                if (string.Equals(function.UpvalueSlots[i].Name, symbol.Name, StringComparison.Ordinal)) return false;
            }
            for (var i = 0; i < function.CapturedLocalSlots.Length; i++)
            {
                if (string.Equals(function.CapturedLocalSlots[i].Name, symbol.Name, StringComparison.Ordinal)) return false;
            }
            return true;
        }

        private static void AppendEscaped(StringBuilder builder, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            for (var i = 0; i < value.Length; i++)
            {
                var ch = value[i];
                if (ch is '\\' or ';' or ':') builder.Append('\\');
                builder.Append(ch);
            }
        }

        private static void EmitInt32(int value, ILGenerator il)
        {
            il.Emit(OpCodes.Ldc_I4, value);
        }

        private void EmitInt32(int value)
        {
            EmitInt32(value, _il);
        }

        private readonly struct LoopTarget
        {
            public LoopTarget(Label label, int protectedDepth, int finallyDepth)
            {
                Label = label;
                ProtectedDepth = protectedDepth;
                FinallyDepth = finallyDepth;
            }

            public Label Label { get; }
            public int ProtectedDepth { get; }
            public int FinallyDepth { get; }
        }

        private sealed class ParameterCacheCollector
        {
            private readonly ModulePlan _module;
            private readonly TypedFunctionCode _code;
            private readonly PreparedDirectMethod[] _directMethods;
            public readonly int[] NumericUses;
            public readonly bool[] BooleanUses;

            public ParameterCacheCollector(ModulePlan module, TypedFunctionCode code, PreparedDirectMethod[] directMethods)
            {
                _module = module;
                _code = code;
                _directMethods = directMethods;
                NumericUses = new int[code.LocalTypes.Length];
                BooleanUses = new bool[code.LocalTypes.Length];
            }

            public void Visit(AstNode node)
            {
                if (node == null || node is FunctionDeclaration || node is LambdaExpression) return;
                if (node is BinaryExpression binary)
                {
                    if (FlowValueTypeFacts.IsCoercingArithmetic(binary.Operator) &&
                        _code.GetExpressionType(binary) == FlowValueType.Number)
                    {
                        MarkNumeric(binary.Left);
                        MarkNumeric(binary.Right);
                    }
                    else if (FlowValueTypeFacts.IsComparison(binary.Operator))
                    {
                        var left = _code.GetExpressionType(binary.Left);
                        var right = _code.GetExpressionType(binary.Right);
                        if (CanUseComparisonCache(left, right)) MarkNumeric(binary.Left);
                        if (CanUseComparisonCache(right, left)) MarkNumeric(binary.Right);
                    }
                    else if (binary.Operator == Operator.LogicalAnd ||
                        binary.Operator == Operator.LogicalOr)
                    {
                        MarkBoolean(binary.Left);
                    }
                }
                else if (node is UnaryExpression unary)
                {
                    if (unary.Operator == Operator.Negate && _code.GetExpressionType(unary) == FlowValueType.Number)
                    {
                        MarkNumeric(unary.Expression);
                    }
                    else if (unary.Operator == Operator.LogicalNot)
                    {
                        MarkBoolean(unary.Expression);
                    }
                }
                else if (node is SetElementExpression setElement &&
                    UsesNumericArrayCoercion(_code.GetExpressionType(setElement.Object)) &&
                    _code.GetExpressionType(setElement.Value) == FlowValueType.Dynamic)
                {
                    // Packed arrays coerce their value to native storage. Count
                    // that coercion as a numeric use so a local also used by a
                    // comparison gets one reusable number/valid shadow instead
                    // of repeating TryToNumber and ToArithmeticNumber.
                    MarkNumeric(setElement.Value);
                }
                else if (node is FunctionCallExpression call &&
                    call.Target is NameExpression target)
                {
                    var function = _code.GetName(target).DirectFunction;
                    if (_module.GetFunctionIndex(function) is var index && index >= 0)
                    {
                        var parameters = _directMethods[index].Entry?.ParameterTypes;
                        if (parameters != null)
                        {
                            var count = Math.Min(call.Arguments.Count, parameters.Length);
                            for (var i = 0; i < count; i++)
                            {
                                if (parameters[i].Type == FlowValueType.Number ||
                                    parameters[i].Coercion ==
                                        NativeCoercionKind.ArithmeticNumber)
                                {
                                    MarkNumeric(call.Arguments[i]);
                                }
                            }
                        }
                    }
                }
                else if (node is IfStatement @if)
                {
                    MarkBoolean(@if.Condition);
                }
                else if (node is WhileStatement @while)
                {
                    MarkBoolean(@while.Condition);
                }
                else if (node is ForStatement @for)
                {
                    MarkBoolean(@for.Condition);
                }
                var visitor = new ChildVisitor(this);
                AstTraversal.VisitChildren(node, ref visitor);
            }

            private void MarkNumeric(Expression expression)
            {
                if (expression is not NameExpression name) return;
                var binding = _code.GetName(name);
                if (!binding.IsLocal ||
                    (uint)binding.Local.Value >= (uint)NumericUses.Length)
                {
                    return;
                }
                NumericUses[binding.Local.Value]++;
            }

            private void MarkBoolean(Expression expression)
            {
                // Visit already marks every logical left operand and each ! operand.
                // Follow only the final value here, so long chains are linear.
                while (expression is BinaryExpression binary &&
                    (binary.Operator == Operator.LogicalAnd || binary.Operator == Operator.LogicalOr))
                    expression = binary.Right;
                if (expression is not NameExpression name) return;
                var binding = _code.GetName(name);
                if (binding.IsLocal && _code.Function.LocalSlots[binding.Local.Value].IsParameter)
                    BooleanUses[binding.Local.Value] = true;
            }

            private readonly struct ChildVisitor : IAstChildVisitor
            {
                private readonly ParameterCacheCollector _owner;

                public ChildVisitor(ParameterCacheCollector owner)
                {
                    _owner = owner;
                }

                public void Visit(AstNode node)
                {
                    _owner.Visit(node);
                }
            }
        }

        private struct PreparedMethod
        {
            public PreparedMethod(MethodInfo method, ILGenerator il, FunctionCallConvention convention, TypedFunctionCode code)
            {
                Method = method;
                IL = il;
                Convention = convention;
                Code = code;
                Emitted = false;
            }

            public MethodInfo Method;
            public ILGenerator IL;
            public FunctionCallConvention Convention;
            public TypedFunctionCode Code;
            public bool Emitted;
            public bool IsDefined => Method != null;
        }

        private struct PreparedDirectMethod(NativeEntry entry, ILGenerator il, TypedFunctionCode code,
            HostNativeObjectDescriptor nativeReturn)
        {
            public readonly NativeEntry Entry = entry;
            public readonly ILGenerator IL = il;
            public readonly TypedFunctionCode Code = code;
            public readonly HostNativeObjectDescriptor NativeReturn = nativeReturn;
            public bool Emitted;
            public readonly bool IsDefined => Entry != null;
        }

        private static class TypedSubsetValidator
        {
            public static bool CanEmit(
                TypedFunctionCode code,
                bool directMode)
            {
                if (code == null) return false;
                var function = code.Function;
                if (function?.Declaration?.Body is not Statement body)
                {
                    return false;
                }
                if (directMode &&
                    (function.UpvalueSlots.Length != 0 ||
                        function.CapturedLocalSlots.Length != 0 ||
                        function.NestedFunctions.Length != 0))
                {
                    return false;
                }

                for (var i = 0; i < function.Declaration.Parameters.Count; i++)
                {
                    if (!CanEmitExpression(
                        code,
                        function.Declaration.Parameters[i].Initializer)) return false;
                }
                return CanEmitStatement(
                    code,
                    body,
                    loopDepth: 0);
            }

            private static bool CanEmitStatement(
                TypedFunctionCode code,
                Statement statement,
                int loopDepth)
            {
                switch (statement)
                {
                    case null:
                        return true;
                    case BlockStatement block:
                        for (var i = 0; i < block.Functions.Count; i++)
                        {
                            if (!CanEmitStatement(code, block.Functions[i], loopDepth)) return false;
                        }
                        for (var i = 0; i < block.Statements.Count; i++)
                        {
                            if (!CanEmitStatement(code, block.Statements[i], loopDepth)) return false;
                        }
                        return true;
                    case FunctionDeclaration functionDeclaration:
                        return functionDeclaration.Flags == FunctionFlags.Declare || functionDeclaration.Body != null;
                    case VariableDeclaration variable:
                        if (variable.IsDeclare) return true;
                        if (!CanEmitExpression(code, variable.Initializer)) return false;
                        if (variable.Pattern is ObjectDestructuringPattern objectPattern)
                        {
                            return objectPattern.Properties.Count != 0;
                        }
                        if (variable.Pattern is ArrayDestructuringPattern arrayPattern)
                        {
                            for (var i = 0; i < arrayPattern.Elements.Count; i++)
                            {
                                if (arrayPattern.Elements[i] != null &&
                                    arrayPattern.Elements[i] is not NameExpression &&
                                    arrayPattern.Elements[i] is not SpreadExpression { Expression: NameExpression })
                                {
                                    return false;
                                }
                            }
                            return true;
                        }
                        return variable.Pattern == null && code.GetDeclarationSlot(variable).IsValid;
                    case ExpressionStatement expression:
                        return CanEmitExpression(code, expression.Expression);
                    case ReturnStatement @return:
                        return CanEmitExpression(code, @return.Expression);
                    case SyncStatement sync:
                        return CanEmitExpression(code, sync.Target) &&
                            CanEmitExpression(code, sync.Timeout) &&
                            CanEmitStatement(code, sync.Body, loopDepth) &&
                            CanEmitStatement(code, sync.Failed, loopDepth);
                    case SwitchStatement selection:
                        if (!CanEmitExpression(code, selection.Selector)) return false;
                        foreach (var arm in selection.Arms)
                            if (!CanEmitStatement(code, arm.Body, loopDepth + 1)) return false;
                        return true;
                    case IfStatement @if:
                        return CanEmitExpression(code, @if.Condition) &&
                            CanEmitStatement(code, @if.Body, loopDepth) &&
                            CanEmitStatement(code, @if.Else, loopDepth);
                    case WhileStatement @while:
                        return CanEmitExpression(code, @while.Condition) &&
                            CanEmitStatement(code, @while.Body, loopDepth + 1);
                    case ForStatement @for:
                        var initializerSupported = @for.Initializer == null ||
                            (@for.Initializer is Statement statementInitializer && CanEmitStatement(code, statementInitializer, loopDepth)) ||
                            (@for.Initializer is Expression expressionInitializer && CanEmitExpression(code, expressionInitializer));
                        return initializerSupported &&
                            CanEmitExpression(code, @for.Condition) &&
                            CanEmitExpression(code, @for.Incrementor) &&
                            CanEmitStatement(code, @for.Body, loopDepth + 1);
                    case ForInStatement forIn:
                        return CanEmitStatement(code, forIn.Initializer, loopDepth) &&
                            forIn.Iterator?.Left != null &&
                            CanEmitAssignmentTarget(code, forIn.Iterator.Left) &&
                            CanEmitExpression(code, forIn.Iterator.Right) &&
                            CanEmitStatement(code, forIn.Body, loopDepth + 1);
                    case TryStatement @try:
                        return CanEmitStatement(code, @try.Body, loopDepth) &&
                            CanEmitStatement(code, @try.CatchBody, loopDepth) &&
                            CanEmitStatement(code, @try.FinallyBody, loopDepth);
                    case ThrowStatement @throw:
                        return CanEmitExpression(code, @throw.Expression);
                    case DeleteStatement delete:
                        if (delete.Expression is GetPropertyExpression deleteProperty)
                        {
                            return TryGetStaticPropertyName(deleteProperty.Property, out _) &&
                                CanEmitExpression(code, deleteProperty.Object);
                        }
                        return delete.Expression is GetElementExpression deleteElement &&
                            CanEmitExpression(code, deleteElement.Object) &&
                            CanEmitExpression(code, deleteElement.Index);
                    case BreakStatement:
                    case ContinueStatement:
                        return loopDepth > 0;
                    case DebuggerStatement:
                        return true;
                    default:
                        return false;
                }
            }

            private static bool CanEmitExpression(
                TypedFunctionCode code,
                Expression expression)
            {
                switch (expression)
                {
                    case null:
                        return true;
                    case IsExpression test:
                        return CanEmitExpression(code, test.Value);
                    case CheckExpression check:
                        return CanEmitExpression(
                            code,
                            check.Value);
                    case TypedDocumentExpression tdoc:
                        return CanEmitExpression(code, tdoc.Value);
                    case LiteralExpression literal:
                        return literal.Token is NullToken or BooleanToken or NumberToken or StringToken or RegexToken;
                    case NameExpression name:
                        var binding = code.GetName(name);
                        return binding.IsLocal ||
                            (binding.HasConstant && (binding.Constant.Kind == ValueKind.Null ||
                                binding.Constant.Kind == ValueKind.Boolean ||
                                binding.Constant.IsNumberStorage ||
                                binding.Constant.Kind == ValueKind.String)) ||
                            !string.IsNullOrEmpty(binding.Name);
                    case ConditionalExpression conditional:
                        return CanEmitExpression(code, conditional.Condition) &&
                            CanEmitExpression(code, conditional.WhenTrue) && CanEmitExpression(code, conditional.WhenFalse);
                    case BinaryExpression binary:
                        return GetDynamicBinaryOrComparisonSupported(binary.Operator) &&
                            CanEmitExpression(code, binary.Left) &&
                            CanEmitExpression(code, binary.Right);
                    case AssignmentExpression assignment:
                        if (assignment.Left is DestructuringPattern) return CanEmitExpression(code, assignment.Right);
                        return assignment.Left is NameExpression target &&
                            (code.GetName(target).IsLocal ||
                                !string.IsNullOrEmpty(code.GetName(target).Name)) &&
                            CanEmitExpression(code, assignment.Right);
                    case CompoundExpression compound:
                        return CanEmitAssignmentTarget(code, compound.Left) &&
                            GetDynamicBinaryOrComparisonSupported(compound.Operator.SimplerOperator) &&
                            CanEmitExpression(code, compound.Right);
                    case UnaryExpression unary:
                        if (unary.Operator == Operator.PreIncrement || unary.Operator == Operator.PostIncrement ||
                            unary.Operator == Operator.PreDecrement || unary.Operator == Operator.PostDecrement)
                        {
                            return CanEmitAssignmentTarget(code, unary.Expression);
                        }
                        return (unary.Operator == Operator.Negate || unary.Operator == Operator.LogicalNot ||
                            unary.Operator == Operator.BitwiseNot || unary.Operator == Operator.TypeOf) &&
                            CanEmitExpression(code, unary.Expression);
                    case FunctionCallExpression call:
                        if (!CanEmitExpression(code, call.Target)) return false;
                        for (var i = 0; i < call.Arguments.Count; i++)
                        {
                            var argument = call.Arguments[i] is SpreadExpression callSpread
                                ? callSpread.Expression
                                : call.Arguments[i];
                            if (!CanEmitExpression(code, argument)) return false;
                        }
                        return true;
                    case NewExpression @new:
                        if (FlowValueTypeFacts.IsPackedArray(code.GetExpressionType(@new)) &&
                            !@new.Expression.HasSpread &&
                            @new.Expression.Arguments.Count <= 1)
                        {
                            return @new.Expression.Arguments.Count == 0 ||
                                CanEmitExpression(
                                    code,
                                    @new.Expression.Arguments[0]);
                        }

                        return CanEmitExpression(code, @new.Expression);
                    case LambdaExpression lambda:
                        return lambda.Function?.Body != null;
                    case GetPropertyExpression property:
                        if (code.Function.TryGetConstantProperty(property, out _))
                        {
                            return true;
                        }
                        return TryGetStaticPropertyName(property.Property, out _) &&
                            CanEmitExpression(code, property.Object);
                    case SetPropertyExpression property:
                        return TryGetStaticPropertyName(property.Property, out _) &&
                            CanEmitExpression(code, property.Object) &&
                            CanEmitExpression(code, property.Value);
                    case GetElementExpression element:
                        return CanEmitExpression(code, element.Object) &&
                            CanEmitExpression(code, element.Index);
                    case SetElementExpression element:
                        return CanEmitExpression(code, element.Object) &&
                            CanEmitExpression(code, element.Index) &&
                            CanEmitExpression(code, element.Value);
                    case ArrayLiteralExpression array:
                        for (var i = 0; i < array.Elements.Count; i++)
                        {
                            var item = array.Elements[i] is SpreadExpression spread ? spread.Expression : array.Elements[i];
                            if (!CanEmitExpression(code, item)) return false;
                        }
                        return true;
                    case MapExpression map:
                        for (var i = 0; i < map.Entries.Count; i++)
                        {
                            var entry = map.Entries[i];
                            if (entry is SpreadExpression spread)
                            {
                                if (!CanEmitExpression(code, spread.Expression)) return false;
                            }
                            else if ((entry is not MapKeyValueExpression { Key: not null } && entry is not NameExpression) ||
                                !CanEmitExpression(code, GetMapEntryValue(entry)))
                            {
                                return false;
                            }
                        }
                        return true;
                    case IncludedExpression included:
                        return CanEmitExpression(code, included.Left) &&
                            CanEmitExpression(code, included.Right);
                    case InExpression @in:
                        return CanEmitExpression(code, @in.Left) &&
                            CanEmitExpression(code, @in.Right);
                    case TemplateStringExpression template:
                        for (var i = 0; i < template.Parts.Count; i++)
                        {
                            if (!template.Parts[i].IsLiteral &&
                                !CanEmitExpression(code, template.Parts[i].Expression))
                            {
                                return false;
                            }
                        }
                        return true;
                    case GroupExpression group:
                        for (var i = 0; i < group.Expressions.Count; i++)
                        {
                            if (!CanEmitExpression(code, group.Expressions[i])) return false;
                        }
                        return true;
                    default:
                        return false;
                }
            }

            private static bool CanEmitAssignmentTarget(
                TypedFunctionCode code,
                Expression target)
            {
                if (target is NameExpression name)
                {
                    var binding = code.GetName(name);
                    return binding.IsLocal ||
                        !string.IsNullOrEmpty(binding.Name);
                }
                if (target is GetPropertyExpression property)
                {
                    return TryGetStaticPropertyName(property.Property, out _) &&
                        CanEmitExpression(code, property.Object);
                }
                if (target is GetElementExpression element)
                {
                    return CanEmitExpression(code, element.Object) &&
                        CanEmitExpression(code, element.Index);
                }
                return false;
            }

            private static bool GetDynamicBinaryOrComparisonSupported(Operator op)
            {
                return FlowValueTypeFacts.IsArithmetic(op) || FlowValueTypeFacts.IsComparison(op) ||
                    FlowValueTypeFacts.IsBitwise(op) || op == Operator.LogicalAnd || op == Operator.LogicalOr || op == Operator.Coalesce;
            }
        }

    }
}
