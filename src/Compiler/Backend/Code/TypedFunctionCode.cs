using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Plans;
using AuroraScript.Runtime;
using AuroraScript.Tokens;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace AuroraScript.Compiler.Backend.Code
{
    [Flags]
    internal enum FlowValueType : uint
    {
        None = 0,
        Null = 1 << 0,
        Boolean = 1 << 1,
        Number = 1 << 2,
        String = 1 << 3,
        Object = 1 << 4,
        Int32Array = 1 << 5,
        Int8Array = 1 << 6,
        BooleanArray = 1 << 7,
        Int32 = 1 << 8,
        Float32Array = 1 << 11,
        Float64Array = 1 << 10,
        UInt8Array = 1 << 13,
        Int16Array = 1 << 14,
        UInt16Array = 1 << 15,
        UInt32Array = 1 << 16,
        Int64Array = 1 << 17,
        UInt64Array = 1 << 18,
        Int64 = 1 << 19,
        UInt32 = 1 << 20,
        UInt64 = 1 << 21,
        // A declared Number may carry an exact 64-bit value. Number alone denotes double storage.
        Numeric = Number | Int64 | UInt64,
        Dynamic = Null | Boolean | Number | String | Object |
            Int32Array | Int8Array | BooleanArray | Float32Array | Float64Array |
            UInt8Array | Int16Array | UInt16Array | UInt32Array | Int64Array | UInt64Array |
            Int64 | UInt64
    }

    // Only standalone assignments can change storage without changing the
    // value consumed by another expression or a read-modify-write operation.
    internal enum LocalWriteKind : byte { None, Assignment, Other }

    internal enum NativeCoercionKind : byte
    {
        None,
        ArithmeticNumber,
        Boolean,
        Int32Bitwise
    }

    internal readonly struct DirectParameterType : IEquatable<DirectParameterType>
    {
        public DirectParameterType(
            FlowValueType type,
            NativeCoercionKind coercion = NativeCoercionKind.None,
            HostNativeObjectDescriptor nativeObject = null)
        {
            Type = type;
            Coercion = coercion;
            NativeObject = nativeObject;
        }

        public HostNativeObjectDescriptor NativeObject { get; }
        public FlowValueType Type { get; }
        public NativeCoercionKind Coercion { get; }
        public bool IsCoercion => Coercion != NativeCoercionKind.None;
        public bool IsInt32Coercion =>
            Coercion == NativeCoercionKind.Int32Bitwise;

        public static DirectParameterType FromCoercion(NativeCoercionKind coercion)
        {
            return coercion switch
            {
                NativeCoercionKind.ArithmeticNumber => new DirectParameterType(
                    FlowValueType.Number,
                    coercion),
                NativeCoercionKind.Boolean => new DirectParameterType(
                    FlowValueType.Boolean,
                    coercion),
                NativeCoercionKind.Int32Bitwise =>
                    new DirectParameterType(FlowValueType.Int32, coercion),
                _ => new DirectParameterType(FlowValueType.Dynamic)
            };
        }

        public bool Equals(DirectParameterType other)
        {
            return Type == other.Type && Coercion == other.Coercion && ReferenceEquals(NativeObject, other.NativeObject);
        }

        public override bool Equals(object obj)
        {
            return obj is DirectParameterType other && Equals(other);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(Type, Coercion, NativeObject);
        }

        public static bool operator ==(DirectParameterType left, DirectParameterType right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(DirectParameterType left, DirectParameterType right)
        {
            return !left.Equals(right);
        }
    }

    internal interface IExpressionTypes
    {
        FlowValueType GetExpressionType(Expression expression);
    }

    internal static class FlowValueTypeFacts
    {
        public static FlowValueType FromCheckedTypeName(string typeName)
        {
            return TryGetCheckedType(typeName, out var checkedType)
                ? FromCheckedType(checkedType) : FlowValueType.None;
        }

        public static FlowValueType FromCheckedType(Runtime.CheckedType checkedType) =>
            checkedType switch
            {
                Runtime.CheckedType.Null => FlowValueType.Null,
                Runtime.CheckedType.Boolean => FlowValueType.Boolean,
                Runtime.CheckedType.Number => FlowValueType.Numeric,
                Runtime.CheckedType.Float32 or Runtime.CheckedType.Float64 => FlowValueType.Number,
                Runtime.CheckedType.Int8 or Runtime.CheckedType.UInt8 or
                Runtime.CheckedType.Int16 or Runtime.CheckedType.UInt16 or Runtime.CheckedType.Int32 => FlowValueType.Int32,
                Runtime.CheckedType.UInt32 => FlowValueType.UInt32,
                Runtime.CheckedType.Int64 => FlowValueType.Int64,
                Runtime.CheckedType.UInt64 => FlowValueType.UInt64,
                Runtime.CheckedType.String => FlowValueType.String,
                Runtime.CheckedType.Object => FlowValueType.Object,
                Runtime.CheckedType.Array => FlowValueType.Object,
                Runtime.CheckedType.Int32Array => FlowValueType.Int32Array,
                Runtime.CheckedType.Int8Array => FlowValueType.Int8Array,
                Runtime.CheckedType.Float32Array => FlowValueType.Float32Array,
                Runtime.CheckedType.Float64Array => FlowValueType.Float64Array,
                Runtime.CheckedType.BooleanArray => FlowValueType.BooleanArray,
                Runtime.CheckedType.UInt8Array => FlowValueType.UInt8Array,
                Runtime.CheckedType.Int16Array => FlowValueType.Int16Array,
                Runtime.CheckedType.UInt16Array => FlowValueType.UInt16Array,
                Runtime.CheckedType.UInt32Array => FlowValueType.UInt32Array,
                Runtime.CheckedType.Int64Array => FlowValueType.Int64Array,
                Runtime.CheckedType.UInt64Array => FlowValueType.UInt64Array,
                _ => FlowValueType.None
            };

        public static bool IsCheckedTypeName(string typeName)
        {
            return TryGetCheckedType(typeName, out _);
        }

        internal static bool TryGetCheckedType(
            string typeName,
            out Runtime.CheckedType checkedType)
        {
            // Match language spellings only. Enum parsing also accepts numeric
            // strings, whitespace and comma-separated names.
            checkedType = typeName switch
            {
                nameof(Runtime.CheckedType.Null) => Runtime.CheckedType.Null,
                nameof(Runtime.CheckedType.Boolean) => Runtime.CheckedType.Boolean,
                nameof(Runtime.CheckedType.Number) => Runtime.CheckedType.Number,
                "float32" => Runtime.CheckedType.Float32,
                "float64" => Runtime.CheckedType.Float64,
                "int8" => Runtime.CheckedType.Int8,
                "uint8" => Runtime.CheckedType.UInt8,
                "int16" => Runtime.CheckedType.Int16,
                "uint16" => Runtime.CheckedType.UInt16,
                "int32" => Runtime.CheckedType.Int32,
                "uint32" => Runtime.CheckedType.UInt32,
                "int64" => Runtime.CheckedType.Int64,
                "uint64" => Runtime.CheckedType.UInt64,
                nameof(Runtime.CheckedType.String) => Runtime.CheckedType.String,
                nameof(Runtime.CheckedType.Object) => Runtime.CheckedType.Object,
                nameof(Runtime.CheckedType.Array) => Runtime.CheckedType.Array,
                nameof(Runtime.CheckedType.Int32Array) => Runtime.CheckedType.Int32Array,
                nameof(Runtime.CheckedType.Int8Array) => Runtime.CheckedType.Int8Array,
                nameof(Runtime.CheckedType.Float32Array) => Runtime.CheckedType.Float32Array,
                nameof(Runtime.CheckedType.Float64Array) => Runtime.CheckedType.Float64Array,
                nameof(Runtime.CheckedType.BooleanArray) => Runtime.CheckedType.BooleanArray,
                nameof(Runtime.CheckedType.UInt8Array) => Runtime.CheckedType.UInt8Array,
                nameof(Runtime.CheckedType.Int16Array) => Runtime.CheckedType.Int16Array,
                nameof(Runtime.CheckedType.UInt16Array) => Runtime.CheckedType.UInt16Array,
                nameof(Runtime.CheckedType.UInt32Array) => Runtime.CheckedType.UInt32Array,
                nameof(Runtime.CheckedType.Int64Array) => Runtime.CheckedType.Int64Array,
                nameof(Runtime.CheckedType.UInt64Array) => Runtime.CheckedType.UInt64Array,
                _ => (Runtime.CheckedType)byte.MaxValue
            };
            return (byte)checkedType != byte.MaxValue;
        }

        // Unknown or overlapping contracts need a runtime check. Reject only
        // when the source cannot contain any value accepted by the target.
        internal static bool CanAssign(FlowValueType expected, FlowValueType actual)
        {
            if (actual == FlowValueType.None || expected == FlowValueType.None) return true;
            var accepted = expected switch
            {
                FlowValueType.Int32 or FlowValueType.UInt32 or FlowValueType.Number or FlowValueType.Numeric => NumericStorage,
                FlowValueType.Int64 or FlowValueType.UInt64 => NumberStorage | FlowValueType.Int64 | FlowValueType.UInt64,
                FlowValueType.Object => FlowValueType.Object | PackedArrays | FlowValueType.Null,
                _ when (expected & References) != 0 => expected | FlowValueType.Null,
                _ => expected
            };
            return (accepted & actual) != 0;
        }

        public static bool IsPackedArray(FlowValueType type)
        {
            return ContainsPackedArray(type) && System.Numerics.BitOperations.IsPow2((uint)type);
        }

        public static bool IsCondition(AstNode node) =>
            node.Parent is ConditionalExpression conditional && ReferenceEquals(conditional.Condition, node) ||
            node.Parent is IfStatement branch && ReferenceEquals(branch.Condition, node) ||
            node.Parent is WhileStatement loop && ReferenceEquals(loop.Condition, node) ||
            node.Parent is ForStatement forLoop && ReferenceEquals(forLoop.Condition, node);

        public static bool IsRelationalComparison(Operator op) =>
            op == Operator.LessThan || op == Operator.LessThanOrEqual ||
            op == Operator.GreaterThan || op == Operator.GreaterThanOrEqual;

        public static bool IsComparison(Operator op) =>
            op == Operator.Equal || op == Operator.NotEqual || op == Operator.StrictEqual ||
            op == Operator.StrictNotEqual || IsRelationalComparison(op);

        // Language result before any range-based choice of integer storage.
        public static FlowValueType BinaryResult(Operator op, FlowValueType left, FlowValueType right,
            bool concatenates = false)
        {
            if (op == Operator.LogicalAnd || op == Operator.LogicalOr) return Merge(left, right);
            if (IsComparison(op)) return FlowValueType.Boolean;
            if (op == Operator.Add)
            {
                if (concatenates) return FlowValueType.String;
                if (((left | right) & References) != 0) return FlowValueType.Dynamic;
            }
            if (op == Operator.BitwiseOr && (left & FlowValueType.Null) != 0)
                return left == FlowValueType.Null ? right : Merge(FlowValueType.Number, right);

            var arithmetic = IsArithmetic(op);
            if (!arithmetic && !IsBitwise(op)) return FlowValueType.Dynamic;
            if (left == right && left is FlowValueType.Int64 or FlowValueType.UInt64)
                return op == Operator.UnSignedRightShift ? FlowValueType.UInt64 : left;
            if (op == Operator.Add || op == Operator.Subtract || op == Operator.Multiply)
            {
                if (left == FlowValueType.Int32 && right is FlowValueType.Int64 or FlowValueType.UInt64) return right;
                if (right == FlowValueType.Int32 && left is FlowValueType.Int64 or FlowValueType.UInt64) return left;
                if (MayPromoteInteger(op, left, right))
                    return FlowValueType.Numeric;
            }
            if (MayShareExact64(left, right)) return FlowValueType.Dynamic;
            if (arithmetic || ContainsExact64(left | right)) return FlowValueType.Number;
            // Non-numeric operands can yield NaN on the dynamic path.
            if (!IsNumberCompatible(left) || !IsNumberCompatible(right)) return FlowValueType.Number;
            return op == Operator.UnSignedRightShift ? FlowValueType.UInt32 : FlowValueType.Int32;
        }

        public static bool MayPromoteInteger(Operator op, FlowValueType left, FlowValueType right) =>
            (op == Operator.Add || op == Operator.Subtract || op == Operator.Multiply) &&
            (ContainsExact64(left) && MayBeInt32(right) || ContainsExact64(right) && MayBeInt32(left));

        private static bool MayBeInt32(FlowValueType type) =>
            type == FlowValueType.Int32 || (type & FlowValueType.Number) != 0 && type != FlowValueType.Number;

        public static bool IsKnownNumeric(FlowValueType type) => IsNumeric(type) || type == FlowValueType.Numeric;

        public static bool IsBitwise(Operator op) =>
            op == Operator.BitwiseAnd || op == Operator.BitwiseOr || op == Operator.BitwiseXor ||
            op == Operator.LeftShift || op == Operator.SignedRightShift || op == Operator.UnSignedRightShift;

        public static bool IsArithmetic(Operator op) => op == Operator.Add || IsCoercingArithmetic(op);

        public static bool IsCoercingArithmetic(Operator op) =>
            op == Operator.Subtract || op == Operator.Multiply || op == Operator.Divide || op == Operator.Modulo;

        public static NativeCoercionKind UnaryDemand(Operator op, FlowValueType operand)
        {
            if (op == Operator.LogicalNot) return NativeCoercionKind.Boolean;
            // Negation preserves signed and unsigned 64-bit operands, including wraparound.
            if (op == Operator.Negate && !ContainsExact64(operand)) return NativeCoercionKind.ArithmeticNumber;
            return NativeCoercionKind.None;
        }

        internal const FlowValueType PackedArrays = FlowValueType.Int32Array |
            FlowValueType.Int8Array |
            FlowValueType.Float32Array |
            FlowValueType.Float64Array |
            FlowValueType.BooleanArray |
            FlowValueType.UInt8Array |
            FlowValueType.Int16Array |
            FlowValueType.UInt16Array |
            FlowValueType.UInt32Array |
            FlowValueType.Int64Array |
            FlowValueType.UInt64Array;

        public static bool ContainsPackedArray(FlowValueType type) => (type & PackedArrays) != 0;

        internal const FlowValueType References = FlowValueType.Object | FlowValueType.String | PackedArrays;
        internal const FlowValueType NumericStorage = FlowValueType.Numeric | FlowValueType.Int32 | FlowValueType.UInt32;
        internal const FlowValueType NumberStorage = FlowValueType.Number | FlowValueType.Int32 | FlowValueType.UInt32;

        public static bool IsNativeDirectParameter(DirectParameterType parameter)
        {
            var type = parameter.Type;
            return parameter.IsCoercion ||
                type == FlowValueType.Boolean || type == FlowValueType.String || IsNumeric(type) ||
                IsPackedArray(type);
        }

        public static FlowValueType GetDirectLocalType(DirectParameterType parameter)
        {
            return parameter.Type;
        }

        public static bool IsNumeric(FlowValueType type)
        {
            return type is FlowValueType.Int32 or FlowValueType.UInt32 or
                FlowValueType.Int64 or FlowValueType.UInt64 or
                FlowValueType.Number;
        }

        public static bool ContainsExact64(FlowValueType type)
        {
            return (type & (FlowValueType.Int64 | FlowValueType.UInt64)) != 0;
        }

        public static bool MayShareExact64(
            FlowValueType left,
            FlowValueType right)
        {
            return ((left & right) &
                (FlowValueType.Int64 | FlowValueType.UInt64)) != 0;
        }

        public static bool IsNumberCompatible(FlowValueType type)
        {
            return type is FlowValueType.Int32 or FlowValueType.UInt32 or
                FlowValueType.Number;
        }

        // Before a cross-module entry exists only the declared contract is known.
        // Emission always checks the actual entry, including inferred coercions.
        public static bool CanPassArguments(FunctionCallExpression call, FunctionPlan target,
            DirectParameterType[] parameters, IExpressionTypes types, bool scalarLambda = false)
        {
            var arguments = call.Arguments;
            var declarations = target.Declaration.Parameters;
            var count = parameters?.Length ?? declarations.Count;
            if (call.HasSpread || scalarLambda && arguments.Count != count) return false;
            for (var i = 0; i < count; i++)
            {
                var parameter = parameters != null ? parameters[i] :
                    new DirectParameterType(TypeReferenceFacts.GetFlowType(
                        target.Declaration.Parent as ModuleDeclaration, declarations[i].DeclaredType));
                if (scalarLambda)
                {
                    if (!CanPassScalarLambdaArgument(parameter, types.GetExpressionType(arguments[i]))) return false;
                }
                else if (IsNativeDirectParameter(parameter))
                {
                    if (i >= arguments.Count)
                    {
                        if (declarations[i].Initializer == null) return false;
                    }
                    else
                    {
                        var actual = types.GetExpressionType(arguments[i]);
                        // A declared native entry has a fixed ABI. A dynamic argument
                        // can cross it through the same checked extractor as its shell.
                        // Inferred coercions and speculative lambda entries cannot.
                        if (!CanPassNativeArgument(parameter, actual) &&
                            !(actual == FlowValueType.Dynamic && parameters != null && target.IsNativeDeclared &&
                              !parameter.IsCoercion && declarations[i].DeclaredType != null))
                            return false;
                    }
                }
            }
            return true;
        }

        // An unannotated lambda also accepts script values on its ordinary entry. Only
        // specialize numeric calls whose native boundary preserves weak numeric semantics.
        public static bool CanPassScalarLambdaArgument(DirectParameterType parameter, FlowValueType actual)
        {
            return IsNumberCompatible(actual) &&
                (parameter.IsCoercion || parameter.Type == actual || parameter.Type == FlowValueType.Number) &&
                CanPassNativeArgument(parameter, actual);
        }

        public static bool CanPassNativeArgument(
            DirectParameterType parameter,
            FlowValueType argumentType)
        {
            var parameterType = parameter.Type;
            if (parameter.Coercion is
                NativeCoercionKind.ArithmeticNumber or NativeCoercionKind.Boolean)
            {
                return true;
            }
            return parameterType == argumentType ||
                parameterType == FlowValueType.String && argumentType == FlowValueType.Null ||
                (IsPackedArray(parameterType) &&
                    argumentType == FlowValueType.Null) ||
                (parameterType == FlowValueType.Number &&
                    IsNumberCompatible(argumentType)) ||
                // A declared int32 accepts any number natively: the call site
                // still runs the exact range check, it just does not need a
                // ScriptDatum or a dynamic dispatch to do it.
                (parameterType == FlowValueType.Int32 &&
                    argumentType is FlowValueType.Number or FlowValueType.UInt32) ||
                (parameterType == FlowValueType.UInt32 &&
                    argumentType is FlowValueType.Number or FlowValueType.Int32) ||
                (parameterType == FlowValueType.Int64 &&
                    argumentType is FlowValueType.Number or FlowValueType.Int32 or
                        FlowValueType.UInt32 or FlowValueType.UInt64) ||
                (parameterType == FlowValueType.UInt64 &&
                    argumentType is FlowValueType.Number or FlowValueType.Int32 or
                        FlowValueType.UInt32 or FlowValueType.Int64) ||
                (parameter.IsInt32Coercion && IsNumberCompatible(argumentType));
        }

        public static FlowValueType Merge(FlowValueType left, FlowValueType right)
        {
            if (left == FlowValueType.None) return right;
            if (right == FlowValueType.None) return left;
            var merged = left | right;
            // Int32 and UInt32 are native representations of Number. The
            // 64-bit integer types are distinct script primitives and must not
            // be absorbed into Number when control-flow paths merge.
            if ((merged & FlowValueType.Number) != 0)
            {
                merged &= ~(FlowValueType.Int32 | FlowValueType.UInt32);
            }
            else if ((merged & FlowValueType.Int32) != 0 &&
                (merged & FlowValueType.UInt32) != 0)
            {
                merged &= ~(FlowValueType.Int32 | FlowValueType.UInt32);
                merged |= FlowValueType.Number;
            }
            return merged;
        }

        public static FlowValueType GetPackedElementType(FlowValueType type)
        {
            return type == FlowValueType.BooleanArray
                ? FlowValueType.Boolean
                : type == FlowValueType.UInt32Array
                    ? FlowValueType.UInt32
                : type == FlowValueType.Int64Array
                    ? FlowValueType.Int64
                : type == FlowValueType.UInt64Array
                    ? FlowValueType.UInt64
                : type is FlowValueType.Float32Array or FlowValueType.Float64Array
                    ? FlowValueType.Number
                : IsPackedArray(type)
                    ? FlowValueType.Int32
                    : FlowValueType.Dynamic;
        }

        public static bool TryGetPackedArrayType(string name, out FlowValueType type)
        {
            type = name switch
            {
                "Int32Array" => FlowValueType.Int32Array,
                "Int8Array" => FlowValueType.Int8Array,
                "Float32Array" => FlowValueType.Float32Array,
                "Float64Array" => FlowValueType.Float64Array,
                "BooleanArray" => FlowValueType.BooleanArray,
                "UInt8Array" => FlowValueType.UInt8Array,
                "Int16Array" => FlowValueType.Int16Array,
                "UInt16Array" => FlowValueType.UInt16Array,
                "UInt32Array" => FlowValueType.UInt32Array,
                "Int64Array" => FlowValueType.Int64Array,
                "UInt64Array" => FlowValueType.UInt64Array,
                _ => FlowValueType.None
            };
            return type != FlowValueType.None;
        }
    }

    internal readonly struct BoundName
    {
        public static readonly BoundName Unbound = new(
            null,
            LocalSlotId.Invalid,
            UpvalueSlotId.Invalid,
            SymbolId.Invalid,
            FunctionId.Invalid,
            default,
            NumericLiteralSuffix.None,
            hasConstant: false,
            isDeclaredOnly: false);

        public BoundName(
            string name,
            LocalSlotId local,
            UpvalueSlotId upvalue,
            SymbolId moduleSymbol,
            FunctionId directFunction,
            ScriptDatum constant,
            NumericLiteralSuffix constantNumericHint,
            bool hasConstant,
            bool isDeclaredOnly = false,
            bool isContext = false)
        {
            Name = name;
            Local = local;
            Upvalue = upvalue;
            ModuleSymbol = moduleSymbol;
            DirectFunction = directFunction;
            Constant = constant;
            ConstantNumericHint = constantNumericHint;
            HasConstant = hasConstant;
            IsDeclaredOnly = isDeclaredOnly;
            IsContext = isContext;
        }

        public string Name { get; }
        public LocalSlotId Local { get; }
        public UpvalueSlotId Upvalue { get; }
        public SymbolId ModuleSymbol { get; }
        public FunctionId DirectFunction { get; }
        public ScriptDatum Constant { get; }
        public NumericLiteralSuffix ConstantNumericHint { get; }
        public bool HasConstant { get; }
        public bool IsDeclaredOnly { get; }
        public bool IsContext { get; }
        public bool IsLocal => Local.IsValid && !ModuleSymbol.IsValid;
        public bool IsUnshadowedGlobal =>
            !IsContext &&
            !Local.IsValid &&
            !Upvalue.IsValid &&
            !HasConstant &&
            (!ModuleSymbol.IsValid || IsDeclaredOnly);
    }

    // References and numeric ranges are mutually exclusive. Keep the same
    // eight-byte entry for both. Positive details index the range table.
    internal sealed class ExpressionFacts(int capacity)
    {
        private const int NonNullReference = -1;
        internal readonly Dictionary<Expression, (FlowValueType Type, int Detail)> Entries =
            new(capacity, ReferenceEqualityComparer.Instance);
        private List<(long Min, long Max)> _ranges;
        internal Dictionary<Expression, FlowValueType> TypeHints;
        internal Dictionary<Expression, HostNativeObjectDescriptor> NativeHints;

        internal void RecordTypeHint(NameExpression name, FlowValueType type, HostExportCatalog catalog)
        {
            if (type == FlowValueType.Object)
            {
                if (catalog.TryGetNativeObject(typeof(Runtime.Types.ScriptArray), out var array))
                    (NativeHints ??= new(ReferenceEqualityComparer.Instance))[name] = array;
            }
            else (TypeHints ??= new(ReferenceEqualityComparer.Instance))[name] = type;
        }

        public FlowValueType this[Expression expression] => Entries[expression].Type;

        public void Clear()
        {
            Entries.Clear();
            _ranges?.Clear();
            TypeHints?.Clear();
            NativeHints?.Clear();
        }

        public bool IsNonNull(Expression expression) =>
            expression != null && Entries.TryGetValue(expression, out var entry) && entry.Detail == NonNullReference;

        public void Record(Expression expression, FlowValueType type, bool known, long min, long max, bool nonNull)
        {
            var index = nonNull ? NonNullReference : 0;
            if (known)
            {
                (_ranges ??= new()).Add((min, max));
                index = _ranges.Count;
            }
            Entries[expression] = (type, index);
        }

        public bool TryGetType(Expression expression, out FlowValueType type)
        {
            var found = Entries.TryGetValue(expression, out var entry);
            type = entry.Type;
            return found;
        }

        public bool IsRefinedInt32(Expression expression) =>
            Entries.TryGetValue(expression, out var entry) && entry.Type == FlowValueType.Int32 && entry.Detail > 0;

        public bool TryGetRange(Expression expression, out (long Min, long Max) range)
        {
            if (Entries.TryGetValue(expression, out var entry))
            {
                if (entry.Detail > 0)
                {
                    range = _ranges[entry.Detail - 1];
                    return true;
                }
                if (entry.Type == FlowValueType.Int32)
                {
                    range = (int.MinValue, int.MaxValue);
                    return true;
                }
            }
            range = default;
            return false;
        }
    }

    internal sealed class TypedFunctionCode : IExpressionTypes
    {
        private readonly Dictionary<NameExpression, BoundName> _names;
        private readonly Dictionary<VariableDeclaration, LocalSlotId> _declarations;
        internal readonly ExpressionFacts Expressions;
        private readonly Dictionary<Expression, TypeDeclaration> _structuralTypes;
        private readonly Dictionary<Expression, HostNativeObjectDescriptor> _nativeObjectTypes;
        private readonly Dictionary<Expression, Type> _clrTypes;
        private readonly Dictionary<FunctionCallExpression, MethodBase> _clrCalls;
        private readonly Dictionary<Expression, MemberInfo> _clrMembers;
        private Dictionary<FunctionCallExpression, HostNativeMethodDescriptor> _nativeCalls;
        private Dictionary<FunctionCallExpression, HostExportDescriptor> _hostCalls;
        private readonly IReadOnlyDictionary<Expression, FlowValueType> _guardedTypes;
        private readonly IReadOnlyDictionary<Expression, HostNativeObjectDescriptor> _guardedNativeTypes;

        public TypedFunctionCode(
            FunctionPlan function,
            Dictionary<NameExpression, BoundName> names,
            Dictionary<VariableDeclaration, LocalSlotId> declarations,
            ExpressionFacts expressions,
            Dictionary<Expression, TypeDeclaration> structuralTypes,
            Dictionary<Expression, HostNativeObjectDescriptor> nativeObjectTypes,
            FlowValueType[] localTypes,
            HostNativeObjectDescriptor[] localNativeObjectTypes,
            LocalWriteKind[] writtenLocals,
            FlowValueType returnType,
            Dictionary<FunctionCallExpression, HostNativeMethodDescriptor> nativeCalls = null,
            Dictionary<FunctionCallExpression, HostExportDescriptor> hostCalls = null,
            Dictionary<Expression, Type> clrTypes = null,
            Dictionary<FunctionCallExpression, MethodBase> clrCalls = null,
            Dictionary<Expression, MemberInfo> clrMembers = null)
        {
            Function = function ?? throw new ArgumentNullException(nameof(function));
            _names = names ?? throw new ArgumentNullException(nameof(names));
            _declarations = declarations ?? throw new ArgumentNullException(nameof(declarations));
            Expressions = expressions ?? throw new ArgumentNullException(nameof(expressions));
            _structuralTypes = structuralTypes;
            _nativeObjectTypes = nativeObjectTypes;
            LocalTypes = localTypes ?? throw new ArgumentNullException(nameof(localTypes));
            LocalNativeObjectTypes = localNativeObjectTypes ??
                throw new ArgumentNullException(nameof(localNativeObjectTypes));
            WrittenLocals = writtenLocals ?? throw new ArgumentNullException(nameof(writtenLocals));
            ReturnType = returnType;
            _nativeCalls = nativeCalls;
            _hostCalls = hostCalls;
            _clrTypes = clrTypes;
            _clrCalls = clrCalls;
            _clrMembers = clrMembers;
        }

        public bool TryGetHostCall(FunctionCallExpression call, out HostExportDescriptor descriptor)
        {
            descriptor = null;
            return _hostCalls != null && _hostCalls.TryGetValue(call, out descriptor) || _guardedTypes == null;
        }

        public void SetHostCall(FunctionCallExpression call, HostExportDescriptor descriptor) =>
            (_hostCalls ??= new())[call] = descriptor;

        public bool TryGetNativeCall(FunctionCallExpression call, out HostNativeMethodDescriptor method)
        {
            method = null;
            return _nativeCalls != null && _nativeCalls.TryGetValue(call, out method) || _guardedTypes == null;
        }

        public void SetNativeCall(FunctionCallExpression call, HostNativeMethodDescriptor method) =>
            (_nativeCalls ??= new())[call] = method;

        public FunctionPlan Function { get; }
        public FlowValueType[] LocalTypes { get; }
        public HostNativeObjectDescriptor[] LocalNativeObjectTypes { get; }
        internal LocalClosurePlan Closures { get; init; }
        internal Dictionary<int, Dictionary<string, Expression>> ScalarFields { get; init; }
        internal Dictionary<Expression, ScriptDatum> Constants { get; init; }
        internal HashSet<AstNode> UnusedStores { get; init; }
        internal Dictionary<int, FlowValueType> NumericArrays { get; init; }
        public LocalWriteKind[] WrittenLocals { get; }
        public FlowValueType ReturnType { get; private set; }

        // These describe Number values, not the language's distinct int64 type.
        internal IReadOnlyDictionary<BinaryExpression, NameExpression> ReducedDividends { get; init; }
        internal IReadOnlyDictionary<int, (long Min, long Max)> LocalIntegerRanges { get; init; }

        internal bool TryGetIntegerRange(Expression expression, out (long Min, long Max) range)
        {
            range = default;
            return expression != null && Expressions.TryGetRange(expression, out range) &&
                (_guardedTypes == null || !_guardedTypes.TryGetValue(expression, out var type) ||
                    FlowValueTypeFacts.IsNumberCompatible(type));
        }

        internal bool IsIntegerNumber(Expression expression) => TryGetIntegerRange(expression, out _);

        internal bool IsExactIntegerNumber(Expression expression) =>
            TryGetIntegerRange(expression, out var range) && TypeCheckOps.IsSafeIntegerRange(range.Min, range.Max);

        // Integral values alone do not justify integer storage. At the Number
        // precision boundary, integer increments would need rounding branches;
        // keep native floating arithmetic there instead.
        internal bool UsesWideIntegerStorage(LocalSlotId slot) => GetLocalType(slot) == FlowValueType.Number &&
            LocalIntegerRanges != null && LocalIntegerRanges.TryGetValue(slot.Value, out var range) &&
            TypeCheckOps.IsSafeIntegerRange(range.Min, range.Max);

        // Reads dominated by a module declaration with no intervening callback.
        internal Dictionary<NameExpression, VariableDeclaration> ModuleCachedReads { get; init; }

        // Speculative facts are deliberately separate from the proven graph and
        // local storage types. Emission may use them only behind value guards.
        internal readonly record struct PredictionFacts(FlowValueType ReturnType,
            Dictionary<Expression, FlowValueType> Types,
            Dictionary<Expression, HostNativeObjectDescriptor> NativeTypes)
        {
            public FlowValueType GetExpressionType(Expression expression, FlowValueType fallback = FlowValueType.Null) =>
                expression != null && Types != null && Types.TryGetValue(expression, out var type) ? type : fallback;
            public HostNativeObjectDescriptor GetNativeObjectType(Expression expression) =>
                expression != null && NativeTypes != null && NativeTypes.TryGetValue(expression, out var native) ? native : null;
        }

        public PredictionFacts? Prediction { get; internal set; }

        // Keep only differences. Prediction consumers must never receive range
        // indices or modify the proven expression table.
        internal PredictionFacts GetPredictionDifferences(TypedFunctionCode generic, TypedFunctionCode direct)
        {
            Dictionary<Expression, FlowValueType> types = null;
            Dictionary<Expression, HostNativeObjectDescriptor> nativeTypes = null;
            foreach (var (key, entry) in Expressions.Entries)
                if (generic.GetExpressionType(key) != entry.Type ||
                    direct != null && direct.GetExpressionType(key) != entry.Type)
                    (types ??= new(ReferenceEqualityComparer.Instance))[key] = entry.Type;
            if (_nativeObjectTypes != null)
                foreach (var (key, native) in _nativeObjectTypes)
                    if (!ReferenceEquals(generic.GetNativeObjectType(key), native) ||
                        direct != null && !ReferenceEquals(direct.GetNativeObjectType(key), native))
                        (nativeTypes ??= new(ReferenceEqualityComparer.Instance))[key] = native;
            return new(ReturnType, types, nativeTypes);
        }

        internal PredictionFacts WithBindingPredictions(PredictionFacts facts, ModulePlan module,
            TypedFunctionCode initializer)
        {
            var parameters = module.GetContextualParameters(Function.Id);
            var types = facts.Types;
            var nativeTypes = facts.NativeTypes;
            foreach (var (expression, binding) in _names)
            {
                if (binding.IsLocal)
                {
                    if (parameters == null) continue;
                    var index = binding.Local.Value - Function.FirstParameterSlot;
                    if ((uint)index >= (uint)Function.ParameterCount ||
                        !parameters.TryGetValue(index, out var parameter) || !parameter.HasValue) continue;
                    (types ??= new(ReferenceEqualityComparer.Instance))[expression] = parameter.Value.Type;
                    if (parameter.Value.NativeObject != null)
                        (nativeTypes ??= new(ReferenceEqualityComparer.Instance))[expression] = parameter.Value.NativeObject;
                    continue;
                }

                // A module initializer predicts later reads, but cannot prove them:
                // calls, host writes and early reads may all observe another kind.
                if (!binding.ModuleSymbol.IsValid || binding.HasConstant || binding.IsDeclaredOnly ||
                    expression.Parent is not BinaryExpression binary || GetExpressionType(binary) != FlowValueType.Dynamic ||
                    !(FlowValueTypeFacts.IsArithmetic(binary.Operator) || FlowValueTypeFacts.IsBitwise(binary.Operator)) ||
                    module.Symbols[binding.ModuleSymbol].Declaration is not VariableDeclaration
                        { Pattern: null, DeclaredType: null, Initializer: { } value }) continue;
                var type = initializer.GetExpressionType(value);
                if (!FlowValueTypeFacts.IsNumeric(type)) continue;
                // A datum tag proves Number, never its range or integer storage.
                (types ??= new(ReferenceEqualityComparer.Instance))[expression] =
                    FlowValueTypeFacts.IsNumberCompatible(type) ? FlowValueType.Number : type;
            }
            if (Expressions.TypeHints != null)
                foreach (var (expression, hint) in Expressions.TypeHints)
                {
                    nativeTypes?.Remove(expression);
                    (types ??= new(ReferenceEqualityComparer.Instance))[expression] = hint;
                }
            if (Expressions.NativeHints != null)
                foreach (var (expression, hint) in Expressions.NativeHints)
                    (nativeTypes ??= new(ReferenceEqualityComparer.Instance))[expression] = hint;
            return new(facts.ReturnType, types, nativeTypes);
        }

        // A native body may return a narrower machine type than its contract.
        // The datum view shares body facts but exposes only the declared type.
        internal TypedFunctionCode ForDatumEntry(FlowValueType contract)
        {
            if (ReturnType == contract) return this;
            var entry = (TypedFunctionCode)MemberwiseClone();
            entry.ReturnType = contract;
            return entry;
        }

        public TypedFunctionCode WithGuardedTypes(
            IReadOnlyDictionary<Expression, FlowValueType> guardedTypes,
            IReadOnlyDictionary<Expression, HostNativeObjectDescriptor> guardedNativeTypes)
        {
            return new TypedFunctionCode(this, guardedTypes, guardedNativeTypes);
        }

        private TypedFunctionCode(TypedFunctionCode original,
            IReadOnlyDictionary<Expression, FlowValueType> guardedTypes,
            IReadOnlyDictionary<Expression, HostNativeObjectDescriptor> guardedNativeTypes)
            : this(original.Function, original._names, original._declarations,
                original.Expressions, original._structuralTypes, original._nativeObjectTypes,
                original.LocalTypes, original.LocalNativeObjectTypes, original.WrittenLocals,
                original.ReturnType,
                clrTypes: original._clrTypes,
                clrCalls: original._clrCalls,
                clrMembers: original._clrMembers)
        {
            // A bounded overlay avoids copying the entire expression graph at
            // every guarded operation in a large function.
            // Call selections belong to the operand types that selected them.
            // Resolve guarded calls afresh instead of inheriting the ordinary target.
            Closures = original.Closures;
            ScalarFields = original.ScalarFields;
            Constants = original.Constants;
            UnusedStores = original.UnusedStores;
            NumericArrays = original.NumericArrays;
            _guardedTypes = guardedTypes;
            _guardedNativeTypes = guardedNativeTypes;
            ModuleCachedReads = original.ModuleCachedReads;
            ReducedDividends = original.ReducedDividends;
            LocalIntegerRanges = original.LocalIntegerRanges;
        }

        public BoundName GetName(NameExpression expression)
        {
            return expression != null && _names.TryGetValue(expression, out var binding)
                ? binding
                : BoundName.Unbound;
        }

        public FunctionPlan GetImportedFunction(ModulePlan module, Expression target) =>
            TypeReferenceFacts.GetImportedFunction(module, _names, target);

        public TypeDeclaration GetShape(ModulePlan module, Expression owner) =>
            TypeReferenceFacts.GetShape(module, Function, _names, _structuralTypes, owner);

        public TypeReference GetFieldContract(ModulePlan module, Expression owner, string name) =>
            TypeReferenceFacts.GetFieldContract(module, Function, _names, _structuralTypes, owner, name);

        public bool TryGetCallableType(
            ModulePlan module,
            Expression expression,
            out FunctionTypeDeclaration declaration,
            out ModuleDeclaration declarationModule) =>
            TypeReferenceFacts.TryGetCallableType(
                module, Function, _names, _structuralTypes, expression, out declaration, out declarationModule);

        public LocalSlotId GetDeclarationSlot(VariableDeclaration declaration)
        {
            return declaration != null && _declarations.TryGetValue(declaration, out var slot)
                ? slot
                : LocalSlotId.Invalid;
        }

        public FlowValueType GetExpressionType(Expression expression)
        {
            if (expression != null && _guardedTypes != null && _guardedTypes.TryGetValue(expression, out var guarded))
                return guarded;
            return expression != null && Expressions.TryGetType(expression, out var type)
                ? type
                : FlowValueType.Null;
        }

        // A native reference slot also represents script null. Keep that possibility
        // when comparing value contracts without widening its CLR storage.
        public FlowValueType GetPossibleValueTypes(Expression value)
        {
            while (value is GroupExpression { Expressions.Count: 1 } group) value = group.Expression;
            var type = GetExpressionType(value);
            if ((type & FlowValueTypeFacts.References) == 0 ||
                value is LiteralExpression or MapExpression or ArrayLiteralExpression or LambdaExpression or TemplateStringExpression)
                return type;
            if (value is CheckExpression check)
                return type | (GetPossibleValueTypes(check.Value) & FlowValueType.Null);
            return type | FlowValueType.Null;
        }

        public FlowValueType GetLocalType(LocalSlotId slot)
        {
            return slot.IsValid && (uint)slot.Value < (uint)LocalTypes.Length
                ? LocalTypes[slot.Value]
                : FlowValueType.Dynamic;
        }

        public TypeDeclaration GetStructuralType(Expression expression)
        {
            return expression == null ? null : _structuralTypes?.GetValueOrDefault(expression);
        }

        /// <summary>
        /// The host native object type a local was proven to hold on every path, or
        /// null when the local must keep its general script representation.
        /// </summary>
        public HostNativeObjectDescriptor GetLocalNativeObjectType(LocalSlotId slot)
        {
            return slot.IsValid &&
                (uint)slot.Value < (uint)LocalNativeObjectTypes.Length
                    ? LocalNativeObjectTypes[slot.Value]
                    : null;
        }

        /// <summary>
        /// The host native object type an expression was proven to hold, or null when
        /// the value is only known to be a dynamic script object.
        /// </summary>
        private Func<Expression, FlowValueType> _hostArgumentType;
        private Func<Expression, Type> _hostArgumentClrType;
        internal Func<Expression, FlowValueType> HostArgumentType => _hostArgumentType ??= GetExpressionType;
        internal Func<Expression, Type> HostArgumentClrType => _hostArgumentClrType ??=
            argument => GetNativeObjectType(argument)?.ClrType;

        // Only the analyzer's unconditional binding authorizes newobj. A guarded
        // prediction about the result must not change the constructor we call.
        internal HostNativeObjectDescriptor GetBoundConstructor(NewExpression expression)
        {
            var owner = _nativeObjectTypes?.GetValueOrDefault(expression);
            return owner?.Constructor != null ? owner : null;
        }

        public HostNativeObjectDescriptor GetNativeObjectType(Expression expression)
        {
            if (expression != null && _guardedNativeTypes != null && _guardedNativeTypes.TryGetValue(expression, out var guarded))
                return guarded;
            return expression == null ? null : _nativeObjectTypes?.GetValueOrDefault(expression);
        }

        public Type GetClrType(Expression expression)
        {
            return expression == null ? null : _clrTypes?.GetValueOrDefault(expression);
        }

        public bool TryGetClrCall(FunctionCallExpression call, out MethodBase method)
        {
            method = null;
            return _clrCalls != null && _clrCalls.TryGetValue(call, out method);
        }

        public bool TryGetClrMember(Expression expression, out MemberInfo member)
        {
            member = null;
            return _clrMembers != null && _clrMembers.TryGetValue(expression, out member);
        }
    }
}
