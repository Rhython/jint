using System.Threading;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Continuations;
using Jint.Runtime.Descriptors;

namespace Jint;

public partial class Engine
{
    private ScopeEntryEnvelope? _scopeEntryEnvelope;
    private int _synchronousScopeEntryDepth;

    internal void TrackHostInvocationCache(IHostContinuationCache cache)
    {
        ActiveHostContinuationRun?.TrackCache(cache);
        _scopeEntryEnvelope?.TrackCache(cache);
    }

    // An explicit nested host entry overrides the caller's transport for its duration.
    internal JsScope? InvocationScopeInput => _scopeEntryEnvelope?.Scope ?? ExecutionContext.InvocationScope;

    internal void ValidateInvocationScope(JsScope scope)
    {
        if (scope is null)
        {
            Throw.ArgumentNullException(nameof(scope));
        }
        VerifyHostContinuationUsable();
        if (!ReferenceEquals(scope!.Owner, this))
        {
            Throw.InvalidOperationException("Invocation scopes must belong to this Engine.");
        }
        ClaimInvocationScopeOwner();
    }

    internal void ClaimInvocationScopeOwner()
    {
        VerifyHostContinuationUsable();
        var currentThread = System.Environment.CurrentManagedThreadId;
        var previousOwner = Interlocked.CompareExchange(ref _hostContinuationOwnerThread, currentThread, 0);
        if (previousOwner != 0 && previousOwner != currentThread)
        {
            Throw.InvalidOperationException("This Engine's invocation scopes belong to another owner thread.");
        }
    }

    internal void EnsureExplicitScopeEntry()
    {
        if (InvocationScopeInput is not null)
        {
            Throw.InvalidOperationException("An explicit scope is required for Engine entry during a scoped invocation.");
        }
    }

    /// <summary>Evaluates script code with an explicit global property overlay.</summary>
    public JsValue Evaluate(string code, JsScope scope, string? source = null)
    {
        ValidateInvocationScope(scope);
        VerifyScopedExecutionEntry();
        var script = _defaultParser.ParseScriptGuarded(Realm, code, source: source ?? "<anonymous>", strict: _isStrict);
        return Evaluate(new Prepared<Script>(script, _defaultParser.Options), scope);
    }

    /// <summary>Executes script code with an explicit global property overlay.</summary>
    public Engine Execute(string code, JsScope scope, string? source = null)
    {
        Evaluate(code, scope, source);
        return this;
    }

    /// <summary>Evaluates a prepared script with an explicit global property overlay.</summary>
    /// <remarks>
    /// Suspended host-continuation runs permit this synchronous entry on an idle owner turn.
    /// Reentry from an executing slice or callback is rejected while such runs are pending.
    /// </remarks>
    public JsValue Evaluate(in Prepared<Script> preparedScript, JsScope scope)
    {
        ValidateInvocationScope(scope);
        VerifyScopedExecutionEntry();
        using var envelope = EnterScopeEntryEnvelope(scope, synchronousEntry: true);
        return ExecuteForCompletion(in preparedScript, scope);
    }

    /// <summary>Executes a prepared script with an explicit global property overlay.</summary>
    public Engine Execute(in Prepared<Script> preparedScript, JsScope scope)
    {
        Evaluate(in preparedScript, scope);
        return this;
    }

    /// <summary>Reads a property from an explicit scope, using its global object as receiver.</summary>
    public JsValue GetValue(string name, JsScope scope)
    {
        ValidateInvocationScope(scope);
        VerifyScopedExecutionEntry();
        using var envelope = EnterScopeEntryEnvelope(scope, synchronousEntry: true);
        return ExecuteWithConstraints(Options.Strict, () =>
        {
            var value = scope.GlobalObject.Get(name);
            InvocationScopeProfile.ValidateValue(this, value);
            return value;
        });
    }

    /// <summary>Installs an own data property on an explicit scope.</summary>
    public Engine SetValue(string name, JsValue value, JsScope scope)
    {
        ValidateInvocationScope(scope);
        ValidateScopedValue(value);
        using var envelope = EnterScopeEntryEnvelope(scope);
        scope.GlobalObject.ThrowIfObjectSealed();
        var existing = scope.GlobalObject.GetOwnProperty(name);
        var descriptor = existing != PropertyDescriptor.Undefined && !existing.Configurable
            ? new PropertyDescriptor(value, PropertyFlag.None)
            : new PropertyDescriptor(value, writable: true, enumerable: true, configurable: true);
        scope.GlobalObject.DefinePropertyOrThrow(name, descriptor);
        return this;
    }

