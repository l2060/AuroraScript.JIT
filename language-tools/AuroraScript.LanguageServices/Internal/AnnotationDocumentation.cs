using AuroraScript.Compiler;
using AuroraScript.LanguageServices.Features.Completion;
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
        LightweightBuiltinHoverQuery.IdentifierToken token;
        if ((uint)offset < (uint)sourceText.Length && IsOperator(sourceText[offset]))
        {
            if (!EditorCursor.TryToken(sourceText, offset, out var op)) return false;
            token = new(sourceText.Substring(op.Offset, op.Length), op.Offset, op.Offset + op.Length);
        }
        else if (!LightweightBuiltinHoverQuery.TryGetIdentifierAtPosition(sourceText, position, out token))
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

        var tip = Describe(keyword);
        if (tip.Code == null) return false;
        var masked = LightweightDeclarations.MaskCommentsAndStrings(sourceText);
        if (masked[start] == ' ') return false;

        // Contextual keywords can also be local names, e.g. var type = Array.
        if (keyword is Symbols.CTX_SWITCH or Symbols.CTX_SYNC or Symbols.CTX_FAILED or "case" or "default")
        {
            var after = masked.AsSpan(token.End).TrimStart();
            var prefix = masked.AsSpan(0, start).TrimEnd();
            if (after.IsEmpty) return false;
            if (keyword is Symbols.CTX_SWITCH or Symbols.CTX_SYNC && (!HasControlBlock(after) ||
                prefix.EndsWith("func", StringComparison.Ordinal))) return false;
            if (keyword == Symbols.CTX_FAILED && (after[0] != '{' || !FollowsTimedSync(prefix))) return false;
            if (keyword == "case" && (prefix.IsEmpty || prefix[^1] is not ('{' or ';' or '}') || after[0] is '=' or '.' or '(' or ';' or ',' || !InsideSwitch(prefix))) return false;
            if (keyword == "default" && (after[0] != ':' || !InsideSwitch(prefix))) return false;
        }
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

    private static bool IsOperator(char c) => c is '?' or '=' or '!' or '<' or '>' or '&' or '|' or '^';

    internal static bool HasControlBlock(ReadOnlySpan<char> header)
    {
        if (header.IsEmpty || header[0] != '(') return false;
        var depth = 0;
        for (var i = 0; i < header.Length; i++)
        {
            if (header[i] == '(') depth++;
            if (header[i] == ')' && --depth == 0)
                return header[(i + 1)..].TrimStart().StartsWith("{", StringComparison.Ordinal);
        }
        return false;
    }

    // Match the completed body and its header. Commas in a nested call do not introduce a timeout.
    private static bool FollowsTimedSync(ReadOnlySpan<char> before)
    {
        if (before.IsEmpty || before[^1] != '}') return false;
        int depth = 1, i = before.Length - 2;
        for (; i >= 0; i--)
        {
            if (before[i] == '}') depth++;
            if (before[i] == '{' && --depth == 0) break;
        }
        if (i < 0) return false;
        var header = before[..i].TrimEnd();
        if (header.IsEmpty || header[^1] != ')') return false;
        var timed = false;
        depth = 1;
        for (i = header.Length - 2; i >= 0; i--)
        {
            if (header[i] is ')' or ']' or '}') depth++;
            else if (header[i] == ',' && depth == 1) timed = true;
            else if (header[i] is '(' or '[' or '{' && --depth == 0)
            {
                var name = header[..i].TrimEnd();
                if (!timed || !name.EndsWith(Symbols.CTX_SYNC, StringComparison.Ordinal)) return false;
                var prefix = name[..^Symbols.CTX_SYNC.Length];
                return (prefix.IsEmpty || !LightweightBuiltinHoverQuery.IsIdentifierPart(prefix[^1])) &&
                    !prefix.TrimEnd().EndsWith("func", StringComparison.Ordinal);
            }
        }
        return false;
    }

    private static bool InsideSwitch(ReadOnlySpan<char> before)
    {
        var depth = 0;
        for (var i = before.Length - 1; i >= 0; i--)
        {
            if (before[i] == '}') depth++;
            if (before[i] != '{' || depth-- != 0) continue;
            var header = before[..i].TrimEnd();
            if (header.IsEmpty || header[^1] != ')') return false;
            var parentheses = 0;
            for (var j = header.Length - 1; j >= 0; j--)
            {
                if (header[j] == ')') parentheses++;
                if (header[j] != '(' || --parentheses != 0) continue;
                var name = header[..j].TrimEnd();
                if (name.Length >= 6 && name[..^6].TrimEnd().EndsWith("func", StringComparison.Ordinal)) return false;
                return name.EndsWith("switch", StringComparison.Ordinal) &&
                    (name.Length == 6 || !LightweightBuiltinHoverQuery.IsIdentifierPart(name[^7]) && name[^7] != '.');
            }
            break;
        }
        return false;
    }

    private static readonly CompletionItem[] English = Items(false);
    private static readonly CompletionItem[] Chinese = Items(true);

    private static CompletionItem[] Items(bool chinese) =>
        Array.ConvertAll(new[] { Symbols.CTX_FAILED, Symbols.CTX_SYNC, Symbols.CTX_SWITCH, "do", "for", "throw", "case", "default" }, keyword =>
        {
            var tip = Describe(keyword);
            return new CompletionItem(keyword, CompletionItemKind.Keyword, tip.Code,
                chinese ? tip.Chinese : tip.English, readOnly: false);
        });

    public static ReadOnlySpan<CompletionItem> StatementKeywords(string text, TextPosition position, string? locale)
    {
        var start = TextPositionMapper.ToOffset(text, position);
        while (start > 0 && LightweightBuiltinHoverQuery.IsIdentifierPart(text[start - 1])) start--;
        var before = text.AsSpan(0, start).TrimEnd();
        // Keep ordinary completions on the source span. A quoted brace or comma can
        // affect the backwards scan for a timed sync, so mask only when needed.
        if (!before.IsEmpty && (before[^1] == '/' || before[^1] == '}' &&
            before.Contains(Symbols.CTX_SYNC, StringComparison.Ordinal) && before.IndexOfAny("\"'`/") >= 0))
            before = LightweightDeclarations.MaskCommentsAndStrings(text).AsSpan(0, start).TrimEnd();
        if (before.IsEmpty || before[^1] is not (';' or '{' or '}' or ':')) return default;
        if (before[^1] == ':' && !InsideSwitch(before)) return default;
        if (before[^1] == '{' && before.Length > 1 && before[..^1].TrimEnd() is [.., '=' or ',' or '('])
            return default;
        var items = locale?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true ? Chinese : English;
        var first = FollowsTimedSync(before) ? 0 : 1;
        var end = InsideSwitch(before) ? items.Length : items.Length - 2;
        return items.AsSpan(first, end - first);
    }

    private static (string Code, string English, string Chinese) Describe(string keyword) =>
        keyword switch
        {
            "@module" => ("@module(NAME);",
                "Optional explicit lookup name for host module APIs and global.getModule. Place it first. Path imports also work without it.",
                "声明供宿主模块 API 和 global.getModule 使用的可选显式查询名称。放在第一个有效语句，省略时仍可按路径导入。"),
            "@global" or "declare" => ("@global();\ndeclare type Stats { static func mean(Number a, Number b) Number; }",
                "Keep host declarations in a separate file. Generate them with options.Compiler.GenerateNativeDeclarations(). Register the actual host types separately.",
                "将宿主声明放在单独文件中。可用 options.Compiler.GenerateNativeDeclarations() 导出，宿主仍需注册实际类型。"),
            "var" => ("var Number rate = 1.5;\nvar item = source();\nvar a = 1, b = 2;\n[a, b] = [b, a];",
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
            Symbols.CTX_SYNC or Symbols.CTX_FAILED => ("sync (gate, 0) { work(); } failed { return; }",
                "Use the same object for all accesses. Omit the timeout or pass -1 to wait indefinitely. Use 0 to try once or a positive integer for milliseconds. Explicit null is invalid. Only a failed acquisition runs failed. Exiting releases the lock, including on throw.",
                "用同一对象保护所有访问。省略时限或传 -1 表示无限等待，0 表示立即尝试，正整数指定等待毫秒数。不能传 null。仅获取失败时进入 failed。离开时自动释放，异常继续传播。"),
            Symbols.CTX_SWITCH or "case" or "default" => ("switch (n) { case 1, 2: return true; default: return false; }",
                "Match constant labels by strict equality. Arms exit automatically. Put the optional default last.",
                "按严格相等匹配常量，多个标签用逗号合并。分支自动退出，可选的 default 放在最后。"),
            "do" => ("do { count++; } while (count < limit);",
                "Run at least once. Continue jumps to the condition. Keep the final semicolon.",
                "先执行一次再判断。continue 跳到条件，末尾保留分号。"),
            "for" => ("for (var i = 0, j = n; i < j; i++, j--) {}\nfor (const item in items) {}",
                "An omitted condition is true. Updates run left to right. Each iteration has its own const binding.",
                "省略条件时视为真。多个更新从左到右执行。每轮迭代得到独立的只读绑定。"),
            "throw" => ("try { work(); } catch (error) { throw; }",
                "Inside catch, throw; propagates the original exception even if the binding changed.",
                "在 catch 内用 throw; 重新抛出原异常，修改捕获变量不影响原异常。"),
            "?" => ("var result = ready ? left : right;", "Only the selected expression runs.", "只计算选中的分支。"),
            "??" or "??=" => ("var n = value ?? 0;\nitems[i++] ??= 12;",
                "Only null selects the fallback. ??= reads the target once and writes back only for null.",
                "只有 null 才使用默认值。??= 只读取一次目标，且仅在值为 null 时写回。"),
            "===" or "!==" => ("1 === 1L\n1 !== \"1\"",
                "Compare numbers by exact value and objects by identity. No string or Boolean coercion.",
                "数值按精确值比较，对象按引用比较。不会转换字符串或布尔值。"),
            "&=" or "|=" or "^=" or "<<=" or ">>=" or ">>>=" => ("flags |= mask;\nflags >>>= 1;",
                "Bitwise assignment evaluates the receiver and index once. >>> fills with zeros.",
                "位运算复合赋值只求值一次接收者和下标。>>> 从高位补零。"),
            _ => default
        };
}
