using AuroraScript.Core;
using AuroraScript.Runtime.Pool;
using AuroraScript.Runtime.Types;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime
{
    /// <summary>
    /// A delegate representing a native or script-based function that can be invoked within the AuroraScript runtime.
    /// </summary>
    /// <param name="ctx">The execution context for the function call.</param>
    /// <param name="args">The arguments passed to the function.</param>
    /// <returns>A <see cref="ScriptDatum"/> representing the result of the function execution.</returns>
    public delegate ScriptDatum ScriptFunctionDelegate(ScriptContext ctx, ReadOnlySpan<ScriptDatum> args);

    /// <summary>
    /// Represents a compiled script function that accepts no explicit arguments.
    /// </summary>
    /// <param name="ctx">The execution context for the function call.</param>
    /// <returns>A <see cref="ScriptDatum"/> representing the result of the function execution.</returns>
    public delegate ScriptDatum ScriptFunctionDelegate0(ScriptContext ctx);

    /// <summary>
    /// Represents a compiled script function that accepts one explicit argument.
    /// </summary>
    /// <param name="ctx">The execution context for the function call.</param>
    /// <param name="arg0">The first script argument.</param>
    /// <returns>A <see cref="ScriptDatum"/> representing the result of the function execution.</returns>
    public delegate ScriptDatum ScriptFunctionDelegate1(ScriptContext ctx, ScriptDatum arg0);

    /// <summary>
    /// Represents a compiled script function that accepts two explicit arguments.
    /// </summary>
    public delegate ScriptDatum ScriptFunctionDelegate2(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1);

    /// <summary>
    /// Represents a compiled script function that accepts three explicit arguments.
    /// </summary>
    public delegate ScriptDatum ScriptFunctionDelegate3(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2);

    /// <summary>
    /// Represents a compiled script function that accepts four explicit arguments.
    /// </summary>
    public delegate ScriptDatum ScriptFunctionDelegate4(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3);

    /// <summary>
    /// Represents a compiled script function that accepts five explicit arguments.
    /// </summary>
    public delegate ScriptDatum ScriptFunctionDelegate5(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4);

    /// <summary>
    /// Represents a compiled script function that accepts six explicit arguments.
    /// </summary>
    public delegate ScriptDatum ScriptFunctionDelegate6(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5);

    /// <summary>
    /// Represents a compiled script function that accepts seven explicit arguments.
    /// </summary>
    public delegate ScriptDatum ScriptFunctionDelegate7(ScriptContext ctx, ScriptDatum arg0, ScriptDatum arg1, ScriptDatum arg2, ScriptDatum arg3, ScriptDatum arg4, ScriptDatum arg5, ScriptDatum arg6);

    /// <summary>
    /// Represents the execution context for AuroraScript.
    /// This object maintains the state for a specific function execution, including 
    /// references to the domain, global variables, current module, and captured upvalues.
    /// It is passed to every compiled script function to provide access to the runtime environment.
    /// </summary>
    public class ScriptContext
    {
        // Bound idle storage after deep recursion, including the optional state history.
        private const int MaxCachedFrames = 1024;
        private CallFrame[] _frames;
        private int _frameCount; // Negative after Release, zero for an active root.
        private StateChange[] _stateChanges;
        private int _stateChangeCount;
        private AuroraStackTrace[] _exceptionStack;

        /// <summary> The script domain associated with this context. </summary>
        public ScriptDomain Domain;

        /// <summary> The engine instance that is executing the script. </summary>
        public AuroraEngine Engine;

        /// <summary> The global variables and functions available in this context. </summary>
        public ScriptGlobal Global;

        /// <summary> The current script module being executed. </summary>
        public ScriptModule Module;

        private object _userState;

        /// <summary>The current script object or registered NativeType instance, if any.</summary>
        public object UserState
        {
            get => _userState;
            set
            {
                EnsureActive();
                var validated = Engine.ValidateUserState(value);
                if (_frameCount > 0 && !ReferenceEquals(validated, _userState))
                    SaveState();
                _userState = validated;
            }
        }

        // Frames inherit user state. Save it only on the first write at a given depth.
        private readonly struct StateChange(object state, int depth)
        {
            public readonly object State = state;
            public readonly int Depth = depth;
        }

        private void SaveState()
        {
            int count = _stateChangeCount;
            if (count > 0 && _stateChanges[count - 1].Depth == _frameCount) return;
            if (_stateChanges == null || count == _stateChanges.Length)
                Array.Resize(ref _stateChanges, count == 0 ? 2 : count * 2);
            _stateChanges[count] = new StateChange(_userState, _frameCount);
            _stateChangeCount = count + 1;
        }

        /// <summary> An array of captured values (upvalues) available to the current function. </summary>
        internal Upvalue[] Upvalues;

        /// <summary> The closure function that is the target of this execution context. </summary>
        public ClosureFunction Target;

        /// <summary> The next context in a linked list or stack of execution contexts (e.g., for call frames). </summary>
        public ScriptContext Next;

        /// <summary> The previous context in a linked list or stack of execution contexts (e.g., for call frames). </summary>
        public ScriptContext Previous;
        internal ScriptContext PoolNext;
        /// <summary> The current execution location or instruction pointer within the code. </summary>
        public Int64 Location;

        /// <summary>
        /// Initializes a new instance of the <see cref="ScriptContext"/> class with detailed execution parameters.
        /// </summary>
        internal ScriptContext(ScriptDomain domain, object validatedState, ScriptModule module, ClosureFunction closure = null)
        {
            Reset(domain, validatedState, module, closure);
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ScriptContext"/> class for a specific domain.
        /// </summary>
        public ScriptContext(ScriptDomain domain)
        {
            Reset(domain, domain.UserState, null, null);
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ScriptContext"/> class for a domain and specific user state.
        /// </summary>
        public ScriptContext(ScriptDomain domain, object userState)
        {
            Reset(domain, domain.Engine.ValidateUserState(userState), null, null);
        }

        /// <summary>
        /// Creates a new child execution context with a specific module and optional closure.
        /// Sets the <see cref="Next"/> pointer to the newly created context.
        /// </summary>
        public ScriptContext With(ScriptModule module, ClosureFunction closure = null) =>
            With(module, closure, UserState);

        /// <summary>
        /// Creates a new child execution context for the specified closure function.
        /// Automatically resolves the module from the closure.
        /// </summary>
        public ScriptContext With(ClosureFunction closure) => With(closure.Module, closure, UserState);

        /// <summary>
        /// Creates a new child execution context with a specific module, closure, and user state.
        /// </summary>
        public ScriptContext With(ScriptModule module, ClosureFunction closure, object userState)
        {
            // Reject an expired caller before it can rent itself as its own child.
            EnsureActive();
            var next = ScriptContextPool.Rent(Domain, userState ?? UserState, module, closure);
            Next = next;
            next.Previous = this;
            return next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Reset(ScriptDomain domain, object validatedState, ScriptModule module, ClosureFunction closure)
        {
            Domain = domain;
            Engine = domain.Engine;
            Global = domain.Global;
            _userState = validatedState;
            Module = module;
            Target = closure;
            Upvalues = closure?.Upvalues;
            // Release clears private storage. Public links can still be written by a stale caller.
            Next = null;
            Previous = null;
            Location = 0;
            _frameCount = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryEnterRoot(ClosureFunction closure)
        {
            // An idle, caller-owned context has only user state to restore.
            if (_frameCount != 0 || Target != null || Module != null || Location != 0 ||
                Upvalues != null || Previous != null || Next != null)
                return false;

            Module = closure.Module;
            Target = closure;
            Upvalues = closure.Upvalues;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void LeaveRoot(object userState)
        {
            if (_frameCount != 0 || Next != null) LeaveFrame(0);
            ClearClosure();
            Location = 0;
            _userState = userState;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ClearClosure()
        {
            Module = null;
            Target = null;
            Upvalues = null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int EnterClosure(ClosureFunction closure)
        {
            ArgumentNullException.ThrowIfNull(closure);
            EnsureActive();
            var restoreDepth = PushCurrentFrame();
            // Calls in the same module often share both references. Avoid redundant GC write barriers.
            if (!ReferenceEquals(Module, closure.Module)) Module = closure.Module;
            Target = closure;
            if (!ReferenceEquals(Upvalues, closure.Upvalues)) Upvalues = closure.Upvalues;
            Location = 0;
            return restoreDepth;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int EnterModule(ScriptModule module)
        {
            EnsureActive();
            var restoreDepth = PushCurrentFrame();
            Module = module;
            Target = null;
            Upvalues = null;
            Location = 0;
            return restoreDepth;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void LeaveFrame(int restoreDepth)
        {
            if (restoreDepth < 0 || restoreDepth > _frameCount)
            {
                throw new InvalidOperationException("Invalid script call frame depth.");
            }

            // Preserve the cleanup contract of the former child-context call path
            // for compatibility code that still creates linked contexts with With().
            if (Next != null)
            {
                Next.ReleaseLinked();
            }

            while (_frameCount > restoreDepth) PopFrame();
        }

        // The checked view supplies a target and a signature. The original callable
        // must see the same caller module, captures and user state as a direct call.
        internal ScriptDatum TakeCallableTarget()
        {
            var target = Upvalues[0].Value;
            PopFrame();
            return target;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PopFrame()
        {
            if (_stateChangeCount > 0 && _stateChanges[_stateChangeCount - 1].Depth == _frameCount)
            {
                ref var change = ref _stateChanges[--_stateChangeCount];
                _userState = change.State;
                change = default;
            }
            ref var frame = ref _frames[--_frameCount];
            if (frame.Target == null && frame.Module == null && frame.Upvalues == null)
                ClearClosure();
            else
            {
                if (!ReferenceEquals(Module, frame.Module)) Module = frame.Module;
                Target = frame.Target;
                if (!ReferenceEquals(Upvalues, frame.Upvalues)) Upvalues = frame.Upvalues;
            }
            Location = frame.Location;
            frame = default;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void CaptureExceptionStack()
        {
            // An expired Abort must not leave a snapshot for the next renter.
            EnsureActive();
            _exceptionStack ??= SnapshotActiveFrames();
        }

        internal AuroraStackTrace[] TakeExceptionStack() => DetachExceptionStack() ?? SnapshotActiveFrames();

        internal AuroraStackTrace[] DetachExceptionStack()
        {
            var trace = _exceptionStack;
            _exceptionStack = null;
            return trace;
        }

        internal void ClearExceptionStack()
        {
            _exceptionStack = null;
        }

        // A catch containing a bare throw keeps its own reference while nested calls use this context.
        internal AuroraStackTrace[] PeekExceptionStack() => _exceptionStack ??= SnapshotActiveFrames();

        internal void RestoreExceptionStack(AuroraStackTrace[] trace) => _exceptionStack = trace;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int PushCurrentFrame()
        {
            var frames = _frames;
            var depth = _frameCount;
            if (frames == null || (uint)depth >= (uint)frames.Length) frames = GrowFrames();
            frames[depth] = new CallFrame(Module, Target, Upvalues, Location);
            _frameCount = depth + 1;
            return depth;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private CallFrame[] GrowFrames()
        {
            Array.Resize(ref _frames, _frames == null ? 4 : _frames.Length * 2);
            return _frames;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void EnsureActive()
        {
            if (_frameCount < 0)
            {
                throw new InvalidOperationException(
                    "The ScriptContext is no longer active. Use ClosureFunction.InvokeClrDetached for deferred or asynchronous callbacks.");
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Release()
        {
            int count = _frameCount;
            if (count < 0) return;
            _frameCount = -1;
            if (Next != null || Previous != null) Unlink();
            Location = 0;
            if (_frames is { Length: > MaxCachedFrames } || count != 0) ClearFrames(count);

            // A thread can outlive every domain it has run. Only empty storage may survive.
            Domain = null;
            Engine = null;
            Global = null;
            ClearClosure();
            _userState = null;
            _exceptionStack = null;
            ScriptContextPool.Return(this);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Unlink()
        {
            if (Next != null) Next.ReleaseLinked();
            var prev = Previous;
            if (prev != null)
            {
                prev.Next = null;
                Previous = null;
            }
            Next = null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ClearFrames(int count)
        {
            if (_stateChanges is { Length: > MaxCachedFrames }) _stateChanges = null;
            else if (_stateChangeCount != 0) Array.Clear(_stateChanges, 0, _stateChangeCount);
            _stateChangeCount = 0;
            if (_frames.Length > MaxCachedFrames) _frames = null;
            else Array.Clear(_frames, 0, count);
        }

        internal void ReleaseLinked()
        {
            var current = this;
            while (current != null)
            {
                var next = current.Next;
                current.Next = null;

                if (ReferenceEquals(current, next))
                {
                    next = null;
                }
                else if (next != null)
                {
                    next.Previous = null;
                }

                current.Release();
                current = next;
            }
        }



        /// <summary>
        /// Retrieves the current call stack by traversing the chain of previous execution contexts.
        /// </summary>
        /// <returns>An array of <see cref="AuroraStackTrace"/> representing the call stack.</returns>
        public AuroraStackTrace[] CallStack()
        {
            if (_frameCount > 0)
            {
                return SnapshotActiveFrames();
            }

            var count = 0;
            for (var context = this; context != null; context = context.Previous)
            {
                if (context.Location > 0) count++;
            }
            if (count == 0) return Array.Empty<AuroraStackTrace>();

            var result = new AuroraStackTrace[count];
            var index = 0;
            for (var context = this; context != null; context = context.Previous)
            {
                if (TryCreateTrace(context.Location, context.Target?.FuncName, out var trace))
                {
                    result[index++] = trace;
                }
            }
            return TrimTrace(result, index);
        }


        /// <summary>
        /// Retrieves the stack trace by traversing the chain of next execution contexts.
        /// Useful for capturing the stack at the point of an exception.
        /// </summary>
        /// <returns>A list of <see cref="AuroraStackTrace"/> representing the stack trace, in reverse order (most recent first).</returns>
        public List<AuroraStackTrace> StackTrace()
        {
            if (_exceptionStack != null)
            {
                return new List<AuroraStackTrace>(_exceptionStack);
            }

            // An unframed root still contributes its current location.
            if (_frameCount > 0 || (Target != null && Previous == null))
            {
                return new List<AuroraStackTrace>(SnapshotActiveFrames());
            }

            List<AuroraStackTrace> stackTraces = new List<AuroraStackTrace>();
            var c = this.Next;
            while (c != null)
            {
                if (c.Location > 0)
                {
                    UnionNumber m = new UnionNumber(c.Location);
                    if (Global.sourcePathHash.TryGetValue(m.Int32ValueH, out var moduleMeta))
                    {
                        stackTraces.Add(new AuroraStackTrace(moduleMeta.Source.ModulePath, c.Target?.FuncName, m.Int32ValueL));
                    }
                }
                c = c.Next;
            }
            stackTraces.Reverse();
            return stackTraces;
        }

        private AuroraStackTrace[] SnapshotActiveFrames()
        {
            var count = Location > 0 ? 1 : 0;
            for (var i = _frameCount - 1; i >= 0; i--)
            {
                if (_frames[i].Location > 0) count++;
            }
            if (count == 0) return Array.Empty<AuroraStackTrace>();

            var result = new AuroraStackTrace[count];
            var index = 0;
            if (TryCreateTrace(Location, Target?.FuncName, out var current))
            {
                result[index++] = current;
            }
            for (var i = _frameCount - 1; i >= 0; i--)
            {
                ref readonly var frame = ref _frames[i];
                if (TryCreateTrace(frame.Location, frame.Target?.FuncName, out var trace))
                {
                    result[index++] = trace;
                }
            }
            return TrimTrace(result, index);
        }

        private bool TryCreateTrace(long location, string name, out AuroraStackTrace trace)
        {
            if (location > 0)
            {
                UnionNumber encoded = new UnionNumber(location);
                if (Global.sourcePathHash.TryGetValue(encoded.Int32ValueH, out var moduleMeta))
                {
                    trace = new AuroraStackTrace(moduleMeta.Source.ModulePath, name, encoded.Int32ValueL);
                    return true;
                }
            }

            trace = null;
            return false;
        }

        private static AuroraStackTrace[] TrimTrace(AuroraStackTrace[] trace, int count)
        {
            if (count == trace.Length) return trace;
            if (count == 0) return Array.Empty<AuroraStackTrace>();
            Array.Resize(ref trace, count);
            return trace;
        }

        // Target is publicly writable, so the active captures must be saved independently.
        private readonly struct CallFrame(ScriptModule module, ClosureFunction target, Upvalue[] upvalues, long location)
        {
            public readonly ScriptModule Module = module;
            public readonly ClosureFunction Target = target;
            public readonly Upvalue[] Upvalues = upvalues;
            public readonly long Location = location;
        }
    }
}
