using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using Jint.Native;
using Jint.Native.Function;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Continuations;
using Jint.Runtime.Environments;
using Jint.Runtime.Interpreter;
using Jint.Runtime.Modules;
using ExecutionContext = Jint.Runtime.Environments.ExecutionContext;

namespace Jint;

public sealed partial class Engine
{
    private HostContinuationRun? _activeHostContinuationRun;
    private ConcurrentDictionary<HostContinuationRun, byte>? _hostContinuationRuns;
    private int _hostContinuationRunCount;
    private bool HasHostContinuationRuns => _hostContinuationRunCount != 0;
    private object? _hostContinuationGeneration;
    private Queue<HostContinuationRun>? _deferredHostFailures;
    private bool _drainingHostFailures;
    private bool _drainingDisabledHostRuns;
    private HostContinuationDiagnostic? _lastHostContinuationDiagnostic;
    private System.Runtime.CompilerServices.ConditionalWeakTable<Task, HostContinuationIdentity>? _hostContinuationTaskIdentities;
    private System.Runtime.CompilerServices.ConditionalWeakTable<Exception, HostContinuationDiagnostic>? _hostFailureOrigins;
    private int _hostContinuationOwnerThread;
    private bool _hostContinuationModuleActive;
    private int _hostContinuationFunctionRunCount;
    private Exception? _hostContinuationFailure;
    private bool _hostContinuationDisposed;

    /// <summary>The permanent identity of this Engine generation.</summary>
    public Guid HostContinuationGeneration
    {
        get
        {
            var generation = Volatile.Read(ref _hostContinuationGeneration);
            if (generation is null)
            {
                var candidate = (object) Guid.NewGuid();
                generation = Interlocked.CompareExchange(ref _hostContinuationGeneration, candidate, null) ?? candidate;
            }
            return (Guid) generation;
        }
    }

    /// <summary>The first fatal scheduling or integrity fault, or null while usable.</summary>
    public Exception? HostContinuationFailure => Volatile.Read(ref _hostContinuationFailure);

    /// <summary>The current run identity, available only during an owner execution slice.</summary>
    public HostContinuationIdentity? CurrentHostContinuationIdentity =>
        System.Environment.CurrentManagedThreadId == _hostContinuationOwnerThread
            ? _activeHostContinuationRun?.Identity
            : null;

    /// <summary>The most recently reported failure, including failures caught by JavaScript.</summary>
    public HostContinuationDiagnostic? LastHostContinuationDiagnostic => Volatile.Read(ref _lastHostContinuationDiagnostic);

    /// <summary>
    /// Returns the identity and per-run diagnostics for a task returned by this Engine's
    /// continuation entry points, or null for an unrelated task. Safe to read off the owner thread.
    /// </summary>
    public HostContinuationIdentity? GetHostContinuationIdentity(Task task)
    {
        if (task is null) Throw.ArgumentNullException(nameof(task));
        return Volatile.Read(ref _hostContinuationTaskIdentities)?.TryGetValue(task, out var identity) == true ? identity : null;
    }

    internal HostContinuationDiagnostic ReportHostContinuationFailure(HostContinuationRun? run,
        HostContinuationFailurePhase phase, Exception exception, bool fatal = false)
    {
        var diagnostic = new HostContinuationDiagnostic(run?.Identity, phase, exception, fatal);
        run?.Identity.Report(diagnostic);
        Volatile.Write(ref _lastHostContinuationDiagnostic, diagnostic);
        if (!fatal)
        {
            (_hostFailureOrigins ??= new()).GetValue(exception, _ => diagnostic);
        }
        return diagnostic;
    }

    internal void CheckHostContinuationConstraint(Constraint constraint)
    {
        try { constraint.Check(); }
        catch (Exception exception)
        {
            _activeHostContinuationRun?.ReportFailure(HostContinuationFailurePhase.Execution, exception);
            throw;
        }
    }

