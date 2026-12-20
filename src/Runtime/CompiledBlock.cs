using AuroraScript.Runtime.Interop;
using AuroraScript.Runtime.Pool;
using AuroraScript.Runtime.Types;
using System;
using System.Threading;
using System.Collections.Generic;

namespace AuroraScript.Runtime
{
    /// <summary>
    /// Represents a compiled lightweight script block.
    /// </summary>
    public sealed class CompiledBlock : IDisposable
    {
        private readonly AuroraEngine _engine;
        private readonly int _parameterCount;
        private ScriptFunctionDelegate _target;
        private ScriptDomain _boundDomain;
        private ImportBinding[] _imports = Array.Empty<ImportBinding>();
        private int[] _dynamicDelegateIds;
        private int _disposed;

        internal CompiledBlock(AuroraEngine engine, ScriptFunctionDelegate target, int[] dynamicDelegateIds, int parameterCount = int.MaxValue)
        {
            _engine = engine;
            _parameterCount = parameterCount;
            _target = target;
            _dynamicDelegateIds = dynamicDelegateIds ?? Array.Empty<int>();
        }

        internal void BindImports(ScriptDomain domain, ImportBinding[] imports)
        {
            _boundDomain = domain;
            _imports = imports;
        }

        internal readonly struct ImportBinding
        {
            internal readonly ScriptModule Module;
            internal readonly KeyValuePair<string, ScriptDatum>[] StaticMembers;
            internal ImportBinding(ScriptModule module, KeyValuePair<string, ScriptDatum>[] members)
            {
                Module = module;
                StaticMembers = members;
            }
        }

        private void ValidateImports(ScriptDomain domain)
        {
            if (_boundDomain == null) return;
            if (!ReferenceEquals(domain, _boundDomain))
                throw new AuroraException("This compiled block is bound to a different domain.");
            foreach (var import in _imports)
            {
                if (!ReferenceEquals(domain.Global.GetModuleByPath(import.Module.Source.FullPath), import.Module))
                    throw new AuroraException($"Imported module '{import.Module.Source.FullPath}' is no longer loaded. Recompile the block.");
                foreach (var member in import.StaticMembers)
                    if (!import.Module.TryGetExport(member.Key, out var value, out var readOnly) ||
                        (!readOnly && !import.Module.IsNativeFunction(member.Key)) || !value.SameBits(member.Value))
                        throw new AuroraException($"Static import '{member.Key}' changed. Recompile the block.");
            }
        }

