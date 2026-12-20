using AuroraScript.Compiler;
using AuroraScript.Compiler.Analyzer;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Backend;
using AuroraScript.Compiler.Backend.Builders;
using AuroraScript.Compiler.Backend.Emission;
using AuroraScript.Compiler.GlobalDeclarations;
using AuroraScript.Core;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Builtin;
using AuroraScript.Runtime.Interop;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Runtime.Types;
using AuroraScript.Runtime.Types.TypeConstruct;
using AuroraScript.Source;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

[assembly: InternalsVisibleTo("AuroraScript.Generated")]
[assembly: InternalsVisibleTo("AuroraScript.VisualStudio")]
[assembly: InternalsVisibleTo("AuroraScript.LanguageServer")]
[assembly: InternalsVisibleTo("AuroraScript.LanguageServices")]

[assembly: InternalsVisibleTo("Benchmark")]
[assembly: InternalsVisibleTo("AuroraScript.Tests")]



namespace AuroraScript
{
    /// <summary>
    /// The main entry point for the AuroraScript engine.
    /// Responsible for initializing the compiler, runtime environment, and providing interfaces for script execution.
    /// </summary>
    public class AuroraEngine
    {
        /// <summary>
        /// The global object that stores global variables and functions accessible to the script.
        /// </summary>
        public readonly ScriptGlobal Global;

        /// <summary>
        /// Registry for CLR types, allowing the host to expose accessible aliases to the script environment.
        /// </summary>
        public readonly ClrTypeRegistry ClrRegistry;

        /// <summary>
        /// Configuration options for the engine. These cannot be changed after initialization.
        /// </summary>
        internal readonly EngineOptions Options;
        private readonly HostExportCatalog _nativeExports;
        private volatile NativeMembers _lastNativeMembers;
        private EngineOptions _blockOptions;

        // Cache one immutable descriptor per engine, never a receiver. Compare exact CLR
        // types so a new annotated subclass cannot reuse its parent's registration.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal NativeMembers GetNativeMembers(object instance)
        {
            var cached = _lastNativeMembers;
            if (cached != null && cached.ClrType == instance.GetType()) return cached;
            return _lastNativeMembers = _nativeExports.RequirePlain(instance);
        }

        /// <summary>Validates the instance against this engine's NativeTypes and retains its original reference.</summary>
        public ScriptDatum ToNativeDatum(object instance)
        {
            if (instance == null) return ScriptDatum.Null;
            if (instance is ScriptObject script && _nativeExports.TryGetNativeObject(instance.GetType(), out _))
                return ScriptDatum.FromObject(script);
            GetNativeMembers(instance);
            return ScriptDatum.FromNativeReference(instance);
        }

        // Validate only host-supplied states. Call frames retain the original reference.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal object ValidateUserState(object state)
        {
            if (state != null && state is not ScriptObject) GetNativeMembers(state);
            return state;
        }

        /// <summary>Discards script-added properties on an extensible host instance before reuse.</summary>
        public void ClearDynamicMembers(IDynamicExtensible instance)
        {
            ArgumentNullException.ThrowIfNull(instance);
            GetNativeMembers(instance).Clear(instance);
        }

        /// <summary>
        /// Native types that opted into TDoc through <see cref="INativeTypedDocument"/>.
        /// </summary>
        internal readonly TypedDocumentNativeCatalog TypedDocuments;

        /// <summary>
        /// Engine-scoped index of the native packages selected through <see cref="EngineOptions.Packages"/>.
        /// </summary>
        internal readonly NativePackageRegistry PackageRegistry;

        /// <summary>
        /// Non-fatal diagnostics produced by the most recent successful compilation.
        /// </summary>
        public IReadOnlyList<AuroraCompilationDiagnostic> CompilationWarnings { get; private set; }
            = Array.Empty<AuroraCompilationDiagnostic>();

