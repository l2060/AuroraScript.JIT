# AuroraScript language pack

Start with the [AI programming guide](docs/ai-programming-guide.md). Select a [topic](schema/guidance.json) for a rule, its conditions and a runnable input. Use the [example manifest](examples/examples.manifest.json) to reproduce results. For entries with a `projectFile` use the repository-relative source. The MCP package embeds it at the manifest path. Supply any `sources` map from the entry with the request.

| Question | Resource |
|---|---|
| What should the host call? | [Module and block patterns](docs/script-authoring-best-practices.md) |
| Can I hot reload this module? | [Patch rules and verification](docs/hot-reload.md) and [runnable baseline](examples/valid/hot-reload.as) |
| How do I preserve a type contract? | [Typed patterns](docs/typed-patterns.md) and [language principles](docs/language-design.md) |
| What syntax and behavior are defined? | [Quick reference](docs/aurora-script-ai.md), [language reference](docs/language-reference.md), [grammar](schema/aurora-script.ebnf) |
| Which optimizations apply? | [Performance guide](docs/performance-best-practices.md) |
| How do I read or edit XML? | [XML document API](docs/xml.md) and [runnable example](examples/valid/xml.as) |
| Which API is available? | [Script API](schema/runtime-api.json), [host API](schema/host-api.json), [host integration](docs/host-integration.md) |
| What does a diagnostic mean? | [Diagnostic codes](schema/diagnostics.json) and [result schema](schema/diagnostics.schema.json) |
