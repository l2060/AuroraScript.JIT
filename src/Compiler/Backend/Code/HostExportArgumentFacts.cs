using AuroraScript.Hosting;
using AuroraScript.Compiler.Ast.Expressions;
using System.Collections.Generic;
using System.Reflection;
using AuroraScript.Runtime.Types;
using System;

namespace AuroraScript.Compiler.Backend.Code
{
    /// <summary>
    /// Decides whether a script argument was proven compatible with a generated
    /// host export parameter. The typed analyzer and the emitter must agree, so
    /// both go through this single predicate.
    /// </summary>
    internal static class HostExportArgumentFacts
    {
        public static bool CanBindArguments(FunctionCallExpression call,
            AuroraExportValueKind[] kinds, int requiredCount,
            System.Reflection.ParameterInfo[] parameters, int prefix,
            IExpressionTypes types,
            bool useDynamicForExtraArguments = false)
        {
            var hasParams = HasParams(kinds);
            if (call.HasSpread || call.Arguments.Count < requiredCount ||
                !hasParams && useDynamicForExtraArguments && call.Arguments.Count > kinds.Length)
                return false;

            var count = hasParams ? call.Arguments.Count : Math.Min(call.Arguments.Count, kinds.Length);
            for (var i = 0; i < count; i++)
            {
                var argument = call.Arguments[i];
                GetArgumentParameter(kinds, parameters, prefix, i, out var kind, out var type);
                var flow = types.GetExpressionType(argument);
                // A single-precision parameter always checks its input before the call.
                if (kind == AuroraExportValueKind.Float32 && flow == FlowValueType.Dynamic) continue;
                if (!CanPass(kind, type, flow, types, argument)) return false;
            }
            return true;
        }

        public static HostNativeMethodDescriptor SelectNativeOverload(
            HostNativeMethodDescriptor first, IReadOnlyList<Expression> arguments,
            IExpressionTypes types)
        {
            for (var i = 0; i < arguments.Count; i++)
                if (arguments[i] is SpreadExpression) return null;
            HostNativeMethodDescriptor best = null;
            var bestCost = int.MaxValue;
            for (var candidate = first; candidate != null; candidate = candidate.NextOverload)
            {
                var kinds = candidate.ParameterKinds;
                var hasParams = HasParams(kinds);
                if (arguments.Count < candidate.RequiredScriptParameterCount ||
                    !hasParams && candidate.UseDynamicForExtraArguments && arguments.Count > kinds.Length) continue;
                var count = hasParams ? arguments.Count : Math.Min(arguments.Count, kinds.Length);
                var cost = 0;
                var matches = true;
                for (var i = 0; i < count; i++)
                {
                    var index = Math.Min(i, kinds.Length - 1);
                    var kind = kinds[index];
                    var parameterType = candidate.GetScriptParameterType(index);
                    if (hasParams && index == kinds.Length - 1)
                    {
                        kind = ParamsElementKind(kind);
                        parameterType = parameterType.GetElementType();
                    }
                    var type = types.GetExpressionType(arguments[i]);
                    if (!CanPass(kind, parameterType, type, types, arguments[i]))
                    {
                        matches = false;
                        break;
                    }
                    cost += ConversionCost(kind, type);
                }
                if (!matches) continue;
                // Preserve params fallback and declaration-order ties of native object methods.
                if (hasParams)
                {
                    if (bestCost == int.MaxValue) best = candidate;
                }
                else if (cost < bestCost)
                {
                    best = candidate;
                    bestCost = cost;
                    if (cost == 0) break;
                }
            }
            return best;
        }

