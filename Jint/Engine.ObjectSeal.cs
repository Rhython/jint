using Jint.Native.Object;
using Jint.Runtime;

namespace Jint;

public partial class Engine
{
    public partial class AdvancedOperations
    {
        /// <summary>
        /// Irreversibly protects an ordinary object's own properties from writes, including setters.
        /// The protection is shallow, preserves writable attributes, and throws for strict and sloppy writes.
        /// Arrays and ordinary script functions are supported; unknown exotic objects and custom lazy
        /// properties must be adapted or explicitly materialized before sealing.
        /// </summary>
        public ObjectInstance SealObject(ObjectInstance target)
        {
            VerifyObjectSealAccess();
            if (target is null)
            {
                Throw.ArgumentNullException(nameof(target));
            }
            if (!ReferenceEquals(target.Engine, _engine))
            {
                Throw.InvalidOperationException("The object belongs to a different engine.");
            }
            target.SealObject();
            return target;
        }

        /// <summary>Returns whether the object has the fork's irreversible, shallow write protection.</summary>
        public bool IsObjectSealed(ObjectInstance target)
        {
            VerifyObjectSealAccess();
            if (target is null)
            {
                Throw.ArgumentNullException(nameof(target));
            }
            if (!ReferenceEquals(target.Engine, _engine))
            {
                Throw.InvalidOperationException("The object belongs to a different engine.");
            }
            return target.IsForkSealed;
        }

        private void VerifyObjectSealAccess()
        {
            // Publishing a freshly initialized scoped catalog is owner-thread work;
            // suspended siblings do not prevent shallow protection of that catalog.
            _engine.VerifyHostContinuationUsable();
            if (_engine.ActiveHostContinuationRun is not null)
            {
                _engine.VerifyHostContinuationThreadAccess();
            }
        }
    }
}
