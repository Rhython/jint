using System.Runtime.CompilerServices;
using Jint.Native.Function;
using Jint.Runtime;
using Jint.Runtime.Descriptors;
using Jint.Runtime.Descriptors.Specialized;

namespace Jint.Native.Object;

public partial class ObjectInstance
{
    // Separate from extensibility and descriptor attributes: writable inherited data must still
    // permit a different, unsealed receiver to create its own property.
    internal bool IsForkSealed { get; private set; }

    internal virtual bool SupportsObjectSeal => GetType() == typeof(ObjectInstance)
        || GetType() == typeof(JsObject)
        || GetType() == typeof(JsArray)
        || GetType() == typeof(ScriptFunction);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ThrowIfObjectSealed()
    {
        if (IsForkSealed)
        {
            Throw.TypeError(_engine.Realm, "Cannot modify a host-sealed object");
        }
    }

    internal void SealObject()
    {
        if (IsForkSealed)
        {
            return;
        }

        // Check eligibility before initialization or integrity changes. In particular, layout lazy
        // factories and CustomJsValue descriptors are never executed by this operation.
        if (!SupportsObjectSeal || (_type & InternalTypes.HasLazySlots) != InternalTypes.Empty)
        {
            Throw.NotSupportedException("Object sealing supports ordinary objects, arrays and ordinary script functions with materialized properties.");
        }

        EnsureInitialized();
        foreach (var pair in GetOwnProperties())
        {
            if ((pair.Value._flags & PropertyFlag.CustomJsValue) != PropertyFlag.None
                && pair.Value is not SlotPropertyDescriptor)
            {
                Throw.NotSupportedException("Object sealing requires custom lazy properties to be explicitly materialized first.");
            }
        }

        // GetOwnProperties materializes only the approved script-function pending descriptors
        // (name, length, prototype, arguments and caller), without invoking property getters.
        SetIntegrityLevel(IntegrityLevel.Sealed);
        foreach (var pair in GetOwnProperties())
        {
            // String primitives must retain their value even when the mutable concatenation
            // carrier is also reachable through an unsealed binding or property.
            if (pair.Value.IsDataDescriptor() && pair.Value._value is JsString.ConcatenatedString rope)
            {
                rope.MakeImmutable();
            }
        }
        IsForkSealed = true;
    }

    private static bool IsNoOpDescriptor(PropertyDescriptor current, PropertyDescriptor desc)
    {
        if (current == PropertyDescriptor.Undefined)
        {
            return false;
        }

        return (!desc.ConfigurableSet || desc.Configurable == current.Configurable)
            && (!desc.EnumerableSet || desc.Enumerable == current.Enumerable)
            && (!desc.WritableSet || (current.IsDataDescriptor() && desc.Writable == current.Writable))
            && (desc.Value is null || (current.IsDataDescriptor() && SameValue(desc.Value, current.Value!)))
            && (desc.Get is null || (current.IsAccessorDescriptor() && SameValue(desc.Get, current.Get ?? Undefined)))
            && (desc.Set is null || (current.IsAccessorDescriptor() && SameValue(desc.Set, current.Set ?? Undefined)))
            && (desc.IsGenericDescriptor() || desc.IsDataDescriptor() == current.IsDataDescriptor());
    }
}