    /// <summary>Calls a function while supplying the explicit invocation scope.</summary>
    public JsValue Call(JsScope scope, JsValue callable, params JsCallArguments arguments)
        => Call(callable, scope, JsValue.Undefined, arguments);

    /// <summary>Calls a function with an explicit invocation scope and this value.</summary>
    /// <remarks>
    /// May be used for synchronous initialization between suspended host-continuation slices.
    /// This entry cannot suspend and does not resume or replace any pending run.
    /// </remarks>
    public JsValue Call(JsValue callable, JsScope scope, JsValue thisObject, JsCallArguments arguments)
    {
        ValidateInvocationScope(scope);
        VerifyScopedExecutionEntry();
        ValidateScopedValue(callable);
        ValidateScopedValue(thisObject);
        foreach (var argument in arguments) ValidateScopedValue(argument);
        using var envelope = EnterScopeEntryEnvelope(scope, synchronousEntry: true);
        return ExecuteWithConstraints(Options.Strict, () =>
        {
            InvocationScopeProfile.ValidateCallable(this, callable);
            if (callable is not ICallable function)
            {
                Throw.ArgumentException($"{callable.Type} is not callable");
                return JsValue.Undefined;
            }
            return Call(function, thisObject, arguments, null);
        });
    }

    internal void ValidateScopedValue(JsValue value)
    {
        if (value is ObjectInstance instance && !ReferenceEquals(instance.Engine, this))
        {
            Throw.InvalidOperationException("Scoped execution cannot use values from another Engine.");
        }
    }

    private void VerifyScopedExecutionEntry()
    {
        VerifyHostContinuationUsable();
        if (ActiveHostContinuationRun is not null)
        {
            Throw.InvalidOperationException("Public Engine execution reentry is not allowed during a host-continuation slice.");
        }
        if (HasHostContinuationRuns
            && (IsEvaluationInProgress || _synchronousScopeEntryDepth != 0 || HasPendingAsyncOperations
                || _hostContinuationModuleActive || !_eventLoop.IsEmpty))
        {
            Throw.InvalidOperationException("Scoped synchronous execution with suspended runs requires an idle owner turn and an empty microtask queue.");
        }
    }

    internal ScopeEntryEnvelope EnterScopeEntryEnvelope(JsScope? scope, bool synchronousEntry = false)
    {
        var envelope = new ScopeEntryEnvelope(this, scope, _scopeEntryEnvelope, synchronousEntry);
        _scopeEntryEnvelope = envelope;
        return envelope;
    }

    internal sealed class ScopeEntryEnvelope : IDisposable
    {
        private Engine? _engine;
        private ScopeEntryEnvelope? _previous;
        private HashSet<IHostContinuationCache>? _caches;
        private readonly bool _synchronousEntry;

        internal ScopeEntryEnvelope(Engine engine, JsScope? scope, ScopeEntryEnvelope? previous, bool synchronousEntry)
        {
            _engine = engine;
            Scope = scope;
            _previous = previous;
            _synchronousEntry = synchronousEntry;
            if (synchronousEntry) engine._synchronousScopeEntryDepth++;
        }

        internal JsScope? Scope { get; private set; }

        internal void TrackCache(IHostContinuationCache cache)
        {
            if (Scope is not null) (_caches ??= new()).Add(cache);
        }

        public void Dispose()
        {
            if (_engine is null)
            {
                return;
            }
            var engine = _engine;
            engine._scopeEntryEnvelope = _previous;
            try
            {
                if (_caches is not null)
                {
                    foreach (var cache in _caches) cache.ClearHostContinuationCache();
                }
                if (Scope is not null)
                {
                    _engine._referencePool.ClearScopedReferences();
                    _engine._argumentsInstancePool.ClearScopedArguments();
                }
            }
            finally
            {
                _caches?.Clear();
                _caches = null;
                _engine = null;
                _previous = null;
                Scope = null;
                if (_synchronousEntry)
                {
                    engine._synchronousScopeEntryDepth--;
                    // A sibling can fail while this synchronous entry runs. Release its
                    // saved frames only after our context, scope and caches are unwound.
                    engine.DrainDisabledHostRuns();
                    engine.DrainDeferredHostFailures();
                }
            }
        }
    }

    public partial class AdvancedOperations
    {
        /// <summary>
        /// The scope supplied for the current owner-thread host entry or continuation slice.
        /// Covers result conversion and cleanup as well as JavaScript execution, and returns
        /// null once the owner-thread entry has finished.
        /// </summary>
        public JsScope? CurrentInvocationScope
        {
            get
            {
                _engine.VerifyHostContinuationOwner();
                return _engine._scopeEntryEnvelope?.Scope;
            }
        }
    }
}
