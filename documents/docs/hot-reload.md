# Hot reload in AuroraScript

Before writing code, identify the **loaded module**, its **resolved full path**, the **requested change** and the **state that must survive**. Check the loaded source and any successful patches. A function fragment alone cannot establish whether its module is patchable. If the source is unavailable, ask for the module declarations, includes and intended patch mode. Keep the patch separate from any host invocation code.

## 1. Decide whether the module can be patched

Inspect module declarations and follow `include` directives. Ignore comments, string literals, local declarations and the current values of runtime properties.

| Declaration or dependency | Consequence |
| --- | --- |
| `export const`, including `export const Number RATE = 1.5;` | The entire module is stable. |
| `export enum` or `export native func` | The entire module is stable. |
| `include` of stable exports | The including module is stable too. |
| `import` of a stable module | The caller can remain dynamic. The loaded dependency is reused. |
| `export func`, `export var`, non-exported `const`, `enum` or `native func` | These declarations allow a dynamic module. |

**Neither patch mode can edit a stable module**, even to change one ordinary function. Build the updated sources and create a new domain. A patch cannot introduce a stable export. Ordinary script writes to mutable state remain available in stable modules.

For new code, keep functions that need live fixes in a dynamic module. Put shared exported constants, enums and native functions in a separate module and use `import`. Use a typed `var` for a setting that all writers agree to keep typed. A setter may be enough to change a setting without a patch.

## 2. Choose the smallest change

| Change in a dynamic module | What to send |
| --- | --- |
| Change an ordinary function or add a member | **Incremental** source with the changed declarations only. Keep the function's `export` and caller-facing signature. |
| Use an existing module constant, enum or native function | Reference it by name. Repeating its declaration in an incremental patch fails even if the text is identical. |
| Change or remove a non-exported module constant, enum or native function | **Replace** with complete module source. Recreate imports, functions and required state. |
| Reset module state or remove an ordinary function | **Replace**. Omitted properties disappear and initializers run again. |
| Change an existing typed variable's type or visibility, remove it, or change a script object layout | Rebuild and create a new domain. |

An incremental patch retains omitted state. Redeclaring a writable variable runs its initializer. Reuse an existing import alias with the same target. Local constants belong to the function body and can change when that function changes.

A method can create a **dynamic property** by writing `m.RATE = 1.5` on the target module. If the property exists when the incremental patch is compiled, a patched function can read `RATE` directly. Leave it dynamic unless the source declares a contract. After a write of `"2"`, `RATE + 1` yields `"21"`. Do not insert `as Number` or a new typed declaration just because a sampled value was numeric.

## 3. Worked example in one domain

Apply each source separately to the same resolved path. Call `TEST.run(10)` once after each step.

### Initial module

The [runnable example](../examples/valid/hot-reload.as) returns **16** on its first call. The module now has `calls == 1`.

```as
@module(TEST);

const RATE = 1.5;
var Number calls = 0;

export func run(Number amount) Number {
    calls += 1;
    return amount * RATE + calls;
}
```

### Incremental patch

Add a bonus of 5. The existing counter advances to 2, so the result is **22**. The patch relies on declarations in the loaded module.

```as
export func run(Number amount) Number {
    calls += 1;
    return amount * RATE + 5 + calls;
}
```

### Replacement patch

Change the module constant and keep the bonus. This complete source initializes the counter to zero. Its first call returns **26**.

```as
@module(TEST);

const RATE = 2.0;
var Number calls = 0;

export func run(Number amount) Number {
    calls += 1;
    return amount * RATE + 5 + calls;
}
```

## 4. Apply and verify

- Confirm whether the caller wants a patch or a complete module. Label the source with the mode and path outside the script. Include dependencies that the host needs to resolve. Report any state that replacement will discard.
- Enable `WithRuntime(r => r.HotReload = true)` when configuring the host. Use trusted patch source and a disposable test domain. Use `domain.IncrementalPatch(fullPath, patchSource)` or `domain.ReplacePatch(fullPath, completeSource)`. The host requires an absolute path under its resolver. Keep the same `@module` name or omit it. A different path may create a new module.
- From script, `HotPatch.incremental(patchSource)` and `HotPatch.replace(completeSource)` target the current module. A path argument such as `HotPatch.incremental("./battle", patchSource)` resolves relative to the calling module. Set `ignoreDepends` to `true` to reuse all loaded dependencies. Otherwise dynamic dependencies can also receive patches.
- Use `aurora_check_file` for a complete workspace or `aurora_check_script` for self-contained source. MCP execution tools run with hot reload disabled. A standalone compile of a fragment cannot validate its bindings against a loaded module. Test the patch on the host in the same domain as the initial module.
- Invoke each entry by name again after patching. Retained function references can still execute old code while reading current module state. Check returned values, state, exports and repeated calls. Also try an incremental redeclaration of `RATE` and expect `AuroraCompilationException` before initialization. A script exception during initialization can leave earlier writes in place.
- Tell the caller which mode and path to use, what state survives, and which checks actually ran. If the target is stable or its declarations are unknown, explain the boundary before proposing a patch.

See [host integration](host-integration.md#hot-patch) and [language rules](language-reference.md). Look up `HotPatch.incremental` and `HotPatch.replace` with `aurora_get_runtime_api` for overloads.
