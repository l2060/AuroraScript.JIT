# AuroraScript task templates

Use a short request when the outcome is clear. With the MCP prompt `aurora_design_script` only `task` is required. Supply the other fields when they change what counts as done.

| Field | What to specify |
|---|---|
| `task` | Who calls the code, what should happen and what should stay unchanged |
| `deliverables` | Files, entry points, tests, explanation or measurements the caller needs |
| `acceptance` | Inputs and expected values, errors, side effects or a measurable target |
| `constraints` | Actual limits such as host registrations, compatibility or buffer ownership |
| `pattern` | Optional example topic from `aurora_get_guidance`. The prompt also accepts `jobs` for `callable` and `packed` for `packed-array` |

Choose the implementation from the request and project evidence. Use the existing caller and tests to fill routine gaps. Check the delivered artifact against the criteria. When a check fails, diagnose the cause, correct it and rerun affected cases. If a dependency blocks verification, complete independent work and identify the missing evidence. Report observed results and material assumptions in the caller's language.

## Syntax examples

Choose a [syntax topic](api-reference.md#language-syntax-lookup) and pass it as `pattern` to `aurora_design_script` or as `topic` to `aurora_get_guidance`. For example, `null-operators` tests a single index increment and preserves zero. Run trusted examples with `aurora_run_script` using the returned `source`, `moduleName`, `methodName` and `arguments`. Compare `result` with `expected`.

## Example requests

These are `prompts/get` arguments for `aurora_design_script`.

```json
{
  "task": "Compute squared distance from the origin for a JSON point.",
  "deliverables": "A module exporting TEST.run(raw) and reproducible checks.",
  "acceptance": "Return 25 for {x:3,y:4}, 0 for the origin and null for null. Preserve the input.",
  "pattern": "types"
}
```

```json
{
  "task": "Expose a mean function to scripts from a C# host.",
  "deliverables": "Stats registration, documented declarations and a script call.",
  "acceptance": "Generated and checked-in signatures agree. Stats.mean(2, 4) returns 3 on the registered host.",
  "constraints": "Keep hand-written globals intact.",
  "pattern": "ScriptDoc"
}
```

| Task | Deliverable | Acceptance evidence |
|---|---|---|
| Fix a regression | Reproducer, fix and regression test | The failing case now meets its contract and nearby behavior still passes |
| Change an API | Implementation, matching metadata and a usage example | Lookup resolves the correct receiver and overload. The example produces the specified result or diagnostic |
| Optimize a workload | Candidate and comparable baseline | Same results and side effects. Compare warmed time and allocated bytes with the same inputs, host and JIT settings |
| Patch a live module | Patch mode, target path and source | Check eligibility including includes. Verify expected state and exports in one hot-reload-enabled domain |

## Choose evidence for the task

- For a [module or block](script-authoring-best-practices.md), match the host entry and include the real dependencies. JSON objects are dynamic. When a typed helper needs a [script instance](typed-patterns.md), accept the JSON at a dynamic entry and construct the instance there.
- For [API lookup](api-reference.md), distinguish script built-ins, .NET host methods and project exports. A declaration describes a capability. The host supplies its implementation.
- For compilation, `aurora_check_script` and `aurora_check_file` return `valid` and `diagnostics`. `aurora_build_workspace` reports `success`. Pass enabled `packages` for static checks. Diagnostic codes work with `aurora_explain_diagnostic`.
- For trusted code, `aurora_run_script` and `aurora_run_file` compile and execute. Check `success`, compare `result` and inspect relevant side effects. The worker runs with local account permissions. Verify registered packages, project types, importing blocks and [hot reload](hot-reload.md) on the configured host.
- For [performance](performance-best-practices.md), `aurora_analyze_script` identifies selected static emission sites. Use measurements for runtime claims.
