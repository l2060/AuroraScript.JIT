using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Tokens;
using System;

namespace AuroraScript.Compiler
{
    /// <summary>Shared by TDoc validation, constant folding and IL emission.</summary>
    internal static class TypedDocumentLiteralConstants
    {
        internal static bool TryGetNumber(Expression expression, out double value)
        {
            if (!TryGetNumberToken(expression, out var token, out var negative))
            {
                value = 0d;
                return false;
            }

            value = negative ? -token.NumberValue : token.NumberValue;
            return true;
        }

        internal static bool TryGetBoolean(Expression expression, out bool value)
        {
            while (expression is TypedDocumentExpression { IsInterpolation: false } typed)
            {
                expression = typed.Value;
            }

            if (expression is LiteralExpression { Token: BooleanToken boolean })
            {
                value = boolean.BoolValue;
                return true;
            }

            if (TryGetNumber(expression, out var number) &&
                (number == 0d || number == 1d))
            {
                value = number == 1d;
                return true;
            }

            value = false;
            return false;
        }

        internal static bool TryGetInt64(Expression expression, out long value)
        {
            if (!TryGetNumberToken(expression, out var token, out var negative))
            {
                value = 0;
                return false;
            }

            return negative ? token.TryGetNegatedInt64(out value) : token.TryGetInt64(out value);
        }

        internal static bool TryGetUInt64(Expression expression, out ulong value)
        {
            if (!TryGetNumberToken(expression, out var token, out var negative) || negative)
            {
                value = 0;
                return false;
            }

            return token.TryGetUInt64(out value);
        }

        internal static bool TryGetDateTicks(Expression expression, out long ticks)
        {
            return TryGetInt64(expression, out ticks) &&
                ticks >= DateTimeOffset.MinValue.Ticks &&
                ticks <= DateTimeOffset.MaxValue.Ticks;
        }

        private static bool TryGetNumberToken(
            Expression expression,
            out NumberToken token,
            out bool negative)
        {
            while (expression is TypedDocumentExpression { IsInterpolation: false } typed)
            {
                expression = typed.Value;
            }

            if (expression is LiteralExpression { Token: NumberToken number })
            {
                token = number;
                negative = false;
                return true;
            }
            if (expression is UnaryExpression unary && unary.Operator == Operator.Negate &&
                unary.Expression is LiteralExpression { Token: NumberToken numberToken })
            {
                token = numberToken;
                negative = true;
                return true;
            }

            token = null;
            negative = false;
            return false;
        }
    }
}
