using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Ast.Expressions;
using AuroraScript.Compiler.Ast.Statements;
using AuroraScript.Compiler.Backend.Code;
using AuroraScript.Compiler.Backend.Emission;
using AuroraScript.Compiler.Backend.Plans;

namespace AuroraScript.Mcp;

// Collected on the executable emission pass of one request. No extra inference pass.
internal sealed class ScriptAnalysis(JsonObject request) : IEmissionObserver
{
    private readonly JsonArray _functions = new();
    private readonly JsonArray _sites = new();
    private readonly JsonArray _findings = new();
    private readonly Dictionary<FunctionPlan, (ModulePlan Module, TypedFunctionCode Code)> _contexts = new();
    private readonly HashSet<(string File, int Offset, EmissionSite Kind)> _seen = new();
    private bool _truncated;
    private bool _checkedEntry;


    public void Function(ModulePlan module, FunctionPlan function, TypedFunctionCode code, bool direct)
    {
        _contexts[function] = (module, code);
        if (_functions.Count >= 128) { _truncated = true; return; }
        if (!_checkedEntry && request["arguments"] is JsonArray arguments &&
            module.Name == (request["moduleName"]?.GetValue<string>() ?? "TEST") &&
            function.Name == (request["methodName"]?.GetValue<string>() ?? "run") &&
            function.IsModuleFunction && function.Visibility == FunctionVisibility.Exported)
        {
            _checkedEntry = true;
            CheckJsonEntry(function, arguments);
        }
        var bindings = new JsonArray();
        foreach (var slot in function.LocalSlots)
        {
            if (slot.Declaration is not VariableDeclaration variable) continue;
            if (bindings.Count >= 64) { _truncated = true; break; }
            var initial = variable.Initializer;
            bindings.Add(new JsonObject
            {
                ["name"] = slot.Name,
                ["kind"] = slot.IsParameter ? "parameter" : function.IsModuleInitializer ? "module" : "local",
                ["contract"] = variable.DeclaredType?.DisplayName,
                ["initialShape"] = initial == null ? null : code.GetShape(module, initial)?.Name.Value,
                ["flowType"] = code.GetLocalType(slot.Id).ToString(),
                ["lineNumber"] = variable.Range.StartLine
            });
        }
        _functions.Add(new JsonObject
        {
            ["fileName"] = module.Source.FullPath, ["moduleName"] = module.Name, ["name"] = Name(function),
            ["lineNumber"] = function.Declaration.Range.StartLine,
            ["entry"] = direct ? "direct" : "script",
            ["declaredReturn"] = function.Declaration.ReturnType?.DisplayName,
            ["returnFlow"] = code.ReturnType.ToString(),
            ["captures"] = function.UpvalueSlots?.Length ?? 0,
            ["bindings"] = bindings
        });
    }

    private void CheckJsonEntry(FunctionPlan function, JsonArray arguments)
    {
        var parameters = function.Declaration.Parameters;
        for (var i = 0; i < Math.Min(arguments.Count, parameters.Count); i++)
        {
            var p = parameters[i];
            if (arguments[i] == null || p.IsSpreadOperator || p.DeclaredType?.Declaration is not TypeDeclaration)
                continue;
            _findings.Add(new JsonObject
            {
                ["code"] = "entry.json-instance", ["severity"] = "warning", ["topic"] = "types",
                ["function"] = Name(function), ["symbol"] = p.Name.Value,
                ["fileName"] = p.Range.FileName, ["lineNumber"] = p.Range.StartLine,
                ["columnNumber"] = p.Range.StartColumn,
                ["message"] = $"JSON argument {i + 1} has no {p.DeclaredType.DisplayName} identity. Accept dynamic input at the entry and explicitly construct the typed value."
            });
        }
    }

    private static string Name(FunctionPlan f) => f.IsModuleInitializer ? "<module>" : f.Name ?? "<lambda>";

    public void Site(FunctionPlan function, EmissionSite kind, AstNode node, string? symbol)
    {
        if (_sites.Count >= 256) { _truncated = true; return; }
        if (!_contexts.TryGetValue(function, out var context)) return;
        var range = node.Range;
        var file = range.FileName ?? context.Module.Source.FullPath;
        if (!_seen.Add((file, range.Offset, kind))) return;
        VariableDeclaration? moduleBinding = null;
        if (kind == EmissionSite.ModuleRead)
        {
            var binding = context.Code.GetName((NameExpression)node);
            if (!binding.ModuleSymbol.IsValid ||
                context.Module.Symbols[binding.ModuleSymbol].Declaration is not VariableDeclaration variable) return;
            moduleBinding = variable;
        }

        var repeated = InsideLoop(node, out var condition);
        var site = new JsonObject
        {
            ["function"] = Name(function), ["fileName"] = file, ["lineNumber"] = range.StartLine,
            ["columnNumber"] = range.StartColumn, ["kind"] = kind.ToString(), ["inLoop"] = repeated
        };
        if (symbol != null) site["symbol"] = symbol;
        if (moduleBinding != null) site["contract"] = moduleBinding.DeclaredType?.DisplayName;
        _sites.Add(site);

        switch (kind)
        {
            case EmissionSite.ProvenAssertion:
                Suggest("type.proven-assertion", "suggestion", "The instance is already proven compatible. Keep the assertion if its narrower view is required.", "types");
                break;
            case EmissionSite.ModuleRead when moduleBinding is { DeclaredType: null, IsConst: false }:
                Suggest("module.dynamic-binding", "suggestion", "Declare the binding type if every writer, including the host, guarantees it.", "module-variable");
                break;
            case EmissionSite.DynamicPropertyRead when condition:
                Suggest("loop.dynamic-bound", "performance", "Cache only if the loop requires an initial snapshot or the value and getter are invariant.", "loop");
                break;
            case EmissionSite.DynamicBinary when repeated:
                Suggest("loop.dynamic-operation", "performance", "Inspect operand types. Validate stable inputs before the loop when this preserves evaluation order.", "numeric");
                break;
            case EmissionSite.ArrayConstruction or EmissionSite.ObjectConstruction or EmissionSite.ClosureConstruction when repeated:
                Suggest("loop.construction", "performance", "Check lifetime, capture and identity before reusing a value across iterations.", "allocation");
                break;
        }

        void Suggest(string code, string severity, string message, string topic)
        {
            var finding = site.DeepClone().AsObject();
            finding["code"] = code;
            finding["severity"] = severity;
            finding["message"] = message;
            finding["topic"] = topic;
            _findings.Add(finding);
        }
    }

    private static bool InsideLoop(AstNode child, out bool condition)
    {
        condition = false;
        for (var parent = child.Parent; parent != null; child = parent, parent = parent.Parent)
        {
            switch (parent)
            {
                case FunctionDeclaration: return false;
                case ForStatement loop when child != loop.Initializer:
                    condition = child == loop.Condition;
                    return true;
                case WhileStatement loop:
                    condition = child == loop.Condition;
                    return true;
                case ForInStatement loop when child == loop.Body: return true;
            }
        }
        return false;
    }

    public void WriteTo(JsonObject result, bool compact)
    {
        result["warnings"] = _findings;
        result["truncated"] = _truncated;
        if (compact) return;
        result["functions"] = _functions;
        result["sites"] = _sites;
        result["scope"] = "Selected static emission sites. Confirm execution frequency, allocations and time by measurement.";
    }
}