        /// <summary>
        /// Releases dynamic delegates registered while compiling this block.
        /// </summary>
        public void Dispose()
        {
            ReleaseDynamicDelegates();
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases dynamic delegates if the block is garbage collected without explicit disposal.
        /// </summary>
        ~CompiledBlock()
        {
            ReleaseDynamicDelegates();
        }

        /// <summary>
        /// Invokes the compiled block in the specified domain without arguments.
        /// </summary>
        public ScriptDatum Invoke(ScriptDomain domain)
        {
            return Invoke(domain, ReadOnlySpan<ScriptDatum>.Empty);
        }

        /// <summary>
        /// Invokes the compiled block in the specified domain with raw script arguments.
        /// </summary>
        public ScriptDatum Invoke(ScriptDomain domain, params ReadOnlySpan<ScriptDatum> arguments)
        {
            ValidateInvocation(domain);
            var context = ScriptContextPool.Rent(domain, domain.UserState);
            try { return InvokeCore(context, arguments); }
            finally { context.Release(); }
        }

        /// <summary>
        /// Invokes the compiled block in the specified domain with script object arguments.
        /// </summary>
        public ScriptDatum Invoke(ScriptDomain domain, params ReadOnlySpan<ScriptObject> arguments)
        {
            ValidateInvocation(domain);
            if (arguments.Length > _parameterCount) arguments = arguments[.._parameterCount];
            var context = ScriptContextPool.Rent(domain, domain.UserState);
            try
            {
                if (_imports.Length != 0) return InvokeImported(context, arguments);
                if (arguments.Length > HostArgumentBuffer.Capacity)
                    return _target(context, ClrMarshaller.ToDatums(arguments));
                if (arguments.Length > DatumBuffer8.Capacity)
                    return InvokeMany(context, arguments);

                DatumBuffer8 scratch = default;
                var buffer = scratch[..arguments.Length];
                ClrMarshaller.WriteDatums(arguments, buffer);
                return _target(context, buffer);
            }
            finally { context.Release(); }
        }

        private ScriptDatum InvokeMany(ScriptContext context, ReadOnlySpan<ScriptObject> arguments)
        {
            HostArgumentBuffer scratch = default;
            var buffer = scratch[..arguments.Length];
            ClrMarshaller.WriteDatums(arguments, buffer);
            return _target(context, buffer);
        }

        private ScriptDatum InvokeImported(ScriptContext context, ReadOnlySpan<ScriptObject> arguments)
        {
            ValidateImports(context.Domain);
            HostArgumentBuffer scratch = default;
            var buffer = HostArgumentBuffer.Create(ref scratch, checked(_imports.Length + arguments.Length));
            ClrMarshaller.WriteDatums(arguments, buffer[_imports.Length..]);
            return InvokeWithImports(context, buffer);
        }

        /// <summary>
        /// Invokes the compiled block in its bound domain, or a new empty domain when it has no imports.
        /// </summary>
        public ScriptDatum Invoke(params ReadOnlySpan<ScriptDatum> arguments)
        {
            ThrowIfDisposed();
            var domain = _boundDomain ?? _engine.CreateEmptyDomain(null);
            return Invoke(domain, arguments);
        }

        /// <summary>
        /// Invokes the compiled block in its bound domain, or a new empty domain when it has no imports.
        /// </summary>
        public ScriptDatum Invoke(params ReadOnlySpan<ScriptObject> arguments)
        {
            ThrowIfDisposed();
            return Invoke(_boundDomain ?? _engine.CreateEmptyDomain(null), arguments);
        }

        /// <summary>
        /// Invokes the compiled block using an existing script context.
        /// </summary>
        public ScriptDatum Invoke(ScriptContext context, ReadOnlySpan<ScriptDatum> arguments)
        {
            ValidateInvocation(context.Domain);
            return InvokeCore(context, arguments);
        }

        private ScriptDatum InvokeCore(ScriptContext context, ReadOnlySpan<ScriptDatum> arguments)
        {
            TypeCheckOps.CheckArguments(arguments, context);
            var result = _imports.Length == 0 ? _target(context, arguments) : InvokeImported(context, arguments);
            return TypeCheckOps.CheckVisible(result, context);
        }

        private ScriptDatum InvokeImported(ScriptContext context, ReadOnlySpan<ScriptDatum> arguments)
        {
            ValidateImports(context.Domain);
            if (arguments.Length > _parameterCount) arguments = arguments[.._parameterCount];
            HostArgumentBuffer scratch = default;
            var buffer = HostArgumentBuffer.Create(ref scratch, checked(_imports.Length + arguments.Length));
            arguments.CopyTo(buffer[_imports.Length..]);
            return InvokeWithImports(context, buffer);
        }

        private ScriptDatum InvokeWithImports(ScriptContext context, Span<ScriptDatum> buffer)
        {
            for (var i = 0; i < _imports.Length; i++)
                buffer[i] = ScriptDatum.FromObject(_imports[i].Module);
            var frame = context.EnterModule(null);
            try { return _target(context, buffer); }
            finally { context.LeaveFrame(frame); }
        }

        internal int[] GetDynamicDelegateIdsSnapshot()
        {
            var ids = _dynamicDelegateIds;
            if (ids.Length == 0)
            {
                return Array.Empty<int>();
            }

            var copy = new int[ids.Length];
            Array.Copy(ids, copy, ids.Length);
            return copy;
        }

        private void ReleaseDynamicDelegates()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var ids = Interlocked.Exchange(ref _dynamicDelegateIds, Array.Empty<int>());
            for (var i = 0; i < ids.Length; i++)
            {
                DynamicMethodRegistry.Unregister(ids[i]);
            }
            _target = null;
            _boundDomain = null;
            _imports = Array.Empty<ImportBinding>();
        }

        private void ValidateInvocation(ScriptDomain domain)
        {
            ThrowIfDisposed();
            if (!ReferenceEquals(domain.Engine, _engine))
                throw new AuroraException("A compiled block requires a domain from the engine that compiled it.");
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(CompiledBlock));
            }
        }
    }
}
