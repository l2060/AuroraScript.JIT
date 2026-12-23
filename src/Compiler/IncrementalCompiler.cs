using AuroraScript.Compiler.Analyzer;
using AuroraScript.Compiler.Ast;
using AuroraScript.Compiler.Backend;
using AuroraScript.Compiler.Backend.Builders;
using AuroraScript.Compiler.Backend.Analysis;
using AuroraScript.Compiler.Backend.Emission;
using AuroraScript.Compiler.GlobalDeclarations;
using AuroraScript.Core;
using AuroraScript.Runtime;
using AuroraScript.Source;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AuroraScript.Compiler
{
    internal delegate ScriptDatum DynamicCallMethod(ScriptContext ctx, ReadOnlySpan<ScriptDatum> args);
    internal class IncrementalCompiler(ScriptDomain _domain, EngineOptions _options, AbstractCILBuilder _builder)
    {
        public readonly ScriptDomain Domain = _domain;
        public readonly EngineOptions Options = _options;
        public readonly AbstractCILBuilder Builder = _builder;

        // A patch preserves the loaded module object at the same absolute source path.
        public async Task<DynamicCallMethod> BuildPatchAsync(
            ScriptSource source,
            HotPatchType patchType,
            CancellationToken cancellationToken = default)
        {
            var sourcePath = ScriptPath.NormalizeFullPath(source.FullPath);
            if (Domain.Global.GetModuleByPath(sourcePath)?.StableExport is { } reason)
                throw ModulePatchRules.StableModule(sourcePath, reason);

            var globalDeclarations = await BuildGlobalDeclarationIndexAsync(cancellationToken).ConfigureAwait(false);
            var moduleSyntaxTrees = await BuildSyntaxTreeAsync(source, cancellationToken, globalDeclarations).ConfigureAwait(false);
            LinkModules(moduleSyntaxTrees);
            var mainModule = moduleSyntaxTrees.First(
                module => ScriptPath.Comparer.Equals(module.Source.FullPath, sourcePath));
            SelectPatchModules(moduleSyntaxTrees, mainModule, patchType);
            foreach (var module in moduleSyntaxTrees)
                if (ModulePatchRules.StableExport(module) is { } export)
                    throw ModulePatchRules.StableModule(module.Source.FullPath, export);

            ValidateLinkedTypeReferences(moduleSyntaxTrees, globalDeclarations);
            ValidateExplicitModuleNames(moduleSyntaxTrees);

            moduleSyntaxTrees.Remove(mainModule);
            var dependencies = moduleSyntaxTrees.ToArray();

            var backend = new BackendCompiler(Builder, Options, globalDeclarations);
            var session = backend.CreateHotPatchPlans(mainModule, dependencies, Domain.Global, patchType, out var mainModulePlan, cancellationToken);
            var emitter = new HotPatchEmitter(
                new EmissionSession(session, Builder, emitExecutableCode: true, forceModuleDefinitions: true),
                patchType);
            return emitter.Emit(mainModulePlan);
        }

        private void SelectPatchModules(List<ModuleDeclaration> modules, ModuleDeclaration main, HotPatchType patchType)
        {
            if (main.Imports.Count == 0) return;

            // Stop at reused modules. Dependencies reachable only through them
            // must not run their initializers as a side effect of this patch.
            var active = new HashSet<ModuleDeclaration> { main };
            var pending = new Queue<ModuleDeclaration>();
            pending.Enqueue(main);
            while (pending.TryDequeue(out var module))
            {
                foreach (var import in module.Imports)
                {
                    if (Domain.Global.TryGetModuleByPath(import.Reference.FullPath, out var existing) &&
                        (existing.StableExport != null || (patchType & HotPatchType.IgnoreDepends) != 0))
                    {
                        import.LoadedModule = existing;
                        continue;
                    }
                    if (active.Add(import.Module)) pending.Enqueue(import.Module);
                }
            }
            modules.RemoveAll(module => !active.Contains(module));
        }

        private static void LinkModules(IReadOnlyList<ModuleDeclaration> modules)
        {
            var modulesByPath = new Dictionary<string, ModuleDeclaration>(modules.Count, ScriptPath.Comparer);
            for (var i = 0; i < modules.Count; i++)
            {
                modulesByPath.Add(modules[i].Source.FullPath, modules[i]);
            }

            for (var moduleIndex = 0; moduleIndex < modules.Count; moduleIndex++)
            {
                var module = modules[moduleIndex];
                for (var importIndex = 0; importIndex < module.Imports.Count; importIndex++)
                {
                    var import = module.Imports[importIndex];
                    if (!modulesByPath.TryGetValue(import.Reference.FullPath, out var dependency))
                    {
                        throw new AuroraCompilationException(
                            AuroraCompilationStage.Linking,
                            import.Reference.FullPath,
                            1,
                            1,
                            $"Imported module was not compiled: {import.Reference.FullPath}");
                    }

                    import.Module = dependency;
                }
            }
        }

        private void ValidateLinkedTypeReferences(
            IReadOnlyList<ModuleDeclaration> modules, GlobalDeclarationIndex globalDeclarations)
        {
            LinkedTypeReferenceValidator.Validate(
                modules,
                Options,
                globalDeclarations);
        }

        private void ValidateExplicitModuleNames(IReadOnlyList<ModuleDeclaration> modules)
        {
            var sourceByName = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < modules.Count; i++)
            {
                var module = modules[i];
                var name = module.ModuleName;
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (sourceByName.TryGetValue(name, out var firstPath) &&
                    !ScriptPath.Comparer.Equals(firstPath, module.Source.FullPath))
                {
                    throw ModuleNameConflict(name, firstPath, module.Source.FullPath);
                }
                sourceByName[name] = module.Source.FullPath;

                if (Domain.Global.TryGetModule(name, out var namedModule) &&
                    !ScriptPath.Comparer.Equals(namedModule.Source.FullPath, module.Source.FullPath))
                {
                    throw ModuleNameConflict(name, namedModule.Source.FullPath, module.Source.FullPath);
                }

                if (Domain.Global.TryGetModuleByPath(module.Source.FullPath, out var pathModule) &&
                    !string.Equals(pathModule.Name, name, StringComparison.Ordinal))
                {
                    throw new AuroraCompilationException(
                        AuroraCompilationStage.Linking,
                        module.Source.FullPath,
                        1,
                        1,
                        $"Module source '{module.Source.FullPath}' is already loaded with a different explicit name.");
                }
            }
        }

        private static AuroraCompilationException ModuleNameConflict(string name, string firstPath, string secondPath)
        {
            return new AuroraCompilationException(
                AuroraCompilationStage.Linking,
                secondPath,
                1,
                1,
                $"Module name '{name}' conflicts in files:\n  - {firstPath}\n  - {secondPath}");
        }

        public async Task<List<ModuleDeclaration>> BuildSyntaxTreeAsync(
            ScriptSource source,
            CancellationToken cancellationToken = default,
            GlobalDeclarationIndex projectGlobals = null)
        {
            projectGlobals ??= await BuildGlobalDeclarationIndexAsync(cancellationToken).ConfigureAwait(false);
            Queue<ScriptSource> padding = new Queue<ScriptSource>();
            HashSet<String> visited = new HashSet<string>(ScriptPath.Comparer);
            visited.Add(source.FullPath);
            padding.Enqueue(source);
            List<ModuleDeclaration> modules = new List<ModuleDeclaration>();
            var globalDeclarations = new GlobalDeclarationWorkspaceIndexBuilder();
            while (padding.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                source = padding.Dequeue();
                var sourceText = source.ReadSource();
                globalDeclarations.AddFile(source.FullPath, sourceText);
                if (GlobalDeclarationScanner.IsGlobalFile(sourceText))
                {
                    if (modules.Count == 0)
                    {
                        throw new AuroraCompilationException(
                            AuroraCompilationStage.Parsing,
                            source.FullPath,
                            1,
                            1,
                            "@global() declaration files cannot be compiled as modules.");
                    }

                    continue;
                }

                var lexer = new AuroraLexer(source.BaseDirectory, source, sourceText);
                var parser = new AuroraParser(lexer, Options) { IsExternalTDocType = projectGlobals.IsType };
                var syntaxTree = parser.Parse();
                if (syntaxTree.IsGlobalDeclarationFile)
                {
                    continue;
                }

                await ResolveImportsAsync(source, syntaxTree, cancellationToken).ConfigureAwait(false);
                foreach (var dep in syntaxTree.Imports)
                {
                    if (visited.Add(dep.Reference.FullPath))
                    {
                        var dependencySource = await Options.Compiler.SourceResolver
                            .GetSourceAsync(dep.Reference, cancellationToken)
                            .ConfigureAwait(false);
                        padding.Enqueue(dependencySource);
                    }
                }
                modules.Add(syntaxTree);
            }

            if (globalDeclarations.Diagnostics.Count != 0)
            {
                throw new AuroraCompilationException(globalDeclarations.Diagnostics);
            }

            return modules;
        }

        private async Task<GlobalDeclarationIndex> BuildGlobalDeclarationIndexAsync(CancellationToken cancellationToken)
        {
            var globalDeclarations = await GlobalDeclarationScanner
                .BuildIndexAsync(Options.Compiler.SourceResolver, Options.Compiler.ExtName, cancellationToken)
                .ConfigureAwait(false);

            if (globalDeclarations.Diagnostics.Count != 0)
            {
                throw new AuroraCompilationException(globalDeclarations.Diagnostics);
            }

            return globalDeclarations;
        }

        private async Task ResolveImportsAsync(
            ScriptSource source,
            ModuleDeclaration syntaxTree,
            CancellationToken cancellationToken)
        {
            if (syntaxTree.Imports.Count == 0)
            {
                return;
            }

            var importer = new ScriptSourceReference(source.BaseDirectory, source.FullPath, source.SourcePath);
            var context = new ScriptResolveContext(Options.Compiler.ExtName, Encoding.UTF8);
            for (var i = 0; i < syntaxTree.Imports.Count; i++)
            {
                var import = syntaxTree.Imports[i];
                var requestedPath = import.File?.Value;
                if (string.IsNullOrWhiteSpace(requestedPath))
                {
                    continue;
                }

                var resolved = await Options.Compiler.SourceResolver
                    .ResolveAsync(importer, requestedPath, context, cancellationToken)
                    .ConfigureAwait(false);
                if (resolved == null)
                {
                    var message = import.Include
                        ? $"include file not found: {requestedPath}"
                        : $"Import file not found: {requestedPath}";
                    throw new AuroraCompilationException(AuroraCompilationStage.Binding, import.File.Range, message);
                }

                import.Reference = resolved.Value;

                var resolvedSource = await Options.Compiler.SourceResolver
                    .GetSourceAsync(resolved.Value, cancellationToken)
                    .ConfigureAwait(false);
                if (GlobalDeclarationScanner.IsGlobalFile(resolvedSource.ReadSource()))
                {
                    var message = import.Include
                        ? "@global() declaration files cannot be included."
                        : "@global() declaration files cannot be imported.";
                    throw new AuroraCompilationException(AuroraCompilationStage.Binding, import.File.Range, message);
                }
            }
        }
    }
}
