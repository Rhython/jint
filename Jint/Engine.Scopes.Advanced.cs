using System.Collections.Generic;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;

namespace Jint;

public partial class Engine
{
    public partial class AdvancedOperations
    {
        /// <summary>
        /// Creates a global property overlay with a fixed parent. Omitting the parent uses
        /// this engine's global object, including its standard library and initialized helpers.
        /// </summary>
        /// <remarks>
        /// An explicit parent exposes only its own properties and actual prototype chain.
        /// It does not implicitly fall back to the engine's global object. The parent and all
        /// objects in its prototype chain must currently belong to this engine.
        /// </remarks>
        public JsScope CreateScope(ObjectInstance? parent = null)
        {
            // This is value construction, permitted on idle owner turns with pending runs.
            _engine.ClaimInvocationScopeOwner();
            parent ??= _engine.Realm.GlobalObject;
            var visited = new HashSet<ObjectInstance>();
            for (var current = parent; current is not null; current = current.GetPrototypeOf())
            {
                Runtime.InvocationScopeProfile.ValidateScopeParent(current);
                if (!ReferenceEquals(current.Engine, _engine))
                {
                    Throw.ArgumentException("The scope parent and its prototype chain must belong to this engine.", nameof(parent));
                }

                if (!visited.Add(current))
                {
                    Throw.ArgumentException("The scope parent has a cyclic prototype chain.", nameof(parent));
                }
            }

            return new JsScope(_engine, parent);
        }
    }
}
