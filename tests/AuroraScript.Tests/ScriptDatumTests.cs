using AuroraScript.Runtime;
using AuroraScript.Runtime.Interop;
using AuroraScript.Runtime.Types;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Xunit;

namespace AuroraScript.Tests;

public sealed class ScriptDatumTests
{
    [Fact]
    public void CompactRepresentationIsSixteenBytesAndDefaultIsNull()
    {
        Assert.Equal(16, Unsafe.SizeOf<ScriptDatum>());
        Assert.Equal(ValueKind.Null, default(ScriptDatum).Kind);
    }

    [Fact]
    public void MutableCompatibilityPropertiesKeepObjectInitializerSourceCompatible()
    {
        var number = new ScriptDatum { Kind = ValueKind.Number, Number = 42 };
        var arrayObject = new ScriptArray();
        var array = new ScriptDatum { Kind = ValueKind.Array, Object = arrayObject };
        var text = new ScriptDatum { Kind = ValueKind.String, String = StringValue.Of("Aurora") };

        Assert.Equal(42, number.Number);
        Assert.Equal(ValueKind.Array, array.Kind);
        Assert.Same(arrayObject, array.Object);
        Assert.Equal("Aurora", text.String.Value);
    }

    [Fact]
    public void RawPayloadAloneCannotDetermineTheKind()
    {
        // All entries use zero for the 64-bit payload.
        ScriptDatum[] zeros = [default, ScriptDatum.False, ScriptDatum.FromNumber(0),
            ScriptDatum.FromInt64(0), ScriptDatum.FromUInt64(0)];
        ValueKind[] kinds = [ValueKind.Null, ValueKind.Boolean, ValueKind.Number, ValueKind.Int64, ValueKind.UInt64];
        for (var i = 0; i < zeros.Length; i++)
        {
            Assert.Equal(kinds[i], zeros[i].Kind);
            Assert.True(ScriptDatum.IsFalse(zeros[i]));
            for (var j = 0; j < i; j++)
                Assert.False(zeros[i].SameBits(zeros[j]));
        }
    }

    [Fact]
    public void ReusingTheSameSlotNeverConfusesTagsWithNumericBits()
    {
        Assert.Equal(ValueKind.Number, ScriptDatum.NaN.Kind);
        Assert.True(double.IsNaN(ScriptDatum.NaN.Number));
        Assert.Equal(ValueKind.Boolean, ScriptDatum.True.Kind);
        Assert.Equal(ValueKind.Boolean, ScriptDatum.False.Kind);
        var slot = ScriptDatum.FromArray(new ScriptArray());
        foreach (ulong bits in new ulong[] { 0, 1, 2, (1UL << 53) + 1, long.MaxValue, 1UL << 63, ulong.MaxValue })
        {
            ScriptDatum.WriteAsUInt64(ref slot, bits);
            Assert.Equal(ValueKind.UInt64, slot.Kind);
            Assert.Equal(bits, slot.UInt64);
            Assert.Null(slot.Object);
            Assert.True(slot.SameBits(ScriptDatum.FromUInt64(bits)));
            Assert.Equal(bits != 0, ScriptDatum.IsTrue(slot));
            var signed = unchecked((long)bits);
            ScriptDatum.WriteAsInt64(ref slot, signed);
            Assert.Equal(ValueKind.Int64, slot.Kind);
            Assert.Equal(signed, slot.Int64);
            Assert.True(slot.SameBits(ScriptDatum.FromInt64(signed)));
            Assert.True(ScriptDatum.TryToInteger(in slot, out var integer));
            Assert.Equal(signed, integer);
            slot.Number = 0;
            Assert.Equal(ValueKind.Number, slot.Kind);
            Assert.False(slot.SameBits(default));
            slot.Boolean = false;
            Assert.True(slot.SameBits(ScriptDatum.False));
            slot.Boolean = true;
            Assert.True(slot.SameBits(ScriptDatum.True));
            ScriptDatum.MarkAsNull(ref slot);
            Assert.True(slot.SameBits(default));
        }
    }

    [Fact]
    public void IntegerNumberFactoriesPreserveNumericPayloads()
    {
        var int32 = ScriptDatum.FromNumber(int.MinValue);
        var int64 = ScriptDatum.FromNumber(9_007_199_254_740_991L);

        Assert.Equal(ValueKind.Number, int32.Kind);
        Assert.Equal((double)int.MinValue, int32.Number);
        Assert.Equal(ValueKind.Number, int64.Kind);
        Assert.Equal(9_007_199_254_740_991d, int64.Number);
    }

    [Fact]
    public void FactoryMethodsPreserveKindAndPayload()
    {
        var nullValue = ScriptDatum.Null;
        var boolean = ScriptDatum.FromBoolean(true);
        var number = ScriptDatum.FromNumber(42.5);
        var text = ScriptDatum.FromString("Aurora");
        var array = ScriptDatum.FromArray(new ScriptArray());

        Assert.Equal(ValueKind.Null, nullValue.Kind);
        Assert.Equal(ValueKind.Boolean, boolean.Kind);
        Assert.True(boolean.Boolean);
        Assert.Equal(ValueKind.Number, number.Kind);
        Assert.Equal(42.5, number.Number);
        Assert.Equal(ValueKind.String, text.Kind);
        Assert.Equal("Aurora", text.String.Value);
        Assert.Equal(ValueKind.Array, array.Kind);
    }

    [Fact]
    public void EqualityHandlesSameKindsAndNumericCoercion()
    {
        Assert.Equal(ScriptDatum.FromNumber(1), ScriptDatum.FromNumber(1));
        Assert.NotEqual(ScriptDatum.FromNumber(1), ScriptDatum.FromNumber(2));
        Assert.Equal(ScriptDatum.FromNumber(1), ScriptDatum.FromBoolean(true));
        Assert.Equal(ScriptDatum.FromNumber(2), ScriptDatum.FromString("2"));
        Assert.NotEqual(ScriptDatum.FromString("2x"), ScriptDatum.FromNumber(2));
    }

    [Fact]
    public void MarshallerConvertsPrimitiveCollectionsAndDictionaries()
    {
        ScriptDatum number = ClrMarshaller.ToDatum(42);
        ScriptDatum text = ClrMarshaller.ToDatum("Aurora");
        ScriptDatum array = ClrMarshaller.ToDatum(new[] { 1, 2, 3 });
        ScriptDatum map = ClrMarshaller.ToDatum(new Dictionary<string, object> { ["value"] = 42 });

        ScriptAssert.Equal(42, number);
        ScriptAssert.Equal("Aurora", text);
        ScriptAssert.Equal(new object?[] { 1, 2, 3 }, array);
        Assert.Equal("42", map.Object.GetPropertyValue("value").ToString());
    }

    [Fact]
    public void SpanConversionHelpersHandleSuccessFailureAndBounds()
    {
        Span<ScriptDatum> values =
        [
            ScriptDatum.FromNumber(42),
            ScriptDatum.FromString("12.5"),
            ScriptDatum.FromBoolean(true),
            ScriptDatum.Null
        ];

        Assert.True(values.TryGetNumber(0, out var number));
        Assert.Equal(42, number);
        Assert.True(values.TryGetNumber(1, out var parsed));
        Assert.Equal(12.5, parsed);
        Assert.True(values.TryGetBoolean(2, out var boolean));
        Assert.True(boolean);
        Assert.True(values.TryGetString(3, out var nullText));
        Assert.Equal("null", nullText);
        Assert.False(values.TryGetNumber(99, out _));
    }
}