    internal void DeferHostContinuationFailure(HostContinuationRun run)
        => (_deferredHostFailures ??= new()).Enqueue(run);

    internal void DisableHostContinuations(Exception exception,
        HostContinuationRun? origin = null,
        HostContinuationFailurePhase phase = HostContinuationFailurePhase.Cleanup)
    {
        var diagnostic = ReportHostContinuationFailure(origin ?? _activeHostContinuationRun, phase, exception, fatal: true);
        Interlocked.CompareExchange(ref _hostContinuationFailure, exception, null);
        foreach (var run in HostContinuationRuns)
        {
            run.Identity.Report(diagnostic);
            run.FailWithoutCleanup(exception);
        }
        // A background scheduling fault can publish CLR task failures, but only the owner
        // may release saved JS frames, caches and scope envelopes. An active slice finishes
        // its own physical stack first and drains its disabled siblings at the boundary.
        if (System.Environment.CurrentManagedThreadId == _hostContinuationOwnerThread
            && _activeHostContinuationRun is null)
        {
            DrainDisabledHostRuns();
        }
    }

    private void DrainDisabledHostRuns()
    {
        if (_drainingDisabledHostRuns || _activeHostContinuationRun is not null || _synchronousScopeEntryDepth != 0
            || HostContinuationFailure is not { } failure)
        {
            return;
        }
        VerifyHostContinuationOwner();
        _drainingDisabledHostRuns = true;
        try
        {
            foreach (var run in HostContinuationRuns.ToArray())
            {
                FailHostContinuationRun(run, failure);
            }
        }
        finally
        {
            // A fatal baseline fault can leave extra physical frames after logical runs
            // were aborted. They are diagnostic debris, not resumable JavaScript: discard
            // them on the owner without evaluating finally blocks or user callbacks.
            while (_executionContexts.Count > 1) _executionContexts.Pop();
            ResetCallStack();
            _hostEntryDepth = 0;
            _drainingDisabledHostRuns = false;
        }
    }

    private void VerifyHostContinuationOwner()
    {
        if (_hostContinuationOwnerThread != 0
            && _hostContinuationOwnerThread != System.Environment.CurrentManagedThreadId)
        {
            Throw.InvalidOperationException("This Engine belongs to another host-continuation owner thread.");
        }
    }

    private void RegisterHostContinuationRun(HostContinuationRun run)
    {
        _hostContinuationOwnerThread = System.Environment.CurrentManagedThreadId;
        (_hostContinuationRuns ??= new()).TryAdd(run, 0);
        _hostContinuationRunCount++;
        _hostContinuationModuleActive |= run.Module is not null;
        if (run.IsFunctionInvocation) _hostContinuationFunctionRunCount++;
    }

    private void VerifyHostContinuationUsable()
    {
        VerifyHostContinuationOwner();
        DrainDisabledHostRuns();
        if (_hostContinuationDisposed || HostContinuationFailure is not null)
        {
            Throw.InvalidOperationException("This Engine's host-continuation runtime is disabled or disposed.");
        }
    }

    /// <summary>
    /// The active experimental implicit host-continuation run, if any.
    /// </summary>
    internal HostContinuationRun? ActiveHostContinuationRun => _activeHostContinuationRun;
    internal ICollection<HostContinuationRun> HostContinuationRuns => _hostContinuationRuns?.Keys ?? Array.Empty<HostContinuationRun>();

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal void VerifyHostContinuationThreadAccess()
    {
        VerifyHostContinuationUsable();
        if (_activeHostContinuationRun is not { } run)
        {
            if (HasHostContinuationRuns && _synchronousScopeEntryDepth == 0)
            {
                Throw.InvalidOperationException("This Engine has suspended host-continuation runs. Use an explicit scoped synchronous entry or a continuation entry point on an idle owner turn.");
            }
            return;
        }

        run.VerifyOwnerThread();
        if (!run.EngineAccessAllowed)
        {
            Throw.InvalidOperationException(
                "This Engine is suspended and owned by an implicit host-continuation run. " +
                "It may only be accessed by the scheduled owner-thread execution slice.");
        }
    }

