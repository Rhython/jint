using Jint.Native.Object;
using Jint.Runtime.Environments;

namespace Jint.Native;

/// <summary>
/// A global property overlay with its own declarations and a fixed parent for property lookup.
/// </summary>
/// <remarks>
/// A scope initially owns a writable, configurable, non-enumerable <c>globalThis</c> property
/// referring to <see cref="GlobalObject"/>. Inherited properties are read through the parent,
/// while assignments create or update properties on this scope. Nested objects and captured
/// lexical bindings retain their identity and are not copied. The current implementation
/// requires the scope and its parent to belong to the same engine.
/// </remarks>
public sealed class JsScope
{
    internal JsScope(Engine owner, ObjectInstance parent)
    {
        Owner = owner;
        Parent = parent;
        GlobalObject = new ScopeObject(owner, parent);
        DeclarationEnvironment = new GlobalScopeEnvironment(owner, this);
    }

    internal Engine Owner { get; }
    internal GlobalScopeEnvironment DeclarationEnvironment { get; }

    /// <summary>
    /// The scope's global object, which stores its own property bindings.
    /// </summary>
    public ObjectInstance GlobalObject { get; }

    /// <summary>
    /// The fixed parent used for inherited property lookup.
    /// </summary>
    public ObjectInstance? Parent { get; }

    /// <summary>
    /// Opaque host state associated with this scope. Script cannot access it through the scope.
    /// </summary>
    public object? HostState { get; set; }
}
