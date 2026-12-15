using AuroraScript.Core;
using AuroraScript.Hosting;
using AuroraScript.Runtime.Builtin;
using AuroraScript.Runtime.Interop;
using AuroraScript.Runtime.Serialization;
using AuroraScript.Runtime.Types;
using AuroraScript.Source;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace AuroraScript
{
    /// <summary>
    /// Specifies the available modes for compiling and executing script code.
    /// These modes determine how the compiled output is managed, accessed, and optimized.
    /// </summary>
    public enum CompilationMode
    {
        /// <summary>
        /// The compiled assembly is persistently output to a disk file or stream.
        /// Supports saving as a DLL/PDB for later loading.
        /// </summary>
        Persistence,

        /// <summary>
        /// The code is compiled and executed in-memory only.
        /// It cannot be directly debugged via standard PDB, but its IL can be dumped.
        /// </summary>
        OnlyRun,

        /// <summary>
        /// Compiled into a dynamic method. The generated code is invisible in memory
        /// and undebuggable, offering the best performance and highest level of concealment.
        /// </summary>
        Dynamic
    }

    /// <summary>
    /// Specifies optimization levels for the code generation process.
    /// </summary>
    public enum OptimizeOptions
    {
        /// <summary>
        /// Disables inlining and JIT optimizations. Persistent mode supports debugging with full symbol information.
        /// </summary>
        Debug,

        /// <summary>
        /// Enables inlining and JIT optimizations to achieve higher runtime performance.
        /// </summary>
        Release
    }

    /// <summary>
    /// Represents all configuration for an <see cref="AuroraEngine"/>.
    /// Options are grouped by responsibility so runtime behavior, compiler behavior,
    /// optimization switches, and output settings do not share one flat namespace.
    /// </summary>
    public record EngineOptions
    {
        internal Compiler.Backend.Emission.IEmissionObserver EmissionObserver { get; init; }

        private RuntimeOptions _runtime = RuntimeOptions.Default;
        private CompilerOptions _compiler = CompilerOptions.Default;
        private OptimizationOptions _optimization = OptimizationOptions.Default;
        private OutputOptions _output = OutputOptions.Default;
        private IReadOnlyList<NativePackageDefinition> _packages = Array.Empty<NativePackageDefinition>();

        /// <summary>
        /// Provides a default set of options for the engine.
        /// </summary>
        public static readonly EngineOptions Default = new();

        /// <summary>
        /// Runtime behavior used while scripts execute.
        /// </summary>
        public RuntimeOptions Runtime
        {
            get => _runtime;
            init => _runtime = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// Compiler input and compilation mode settings.
        /// </summary>
        public CompilerOptions Compiler
        {
            get => _compiler;
            init => _compiler = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// Compile-time optimization switches.
        /// </summary>
        public OptimizationOptions Optimization
        {
            get => _optimization;
            init => _optimization = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// Generated output and emission settings.
        /// </summary>
        public OutputOptions Output
        {
            get => _output;
            init => _output = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// Gets the native packages explicitly enabled for this engine.
        /// The default collection is empty. Enabled packages are importable and
        /// are not registered on the script global.
        /// </summary>
        public IReadOnlyList<NativePackageDefinition> Packages
        {
            get => _packages;
            init => _packages = NativePackagesBuilder.CreateSnapshot(value);
        }

        /// <summary>
        /// Configures runtime behavior and returns a new immutable options instance.
        /// </summary>
        public EngineOptions WithRuntime(Action<RuntimeOptionsBuilder> configure)
        {
            return this with { Runtime = ConfigureRuntime(Runtime, configure) };
        }

        /// <summary>
        /// Configures compiler behavior and returns a new immutable options instance.
        /// </summary>
        public EngineOptions WithCompiler(Action<CompilerOptionsBuilder> configure)
        {
            return this with { Compiler = ConfigureCompiler(Compiler, configure) };
        }

        /// <summary>
        /// Configures compile-time optimizations and returns a new immutable options instance.
        /// </summary>
        public EngineOptions WithOptimization(Action<OptimizationOptionsBuilder> configure)
        {
            return this with { Optimization = ConfigureOptimization(Optimization, configure) };
        }

        /// <summary>
        /// Configures generated output behavior and returns a new immutable options instance.
        /// </summary>
        public EngineOptions WithOutput(Action<OutputOptionsBuilder> configure)
        {
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            return this with { Output = ConfigureOutput(Output, configure) };
        }

        /// <summary>
        /// Configures the native packages available to the engine and returns a new
        /// immutable options instance.
        /// </summary>
        public EngineOptions WithPackages(Action<NativePackagesBuilder> configure)
        {
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            var builder = new NativePackagesBuilder(Packages);
            configure(builder);
            return this with { Packages = builder.ToDefinitions() };
        }

        private static RuntimeOptions ConfigureRuntime(RuntimeOptions options, Action<RuntimeOptionsBuilder> configure)
        {
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            var builder = new RuntimeOptionsBuilder(options);
            configure(builder);
            return builder.ToOptions();
        }

        private static CompilerOptions ConfigureCompiler(CompilerOptions options, Action<CompilerOptionsBuilder> configure)
        {
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            var builder = new CompilerOptionsBuilder(options);
            configure(builder);
            return builder.ToOptions();
        }

        private static OptimizationOptions ConfigureOptimization(OptimizationOptions options, Action<OptimizationOptionsBuilder> configure)
        {
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            var builder = new OptimizationOptionsBuilder(options);
            configure(builder);
            return builder.ToOptions();
        }

        private static OutputOptions ConfigureOutput(OutputOptions options, Action<OutputOptionsBuilder> configure)
        {
            if (configure == null) throw new ArgumentNullException(nameof(configure));

            var builder = new OutputOptionsBuilder(options);
            configure(builder);
            return builder.ToOptions();
        }
    }

    /// <summary>
    /// Runtime behavior used while scripts execute.
    /// </summary>
    public sealed record RuntimeOptions
    {
        internal IReadOnlyList<(Type Type, string Alias, TypeAccess Access)> CLRTypes { get; init; }
            = Array.Empty<(Type, string, TypeAccess)>();

        /// <summary>
        /// Provides default runtime behavior.
        /// </summary>
        public static readonly RuntimeOptions Default = new();

        /// <summary>
        /// Gets a value indicating whether runtime hot reload and dynamic patching are enabled.
        /// </summary>
        public bool EnableHotReload { get; init; } = true;

        /// <summary>
        /// Gets the JSON serializer used for script data serialization.
        /// </summary>
        public ScriptJsonSerializer JsonSerializer { get; init; } = ScriptJsonSerializer.Default;

        private XmlDocumentLimits _xmlLimits = XmlDocumentLimits.Default;

        /// <summary>Resource limits applied to XML documents.</summary>
        public XmlDocumentLimits XmlLimits
        {
            get => _xmlLimits;
            init
            {
                ArgumentNullException.ThrowIfNull(value);
                value.Validate();
                _xmlLimits = value;
            }
        }

        /// <summary>
        /// Gets the standard date and time format string used within the engine.
        /// </summary>
        public string DateTimeFormat { get; init; } = "yyyy-MM-dd HH:mm:ss";

        /// <summary>
        /// Gets the <see cref="TextWriter"/> used for standard console output.
        /// </summary>
        public TextWriter ConsoleStdOut { get; init; } = Console.Out;

        /// <summary>
        /// Gets the <see cref="TextWriter"/> used for error output.
        /// </summary>
        public TextWriter ConsoleErrorOut { get; init; } = Console.Error;

    }

    /// <summary>
    /// Mutable builder used by <see cref="EngineOptions.WithRuntime"/>.
    /// </summary>
    public sealed class RuntimeOptionsBuilder
    {
        private ScriptJsonSerializer _jsonSerializer;
        private string _dateTimeFormat;
        private TextWriter _consoleStdOut;
        private TextWriter _consoleErrorOut;
        private readonly List<(Type Type, string Alias, TypeAccess Access)> _clrTypes;

        /// <summary>
        /// Creates a mutable runtime-options builder from an immutable options snapshot.
        /// </summary>
        public RuntimeOptionsBuilder(RuntimeOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));

            HotReload = options.EnableHotReload;
            _jsonSerializer = options.JsonSerializer;
            XmlLimits = options.XmlLimits;
            _dateTimeFormat = options.DateTimeFormat;
            _consoleStdOut = options.ConsoleStdOut;
            _consoleErrorOut = options.ConsoleErrorOut;
            _clrTypes = new(options.CLRTypes);
        }

        /// <summary>
        /// Gets or sets whether runtime hot reload and dynamic patching are enabled.
        /// </summary>
        public bool HotReload { get; set; }

        /// <summary>Resource limits applied to XML documents.</summary>
        public XmlDocumentLimits XmlLimits { get; set; }

        /// <summary>
        /// Gets or sets the JSON serializer used for script data serialization.
        /// </summary>
        public ScriptJsonSerializer JsonSerializer
        {
            get => _jsonSerializer;
            set => _jsonSerializer = value ?? throw new AuroraException("Parameter value is not allowed to be empty");
        }

        /// <summary>
        /// Gets or sets the standard date and time format string used within the engine.
        /// </summary>
        public string DateTimeFormat
        {
            get => _dateTimeFormat;
            set => _dateTimeFormat = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// Gets or sets the writer used for standard console output.
        /// </summary>
        public TextWriter ConsoleStdOut
        {
            get => _consoleStdOut;
            set => _consoleStdOut = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// Gets or sets the writer used for error console output.
        /// </summary>
        public TextWriter ConsoleErrorOut
        {
            get => _consoleErrorOut;
            set => _consoleErrorOut = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// Sets whether runtime hot reload and dynamic patching are enabled.
        /// </summary>
        public RuntimeOptionsBuilder WithHotReload(bool value)
        {
            HotReload = value;
            return this;
        }

        /// <summary>
        /// Sets the JSON serializer used for script data serialization.
        /// </summary>
        public RuntimeOptionsBuilder WithJsonSerializer(ScriptJsonSerializer value)
        {
            JsonSerializer = value;
            return this;
        }

        /// <summary>
        /// Sets the standard date and time format string used within the engine.
        /// </summary>
        public RuntimeOptionsBuilder WithDateTimeFormat(string value)
        {
            DateTimeFormat = value;
            return this;
        }

        /// <summary>
        /// Sets the writer used for standard console output.
        /// </summary>
        public RuntimeOptionsBuilder WithConsoleStdOut(TextWriter value)
        {
            ConsoleStdOut = value;
            return this;
        }

        /// <summary>
        /// Sets the writer used for error console output.
        /// </summary>
        public RuntimeOptionsBuilder WithConsoleErrorOut(TextWriter value)
        {
            ConsoleErrorOut = value;
            return this;
        }

        /// <summary>
        /// Registers a CLR type for engines created with these options.
        /// If no alias is supplied, the type name is used.
        /// </summary>
        public RuntimeOptionsBuilder RegisterCLRType<T>(string alias = null, TypeAccess access = TypeAccess.All)
        {
            return RegisterCLRType(typeof(T), alias, access);
        }

        /// <summary>
        /// Registers a CLR type for engines created with these options.
        /// If no alias is supplied, the type name is used.
        /// </summary>
        public RuntimeOptionsBuilder RegisterCLRType(Type type, string alias = null, TypeAccess access = TypeAccess.All)
        {
            ArgumentNullException.ThrowIfNull(type);
            alias = string.IsNullOrWhiteSpace(alias) ? type.Name : alias.Trim();
            foreach (var registration in _clrTypes)
            {
                if (registration.Alias == alias)
                {
                    throw new ArgumentException($"CLR type alias '{alias}' is already registered.", nameof(alias));
                }
            }
            _clrTypes.Add((type, alias, access));
            return this;
        }

        internal RuntimeOptions ToOptions()
        {
            return new RuntimeOptions
            {
                EnableHotReload = HotReload,
                JsonSerializer = JsonSerializer,
                XmlLimits = XmlLimits,
                DateTimeFormat = DateTimeFormat,
                ConsoleStdOut = ConsoleStdOut,
                ConsoleErrorOut = ConsoleErrorOut,
                CLRTypes = _clrTypes.ToArray()
            };
        }
    }

    /// <summary>
    /// Compiler input and compilation mode settings.
    /// </summary>
    public sealed record CompilerOptions
    {
        private readonly NativeTypeSnapshot _nativeTypes = NativeTypeSnapshot.None;

        internal sealed class NativeTypeSnapshot : ReadOnlyCollection<Type>
        {
            internal static readonly NativeTypeSnapshot None = new(Array.Empty<Type>(), Array.Empty<NativeExportType.Registration>());

            internal NativeTypeSnapshot(Type[] types, NativeExportType.Registration[] registrations)
                : base(types) => Registrations = registrations;

            internal readonly NativeExportType.Registration[] Registrations;
        }

        internal ReadOnlySpan<NativeExportType.Registration> NativeRegistrations => _nativeTypes.Registrations;

        /// <summary>
        /// Provides default compiler behavior.
        /// </summary>
        public static readonly CompilerOptions Default = new();

        /// <summary>
        /// Gets the compilation mode, determining how the engine processes script sources.
        /// </summary>
        public CompilationMode Mode { get; init; } = CompilationMode.OnlyRun;

        /// <summary>
        /// Gets the script file extension. Defaults to ".as".
        /// </summary>
        public string ExtName { get; init; } = ".as";

        /// <summary>
        /// Gets the maximum number of modules that may be parsed concurrently.
        /// A value of zero selects <see cref="Environment.ProcessorCount"/>.
        /// </summary>
        public int MaxDegreeOfParallelism { get; init; }

        /// <summary>
        /// Gets the resolver used to locate and open imported script sources.
        /// The default resolver reads from the file system.
        /// </summary>
        public IScriptSourceResolver SourceResolver { get; init; } = FileScriptSourceResolver.Instance;

        /// <summary>
        /// Gets the host native types enabled for this engine. Built-in native types
        /// are always available and do not need to be listed.
        /// </summary>
        public IReadOnlyList<Type> NativeTypes
        {
            get => _nativeTypes;
            init => _nativeTypes = CreateNativeTypeSnapshot(value);
        }

        /// <summary>
        /// Creates a standalone @global() file for the selected NativeTypes.
        /// Call this when exporting editor declarations, outside script execution.
        /// </summary>
        public string GenerateNativeDeclarations() =>
            new Compiler.Backend.HostExportCatalog(_nativeTypes).DescribeNativeApi(_nativeTypes).Declarations();

        internal static NativeTypeSnapshot CreateNativeTypeSnapshot(IReadOnlyList<Type> value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value is NativeTypeSnapshot snapshot) return snapshot;
            if (value.Count == 0) return NativeTypeSnapshot.None;

            var copy = new Type[value.Count];
            var registrations = new NativeExportType.Registration[copy.Length];
            var names = new Dictionary<string, Type>(copy.Length, StringComparer.Ordinal);
            for (var i = 0; i < copy.Length; i++)
            {
                var type = value[i] ??
                    throw new ArgumentException("Native types cannot contain null.", nameof(value));
                var registration = NativeExportType.RequireHostNativeType(type, nameof(value));
                if (!names.TryAdd(registration.Name, type))
                    throw new ArgumentException(
                        $"Duplicate native type '{registration.Name}' from '{names[registration.Name].AssemblyQualifiedName}' and '{type.AssemblyQualifiedName}'.",
                        nameof(value));
                copy[i] = type;
                registrations[i] = registration;
            }
            return new NativeTypeSnapshot(copy, registrations);
        }
    }

    /// <summary>
    /// Mutable builder used by <see cref="EngineOptions.WithCompiler"/>.
    /// </summary>
    public sealed class CompilerOptionsBuilder
    {
        private string _extName;
        private int _maxDegreeOfParallelism;
        private IScriptSourceResolver _sourceResolver;
        private IReadOnlyList<Type> _nativeTypes;
        private List<Type> _pendingNativeTypes;

        /// <summary>
        /// Creates a mutable compiler-options builder from an immutable options snapshot.
        /// </summary>
        public CompilerOptionsBuilder(CompilerOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));

            Mode = options.Mode;
            _extName = options.ExtName;
            _maxDegreeOfParallelism = options.MaxDegreeOfParallelism;
            _sourceResolver = options.SourceResolver ?? FileScriptSourceResolver.Instance;
            _nativeTypes = options.NativeTypes;
        }

        /// <summary>
        /// Gets or sets the compilation mode.
        /// </summary>
        public CompilationMode Mode { get; set; }

        /// <summary>
        /// Gets or sets the script file extension.
        /// </summary>
        public string ExtName
        {
            get => _extName;
            set
            {
                if (value == null) throw new ArgumentNullException(nameof(value));
                if (!value.StartsWith('.')) value = "." + value;
                if (value.LastIndexOf('.') > 0)
                {
                    throw new ArgumentException("Extensions can only start with \".\" or provide a sense of an extension", nameof(value));
                }
                _extName = value;
            }
        }

        /// <summary>
        /// Gets or sets the maximum number of modules that may be parsed concurrently.
        /// </summary>
        public int MaxDegreeOfParallelism
        {
            get => _maxDegreeOfParallelism;
            set
            {
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), "The maximum degree of parallelism cannot be negative.");
                }
                _maxDegreeOfParallelism = value;
            }
        }

        /// <summary>
        /// Gets or sets the resolver used to locate and open imported script sources.
        /// </summary>
        public IScriptSourceResolver SourceResolver
        {
            get => _sourceResolver;
            set => _sourceResolver = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// Gets or sets the host native types enabled for this engine.
        /// </summary>
        public IReadOnlyList<Type> NativeTypes
        {
            get
            {
                if (_pendingNativeTypes != null)
                {
                    _nativeTypes = CompilerOptions.CreateNativeTypeSnapshot(_pendingNativeTypes);
                    _pendingNativeTypes = null;
                }
                return _nativeTypes;
            }
            set
            {
                _nativeTypes = CompilerOptions.CreateNativeTypeSnapshot(value);
                _pendingNativeTypes = null;
            }
        }

        /// <summary>
        /// Sets the compilation mode.
        /// </summary>
        public CompilerOptionsBuilder WithMode(CompilationMode value)
        {
            Mode = value;
            return this;
        }

        /// <summary>
        /// Sets the script file extension.
        /// </summary>
        public CompilerOptionsBuilder WithExtName(string value)
        {
            ExtName = value;
            return this;
        }

        /// <summary>
        /// Sets the maximum number of modules that may be parsed concurrently.
        /// </summary>
        public CompilerOptionsBuilder WithMaxDegreeOfParallelism(int value)
        {
            MaxDegreeOfParallelism = value;
            return this;
        }

        /// <summary>
        /// Sets the resolver used to locate and open imported script sources.
        /// </summary>
        public CompilerOptionsBuilder WithSourceResolver(IScriptSourceResolver value)
        {
            SourceResolver = value;
            return this;
        }

        /// <summary>
        /// Selects the exact host native types available to the compiler and engine.
        /// </summary>
        public CompilerOptionsBuilder WithNativeTypes(params Type[] nativeTypes)
        {
            NativeTypes = nativeTypes;
            return this;
        }

        /// <summary>
        /// Adds one host native type to the compiler and engine catalog.
        /// Types already listed are skipped.
        /// </summary>
        public CompilerOptionsBuilder AddNativeType<T>()
            where T : ScriptObject
        {
            var type = typeof(T);
            var pending = _pendingNativeTypes ??= new List<Type>(_nativeTypes);
            if (!pending.Contains(type)) pending.Add(type);
            return this;
        }

        /// <summary>
        /// Removes all host native types from the builder.
        /// Engine infrastructure types remain available.
        /// </summary>
        public CompilerOptionsBuilder ClearNativeTypes()
        {
            NativeTypes = Array.Empty<Type>();
            return this;
        }

        /// <summary>
        /// Adds every public <see cref="NativeTypeAttribute"/> type from the
        /// calling assembly to the host native-type catalog.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public CompilerOptionsBuilder AddNativeTypes()
        {
            return AddNativeTypes(Assembly.GetCallingAssembly());
        }

        /// <summary>
        /// Adds every public <see cref="NativeTypeAttribute"/> type from the
        /// given assemblies to the host native-type catalog. Types already listed
        /// are skipped. Infrastructure types from the engine assembly are ignored.
        /// </summary>
        public CompilerOptionsBuilder AddNativeTypes(params Assembly[] assemblies)
        {
            ArgumentNullException.ThrowIfNull(assemblies);
            NativeTypes = CollectNativeTypes(_pendingNativeTypes ?? _nativeTypes, assemblies);
            return this;
        }

        private static IReadOnlyList<Type> CollectNativeTypes(
            IReadOnlyList<Type> existing,
            Assembly[] assemblies)
        {
            var types = new List<Type>(existing.Count);
            var seen = new HashSet<Type>();
            for (var i = 0; i < existing.Count; i++)
            {
                if (seen.Add(existing[i]))
                {
                    types.Add(existing[i]);
                }
            }

            var engineAssembly = typeof(AuroraEngine).Assembly;
            for (var i = 0; i < assemblies.Length; i++)
            {
                var assembly = assemblies[i] ??
                    throw new ArgumentException("Assemblies cannot contain null.", nameof(assemblies));
                if (assembly == engineAssembly)
                {
                    continue;
                }

                var exported = assembly.GetExportedTypes();
                for (var t = 0; t < exported.Length; t++)
                {
                    var type = exported[t];
                    if (!IsHostNativeType(type) || !seen.Add(type))
                    {
                        continue;
                    }

                    types.Add(type);
                }
            }

            return types;
        }

        private static bool IsHostNativeType(Type type)
        {
            return NativeExportType.IsSelectableHostNativeType(type);
        }

        internal CompilerOptions ToOptions()
        {
            return new CompilerOptions
            {
                Mode = Mode,
                ExtName = ExtName,
                MaxDegreeOfParallelism = MaxDegreeOfParallelism,
                SourceResolver = SourceResolver,
                NativeTypes = NativeTypes
            };
        }
    }

    /// <summary>
    /// Compile-time optimization switches.
    /// </summary>
    public sealed record OptimizationOptions
    {
        /// <summary>
        /// Provides default compile-time optimization settings.
        /// </summary>
        public static readonly OptimizationOptions Default = new();

        /// <summary>
        /// Gets the optimization level used during code generation.
        /// </summary>
        public OptimizeOptions Level { get; init; } = OptimizeOptions.Release;

        /// <summary>
        /// Gets a value indicating whether the compiler may inline proven module-level
        /// const and enum values. Only side-effect-free primitive expressions are eligible.
        /// </summary>
        public bool EnableModuleConstInlining { get; init; }

        /// <summary>
        /// Gets a value indicating whether generated code records source line locations
        /// used to build script stack traces. Disabling this in release builds removes
        /// those runtime location writes. Debug builds always keep stack trace locations.
        /// </summary>
        public bool StackTrace { get; init; } = true;
    }

    /// <summary>
    /// Mutable builder used by <see cref="EngineOptions.WithOptimization"/>.
    /// </summary>
    public sealed class OptimizationOptionsBuilder
    {
        /// <summary>
        /// Creates a mutable optimization-options builder from an immutable options snapshot.
        /// </summary>
        public OptimizationOptionsBuilder(OptimizationOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));

            Level = options.Level;
            ModuleConstInlining = options.EnableModuleConstInlining;
            StackTrace = options.StackTrace;
        }

        /// <summary>
        /// Gets or sets the optimization level used during code generation.
        /// </summary>
        public OptimizeOptions Level { get; set; }

        /// <summary>
        /// Gets or sets whether eligible module-level const reads may be inlined.
        /// </summary>
        public bool ModuleConstInlining { get; set; }

        /// <summary>
        /// Gets or sets whether generated code records source line locations used to build script stack traces.
        /// Debug builds always keep stack trace locations even when this value is false.
        /// </summary>
        public bool StackTrace { get; set; } = true;

        /// <summary>
        /// Sets the optimization level used during code generation.
        /// </summary>
        public OptimizationOptionsBuilder WithLevel(OptimizeOptions value)
        {
            Level = value;
            return this;
        }

        /// <summary>
        /// Sets whether eligible module-level const reads may be inlined.
        /// </summary>
        public OptimizationOptionsBuilder WithModuleConstInlining(bool value)
        {
            ModuleConstInlining = value;
            return this;
        }

        /// <summary>
        /// Sets whether generated code records source line locations used to build script stack traces.
        /// </summary>
        public OptimizationOptionsBuilder WithStackTrace(bool value)
        {
            StackTrace = value;
            return this;
        }

        internal OptimizationOptions ToOptions()
        {
            return new OptimizationOptions
            {
                Level = Level,
                EnableModuleConstInlining = ModuleConstInlining,
                StackTrace = StackTrace
            };
        }
    }

    /// <summary>
    /// Generated output and emission settings.
    /// </summary>
    public sealed record OutputOptions
    {
        /// <summary>
        /// Provides default output and emission settings.
        /// </summary>
        public static readonly OutputOptions Default = new();

        /// <summary>
        /// Gets the target path for the generated script assembly when using Persistence mode.
        /// </summary>
        public string AssemblyFile { get; init; } = string.Empty;

        /// <summary>
        /// Gets a value indicating whether obfuscation (confusion) is enabled.
        /// </summary>
        public bool EnableConfused { get; init; }
    }

    /// <summary>
    /// Mutable builder used by <see cref="EngineOptions.WithOutput"/>.
    /// </summary>
    public sealed class OutputOptionsBuilder
    {
        private string _assemblyOut;

        /// <summary>
        /// Creates a mutable output-options builder from an immutable options snapshot.
        /// </summary>
        public OutputOptionsBuilder(OutputOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));

            _assemblyOut = options.AssemblyFile;
            Confused = options.EnableConfused;
        }

        /// <summary>
        /// Gets or sets the target path for the generated script assembly when using Persistence mode.
        /// </summary>
        public string AssemblyFile
        {
            get => _assemblyOut;
            set => _assemblyOut = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// Gets or sets whether obfuscation is enabled for generated output.
        /// </summary>
        public bool Confused { get; set; }

        /// <summary>
        /// Sets the target path for the generated script assembly when using Persistence mode.
        /// </summary>
        public OutputOptionsBuilder WithAssemblyFile(string value)
        {
            AssemblyFile = value;
            return this;
        }

        /// <summary>
        /// Sets whether obfuscation is enabled for generated output.
        /// </summary>
        public OutputOptionsBuilder WithConfused(bool value)
        {
            Confused = value;
            return this;
        }

        internal OutputOptions ToOptions()
        {
            return new OutputOptions
            {
                AssemblyFile = AssemblyFile,
                EnableConfused = Confused
            };
        }
    }
}
