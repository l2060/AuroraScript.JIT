using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Pool;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Xunit;

namespace AuroraScript.Tests.Runtime;

public sealed class ScriptContextPoolTests
{
    [Fact]
    public void IdleRootsStayOnTheReturningThread()
    {
        using var domain = new AuroraEngine(EngineOptions.Default).CreateEmptyDomain(null);
        var first = ScriptContextPool.Rent(domain, null);
        first.Release();
        ScriptContext? other = null;
        var worker = new Thread(() =>
        {
            other = ScriptContextPool.Rent(domain, null);
            other.Release();
        });
        worker.Start();
        worker.Join();
        Assert.NotSame(first, other);
        var reused = ScriptContextPool.Rent(domain, null);
        try { Assert.Same(first, reused); }
        finally { reused.Release(); }
    }

    [Fact]
    public void ReuseAcrossEnginesClearsFramesAndRejectsExpiredCalls()
    {
        using var workspace = new TestWorkspace();
        var state = new ScriptObject();
        using var first = workspace.CreateEngine().CreateEmptyDomain(null, state);
        using var second = workspace.CreateEngine().CreateEmptyDomain(null);
        var module = first.Global.EnsureModule("FIRST", new ScriptSourceReference(workspace.Root, "first.as"));
        var closure = new ClosureFunction(first, module, _ => ScriptDatum.True, [new Upvalue()]);
        var root = ScriptContextPool.Rent(first, state, module, closure);
        root.EnterClosure(closure);
        root.Location = 123;
        root.CaptureExceptionStack();
        var child = root.With(closure);
        var last = child.With(module, closure, state);
        root.Release();
        foreach (var item in new[] { root, child, last })
        {
            Assert.Null(item.Domain);
            Assert.Null(item.Engine);
            Assert.Null(item.Global);
            Assert.Null(item.UserState);
            Assert.Null(item.Target);
            Assert.Null(item.Upvalues);
            Assert.Null(item.Module);
            Assert.Null(item.Previous);
            Assert.Null(item.Next);
            Assert.Equal(0, item.Location);
        }

        Assert.Throws<InvalidOperationException>(() => root.With(closure));
        Assert.Throws<InvalidOperationException>(() => CallFrameOps.Abort(root, 0));
        Assert.Throws<AuroraRuntimeException>(() => ScriptContextPool.Rent(second, new object()));
        // Even stale writes to the public fields must not leak into a later invocation.
        root.Next = last;
        root.Previous = child;
        root.Location = 456;
        var next = ScriptContextPool.Rent(second, null);
        try
        {
            Assert.Same(root, next);
            Assert.Same(second, next.Domain);
            Assert.Same(second.Global, next.Global);
            Assert.Same(second.Engine, next.Engine);
            Assert.Null(next.PoolNext);
            Assert.Null(next.Next);
            Assert.Null(next.Previous);
            Assert.Equal(0, next.Location);
            Assert.Null(next.UserState);
            Assert.Empty(next.StackTrace());
            var entry = new ScriptModule("SECOND", new ScriptSourceReference(workspace.Root, "second.as"));
            second.Global.RegisterModule(43, entry);
            next.Location = new UnionNumber(43, 18).Int64Value;
            Assert.Equal(18, Assert.Single(next.TakeExceptionStack()).Line);
            Assert.Equal(0, next.EnterModule(null));
        }
        finally { next.Release(); }
    }

    [Fact]
    public void RootReportsItsFrameAndReleasesChildrenOnSuccessAndFailure()
    {
        using var workspace = new TestWorkspace();
        using var domain = workspace.CreateEngine().CreateEmptyDomain(null);
        var module = new ScriptModule("TEST", new ScriptSourceReference(workspace.Root, "test.as"));
        domain.Global.RegisterModule(42, module);
        var fail = false;
        ScriptContext? child = null;
        var target = new ClosureFunction(domain, module, ctx =>
        {
            ctx.Location = new UnionNumber(42, 17).Int64Value;
            Assert.Equal("entry", Assert.Single(ctx.CallStack()).Method);
            Assert.Equal(17, Assert.Single(ctx.StackTrace()).Line);
            child = ctx.With(module);
            if (fail) throw new InvalidOperationException("broken");
            return ScriptDatum.FromNumber(42);
        }, [], "entry");
        module.DefineExport("run", ScriptDatum.FromFunction(target), true, false, false);
        var bound = domain.BindMethod("TEST", "run");
        ScriptAssert.Equal(42, bound.Invoke());
        Assert.Null(child!.Domain);
        fail = true;
        var ex = Assert.Throws<AuroraRuntimeException>(() => bound.Invoke());
        Assert.Contains(ex.StackTrace, f => f.Method == "entry" && f.Line == 17);
        Assert.Null(child!.Domain);
        fail = false;
        ScriptAssert.Equal(42, target.InvokeClrDetached());
    }

