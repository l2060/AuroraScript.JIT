using AuroraScript.LanguageServices.Features.Hover;
using AuroraScript.LanguageServices.Text;
using System;

namespace AuroraScript.LanguageServices.Internal;

internal static class AnnotationDocumentation
{
    public static bool TryGetHover(string sourceText, TextPosition position, string? locale, out HoverResult hover)
    {
        hover = null!;
        var offset = TextPositionMapper.ToOffset(sourceText, position);
        if (offset >= 0 && offset < sourceText.Length && sourceText[offset] == '@')
            position = new TextPosition(position.Line, position.Character + 1);
        if (!LightweightBuiltinHoverQuery.TryGetIdentifierAtPosition(sourceText, position, out var token))
            return false;

        var start = token.Start;
        var keyword = token.Value;
        if (start > 0 && sourceText[start - 1] == '@')
        {
            start--;
            keyword = "@" + keyword;
        }

        var previous = start - 1;
        while (previous >= 0 && char.IsWhiteSpace(sourceText[previous])) previous--;
        if (previous >= 0 && sourceText[previous] == '.') return false;

        (string Code, string English, string Chinese) tip = keyword switch
        {
            "@module" => ("@module(NAME);",
                "Optional explicit lookup name for host module APIs and global.getModule. Place it first. Path imports also work without it.",
                "声明供宿主模块 API 和 global.getModule 使用的可选显式查询名称。放在第一个有效语句，省略时仍可按路径导入。"),
            "@global" or "declare" => ("@global();\ndeclare type Stats { static func mean(Number a, Number b) Number; }",
                "Keep host declarations in a separate file. Generate them with options.Compiler.GenerateNativeDeclarations(). Register the actual host types separately.",
                "将宿主声明放在单独文件中。可用 options.Compiler.GenerateNativeDeclarations() 导出，宿主仍需注册实际类型。"),
            "var" => ("var Number rate = 1.5;\nvar item = source();",
                "A typed binding checks every write. Use it for mutable module settings. An untyped var can change type.",
                "可变模块配置适合显式标注类型，每次写入都会检查。未标注的 var 可以改变类型。"),
            "const" => ("const Array cases = [];\ncases.push(1);",
                "The binding stays fixed. The array contents can change. Use typed iteration when reading dynamic elements.",
                "绑定固定，数组内容仍可修改。读取动态元素时可在循环变量上标注类型。"),
            "type" => ("type Transform(Number x) Number;\ntype Job { Number input; func complete() void; }",
                "Use a function signature for callbacks and an object contract for fields and methods. Check nullable receivers before use.",
                "用函数签名约束回调，用对象类型描述字段和方法。访问可空对象前先判空。"),
            "native" => ("native func scale(Number x, Number factor) Number { return x * factor; }",
                "Use typed helpers for repeated computations. For batches, reuse caller-owned packed arrays and check output capacity before writing.",
                "为反复执行的计算声明参数和返回类型。批量计算可复用调用方的紧凑数组，写入前检查容量。"),
            "not" => ("if (value is not Number n || n <= 0) return 0;\nreturn n;",
                "The test succeeds on a mismatch. The binding is available when the type matches, including the right side of || and after this guard.",
                "类型不匹配时条件成立。匹配成功后，右侧条件和提前返回语句之后都可以读取 n。"),
            "is" => ("if (value is Number n && n > 0) return n;",
                "Tests a value once. A mismatch returns false. The read-only binding is available wherever a match is guaranteed.",
                "只求值一次，类型不匹配时返回 false。仅在确定匹配成功的路径上可以读取只读变量。"),
            "as" => ("const n = raw as Number;",
                "Checks this value once. It does not parse strings or constrain later writes to raw.",
                "仅检查本次表达式的值，不解析字符串，也不约束 raw 以后的写入。"),
            _ => default
        };
        if (tip.Code == null) return false;
        var masked = LightweightDeclarations.MaskCommentsAndStrings(sourceText);
        if (masked[start] == ' ') return false;

        // Contextual keywords can also be local names, e.g. var type = Array.
        if (keyword == "not")
        {
            var before = masked.AsSpan(0, start).TrimEnd();
            if (!before.EndsWith("is", StringComparison.Ordinal) ||
                (before.Length > 2 && LightweightBuiltinHoverQuery.IsIdentifierPart(before[^3]))) return false;
        }
        if (keyword is "type" or "native" or "declare" or "is" or "not")
        {
            var next = token.End;
            while (next < masked.Length && char.IsWhiteSpace(masked[next])) next++;
            if (next < masked.Length && !LightweightBuiltinHoverQuery.IsIdentifierStart(masked[next]))
                return false;
        }

        var notes = locale?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true ? tip.Chinese : tip.English;
        var markdown = $"```{BuiltinTypeFormatter.MarkdownLanguageId}\n{tip.Code}\n```\n\n{notes}";
        hover = new HoverResult(markdown, LightweightBuiltinHoverQuery.RangeFromOffsets(sourceText, start, token.End));
        return true;
    }
}
