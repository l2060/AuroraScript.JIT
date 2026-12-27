using AuroraScript.Hosting;
using Marker = AuroraScript.Hosting.NativeTypeAttribute;

namespace Independent;

#if HOST
[NativeType("Hero"), ScriptDoc("Test actor.")]
public partial class Hero
{
    [Export] public Hero(int hp) { Hp = hp; }
    [Export("hp")] public int Hp;
    [Export("PI")] public static readonly double Circle = Math.PI;
    [Export("max")] public static readonly int Max = Compute();
    public static int Compute() => throw new Exception("Host code must not run during generation.");
}

public partial class Hero
{
    [Export("heal")]
    [return: ScriptDoc("New value")]
    public double Heal([ScriptDoc("Step")] double step = 1.5) => step;
}

[Marker("Boss")]
public partial class Boss : Hero
{
    public Boss() : base(0) { }
    [Export("id")] public uint Id;
}
#endif

#if NET11_0
[NativeType("Modern")]
public partial class Modern { }
#endif