        /// <summary>
        /// Initializes static members of the <see cref="AuroraEngine"/> class by preloading prototypes.
        /// </summary>
        static AuroraEngine()
        {
            Prototypes.Preload();
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="AuroraEngine"/> class.
        /// </summary>
        /// <param name="options">The engine configuration options, including the base directory and other settings.</param>
        /// <exception cref="AuroraException">Thrown if the <paramref name="options"/> parameter is null.</exception>
        public AuroraEngine(EngineOptions options)
        {
            if (options == null)
            {
                throw new AuroraException("the parameter \"options\" cannot be empty");
            }

            PackageRegistry = new NativePackageRegistry(options.Packages);
            var sourceResolver = options.Compiler.SourceResolver ?? FileScriptSourceResolver.Instance;
            Options = PackageRegistry.Count == 0
                ? options
                : options.WithCompiler(compiler => compiler.SourceResolver =
                    new NativePackageScriptSourceResolver(sourceResolver, PackageRegistry));
            _nativeExports = HostExportCatalog.Metadata(Options);
            TypedDocuments = new TypedDocumentNativeCatalog(Options.Compiler.NativeTypes);
            ClrRegistry = new ClrTypeRegistry(Options.Runtime);
            Global = new ScriptGlobal(this);

            // register standard types

            Global.Define("Int32Array", PackedArrayConstructor.Int32, writeable: false, enumerable: false);
            Global.Define("Int8Array", PackedArrayConstructor.Int8, writeable: false, enumerable: false);
            Global.Define("Float32Array", PackedArrayConstructor.Float32, writeable: false, enumerable: false);
            Global.Define("Float64Array", PackedArrayConstructor.Float64, writeable: false, enumerable: false);
            Global.Define("BooleanArray", PackedArrayConstructor.Boolean, writeable: false, enumerable: false);
            Global.Define("UInt8Array", PackedArrayConstructor.UInt8, writeable: false, enumerable: false);
            Global.Define("Int16Array", PackedArrayConstructor.Int16, writeable: false, enumerable: false);
            Global.Define("UInt16Array", PackedArrayConstructor.UInt16, writeable: false, enumerable: false);
            Global.Define("UInt32Array", PackedArrayConstructor.UInt32, writeable: false, enumerable: false);
            Global.Define("Int64Array", PackedArrayConstructor.Int64, writeable: false, enumerable: false);
            Global.Define("UInt64Array", PackedArrayConstructor.UInt64, writeable: false, enumerable: false);
            Global.Define("Object", ScriptObjectConstructor.INSTANCE, writeable: false, enumerable: false);
            Global.Define("Proxy", ScriptProxyConstructor.INSTANCE, writeable: false, enumerable: false);
            ScriptArray.Register(Global);
            StringValue.Register(Global);
            BooleanValue.Register(Global);
            NumberValue.Register(Global);
            ScriptDate.Register(Global);
            // register advanced type
            ScriptError.Register(Global);
            ScriptHashMap.Register(Global);
            ScriptRegex.Register(Global);
            StringBuffer.Register(Global);
            ScriptPathValue.Register(Global);
            // Built-in infrastructure
            ConsoleSupport.Register(Global);
            JsonSupport.Register(Global);
            XmlSupport.Register(Global);
            ScriptXmlDocument.Register(Global);
            ScriptXmlElement.Register(Global);
            TDocSupport.Register(Global);
            MathSupport.Register(Global);
            Conv8Support.Register(Global);
            EnvSupport.Register(Global);
            HotPatchSupport.Register(Global);
            // Check all names before registering any host type on this global.
            foreach (var native in Options.Compiler.NativeRegistrations)
                if (Global.TryGetOwnDataProperty(native.Name, out _))
                    throw new ArgumentException($"Native type '{native.Name}' conflicts with a built-in global.");
            foreach (var native in Options.Compiler.NativeRegistrations)
                native.Register(Global, false, false);
        }

        /// <summary>
        /// Enumerates all script sources from the configured source resolver.
        /// </summary>
        private async Task<ScriptSource[]> SearchAllSourceAsync(Encoding encoding = null, CancellationToken cancellationToken = default)
        {
            var query = new ScriptSourceQuery(Options.Compiler.ExtName, encoding ?? Encoding.UTF8);
            var sources = new List<ScriptSource>();
            await foreach (var source in Options.Compiler.SourceResolver.GetAllSourcesAsync(query, cancellationToken).ConfigureAwait(false))
            {
                if (!IsProjectSource(source))
                {
                    continue;
                }

                sources.Add(source);
            }
            return sources.ToArray();
        }

        /// <summary>
        /// Compiles and builds the provided script sources into an executable assembly.
        /// </summary>
        /// <param name="sources">An array of script sources to compile.</param>
        /// <returns>A task representing the asynchronous build operation.</returns>
        /// <exception cref="AuroraException">Thrown if the base directory is invalid.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Thrown if the compilation mode is not supported.</exception>
        public Task BuildAsync(params ScriptSource[] sources)
        {
            return BuildAsync(CancellationToken.None, sources);
        }

        /// <summary>
        /// Compiles all sources exposed by the configured source resolver.
        /// </summary>
        public async Task BuildAsync(CancellationToken cancellationToken = default)
        {
            var sources = await SearchAllSourceAsync(Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            await BuildAsync(cancellationToken, sources).ConfigureAwait(false);
        }

        /// <summary>
        /// Compiles one entry source and its imports/includes through the configured source resolver.
        /// </summary>
        public Task BuildAsync(string entryPath, CancellationToken cancellationToken = default)
        {
            return BuildAsync([entryPath], cancellationToken);
        }

        /// <summary>
        /// Compiles entry sources and their imports/includes through the configured source resolver.
        /// </summary>
        public async Task BuildAsync(IEnumerable<string> entryPaths, CancellationToken cancellationToken = default)
        {
            if (entryPaths == null)
            {
                throw new ArgumentNullException(nameof(entryPaths));
            }

            var context = new ScriptResolveContext(Options.Compiler.ExtName, Encoding.UTF8);
            var sources = new List<ScriptSource>();
            foreach (var entryPath in entryPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(entryPath))
                {
                    throw new ArgumentException("Entry source paths cannot be empty.", nameof(entryPaths));
                }

                var reference = await Options.Compiler.SourceResolver
                    .ResolveAsync(null, entryPath, context, cancellationToken)
                    .ConfigureAwait(false);
                if (reference == null)
                {
                    throw new FileNotFoundException("Entry script source not found.", entryPath);
                }

                sources.Add(await Options.Compiler.SourceResolver
                    .GetSourceAsync(reference.Value, cancellationToken)
                    .ConfigureAwait(false));
            }

            await BuildAsync(cancellationToken, sources.ToArray()).ConfigureAwait(false);
        }

        /// <summary>
        /// Compiles and builds the provided script sources into an executable assembly.
        /// </summary>
        /// <param name="cancellationToken">Token used to cancel source compilation or output persistence.</param>
        /// <param name="sources">The script sources to compile.</param>
        /// <returns>A task representing the asynchronous build operation.</returns>
        public async Task BuildAsync(CancellationToken cancellationToken, params ScriptSource[] sources)
        {
            await _buildLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                CompilationWarnings = Array.Empty<AuroraCompilationDiagnostic>();
                AbstractCILBuilder builder = Options.Compiler.Mode switch
                {
                    CompilationMode.Persistence => new PersistedBuilder(Options),
                    CompilationMode.OnlyRun => new OnlyRunBuilder(Options),
                    CompilationMode.Dynamic => new DynamicBuilder(Options),
                    _ => throw new ArgumentOutOfRangeException(
                        nameof(Options.Compiler.Mode),
                        Options.Compiler.Mode,
                        "Unsupported compilation mode.")
                };
                var compiler = new ScriptCompiler(Options);
                var modules = await compiler.BuildModuleGraphAsync(sources, cancellationToken).ConfigureAwait(false);
                ValidateNativePackageConflicts(modules);

                PublishCompilationWarnings(
                    EmitProgram(
                        builder,
                        modules,
                        compiler.GlobalDeclarations,
                        cancellationToken));

                Assembly scriptAssembly = null;
                MethodInfo entryPoint;
                if (builder is PersistedBuilder persisted)
                {
                    var (peImage, pdbImage) = persisted.Serialize();
                    if (!string.IsNullOrEmpty(Options.Output.AssemblyFile))
                    {
                        await File.WriteAllBytesAsync(Options.Output.AssemblyFile, peImage, cancellationToken).ConfigureAwait(false);
                    }
                    scriptAssembly = Assembly.Load(peImage, pdbImage);
                    var type = scriptAssembly.GetType(AbstractCILBuilder.EntryPointTypeName);
                    entryPoint = type?.GetMethod(AbstractCILBuilder.EntryPointMethodName);
                }
                else
                {
                    entryPoint = builder.GetRuntimeEntryPoint();
                }

                if (entryPoint == null)
                {
                    throw new AuroraException("The compiler did not produce a runtime entry point.");
                }

                var entryPointDelegate = entryPoint.CreateDelegate<ScriptFunctionDelegate>();
                ScriptAssembly = scriptAssembly;
                _entryPointDelegate = entryPointDelegate;
            }
            finally
            {
                _buildLock.Release();
            }
        }