        public static bool TrySelectOverload(
            HostExportDescriptor descriptor,
            IReadOnlyList<Expression> arguments,
            IExpressionTypes types,
            out HostExportDescriptor selected)
        {
            selected = null;
            for (var i = 0; i < arguments.Count; i++)
            {
                if (arguments[i] is SpreadExpression) return false;
            }
            HostExportDescriptor match = null;
            HostExportDescriptor fallback = null;
            var bestCost = int.MaxValue;
            var ambiguous = false;
            for (var candidate = descriptor; candidate != null; candidate = candidate.NextOverload)
            {
                if (candidate.TakesDatumSpan)
                {
                    fallback = candidate;
                    continue;
                }
                if (arguments.Count < candidate.RequiredScriptParameterCount ||
                    candidate.UseDynamicForExtraArguments &&
                        arguments.Count > candidate.ParameterKinds.Length)
                {
                    continue;
                }
                var provided = Math.Min(arguments.Count, candidate.ParameterKinds.Length);
                var compatible = true;
                var cost = 0;
                for (var i = 0; i < provided; i++)
                {
                    var argumentType = types.GetExpressionType(arguments[i]);
                    if (CanPass(
                            candidate.ParameterKinds[i],
                            candidate.GetScriptParameterType(i),
                            argumentType,
                            types, arguments[i]) ||
                        descriptor.NextOverload == null && CanCheckNumericArgument(candidate, i))
                    {
                        cost += ConversionCost(candidate.ParameterKinds[i], argumentType);
                        continue;
                    }
                    compatible = false;
                    break;
                }
                if (!compatible) continue;
                if (cost > bestCost) continue;
                if (cost == bestCost) { ambiguous = true; continue; }
                match = candidate;
                bestCost = cost;
                ambiguous = false;
            }
            selected = ambiguous ? null : match ?? fallback;
            return selected != null;
        }

        // A single generated adapter has no overload decision or custom conversion to preserve.
        // Its exact checks can run on the original arguments after all expressions are evaluated.
        private static bool CanCheckNumericArgument(HostExportDescriptor target, int index)
        {
            if (!target.UsesGeneratedAdapter) return false;
            return target.ParameterKinds[index] switch
            {
                AuroraExportValueKind.Float32 or AuroraExportValueKind.Int8 or AuroraExportValueKind.UInt8 or
                AuroraExportValueKind.Int16 or AuroraExportValueKind.UInt16 => true,
                AuroraExportValueKind.Number or AuroraExportValueKind.Int32 =>
                    target.GetScriptParameter(index).GetCustomAttribute<AuroraParamAttribute>()?.Coercion == MatchLevel.Exact,
                _ => false
            };
        }

        internal static bool CanPass(AuroraExportValueKind kind, Type parameter, FlowValueType flow,
            IExpressionTypes types, Expression argument) =>
            CanPass(kind, parameter, flow, kind is AuroraExportValueKind.Object or AuroraExportValueKind.NativeObject
                ? types.GetNativeArgumentType(argument) : null);

        /// <param name="parameterKind">Declared host representation of the parameter.</param>
        /// <param name="parameterType">CLR type of the parameter.</param>
        /// <param name="argumentType">Proven flow type of the argument.</param>
        /// <param name="argumentClrType">
        /// The native object type the argument was proven to hold, or null when only
        /// the coarse flow type is known.
        /// </param>
        public static bool CanPass(
            AuroraExportValueKind parameterKind,
            Type parameterType,
            FlowValueType argumentType,
            Type argumentClrType = null)
        {
            return parameterKind switch
            {
                AuroraExportValueKind.Number =>
                    argumentType is FlowValueType.Number or FlowValueType.Int32 or
                        FlowValueType.UInt32,
                AuroraExportValueKind.Float32 => FlowValueTypeFacts.IsNumeric(argumentType),
                AuroraExportValueKind.Int8 or AuroraExportValueKind.UInt8 or
                AuroraExportValueKind.Int16 or AuroraExportValueKind.UInt16 or AuroraExportValueKind.UInt32 =>
                    FlowValueTypeFacts.IsNumberCompatible(argumentType),
                AuroraExportValueKind.Int32 =>
                    argumentType == FlowValueType.Int32,
                AuroraExportValueKind.Int64 =>
                    argumentType == FlowValueType.Int64,
                AuroraExportValueKind.UInt64 =>
                    argumentType == FlowValueType.UInt64,
                AuroraExportValueKind.Boolean =>
                    argumentType == FlowValueType.Boolean,
                AuroraExportValueKind.String =>
                    argumentType == FlowValueType.String,
                AuroraExportValueKind.Object =>
                    CanPassObject(parameterType, argumentType, argumentClrType),
                AuroraExportValueKind.NativeObject =>
                    argumentClrType != null && parameterType.IsAssignableFrom(argumentClrType),
                AuroraExportValueKind.Datum => true,
                _ => false
            };
        }

