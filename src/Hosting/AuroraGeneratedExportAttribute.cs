using System;

namespace AuroraScript.Hosting
{
    /// <summary>
    /// Compiler metadata emitted for an <see cref="ExportAttribute"/> core method.
    /// Host code should not apply this attribute directly.
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class AuroraGeneratedExportAttribute : Attribute
    {
        /// <summary>Creates generated metadata for one immutable global member.</summary>
        public AuroraGeneratedExportAttribute(
            string globalName,
            string memberName,
            Type declaringType,
            string methodName,
            AuroraExportValueKind returnKind,
            AuroraExportValueKind[] parameterKinds,
            bool takesContext = false,
            bool takesThisObject = false)
        {
            GlobalName = globalName ?? throw new ArgumentNullException(nameof(globalName));
            MemberName = memberName ?? throw new ArgumentNullException(nameof(memberName));
            DeclaringType = declaringType ?? throw new ArgumentNullException(nameof(declaringType));
            MethodName = methodName ?? throw new ArgumentNullException(nameof(methodName));
            ReturnKind = returnKind;
            ParameterKinds = parameterKinds ?? throw new ArgumentNullException(nameof(parameterKinds));
            TakesContext = takesContext;
            TakesThisObject = takesThisObject;
        }

        /// <summary>Immutable global object name.</summary>
        public string GlobalName { get; }

        /// <summary>Exported script member name.</summary>
        public string MemberName { get; }

        /// <summary>Type that declares the Core method.</summary>
        public Type DeclaringType { get; }

        /// <summary>Core method name.</summary>
        public string MethodName { get; }

        /// <summary>Core return representation.</summary>
        public AuroraExportValueKind ReturnKind { get; }

        /// <summary>Core parameter representations.</summary>
        public AuroraExportValueKind[] ParameterKinds { get; }

        /// <summary>
        /// True when the Core method takes a leading <c>ScriptContext</c>
        /// that is not a script argument.
        /// </summary>
        public bool TakesContext { get; }

        /// <summary>
        /// True when the Core method takes a leading <c>ScriptObject thisObject</c>
        /// that is not a script argument.
        /// </summary>
        public bool TakesThisObject { get; }

        /// <summary>True when surplus script arguments must use the dynamic adapter.</summary>
        public bool UseDynamicForExtraArguments { get; set; }

        /// <summary>Exposes a script signature without granting direct-call eligibility.</summary>
        public bool DeclarationOnly { get; set; }
    }

    /// <summary>
    /// Compiler metadata emitted for an exported host constant field.
    /// Host code should not apply this attribute directly.
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class AuroraGeneratedConstantAttribute : Attribute
    {
        /// <summary>Creates generated metadata for one immutable global constant.</summary>
        public AuroraGeneratedConstantAttribute(
            string globalName,
            string memberName,
            Type declaringType,
            string fieldName)
        {
            GlobalName = globalName ?? throw new ArgumentNullException(nameof(globalName));
            MemberName = memberName ?? throw new ArgumentNullException(nameof(memberName));
            DeclaringType = declaringType ?? throw new ArgumentNullException(nameof(declaringType));
            FieldName = fieldName ?? throw new ArgumentNullException(nameof(fieldName));
        }

        /// <summary>Immutable global object name.</summary>
        public string GlobalName { get; }

        /// <summary>Exported script member name.</summary>
        public string MemberName { get; }

        /// <summary>Type that declares the constant field.</summary>
        public Type DeclaringType { get; }

        /// <summary>Public static field name.</summary>
        public string FieldName { get; }
    }

    /// <summary>Native representations supported by generated host exports.</summary>
    public enum AuroraExportValueKind : byte
    {
        /// <summary>No return value.</summary>
        Void,

        /// <summary>A CLR <see cref="double"/>.</summary>
        Number,

        /// <summary>A CLR <see cref="int"/> represented as a script number.</summary>
        Int32,

        /// <summary>A CLR <see cref="bool"/>.</summary>
        Boolean,

        /// <summary>A CLR <see cref="string"/>.</summary>
        String,

        /// <summary>An AuroraScript <c>ScriptObject</c> reference.</summary>
        Object,

        /// <summary>An AuroraScript <c>ScriptDatum</c> value.</summary>
        Datum,

        /// <summary>A CLR <see cref="long"/> represented as a script int64.</summary>
        Int64,

        /// <summary>A CLR <see cref="ulong"/> represented as a script uint64.</summary>
        UInt64,

        /// <summary>A variadic CLR array of script values.</summary>
        DatumParams,

        /// <summary>A variadic CLR array of numbers.</summary>
        NumberParams,

        /// <summary>All script arguments borrowed as a read-only span for the duration of the call.</summary>
        DatumSpan,
        /// <summary>A CLR <see cref="sbyte"/> represented as a script number.</summary>
        Int8,
        /// <summary>A CLR <see cref="byte"/> represented as a script number.</summary>
        UInt8,
        /// <summary>A CLR <see cref="short"/> represented as a script number.</summary>
        Int16,
        /// <summary>A CLR <see cref="ushort"/> represented as a script number.</summary>
        UInt16,
        /// <summary>A CLR <see cref="uint"/> represented as a script number.</summary>
        UInt32,
        /// <summary>An original CLR reference to a host NativeType.</summary>
        NativeObject,
        /// <summary>A CLR single-precision number, widened for script arithmetic.</summary>
        Float32,
    }
}