        /// <summary>
        /// Compiles a lightweight script block as an anonymous function body.
        /// </summary>
        /// <param name="source">The script block source.</param>
        /// <param name="parameters">Names of positional arguments exposed as local variables in the compiled block.</param>
        /// <returns>A compiled block that can be invoked directly.</returns>
        public CompiledBlock CompileBlock(string source, string[] parameters)
        {
            if (parameters == null)
            {
                throw new ArgumentNullException(nameof(parameters));
            }

            return CompileBlock(source, new CompileBlockOptions { Parameters = parameters });
        }

        /// <summary>
        /// Compiles a lightweight script block as an anonymous function body.
        /// </summary>
        /// <param name="source">The script block source.</param>
        /// <param name="options">The block compilation options.</param>
        /// <returns>A compiled block that can be invoked directly.</returns>
        public CompiledBlock CompileBlock(string source, CompileBlockOptions options = null)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            options ??= new CompileBlockOptions();
            ValidateCompileBlockParameters(options.Parameters);
            var sourceName = string.IsNullOrWhiteSpace(options.SourceName) ? "__compile_block__.as" : options.SourceName;
            var resolver = Options.Compiler.SourceResolver ?? FileScriptSourceResolver.Instance;
            var scriptSource = new MemorySource(options.BaseDirectory ?? resolver.Root, sourceName, source);
            try
            {
                var lexer = new AuroraLexer(scriptSource.BaseDirectory, scriptSource);
                var parser = new AuroraParser(lexer, Options);
                var block = parser.ParseBlockBody();
                var imports = parser.Root.Imports;
                if (imports.Count > 0)
                {
                    if (options.Domain == null || !ReferenceEquals(options.Domain.Engine, this))
                        throw new AuroraCompilationException(AuroraCompilationStage.Linking, parser.Root,
                            "CompileBlock imports require a domain created by this engine.");
                    var names = new HashSet<string>(options.Parameters ?? Array.Empty<string>(), StringComparer.Ordinal);
                    foreach (var import in imports)
                        if (!names.Add(import.Name.Value))
                            throw new AuroraCompilationException(AuroraCompilationStage.Binding, import,
                                $"Duplicate CompileBlock import or parameter '{import.Name.Value}'.");
                    // Resolve on a worker so asynchronous custom resolvers cannot deadlock
                    // the caller's synchronization context. Dependencies are never read.
                    Task.Run(async () =>
                    {
                        var context = new ScriptResolveContext(Options.Compiler.ExtName, Encoding.UTF8);
                        foreach (var import in imports)
                        {
                            var reference = await resolver.ResolveAsync(parser.Root.Source, import.File.Value, context).ConfigureAwait(false);
                            var loaded = reference.HasValue ? options.Domain.Global.GetModuleByPath(reference.Value.FullPath) : null;
                            if (loaded == null)
                                throw new AuroraCompilationException(AuroraCompilationStage.Linking, import,
                                    $"CompileBlock imported module '{import.File.Value}' is not loaded in the specified domain.");
                            import.Reference = reference.Value;
                            import.LoadedModule = loaded;
                        }
                    }).GetAwaiter().GetResult();
                }

                // Reuse the immutable options and their export metadata across blocks.
                // Builders, loaded imports and emission state remain per invocation.
                var builderOptions = Volatile.Read(ref _blockOptions) ??
                    LazyInitializer.EnsureInitialized(ref _blockOptions, () => Options with
                    {
                        Compiler = Options.Compiler with { Mode = CompilationMode.Dynamic },
                        Runtime = Options.Runtime with { EnableHotReload = false },
                        Optimization = Options.Optimization with { Level = OptimizeOptions.Release }
                    });
                var builder = new DynamicBuilder(builderOptions);
                var backend = new BackendCompiler(builder, builderOptions);
                var blockPlan = backend.CreateCompileBlockPlan(block, options.Parameters, sourceName, imports: parser.Root);
                var emissionSession = new EmissionSession(blockPlan.Session, builder, emitExecutableCode: true);
                var method = new CompileBlockEmitter(
                    emissionSession,
                    blockPlan).Emit();
                PublishCompilationWarnings(blockPlan.Session.GetWarnings());
                if (method == null)
                {
                    throw new AuroraException("The compiler did not produce a compiled block entry point.");
                }
                var target = method.CreateDelegate<ScriptFunctionDelegate>();
                var compiled = new CompiledBlock(this, target, emissionSession.RegisteredDynamicDelegateIds, blockPlan.Parameters.Count);
                if (imports.Count > 0)
                    compiled.BindImports(options.Domain, imports.Select(import =>
                        new CompiledBlock.ImportBinding(import.LoadedModule,
                            import.StaticMembers?.ToArray() ?? Array.Empty<KeyValuePair<string, ScriptDatum>>())).ToArray());
                return compiled;
            }
            catch (Exception ex) when (IsCompilationPipelineException(ex))
            {
                throw CreateCompilationException(ex, AuroraCompilationStage.Parsing);
            }
        }

