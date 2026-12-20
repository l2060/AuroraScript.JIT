using AuroraScript.Runtime;
using System;
using System.Diagnostics;

namespace Examples;

internal static class DamageExample
{
    public static void Measure(ScriptDomain domain)
    {
        foreach (var combo in new[] { ScriptSymbols.ScriptDamageCombo, ScriptSymbols.NativeDamageCombo })
        {
            var battle = new DamageSink();
            var targetDatum = domain.Engine.ToNativeDatum(battle);

            void Combo(int source, int target, double power, int repeats)
            {
                var count = battle.Count;
                var total = battle.Total;
                var result = domain.Execute(combo, targetDatum, ScriptDatum.FromNumber(source),
                    ScriptDatum.FromNumber(target), ScriptDatum.FromNumber(power), ScriptDatum.FromNumber(repeats));
                var first = new DamageSink.Hit(source, target, Math.Max(0, power * 3 - 30), true);
                var second = new DamageSink.Hit(source, target, Math.Max(0, power - 20), false);
                var expected = (first.Damage + second.Damage) * repeats;
                if (battle.Count - count != 2 * repeats || battle.Total - total != expected ||
                    !ScriptDatum.TryToNumber(result, out var amount) || amount != expected ||
                    (repeats > 0 && (battle.Previous != first || battle.Last != second)))
                    throw new InvalidOperationException($"{combo.ModuleName} returned {result}, submitted {battle.Previous}, {battle.Last}");
            }

            Combo(7, 42, 100, 1);
            Console.WriteLine($"{combo.ModuleName}  {battle.Previous} + {battle.Last} = {battle.Total}");
            Combo(8, 43, 5, 1); // 护甲完全抵消伤害，仍提交两次
            Combo(8, 43, 100, 0);

            // 每批只从宿主进入脚本一次。计时包含两次提交/连击，排除编译、预热和输出。
            const int repeats = 10_000;
            const int hits = repeats * 2;
            for (var i = 0; i < 4; i++) Combo(7, 42, 100, repeats);
            var times = new double[7];
            var allocations = new long[times.Length];
            for (var i = 0; i < times.Length; i++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();
                Combo(7, 42, 100, repeats);
                times[i] = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
                allocations[i] = GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Array.Sort(times);
            Array.Sort(allocations);
            var middle = times.Length / 2;
            Console.WriteLine($"Median of {times.Length} x {hits} hits: {times[middle] / hits:F1} ns/hit, " +
                $"{allocations[middle]} B/batch, {(double)allocations[middle] / hits:F3} B/hit");
        }
    }
}
