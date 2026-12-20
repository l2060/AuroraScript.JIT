# AuroraScript Compiler And Runtime Map

Use this map when changing language behavior.

## Frontend

- Lexer: `src/Compiler/Analyzer/AuroraLexer.cs`
- Parser: `src/Compiler/Analyzer/AuroraParser.cs`
- Resolved source identity: `src/Core/ScriptSourceReference.cs`
- Module graph resolution/linking: `src/Compiler/ScriptCompiler.cs`
- Operator table: `src/Compiler/Operator.cs`
- AST nodes: `src/Compiler/Ast`

`@module(NAME);` is optional explicit-name metadata used by host lookup APIs and script `global.getModule`. Module graph identity is normalized `ScriptSourceReference.FullPath`; anonymous modules have no filename-derived name, and only explicit names participate in name-conflict checks.

## Backend

- Module planning: `src/Compiler/Backend/BackendCompiler.cs`
- Function binding and local scopes: `src/Compiler/Backend/Binding/FunctionBinder.cs`
- Closure capture planning: `src/Compiler/Backend/Binding/ClosurePlanner.cs`
- Const assignment checks: `src/Compiler/Backend/Analysis/ConstAssignmentAnalyzer.cs`
- Module const inlining: `src/Compiler/Backend/Analysis/ModuleConstInliningAnalyzer.cs`
- Typed flow analysis: `src/Compiler/Backend/Code/TypedFunctionBuilder.cs`, `src/Compiler/Backend/Code/TypedModuleCode.cs`
- Typed CIL emission: `src/Compiler/Backend/Emission/TypedCilEmitter.cs`
- Native-object locals, field mutation, and direct CLR calls: `src/Compiler/Backend/Emission/TypedCilEmitter.NativeObjects.cs`
- Generated host-export catalog and direct calls: `src/Compiler/Backend/HostExportCatalog.cs`, `src/Compiler/Backend/Emission/TypedCilEmitter.cs`
- Hosting source generator (packed as an analyzer inside `AuroraScript.JIT`): `language-tools/AuroraScript.Hosting.Generators`
- Module and domain initialization: `src/Compiler/Backend/Emission/ModuleInitializerEmitter.cs`, `src/Compiler/Backend/Emission/BackendBuildEmitter.cs`

## Runtime