    /// <summary>
    /// Evaluates JavaScript that may call <see cref="HostContinuationFunction"/> instances without
    /// adding <c>async</c>/<c>await</c> to the JavaScript source.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Execution starts synchronously on the caller, then returns to the host whenever a
    /// <see cref="HostContinuationFunction"/> begins an incomplete operation. The supplied scheduler
    /// must later resume the engine on the exact same owner thread.
    /// </para>
    /// <para>
    /// Multiple runs may be suspended on one Engine. Their slices execute serially on one owner
    /// thread. Top-level declarations still share the realm's global environment.
    /// </para>
    /// </remarks>
    public Task<JsValue> EvaluateWithHostContinuationsAsync(
        string code,
        IHostContinuationScheduler scheduler,
        string? source = null,
        CancellationToken cancellationToken = default)
    {
        if (code is null)
        {
            Throw.ArgumentNullException(nameof(code));
        }
        ValidateHostContinuationStart(scheduler);

        var script = _defaultParser.ParseScriptGuarded(
            Realm,
            code,
            source: source ?? "<anonymous>",
            strict: _isStrict);
        return EvaluateWithHostContinuationsCore(
            new Prepared<Script>(script, _defaultParser.Options),
            scheduler,
            static (_, value) => value,
            cancellationToken);
    }

    /// <summary>
    /// Evaluates a prepared script using the experimental implicit host-continuation runtime.
    /// </summary>
    /// <remarks>
    /// The returned <see cref="JsValue"/> remains owned by the Engine thread. NativeAOT and
    /// thread-affine applications should prefer the generic overload and convert the result to a
    /// CLR DTO before the task is completed.
    /// </remarks>
    public Task<JsValue> EvaluateWithHostContinuationsAsync(
        in Prepared<Script> preparedScript,
        IHostContinuationScheduler scheduler,
        CancellationToken cancellationToken = default)
    {
        return EvaluateWithHostContinuationsCore(
            in preparedScript,
            scheduler,
            static (_, value) => value,
            cancellationToken);
    }

    /// <summary>
    /// Evaluates JavaScript and converts the final value to CLR data on the Engine owner thread
    /// before completing the returned task.
    /// </summary>
    public Task<TResult> EvaluateWithHostContinuationsAsync<TResult>(
        string code,
        IHostContinuationScheduler scheduler,
        Func<Engine, JsValue, TResult> completionConverter,
        string? source = null,
        CancellationToken cancellationToken = default)
    {
        if (code is null)
        {
            Throw.ArgumentNullException(nameof(code));
        }
        if (completionConverter is null)
        {
            Throw.ArgumentNullException(nameof(completionConverter));
        }
        ValidateHostContinuationStart(scheduler);

        var script = _defaultParser.ParseScriptGuarded(
            Realm,
            code,
            source: source ?? "<anonymous>",
            strict: _isStrict);
        return EvaluateWithHostContinuationsCore(
            new Prepared<Script>(script, _defaultParser.Options),
            scheduler,
            completionConverter,
            cancellationToken);
    }

    /// <summary>
    /// Evaluates a prepared script and converts the final value to CLR data on the Engine owner
    /// thread before completing the returned task.
    /// </summary>
    public Task<TResult> EvaluateWithHostContinuationsAsync<TResult>(
        in Prepared<Script> preparedScript,
        IHostContinuationScheduler scheduler,
        Func<Engine, JsValue, TResult> completionConverter,
        CancellationToken cancellationToken = default)
    {
        if (completionConverter is null)
        {
            Throw.ArgumentNullException(nameof(completionConverter));
        }
        return EvaluateWithHostContinuationsCore(
            in preparedScript,
            scheduler,
            completionConverter,
            cancellationToken);
    }

