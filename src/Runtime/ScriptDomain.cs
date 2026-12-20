using AuroraScript.Compiler;
using AuroraScript.Compiler.Backend.Builders;
using AuroraScript.Core;
using AuroraScript.Runtime.Interop;
using AuroraScript.Runtime.Pool;
using AuroraScript.Runtime.Types;
using AuroraScript.Source;
using System;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AuroraScript.Runtime
{
    /// <summary>
    /// Represents a delegate for script methods that can be invoked from the host or other script components.
    /// </summary>
    /// <param name="userState">Optional user-defined state to pass to the method.</param>
    /// <param name="arguments">An array of arguments to pass to the method.</param>
    /// <returns>A <see cref="ScriptDatum"/> representing the result of the method execution.</returns>
    public delegate ScriptDatum ScriptMethodDelegate(object userState = null, params ScriptDatum[] arguments);

    /// <summary>
    /// Represents an isolated script execution domain.
    /// Each domain has its own global object and module registry but shares the base prototype chain.
    /// </summary>
    public sealed class ScriptDomain : IDisposable
    {
        internal ConditionalWeakTable<ScriptFunctionDelegate, CallFrameOps.CallableViews> CallableContracts;
        /// <summary>
        /// The global environment for this script domain.
        /// </summary>
        public readonly ScriptGlobal Global;

        /// <summary>
        /// The engine instance associated with this domain.
        /// </summary>
        public readonly AuroraEngine Engine;

        /// <summary>
        /// The default user state object associated with this domain.
        /// </summary>
        public readonly object UserState;

        /// <summary>
        /// Initializes a new instance of the <see cref="ScriptDomain"/> class.
        /// </summary>
        /// <param name="engine">The engine instance.</param>
        /// <param name="domainGlobal">The global object for this domain.</param>
        /// <param name="userState">Initial user state for the domain.</param>
        internal ScriptDomain(AuroraEngine engine, ScriptGlobal domainGlobal, object userState)
        {
            UserState = engine.ValidateUserState(userState);
            Global = domainGlobal;
            Engine = engine;
        }

        /// <summary>
        /// Disposes of the script domain, clearing all registered modules and properties.
        /// </summary>
        public void Dispose()
        {
            CallableContracts = null;
            Global.Modules.ClearProperties();
            Global.ClearProperties();
        }

        /// <summary>
        /// Executes a specified method in a module using the default user state and no arguments.
        /// </summary>
        /// <param name="moduleName">The explicit name declared by the module's <c>@module</c> metadata.</param>
        /// <param name="methodName">The name of the method to execute.</param>
        /// <returns>The result of the execution as a <see cref="ScriptDatum"/>.</returns>
        /// <exception cref="AuroraException">Thrown if the module or method is not found.</exception>
        public ScriptDatum Execute(string moduleName, string methodName)
        {
            return Execute(moduleName, methodName, UserState, ReadOnlySpan<ScriptDatum>.Empty);
        }

        /// <summary>
        /// Executes a specified method in a module with arguments and default user state.
        /// </summary>
        /// <param name="moduleName">The explicit name declared by the module's <c>@module</c> metadata.</param>
        /// <param name="methodName">The name of the method to execute.</param>
        /// <param name="arguments">The arguments to pass to the method.</param>
        /// <returns>The result of the execution as a <see cref="ScriptDatum"/>.</returns>
        /// <exception cref="AuroraException">Thrown if the module or method is not found.</exception>
        // Keep this a span: a leading ScriptObject in a positional call denotes userState.
        public ScriptDatum Execute(string moduleName, string methodName, ReadOnlySpan<ScriptObject> arguments)
        {
            return Execute(moduleName, methodName, UserState, arguments);
        }

        /// <summary>
        /// Executes a specified method in a module with raw <see cref="ScriptDatum"/> arguments and default user state.
        /// </summary>
        /// <param name="moduleName">The explicit name declared by the module's <c>@module</c> metadata.</param>
        /// <param name="methodName">The name of the method to execute.</param>
        /// <param name="arguments">The raw datum arguments.</param>
        /// <returns>The result of the execution as a <see cref="ScriptDatum"/>.</returns>
        /// <exception cref="AuroraException">Thrown if the module or method is not found.</exception>
        public ScriptDatum Execute(string moduleName, string methodName, params ReadOnlySpan<ScriptDatum> arguments)
        {
            return Execute(moduleName, methodName, UserState, arguments);
        }

        /// <summary>Executes a method with a script object or registered NativeType as state and no arguments.</summary>
        public ScriptDatum Execute(string moduleName, string methodName, object userState) =>
            Execute(moduleName, methodName, userState, ReadOnlySpan<ScriptDatum>.Empty);

        /// <summary>
        /// Executes a specified method in a module with custom user state and script object arguments.
        /// </summary>
        /// <param name="moduleName">The explicit name declared by the module's <c>@module</c> metadata.</param>
        /// <param name="methodName">The name of the method to execute.</param>
        /// <param name="userState">The custom user state for this execution context.</param>
        /// <param name="arguments">The script object arguments.</param>
        /// <returns>The result of the execution as a <see cref="ScriptDatum"/>.</returns>
        /// <exception cref="AuroraException">Thrown if the module or method is not found.</exception>
        public ScriptDatum Execute(string moduleName, string methodName, object userState, params ReadOnlySpan<ScriptObject> arguments)
        {
            var closure = ResolveMethod(moduleName, methodName, out var module);
            return InvokeObjects(module, closure, userState, arguments);
        }

        internal ScriptDatum InvokeObjects(ScriptModule module, ClosureFunction closure, object userState,
            ReadOnlySpan<ScriptObject> arguments)
        {
            if (closure == null) return ScriptDatum.Null;
            var arity = closure.DeclaredArity;
            if (arity >= 0 && arguments.Length > arity && !closure.ChecksArgumentCount)
                arguments = arguments[..arity];

            if (arguments.Length > DatumBuffer8.Capacity)
                return arguments.Length <= HostArgumentBuffer.Capacity
                    ? ExecuteMany(module, closure, userState, arguments)
                    : Invoke(module, closure, userState, ClrMarshaller.ToDatums(arguments));

            DatumBuffer8 scratch = default;
            var buffer = scratch[..arguments.Length];
            ClrMarshaller.WriteDatums(arguments, buffer);
            return Invoke(module, closure, userState, buffer);
        }

        private ScriptDatum ExecuteMany(ScriptModule module, ClosureFunction closure, object userState,
            ReadOnlySpan<ScriptObject> arguments)
        {
            HostArgumentBuffer scratch = default;
            var buffer = scratch[..arguments.Length];
            ClrMarshaller.WriteDatums(arguments, buffer);
            return Invoke(module, closure, userState, buffer);
        }

        /// <summary>
        /// Invokes an exported method with the caller's read-only argument span.
        /// </summary>
        /// <param name="moduleName">The explicit name declared by the module's <c>@module</c> metadata. Anonymous modules are not available through this API.</param>
        /// <param name="methodName">The name of the method to invoke within the module.</param>
        /// <param name="userState">The user state passed to the script execution context.</param>
        /// <param name="arguments">The raw datum arguments passed to the script method.</param>
        /// <returns>The result of the execution as a <see cref="ScriptDatum"/>.</returns>
        /// <exception cref="AuroraException">Thrown if the module/method is missing or if the target is not a valid closure.</exception>
        public ScriptDatum Execute(string moduleName, string methodName, object userState, params ReadOnlySpan<ScriptDatum> arguments)
        {
            var closure = ResolveMethod(moduleName, methodName, out var module);
            return closure == null ? ScriptDatum.Null : Invoke(module, closure, userState, arguments);
        }

        /// <summary>Executes the current export with the domain's default state and no arguments.</summary>
        public ScriptDatum Execute(ScriptMethodSymbol symbol) =>
            Execute(symbol, UserState, ReadOnlySpan<ScriptDatum>.Empty);

        /// <summary>Executes the current export with the domain's default state and script object arguments.</summary>
        public ScriptDatum Execute(ScriptMethodSymbol symbol, ReadOnlySpan<ScriptObject> arguments) =>
            Execute(symbol, UserState, arguments);

        /// <summary>Executes the current export with the domain's default state and raw arguments.</summary>
        public ScriptDatum Execute(ScriptMethodSymbol symbol, params ReadOnlySpan<ScriptDatum> arguments) =>
            Execute(symbol, UserState, arguments);

        /// <summary>Executes the current export with an explicit state and no arguments.</summary>
        public ScriptDatum Execute(ScriptMethodSymbol symbol, object userState) =>
            Execute(symbol, userState, ReadOnlySpan<ScriptDatum>.Empty);

        /// <summary>Executes the current export with an explicit state and script object arguments.</summary>
        public ScriptDatum Execute(ScriptMethodSymbol symbol, object userState, params ReadOnlySpan<ScriptObject> arguments)
        {
            var closure = ResolveMethod(symbol, out var module);
            return InvokeObjects(module, closure, userState, arguments);
        }

        /// <summary>Executes the current export with an explicit state and raw arguments.</summary>
        public ScriptDatum Execute(ScriptMethodSymbol symbol, object userState, params ReadOnlySpan<ScriptDatum> arguments)
        {
            var closure = ResolveMethod(symbol, out var module);
            return closure == null ? ScriptDatum.Null : Invoke(module, closure, userState, arguments);
        }

        private ClosureFunction ResolveMethod(ScriptMethodSymbol symbol, out ScriptModule module)
        {
            ArgumentNullException.ThrowIfNull(symbol);
            if (!Global.TryGetModule(symbol.ModuleName, ref symbol.ModulePosition, out module))
                throw new AuroraException($"The module named {symbol.ModuleName} was not found");

            var previous = Volatile.Read(ref symbol.MethodPosition);
            var position = previous;
            var closure = ResolveExport(module, symbol.MethodName, ref position);
            if (previous != position) Volatile.Write(ref symbol.MethodPosition, position);
            return closure;
        }

        private ClosureFunction ResolveMethod(string moduleName, string methodName, out ScriptModule module)
        {
            if (!Global.TryGetModule(moduleName, out module))
                throw new AuroraException($"The module named {moduleName} was not found");

            var position = -1;
            return ResolveExport(module, methodName, ref position);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ClosureFunction ResolveExport(ScriptModule module, string methodName, ref int position)
        {
            if (module.hiddenClass.TryGet(methodName, ref position, out var meta))
            {
                if (!meta.ModuleExport && !module.IsNativePackage) return null;
                var property = module.GetOwnProperty(meta.Slot);
                if (!property.IsAccessor && property.Datum.Reference is ClosureFunction closure)
                    return closure;
            }
            return ResolveExportSlow(module, methodName);
        }

        // Preserve getter, binding and error semantics. A getter can change the export it reads.
        internal static ClosureFunction ResolveExportSlow(ScriptModule module, string methodName)
        {
            var method = module.GetPropertyDatum(null, methodName);
            if (method.Reference is ClosureFunction closure) return closure;
            if (method.Kind == ValueKind.Null)
            {
                if (module.HasOwnProperty(methodName) && !module.CanRead(null, methodName))
                    return null;
                throw new AuroraException($"The method {methodName} of the module {module.Name} does not exist");
            }

            throw new AuroraException($"{methodName} is not a valid script method");
        }

        internal ScriptDatum Invoke(ScriptModule module, ClosureFunction closure, object userState, ReadOnlySpan<ScriptDatum> arguments)
        {
            // A fresh root has no caller to restore. Checked callbacks explicitly pop
            // their adapter frame in TakeCallableTarget and still need the caller module.
            bool rootAlreadyEntered = !closure.ChecksArgumentCount;
            var ctx = rootAlreadyEntered
                ? ScriptContextPool.Rent(this, userState, closure.Module, closure)
                : ScriptContextPool.Rent(this, userState, module);
            try
            {
                return closure.InvokeClrCore(ctx, arguments, rootAlreadyEntered);
            }
            finally
            {
                ctx.Release();
            }
        }

        /// <summary>Binds an exported method to this domain and follows subsequent export changes.</summary>
        /// <remarks>Ordinary exports are checked immediately. Getters run only on invocation.</remarks>
        public ScriptMethod BindMethod(string moduleName, string methodName)
        {
            ArgumentException.ThrowIfNullOrEmpty(moduleName);
            ArgumentException.ThrowIfNullOrEmpty(methodName);
            return new ScriptMethod(this, moduleName, methodName);
        }

        /// <summary>Binds a symbol to this domain with independent lookup state.</summary>
        public ScriptMethod BindMethod(ScriptMethodSymbol symbol)
        {
            ArgumentNullException.ThrowIfNull(symbol);
            return new ScriptMethod(this, symbol.ModuleName, symbol.MethodName, symbol);
        }

        /// <summary>
        /// Retrieves a script closure by its module and method name.
        /// </summary>
        /// <param name="moduleName">The explicit name declared by the module's <c>@module</c> metadata.</param>
        /// <param name="methodName">The name of the method.</param>
        /// <returns>The <see cref="ClosureFunction"/> if found and valid; otherwise, null.</returns>
        public ClosureFunction GetMethod(string moduleName, string methodName)
        {
            if (!Global.TryGetModule(moduleName, out var module))
            {
                return null;
            }
            var method = module.GetPropertyValue(methodName);
            if (method == ScriptObject.Null || method is not ClosureFunction closure)
            {
                return null;
            }
            return closure;
        }

        /// <summary>
        /// Dynamically applies a hot patch to the script domain in memory.
        /// </summary>
        /// <remarks>
        /// The normalized <see cref="ScriptSource.FullPath"/> selects the target module.
        /// Module names do not select patch targets, and an explicit patch name cannot rename
        /// a module already loaded at that path.
        /// </remarks>
        /// <param name="source">The script source containing the patch code.</param>
        /// <param name="patchType">The type of hot patch to apply (e.g., Replace, Append).</param>
        public void DynamicPatch(ScriptSource source, HotPatchType patchType)
        {
            DynamicPatchAsync(source, patchType)
                .GetAwaiter()
                .GetResult();
        }

        /// <summary>
        /// Dynamically applies a hot patch from an in-memory source string.
        /// </summary>
        /// <remarks>
        /// <paramref name="modulePath"/> must be an absolute file path or virtual full
        /// path under the current source resolver. Composite resolvers use the longest
        /// matching resolver root. The resolved full path selects the target module;
        /// an explicit patch name cannot rename a module already loaded at that path.
        /// </remarks>
        /// <param name="modulePath">The source path used for the patch module and relative import resolution.</param>
        /// <param name="script">The patch script source text.</param>
        /// <param name="patchType">The type of hot patch to apply.</param>
        public void DynamicPatch(string modulePath, string script, HotPatchType patchType)
        {
            DynamicPatch(CreatePatchSource(modulePath, script), patchType);
        }

        /// <summary>
        /// Replaces the target module with an in-memory patch source.
        /// </summary>
        /// <remarks>
        /// <paramref name="modulePath"/> must be an absolute file path or virtual full
        /// path under the current source resolver. Composite resolvers use the longest
        /// matching resolver root. The resolved full path selects the target module;
        /// an explicit patch name cannot rename a module already loaded at that path.
        /// </remarks>
        /// <param name="modulePath">The source path used for the patch module and relative import resolution.</param>
        /// <param name="script">The patch script source text.</param>
        /// <param name="ignoreDepends">Whether already loaded dependencies should be skipped.</param>
        public void ReplacePatch(string modulePath, string script, bool ignoreDepends = false)
        {
            DynamicPatch(modulePath, script, CreatePatchType(HotPatchType.Replace, ignoreDepends));
        }

        /// <summary>
        /// Applies an incremental in-memory patch to the target module.
        /// </summary>
        /// <remarks>
        /// <paramref name="modulePath"/> must be an absolute file path or virtual full
        /// path under the current source resolver. Composite resolvers use the longest
        /// matching resolver root. The resolved full path selects the target module;
        /// an explicit patch name cannot rename a module already loaded at that path.
        /// </remarks>
        /// <param name="modulePath">The source path used for the patch module and relative import resolution.</param>
        /// <param name="script">The patch script source text.</param>
        /// <param name="ignoreDepends">Whether already loaded dependencies should be skipped.</param>
        public void IncrementalPatch(string modulePath, string script, bool ignoreDepends = false)
        {
            DynamicPatch(modulePath, script, CreatePatchType(HotPatchType.Incremental, ignoreDepends));
        }

        /// <summary>
        /// Dynamically applies a hot patch to the script domain in memory.
        /// </summary>
        /// <remarks>
        /// The normalized <see cref="ScriptSource.FullPath"/> selects the target module.
        /// Module names do not select patch targets, and an explicit patch name cannot rename
        /// a module already loaded at that path.
        /// </remarks>
        /// <param name="source">The script source containing the patch code.</param>
        /// <param name="patchType">The type of hot patch to apply (e.g., Replace, Append).</param>
        /// <param name="cancellationToken">Token used to cancel source resolution.</param>
        public async Task DynamicPatchAsync(
            ScriptSource source,
            HotPatchType patchType,
            CancellationToken cancellationToken = default)
        {
            var options = Engine.Options;
            if (!options.Runtime.EnableHotReload)
            {
                throw new AuroraException("Dynamic patching is disabled by EngineOptions.Runtime.HotReload.");
            }
            AbstractCILBuilder builder = options.Compiler.Mode switch
            {
#if NET9_0_OR_GREATER
                CompilationMode.Persistence when options.Optimization.Level == OptimizeOptions.Debug => new PersistedBuilder(options),
#endif
                _ => new DynamicBuilder(options)
            };
            var compiler = new IncrementalCompiler(this, options, builder);
            DynamicCallMethod invoker;
            try
            {
                invoker = await compiler.BuildPatchAsync(source, patchType, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (AuroraEngine.IsCompilationPipelineException(ex))
            {
                throw AuroraEngine.CreateCompilationException(ex, AuroraCompilationStage.Emission);
            }
            var ctx = new ScriptContext(this);
            _ = invoker(ctx, []);
        }

        /// <summary>
        /// Dynamically applies a hot patch from an in-memory source string.
        /// </summary>
        /// <remarks>
        /// <paramref name="modulePath"/> must be an absolute file path or virtual full
        /// path under the current source resolver. Composite resolvers use the longest
        /// matching resolver root. The resolved full path selects the target module;
        /// an explicit patch name cannot rename a module already loaded at that path.
        /// </remarks>
        /// <param name="modulePath">The source path used for the patch module and relative import resolution.</param>
        /// <param name="script">The patch script source text.</param>
        /// <param name="patchType">The type of hot patch to apply.</param>
        /// <param name="cancellationToken">Token used to cancel source resolution.</param>
        public async Task DynamicPatchAsync(
            string modulePath,
            string script,
            HotPatchType patchType,
            CancellationToken cancellationToken = default)
        {
            var source = await CreatePatchSourceAsync(modulePath, script, cancellationToken).ConfigureAwait(false);
            await DynamicPatchAsync(source, patchType, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Replaces the target module with an in-memory patch source.
        /// </summary>
        /// <remarks>
        /// <paramref name="modulePath"/> must be an absolute file path or virtual full
        /// path under the current source resolver. Composite resolvers use the longest
        /// matching resolver root. The resolved full path selects the target module;
        /// an explicit patch name cannot rename a module already loaded at that path.
        /// </remarks>
        /// <param name="modulePath">The source path used for the patch module and relative import resolution.</param>
        /// <param name="script">The patch script source text.</param>
        /// <param name="ignoreDepends">Whether already loaded dependencies should be skipped.</param>
        /// <param name="cancellationToken">Token used to cancel source resolution.</param>
        public Task ReplacePatchAsync(
            string modulePath,
            string script,
            bool ignoreDepends = false,
            CancellationToken cancellationToken = default)
        {
            return DynamicPatchAsync(
                modulePath,
                script,
                CreatePatchType(HotPatchType.Replace, ignoreDepends),
                cancellationToken);
        }

        /// <summary>
        /// Applies an incremental in-memory patch to the target module.
        /// </summary>
        /// <remarks>
        /// <paramref name="modulePath"/> must be an absolute file path or virtual full
        /// path under the current source resolver. Composite resolvers use the longest
        /// matching resolver root. The resolved full path selects the target module;
        /// an explicit patch name cannot rename a module already loaded at that path.
        /// </remarks>
        /// <param name="modulePath">The source path used for the patch module and relative import resolution.</param>
        /// <param name="script">The patch script source text.</param>
        /// <param name="ignoreDepends">Whether already loaded dependencies should be skipped.</param>
        /// <param name="cancellationToken">Token used to cancel source resolution.</param>
        public Task IncrementalPatchAsync(
            string modulePath,
            string script,
            bool ignoreDepends = false,
            CancellationToken cancellationToken = default)
        {
            return DynamicPatchAsync(
                modulePath,
                script,
                CreatePatchType(HotPatchType.Incremental, ignoreDepends),
                cancellationToken);
        }

        private ScriptSource CreatePatchSource(string modulePath, string script)
        {
            return CreatePatchSourceAsync(modulePath, script, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }

        private async Task<ScriptSource> CreatePatchSourceAsync(
            string modulePath,
            string script,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(modulePath))
            {
                throw new ArgumentException("Patch module path cannot be empty.", nameof(modulePath));
            }

            if (script == null)
            {
                throw new ArgumentNullException(nameof(script));
            }

            var reference = await ResolvePatchReferenceAsync(modulePath, cancellationToken).ConfigureAwait(false);
            return new MemorySource(reference.BaseDirectory, reference.FullPath, script);
        }

        private async ValueTask<ScriptSourceReference> ResolvePatchReferenceAsync(
            string modulePath,
            CancellationToken cancellationToken)
        {
            var resolver = Engine.Options.Compiler.SourceResolver ?? FileScriptSourceResolver.Instance;
            var context = new ScriptResolveContext(Engine.Options.Compiler.ExtName, Encoding.UTF8);

            if (!ScriptPath.IsPathRooted(modulePath))
            {
                throw new ArgumentException(
                    "Patch module path must be an absolute file path or virtual full path.",
                    nameof(modulePath));
            }

            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = ScriptPath.EnsureExtension(modulePath, context.Extension);
            if (TryFindResolverRoot(resolver, fullPath, out var root))
            {
                return new ScriptSourceReference(root, fullPath);
            }

            throw new ArgumentException(
                "Patch module path is not under the current source resolver root.",
                nameof(modulePath));
        }

        private static bool TryFindResolverRoot(IScriptSourceResolver resolver, string fullPath, out string root)
        {
            if (resolver is CompositeScriptSourceResolver composite &&
                composite.TryFindLongestRoot(fullPath, out root))
            {
                return true;
            }

            root = ScriptPath.NormalizeBaseDirectory(resolver.Root);
            return ScriptPath.IsWithinNormalizedRoot(root, fullPath);
        }

        private static HotPatchType CreatePatchType(HotPatchType patchType, bool ignoreDepends)
        {
            return ignoreDepends ? patchType | HotPatchType.IgnoreDepends : patchType;
        }

        /// <summary>
        /// Retrieves a module object by its explicit <c>@module</c> name.
        /// </summary>
        /// <param name="moduleName">The explicit name of the module to retrieve.</param>
        /// <returns>The module represented as a <see cref="ScriptObject"/>, or <see cref="ScriptObject.Null"/> if not found. Anonymous modules are not returned by name.</returns>
        public ScriptObject GetModule(string moduleName)
        {
            if (Global.TryGetModule(moduleName, out var module))
            {
                return module;
            }
            return ScriptObject.Null;
        }
    }
}
