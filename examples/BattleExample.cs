using AuroraScript;
using AuroraScript.Hosting;
using AuroraScript.Runtime;
using System;

namespace Examples;

public abstract class Entity
{
    public int Id { get; init; }
}

[NativeType("Actor")]
public partial class Actor : Entity, IDynamicExtensible
{
    [Export("hp")] public int Hp = 100;
    [Export("hit")] public virtual int Hit(int damage) => Hp -= damage;
}

[NativeType("Boss")]
public sealed partial class Boss : Actor
{
    [Export("phase")] public int Phase = 1;
    public override int Hit(int damage) => base.Hit(damage / 2);
}

internal static class BattleExample
{
    public static void Run(AuroraEngine engine, ScriptDomain domain)
    {
        // The host owns this entity. Neither class exports a constructor.
        var boss = new Boss { Id = 42 };
        var target = engine.ToNativeDatum(boss);
        var first = domain.Execute(ScriptSymbols.Battle.Strike, target);
        var second = domain.Execute(ScriptSymbols.Battle.Strike, target);
        var combo = domain.Execute(ScriptSymbols.Battle.Combo, target);
        if (first.Number != 88 || second.Number != 76 || combo.Number != 2)
            throw new InvalidOperationException("Unexpected battle result.");

        var returned = domain.Execute(ScriptSymbols.Battle.Pass, target);
        if (!returned.TryGetNative<Actor>(out var actor) || !ReferenceEquals(actor, boss))
            throw new InvalidOperationException("Expected the same entity.");

        // Clear only the script properties before returning an entity to the pool.
        engine.ClearDynamicMembers(boss);
        if (domain.Execute(ScriptSymbols.Battle.Combo, target).Kind != ValueKind.Null || boss.Hp != 76)
            throw new InvalidOperationException("Unexpected state after clearing the boss.");
        Console.WriteLine($"Boss #{boss.Id} HP {first.Number} -> {second.Number}, combo {combo.Number} -> null");
    }
}