    /// <summary>
    /// Imports and evaluates an ECMAScript module and its native dependency graph using the
    /// implicit host-continuation runtime.
    /// </summary>
    /// <remarks>
    /// The module must be registered through <see cref="Modules"/> or resolvable by the configured
    /// module loader. Top-level await is not supported by this execution mode.
    /// </remarks>
    public Task<JsValue> ImportModuleWithHostContinuationsAsync(
        string specifier,
        IHostContinuationScheduler scheduler,
        CancellationToken cancellationToken = default)
    {
        return ImportModuleWithHostContinuationsAsync(
            specifier,
            scheduler,
            static (_, value) => value,
            cancellationToken);
    }

    /// <summary>
    /// Imports and evaluates an ECMAScript module and converts its namespace to CLR data on the
    /// Engine owner thread before completing the returned task.
    /// </summary>
    public Task<TResult> ImportModuleWithHostContinuationsAsync<TResult>(
        string specifier,
        IHostContinuationScheduler scheduler,
        Func<Engine, JsValue, TResult> completionConverter,
        CancellationToken cancellationToken = default)
    {
        if (specifier is null)
        {
            Throw.ArgumentNullException(nameof(specifier));
        }
        if (completionConverter is null)
        {
            Throw.ArgumentNullException(nameof(completionConverter));
        }
        ValidateHostContinuationStart(scheduler);

        if (HasHostContinuationRuns)
        {
            Throw.InvalidOperationException("Module initialization cannot overlap an active implicit host-continuation run.");
        }
        var module = Modules.PrepareHostContinuationImport(specifier);
        object? ConvertCompletion(Engine engine, JsValue value) => completionConverter(engine, value);
        var run = new HostContinuationRun(this, scheduler, module, ConvertCompletion, cancellationToken);

        RegisterHostContinuationRun(run);
        RunHostContinuationSlice(run, initial: true);
        return CastHostContinuationCompletion<TResult>(run);
    }

    private Task<TResult> EvaluateWithHostContinuationsCore<TResult>(
        in Prepared<Script> preparedScript,
        IHostContinuationScheduler scheduler,
        Func<Engine, JsValue, TResult> completionConverter,
        CancellationToken cancellationToken)
    {
        ValidateHostContinuationStart(scheduler);
        if (!preparedScript.IsValid)
        {
            Throw.InvalidPreparedScriptArgumentException(nameof(preparedScript));
        }

        var script = preparedScript.Program;
        object? ConvertCompletion(Engine engine, JsValue value) => completionConverter(engine, value);
        var run = new HostContinuationRun(
            this,
            scheduler,
            _isStrict || script.Strict,
            new ScriptRecord(Realm, script, script.Location.SourceFile),
            preparedScript.ParserOptions,
            ConvertCompletion,
            cancellationToken);

        RegisterHostContinuationRun(run);
        RunHostContinuationSlice(run, initial: true);
        return CastHostContinuationCompletion<TResult>(run);
    }

