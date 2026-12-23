using AuroraScript.LanguageServices.Text;
using System;
using System.Collections.Generic;

namespace AuroraScript.LanguageServices.Diagnostics;

public sealed class LanguageDiagnostic
{
    public LanguageDiagnostic(string code, string message, TextRange range, LanguageDiagnosticSeverity severity)
    {
        Code = code;
        Message = message;
        Range = range;
        Severity = severity;
    }

    public string Code { get; }
    public string Message { get; }
    public TextRange Range { get; }
    public LanguageDiagnosticSeverity Severity { get; }
    public IReadOnlyList<LanguageQuickFix> QuickFixes { get; init; } = Array.Empty<LanguageQuickFix>();

    internal LanguageDiagnostic WithTDocFixes(string name, string? type)
    {
        var fixes = new List<LanguageQuickFix>(2);
        if (type != null) fixes.Add(LanguageQuickFix.DeclareTDocType(name, Range, type));
        fixes.Add(LanguageQuickFix.QuoteTDocName(name, Range));
        return new LanguageDiagnostic(Code, Message, Range, Severity) { QuickFixes = fixes };
    }
}

public sealed record LanguageQuickFix(string Title, TextEdit Edit, bool IsPreferred = false)
{
    internal static LanguageQuickFix DeclareTDocType(string name, TextRange range, string type) =>
        new($"Declare '{name}' as {type}", new TextEdit(range with { End = range.Start }, type + " "), IsPreferred: true);

    internal static LanguageQuickFix QuoteTDocName(string name, TextRange range) =>
        new($"Quote TDoc member name '{name}'", new TextEdit(range, $"\"{name}\""));
}
