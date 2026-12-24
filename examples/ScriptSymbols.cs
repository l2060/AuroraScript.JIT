using AuroraScript.Runtime;

namespace Examples;

// Symbols can be shared across domains and reused after hot patches.
internal static class ScriptSymbols
{
    public static readonly ScriptMethodSymbol TestHotPatch = new("HOT_RELOAD", "testHotPatch");
    public static readonly ScriptMethodSymbol Md5 = new("MD5_LIB", "MD5");
    public static readonly ScriptMethodSymbol Main = new("MAIN", "main");
    public static readonly ScriptMethodSymbol TestCallback = new("TIMER_LIB", "testCallback");
    public static readonly ScriptMethodSymbol RunAStarExample = new("ASTAR", "runExample");
    public static readonly ScriptMethodSymbol RunPerfBench = new("PERF_BENCH", "run");
    public static readonly ScriptMethodSymbol ScriptDamageCombo = new("DAMAGE_SCRIPT", "combo");
    public static readonly ScriptMethodSymbol NativeDamageCombo = new("DAMAGE_NATIVE", "combo");

    public static class Battle
    {
        public static readonly ScriptMethodSymbol Strike = new("BATTLE", "strike");
        public static readonly ScriptMethodSymbol Combo = new("BATTLE", "combo");
        public static readonly ScriptMethodSymbol Pass = new("BATTLE", "pass");
    }

    public static class Builtin
    {
        public static readonly ScriptMethodSymbol TestNative = new("BUILTIN", "testNative");
        public static readonly ScriptMethodSymbol TestFileSystem = new("BUILTIN", "testFileSystem");
        public static readonly ScriptMethodSymbol TestHttpGet = new("BUILTIN", "testHttpGet");
    }

    public static class Patch
    {
        public static readonly ScriptMethodSymbol Good = new("testPatch", "good");
        public static readonly ScriptMethodSymbol Hello = new("test", "hello");
        public static readonly ScriptMethodSymbol World = new("test", "world");
        public static readonly ScriptMethodSymbol Reset = new("test", "reset");
    }

    public static class Syntax
    {
        public static readonly ScriptMethodSymbol TestSyntax = new("SYNTAX", "testSyntax");
    }



    public static class Unit
    {
        public static readonly ScriptMethodSymbol DeepInterruption = new("UNIT_LIB", "deepInterruption");
        public static readonly ScriptMethodSymbol TestEmpty = new("UNIT_LIB", "testEmpty");
        public static readonly ScriptMethodSymbol TestMd5 = new("UNIT_LIB", "testMD5");
        public static readonly ScriptMethodSymbol TestClosure = new("UNIT_LIB", "testClosure");
        public static readonly ScriptMethodSymbol TestInput = new("UNIT_LIB", "testInput");
        public static readonly ScriptMethodSymbol TestDatetime = new("UNIT_LIB", "testDatetime");
        public static readonly ScriptMethodSymbol TestDeConstruct = new("UNIT_LIB", "testDeConstruct");
        public static readonly ScriptMethodSymbol TestRegex = new("UNIT_LIB", "testRegex");
        public static readonly ScriptMethodSymbol TestJson = new("UNIT_LIB", "testJson");
        public static readonly ScriptMethodSymbol TestClrType = new("UNIT_LIB", "testClrType");
        public static readonly ScriptMethodSymbol TestIterator = new("UNIT_LIB", "testIterator");
        public static readonly ScriptMethodSymbol Test = new("UNIT_LIB", "test");
        public static readonly ScriptMethodSymbol TestClrFunc = new("UNIT_LIB", "testClrFunc");
        public static readonly ScriptMethodSymbol TestDeconstruction = new("UNIT_LIB", "testDeconstruction");
        public static readonly ScriptMethodSymbol TestProxy = new("UNIT_LIB", "testProxy");
        public static readonly ScriptMethodSymbol TestArray = new("UNIT_LIB", "testArray");
        public static readonly ScriptMethodSymbol TestPeculiarity = new("UNIT_LIB", "testPeculiarity");
        public static readonly ScriptMethodSymbol BenchmarkNumbers = new("UNIT_LIB", "benchmarkNumbers");
        public static readonly ScriptMethodSymbol BenchmarkArrays = new("UNIT_LIB", "benchmarkArrays");
        public static readonly ScriptMethodSymbol BenchmarkClosure = new("UNIT_LIB", "benchmarkClosure");
        public static readonly ScriptMethodSymbol BenchmarkObjects = new("UNIT_LIB", "benchmarkObjects");
        public static readonly ScriptMethodSymbol BenchmarkStrings = new("UNIT_LIB", "benchmarkStrings");
        public static readonly ScriptMethodSymbol TestFor = new("UNIT_LIB", "testFor");
        public static readonly ScriptMethodSymbol TestMd5Thousand = new("UNIT_LIB", "testMD5_1000");
        public static readonly ScriptMethodSymbol TestDraw = new("UNIT_LIB", "testDraw");
        public static readonly ScriptMethodSymbol ExternalDeclare = new("UNIT_LIB", "externalDeclare");
    }
}