    [Fact]
    public void ReentrantCallsUseSeparateRootsAndAllocateNothingAfterWarmup()
    {
        using var workspace = new TestWorkspace();
        var a = new ScriptObject();
        var b = new ScriptObject();
        using var outerDomain = workspace.CreateEngine().CreateEmptyDomain(null, a);
        using var innerDomain = workspace.CreateEngine().CreateEmptyDomain(null, b);
        ScriptContext? active = null;
        var inner = new ClosureFunction(innerDomain, null, ctx =>
        {
            if (ctx == active || ctx.Domain != innerDomain || ctx.UserState != b || ctx.Previous != null)
                throw new InvalidOperationException("Incorrect nested context");
            ctx.With(module: null);
            return ScriptDatum.FromNumber(1);
        }, []);
        var outer = new ClosureFunction(outerDomain, null, ctx =>
        {
            active = ctx;
            var target = ctx.Target;
            var result = inner.InvokeClrDetached();
            if (ctx.Target != target || ctx.Domain != outerDomain || ctx.UserState != a || ctx.Next != null)
                throw new InvalidOperationException("Outer context changed");
            return result;
        }, []);

        for (int i = 0; i < 64; i++) outer.InvokeClrDetached();
        double sum = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) sum += outer.InvokeClrDetached().Number;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(1000, sum);
        Assert.Equal(0, bytes);
    }

    [Fact]
    public void CallerOwnedContextRestoresStateOnReentryAndFailure()
    {
        using var domain = new AuroraEngine(EngineOptions.Default).CreateEmptyDomain(null);
        var original = new ScriptObject();
        var changed = new ScriptObject();
        var context = new ScriptContext(domain, original);
        var inner = new ClosureFunction(domain, null, ctx =>
        {
            Assert.Same(changed, ctx.UserState);
            ctx.UserState = original;
            return ScriptDatum.True;
        }, []);
        var outer = new ClosureFunction(domain, null, ctx =>
        {
            ctx.UserState = changed;
            var saved = ctx.Target;
            ctx.Location = 42;
            inner.InvokeClr(ctx);
            Assert.Same(saved, ctx.Target);
            Assert.Same(changed, ctx.UserState);
            Assert.Equal(42, ctx.Location);
            ctx.With(inner);
            throw new InvalidOperationException("expected failure");
        }, []);

        var error = Assert.Throws<AuroraRuntimeException>(() => outer.InvokeClr(context));
        Assert.Contains("expected failure", error.Message);
        Assert.Same(original, context.UserState);
        Assert.Null(context.Target);
        Assert.Null(context.Upvalues);
        Assert.Null(context.Next);
        Assert.Equal(0, context.Location);
        context.UserState = changed;
        inner.InvokeClr(context);
        Assert.Same(changed, context.UserState);
    }

    [Fact]
    public void SimpleRootDoesNotAllocateAFrameArrayOnFirstCall()
    {
        using var domain = new AuroraEngine(EngineOptions.Default).CreateEmptyDomain(null);
        var target = new ClosureFunction(domain, null, static _ => ScriptDatum.True, []);
        target.InvokeClr(new ScriptContext(domain));
        var context = new ScriptContext(domain);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var result = target.InvokeClr(context);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        ScriptAssert.Equal(true, result);
        Assert.Equal(0, bytes);
    }

    [Fact]
    public void NestedWritesRestoreOnlyTheOriginalStateAtEachChangedDepth()
    {
        using var domain = new AuroraEngine(EngineOptions.Default).CreateEmptyDomain(null);
        var context = new ScriptContext(domain);
        var first = new ScriptObject();
        var second = new ScriptObject();
        var outer = CallFrameOps.EnterModule(context, null);
        context.UserState = second;
        context.UserState = first;
        for (int i = 0; i < 32; i++) CallFrameOps.EnterModule(context, null);
        var middle = CallFrameOps.EnterModule(context, null);
        context.UserState = null;
        Assert.Throws<AuroraRuntimeException>(() => context.UserState = new object());
        var inner = CallFrameOps.EnterModule(context, null);
        context.UserState = second;
        context.UserState = first;
        CallFrameOps.Leave(context, inner);
        Assert.Null(context.UserState);
        CallFrameOps.Abort(context, middle);
        Assert.Same(first, context.UserState);
        CallFrameOps.Leave(context, outer);
        Assert.Null(context.UserState);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            int depth = CallFrameOps.EnterModule(context, null);
            context.UserState = second;
            context.UserState = first;
            CallFrameOps.Leave(context, depth);
        }
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Null(context.UserState);
        Assert.Equal(0, bytes);
    }

    [Fact]
    public void UnwindRestoresCapturesIndependentlyOfPublicTarget()
    {
        using var domain = new AuroraEngine(EngineOptions.Default).CreateEmptyDomain(null);
        var context = new ScriptContext(domain);
        var captured = new ClosureFunction(domain, null, static _ => ScriptDatum.True, [new Upvalue()]);
        var replacement = new ClosureFunction(domain, null, static _ => ScriptDatum.True, []);
        int root = CallFrameOps.EnterClosure(context, captured);
        context.Target = replacement;
        context.Location = 123;
        int caller = CallFrameOps.EnterModule(context, null);
        for (int i = 0; i < 16; i++) CallFrameOps.EnterClosure(context, replacement);
        CallFrameOps.Leave(context, caller);
        Assert.Same(replacement, context.Target);
        Assert.Same(captured.Upvalues, context.Upvalues);
        Assert.Equal(123, context.Location);
        CallFrameOps.Leave(context, root);
        Assert.Null(context.Target);
        Assert.Null(context.Upvalues);
    }

    [Fact]
    public void NestedCallsRestoreTheCallerEvenWhenTheCalleeChangesPublicFields()
    {
        using var domain = new AuroraEngine(EngineOptions.Default).CreateEmptyDomain(null);
        var module = new ScriptModule("TEST", new ScriptSourceReference("mem://test/", "test.as"));
        var ctx = new ScriptContext(domain);
        var target = new ClosureFunction(domain, module, active =>
        {
            Assert.Same(module, active.Module);
            active.Module = null;
            active.Target = null;
            active.Location = 84;
            return ScriptDatum.True;
        }, []);

        var root = CallFrameOps.EnterModule(ctx, module);
        ctx.Location = 42;
        target.Invoke0(ctx);
        Assert.Same(module, ctx.Module);
        Assert.Null(ctx.Target);
        Assert.Null(ctx.Upvalues);
        Assert.Equal(42, ctx.Location);
        CallFrameOps.Leave(ctx, root);
        Assert.Null(ctx.Module);
        Assert.Null(ctx.Target);
        Assert.Null(ctx.Upvalues);
        Assert.Equal(0, ctx.Location);
    }

    [Fact]
    public void DetachedNativeRootPreservesCapturesAndReleasesChildren()
    {
        using var domain = new AuroraEngine(EngineOptions.Default).CreateEmptyDomain(null);
        var state = new ScriptObject();
        var closure = new ClosureFunction(domain, null, static _ => ScriptDatum.Null, [new Upvalue()]);
        ScriptContext? child = null;
        Action<ScriptContext, int, bool> invoke = (ctx, value, fail) =>
        {
            Assert.Equal(42, value);
            Assert.Same(closure, ctx.Target);
            Assert.Same(closure.Upvalues, ctx.Upvalues);
            Assert.Same(state, ctx.UserState);
            child = ctx.With(closure);
            if (fail) throw new InvalidOperationException("native failure");
        };
        closure.SetCachedNativeCallableEntry(invoke, [], true);
        Assert.False(closure.TryInvokeNativeDetached(state, 42, 1));
        Assert.True(closure.TryInvokeNativeDetached(state, 42, false));
        Assert.Null(child!.Domain);
        Assert.Throws<InvalidOperationException>(() => closure.TryInvokeNativeDetached(state, 42, true));
        Assert.Null(child!.Domain);
        Assert.True(closure.TryInvokeNativeDetached(state, 42, false));
    }

    [Fact]
    public void IdleContextsDoNotKeepDomainOrUserStateAlive()
    {
        var (domain, state) = ReturnWithPendingFrame();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(domain.IsAlive);
        Assert.False(state.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Domain, WeakReference State) ReturnWithPendingFrame()
    {
        var state = new ScriptObject();
        using var domain = new AuroraEngine(EngineOptions.Default).CreateEmptyDomain(null);
        var closure = new ClosureFunction(domain, null, _ => ScriptDatum.True, []);
        var ctx = ScriptContextPool.Rent(domain, state, null, closure);
        ctx.EnterModule(null);
        ctx.UserState = null;
        ctx.Release();
        return (new WeakReference(domain), new WeakReference(state));
    }
}