        private void ValidateNativePackageConflicts(IReadOnlyList<ModuleDeclaration> modules)
        {
            for (var i = 0; i < modules.Count; i++)
            {
                var module = modules[i];
                if (string.IsNullOrEmpty(module.ModuleName) ||
                    !PackageRegistry.TryGetByName(module.ModuleName, out var package) ||
                    ScriptPath.PathTextEqualsNormalized(module.Source.FullPath, package.Reference.FullPath))
                {
                    continue;
                }

                throw new AuroraCompilationException(
                    AuroraCompilationStage.Linking,
                    module.Source.FullPath,
                    1,
                    1,
                    $"Module '{module.ModuleName}' conflicts with the enabled native package '{package.ModulePath}'.");
            }
        }

        private AuroraCompilationDiagnostic[] EmitProgram(
            AbstractCILBuilder builder,
            Compiler.Ast.ModuleDeclaration[] modules,
            GlobalDeclarationIndex globalDeclarations,
            CancellationToken cancellationToken)
        {
            try
            {
                var backend = new BackendCompiler(builder, Options, globalDeclarations);
                var compileSession = backend.CreateModulePlans(modules, cancellationToken);
                new BackendBuildEmitter(new EmissionSession(compileSession, builder, emitExecutableCode: true)).Emit();
                return compileSession.GetWarnings();
            }
            catch (Exception ex) when (IsCompilationPipelineException(ex))
            {
                throw CreateCompilationException(ex, AuroraCompilationStage.Emission);
            }
        }

