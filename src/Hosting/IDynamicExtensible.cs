namespace AuroraScript.Hosting
{
    /// <summary>
    /// Opts ordinary <see cref="NativeTypeAttribute"/> instances into script-defined
    /// data properties. Storage is generated once per inheritance chain and allocated
    /// on the first addition. Does not export constructors or static members.
    /// </summary>
    public interface IDynamicExtensible { }
}
