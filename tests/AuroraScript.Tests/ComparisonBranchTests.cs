using AuroraScript.Runtime;
using AuroraScript.Tests.Infrastructure;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Xunit;

namespace AuroraScript.Tests;

public sealed class ComparisonBranchTests
{
    [Theory]
    [InlineData(CompilationMode.Dynamic)]
    [InlineData(CompilationMode.OnlyRun)]
#if NET9_0_OR_GREATER
    [InlineData(CompilationMode.Persistence)]
#endif
    public async Task ComparisonBranchesPreserveSignednessAndUnorderedResults(CompilationMode mode)
    {
        using var workspace = new TestWorkspace();
        var (_, domain) = await workspace.CompileModuleAsync("""
            @module(TEST);
            export func compare(float64 x, float64 y) {
                return [x < y ? 1 : 0, x <= y ? 1 : 0, x > y ? 1 : 0,
                        x >= y ? 1 : 0, x == y ? 1 : 0, x != y ? 1 : 0];
            }
            export func effects(float64 x, float64 y) {
                var hits = 0;
                if (x <= y || ++hits > 0) hits += 2;
                if (x > y && ++hits > 0) hits += 4;
                return hits;
            }
            export func unsigned(uint64 a, uint64 b) {
                return [a < b ? 1 : 0, a >= b ? 1 : 0, a < b, a >= b];
            }
            export func signed(int32 a, int32 b) {
                if (a < b) return 1;
                return 0;
            }
            """, mode);
        using var scope = domain;
        foreach (var (x, y) in new[] { (0d, -0d), (1d, -3d), (-3d, 1d), (double.NaN, 4d),
            (5d, double.NaN), (double.PositiveInfinity, double.PositiveInfinity) })
        {
            var a = ScriptDatum.FromNumber(x);
            var b = ScriptDatum.FromNumber(y);
            ScriptAssert.Equal(new object[] { x < y ? 1 : 0, x <= y ? 1 : 0, x > y ? 1 : 0,
                x >= y ? 1 : 0, x == y ? 1 : 0, x != y ? 1 : 0 }, domain.Execute("TEST", "compare", a, b));
            ScriptAssert.Equal((x <= y ? 2 : 3) + (x > y ? 5 : 0), domain.Execute("TEST", "effects", a, b));
        }
        ScriptAssert.Equal(new object[] { 0, 1, false, true }, domain.Execute("TEST", "unsigned",
            ScriptDatum.FromUInt64(ulong.MaxValue), ScriptDatum.FromUInt64(0)));
        ScriptAssert.Equal(1, domain.Execute("TEST", "signed", ScriptDatum.FromInt32(-1), ScriptDatum.FromInt32(1)));
#if NET9_0_OR_GREATER
        if (mode == CompilationMode.Persistence)
        {
            var methods = Assembly.Load(File.ReadAllBytes(Path.Combine(workspace.Root, "test-output.dll")))
                .GetTypes().SelectMany(t => t.GetMethods()).ToArray();
            List<OpCode> Codes(string name)
            {
                var codes = new List<OpCode>();
                IlReader.GetCalls(methods.Single(m => m.Name == name + "$typed"), codes.Add);
                return codes;
            }
            var compare = Codes("compare");
            foreach (var opcode in new[] { OpCodes.Bge_Un, OpCodes.Bgt_Un, OpCodes.Ble_Un,
                OpCodes.Blt_Un, OpCodes.Bne_Un, OpCodes.Beq })
                Assert.Contains(opcode, compare);
            Assert.Contains(OpCodes.Bge, Codes("signed"));
            Assert.Contains(OpCodes.Bge_Un, Codes("unsigned"));
            Assert.Contains(OpCodes.Ble, Codes("effects"));
        }
#endif
    }
}