        public static int ConversionCost(AuroraExportValueKind kind, FlowValueType argumentType) =>
            kind == AuroraExportValueKind.Datum ? 2 :
            kind == AuroraExportValueKind.Float32 ||
            kind == AuroraExportValueKind.Number && argumentType != FlowValueType.Number ? 1 : 0;

        public static bool HasParams(AuroraExportValueKind[] kinds) => kinds.Length > 0 &&
            kinds[kinds.Length - 1] is AuroraExportValueKind.DatumParams or AuroraExportValueKind.NumberParams;

        public static AuroraExportValueKind ParamsElementKind(AuroraExportValueKind kind) =>
            kind == AuroraExportValueKind.DatumParams ? AuroraExportValueKind.Datum : AuroraExportValueKind.Number;

        public static void GetArgumentParameter(AuroraExportValueKind[] kinds,
            System.Reflection.ParameterInfo[] parameters, int prefix, int argumentIndex,
            out AuroraExportValueKind kind, out Type type)
        {
            var index = Math.Min(argumentIndex, kinds.Length - 1);
            kind = kinds[index];
            type = parameters[prefix + index].ParameterType;
            if (kind is AuroraExportValueKind.DatumParams or AuroraExportValueKind.NumberParams)
            {
                kind = ParamsElementKind(kind);
                type = type.GetElementType();
            }
        }

        private static bool CanPassObject(
            Type parameterType,
            FlowValueType argumentType,
            Type argumentClrType)
        {
            if (argumentClrType != null &&
                parameterType.IsAssignableFrom(argumentClrType))
            {
                return true;
            }
            if (parameterType == typeof(ScriptObject))
            {
                if (argumentClrType != null) return false;
                return argumentType == FlowValueType.Object ||
                    FlowValueTypeFacts.IsPackedArray(argumentType);
            }

            if (parameterType == typeof(ScriptPackedArray))
            {
                return FlowValueTypeFacts.IsPackedArray(argumentType);
            }

            return (parameterType == typeof(ScriptInt32Array) &&
                    argumentType == FlowValueType.Int32Array) ||
                (parameterType == typeof(ScriptInt8Array) &&
                    argumentType == FlowValueType.Int8Array) ||
                (parameterType == typeof(ScriptFloat32Array) &&
                    argumentType == FlowValueType.Float32Array) ||
                (parameterType == typeof(ScriptFloat64Array) &&
                    argumentType == FlowValueType.Float64Array) ||
                (parameterType == typeof(ScriptBooleanArray) &&
                    argumentType == FlowValueType.BooleanArray) ||
                (parameterType == typeof(ScriptUInt8Array) &&
                    argumentType == FlowValueType.UInt8Array) ||
                (parameterType == typeof(ScriptInt16Array) &&
                    argumentType == FlowValueType.Int16Array) ||
                (parameterType == typeof(ScriptUInt16Array) &&
                    argumentType == FlowValueType.UInt16Array) ||
                (parameterType == typeof(ScriptUInt32Array) &&
                    argumentType == FlowValueType.UInt32Array) ||
                (parameterType == typeof(ScriptInt64Array) &&
                    argumentType == FlowValueType.Int64Array) ||
                (parameterType == typeof(ScriptUInt64Array) &&
                    argumentType == FlowValueType.UInt64Array);
        }
    }
}
