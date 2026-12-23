using AuroraScript.Hosting;
using AuroraScript.Runtime;
using AuroraScript.Runtime.Types;
using AuroraScript.Runtime.Serialization;

namespace AuroraScript.Tests.Host;

public sealed class MarkerOnly : IDynamicExtensible { }

public abstract class Entity
{
    public int Id { get; init; } = 17;
    public override string ToString() => "Not exported " + Id;
}

[NativeType("PlainVec2")]
public sealed partial class PlainVec2 : Entity, INativeTypedDocument
{
    [Export("x")] public double X;
    [Export("y")] public double Y;
    [Export] public PlainVec2(double x, double y) { X = x; Y = y; }
    [Export("scale")] public PlainVec2 Scale(double value) { X *= value; return this; }
    [Export("add")] public PlainVec2 Add(PlainVec2 other) => new(X + other.X, Y + other.Y);
    [Export("sum", IsGetter = true)] public double Sum() => X + Y;

    public void WriteTypedDocument(ref TypedDocumentOutput output)
    {
        output.WriteElement(X);
        output.WriteElement(Y);
    }

    public void ReadTypedDocument(ref TypedDocumentInput input)
    {
        if (!input.IsElement || input.ElementIndex > 1 || input.Value.Kind is not (ValueKind.Number or ValueKind.Int32))
            throw input.Error("Expected two numbers.");
        if (input.ElementIndex == 0) X = input.Value.Number;
        else Y = input.Value.Number;
    }

    public override bool Equals(object? obj) => obj is PlainVec2 other && X == other.X && Y == other.Y;
    public override int GetHashCode() => X.GetHashCode();
}

[NativeType("Actor")]
public partial class Actor : Entity, IDynamicExtensible
{
    [Export("hp")] public int Hp = 100;
    [Export("hit")] public virtual int Hit(int damage) => Hp -= damage;
    [Export("limit")] public readonly int Limit = 10;
    [Export("ally", Enumerable = false)] public Actor? Ally;
    [Export("self")] public Actor Self() => this;
    [Export("nullable", IsGetter = true)] public Actor? Nullable() => null;
    [Export("life", IsGetter = true)] public int GetLife() => Hp;
    [Export("life", IsSetter = true)] public void SetLife(int value) => Hp = value;
}

[NativeType("Boss")]
public sealed partial class Boss : Actor
{
    [Export("phase")] public int Phase = 1;
    public override int Hit(int damage) => base.Hit(damage / 2);
}

public sealed class Elite : Actor
{
    public int Extra = 37;
    public override int Hit(int damage) => base.Hit(damage / 3);
}

[NativeType("Roster")]
public sealed partial class Roster
{
    [Export("player")] public static readonly Actor Player = new();
    [Export("getBoss")] public static Actor GetBoss() => new Boss();
    [Export("echo")] public static Actor Echo(Actor value) => value;
    [Export("current")] public Actor Current = new Boss();
    [Export("scriptOnly", MatchFailure.Throw)] public static bool ScriptOnly(ScriptObject value) => value != null;
    [Export("datum")] public static ScriptDatum Raw() => Foreign;
    public static ScriptDatum Foreign;
}

[NativeType("Unit")]
public abstract partial class Unit : Entity
{
    [Export("score")] public abstract int Score();
}

[NativeType("Mage")]
public sealed partial class Mage : Unit, IDynamicExtensible, IAuroraNativeIndexer
{
    private ScriptDatum _item;
    public override int Score() => 12;
    public ScriptDatum this[int i]
    {
        get => i == 0 ? _item : default;
        set { if (i == 0) _item = value; }
    }
}

[NativeType("Knight")]
public sealed partial class Knight : Unit
{
    [Export("score")] public override int Score() => 19;
}

[NativeType("PlainRecord")]
public sealed partial class PlainRecord : IDynamicExtensible, INativeTypedDocument
{
    [Export("n")] public double N;
    [Export("score")] public double Score() => N;

    public void WriteTypedDocument(ref TypedDocumentOutput output)
    {
        output.WriteMember("n", N);
        output.WriteDynamicMembers(this);
    }

    public void ReadTypedDocument(ref TypedDocumentInput input)
    {
        if (input.MemberName == "n") N = input.Value.Number;
        else input.DefineDynamicMember(this);
    }
}

[NativeType("PlainCode")]
public sealed partial class PlainCode : INativeTypedDocument
{
    [Export("code")] public double Code;
    private PlainCode(double code) => Code = code;
    public static PlainCode CreateTypedDocument() => new(5);

    public void WriteTypedDocument(ref TypedDocumentOutput output) => output.WriteValue(Code);
    public void ReadTypedDocument(ref TypedDocumentInput input)
    {
        if (!input.IsValue || input.Value.Kind is not (ValueKind.Number or ValueKind.Int32))
            throw input.Error("Expected a numeric code.");
        Code = input.Value.Number;
    }
}
