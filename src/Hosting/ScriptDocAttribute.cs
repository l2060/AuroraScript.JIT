using System;

namespace AuroraScript.Hosting
{
    /// <summary>Documents a script-visible type, member, parameter or return value in native.global.as.</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Constructor | AttributeTargets.Method |
        AttributeTargets.Field | AttributeTargets.Parameter | AttributeTargets.ReturnValue, Inherited = false)]
    public sealed class ScriptDocAttribute : Attribute
    {
        /// <summary>Use plain text. Each line is emitted as a documentation comment.</summary>
        public ScriptDocAttribute(string text) => Text = text ?? throw new ArgumentNullException(nameof(text));

        /// <summary>Text displayed to script authors.</summary>
        public string Text { get; }
    }
}
