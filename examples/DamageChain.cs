using AuroraScript.Hosting;
using System;

namespace Examples;

[NativeType("DamageSink")]
[ScriptDoc("Receives the final damage of each hit in this battle.")]
public sealed partial class DamageSink
{
    [Export]
    public DamageSink() { }

    public readonly record struct Hit(int Source, int Target, double Damage, bool Critical);

    public Hit Last { get; private set; }
    public Hit Previous { get; private set; }
    public int Count { get; private set; }
    public double Total { get; private set; }

    [Export("submit")]
    [ScriptDoc("Applies one hit synchronously and returns the damage dealt.")]
    public double Submit(int source, int target, double damage, bool critical)
    {
        // 游戏中可在这里扣血或把值拷贝进战斗事件队列。不要保存可复用的链对象。
        Previous = Last;
        Last = new Hit(source, target, damage, critical);
        Count++;
        Total += damage;
        return damage;
    }
}

[NativeType("DamageChain")]
[ScriptDoc("Reusable damage builder. Finish a hit before starting the next one.")]
public sealed partial class DamageChain
{
    private int _source;
    private int _target;
    private double _damage;
    private bool _critical;

    [Export]
    public DamageChain() { }

    [Export("begin")]
    [ScriptDoc("Starts a new hit and resets all modifiers.")]
    public DamageChain Begin(int source, int target, double power)
    {
        _source = source;
        _target = target;
        _damage = power;
        _critical = false;
        return this;
    }

    [Export("scale")]
    public DamageChain Scale(double factor)
    {
        _damage *= factor;
        return this;
    }

    [Export("crit")]
    public DamageChain Crit(double multiplier)
    {
        _critical = true;
        return Scale(multiplier);
    }

    [Export("armor")]
    public DamageChain Armor(double reduction)
    {
        _damage = Math.Max(0, _damage - reduction);
        return this;
    }

    [Export("submit")]
    public double Submit(DamageSink sink) => sink.Submit(_source, _target, _damage, _critical);
}
