using AuroraScript.Runtime.Pool;
using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime.Types
{
    /// <summary>
    /// Represents a closure function, containing the function bytecode and its captured environment.
    /// </summary>
    public sealed class ClosureFunction : ScriptObject
    {
        internal readonly ScriptDomain Domain;
        private readonly Delegate targetDelegate;
        private readonly byte fastArity;

        // Exact counts are nonnegative. A rest function stores the complement
        // of its fixed prefix length. An unannotated function needs no type list.
        internal short DeclaredArity { get; private set; }
        internal string DeclaredTypes { get; private set; }

        // Checked callback views validate the actual count, including surplus arguments.
        internal bool ChecksArgumentCount { get; init; }

        internal void SetSignature(int arity, string types)
        {
            DeclaredArity = checked((short)arity);
            DeclaredTypes = types;
        }

        internal static bool AcceptsCount(int arity, int count, out int fixedCount)
        {
            fixedCount = arity < 0 ? ~arity : arity;
            return arity < 0 ? count >= fixedCount : count == fixedCount;
        }

        /// <summary>The function name used for diagnostics.</summary>
        public readonly string FuncName;

        /// <inheritdoc />
        protected internal override ScriptDatum TypeOfValue => TypeNames.Function;

        /// <summary>The module object this closure belongs to.</summary>
        public readonly ScriptModule Module;
        internal readonly Upvalue[] Upvalues;
        // A cached delegate already carries its method. Share the slot with
        // method-only exports so the declared signature does not grow a closure.
        private object _nativeEntry;
        internal Delegate NativeTarget => _nativeEntry as Delegate;
        internal MethodInfo NativeEntry => _nativeEntry as MethodInfo ?? NativeTarget?.Method;
        internal ScriptDatum[] NativeDefaults { get; private set; }
        internal bool NativeSignatureComplete { get; private set; }

        internal void SetNativeEntry(MethodInfo method, ScriptDatum[] defaults, bool signatureComplete)
        {
            _nativeEntry = method;
            NativeSignatureComplete = signatureComplete;
            NativeDefaults = defaults;
        }

        internal void SetCachedNativeCallableEntry(Delegate target, ScriptDatum[] defaults, bool signatureComplete)
        {
            _nativeEntry = target;
            NativeSignatureComplete = signatureComplete;
            NativeDefaults = defaults;
        }

        internal static Delegate CreateNativeTarget(MethodInfo method)
        {
            if (method == null || !method.IsStatic)
            {
                return null;
            }
            var parameters = method.GetParameters();
            var signature = new Type[parameters.Length + 1];
            for (var i = 0; i < parameters.Length; i++)
            {
                signature[i] = parameters[i].ParameterType;
            }
            signature[^1] = method.ReturnType;
            return method.CreateDelegate(
                Expression.GetDelegateType(signature));
        }

        internal ClosureFunction(ScriptDomain domain, ScriptModule module, ScriptFunctionDelegate targetDelegate, Upvalue[] upvalues, string funcName = null)
            : this(domain, module, targetDelegate, 255, upvalues, funcName)
        {
        }

        internal ClosureFunction(ScriptDomain domain, ScriptModule module, ScriptFunctionDelegate0 targetDelegate, Upvalue[] upvalues, string funcName = null)
            : this(domain, module, targetDelegate, 0, upvalues, funcName)
        {
        }

        internal ClosureFunction(ScriptDomain domain, ScriptModule module, ScriptFunctionDelegate1 targetDelegate, Upvalue[] upvalues, string funcName = null)
            : this(domain, module, targetDelegate, 1, upvalues, funcName)
        {
        }

        internal ClosureFunction(ScriptDomain domain, ScriptModule module, ScriptFunctionDelegate2 targetDelegate, Upvalue[] upvalues, string funcName = null)
            : this(domain, module, targetDelegate, 2, upvalues, funcName)
        {
        }

        internal ClosureFunction(ScriptDomain domain, ScriptModule module, ScriptFunctionDelegate3 targetDelegate, Upvalue[] upvalues, string funcName = null)
            : this(domain, module, targetDelegate, 3, upvalues, funcName)
        {
        }

        internal ClosureFunction(ScriptDomain domain, ScriptModule module, ScriptFunctionDelegate4 targetDelegate, Upvalue[] upvalues, string funcName = null)
            : this(domain, module, targetDelegate, 4, upvalues, funcName)
        {
        }

        internal ClosureFunction(ScriptDomain domain, ScriptModule module, ScriptFunctionDelegate5 targetDelegate, Upvalue[] upvalues, string funcName = null)
            : this(domain, module, targetDelegate, 5, upvalues, funcName)
        {
        }

        internal ClosureFunction(ScriptDomain domain, ScriptModule module, ScriptFunctionDelegate6 targetDelegate, Upvalue[] upvalues, string funcName = null)
            : this(domain, module, targetDelegate, 6, upvalues, funcName)
        {
        }

        internal ClosureFunction(ScriptDomain domain, ScriptModule module, ScriptFunctionDelegate7 targetDelegate, Upvalue[] upvalues, string funcName = null)
            : this(domain, module, targetDelegate, 7, upvalues, funcName)
        {
        }

        private ClosureFunction(ScriptDomain domain, ScriptModule module, Delegate targetDelegate, byte fastArity, Upvalue[] upvalues, string funcName)
        {
            Domain = domain;
            Module = module;
            this.targetDelegate = targetDelegate ?? throw new ArgumentNullException(nameof(targetDelegate));
            this.fastArity = fastArity;
            DeclaredArity = fastArity == 255 ? (short)-1 : fastArity;
            Upvalues = upvalues;
            FuncName = funcName;
        }

        internal static bool MatchesModuleEntry(ScriptDatum target, ScriptContext context, Delegate entry) =>
            target.Reference is ClosureFunction closure && ReferenceEquals(closure.Module, context.Module) &&
            ReferenceEquals(closure.Domain, context.Domain) && ReferenceEquals(closure.targetDelegate, entry);

        // The call site emits this exact signature's argument and result checks itself.
        // A view from another domain or another contract must retain its own checks.
        internal static ScriptDatum GetCheckedTarget(ScriptDatum value, ScriptContext context, ScriptFunctionDelegate entry) =>
            value.Reference is ClosureFunction closure && ReferenceEquals(closure.Domain, context.Domain) &&
            ReferenceEquals(closure.targetDelegate, entry) ? closure.Upvalues[0].Value : value;

        internal override ScriptDatum Invoke(ScriptContext ctx, Span<ScriptDatum> args)
        {
            return InvokeSpan(ctx, args);
        }

        internal override ScriptDatum Invoke(ScriptContext ctx)
        {
            return Invoke0(ctx);
        }

        internal override ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1)
        {
            return Invoke1(ctx, arg1);
        }

        internal override ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2)
        {
            return Invoke2(ctx, arg1, arg2);
        }

        internal override ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3)
        {
            return Invoke3(ctx, arg1, arg2, arg3);
        }

        internal override ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4)
        {
            return Invoke4(ctx, arg1, arg2, arg3, arg4);
        }

        internal override ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5)
        {
            return Invoke5(ctx, arg1, arg2, arg3, arg4, arg5);
        }

        internal override ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5, ScriptDatum arg6)
        {
            return Invoke6(ctx, arg1, arg2, arg3, arg4, arg5, arg6);
        }

        internal override ScriptDatum Invoke(ScriptContext ctx, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5, ScriptDatum arg6, ScriptDatum arg7)
        {
            return Invoke7(ctx, arg1, arg2, arg3, arg4, arg5, arg6, arg7);
        }

        internal ScriptDatum Invoke0(ScriptContext ctx)
        {
            var frame = ctx.EnterClosure(this);
            ScriptDatum result;
            try
            {
                result = fastArity switch
                {
                    0 => ((ScriptFunctionDelegate0)targetDelegate).Invoke(ctx),
                    1 => ((ScriptFunctionDelegate1)targetDelegate).Invoke(ctx, ScriptDatum.Null),
                    2 => ((ScriptFunctionDelegate2)targetDelegate).Invoke(ctx, ScriptDatum.Null, ScriptDatum.Null),
                    3 => ((ScriptFunctionDelegate3)targetDelegate).Invoke(ctx, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    4 => ((ScriptFunctionDelegate4)targetDelegate).Invoke(ctx, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    5 => ((ScriptFunctionDelegate5)targetDelegate).Invoke(ctx, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    6 => ((ScriptFunctionDelegate6)targetDelegate).Invoke(ctx, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    7 => ((ScriptFunctionDelegate7)targetDelegate).Invoke(ctx, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    _ => ((ScriptFunctionDelegate)targetDelegate).Invoke(ctx, ReadOnlySpan<ScriptDatum>.Empty)
                };
            }
            catch
            {
                CallFrameOps.Abort(ctx, frame);
                throw;
            }
            ctx.LeaveFrame(frame);
            return result;
        }

        internal ScriptDatum Invoke1(ScriptContext ctx, ScriptDatum arg0)
        {
            var frame = ctx.EnterClosure(this);
            ScriptDatum result;
            try
            {
                result = fastArity switch
                {
                    0 => ((ScriptFunctionDelegate0)targetDelegate).Invoke(ctx),
                    1 => ((ScriptFunctionDelegate1)targetDelegate).Invoke(ctx, arg0),
                    2 => ((ScriptFunctionDelegate2)targetDelegate).Invoke(ctx, arg0, ScriptDatum.Null),
                    3 => ((ScriptFunctionDelegate3)targetDelegate).Invoke(ctx, arg0, ScriptDatum.Null, ScriptDatum.Null),
                    4 => ((ScriptFunctionDelegate4)targetDelegate).Invoke(ctx, arg0, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    5 => ((ScriptFunctionDelegate5)targetDelegate).Invoke(ctx, arg0, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    6 => ((ScriptFunctionDelegate6)targetDelegate).Invoke(ctx, arg0, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    7 => ((ScriptFunctionDelegate7)targetDelegate).Invoke(ctx, arg0, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    _ => InvokeGeneric(ctx, arg0)
                };
            }
            catch
            {
                CallFrameOps.Abort(ctx, frame);
                throw;
            }
            ctx.LeaveFrame(frame);
            return result;
        }

        internal ScriptDatum Invoke2(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1)
        {
            var frame = ctx.EnterClosure(this);
            ScriptDatum result;
            try
            {
                result = fastArity switch
                {
                    0 => ((ScriptFunctionDelegate0)targetDelegate).Invoke(ctx),
                    1 => ((ScriptFunctionDelegate1)targetDelegate).Invoke(ctx, arg0),
                    2 => ((ScriptFunctionDelegate2)targetDelegate).Invoke(ctx, arg0, arg1),
                    3 => ((ScriptFunctionDelegate3)targetDelegate).Invoke(ctx, arg0, arg1, ScriptDatum.Null),
                    4 => ((ScriptFunctionDelegate4)targetDelegate).Invoke(ctx, arg0, arg1, ScriptDatum.Null, ScriptDatum.Null),
                    5 => ((ScriptFunctionDelegate5)targetDelegate).Invoke(ctx, arg0, arg1, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    6 => ((ScriptFunctionDelegate6)targetDelegate).Invoke(ctx, arg0, arg1, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    7 => ((ScriptFunctionDelegate7)targetDelegate).Invoke(ctx, arg0, arg1, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    _ => InvokeGeneric(ctx, arg0, arg1)
                };
            }
            catch
            {
                CallFrameOps.Abort(ctx, frame);
                throw;
            }
            ctx.LeaveFrame(frame);
            return result;
        }

        internal ScriptDatum Invoke3(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2)
        {
            var frame = ctx.EnterClosure(this);
            ScriptDatum result;
            try
            {
                result = fastArity switch
                {
                    0 => ((ScriptFunctionDelegate0)targetDelegate).Invoke(ctx),
                    1 => ((ScriptFunctionDelegate1)targetDelegate).Invoke(ctx, arg0),
                    2 => ((ScriptFunctionDelegate2)targetDelegate).Invoke(ctx, arg0, arg1),
                    3 => ((ScriptFunctionDelegate3)targetDelegate).Invoke(ctx, arg0, arg1, arg2),
                    4 => ((ScriptFunctionDelegate4)targetDelegate).Invoke(ctx, arg0, arg1, arg2, ScriptDatum.Null),
                    5 => ((ScriptFunctionDelegate5)targetDelegate).Invoke(ctx, arg0, arg1, arg2, ScriptDatum.Null, ScriptDatum.Null),
                    6 => ((ScriptFunctionDelegate6)targetDelegate).Invoke(ctx, arg0, arg1, arg2, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    7 => ((ScriptFunctionDelegate7)targetDelegate).Invoke(ctx, arg0, arg1, arg2, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    _ => InvokeGeneric(ctx, arg0, arg1, arg2)
                };
            }
            catch
            {
                CallFrameOps.Abort(ctx, frame);
                throw;
            }
            ctx.LeaveFrame(frame);
            return result;
        }

        internal ScriptDatum Invoke4(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3)
        {
            var frame = ctx.EnterClosure(this);
            ScriptDatum result;
            try
            {
                result = fastArity switch
                {
                    0 => ((ScriptFunctionDelegate0)targetDelegate).Invoke(ctx),
                    1 => ((ScriptFunctionDelegate1)targetDelegate).Invoke(ctx, arg0),
                    2 => ((ScriptFunctionDelegate2)targetDelegate).Invoke(ctx, arg0, arg1),
                    3 => ((ScriptFunctionDelegate3)targetDelegate).Invoke(ctx, arg0, arg1, arg2),
                    4 => ((ScriptFunctionDelegate4)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3),
                    5 => ((ScriptFunctionDelegate5)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, ScriptDatum.Null),
                    6 => ((ScriptFunctionDelegate6)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, ScriptDatum.Null, ScriptDatum.Null),
                    7 => ((ScriptFunctionDelegate7)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, ScriptDatum.Null, ScriptDatum.Null, ScriptDatum.Null),
                    _ => InvokeGeneric(ctx, arg0, arg1, arg2, arg3)
                };
            }
            catch
            {
                CallFrameOps.Abort(ctx, frame);
                throw;
            }
            ctx.LeaveFrame(frame);
            return result;
        }

        internal ScriptDatum Invoke5(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4)
        {
            var frame = ctx.EnterClosure(this);
            ScriptDatum result;
            try
            {
                result = fastArity switch
                {
                    0 => ((ScriptFunctionDelegate0)targetDelegate).Invoke(ctx),
                    1 => ((ScriptFunctionDelegate1)targetDelegate).Invoke(ctx, arg0),
                    2 => ((ScriptFunctionDelegate2)targetDelegate).Invoke(ctx, arg0, arg1),
                    3 => ((ScriptFunctionDelegate3)targetDelegate).Invoke(ctx, arg0, arg1, arg2),
                    4 => ((ScriptFunctionDelegate4)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3),
                    5 => ((ScriptFunctionDelegate5)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, arg4),
                    6 => ((ScriptFunctionDelegate6)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, arg4, ScriptDatum.Null),
                    7 => ((ScriptFunctionDelegate7)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, arg4, ScriptDatum.Null, ScriptDatum.Null),
                    _ => InvokeGeneric(ctx, arg0, arg1, arg2, arg3, arg4)
                };
            }
            catch
            {
                CallFrameOps.Abort(ctx, frame);
                throw;
            }
            ctx.LeaveFrame(frame);
            return result;
        }

        internal ScriptDatum Invoke6(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5)
        {
            var frame = ctx.EnterClosure(this);
            ScriptDatum result;
            try
            {
                result = fastArity switch
                {
                    0 => ((ScriptFunctionDelegate0)targetDelegate).Invoke(ctx),
                    1 => ((ScriptFunctionDelegate1)targetDelegate).Invoke(ctx, arg0),
                    2 => ((ScriptFunctionDelegate2)targetDelegate).Invoke(ctx, arg0, arg1),
                    3 => ((ScriptFunctionDelegate3)targetDelegate).Invoke(ctx, arg0, arg1, arg2),
                    4 => ((ScriptFunctionDelegate4)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3),
                    5 => ((ScriptFunctionDelegate5)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, arg4),
                    6 => ((ScriptFunctionDelegate6)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, arg4, arg5),
                    7 => ((ScriptFunctionDelegate7)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, arg4, arg5, ScriptDatum.Null),
                    _ => InvokeGeneric(ctx, arg0, arg1, arg2, arg3, arg4, arg5)
                };
            }
            catch
            {
                CallFrameOps.Abort(ctx, frame);
                throw;
            }
            ctx.LeaveFrame(frame);
            return result;
        }

        internal ScriptDatum Invoke7(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5, ScriptDatum arg6)
        {
            var frame = ctx.EnterClosure(this);
            ScriptDatum result;
            try
            {
                result = fastArity switch
                {
                    0 => ((ScriptFunctionDelegate0)targetDelegate).Invoke(ctx),
                    1 => ((ScriptFunctionDelegate1)targetDelegate).Invoke(ctx, arg0),
                    2 => ((ScriptFunctionDelegate2)targetDelegate).Invoke(ctx, arg0, arg1),
                    3 => ((ScriptFunctionDelegate3)targetDelegate).Invoke(ctx, arg0, arg1, arg2),
                    4 => ((ScriptFunctionDelegate4)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3),
                    5 => ((ScriptFunctionDelegate5)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, arg4),
                    6 => ((ScriptFunctionDelegate6)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, arg4, arg5),
                    7 => ((ScriptFunctionDelegate7)targetDelegate).Invoke(ctx, arg0, arg1, arg2, arg3, arg4, arg5, arg6),
                    _ => InvokeGeneric(ctx, arg0, arg1, arg2, arg3, arg4, arg5, arg6)
                };
            }
            catch
            {
                CallFrameOps.Abort(ctx, frame);
                throw;
            }
            ctx.LeaveFrame(frame);
            return result;
        }

        /// <summary>
        /// Invokes the closure from CLR code using an active script context and wraps script
        /// stack information on failure. The context must not cross a deferred or asynchronous boundary.
        /// </summary>
        public ScriptDatum InvokeClr(ScriptContext ctx, params ReadOnlySpan<ScriptDatum> args)
        {
            if (ChecksArgumentCount || !ctx.TryEnterRoot(this))
                return InvokeClrCore(ctx, args, rootAlreadyEntered: false);

            var state = ctx.UserState;
            try { return InvokeClrCore(ctx, args, rootAlreadyEntered: true); }
            finally { ctx.LeaveRoot(state); }
        }

        internal ScriptDatum InvokeClrCore(ScriptContext ctx, ReadOnlySpan<ScriptDatum> args, bool rootAlreadyEntered)
        {
            try
            {
                TypeCheckOps.CheckArguments(args, ctx);
                if (!rootAlreadyEntered) return TypeCheckOps.CheckVisible(InvokeSpan(ctx, args), ctx);
                var result = InvokeTarget(ctx, args);
                ctx.Location = 0;
                return TypeCheckOps.CheckVisible(result, ctx);
            }
            catch (Exception ex)
            {
                var stackTrace = RuntimeExceptionStackAnalyzer.MergeNativeFrames(
                    ex,
                    ctx.TakeExceptionStack());
                if (ctx.Next != null)
                {
                    ctx.Next.ReleaseLinked();
                }
                if (ex is AuroraRuntimeException auroraRuntimeException)
                {
                    auroraRuntimeException.StackTrace ??= stackTrace;
                    throw;
                }
                throw new AuroraRuntimeException(ex, stackTrace);
            }
        }

        /// <summary>
        /// Invokes the closure from a new root context. Use this overload when the invocation
        /// is deferred, asynchronous, or otherwise outlives the active script call stack.
        /// </summary>
        public ScriptDatum InvokeClrDetached(params ReadOnlySpan<ScriptDatum> args)
        {
            return InvokeClrDetached(Domain.UserState, args);
        }

        /// <summary>
        /// Invokes the closure from a new root context with the specified user state. Use this
        /// overload when the invocation outlives the active script call stack.
        /// </summary>
        public ScriptDatum InvokeClrDetached(object userState, params ReadOnlySpan<ScriptDatum> args) =>
            Domain.Invoke(Module, this, userState, args);

        /// <summary>
        /// Invokes a cached context-aware native callable from a detached root.
        /// Returns false when the closure has no exactly matching native target,
        /// allowing the caller to preserve the ordinary dynamic ABI.
        /// </summary>
        internal bool TryInvokeNativeDetached<T1, T2>(
            object userState,
            T1 argument1,
            T2 argument2)
        {
            if (NativeTarget is not Action<ScriptContext, T1, T2> target)
            {
                return false;
            }

            var context = ScriptContextPool.Rent(Domain, userState, Module, this);
            try
            {
                target(context, argument1, argument2);
                return true;
            }
            catch
            {
                CallFrameOps.Abort(context, 0);
                throw;
            }
            finally
            {
                context.Release();
            }
        }

        private ScriptDatum InvokeSpan(ScriptContext ctx, ReadOnlySpan<ScriptDatum> args)
        {
            var frame = ctx.EnterClosure(this);
            ScriptDatum result;
            try
            {
                result = InvokeTarget(ctx, args);
            }
            catch
            {
                CallFrameOps.Abort(ctx, frame);
                throw;
            }
            ctx.LeaveFrame(frame);
            return result;
        }

        // Shared by unrelated exports. The first calls need not represent the steady-state mix.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private ScriptDatum InvokeTarget(ScriptContext ctx, ReadOnlySpan<ScriptDatum> args)
        {
            // Span delegates receive the original length, including surplus arguments.
            if (fastArity > args.Length && fastArity <= 7)
                return InvokeWithMissingArguments(ctx, args);

            return fastArity switch
            {
                0 => ((ScriptFunctionDelegate0)targetDelegate).Invoke(ctx),
                1 => ((ScriptFunctionDelegate1)targetDelegate).Invoke(ctx, args[0]),
                2 => ((ScriptFunctionDelegate2)targetDelegate).Invoke(ctx, args[0], args[1]),
                3 => ((ScriptFunctionDelegate3)targetDelegate).Invoke(ctx, args[0], args[1], args[2]),
                4 => ((ScriptFunctionDelegate4)targetDelegate).Invoke(ctx, args[0], args[1], args[2], args[3]),
                5 => ((ScriptFunctionDelegate5)targetDelegate).Invoke(ctx, args[0], args[1], args[2], args[3], args[4]),
                6 => ((ScriptFunctionDelegate6)targetDelegate).Invoke(ctx, args[0], args[1], args[2], args[3], args[4], args[5]),
                7 => ((ScriptFunctionDelegate7)targetDelegate).Invoke(ctx, args[0], args[1], args[2], args[3], args[4], args[5], args[6]),
                _ => ((ScriptFunctionDelegate)targetDelegate).Invoke(ctx, args)
            };
        }

        // At least the last argument is missing. Keep padding out of the full-arity path.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private ScriptDatum InvokeWithMissingArguments(ScriptContext ctx, ReadOnlySpan<ScriptDatum> args) =>
            fastArity switch
            {
                1 => ((ScriptFunctionDelegate1)targetDelegate).Invoke(ctx, ScriptDatum.Null),
                2 => ((ScriptFunctionDelegate2)targetDelegate).Invoke(ctx, GetArg(args, 0), ScriptDatum.Null),
                3 => ((ScriptFunctionDelegate3)targetDelegate).Invoke(ctx, GetArg(args, 0), GetArg(args, 1), ScriptDatum.Null),
                4 => ((ScriptFunctionDelegate4)targetDelegate).Invoke(ctx, GetArg(args, 0), GetArg(args, 1), GetArg(args, 2), ScriptDatum.Null),
                5 => ((ScriptFunctionDelegate5)targetDelegate).Invoke(ctx, GetArg(args, 0), GetArg(args, 1), GetArg(args, 2), GetArg(args, 3), ScriptDatum.Null),
                6 => ((ScriptFunctionDelegate6)targetDelegate).Invoke(ctx, GetArg(args, 0), GetArg(args, 1), GetArg(args, 2), GetArg(args, 3), GetArg(args, 4), ScriptDatum.Null),
                7 => ((ScriptFunctionDelegate7)targetDelegate).Invoke(ctx, GetArg(args, 0), GetArg(args, 1), GetArg(args, 2), GetArg(args, 3), GetArg(args, 4), GetArg(args, 5), ScriptDatum.Null),
                _ => throw new InvalidOperationException()
            };

        private static ScriptDatum GetArg(ReadOnlySpan<ScriptDatum> args, int index) =>
            (uint)index < (uint)args.Length ? args[index] : ScriptDatum.Null;

        private ScriptDatum InvokeGeneric(ScriptContext context, ScriptDatum arg0)
        {
            DatumBuffer1 args = default;
            args[0] = arg0;
            return ((ScriptFunctionDelegate)targetDelegate).Invoke(context, args);
        }

        private ScriptDatum InvokeGeneric(ScriptContext context, ScriptDatum arg0, ScriptDatum arg1)
        {
            DatumBuffer2 args = default;
            args[0] = arg0;
            args[1] = arg1;
            return ((ScriptFunctionDelegate)targetDelegate).Invoke(context, args);
        }

        private ScriptDatum InvokeGeneric(ScriptContext context, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2)
        {
            DatumBuffer3 args = default;
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            return ((ScriptFunctionDelegate)targetDelegate).Invoke(context, args);
        }

        private ScriptDatum InvokeGeneric(ScriptContext context, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3)
        {
            DatumBuffer4 args = default;
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            args[3] = arg3;
            return ((ScriptFunctionDelegate)targetDelegate).Invoke(context, args);
        }

        private ScriptDatum InvokeGeneric(ScriptContext context, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4)
        {
            DatumBuffer5 args = default;
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            args[3] = arg3;
            args[4] = arg4;
            return ((ScriptFunctionDelegate)targetDelegate).Invoke(context, args);
        }

        private ScriptDatum InvokeGeneric(ScriptContext context, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5)
        {
            DatumBuffer6 args = default;
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            args[3] = arg3;
            args[4] = arg4;
            args[5] = arg5;
            return ((ScriptFunctionDelegate)targetDelegate).Invoke(context, args);
        }

        private ScriptDatum InvokeGeneric(ScriptContext context, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5, ScriptDatum arg6)
        {
            DatumBuffer7 args = default;
            args[0] = arg0;
            args[1] = arg1;
            args[2] = arg2;
            args[3] = arg3;
            args[4] = arg4;
            args[5] = arg5;
            args[6] = arg6;
            return ((ScriptFunctionDelegate)targetDelegate).Invoke(context, args);
        }

        /// <summary>Returns a readable function name for diagnostics.</summary>
        public override string ToString()
        {
            return $"<function {(string.IsNullOrEmpty(FuncName) ? "anonymous" : FuncName)}>";
        }
    }
}