        private void PublishCompilationWarnings(AuroraCompilationDiagnostic[] warnings)
        {
            CompilationWarnings = warnings ?? Array.Empty<AuroraCompilationDiagnostic>();
        }

        private static bool IsProjectSource(ScriptSource source)
        {
            if (source == null)
            {
                return false;
            }

            return GlobalDeclarationScanner.IsProjectSource(
                ScriptPath.NormalizeBaseDirectory(source.BaseDirectory),
                source.FullPath);
        }

        internal static bool IsCompilationPipelineException(Exception exception)
        {
            if (exception is AuroraCompilationException or NotSupportedException)
            {
                return true;
            }

            if (exception is AggregateException aggregate)
            {
                var errors = aggregate.Flatten().InnerExceptions;
                return errors.Count > 0 && errors.All(IsCompilationPipelineException);
            }

            return false;
        }

        internal static AuroraCompilationException CreateCompilationException(
            Exception exception,
            AuroraCompilationStage fallbackStage)
        {
            return exception is AuroraCompilationException compilation
                ? compilation
                : AuroraCompilationException.FromException(exception, fallbackStage);
        }

        private static void ValidateCompileBlockParameters(IReadOnlyList<string> parameters)
        {
            if (parameters == null)
            {
                return;
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < parameters.Count; i++)
            {
                var name = parameters[i];
                if (string.IsNullOrWhiteSpace(name))
                {
                    throw new ArgumentException("CompileBlock parameter names cannot be empty.", nameof(parameters));
                }

                if (!IsValidCompileBlockParameterName(name))
                {
                    throw new ArgumentException($"Invalid CompileBlock parameter name '{name}'.", nameof(parameters));
                }

                if (!names.Add(name))
                {
                    throw new ArgumentException($"Duplicate CompileBlock parameter name '{name}'.", nameof(parameters));
                }
            }
        }