- Engine entry point: `src/AuroraEngine.cs`
- Domain: `src/Runtime/ScriptDomain.cs`
- Path-keyed module registry and explicit-name lookup: `src/Runtime/ScriptGlobal.cs`
- Runtime module metadata: `src/Runtime/ScriptModule.cs`
- Compact value representation: `src/Runtime/ScriptDatum.cs` (`ValueKind.Int64` / `UInt64` for exact 64-bit integers)
- Storage tags (not the script type-name registry): `src/Runtime/ValueKind.cs`
- Interned `typeof` strings: `src/Runtime/TypeNames.cs`
- Object identity for `typeof` / `GetTypeName`: `ScriptObject.TypeOfValue` in `src/Runtime/Types/ScriptObject.cs`
- TDoc binder, reader, and writer: `src/Runtime/Serialization`
- NativeType TDoc contract: `src/Runtime/Serialization/INativeTypedDocument.cs`, `TypedDocumentOutput.cs` (`WriteMember` / `WriteElement` / `WriteValue`), `TypedDocumentInput.cs`, `TypedDocumentNativeCatalog.cs`
- Packed-array wrapper restore at object/dynamic boundaries: `src/Runtime/PackedArrayBoundaryOps.cs`
- Primitive dynamic boundaries: `src/Runtime/ValueOps.cs`
- Object and collection boundaries: `src/Runtime/ObjectOps.cs`, `src/Runtime/IterationOps.cs`
- Calls and lightweight frames: `src/Runtime/CallOps.cs`, `src/Runtime/CallFrameOps.cs`
- Scope and exception boundaries: `src/Runtime/ScopeOps.cs`, `src/Runtime/ExceptionOps.cs`
- Shared prototypes: `src/Runtime/Types/Prototypes.cs`; NativeType-owned frozen prototypes and `RegisterNativeMembers`: `language-tools/AuroraScript.Hosting.Generators/AuroraNativeObjectGenerator.cs`
- Console/JSON/TDoc/Math/Conv8/Env/HotPatch (NativeType): `src/Runtime/Builtin`
- NativeType source generator: `language-tools/AuroraScript.Hosting.Generators/AuroraNativeObjectGenerator.cs`
- Host export attributes: `src/Hosting` (`NativeTypeAttribute`, `ExportAttribute`, `NativePackageAttribute`); engine-only primitive markers: internal `NativeReceiverAttribute` and `ReceiverExportAttribute`
- NativeType / NativePackage validation: `src/Hosting/NativeExportType.cs`
- Opt-in extension packages (`fs`, `http`): `src/Core/NativePackages.cs`, `src/Core/NativePackageRegistry.cs`, `src/Source/NativePackageScriptSourceResolver.cs`
- Compiler native-type catalog: `src/Compiler/Backend/HostExportCatalog.cs`; application types come from `CompilerOptions.NativeTypes` (`AddNativeType` / `WithNativeTypes` / `ClearNativeTypes`)
- NativeType business inheritance and optional dynamic properties in [NativeMembers](../../src/Runtime/NativeMembers.cs) and [NativeDynamicFields](../../src/Runtime/Property/NativeDynamicFields.cs). See the [contract](native-type-composition.md) and [verification checklist](native-type-composition-tasks.md).
- Hot-patch graph and path matching: `src/Compiler/IncrementalCompiler.cs`, `src/Compiler/Backend/Emission/HotPatchEmitter.cs`

## Tests To Update

- Syntax and parser behavior: `tests/AuroraScript.Tests/ParserSyntaxTests.cs`
- Lexer behavior: `tests/AuroraScript.Tests/LexerTests.cs`
- Backend plans and diagnostics: `tests/AuroraScript.Tests/CompilerBackendPlanTests.cs`
- Integer storage, wrapping arithmetic, and remainder: `tests/AuroraScript.Tests/IntegerSpecializationTests.cs`, `tests/AuroraScript.Tests/CompilerBackendPlanTests.cs`
- Exact `int64`/`uint64` primitives, TDoc/JSON, and object keys: `tests/AuroraScript.Tests/Int64PrimitiveTests.cs`
- Runtime language behavior: `tests/AuroraScript.Tests/LanguageFeatureExecutionTests.cs`, `tests/AuroraScript.Tests/StatementExecutionTests.cs`
- `typeof` and native object names: `tests/AuroraScript.Tests/ExpressionExecutionTests.cs`, `tests/AuroraScript.Tests/PackedArrayTests.cs`
- Exact `check` assertions: `tests/AuroraScript.Tests/TypeCheckTests.cs`
- Module graph and build errors: `tests/AuroraScript.Tests/ModuleCompilationTests.cs`
- Regression coverage: `tests/AuroraScript.Tests/ReleaseRegressionTests.cs`, `tests/AuroraScript.Tests/CompilationModeTests.cs`
- Host export generator and diagnostics: `tests/AuroraScript.Tests/HostExportGeneratorTests.cs`, `tests/AuroraScript.Tests/AuroraExportGeneratorDiagnosticTests.cs`
- Native-object direct calls and CLR locals: `tests/AuroraScript.Tests/NativeObjectDirectCallTests.cs`
- Primitive string catalog and native returns: `tests/AuroraScript.Tests/StringOptimizationTests.cs`
- Number / int64 / uint64 `toString` formatting: `tests/AuroraScript.Tests/NumberFormattingTests.cs`
- Extension packages and catalog APIs: `tests/AuroraScript.Tests/BuiltInModuleTests.cs`, `tests/AuroraScript.Tests/EngineOptionsAndSourceTests.cs`
- Env clock exports: `tests/AuroraScript.Tests/EnvSupportTests.cs`

