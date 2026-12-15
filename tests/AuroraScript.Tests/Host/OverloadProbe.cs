using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using System;

namespace AuroraScript.Tests.Host;

[NativeType("Probe")]
public sealed partial class OverloadProbe : ScriptObject
{
    [Export]
    public OverloadProbe(int size = 2) : base(NativePrototype) { }

    [Export("echo", DynamicAdapter = nameof(EchoAdapter))]
    public double EchoNumber(double value) => value;

    [Export("echo", DynamicAdapter = nameof(EchoAdapter))]
    [ScriptDoc("Echo text.\r\n@param fake not a tag\n} declare type Extra {}\u2028*/")]
    [return: ScriptDoc("Same text.")]
    public string EchoString([ScriptDoc("First line.\nSecond line.")] string value) => value;

    [Export("echo", DynamicAdapter = nameof(EchoAdapter))]
    public ScriptDatum EchoDynamic(ScriptDatum value) => value;

    [Export("pick", DynamicAdapter = nameof(PickAdapter))]
    public static double PickNumber(double value) => value;

    [Export("pick", DynamicAdapter = nameof(PickAdapter))]
    public static string PickString(string value) => value;

    [Export("pick", DynamicAdapter = nameof(PickAdapter))]
    public static ScriptDatum PickMany(params ScriptDatum[] values) => values[0];

    [Export("defaults")]
    public static double Defaults(double factor = -1.5, bool positive = false, string? label = null)
        => positive ? -factor : factor;

    [Export("limits")]
    public static double Limits(double sentinel = double.NaN, double high = double.PositiveInfinity,
        double low = double.NegativeInfinity) => sentinel;

    [Export("quote")]
    public static string Quote(string value = "a\"\\b") => value;

    public static void EchoAdapter(ScriptContext context, ScriptObject receiver, Span<ScriptDatum> args,
        ref ScriptDatum result) => result = args[0];

    public static void PickAdapter(ScriptContext context, ScriptObject receiver, Span<ScriptDatum> args,
        ref ScriptDatum result) => result = args[0];
}
