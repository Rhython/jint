using Jint.Runtime.Descriptors;

namespace Jint.Native.Object;

/// <summary>
/// A property overlay. Reads follow its fixed prototype, but a missing own property always
/// becomes an own data property on assignment, regardless of the inherited descriptor.
/// </summary>
internal sealed class ScopeObject : ObjectInstance
{
    internal override bool SupportsObjectSeal => true;

    private static readonly PropertyDescriptor MissingOwnDescriptor =
        new(Undefined, PropertyFlag.ConfigurableEnumerableWritable);

    internal ScopeObject(Engine engine, ObjectInstance parent) : base(engine)
    {
        // No PlainObject or shape flags: direct slot/descriptor write lanes must not bypass Set.
        _prototype = parent;
        // https://tc39.es/ecma262/multipage/global-object.html#sec-globalthis
        DefineOwnProperty("globalThis", new PropertyDescriptor(this, writable: true, enumerable: false, configurable: true));
    }

    public override bool Set(JsValue property, JsValue value, JsValue receiver)
    {
        // Reflect.set may enter through another scope as the holder. The receiving scope
        // owns this assignment and must apply its own descriptor rules before the holder's.
        if (receiver is ScopeObject scope && !ReferenceEquals(this, receiver))
        {
            return scope.Set(property, value, receiver);
        }

        // Keep the ordinary own-descriptor rules, but replace the inherited-descriptor
        // lookup with a fresh writable data descriptor for this overlay.
        // https://tc39.es/ecma262/multipage/ordinary-and-exotic-objects-behaviours.html#sec-ordinarysetwithowndescriptor
        var descriptor = GetOwnProperty(property);
        return OrdinarySetWithOwnDescriptor(property, value, receiver,
            descriptor == PropertyDescriptor.Undefined ? MissingOwnDescriptor : descriptor);
    }

    internal override bool SetPrototypeOf(JsValue value)
    {
        // Accept a pure no-op, as ordinary [[SetPrototypeOf]] does, but never replace the parent.
        if (ReferenceEquals(value, _prototype))
        {
            return true;
        }

        ThrowIfObjectSealed();
        return false;
    }
}
