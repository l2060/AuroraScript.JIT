using System;

namespace AuroraScript.Runtime
{
    /// <summary>Identifies an exported script method by its explicit module and member names.</summary>
    /// <remarks>
    /// A symbol can be stored in a static readonly field and shared across engines and domains.
    /// Execution reads the current export, including changes made by hot patches. The symbol
    /// retains only names and position hints. Different layouts can cause more lookups.
    /// </remarks>
    public sealed class ScriptMethodSymbol
    {
        /// <summary>The explicit name declared by <c>@module</c>.</summary>
        public readonly string ModuleName;

        /// <summary>The exported member name.</summary>
        public readonly string MethodName;

        // Each hint is independent. Always validate a local copy against the current layout.
        internal int ModulePosition = -1;
        internal int MethodPosition = -1;

        /// <summary>Creates a reusable symbol. The target is resolved when the domain executes it.</summary>
        public ScriptMethodSymbol(string moduleName, string methodName)
        {
            ArgumentException.ThrowIfNullOrEmpty(moduleName);
            ArgumentException.ThrowIfNullOrEmpty(methodName);
            ModuleName = moduleName;
            MethodName = methodName;
        }
    }
}
