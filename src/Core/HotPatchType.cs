namespace AuroraScript.Core
{
    /// <summary>
    /// Defines the type of hot patch to be applied to a script module at runtime.
    /// </summary>
    public enum HotPatchType
    {
        /// <summary>
        /// Rebuilds mutable module state and functions while preserving stable bindings.
        /// </summary>
        Replace = 1,

        /// <summary>
        /// Adds members and updates compatible declarations, preserving omitted members.
        /// </summary>
        Incremental = 2,

        /// <summary>
        /// Specifies that dependencies should be ignored if the imported modules are already loaded in the environment.
        /// </summary>
        IgnoreDepends = 4,
    }
}
