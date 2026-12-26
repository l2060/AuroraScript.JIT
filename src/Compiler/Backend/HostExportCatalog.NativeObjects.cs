using AuroraScript.Hosting;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace AuroraScript.Compiler.Backend
{
    internal sealed partial class HostExportCatalog
    {
        private readonly Dictionary<string, HostNativeObjectDescriptor> _nativeObjects;
        private readonly Dictionary<Type, HostNativeObjectDescriptor> _nativeObjectsByClrType;

        internal NativeMembers RequirePlain(object instance)
        {
            var type = instance.GetType();
            if (!_nativeObjectsByClrType.TryGetValue(type, out var descriptor))
            {
                var declared = NativeExportType.GetDeclaration(type).Type;
                if (declared != null) _nativeObjectsByClrType.TryGetValue(declared, out descriptor);
            }
            return descriptor?.Plain ??
                throw new AuroraRuntimeException($"NativeType '{type.FullName}' is not registered in this engine.");
        }

        /// <summary>
        /// Resolves an instantiable native object type by its script constructor name.
        /// </summary>
        public bool TryGetNativeObject(
            string typeName,
            out HostNativeObjectDescriptor descriptor)
        {
            if (typeName == null)
            {
                descriptor = null;
                return false;
            }
            if (_nativeObjects.TryGetValue(typeName, out descriptor) && !descriptor.IsValueReceiver) return true;
            descriptor = null;
            return false;
        }

        /// <summary>
        /// Resolves the native object type a proven CLR reference points at, which lets
        /// the compiler keep chaining direct member access across method returns.
        /// </summary>
        public bool TryGetNativeObject(
            Type clrType,
            out HostNativeObjectDescriptor descriptor)
        {
            if (clrType == null)
            {
                descriptor = null;
                return false;
            }
            if (_nativeObjectsByClrType.TryGetValue(clrType, out descriptor) && !descriptor.IsValueReceiver) return true;
            descriptor = null;
            return false;
        }

        public bool TryGetNativeValue(FlowValueType type, out HostNativeObjectDescriptor descriptor)
        {
            descriptor = null;
            var clrType = type switch
            {
                FlowValueType.String => typeof(string),
                FlowValueType.Boolean => typeof(bool),
                FlowValueType.Number or FlowValueType.Int32 or FlowValueType.UInt32 => typeof(double),
                FlowValueType.Int64 => typeof(long),
                FlowValueType.UInt64 => typeof(ulong),
                _ => null
            };
            return clrType != null && _nativeObjectsByClrType.TryGetValue(clrType, out descriptor) && descriptor.IsValueReceiver;
        }

        public bool TryGetValueFactory(string name, out HostExportDescriptor factory)
        {
            factory = null;
            return name != null && _nativeObjects.TryGetValue(name, out var owner) && owner.IsValueReceiver &&
                owner.FactoryMemberName != null && TryGetGlobal(name, owner.FactoryMemberName, out factory);
        }

        private void AddNativeObjects(Assembly assembly, HashSet<Type> selectedTypes)
        {
            var hasObjects = false;
            foreach (var attribute in
                assembly.GetCustomAttributes<AuroraGeneratedNativeObjectAttribute>())
            {
                if (selectedTypes != null && !selectedTypes.Contains(attribute.ObjectType))
                {
                    continue;
                }

                if (attribute.ReceiverType != null
                    ? !IsPrimitiveReceiver(attribute.ReceiverType) || attribute.Constructible ||
                        attribute.ObjectType.Assembly != typeof(ScriptObject).Assembly
                    : !(typeof(IAuroraNativeInstance).IsAssignableFrom(attribute.ObjectType) ||
                          attribute.ObjectType.Assembly == typeof(ScriptObject).Assembly &&
                          typeof(ScriptObject).IsAssignableFrom(attribute.ObjectType)))
                {
                    throw new InvalidOperationException(
                        $"Generated Aurora native object '{attribute.TypeName}' does not " +
                        $"resolve to a generated native instance type or an engine-owned value receiver.");
                }

                var constructor = attribute.Constructible
                    ? ResolveConstructor(attribute)
                    : null;
                if (attribute.Constructible && constructor == null)
                {
                    throw new InvalidOperationException(
                        $"Generated Aurora native object '{attribute.TypeName}' does not " +
                        $"resolve to a public constructor.");
                }

                var descriptor = new HostNativeObjectDescriptor(
                    attribute.TypeName,
                    attribute.ObjectType,
                    constructor,
                    (AuroraExportValueKind[])attribute.ConstructorParameterKinds.Clone(),
                    attribute.ReceiverType) { FactoryMemberName = attribute.FactoryMemberName };
                if (!_nativeObjects.TryAdd(attribute.TypeName, descriptor))
                {
                    throw new InvalidOperationException(
                        $"Duplicate generated Aurora native object '{attribute.TypeName}'.");
                }
                if (!_nativeObjectsByClrType.TryAdd(descriptor.ClrType, descriptor))
                    throw new InvalidOperationException($"Duplicate generated Aurora native receiver '{descriptor.ClrType}'.");
                hasObjects = true;
            }

            if (!hasObjects)
            {
                return;
            }

            foreach (var attribute in
                assembly.GetCustomAttributes<AuroraGeneratedNativeFieldAttribute>())
            {
                if (selectedTypes != null && !selectedTypes.Contains(attribute.DeclaringType))
                {
                    continue;
                }

                if (!_nativeObjects.TryGetValue(attribute.TypeName, out var owner) ||
                    owner.DeclaringType != attribute.DeclaringType)
                {
                    continue;
                }

                var field = attribute.DeclaringType.GetField(
                    attribute.FieldName,
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (field == null ||
                    !MatchesClrType(attribute.Kind, field.FieldType))
                {
                    throw new InvalidOperationException(
                        $"Generated Aurora native field '{attribute.TypeName}.{attribute.MemberName}' " +
                        $"does not resolve to a public instance field.");
                }

                owner.AddField(new HostNativeFieldDescriptor(
                    attribute.MemberName,
                    field,
                    attribute.Kind,
                    attribute.IsReadOnly || field.IsInitOnly));
                owner.Plain?.AddField(attribute, field);
            }

            // The generator groups overloads by owner. Keep the reflection
            // snapshot local to this pass, including when a type occurs again.
            HostNativeObjectDescriptor lastOwner = null;
            MethodInfo[] methods = null;
            foreach (var attribute in
                assembly.GetCustomAttributes<AuroraGeneratedNativeMethodAttribute>())
            {
                if (selectedTypes != null && !selectedTypes.Contains(attribute.DeclaringType))
                {
                    continue;
                }

                if (!_nativeObjects.TryGetValue(attribute.TypeName, out var owner) ||
                    owner.DeclaringType != attribute.DeclaringType)
                {
                    continue;
                }

                if (owner != lastOwner)
                {
                    lastOwner = owner;
                    methods = owner.DeclaringType.GetMethods(BindingFlags.Public | BindingFlags.DeclaredOnly |
                        (owner.IsValueReceiver ? BindingFlags.Static : BindingFlags.Instance));
                }
                var method = ResolveInstanceMethod(attribute, owner, methods);
                if (method == null)
                {
                    throw new InvalidOperationException(
                        $"Generated Aurora native method '{attribute.TypeName}.{attribute.MemberName}' " +
                        $"does not resolve to a public instance Core method.");
                }

                owner.AddMethod(new HostNativeMethodDescriptor(
                    attribute.MemberName,
                    method,
                    attribute.ReturnKind,
                    (AuroraExportValueKind[])attribute.ParameterKinds.Clone(),
                    attribute.TakesContext,
                    owner.IsValueReceiver,
                    attribute.IsGetter,
                    attribute.IsSetter,
                    attribute.UseDynamicForExtraArguments));
                owner.Plain?.AddMethod(attribute);
            }
        }

        private static ConstructorInfo ResolveConstructor(
            AuroraGeneratedNativeObjectAttribute attribute)
        {
            ConstructorInfo selected = null;
            foreach (var constructor in attribute.ObjectType.GetConstructors(
                BindingFlags.Public | BindingFlags.Instance))
            {
                // Object kinds do not distinguish two different host reference types.
                if (!constructor.IsDefined(typeof(ExportAttribute), inherit: false)) continue;
                var parameters = constructor.GetParameters();
                if (parameters.Length != attribute.ConstructorParameterKinds.Length)
                {
                    continue;
                }

                var matches = true;
                for (var i = 0; i < parameters.Length; i++)
                {
                    if (!MatchesClrType(
                            attribute.ConstructorParameterKinds[i],
                            parameters[i].ParameterType))
                    {
                        matches = false;
                        break;
                    }
                }
                if (matches)
                {
                    if (selected != null)
                        throw new InvalidOperationException($"Ambiguous exported constructor for '{attribute.TypeName}'.");
                    selected = constructor;
                }
            }

            return selected;
        }

        private static MethodInfo ResolveInstanceMethod(
            AuroraGeneratedNativeMethodAttribute attribute, HostNativeObjectDescriptor owner, MethodInfo[] methods)
        {
            MethodInfo selected = null;
            foreach (var method in methods)
            {
                if (!StringComparer.Ordinal.Equals(method.Name, attribute.MethodName) ||
                    !MatchesClrType(attribute.ReturnKind, method.ReturnType))
                {
                    continue;
                }

                var receiverExport = method.GetCustomAttribute<ReceiverExportAttribute>();
                var objectExport = method.GetCustomAttribute<ExportAttribute>();
                if ((owner.IsValueReceiver && receiverExport == null) ||
                    (!owner.IsValueReceiver && objectExport == null) ||
                    GetScriptName(receiverExport?.ScriptName ?? objectExport?.ScriptName, method.Name) != attribute.MemberName ||
                    (receiverExport?.IsGetter ?? objectExport?.IsGetter) != attribute.IsGetter ||
                    (objectExport?.IsSetter ?? false) != attribute.IsSetter)
                {
                    continue;
                }

                var parameters = method.GetParameters();
                var expectedCount = attribute.ParameterKinds.Length +
                    (attribute.TakesContext ? 1 : 0) + (owner.IsValueReceiver ? 1 : 0);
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
                if (owner.IsValueReceiver)
                {
                    var receiverType = attribute.ReceiverType ?? owner.ClrType;
                    if (receiverType != owner.ClrType &&
                        !(owner.ClrType == typeof(double) && (receiverType == typeof(int) || receiverType == typeof(uint)))) continue;
                    if (parameters[index++].ParameterType != receiverType) continue;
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
                    if (selected != null)
                        throw new InvalidOperationException($"Ambiguous native export '{attribute.TypeName}.{attribute.MemberName}'.");
                    selected = method;
                }
            }

            return selected;
        }

        private static bool IsPrimitiveReceiver(Type type) => type == typeof(string) || type == typeof(bool) || type == typeof(double) ||
            type == typeof(long) || type == typeof(ulong);
    }

    /// <summary>
    /// Compiler view of one host native object type or engine-owned primitive receiver.
    /// </summary>
    internal sealed class HostNativeObjectDescriptor
    {
        // A materialized script closure has exact CLR storage but no public native constructor.
        internal static readonly HostNativeObjectDescriptor Closure =
            new("Function", typeof(ClosureFunction), null, Array.Empty<AuroraExportValueKind>());

        private readonly Dictionary<string, HostNativeFieldDescriptor> _fields;
        private readonly Dictionary<string, HostNativeMethodDescriptor> _methods;
        private readonly Dictionary<string, HostNativeMethodDescriptor> _getters;
        private readonly Dictionary<string, HostNativeMethodDescriptor> _setters;

        public HostNativeObjectDescriptor(
            string typeName,
            Type clrType,
            ConstructorInfo constructor,
            AuroraExportValueKind[] constructorParameterKinds,
            Type receiverType = null)
        {
            TypeName = typeName ?? throw new ArgumentNullException(nameof(typeName));
            DeclaringType = clrType ?? throw new ArgumentNullException(nameof(clrType));
            ClrType = receiverType ?? clrType;
            IsValueReceiver = receiverType != null;
            Constructor = constructor;
            ConstructorParameterKinds = constructorParameterKinds ??
                throw new ArgumentNullException(nameof(constructorParameterKinds));
            ConstructorParameters = constructor?.GetParameters() ?? Array.Empty<ParameterInfo>();
            RequiredConstructorParameterCount = CountRequiredParameters(ConstructorParameters, 0);
            _fields = new Dictionary<string, HostNativeFieldDescriptor>(StringComparer.Ordinal);
            _methods = new Dictionary<string, HostNativeMethodDescriptor>(StringComparer.Ordinal);
            _getters = new Dictionary<string, HostNativeMethodDescriptor>(StringComparer.Ordinal);
            _setters = new Dictionary<string, HostNativeMethodDescriptor>(StringComparer.Ordinal);
            if (!IsValueReceiver && !typeof(ScriptObject).IsAssignableFrom(ClrType))
                Plain = new NativeMembers(ClrType);
            if (typeof(IAuroraNativeIndexer).IsAssignableFrom(ClrType))
            {
                var map = ClrType.GetInterfaceMap(typeof(IAuroraNativeIndexer));
                for (var i = 0; i < map.InterfaceMethods.Length; i++)
                {
                    if (map.InterfaceMethods[i].Name == "get_Item") IndexGetter = map.TargetMethods[i].IsPublic ? map.TargetMethods[i] : map.InterfaceMethods[i];
                    if (map.InterfaceMethods[i].Name == "set_Item") IndexSetter = map.TargetMethods[i].IsPublic ? map.TargetMethods[i] : map.InterfaceMethods[i];
                }
            }
        }

        public string TypeName { get; }
        internal NativeMembers Plain { get; }

        // Complete after every selected assembly has contributed its declarations.
        internal void CompleteInheritance(HostExportCatalog catalog)
        {
            if (Plain == null || Plain.IsComplete) return;
            var baseType = NativeExportType.GetDeclaration(ClrType.BaseType).Type;
            if (baseType != null)
            {
                if (!catalog.TryGetNativeObject(baseType, out var parent) || parent.Plain == null)
                    throw new InvalidOperationException($"Register native base '{baseType}' together with '{ClrType}'.");
                parent.CompleteInheritance(catalog);
                Plain.Inherit(parent.Plain);
                foreach (var pair in parent._fields) _fields.Add(pair.Key, pair.Value);
                foreach (var pair in parent._methods) _methods.Add(pair.Key, pair.Value);
                foreach (var pair in parent._getters) _getters.Add(pair.Key, pair.Value);
                foreach (var pair in parent._setters) _setters.Add(pair.Key, pair.Value);
            }
            Plain.Complete();
        }
        public Type ClrType { get; }
        public Type DeclaringType { get; }
        public bool IsValueReceiver { get; }
        public MethodInfo IndexGetter { get; }
        public MethodInfo IndexSetter { get; }
        public string FactoryMemberName { get; internal set; }
        public ConstructorInfo Constructor { get; }
        internal ParameterInfo[] ConstructorParameters { get; }
        public AuroraExportValueKind[] ConstructorParameterKinds { get; }
        public int RequiredConstructorParameterCount { get; }

        internal IEnumerable<HostNativeFieldDescriptor> Fields => _fields.Values;
        internal IEnumerable<HostNativeMethodDescriptor> Getters => _getters.Values;
        internal IEnumerable<HostNativeMethodDescriptor> Methods => _methods.Values;

        public bool TryGetField(string name, out HostNativeFieldDescriptor field)
        {
            if (name == null)
            {
                field = null;
                return false;
            }
            return _fields.TryGetValue(name, out field);
        }

        public bool TryGetMethod(string name, out HostNativeMethodDescriptor method)
        {
            if (name == null)
            {
                method = null;
                return false;
            }
            return _methods.TryGetValue(name, out method);
        }

        public bool TryGetGetter(string name, out HostNativeMethodDescriptor getter)
        {
            if (name == null)
            {
                getter = null;
                return false;
            }
            return _getters.TryGetValue(name, out getter);
        }

        public bool TryGetSetter(string name, out HostNativeMethodDescriptor setter)
        {
            if (name == null)
            {
                setter = null;
                return false;
            }
            return _setters.TryGetValue(name, out setter);
        }

        internal void AddField(HostNativeFieldDescriptor field)
        {
            if (!_fields.TryAdd(field.MemberName, field))
            {
                throw new InvalidOperationException(
                    $"Duplicate generated Aurora native member '{TypeName}.{field.MemberName}'.");
            }
        }

        internal void AddMethod(HostNativeMethodDescriptor method)
        {
            if (method.IsGetter)
            {
                AddAccessor(_getters, method);
                return;
            }
            if (method.IsSetter)
            {
                AddAccessor(_setters, method);
                return;
            }
            if (!_fields.ContainsKey(method.MemberName) && !_getters.ContainsKey(method.MemberName) &&
                !_setters.ContainsKey(method.MemberName) && _methods.TryAdd(method.MemberName, method)) return;
            if (_methods.TryGetValue(method.MemberName, out var first))
            {
                for (var current = first; current != null; current = current.NextOverload)
                {
                    if (current.IsGetter != method.IsGetter || current.IsGetter ||
                        (!IsValueReceiver || current.ReceiverType == method.ReceiverType) &&
                        current.ParameterKinds.AsSpan().SequenceEqual(method.ParameterKinds))
                        throw new InvalidOperationException($"Duplicate generated Aurora native member '{TypeName}.{method.MemberName}'.");
                }
                method.NextOverload = first.NextOverload;
                first.NextOverload = method;
                return;
            }
            throw new InvalidOperationException($"Duplicate generated Aurora native member '{TypeName}.{method.MemberName}'.");
        }

        private void AddAccessor(
            Dictionary<string, HostNativeMethodDescriptor> accessors,
            HostNativeMethodDescriptor method)
        {
            if (_fields.ContainsKey(method.MemberName) || _methods.ContainsKey(method.MemberName) ||
                !accessors.TryAdd(method.MemberName, method))
            {
                throw new InvalidOperationException(
                    $"Duplicate generated Aurora native member '{TypeName}.{method.MemberName}'.");
            }
        }

        public HostNativeMethodDescriptor GetValueGetter(string name)
            => IsValueReceiver && TryGetGetter(name, out var method) ? method : null;

        /// <summary>Bind exact-arity value members; ambiguous or coercive calls retain the dynamic adapter.</summary>
        public HostNativeMethodDescriptor BindValueMethod(string name, IReadOnlyList<Expression> arguments,
            IExpressionTypes types, FlowValueType receiver)
        {
            if (!IsValueReceiver || !TryGetMethod(name, out var first)) return null;
            HostNativeMethodDescriptor best = null;
            var bestCost = int.MaxValue;
            var ambiguous = false;
            for (var candidate = first; candidate != null; candidate = candidate.NextOverload)
            {
                if (candidate.ParameterKinds.Length != arguments.Count) continue;
                var receiverCost = candidate.GetReceiverCost(receiver);
                if (receiverCost < 0) continue;
                var cost = receiverCost;
                var matches = true;
                for (var i = 0; i < arguments.Count; i++)
                {
                    var type = types.GetExpressionType(arguments[i]);
                    if (arguments[i] is SpreadExpression ||
                        !HostExportArgumentFacts.CanPass(candidate.ParameterKinds[i], candidate.GetScriptParameterType(i), type,
                            types, arguments[i]))
                    {
                        matches = false;
                        break;
                    }
                    cost += HostExportArgumentFacts.ConversionCost(candidate.ParameterKinds[i], type);
                }
                if (!matches || cost > bestCost) continue;
                if (cost == bestCost) { ambiguous = true; continue; }
                best = candidate;
                bestCost = cost;
                ambiguous = false;
            }
            return ambiguous ? null : best;
        }

        internal static int CountRequiredParameters(ParameterInfo[] parameters, int start)
        {
            var required = 0;
            for (var i = start; i < parameters.Length; i++)
            {
                if (parameters[i].HasDefaultValue || parameters[i].IsDefined(typeof(ParamArrayAttribute), false))
                {
                    break;
                }
                required++;
            }
            return required;
        }
    }

    /// <summary>
    /// Compiler view of one exported native object instance field.
    /// </summary>
    internal sealed class HostNativeFieldDescriptor
    {
        public HostNativeFieldDescriptor(
            string memberName,
            FieldInfo field,
            AuroraExportValueKind kind,
            bool isReadOnly)
        {
            MemberName = memberName ?? throw new ArgumentNullException(nameof(memberName));
            Field = field ?? throw new ArgumentNullException(nameof(field));
            Kind = kind;
            IsReadOnly = isReadOnly;
        }

        public string MemberName { get; }
        public FieldInfo Field { get; }
        public AuroraExportValueKind Kind { get; }
        public bool IsReadOnly { get; }
    }

    /// <summary>
    /// Compiler view of one exported native object instance method.
    /// </summary>
    internal sealed class HostNativeMethodDescriptor
    {
        public HostNativeMethodDescriptor(
            string memberName,
            MethodInfo method,
            AuroraExportValueKind returnKind,
            AuroraExportValueKind[] parameterKinds,
            bool takesContext,
            bool isValueReceiver = false,
            bool isGetter = false,
            bool isSetter = false,
            bool useDynamicForExtraArguments = false)
        {
            MemberName = memberName ?? throw new ArgumentNullException(nameof(memberName));
            Method = method ?? throw new ArgumentNullException(nameof(method));
            ReturnKind = returnKind;
            ParameterKinds = parameterKinds ?? throw new ArgumentNullException(nameof(parameterKinds));
            TakesContext = takesContext;
            IsValueReceiver = isValueReceiver;
            IsGetter = isGetter;
            IsSetter = isSetter;
            UseDynamicForExtraArguments = useDynamicForExtraArguments;
            ReturnsNonNull = HostExportDescriptor.HasNonNullReturn(method, returnKind);
            _parameters = method.GetParameters();
            RequiredScriptParameterCount = HostNativeObjectDescriptor.CountRequiredParameters(
                _parameters, ParameterOffset);
        }

        public string MemberName { get; }
        public MethodInfo Method { get; }
        public AuroraExportValueKind ReturnKind { get; }
        public AuroraExportValueKind[] ParameterKinds { get; }
        public bool TakesContext { get; }
        public bool IsValueReceiver { get; }
        public bool IsGetter { get; }
        public bool IsSetter { get; }
        public bool UseDynamicForExtraArguments { get; }
        public bool ReturnsNonNull { get; }
        public Type ReceiverType => IsValueReceiver ? _parameters[TakesContext ? 1 : 0].ParameterType : null;
        internal HostNativeMethodDescriptor NextOverload { get; set; }
        internal ParameterInfo[] Parameters => _parameters;
        private readonly ParameterInfo[] _parameters;
        private int ParameterOffset => (TakesContext ? 1 : 0) + (IsValueReceiver ? 1 : 0);
        public int RequiredScriptParameterCount { get; }

        public int GetReceiverCost(FlowValueType type)
        {
            var clrType = type switch
            {
                FlowValueType.String => typeof(string),
                FlowValueType.Boolean => typeof(bool),
                FlowValueType.Number => typeof(double),
                FlowValueType.Int32 => typeof(int),
                FlowValueType.UInt32 => typeof(uint),
                FlowValueType.Int64 => typeof(long),
                FlowValueType.UInt64 => typeof(ulong),
                _ => null
            };
            if (clrType == ReceiverType) return 0;
            return ReceiverType == typeof(double) && type is FlowValueType.Int32 or FlowValueType.UInt32 ? 1 : -1;
        }

        public Type GetScriptParameterType(int index)
        {
            return _parameters[ParameterOffset + index].ParameterType;
        }

        public ParameterInfo GetScriptParameter(int index)
        {
            return _parameters[ParameterOffset + index];
        }
    }
}