    private Task<TResult> CastHostContinuationCompletion<TResult>(HostContinuationRun run)
    {
        // An async method may return a process-cached Task for synchronous primitive results.
        // Give each run its own task so task-to-identity lookup is unambiguous even for `return 1`.
        var source = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        (_hostContinuationTaskIdentities ??= new()).Add(source.Task, run.Identity);
        if (run.Completion.IsCompleted) PublishConvertedCompletion(run.Completion, source);
        else
            _ = run.Completion.ContinueWith(static (completion, state) =>
                    PublishConvertedCompletion(completion, (TaskCompletionSource<TResult>) state!),
                source, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return source.Task;
    }

    private static void PublishConvertedCompletion<TResult>(Task<object?> completion, TaskCompletionSource<TResult> source)
    {
        if (completion.IsCanceled) source.TrySetCanceled();
        else if (completion.IsFaulted) source.TrySetException(completion.Exception!.InnerExceptions);
        else source.TrySetResult((TResult) completion.GetAwaiter().GetResult()!);
    }

    private void ValidateHostContinuationStart(IHostContinuationScheduler scheduler, bool functionInvocation = false)
    {
        if (!functionInvocation) EnsureExplicitScopeEntry();
        VerifyHostContinuationUsable();
        if (_hostContinuationModuleActive)
        {
            Throw.InvalidOperationException("Module initialization cannot overlap an active implicit host-continuation run.");
        }
        if (scheduler is null)
        {
            Throw.ArgumentNullException(nameof(scheduler));
        }
        if (!scheduler.CheckAccess())
        {
            Throw.InvalidOperationException(
                "EvaluateWithHostContinuationsAsync must be started on the scheduler owner thread.");
        }
        if (_activeHostContinuationRun is not null)
        {
            Throw.InvalidOperationException(
                "This Engine already has an active implicit host-continuation run.");
        }
        if (IsEvaluationInProgress || HasPendingAsyncOperations)
        {
            Throw.InvalidOperationException(
                "Implicit host-continuation execution cannot re-enter an active Engine evaluation.");
        }
        if (HasHostContinuationRuns && (_hostContinuationFunctionRunCount != 0) != functionInvocation)
        {
            Throw.InvalidOperationException("Function runs and top-level Evaluate runs cannot overlap on one Engine.");
        }
    }

    internal void ResumeHostContinuationRun(HostContinuationRun run)
    {
        VerifyHostContinuationUsable();
        if (_synchronousScopeEntryDepth != 0)
        {
            Throw.InvalidOperationException("A host-continuation run cannot resume inside a synchronous scoped entry.");
        }
        if (_hostContinuationRuns?.ContainsKey(run) != true)
        {
            Throw.InvalidOperationException(
                "The requested host continuation no longer owns this Engine.");
        }
        RunHostContinuationSlice(run, initial: false);
    }

    internal void FailHostContinuationRun(HostContinuationRun run, Exception exception,
        HostContinuationFailurePhase phase = HostContinuationFailurePhase.Scheduler)
    {
        VerifyHostContinuationOwner();
        if (_hostContinuationRuns?.ContainsKey(run) != true)
        {
            return;
        }
        if (_activeHostContinuationRun is not null || _synchronousScopeEntryDepth != 0)
        {
            run.DeferOwnerFailure(exception, phase);
            return;
        }

        _activeHostContinuationRun = run;
        var scopeEnvelope = EnterScopeEntryEnvelope(run.RootScope);
        if (!run.IsCompleted) ReportHostContinuationFailure(run, phase, exception);
        try
        {
            run.BeginOwnerCleanup();
            try
            {
                run.Fail(exception);
            }
            finally
            {
                run.EndOwnerCleanup();
            }
            FinishHostContinuationRun(run);
        }
        catch (Exception cleanupFailure)
        {
            DisableHostContinuations(cleanupFailure);
            RemoveHostContinuationRun(run);
            if (run.Module is not null) _hostContinuationModuleActive = false;
        }
        finally
        {
            try { scopeEnvelope.Dispose(); }
            catch (Exception cleanupFailure) { DisableHostContinuations(cleanupFailure, run); }
            finally { _activeHostContinuationRun = null; }
            DrainDisabledHostRuns();
            DrainDeferredHostFailures();
        }
    }

    private void DrainDeferredHostFailures()
    {
        if (_drainingHostFailures || _activeHostContinuationRun is not null || _synchronousScopeEntryDepth != 0) return;
        _drainingHostFailures = true;
        try
        {
            while (_deferredHostFailures?.Count > 0)
            {
                var pending = _deferredHostFailures.Dequeue();
                if (pending.TryTakeDeferredOwnerFailure(out var failure, out var phase))
                {
                    FailHostContinuationRun(pending, failure!, phase);
                }
            }
        }
        finally
        {
            _drainingHostFailures = false;
        }
    }

    private void RunHostContinuationSlice(HostContinuationRun run, bool initial)
    {
        if (HostContinuationFailure is { } disabledReason)
        {
            FailHostContinuationRun(run, disabledReason);
            return;
        }
        if (_activeHostContinuationRun is not null)
        {
            DisableHostContinuations(new InvalidOperationException("Host-continuation slice reentry."));
            return;
        }
        run.FailurePhase = null;
        try
        {
            if (!run.TryBeginSlice()) return;
        }
        catch (Exception exception)
        {
            if (run.FailurePhase == HostContinuationFailurePhase.Scheduler)
                FailHostContinuationRun(run, exception, HostContinuationFailurePhase.Scheduler);
            else
                DisableHostContinuations(exception, run);
            return;
        }
        _activeHostContinuationRun = run;
        var scopeEnvelope = EnterScopeEntryEnvelope(run.RootScope);
        var baseline = _executionContexts.Count;
        var callStackBaseline = CallStack.Count;
        var contextActive = false;
        var ownsHostEntry = !IsEvaluationInProgress && !HasPendingAsyncOperations;
        try
        {
            if (!ownsHostEntry)
            {
                Throw.InvalidOperationException(
                    "Implicit host-continuation execution cannot re-enter an active Engine evaluation.");
            }

            _hostEntryDepth++;
            run.CancellationToken.ThrowIfCancellationRequested();
            ResetConstraints();

            // 严格模式由保存和恢复的执行上下文携带。
            {
                if (run.Function is { } function)
                {
                    JsValue value;
                    var depth = CallStack.Push(function, null, ExecutionContext);
                    try
                    {
                        if (depth > _maxRecursionDepth) Throw.RecursionDepthOverflowException(CallStack);
                        value = initial
                            ? function.CallWithHostContinuation(run.ThisObject!, run.Arguments!, run.Root)
                            : function.ResumeHostContinuation(run.FunctionFrame!);
                    }
                    finally
                    {
                        CallStack.TryPop(out _);
                    }
                    if (initial && run.Root.TryTakePendingChild(out var child))
                    {
                        run.FunctionFrame = child;
                        run.Root.TrackSuspendedChild(child!);
                    }
                    if (run.FunctionFrame?.IsSuspended == true) return;
                    run.Root.Complete(value);
                    run.Complete(value);
                    return;
                }
                if (run.Module is { } module)
                {
                    if (!initial)
                    {
                        run.Root.PrepareResume();
                    }

                    Modules.EvaluateHostContinuationImport(module);
                    if (run.Root.IsSuspended)
                    {
                        RunAvailableContinuations();
                        return;
                    }

                    // SourceTextModule 负责每个模块上下文的保存、恢复和退出。
                    var moduleNamespace = Jint.Runtime.Modules.Module.GetModuleNamespace(module);
                    RunAvailableContinuations();
                    run.Root.Complete(moduleNamespace);
                    run.Complete(moduleNamespace);
                    return;
                }

                if (initial)
                {
                    var scriptRecord = run.ScriptRecord!;
                    Debugger.OnBeforeEvaluate(scriptRecord.EcmaScriptCode);

                    var globalEnv = Realm.GlobalEnv;
                    var scriptContext = new ExecutionContext(
                        scriptRecord,
                        lexicalEnvironment: globalEnv,
                        variableEnvironment: globalEnv,
                        privateEnvironment: null,
                        Realm,
                        invocationScope: null,
                        bindingMode: GlobalBindingMode.Lexical,
                        parserOptions: run.ParserOptions,
                        strict: run.Strict,
                        hostContinuationFrame: run.Root);

                    EnterExecutionContext(in scriptContext);
                    contextActive = true;

                    var script = scriptRecord.EcmaScriptCode;
                    var reEvaluation = GlobalDeclarationInstantiation(script, globalEnv);
                    run.Body = GetOrBuildScriptStatementList(script, reEvaluation);
                }
                else
                {
                    run.Root.PrepareResume();
                    EnterExecutionContext(run.Root.TakeSavedContext());
                    contextActive = true;
                }

                var result = run.Body!.Execute(_evaluationContext);
                if (run.Root.IsSuspended)
                {
                    run.Root.CaptureContext(ExecutionContext);
                    LeaveExecutionContext();
                    contextActive = false;

                    // Returning control to the host ends the current JavaScript job. Drain Jint's
                    // microtask queue on the owner thread before the external scheduler resumes the
                    // operation on a later turn.
                    RunAvailableContinuations();
                    return;
                }

                if (result.Type == CompletionType.Throw)
                {
                    var exception = new JavaScriptException(result.GetValueOrDefault())
                        .SetJavaScriptCallstack(this, result.Location);
                    ResetCallStack();
                    throw exception;
                }

                var completionValue = result.GetValueOrDefault();
                RunAvailableContinuations();
                run.Root.Complete(completionValue);
                run.Complete(completionValue);
            }
        }
        catch (Exception exception)
        {
            try
            {
                // Host request/operation failures have already crossed their explicit boundary;
                // converters report their own origin before they propagate here. Unknown CLR
                // failures in interpreter code cannot be assumed to leave a reusable Engine.
                var knownBoundary = _hostFailureOrigins?.TryGetValue(exception, out _) == true;
                if (!knownBoundary && exception is not JavaScriptException
                    && exception is not JintException && exception is not OperationCanceledException
                    && exception is not TimeoutException)
                {
                    DisableHostContinuations(exception, run, HostContinuationFailurePhase.Execution);
                }
                else if (!knownBoundary)
                {
                    ReportHostContinuationFailure(run, HostContinuationFailurePhase.Execution, exception);
                }
                ResetCallStack();
                run.Fail(exception);
            }
            catch (Exception cleanupFailure)
            {
                DisableHostContinuations(cleanupFailure, run);
            }
        }
        finally
        {
            try
            {
                run.ClearCaches();
                if (contextActive) LeaveExecutionContext();
                if (ownsHostEntry) _hostEntryDepth--;
                ResetConstraints();
                _agent.ClearKeptObjects();
                run.EndSlice();
                if (_executionContexts.Count != baseline || CallStack.Count != callStackBaseline)
                {
                    Throw.InvalidOperationException("Host-continuation execution context baseline was not restored.");
                }
                if (run.IsCompleted || run.ReadyToComplete) FinishHostContinuationRun(run);
            }
            catch (Exception exception)
            {
                DisableHostContinuations(exception);
            }
            finally
            {
                try { scopeEnvelope.Dispose(); }
                catch (Exception cleanupFailure) { DisableHostContinuations(cleanupFailure, run); }
                finally { _activeHostContinuationRun = null; }
            }
            DrainDisabledHostRuns();
            DrainDeferredHostFailures();
        }
    }

    private void RemoveHostContinuationRun(HostContinuationRun run)
    {
        if (_hostContinuationRuns?.TryRemove(run, out _) == true)
        {
            _hostContinuationRunCount--;
            if (run.IsFunctionInvocation) _hostContinuationFunctionRunCount--;
        }
    }

    private void FinishHostContinuationRun(HostContinuationRun run)
    {
        run.BeginOwnerCleanup();
        try
        {
            run.Cleanup();
            // The optional recent-wrapper ring is a strong cache. A long-lived shared Engine
            // must not keep a completed run's CLR facade alive through that optimization.
            _recentObjectWrapperCache?.Clear();
        }
        finally
        {
            run.EndOwnerCleanup();
        }
        run.PublishCompletion();
        RemoveHostContinuationRun(run);
        if (run.Module is not null) _hostContinuationModuleActive = false;
    }
}
