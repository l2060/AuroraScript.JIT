using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace AuroraScript.Compiler
{
    [Flags]
    internal enum OperatorPlacement
    {
        /// <summary>
        /// The suffix expression means that the operand is on the left side of the token
        /// </summary>
        Postfix = 1,

        /// <summary>
        /// The prefix expression indicates that the right side of the token is the operand
        /// </summary>
        Prefix = 2,

        /// <summary>
        /// Infix expression, each consumes one operand on the left and the right
        /// </summary>
        Binary = 3,
    }

    internal sealed class Operator
    {
        // lambda operator.
        /// <summary>
        /// operator new
        /// </summary>
        public static readonly Operator Lambda = new Operator(Symbols.PT_LAMBDA, 1, OperatorPlacement.Binary, true);

        // Parenthesis.
        /// <summary>
        /// operator (exp)
        /// </summary>
        public static readonly Operator Grouping = new Operator(Symbols.PT_LEFTPARENTHESIS, 19, OperatorPlacement.Prefix, true, Symbols.PT_RIGHTPARENTHESIS);

        /// <summary>
        /// operator exp(
        /// </summary>
        public static readonly Operator FunctionCall = new Operator(Symbols.PT_LEFTPARENTHESIS, 18, OperatorPlacement.Postfix, true, Symbols.PT_RIGHTPARENTHESIS);

        // Array operator.
        /// <summary>
        /// operator [exp,exp,..]
        /// </summary>
        public static readonly Operator ArrayLiteral = new Operator(Symbols.PT_LEFTBRACKET, 18, OperatorPlacement.Prefix, true, Symbols.PT_RIGHTBRACKET);

        /// <summary>
        /// operator new Anonymous object
        /// </summary>
        public static readonly Operator ObjectLiteral = new Operator(Symbols.PT_LEFTBRACE, 18, OperatorPlacement.Prefix, true, Symbols.PT_RIGHTBRACE);

        // Array Index operator.
        /// <summary>
        /// operator exp[exp]
        /// </summary>
        public static readonly Operator Index = new Operator(Symbols.PT_LEFTBRACKET, 18, OperatorPlacement.Postfix, true, Symbols.PT_RIGHTBRACKET);

        // Member access operator and function call operator.
        /// <summary>
        /// operator exp.member
        /// </summary>
        public static readonly Operator MemberAccess = new Operator(Symbols.PT_DOT, 18, OperatorPlacement.Binary, true);

        // New operator.
        /// <summary>
        /// operator new
        /// </summary>
        public static readonly Operator New = new Operator(Symbols.KW_NEW, 17, OperatorPlacement.Prefix, true);

        // Postfix operators.
        /// <summary>
        /// operator exp++
        /// </summary>
        public static readonly Operator PostIncrement = new Operator(Symbols.OP_INCREMENT, 16, OperatorPlacement.Postfix, true);

        /// <summary>
        /// operator exp--
        /// </summary>
        public static readonly Operator PostDecrement = new Operator(Symbols.OP_DECREMENT, 16, OperatorPlacement.Postfix, true);

        // Unary prefix operators.
        /// <summary>
        /// operator ...exp
        /// </summary>
        public static readonly Operator PreSpread = new Operator(Symbols.OP_SPREAD, 15, OperatorPlacement.Prefix, false);

        // Spread prefix Operator.
        /// <summary>
        /// operator ++ exp
        /// </summary>
        public static readonly Operator PreIncrement = new Operator(Symbols.OP_INCREMENT, 15, OperatorPlacement.Prefix, false);

        /// <summary>
        /// operator --exp
        /// </summary>
        public static readonly Operator PreDecrement = new Operator(Symbols.OP_DECREMENT, 15, OperatorPlacement.Prefix, false);

        /// <summary>
        /// operator !exp
        /// </summary>
        public static readonly Operator LogicalNot = new Operator(Symbols.OP_LOGICALNOT, 15, OperatorPlacement.Prefix, false);

        /// <summary>
        /// operator ~exp
        /// </summary>
        public static readonly Operator BitwiseNot = new Operator(Symbols.OP_BIT_NOT, 15, OperatorPlacement.Prefix, false);

        /// <summary>
        /// operator -exp 
        /// </summary>
        public static readonly Operator Negate = new Operator(Symbols.OP_SUBTRACT, 15, OperatorPlacement.Prefix, false);

        /// <summary>
        /// operator typeof exp
        /// </summary>
        public static readonly Operator TypeOf = new Operator(Symbols.OP_TYPEOF, 10, OperatorPlacement.Prefix, false);

        /// <summary>
        /// operator exp in exp
        /// </summary>
        public static readonly Operator In = new Operator(Symbols.OP_IN, 10, OperatorPlacement.Binary, false);






        // Arithmetic operators.
        /// <summary>
        /// operator exp * exp
        /// </summary>
        public static readonly Operator Multiply = new Operator(Symbols.OP_MULTIPLY, 13, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp / exp
        /// </summary>
        public static readonly Operator Divide = new Operator(Symbols.OP_DIVIDE, 13, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp % exp
        /// </summary>
        public static readonly Operator Modulo = new Operator(Symbols.OP_MODULO, 13, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp + exp
        /// </summary>
        public static readonly Operator Add = new Operator(Symbols.OP_PLUS, 12, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp - exp
        /// </summary>
        public static readonly Operator Subtract = new Operator(Symbols.OP_SUBTRACT, 12, OperatorPlacement.Binary, false);

        // Shift operators.
        /// <summary>
        /// operator exp &lt;&lt; exp
        /// </summary>
        public static readonly Operator LeftShift = new Operator(Symbols.OP_LEFTSHIFT, 11, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp >> exp
        /// </summary>
        public static readonly Operator SignedRightShift = new Operator(Symbols.OP_SIGNEDRIGHTSHIFT, 11, OperatorPlacement.Binary, false);



        /// <summary>
        /// operator exp >>> exp
        /// </summary>
        public static readonly Operator UnSignedRightShift = new Operator(Symbols.OP_UNSIGNEDRIGHTSHIFT, 11, OperatorPlacement.Binary, false);




        // Relational operators.
        /// <summary>
        /// operator exp &lt; exp
        /// </summary>
        public static readonly Operator LessThan = new Operator(Symbols.OP_LESSTHAN, 10, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp &lt;= exp
        /// </summary>
        public static readonly Operator LessThanOrEqual = new Operator(Symbols.OP_LESS_EQUAL, 10, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp > exp
        /// </summary>
        public static readonly Operator GreaterThan = new Operator(Symbols.OP_GREATERTHAN, 10, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp >= exp
        /// </summary>
        public static readonly Operator GreaterThanOrEqual = new Operator(Symbols.OP_GREATER_EQUAL, 10, OperatorPlacement.Binary, false);

        //public static readonly Operator In = new Operator(KeywordToken.In, 10, OperatorPlacement.Binary, OperatorType.In);

        // Relational operators.

        /// <summary>
        /// operator exp == exp
        /// </summary>
        public static readonly Operator Equal = new Operator(Symbols.OP_EQUAL, 9, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp != exp
        /// </summary>
        public static readonly Operator NotEqual = new Operator(Symbols.OP_NOT_EQUAL, 9, OperatorPlacement.Binary, false);
        public static readonly Operator StrictEqual = new Operator(Symbols.OP_STRICT_EQUAL, 9, OperatorPlacement.Binary, false);
        public static readonly Operator StrictNotEqual = new Operator(Symbols.OP_STRICT_NOT_EQUAL, 9, OperatorPlacement.Binary, false);

        // Bitwise operators.
        /// <summary>
        /// operator exp &amp; exp
        /// </summary>
        public static readonly Operator BitwiseAnd = new Operator(Symbols.OP_BIT_AND, 8, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp ^ exp
        /// </summary>
        public static readonly Operator BitwiseXor = new Operator(Symbols.OP_BIT_XOR, 7, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp | exp
        /// </summary>
        public static readonly Operator BitwiseOr = new Operator(Symbols.OP_BIT_OR, 6, OperatorPlacement.Binary, false);

        // Logical operators.
        /// <summary>
        /// operator exp &amp;&amp; exp
        /// </summary>
        public static readonly Operator LogicalAnd = new Operator(Symbols.OP_LOGICAL_AND, 5, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp || exp
        /// </summary>
        public static readonly Operator LogicalOr = new Operator(Symbols.OP_LOGICAL_OR, 4, OperatorPlacement.Binary, false);

        public static readonly Operator Coalesce = new Operator(Symbols.OP_COALESCE, 3, OperatorPlacement.Binary, false);
        public static readonly Operator Conditional = new Operator(Symbols.OP_CONDITIONAL, 2, OperatorPlacement.Binary, false, Symbols.PT_COLON);

        // Assignment operators.
        /// <summary>
        /// operator var = exp
        /// </summary>
        public static readonly Operator Assignment = new Operator(Symbols.OP_ASSIGNMENT, 1, OperatorPlacement.Binary, false);

        /// <summary>
        /// operator exp += exp
        /// </summary>
        public static readonly Operator CompoundAdd = Compound(Symbols.OP_COMPOUNDADD, Add);

        /// <summary>
        /// operator exp /= exp
        /// </summary>
        public static readonly Operator CompoundDivide = Compound(Symbols.OP_COMPOUNDDIVIDE, Divide);

        /// <summary>
        /// operator exp %= exp
        /// </summary>
        public static readonly Operator CompoundModulo = Compound(Symbols.OP_COMPOUNDMODULO, Modulo);

        /// <summary>
        /// operator exp *= exp
        /// </summary>
        public static readonly Operator CompoundMultiply = Compound(Symbols.OP_COMPOUNDMULTIPLY, Multiply);

        /// <summary>
        /// operator exp -= exp
        /// </summary>
        public static readonly Operator CompoundSubtract = Compound(Symbols.OP_COMPOUNDSUBTRACT, Subtract);
        public static readonly Operator CompoundAnd = Compound(Symbols.OP_COMPOUNDAND, BitwiseAnd);
        public static readonly Operator CompoundOr = Compound(Symbols.OP_COMPOUNDOR, BitwiseOr);
        public static readonly Operator CompoundXor = Compound(Symbols.OP_COMPOUNDXOR, BitwiseXor);
        public static readonly Operator CompoundLeftShift = Compound(Symbols.OP_COMPOUNDLEFTSHIFT, LeftShift);
        public static readonly Operator CompoundSignedRightShift = Compound(Symbols.OP_COMPOUNDSIGNEDRIGHTSHIFT, SignedRightShift);
        public static readonly Operator CompoundUnsignedRightShift = Compound(Symbols.OP_COMPOUNDUNSIGNEDRIGHTSHIFT, UnSignedRightShift);
        public static readonly Operator CompoundCoalesce = Compound(Symbols.OP_COMPOUNDCOALESCE, Coalesce);

        private static Operator Compound(Symbols symbol, Operator operation) =>
            new Operator(symbol, Assignment.Precedence, OperatorPlacement.Binary, false, null, operation);

        // A colon terminates the current expression in a conditional, object or case label.
        public static readonly Operator SetMember = new Operator(Symbols.PT_COLON, 0, OperatorPlacement.Binary, false);

        /// <summary>
        ///
        /// </summary>
        /// <param name="symbol">Operator symbol</param>
        /// <param name="precedence">operator calculation priority</param>
        /// <param name="placement">operator characteristics</param>
        /// <param name="isOperand">current object is an operand</param>
        /// <param name="secondarySymbols">operator secondary symbols</param>
        /// <param name="simplerOperator"> </param>
        private Operator(Symbols symbol, int precedence, OperatorPlacement placement, bool isOperand, Symbols secondarySymbols = null, Operator simplerOperator = null)
        {
            Placement = placement;
            Symbol = symbol; ;
            Precedence = precedence;
            HasLHSOperand = (placement & OperatorPlacement.Postfix) != 0;
            SecondarySymbols = secondarySymbols;
            IsOperand = isOperand;
            SimplerOperator = simplerOperator;
        }


        public Operator SimplerOperator
        {
            get;
            private set;
        }

        /// <summary>
        /// get operator secondary symbols
        /// </summary>
        internal Symbols SecondarySymbols
        {
            get;
            private set;
        }

        /// <summary>
        /// Get operator characteristics
        /// </summary>
        internal OperatorPlacement Placement
        {
            get;
            private set;
        }

        /// <summary>
        /// Get operator symbol
        /// </summary>
        public Symbols Symbol
        {
            get;
            private set;
        }

        /// <summary>
        /// Whether the current object is an operand
        /// </summary>
        internal bool IsOperand
        {
            get;
            private set;
        }

        /// <summary>
        /// Get a value indicating whether a certain value is consumed on the left side of the main token  .
        /// </summary>
        internal bool HasLHSOperand
        {
            get;
            private set;
        }

        /// <summary>
        /// get operator calculation priority
        /// </summary>
        internal int Precedence
        {
            get;
            private set;
        }

        private static Operator[] _PrefixOperatorMaps;
        private static Operator[] _LhsOperatorMaps;

        static Operator()
        {
            var type = typeof(Operator);
            _PrefixOperatorMaps = new Operator[Symbols.Count];
            _LhsOperatorMaps = new Operator[Symbols.Count];
            var fields = type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.FieldType == typeof(Operator));
            foreach (var field in fields)
            {
                var @operator = field.GetValue(null) as Operator;
                var map = @operator.HasLHSOperand ? _LhsOperatorMaps : _PrefixOperatorMaps;
                map[@operator.Symbol.Id] = @operator;
            }
        }


        internal static Operator FromSymbols(Symbols symbols, bool hasLHSOperand)
        {
            if (symbols == null) return null;
            var map = hasLHSOperand ? _LhsOperatorMaps : _PrefixOperatorMaps;
            var id = symbols.Id;
            return (uint)id < (uint)map.Length ? map[id] : null;
        }

        public override string ToString()
        {
            return Symbol.Name;
        }


    }
}
