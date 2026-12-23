using AuroraScript;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Core;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace AuroraScript.Compiler.Backend
{
    /// <summary>
    /// Immutable compiler view of source-generated host exports.
    /// </summary>
    internal sealed partial class HostExportCatalog
    {
        private readonly Dictionary<ExportKey, HostExportDescriptor> _exports;
        private readonly Dictionary<ExportKey, FieldInfo> _constants;
        private Dictionary<ExportKey, List<AuroraGeneratedExportAttribute>> _dynamicSignatures;

        private readonly Dictionary<string, string> _packageTypeNames;
        private Dictionary<ClosureFunction, HostExportDescriptor> _loadedNativeExports;

        internal HostExportDescriptor GetLoadedNative(ClosureFunction closure)
        {
            _loadedNativeExports ??= new();
            if (!_loadedNativeExports.TryGetValue(closure, out var descriptor))
                _loadedNativeExports[closure] = descriptor = LoadedImportFacts.CreateNativeDescriptor(closure);
            return descriptor;
        }

        // Cache only the exported descriptors. Loaded closures and CLR method lookups
        // belong to one compilation and must never be retained by an options snapshot.
        private static readonly HostExportCatalog Builtins = new();
        private static readonly ConditionalWeakTable<EngineOptions, Lazy<HostExportCatalog>> Catalogs = new();

        internal static HostExportCatalog Metadata(EngineOptions options) =>
            options.Compiler.NativeTypes.Count == 0 && options.Packages.Count == 0
                ? Builtins
                : Catalogs.GetValue(options, static key => new Lazy<HostExportCatalog>(
                    () => new HostExportCatalog(key.Compiler.NativeTypes, key.Packages))).Value;

        internal static HostExportCatalog ForCompilation(EngineOptions options) =>
            new HostExportCatalog(Metadata(options), options.Runtime);

        private HostExportCatalog()
        {
            _exports = new();
            _constants = new();
            _nativeObjects = new(StringComparer.Ordinal);
            _nativeObjectsByClrType = new();
            _packageTypeNames = new(ScriptPath.Comparer);
            AddAssembly(typeof(AuroraEngine).Assembly);
        }

        private HostExportCatalog(HostExportCatalog metadata, RuntimeOptions runtimeOptions)
        {
            _exports = metadata._exports;
            _constants = metadata._constants;
            _dynamicSignatures = metadata._dynamicSignatures;
            _nativeObjects = metadata._nativeObjects;
            _nativeObjectsByClrType = metadata._nativeObjectsByClrType;
            _packageTypeNames = metadata._packageTypeNames;
            ClrTypes = new ClrTypeCatalog(runtimeOptions);
        }

        public HostExportCatalog(IReadOnlyList<Type> nativeTypes)
            : this(nativeTypes, Array.Empty<NativePackageDefinition>(), RuntimeOptions.Default)
        {
        }

        public HostExportCatalog(
            IReadOnlyList<Type> nativeTypes,
            IReadOnlyList<NativePackageDefinition> packages,
            RuntimeOptions runtimeOptions = null)
            : this(Builtins, runtimeOptions ?? RuntimeOptions.Default)
        {
            ArgumentNullException.ThrowIfNull(nativeTypes);
            ArgumentNullException.ThrowIfNull(packages);
            if (nativeTypes.Count == 0 && packages.Count == 0) return;

            Dictionary<Assembly, HashSet<Type>> assemblies = null;
            void Select(Type type)
            {
                if (type.Assembly == typeof(AuroraEngine).Assembly) return;
                assemblies ??= new();
                if (!assemblies.TryGetValue(type.Assembly, out var selected))
                    assemblies.Add(type.Assembly, selected = new());
                selected.Add(type);
            }

            foreach (var type in nativeTypes)
                Select(type ?? throw new ArgumentException("Native types cannot contain null.", nameof(nativeTypes)));

            if (packages.Count != 0)
            {
                _packageTypeNames = new(ScriptPath.Comparer);
                foreach (var package in packages)
                {
                    if (package == null)
                        throw new ArgumentException("Native packages cannot contain null.", nameof(packages));
                    Select(package.NativeType);
                    _packageTypeNames[package.Reference.FullPath] = package.TypeName;
                    _packageTypeNames[package.ModulePath] = package.TypeName;
                }
            }

            if (assemblies == null) return;
            _exports = new(Builtins._exports);
            _constants = new(Builtins._constants);
            _nativeObjects = new(Builtins._nativeObjects, StringComparer.Ordinal);
            _nativeObjectsByClrType = new(Builtins._nativeObjectsByClrType);
            foreach (var entry in assemblies) AddAssembly(entry.Key, entry.Value);
            foreach (var type in nativeTypes)
            {
                if (!TryGetNativeObject(type, out var descriptor) ||
                    descriptor.TypeName != type.GetCustomAttribute<NativeTypeAttribute>(false)?.TypeName)
                    throw new InvalidOperationException($"Missing generated NativeType metadata for '{type.FullName}'.");
                descriptor.CompleteInheritance(this);
            }
            foreach (var field in _constants.Values)
                if ((typeof(ScriptObject).IsAssignableFrom(field.FieldType) || typeof(IAuroraNativeInstance).IsAssignableFrom(field.FieldType)) &&
                    !TryGetNativeObject(field.FieldType, out _))
                    throw new InvalidOperationException($"Register NativeType '{field.FieldType.Name}' for '{field.DeclaringType.Name}.{field.Name}'.");
        }

        internal ClrTypeCatalog ClrTypes { get; }

        public bool TryGetGlobal(
            string globalName,
            string memberName,
            out HostExportDescriptor descriptor)
        {
            if (_exports.TryGetValue(new ExportKey(globalName, memberName), out descriptor) &&
                IsSelectedOwner(globalName, descriptor.Method.DeclaringType)) return true;
            descriptor = null;
            return false;
        }

        public bool TryGetConstant(
            string globalName,
            string memberName,
            out FieldInfo field)
        {
            if (_constants.TryGetValue(new ExportKey(globalName, memberName), out field) &&
                IsSelectedOwner(globalName, field.DeclaringType)) return true;
            field = null;
            return false;
        }

        // The engine assembly also contains optional package implementations.
        // Its presence in the shared index does not make the package a global.
        private bool IsSelectedOwner(string name, Type declaringType)
        {
            return _nativeObjects.TryGetValue(name, out var owner)
                ? owner.DeclaringType == declaringType
                : _packageTypeNames.ContainsValue(name);
        }

        public bool TryGetPackageTypeName(ScriptSourceReference reference, out string typeName)
        {
            typeName = null;
            return !string.IsNullOrEmpty(reference.FullPath) &&
                _packageTypeNames.TryGetValue(reference.FullPath, out typeName);
        }

        public bool TryResolveExportOwner(
            BoundName binding,
            string alias,
            IReadOnlyList<ImportDeclaration> imports,
            out string ownerName)
        {
            ownerName = null;
            if (string.IsNullOrEmpty(alias) ||
                binding.IsLocal ||
                binding.IsContext ||
                binding.Upvalue.IsValid)
            {
                return false;
            }

            if (binding.IsUnshadowedGlobal)
            {
                if (binding.Name == null || !_nativeObjects.ContainsKey(binding.Name)) return false;
                ownerName = binding.Name;
                return true;
            }

            if (imports == null)
            {
                return false;
            }

            for (var i = 0; i < imports.Count; i++)
            {
                var import = imports[i];
                if (import.Include ||
                    import.Name?.Value != alias ||
                    string.IsNullOrEmpty(import.Reference.FullPath))
                {
                    continue;
                }

                return TryGetPackageTypeName(import.Reference, out ownerName);
            }

            return false;
        }

        private void AddAssembly(Assembly assembly, HashSet<Type> selectedTypes = null)
        {
            AddNativeObjects(assembly, selectedTypes);
            foreach (var attribute in assembly.GetCustomAttributes<AuroraGeneratedConstantAttribute>())
            {
                if (selectedTypes != null && !selectedTypes.Contains(attribute.DeclaringType))
                {
                    continue;
                }

                var field = attribute.DeclaringType.GetField(
                    attribute.FieldName,
                    BindingFlags.Public | BindingFlags.Static);
                if (field == null || !(field.IsInitOnly || field.IsLiteral) ||
                    !typeof(IAuroraNativeInstance).IsAssignableFrom(field.FieldType) &&
                    ClrTypeCatalog.GetFlowType(field.FieldType) is not (FlowValueType.Boolean or FlowValueType.String or
                        FlowValueType.Number or FlowValueType.Int32 or FlowValueType.UInt32 or FlowValueType.Int64 or FlowValueType.UInt64))
                {
                    throw new InvalidOperationException(
                        $"Generated Aurora constant '{attribute.GlobalName}.{attribute.MemberName}' " +
                        $"does not resolve to a supported public static readonly or const field.");
                }

                var key = new ExportKey(
                    attribute.GlobalName,
                    attribute.MemberName);
                if (_exports.ContainsKey(key) ||
                    !_constants.TryAdd(key, field))
                {
                    throw new InvalidOperationException(
                        $"Duplicate generated Aurora constant " +
                        $"'{attribute.GlobalName}.{attribute.MemberName}'.");
                }
            }

            var attributes = assembly
                .GetCustomAttributes<AuroraGeneratedExportAttribute>();
            foreach (var attribute in attributes)
            {
                if (selectedTypes != null && !selectedTypes.Contains(attribute.DeclaringType))
                {
                    continue;
                }

                if (attribute.DeclarationOnly)
                {
                    // Only application types can be exported as an @global file.
                    if (selectedTypes != null)
                    {
                        var dynamicKey = new ExportKey(attribute.GlobalName, attribute.MemberName);
                        if (!(_dynamicSignatures ??= new()).TryGetValue(dynamicKey, out var signatures))
                            _dynamicSignatures.Add(dynamicKey, signatures = new());
                        signatures.Add(attribute);
                    }
                    continue;
                }

                var method = ResolveCoreMethod(attribute);
                if (method == null)
                {
                    throw new InvalidOperationException(
                        $"Generated Aurora export '{attribute.GlobalName}.{attribute.MemberName}' " +
                        $"does not resolve to a public static Core method.");
                }

                var descriptor = new HostExportDescriptor(
                    method,
                    attribute.ReturnKind,
                    (AuroraExportValueKind[])attribute.ParameterKinds.Clone(),
                    attribute.TakesContext,
                    attribute.TakesThisObject,
                    attribute.UseDynamicForExtraArguments);
                var key = new ExportKey(
                    attribute.GlobalName,
                    attribute.MemberName);
                if (_constants.ContainsKey(key))
                {
                    throw new InvalidOperationException(
                        $"Duplicate generated Aurora export " +
                        $"'{attribute.GlobalName}.{attribute.MemberName}'.");
                }
                if (_exports.TryGetValue(key, out var existing))
                {
                    var adapter = method.GetCustomAttribute<ExportAttribute>()?.DynamicAdapter;
                    if (string.IsNullOrWhiteSpace(adapter) ||
                        existing.Method.DeclaringType != method.DeclaringType ||
                        !StringComparer.Ordinal.Equals(
                            existing.Method.GetCustomAttribute<ExportAttribute>()?.DynamicAdapter,
                            adapter))
                    {
                        throw new InvalidOperationException(
                            $"Duplicate generated Aurora export " +
                            $"'{attribute.GlobalName}.{attribute.MemberName}'.");
                    }
                    for (var overload = existing; overload != null; overload = overload.NextOverload)
                    {
                        if (overload.ParameterKinds.AsSpan().SequenceEqual(descriptor.ParameterKinds))
                        {
                            throw new InvalidOperationException(
                                $"Duplicate generated Aurora export " +
                                $"'{attribute.GlobalName}.{attribute.MemberName}'.");
                        }
                    }
                    descriptor.NextOverload = existing.NextOverload;
                    existing.NextOverload = descriptor;
                }
                else
                {
                    _exports.Add(key, descriptor);
                }
            }

            if (selectedTypes != null) return; // Primitive factories are engine-owned.
            foreach (var owner in _nativeObjects.Values)
            {
                if (owner.FactoryMemberName != null && (!owner.IsValueReceiver ||
                    !TryGetGlobal(owner.TypeName, owner.FactoryMemberName, out var factory) ||
                    factory.Method.DeclaringType != owner.DeclaringType ||
                    factory.Method.ReturnType != owner.ClrType || factory.TakesThisObject))
                    throw new InvalidOperationException($"Invalid generated primitive factory for '{owner.TypeName}'.");
            }
        }

        private static MethodInfo ResolveCoreMethod(
            AuroraGeneratedExportAttribute attribute)
        {
            var methods = attribute.DeclaringType.GetMethods(
                BindingFlags.Public | BindingFlags.Static);
            foreach (var method in methods)
            {
                if (!StringComparer.Ordinal.Equals(method.Name, attribute.MethodName) ||
                    !MatchesClrType(attribute.ReturnKind, method.ReturnType))
                {
                    continue;
                }

                var export = method.GetCustomAttribute<ExportAttribute>();
                if (export == null ||
                    !StringComparer.Ordinal.Equals(
                        GetScriptName(export.ScriptName, method.Name),
                        attribute.MemberName))
                {
                    continue;
                }

                var parameters = method.GetParameters();
                var expectedCount = attribute.ParameterKinds.Length +
                    (attribute.TakesContext ? 1 : 0) +
                    (attribute.TakesThisObject ? 1 : 0);
                if (parameters.Length != expectedCount)
                {
                    continue;
                }

                var index = 0;
                if (attribute.TakesContext &&
                    parameters[index++].ParameterType != typeof(ScriptContext))
                {
                    continue;
                }
                if (attribute.TakesThisObject &&
                    parameters[index++].ParameterType != typeof(ScriptObject))
                {
                    continue;
                }

                var matches = true;
                for (var i = 0; i < attribute.ParameterKinds.Length; i++)
                {
                    if (!MatchesClrType(
                            attribute.ParameterKinds[i],
                            parameters[index + i].ParameterType))
                    {
                        matches = false;
                        break;
                    }
                }
                if (matches)
                {
                    return method;
                }
            }

            return null;
        }

        private static string GetScriptName(string scriptName, string methodName)
        {
            if (!string.IsNullOrWhiteSpace(scriptName))
            {
                return scriptName;
            }
            if (methodName.EndsWith("Core", StringComparison.Ordinal) &&
                methodName.Length > 4)
            {
                methodName = methodName.Substring(0, methodName.Length - 4);
            }
            return methodName.Length == 0
                ? methodName
                : char.ToLowerInvariant(methodName[0]) + methodName.Substring(1);
        }

        private static bool MatchesClrType(
            AuroraExportValueKind kind,
            Type type)
        {
            return kind switch
            {
                AuroraExportValueKind.Object => typeof(ScriptObject).IsAssignableFrom(type),
                AuroraExportValueKind.NativeObject => !typeof(ScriptObject).IsAssignableFrom(type) &&
                    typeof(IAuroraNativeInstance).IsAssignableFrom(type),
                _ => type == GetClrType(kind)
            };
        }

        private static Type GetClrType(AuroraExportValueKind kind)
        {
            return kind switch
            {
                AuroraExportValueKind.Void => typeof(void),
                AuroraExportValueKind.Float32 => typeof(float),
                AuroraExportValueKind.Number => typeof(double),
                AuroraExportValueKind.Int8 => typeof(sbyte),
                AuroraExportValueKind.UInt8 => typeof(byte),
                AuroraExportValueKind.Int16 => typeof(short),
                AuroraExportValueKind.UInt16 => typeof(ushort),
                AuroraExportValueKind.UInt32 => typeof(uint),
                AuroraExportValueKind.Int32 => typeof(int),
                AuroraExportValueKind.Int64 => typeof(long),
                AuroraExportValueKind.UInt64 => typeof(ulong),
                AuroraExportValueKind.Boolean => typeof(bool),
                AuroraExportValueKind.String => typeof(string),
                AuroraExportValueKind.Object => typeof(ScriptObject),
                AuroraExportValueKind.Datum => typeof(ScriptDatum),
                AuroraExportValueKind.DatumParams => typeof(ScriptDatum[]),
                AuroraExportValueKind.DatumSpan => typeof(ReadOnlySpan<ScriptDatum>),
                AuroraExportValueKind.NumberParams => typeof(double[]),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }

        private readonly record struct ExportKey(string GlobalName, string MemberName);
    }

    internal sealed class HostExportDescriptor
    {
        private readonly ParameterInfo[] _parameters;
        internal ParameterInfo[] Parameters => _parameters;
        public HostExportDescriptor(
            MethodInfo method,
            AuroraExportValueKind returnKind,
            AuroraExportValueKind[] parameterKinds,
            bool takesContext = false,
            bool takesThisObject = false,
            bool useDynamicForExtraArguments = false,
            ScriptDatum[] runtimeDefaults = null)
        {
            RuntimeDefaults = runtimeDefaults;
            Method = method ?? throw new ArgumentNullException(nameof(method));
            ReturnsNonNull = HasNonNullReturn(method, returnKind);
            ReturnKind = returnKind;
            ParameterKinds = parameterKinds ?? throw new ArgumentNullException(nameof(parameterKinds));
            TakesContext = takesContext;
            TakesThisObject = takesThisObject;
            UseDynamicForExtraArguments = useDynamicForExtraArguments;
            _parameters = method.GetParameters();
            var export = method.GetCustomAttribute<ExportAttribute>();
            UsesGeneratedAdapter = export != null && string.IsNullOrEmpty(export.DynamicAdapter);
            CallableTypeName = string.IsNullOrWhiteSpace(export?.CallableType)
                ? null
                : export.CallableType;
            CallableArgumentFromEnd = export?.CallableArgumentFromEnd ?? 0;
            CallableObjectArgumentsAllowNull =
                export?.CallableObjectArgumentsAllowNull == true;
            if (CallableArgumentFromEnd < 0)
            {
                throw new InvalidOperationException(
                    $"Export '{method.DeclaringType?.FullName}.{method.Name}' has a negative callable argument position.");
            }
            RequiredScriptParameterCount = TakesDatumSpan ? 0 :
                runtimeDefaults != null ? parameterKinds.Length - runtimeDefaults.Length :
                CountRequiredScriptParameters(_parameters, takesContext, takesThisObject);
        }

        internal static bool HasNonNullReturn(MethodInfo method, AuroraExportValueKind kind) =>
            kind is AuroraExportValueKind.String or AuroraExportValueKind.Object &&
            method.ReturnParameter.IsDefined(typeof(System.Diagnostics.CodeAnalysis.NotNullAttribute), false);

        internal bool ReturnsNonNull { get; }
        internal ScriptDatum[] RuntimeDefaults { get; }
        internal bool UsesGeneratedAdapter { get; }
        internal bool ImportedNative { get; init; }
        public MethodInfo Method { get; }
        public AuroraExportValueKind ReturnKind { get; }
        public AuroraExportValueKind[] ParameterKinds { get; }
        public bool TakesContext { get; }
        public bool TakesThisObject { get; }
        public bool TakesDatumSpan => ParameterKinds is [AuroraExportValueKind.DatumSpan];
        public bool UseDynamicForExtraArguments { get; }
        public int RequiredScriptParameterCount { get; }
        public string CallableTypeName { get; }
        public int CallableArgumentFromEnd { get; }
        public bool CallableObjectArgumentsAllowNull { get; }
        internal HostExportDescriptor NextOverload { get; set; }

        internal ParameterInfo GetScriptParameter(int index) =>
            _parameters[(TakesContext ? 1 : 0) + (TakesThisObject ? 1 : 0) + index];

        public Type GetScriptParameterType(int index) => GetScriptParameter(index).ParameterType;

        private static int CountRequiredScriptParameters(
            ParameterInfo[] parameters,
            bool takesContext,
            bool takesThisObject)
        {
            var start = 0;
            if (takesContext)
            {
                start++;
            }
            if (takesThisObject)
            {
                start++;
            }

            var required = 0;
            for (var i = start; i < parameters.Length; i++)
            {
                if (parameters[i].HasDefaultValue)
                {
                    break;
                }

                required++;
            }

            return required;
        }
    }
}
