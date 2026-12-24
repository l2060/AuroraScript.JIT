# AuroraScript language pack

[Task templates](docs/ai-programming-guide.md) cover goals, deliverables and acceptance checks. [Guidance topics](schema/guidance.json) link decisions to examples. To reproduce a case from the [manifest](examples/examples.manifest.json), pass its inputs and `sources` map. For a `projectFile` use the repository-relative source. MCP embeds it at the manifest path.

| Question | Resource |
|---|---|
| What should the host call? | [Module and block patterns](docs/script-authoring-best-practices.md) |
| Can I hot reload this module? | [Patch rules and verification](docs/hot-reload.md) and [runnable baseline](examples/valid/hot-reload.as) |
| How do I branch on a dynamic type? | [`is` and `is not`](docs/language-reference.md#type-matching) · [Actor example](examples/valid/type-match.as) · MCP topic `type-match` |
| How do I preserve a type contract? | [Typed patterns](docs/typed-patterns.md) and [language principles](docs/language-design.md) |
| Which statement or operator fits my task? | [Syntax lookup and runnable MCP topics](docs/api-reference.md#language-syntax-lookup) |
| What syntax and behavior are defined? | [Quick reference](docs/aurora-script-ai.md), [language reference](docs/language-reference.md), [grammar](schema/aurora-script.ebnf) |
| Which optimizations apply? | [Performance guide](docs/performance-best-practices.md) |
| How do I read or edit XML? | [XML document API](docs/xml.md) and [runnable example](examples/valid/xml.as) |
| Which API is available? | [Lookup examples](docs/api-reference.md), [script API](schema/runtime-api.json), [host API](schema/host-api.json), [host integration](docs/host-integration.md) |
| How do I expose project types? | [ScriptDoc and native declarations](docs/script-doc.md) |
| What does a diagnostic mean? | [Diagnostic codes](schema/diagnostics.json) and [result schema](schema/diagnostics.schema.json) |