        private static bool IsValidCompileBlockParameterName(string name)
        {
            if (name == "global")
            {
                return false;
            }

            if (name.Length == 0)
            {
                return false;
            }

            if (!IsIdentifierStart(name[0]))
            {
                return false;
            }

            for (var i = 1; i < name.Length; i++)
            {
                if (!IsIdentifierPart(name[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsIdentifierStart(char c)
        {
            return c == '_' || c == '$' || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= 0x4e00 && c <= 0x9fbb);
        }

        private static bool IsIdentifierPart(char c)
        {
            return IsIdentifierStart(c) || (c >= '0' && c <= '9');
        }

        /// <summary>
        /// The entry point method of the compiled script assembly.
        /// </summary>
        private readonly SemaphoreSlim _buildLock = new(1, 1);

        private ScriptFunctionDelegate _entryPointDelegate;

        /// <summary>
        /// The compiled script assembly. Only populated in Persistence mode.
        /// </summary>
        private Assembly ScriptAssembly = null;

        /// <summary>
        /// Creates a new global environment based on the current engine's global object.
        /// </summary>
        /// <returns>A new <see cref="ScriptGlobal"/> instance.</returns>
        public ScriptGlobal NewEnvironment()
        {
            var environment = ScriptGlobal.With(this, Global);
            return environment;
        }

        /// <summary>
        /// Creates an empty script domain with optional custom global configuration and user state.
        /// </summary>
        /// <param name="globalConfiguration">A callback to configure the global environment for the domain.</param>
        /// <param name="userState">Optional script object or registered NativeType instance for the domain context.</param>
        /// <returns>A new <see cref="ScriptDomain"/> instance.</returns>
        public ScriptDomain CreateEmptyDomain(Action<ScriptGlobal> globalConfiguration, object userState = null)
        {
            var domainGlobal = ScriptGlobal.With(this, Global);
            globalConfiguration?.Invoke(domainGlobal);
            return new ScriptDomain(this, domainGlobal, userState);
        }

        /// <summary>
        /// Creates a script domain and initializes it by executing the script entry point.
        /// </summary>
        /// <param name="globalConfiguration">A callback to configure the global environment for the domain.</param>
        /// <param name="userState">Optional script object or registered NativeType instance for the domain context.</param>
        /// <returns>A new <see cref="ScriptDomain"/> instance.</returns>
        /// <exception cref="Exception">Thrown if assembly initialization fails.</exception>
        public ScriptDomain CreateDomain(Action<ScriptGlobal> globalConfiguration, object userState = null)
        {
            var domainGlobal = ScriptGlobal.With(this, Global);
            globalConfiguration?.Invoke(domainGlobal);
            return CreateDomain(domainGlobal, userState);
        }

        /// <summary>
        /// Creates a script domain and initializes it by executing the script entry point.
        /// Each script domain has its own global object but shares prototypes.
        /// </summary>
        /// <param name="domainGlobal">An environment from this engine's <see cref="NewEnvironment"/>, or null to create one.</param>
        /// <param name="userState">Optional script object or registered NativeType instance for the domain context.</param>
        /// <returns>A new <see cref="ScriptDomain"/> instance after initialization.</returns>
        /// <exception cref="Exception">Thrown if assembly initialization fails.</exception>
        /// <exception cref="ArgumentException">The supplied environment does not inherit from this engine's global.</exception>
        public ScriptDomain CreateDomain(ScriptGlobal domainGlobal = null, object userState = null)
        {
            domainGlobal ??= ScriptGlobal.With(this, Global);
            if (!ReferenceEquals(domainGlobal.Prototype, Global))
                throw new ArgumentException("Use a domain environment created by this engine's NewEnvironment().", nameof(domainGlobal));
            var domain = new ScriptDomain(this, domainGlobal, userState);
            var ctx = new ScriptContext(domain);
            var entryPoint = _entryPointDelegate ?? throw new AuroraException("The engine has not been built.");
            entryPoint(ctx, ReadOnlySpan<ScriptDatum>.Empty);
            return domain;
        }
    }
}
