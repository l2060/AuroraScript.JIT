using AuroraScript.Compiler.Backend.Emission;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Interop;
using AuroraScript.Runtime.Types;
using AuroraScript.Runtime.Pool;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Core;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

namespace AuroraScript.Compiler.Backend.Code
{
    internal static class TypedRuntimeMetadata
    {
        public static readonly MethodInfo DatumFromNumber = Method(typeof(ScriptDatum), nameof(ScriptDatum.FromNumber), typeof(double));
        public static readonly MethodInfo DatumFromInt32 = Method(typeof(ScriptDatum), nameof(ScriptDatum.FromInt32), typeof(int));
        public static readonly MethodInfo DatumFromUInt32 = Method(typeof(ScriptDatum), nameof(ScriptDatum.FromNumber), typeof(uint));
        public static readonly MethodInfo DatumFromNumberInt64 = Method(typeof(ScriptDatum), nameof(ScriptDatum.FromNumber), typeof(long));
        public static readonly MethodInfo DatumFromInt64 = Method(typeof(ScriptDatum), nameof(ScriptDatum.FromInt64), typeof(long));
        public static readonly MethodInfo DatumFromUInt64 = Method(typeof(ScriptDatum), nameof(ScriptDatum.FromUInt64), typeof(ulong));
        public static readonly MethodInfo DatumFromBoolean = Method(typeof(ScriptDatum), nameof(ScriptDatum.FromBoolean), typeof(bool));
        public static readonly MethodInfo DatumFromNonNullString = Method(typeof(ScriptDatum), nameof(ScriptDatum.FromString), typeof(string));
        public static readonly MethodInfo DatumFromString = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.FromNullableString), typeof(string));
        public static readonly MethodInfo DatumFromPackedArray = Method(typeof(ScriptDatum), nameof(ScriptDatum.FromPackedArray), typeof(ScriptPackedArray));
        public static readonly MethodInfo DatumFromObject = Method(typeof(ScriptDatum), nameof(ScriptDatum.FromObject), typeof(ScriptObject));
        public static readonly MethodInfo DatumFromNative = Method(typeof(ScriptDatum), nameof(ScriptDatum.FromNativeReference), typeof(object));
        public static readonly MethodInfo DatumToObject = Method(typeof(ScriptDatum), nameof(ScriptDatum.ToObject), typeof(ScriptDatum));
        public static readonly MethodInfo DatumToString = Method(typeof(ScriptDatum), nameof(ScriptDatum.ToString), typeof(ScriptDatum));
        public static readonly FieldInfo DatumNull = typeof(ScriptDatum).GetField(nameof(ScriptDatum.Null));
        public static readonly MethodInfo CheckNull = TypeCheck(nameof(TypeCheckOps.CheckNull));
        public static readonly MethodInfo CheckBoolean = TypeCheck(nameof(TypeCheckOps.CheckBoolean));
        public static readonly MethodInfo CheckNumber = TypeCheck(nameof(TypeCheckOps.CheckNumber));
        public static readonly MethodInfo CheckInt32 = TypeCheck(nameof(TypeCheckOps.CheckInt32));
        public static readonly MethodInfo CheckInt32Number = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckInt32Number), typeof(double));
        public static readonly MethodInfo CheckInt32Value = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckInt32Value), typeof(ScriptDatum));
        public static readonly MethodInfo CheckUInt32 = TypeCheck(nameof(TypeCheckOps.CheckUInt32));
        public static readonly MethodInfo CheckUInt32Number = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckUInt32Number), typeof(double));
        public static readonly MethodInfo CheckUInt32Value = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckUInt32Value), typeof(ScriptDatum));
        public static readonly MethodInfo CheckInt64 = TypeCheck(nameof(TypeCheckOps.CheckInt64));
        public static readonly MethodInfo CheckInt64Number = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckInt64Number), typeof(double));
        public static readonly MethodInfo CheckInt64Value = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckInt64Value), typeof(ScriptDatum));
        public static readonly MethodInfo CheckUInt64 = TypeCheck(nameof(TypeCheckOps.CheckUInt64));
        public static readonly MethodInfo CheckUInt64Number = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckUInt64Number), typeof(double));
        public static readonly MethodInfo CheckUInt64Value = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckUInt64Value), typeof(ScriptDatum));
        public static readonly MethodInfo CheckString = TypeCheck(nameof(TypeCheckOps.CheckString));
        public static readonly MethodInfo CheckObject = TypeCheck(nameof(TypeCheckOps.CheckObject));
        public static readonly MethodInfo CheckArrayValue = TypeCheck(nameof(TypeCheckOps.CheckArrayValue));
        public static readonly MethodInfo CheckArray = TypeCheck(nameof(TypeCheckOps.CheckArray));
        public static readonly MethodInfo CheckInt32Array = TypeCheck(nameof(TypeCheckOps.CheckInt32Array));
        public static readonly MethodInfo CheckInt8Array = TypeCheck(nameof(TypeCheckOps.CheckInt8Array));
        public static readonly MethodInfo CheckFloat32Array = TypeCheck(nameof(TypeCheckOps.CheckFloat32Array));
        public static readonly MethodInfo CheckFloat64Array = TypeCheck(nameof(TypeCheckOps.CheckFloat64Array));
        public static readonly MethodInfo CheckBooleanArray = TypeCheck(nameof(TypeCheckOps.CheckBooleanArray));
        public static readonly MethodInfo CheckUInt8Array = TypeCheck(nameof(TypeCheckOps.CheckUInt8Array));
        public static readonly MethodInfo CheckInt16Array = TypeCheck(nameof(TypeCheckOps.CheckInt16Array));
        public static readonly MethodInfo CheckUInt16Array = TypeCheck(nameof(TypeCheckOps.CheckUInt16Array));
        public static readonly MethodInfo CheckUInt32Array = TypeCheck(nameof(TypeCheckOps.CheckUInt32Array));
        public static readonly MethodInfo CheckInt64Array = TypeCheck(nameof(TypeCheckOps.CheckInt64Array));
        public static readonly MethodInfo CheckUInt64Array = TypeCheck(nameof(TypeCheckOps.CheckUInt64Array));
        public static readonly MethodInfo DatumNumber = typeof(ScriptDatum).GetProperty(nameof(ScriptDatum.Number)).GetMethod;
        public static readonly MethodInfo DatumReference = typeof(ScriptDatum).GetProperty(nameof(ScriptDatum.Reference),
            BindingFlags.Instance | BindingFlags.NonPublic).GetMethod;
        public static readonly MethodInfo DatumKind = typeof(ScriptDatum).GetProperty(nameof(ScriptDatum.Kind)).GetMethod;
        public static readonly MethodInfo DatumInt64 = typeof(ScriptDatum).GetProperty(nameof(ScriptDatum.Int64)).GetMethod;
        public static readonly MethodInfo DatumUInt64 = typeof(ScriptDatum).GetProperty(nameof(ScriptDatum.UInt64)).GetMethod;
        public static readonly MethodInfo DatumBoolean = typeof(ScriptDatum).GetProperty(nameof(ScriptDatum.Boolean)).GetMethod;
        public static readonly FieldInfo ContextEngine = typeof(ScriptContext).GetField(nameof(ScriptContext.Engine));
        public static readonly FieldInfo ContextDomain = typeof(ScriptContext).GetField(nameof(ScriptContext.Domain));
        public static readonly FieldInfo ContextModule = typeof(ScriptContext).GetField(nameof(ScriptContext.Module));
        public static readonly FieldInfo ContextGlobal = typeof(ScriptContext).GetField(nameof(ScriptContext.Global));
        public static readonly MethodInfo ContextUserState = typeof(ScriptContext).GetProperty(nameof(ScriptContext.UserState)).GetMethod;
        public static readonly FieldInfo ContextUpvalues = typeof(ScriptContext).GetField(nameof(ScriptContext.Upvalues), BindingFlags.NonPublic | BindingFlags.Instance);
        public static readonly FieldInfo ContextLocation = typeof(ScriptContext).GetField(nameof(ScriptContext.Location));
        public static readonly FieldInfo UpvalueValue = typeof(Upvalue).GetField(nameof(Upvalue.Value));
        public static readonly ConstructorInfo UpvalueConstructor = Constructor(typeof(Upvalue));
        public static readonly MethodInfo EmptyUpvalues = typeof(Array).GetMethod(nameof(Array.Empty)).MakeGenericMethod(typeof(Upvalue));
        public static readonly MethodInfo[] ResolveClosureDelegate = ResolveClosureDelegates();
        public static readonly ConstructorInfo[] ClosureConstructors = GetClosureConstructors();

        public static readonly MethodInfo ToBooleanDatum = Method(typeof(ValueOps), nameof(ValueOps.ToBoolean), typeof(ScriptDatum));
        public static readonly MethodInfo ToBooleanNumber = Method(typeof(ValueOps), nameof(ValueOps.ToBoolean), typeof(double));
        public static readonly MethodInfo ToBooleanObject = Method(typeof(ValueOps), nameof(ValueOps.ToBoolean), typeof(ScriptObject));
        public static readonly MethodInfo ToInt32Bits = Method(typeof(ValueOps), nameof(ValueOps.ToInt32Bits), typeof(double));
        public static readonly MethodInfo ToArithmeticNumber = Method(typeof(ValueOps), nameof(ValueOps.ToArithmeticNumber), typeof(ScriptDatum));
        public static readonly MethodInfo TryToNumber = Method(typeof(ValueOps), nameof(ValueOps.TryToNumber), typeof(ScriptDatum), typeof(double).MakeByRefType());
        public static readonly MethodInfo Add = Method(typeof(ValueOps), nameof(ValueOps.Add), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo AddToNumberLeft = Method(typeof(ValueOps), nameof(ValueOps.AddToNumberLeft), typeof(double), typeof(ScriptDatum));
        public static readonly MethodInfo AddToNumberRight = Method(typeof(ValueOps), nameof(ValueOps.AddToNumberRight), typeof(ScriptDatum), typeof(double));
        public static readonly MethodInfo ConcatStringLeft = Method(typeof(ValueOps), nameof(ValueOps.ConcatStringLeft), typeof(string), typeof(ScriptDatum));
        public static readonly MethodInfo ConcatStringRight = Method(typeof(ValueOps), nameof(ValueOps.ConcatStringRight), typeof(ScriptDatum), typeof(string));
        public static readonly MethodInfo Subtract = Method(typeof(ValueOps), nameof(ValueOps.Subtract), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo Multiply = Method(typeof(ValueOps), nameof(ValueOps.Multiply), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo Divide = Method(typeof(ValueOps), nameof(ValueOps.Divide), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo Modulo = Method(typeof(ValueOps), nameof(ValueOps.Modulo), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo ModuloInt32 = Method(typeof(ValueOps), nameof(ValueOps.ModuloInt32), typeof(int), typeof(int));
        public static readonly MethodInfo ModuloUInt32 = Method(typeof(ValueOps), nameof(ValueOps.ModuloUInt32), typeof(uint), typeof(uint));
        public static readonly MethodInfo DivideInt64 = Method(typeof(ValueOps), nameof(ValueOps.DivideInt64), typeof(long), typeof(long));
        public static readonly MethodInfo DivideUInt64 = Method(typeof(ValueOps), nameof(ValueOps.DivideUInt64), typeof(ulong), typeof(ulong));
        public static readonly MethodInfo ModuloInt64 = Method(typeof(ValueOps), nameof(ValueOps.ModuloInt64), typeof(long), typeof(long));
        public static readonly MethodInfo ModuloUInt64 = Method(typeof(ValueOps), nameof(ValueOps.ModuloUInt64), typeof(ulong), typeof(ulong));
        public static readonly MethodInfo GetComparisonBound = Method(typeof(ValueOps), nameof(ValueOps.GetComparisonBound), typeof(ScriptDatum), typeof(bool));
        public static readonly MethodInfo CompareDatumNumber = Method(typeof(ValueOps), nameof(ValueOps.CompareDatumNumber), typeof(ScriptDatum), typeof(double));
        public static readonly MethodInfo CompareInt64Number = Method(typeof(ValueOps), nameof(ValueOps.CompareInt64Number), typeof(long), typeof(double));
        public static readonly MethodInfo CompareUInt64Number = Method(typeof(ValueOps), nameof(ValueOps.CompareUInt64Number), typeof(ulong), typeof(double));
        public static readonly MethodInfo StringEqual = Method(typeof(string), nameof(string.Equals), typeof(string), typeof(string));
        public static readonly MethodInfo MatchesModuleEntry = Method(typeof(ClosureFunction), nameof(ClosureFunction.MatchesModuleEntry),
            typeof(ScriptDatum), typeof(ScriptContext), typeof(Delegate));
        public static readonly MethodInfo DatumIsNull = Method(typeof(ValueOps), nameof(ValueOps.IsNull), typeof(ScriptDatum));
        public static readonly MethodInfo TypeOfString = Method(typeof(ScriptDatum), nameof(ScriptDatum.TypeOfString), typeof(ScriptDatum));
        public static readonly MethodInfo ToStringForConcat = Method(typeof(ValueOps), nameof(ValueOps.ToStringForConcat), typeof(ScriptDatum));
        public static readonly MethodInfo EqualBoolean = Method(typeof(ValueOps), nameof(ValueOps.EqualBoolean), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo TryGetInt32 = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.TryGetInt32), typeof(ScriptDatum), typeof(int).MakeByRefType());
        public static readonly MethodInfo StrictEqualBoolean = Method(typeof(ValueOps), nameof(ValueOps.StrictEqualBoolean), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo NotEqualBoolean = Method(typeof(ValueOps), nameof(ValueOps.NotEqualBoolean), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo LessBoolean = Method(typeof(ValueOps), nameof(ValueOps.LessBoolean), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo LessEqualBoolean = Method(typeof(ValueOps), nameof(ValueOps.LessEqualBoolean), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo GreaterBoolean = Method(typeof(ValueOps), nameof(ValueOps.GreaterBoolean), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo GreaterEqualBoolean = Method(typeof(ValueOps), nameof(ValueOps.GreaterEqualBoolean), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo BitwiseAnd = Method(typeof(ValueOps), nameof(ValueOps.BitwiseAnd), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo BitwiseOr = Method(typeof(ValueOps), nameof(ValueOps.BitwiseOr), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo BitwiseXor = Method(typeof(ValueOps), nameof(ValueOps.BitwiseXor), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo LeftShift = Method(typeof(ValueOps), nameof(ValueOps.LeftShift), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo RightShift = Method(typeof(ValueOps), nameof(ValueOps.RightShift), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo UnsignedRightShift = Method(typeof(ValueOps), nameof(ValueOps.UnsignedRightShift), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo Negate = Method(typeof(ValueOps), nameof(ValueOps.Negate), typeof(ScriptDatum));
        public static readonly MethodInfo BitwiseNot = Method(typeof(ValueOps), nameof(ValueOps.BitwiseNot), typeof(ScriptDatum));
        public static readonly MethodInfo ChangeByOne = Method(typeof(ValueOps), nameof(ValueOps.ChangeByOne), typeof(ScriptDatum), typeof(double));
        public static readonly MethodInfo TypeOf = Method(typeof(ScriptDatum), nameof(ScriptDatum.TypeOf), typeof(ScriptDatum));

        public static readonly MethodInfo EnsureWritable = InstanceMethod(typeof(ScriptObject), nameof(ScriptObject.EnsureWritable));
        public static readonly MethodInfo CheckNativeReceiver = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckNativeReceiver), typeof(ScriptObject), typeof(string));
        public static readonly MethodInfo CheckNativeWrite = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckNativeWrite), typeof(ScriptObject), typeof(string));
        public static readonly MethodInfo CheckNativeIndex = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckNativeIndex), typeof(ScriptObject), typeof(int), typeof(bool));
        public static readonly MethodInfo CheckPlainReceiver = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckPlainReceiver), typeof(object), typeof(string));
        public static readonly MethodInfo CheckPlainIndex = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckPlainIndex), typeof(object), typeof(int));
        public static readonly MethodInfo CheckPlainResult = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckPlainResult), typeof(object), typeof(ScriptContext));
        public static readonly MethodInfo CheckVisible = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.CheckVisible), typeof(ScriptDatum), typeof(ScriptContext));
        public static readonly MethodInfo GetProperty = Method(typeof(ObjectOps), nameof(ObjectOps.GetProperty), typeof(ScriptDatum), typeof(ScriptContext), typeof(string));
        public static readonly MethodInfo GetObjectProperty = Method(typeof(ObjectOps), nameof(ObjectOps.GetProperty), typeof(ScriptObject), typeof(ScriptContext), typeof(string));
        public static readonly MethodInfo SetProperty = Method(typeof(ObjectOps), nameof(ObjectOps.SetProperty), typeof(ScriptDatum), typeof(ScriptContext), typeof(string), typeof(ScriptDatum));
        public static readonly MethodInfo SetObjectProperty = Method(typeof(ObjectOps), nameof(ObjectOps.SetProperty), typeof(ScriptObject), typeof(ScriptContext), typeof(string), typeof(ScriptDatum));
        public static readonly MethodInfo GetElementContext = Method(typeof(ObjectOps), nameof(ObjectOps.GetElementContext), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptContext));
        public static readonly MethodInfo GetElementNumber = Method(typeof(ObjectOps), nameof(ObjectOps.GetElementNumber), typeof(ScriptDatum), typeof(double), typeof(ScriptContext).MakeByRefType());
        public static readonly MethodInfo SetElementContext = Method(typeof(ObjectOps), nameof(ObjectOps.SetElementContext), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptContext), typeof(ScriptDatum));
        public static readonly MethodInfo SetElementNumber = Method(typeof(ObjectOps), nameof(ObjectOps.SetElementNumber), typeof(ScriptDatum), typeof(double), typeof(ScriptContext).MakeByRefType(), typeof(ScriptDatum));
        public static readonly MethodInfo GetElementIndex = Method(typeof(ObjectOps), nameof(ObjectOps.GetElementIndex), typeof(ScriptDatum), typeof(int), typeof(ScriptContext).MakeByRefType());
        public static readonly MethodInfo SetElementIndex = Method(typeof(ObjectOps), nameof(ObjectOps.SetElementIndex), typeof(ScriptDatum), typeof(int), typeof(ScriptContext).MakeByRefType(), typeof(ScriptDatum));
        public static readonly MethodInfo CreateObject3 = Method(typeof(ObjectOps), nameof(ObjectOps.CreateObject3), typeof(string), typeof(ScriptDatum), typeof(string), typeof(ScriptDatum), typeof(string), typeof(ScriptDatum));
        public static readonly MethodInfo SpreadIntoArray = Method(typeof(ObjectOps), nameof(ObjectOps.SpreadInto), typeof(ScriptArray), typeof(ScriptDatum));
        public static readonly MethodInfo CopyProperties = Method(typeof(ObjectOps), nameof(ObjectOps.CopyProperties), typeof(ScriptObject), typeof(ScriptDatum), typeof(ScriptContext));
        public static readonly MethodInfo Includes = Method(typeof(ObjectOps), nameof(ObjectOps.Includes), typeof(ScriptDatum), typeof(ScriptDatum), typeof(ScriptContext));
        public static readonly MethodInfo GetDestructureElement = Method(typeof(ObjectOps), nameof(ObjectOps.GetDestructureElement), typeof(ScriptDatum), typeof(int), typeof(int));
        public static readonly MethodInfo ValidateDestructureArray = Method(typeof(ObjectOps), nameof(ObjectOps.ValidateDestructureArray), typeof(ScriptDatum));
        public static readonly MethodInfo SliceDestructureArray = Method(typeof(ObjectOps), nameof(ObjectOps.SliceDestructureArray), typeof(ScriptDatum), typeof(int), typeof(int));
        public static readonly MethodInfo DestructureObjectRest = Method(typeof(ObjectOps), nameof(ObjectOps.DestructureObjectRest), typeof(ScriptDatum), typeof(ScriptContext), typeof(string));

        public static readonly MethodInfo[] Invoke = CallMethods(property: false);
        public static readonly MethodInfo[] InvokeProperty = CallMethods(property: true);
        public static readonly MethodInfo SetInlineArgument = Method(typeof(DatumBuffer8), nameof(DatumBuffer8.Set), typeof(ScriptDatum), typeof(DatumBuffer8).MakeByRefType(), typeof(int));
        public static readonly MethodInfo InlineArgumentSpan = Method(typeof(DatumBuffer8), nameof(DatumBuffer8.AsReadOnlySpan), typeof(DatumBuffer8).MakeByRefType(), typeof(int));
        public static readonly ConstructorInfo ArgumentSpan = Constructor(typeof(ReadOnlySpan<ScriptDatum>), typeof(ScriptDatum[]), typeof(int), typeof(int));
        public static readonly MethodInfo RentArguments = Method(typeof(CallOps), nameof(CallOps.RentArguments), typeof(int));
        public static readonly MethodInfo PrepareArguments = Method(typeof(CallOps), nameof(CallOps.PrepareArguments), typeof(ScriptDatum[]).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int));
        public static readonly MethodInfo AppendArgumentValueFirst = Method(typeof(CallOps), nameof(CallOps.AppendArgumentValueFirst), typeof(ScriptDatum), typeof(ScriptDatum[]), typeof(int).MakeByRefType());
        public static readonly MethodInfo AppendSpreadValueFirst = Method(typeof(CallOps), nameof(CallOps.AppendSpreadValueFirst), typeof(ScriptDatum), typeof(ScriptDatum[]), typeof(int).MakeByRefType());
        public static readonly MethodInfo ReturnArguments = Method(typeof(CallOps), nameof(CallOps.ReturnArguments), typeof(ScriptDatum[]), typeof(int));
        public static readonly MethodInfo InvokeMany = Method(typeof(CallOps), nameof(CallOps.InvokeMany), typeof(ScriptDatum), typeof(ScriptContext), typeof(ScriptDatum[]), typeof(int));
        public static readonly MethodInfo InvokePropertyMany = Method(typeof(CallOps), nameof(CallOps.InvokePropertyMany), typeof(ScriptDatum), typeof(ScriptContext), typeof(string), typeof(ScriptDatum[]), typeof(int));
        public static readonly MethodInfo New0 = Method(typeof(CallOps), nameof(CallOps.New0), typeof(ScriptDatum), typeof(ScriptContext));
        public static readonly MethodInfo New1 = Method(typeof(CallOps), nameof(CallOps.New1), typeof(ScriptDatum), typeof(ScriptContext), typeof(ScriptDatum));
        public static readonly MethodInfo New2 = Method(typeof(CallOps), nameof(CallOps.New2), typeof(ScriptDatum), typeof(ScriptContext), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo NewMany = Method(typeof(CallOps), nameof(CallOps.NewMany), typeof(ScriptDatum), typeof(ScriptContext), typeof(ScriptDatum[]), typeof(int));

        public static readonly MethodInfo SetBindingContract = InstanceMethod(typeof(ScriptModule), nameof(ScriptModule.SetBindingContract), typeof(string), typeof(string), typeof(CheckedType), typeof(ScriptFunctionDelegate1));
        public static readonly MethodInfo GetModule = Method(typeof(ScopeOps), nameof(ScopeOps.GetModule), typeof(ScriptContext), typeof(string), typeof(int).MakeByRefType());
        public static readonly MethodInfo SetExistingModule = Method(typeof(ScopeOps), nameof(ScopeOps.SetExistingModule), typeof(ScriptContext), typeof(string), typeof(ScriptDatum));
        public static readonly MethodInfo SetModule = Method(typeof(ScopeOps), nameof(ScopeOps.SetModule), typeof(ScriptContext), typeof(string), typeof(ScriptDatum), typeof(int).MakeByRefType());
        public static readonly MethodInfo GetGlobal = Method(typeof(ScopeOps), nameof(ScopeOps.GetGlobal), typeof(ScriptContext), typeof(string));
        public static readonly MethodInfo SetGlobal = Method(typeof(ScopeOps), nameof(ScopeOps.SetGlobal), typeof(ScriptContext), typeof(string), typeof(ScriptDatum));
        public static readonly MethodInfo GetGlobalObject = Method(typeof(ScopeOps), nameof(ScopeOps.GetGlobalObject), typeof(ScriptContext));
        public static readonly MethodInfo GetUserState = Method(typeof(ScopeOps), nameof(ScopeOps.GetUserState), typeof(ScriptContext));
        public static readonly MethodInfo GetDatumEnumerator = Method(typeof(IterationOps), nameof(IterationOps.GetEnumerator), typeof(ScriptDatum), typeof(ScriptContext));
        public static readonly MethodInfo GetEnumerator = Method(typeof(IterationOps), nameof(IterationOps.GetEnumerator), typeof(ScriptObject));
        public static readonly MethodInfo MoveNext = Method(typeof(IterationOps), nameof(IterationOps.MoveNext), typeof(ScriptEnumerator).MakeByRefType(), typeof(ScriptDatum).MakeByRefType(), typeof(ScriptContext));
        public static readonly MethodInfo ResolveRegex = Method(typeof(RegexManager), nameof(RegexManager.Resolve), typeof(string), typeof(string));
        public static readonly MethodInfo ResolveRegexLiteral = Method(typeof(RegexManager), nameof(RegexManager.ResolveLiteral),
            typeof(string), typeof(string), typeof(WeakReference<ScriptRegex>).MakeByRefType());
        public static readonly MethodInfo Throw = Method(typeof(ExceptionOps), nameof(ExceptionOps.Throw), typeof(ScriptDatum));
        public static readonly MethodInfo ToScriptError = Method(typeof(ExceptionOps), nameof(ExceptionOps.ToScriptError), typeof(Exception), typeof(ScriptContext));
        public static readonly Type ReturnSignalType = typeof(ScriptReturnSignal);
        public static readonly Type LoopTransferSignalType = typeof(ScriptLoopTransferSignal);
        public static readonly MethodInfo ReturnFromFinally = Method(typeof(ExceptionOps), nameof(ExceptionOps.ReturnFromFinally), typeof(ScriptDatum));
        public static readonly MethodInfo BreakFromFinally = Method(typeof(ExceptionOps), nameof(ExceptionOps.BreakFromFinally));
        public static readonly MethodInfo ContinueFromFinally = Method(typeof(ExceptionOps), nameof(ExceptionOps.ContinueFromFinally));
        public static readonly MethodInfo ClearExceptionStack = InstanceMethod(typeof(ScriptContext), nameof(ScriptContext.ClearExceptionStack));
        public static readonly MethodInfo PeekExceptionStack = InstanceMethod(typeof(ScriptContext), nameof(ScriptContext.PeekExceptionStack));
        public static readonly MethodInfo DetachExceptionStack = InstanceMethod(typeof(ScriptContext), nameof(ScriptContext.DetachExceptionStack));
        public static readonly MethodInfo RestoreExceptionStack = InstanceMethod(typeof(ScriptContext), nameof(ScriptContext.RestoreExceptionStack), typeof(AuroraStackTrace[]));
        public static readonly MethodInfo PrepareCatch = Method(typeof(ExceptionOps), nameof(ExceptionOps.PrepareCatch), typeof(Exception));
        public static readonly MethodInfo GetReturnValue = Method(typeof(ExceptionOps), nameof(ExceptionOps.GetReturnValue), typeof(ScriptReturnSignal));
        public static readonly MethodInfo IsContinue = Method(typeof(ExceptionOps), nameof(ExceptionOps.IsContinue), typeof(ScriptLoopTransferSignal));
        public static readonly MethodInfo DeleteProperty = Method(typeof(ObjectOps), nameof(ObjectOps.DeleteProperty), typeof(ScriptContext), typeof(ScriptDatum), typeof(string));
        public static readonly MethodInfo DeleteElement = Method(typeof(ObjectOps), nameof(ObjectOps.DeleteElement), typeof(ScriptContext), typeof(ScriptDatum), typeof(ScriptDatum));
        public static readonly MethodInfo BindTypedDocumentAtPath = Method(typeof(TypedDocumentBinder), nameof(TypedDocumentBinder.BindInterpolationAtPath), typeof(ScriptContext), typeof(string), typeof(ScriptDatum), typeof(string));
        public static readonly MethodInfo SetTypedDocumentPackedElement = Method(typeof(TypedDocumentBinder), nameof(TypedDocumentBinder.SetPackedElement), typeof(ScriptPackedArray), typeof(int), typeof(ScriptDatum), typeof(string));
        public static readonly MethodInfo CreateTypedDocumentClrObject = Method(typeof(TypedDocumentBinder), nameof(TypedDocumentBinder.CreateClrObject), typeof(ScriptContext), typeof(string), typeof(string));
        public static readonly MethodInfo SetTypedDocumentClrMember = Method(typeof(TypedDocumentBinder), nameof(TypedDocumentBinder.SetClrObjectMember), typeof(ClrInstanceObject), typeof(string), typeof(string), typeof(bool), typeof(ScriptDatum), typeof(string));
        public static readonly MethodInfo CreateTypedDocumentNativeObject = Method(typeof(TypedDocumentBinder), nameof(TypedDocumentBinder.CreateNativeTypedDocument), typeof(ScriptContext), typeof(string), typeof(string));
        public static readonly MethodInfo ReadTypedDocumentNativeMember = Method(typeof(TypedDocumentBinder), nameof(TypedDocumentBinder.ReadNativeTypedDocument), typeof(AuroraEngine), typeof(INativeTypedDocument), typeof(string), typeof(bool), typeof(ScriptDatum), typeof(string));
        public static readonly MethodInfo ReadTypedDocumentNativeElement = Method(typeof(TypedDocumentBinder), nameof(TypedDocumentBinder.ReadNativeTypedDocument), typeof(INativeTypedDocument), typeof(int), typeof(ScriptDatum), typeof(string));
        public static readonly MethodInfo ReadTypedDocumentNativeValue = Method(typeof(TypedDocumentBinder), nameof(TypedDocumentBinder.ReadNativeTypedDocument), typeof(INativeTypedDocument), typeof(ScriptDatum), typeof(string));

        public static readonly ConstructorInfo ScriptArrayCapacity = Constructor(typeof(ScriptArray), typeof(int));
        public static readonly MethodInfo ScriptArrayInitializeElement = InstanceMethod(typeof(ScriptArray), nameof(ScriptArray.InitializeElementUnchecked), typeof(int), typeof(ScriptDatum));
        public static readonly MethodInfo ScriptArrayPush = InstanceMethod(typeof(ScriptArray), nameof(ScriptArray.Push), typeof(ScriptDatum));
        public static readonly ConstructorInfo ScriptObjectConstructor = Constructor(typeof(ScriptObject));
        public static readonly MethodInfo ScriptObjectSetProperty = InstanceMethod(typeof(ScriptObject), nameof(ScriptObject.SetPropertyDatum), typeof(ScriptContext), typeof(string), typeof(ScriptDatum));
        public static readonly MethodInfo ScriptObjectDefineDatum = InstanceMethod(typeof(ScriptObject), nameof(ScriptObject.Define), typeof(string), typeof(ScriptDatum), typeof(bool), typeof(bool));
        public static readonly MethodInfo ScriptObjectCopyModuleExports = InstanceMethod(typeof(ScriptObject), nameof(ScriptObject.CopyModuleExportsFrom), typeof(ScriptObject), typeof(bool));
        public static readonly MethodInfo ScriptGlobalGetModuleByPath = InstanceMethod(typeof(ScriptGlobal), nameof(ScriptGlobal.GetModuleByPath), typeof(string));
        public static readonly MethodInfo ScriptGlobalEnsureModule = InstanceMethod(typeof(ScriptGlobal), nameof(ScriptGlobal.EnsureModule), typeof(string), typeof(ScriptSourceReference));
        public static readonly MethodInfo ScriptGlobalRegisterModule = InstanceMethod(typeof(ScriptGlobal), nameof(ScriptGlobal.RegisterModule), typeof(int), typeof(ScriptModule));
        public static readonly ConstructorInfo ScriptSourceReferenceConstructor = Constructor(typeof(ScriptSourceReference), typeof(string), typeof(string), typeof(string));
        public static readonly ConstructorInfo ScriptModuleConstructor = Constructor(typeof(ScriptModule), typeof(string), typeof(ScriptSourceReference));
        public static readonly MethodInfo ScriptModuleDefineExport =
            InstanceMethod(
                typeof(ScriptModule),
                nameof(ScriptModule.DefineExport),
                typeof(string),
                typeof(ScriptDatum),
                typeof(bool),
                typeof(bool),
                typeof(bool));
        public static readonly MethodInfo ScriptModuleDefineInternal =
            InstanceMethod(
                typeof(ScriptModule),
                nameof(ScriptModule.DefineInternal),
                typeof(string),
                typeof(ScriptDatum),
                typeof(bool),
                typeof(bool),
                typeof(bool));
        public static readonly FieldInfo ModuleStableExport = Field(typeof(ScriptModule), nameof(ScriptModule.StableExport));
        public static readonly MethodInfo ScriptModulePrepareReplacement = InstanceMethod(typeof(ScriptModule), nameof(ScriptModule.PrepareReplacement));
        public static readonly MethodInfo ScriptModuleDefineConstant = InstanceMethod(typeof(ScriptModule), nameof(ScriptModule.DefineConstant),
            typeof(string), typeof(ScriptDatum), typeof(bool), typeof(AuroraScript.Runtime.Property.PropertyFlags));
        public static readonly MethodInfo FreezeObject = InstanceMethod(typeof(ScriptObject), nameof(ScriptObject.Frozen));

        public static readonly MethodInfo ValidatePackedArrayLength = Method(typeof(ScriptPackedArray), nameof(ScriptPackedArray.ValidateLength), typeof(double));
        public static readonly ConstructorInfo ScriptDateTicksConstructor = Constructor(typeof(ScriptDate), typeof(long));
        public static readonly ConstructorInfo ScriptHashMapConstructor = Constructor(typeof(ScriptHashMap), typeof(int));
        public static readonly MethodInfo ScriptHashMapPut = InstanceMethod(typeof(ScriptHashMap), nameof(ScriptHashMap.Put), typeof(ScriptDatum), typeof(ScriptDatum));

        internal sealed class PackedArrayInfo(FlowValueType type, string name, Type wrapper,
            StackValueKind wrapperKind, StackValueKind bufferKind)
        {
            public readonly FlowValueType Type = type;
            public readonly string Name = name;
            public readonly StackValueKind WrapperKind = wrapperKind, BufferKind = bufferKind;
            public readonly FieldInfo Items = Field(wrapper, "_items");
            public readonly ConstructorInfo Constructor = TypedRuntimeMetadata.Constructor(wrapper, typeof(int));
        }

        public static PackedArrayInfo PackedArray(FlowValueType type) => PackedArrays.ByType[type];
        public static PackedArrayInfo PackedArray(StackValueKind kind) => PackedArrays.ByStack[(int)kind];

        internal static FlowValueType GetPackedArrayType(Type wrapper)
        {
            foreach (var item in PackedArrays.ByType.Values)
                if (item.Items.DeclaringType == wrapper) return item.Type;
            return FlowValueType.None;
        }

        private static class PackedArrays
        {
            internal static readonly Dictionary<FlowValueType, PackedArrayInfo> ByType = new(11);
            internal static readonly PackedArrayInfo[] ByStack = new PackedArrayInfo[(int)StackValueKind.UInt64Buffer + 1];

            static PackedArrays()
            {
                Add(FlowValueType.Int32Array, "Int32", typeof(ScriptInt32Array), StackValueKind.Int32Array, StackValueKind.Int32Buffer);
                Add(FlowValueType.Int8Array, "Int8", typeof(ScriptInt8Array), StackValueKind.Int8Array, StackValueKind.Int8Buffer);
                Add(FlowValueType.Float32Array, "Float32", typeof(ScriptFloat32Array), StackValueKind.Float32Array, StackValueKind.Float32Buffer);
                Add(FlowValueType.Float64Array, "Float64", typeof(ScriptFloat64Array), StackValueKind.Float64Array, StackValueKind.Float64Buffer);
                Add(FlowValueType.BooleanArray, "Boolean", typeof(ScriptBooleanArray), StackValueKind.BooleanArray, StackValueKind.BooleanBuffer);
                Add(FlowValueType.UInt8Array, "UInt8", typeof(ScriptUInt8Array), StackValueKind.UInt8Array, StackValueKind.UInt8Buffer);
                Add(FlowValueType.Int16Array, "Int16", typeof(ScriptInt16Array), StackValueKind.Int16Array, StackValueKind.Int16Buffer);
                Add(FlowValueType.UInt16Array, "UInt16", typeof(ScriptUInt16Array), StackValueKind.UInt16Array, StackValueKind.UInt16Buffer);
                Add(FlowValueType.UInt32Array, "UInt32", typeof(ScriptUInt32Array), StackValueKind.UInt32Array, StackValueKind.UInt32Buffer);
                Add(FlowValueType.Int64Array, "Int64", typeof(ScriptInt64Array), StackValueKind.Int64Array, StackValueKind.Int64Buffer);
                Add(FlowValueType.UInt64Array, "UInt64", typeof(ScriptUInt64Array), StackValueKind.UInt64Array, StackValueKind.UInt64Buffer);
            }

            private static void Add(FlowValueType type, string name, Type wrapper, StackValueKind wrapperKind, StackValueKind bufferKind)
            {
                var info = new PackedArrayInfo(type, name, wrapper, wrapperKind, bufferKind);
                ByType.Add(type, info);
                ByStack[(int)wrapperKind] = ByStack[(int)bufferKind] = info;
            }
        }

        internal enum PackedBoundaryConversion
        {
            ToStorage,
            ToWrapper,
            FromStorage
        }

        public static MethodInfo PackedArrayBoundary(
            FlowValueType type,
            Type parameterType,
            PackedBoundaryConversion conversion) =>
            PackedBoundaryCache.Methods.GetOrAdd((type, parameterType, conversion), static key =>
            {
                var name = PackedArray(key.Type).Name;
                var methodName = key.Conversion switch
                {
                    PackedBoundaryConversion.ToStorage => "To" + name + "Storage",
                    PackedBoundaryConversion.ToWrapper => "To" + name + "Array",
                    PackedBoundaryConversion.FromStorage => "From" + name + "Storage",
                    _ => throw new ArgumentOutOfRangeException(nameof(conversion))
                };
                return Method(typeof(PackedArrayBoundaryOps), methodName, key.ParameterType);
            });

        private static class PackedBoundaryCache
        {
            internal static readonly ConcurrentDictionary<
                (FlowValueType Type, Type ParameterType, PackedBoundaryConversion Conversion), MethodInfo> Methods = new();
        }

        public static readonly MethodInfo EnterModuleFrame = InstanceMethod(typeof(ScriptContext), nameof(ScriptContext.EnterModule), typeof(ScriptModule));
        public static readonly MethodInfo LeaveFrame = InstanceMethod(typeof(ScriptContext), nameof(ScriptContext.LeaveFrame), typeof(int));
        public static readonly MethodInfo GetArgument = Method(typeof(CallFrameOps), nameof(CallFrameOps.GetArgument), typeof(ReadOnlySpan<ScriptDatum>), typeof(int));
        public static readonly MethodInfo CollectRest = Method(typeof(CallFrameOps), nameof(CallFrameOps.CollectRest), typeof(ReadOnlySpan<ScriptDatum>), typeof(int));
        public static readonly MethodInfo ArgumentCount = typeof(ReadOnlySpan<ScriptDatum>).GetProperty(nameof(ReadOnlySpan<ScriptDatum>.Length)).GetMethod;
        public static readonly MethodInfo GetArgumentOrDefault = Method(typeof(CallFrameOps), nameof(CallFrameOps.GetArgumentOrDefault), typeof(ReadOnlySpan<ScriptDatum>), typeof(int), typeof(ScriptDatum));
        public static readonly MethodInfo IsNullOrEmpty = Method(typeof(string), nameof(string.IsNullOrEmpty), typeof(string));
        public static readonly MethodInfo StringConcat2 = Method(typeof(string), nameof(string.Concat), typeof(string), typeof(string));
        public static readonly MethodInfo StringConcat3 = Method(typeof(string), nameof(string.Concat), typeof(string), typeof(string), typeof(string));
        public static readonly MethodInfo StringConcat4 = Method(typeof(string), nameof(string.Concat), typeof(string), typeof(string), typeof(string), typeof(string));
        public static readonly MethodInfo StringLength = Method(typeof(ValueOps), nameof(ValueOps.GetStringLength), typeof(string));
        public static readonly ConstructorInfo StringBuilderCapacity = Constructor(typeof(StringBuilder), typeof(int));
        public static readonly MethodInfo StringBuilderAppend = InstanceMethod(typeof(StringBuilder), nameof(StringBuilder.Append), typeof(string));
        public static readonly MethodInfo StringBuilderToString = typeof(StringBuilder).GetMethod(nameof(StringBuilder.ToString), Type.EmptyTypes);

        public static readonly MethodInfo GetStringValue = TypeCheck(nameof(TypeCheckOps.GetStringValue));

        internal static readonly MethodInfo CheckFloat32Value = TypeCheck(nameof(TypeCheckOps.CheckFloat32Value));
        internal static readonly MethodInfo RoundFloat32 = Method(typeof(TypeCheckOps), nameof(TypeCheckOps.RoundFloat32), typeof(double));
        private static readonly MethodInfo CheckFloat64Value = TypeCheck(nameof(TypeCheckOps.CheckFloat64Value));
        private static readonly MethodInfo CheckBooleanValue = TypeCheck(nameof(TypeCheckOps.CheckBooleanValue));
        private static readonly MethodInfo CheckStringValue = TypeCheck(nameof(TypeCheckOps.CheckStringValue));

        public static MethodInfo GetScalarCheck(FlowValueType type) => type switch
        {
            FlowValueType.Number => CheckFloat64Value,
            FlowValueType.Boolean => CheckBooleanValue,
            FlowValueType.String => CheckStringValue,
            FlowValueType.Int32 => CheckInt32Value,
            FlowValueType.UInt32 => CheckUInt32Value,
            FlowValueType.Int64 => CheckInt64Value,
            FlowValueType.UInt64 => CheckUInt64Value,
            _ => null
        };

        public static MethodInfo GetTypeCheck(CheckedType type)
        {
            return type switch
            {
                CheckedType.Null => CheckNull,
                CheckedType.Boolean => CheckBoolean,
                CheckedType.Number => CheckNumber,
                CheckedType.Float32 => TypeCheck(nameof(TypeCheckOps.CheckFloat32)),
                CheckedType.Float64 => TypeCheck(nameof(TypeCheckOps.CheckFloat64)),
                CheckedType.Int8 or CheckedType.UInt8 or CheckedType.Int16 or CheckedType.UInt16 => NarrowIntegerInfo.For(type).Check,
                CheckedType.Int32 => CheckInt32,
                CheckedType.UInt32 => CheckUInt32,
                CheckedType.Int64 => CheckInt64,
                CheckedType.UInt64 => CheckUInt64,
                CheckedType.String => CheckString,
                CheckedType.Object => CheckObject,
                CheckedType.Array => CheckArray,
                CheckedType.Int32Array => CheckInt32Array,
                CheckedType.Int8Array => CheckInt8Array,
                CheckedType.Float32Array => CheckFloat32Array,
                CheckedType.Float64Array => CheckFloat64Array,
                CheckedType.BooleanArray => CheckBooleanArray,
                CheckedType.UInt8Array => CheckUInt8Array,
                CheckedType.Int16Array => CheckInt16Array,
                CheckedType.UInt16Array => CheckUInt16Array,
                CheckedType.UInt32Array => CheckUInt32Array,
                CheckedType.Int64Array => CheckInt64Array,
                CheckedType.UInt64Array => CheckUInt64Array,
                _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
            };
        }

        private static MethodInfo TypeCheck(string name)
        {
            return Method(typeof(TypeCheckOps), name, typeof(ScriptDatum));
        }

        internal static class Sync
        {
            private delegate void EnterMonitor(object target, ref bool taken);
            private delegate void TryEnterMonitor(object target, int milliseconds, ref bool taken);

            internal static readonly MethodInfo Target = ((Func<ScriptDatum, object>)SyncOps.Target).Method;
            internal static readonly MethodInfo Timeout = ((Func<ScriptDatum, int>)SyncOps.Timeout).Method;
            internal static readonly MethodInfo Timeout32 = ((Func<int, int>)SyncOps.Timeout32).Method;
            internal static readonly MethodInfo Timeout64 = ((Func<long, bool, int>)SyncOps.Timeout64).Method;
            internal static readonly MethodInfo TimeoutNumber = ((Func<double, int>)SyncOps.TimeoutNumber).Method;
            internal static readonly MethodInfo Enter = ((EnterMonitor)System.Threading.Monitor.Enter).Method;
            internal static readonly MethodInfo TryEnter = ((TryEnterMonitor)System.Threading.Monitor.TryEnter).Method;
            internal static readonly MethodInfo Exit = ((Action<object>)System.Threading.Monitor.Exit).Method;
        }

        private static MethodInfo Method(Type type, string name, params Type[] parameterTypes)
        {
            return type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, parameterTypes)
                ?? throw new MissingMethodException(type.FullName, name);
        }

        private static MethodInfo InstanceMethod(Type type, string name, params Type[] parameterTypes)
        {
            return type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, parameterTypes, null)
                ?? throw new MissingMethodException(type.FullName, name);
        }

        private static ConstructorInfo Constructor(Type type, params Type[] parameterTypes)
        {
            return type.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, parameterTypes, null)
                ?? throw new MissingMethodException(type.FullName, ".ctor");
        }

        private static FieldInfo Field(Type type, string name)
        {
            return type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                ?? throw new MissingFieldException(type.FullName, name);
        }

        private static MethodInfo[] CallMethods(bool property)
        {
            var result = new MethodInfo[8];
            for (var arity = 0; arity < result.Length; arity++)
            {
                var prefix = property
                    ? new[] { typeof(ScriptDatum), typeof(ScriptContext), typeof(string) }
                    : new[] { typeof(ScriptDatum), typeof(ScriptContext) };
                var parameters = new Type[prefix.Length + arity];
                Array.Copy(prefix, parameters, prefix.Length);
                for (var i = prefix.Length; i < parameters.Length; i++) parameters[i] = typeof(ScriptDatum);
                result[arity] = Method(
                    typeof(CallOps),
                    (property ? nameof(CallOps.InvokeProperty0) : nameof(CallOps.Invoke0))[..^1] + arity,
                    parameters);
            }
            return result;
        }

        private static MethodInfo[] ResolveClosureDelegates()
        {
            var result = new MethodInfo[9];
            result[0] = Method(typeof(DynamicMethodRegistry), nameof(DynamicMethodRegistry.Resolve), typeof(int));
            for (var arity = 0; arity <= 7; arity++)
            {
                result[arity + 1] = Method(
                    typeof(DynamicMethodRegistry),
                    nameof(DynamicMethodRegistry.Resolve) + arity,
                    typeof(int));
            }
            return result;
        }

        private static ConstructorInfo[] GetClosureConstructors()
        {
            var delegates = new[]
            {
                typeof(ScriptFunctionDelegate),
                typeof(ScriptFunctionDelegate0),
                typeof(ScriptFunctionDelegate1),
                typeof(ScriptFunctionDelegate2),
                typeof(ScriptFunctionDelegate3),
                typeof(ScriptFunctionDelegate4),
                typeof(ScriptFunctionDelegate5),
                typeof(ScriptFunctionDelegate6),
                typeof(ScriptFunctionDelegate7)
            };
            var result = new ConstructorInfo[delegates.Length];
            for (var i = 0; i < delegates.Length; i++)
            {
                result[i] = Constructor(
                    typeof(ClosureFunction),
                    typeof(ScriptDomain),
                    typeof(ScriptModule),
                    delegates[i],
                    typeof(Upvalue[]),
                    typeof(string));
            }
            return result;
        }
    }
}
