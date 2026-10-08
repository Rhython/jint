namespace Jint.Runtime.Environments;

/// <summary>The global-property resolution rule fixed when script code is created.</summary>
internal enum GlobalBindingMode : byte
{
    Lexical,
    InvocationScope
}
