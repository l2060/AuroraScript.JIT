using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Tokens;
using AuroraScript.Runtime.Serialization;
using System;

namespace AuroraScript.Compiler
{
    /// <summary>Shared by TDoc validation, constant folding and IL emission.</summary>
    internal static class TypedDocumentLiteralConstants
    {
        // Both explicit and contextually typed arrays use the same range checks
        // before the emitter is allowed to store a literal directly.
        internal static string PackedElementError(string typeName, Expression value)
        {
            if (typeName == "BooleanArray")
                return TryGetBoolean(value, out _) ? null : "BooleanArray elements must be true, false, 0, or 1.";
            if (!TryGetNumber(value, out var number) || !double.IsFinite(number))
                return $"{typeName} elements must be finite numbers.";
            if (typeName is not ("Float32Array" or "Float64Array") && Math.Truncate(number) != number)
                return $"{typeName} elements must be integers.";
            var valid = typeName switch
            {
                "Int64Array" => TryGetInt64(value, out _),
                "UInt64Array" => TryGetUInt64(value, out _),
                _ => TypedDocumentBinder.TryGetPackedKind(typeName, out var kind) &&
                    TypedDocumentBinder.IsPackedRange(kind, number)
            };
            return valid ? null : $"{typeName} element is outside its supported range.";
        }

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
            while (expression is TypedDocumentExpression { IsComputed: false } typed)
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
            while (expression is TypedDocumentExpression { IsComputed: false } typed)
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
