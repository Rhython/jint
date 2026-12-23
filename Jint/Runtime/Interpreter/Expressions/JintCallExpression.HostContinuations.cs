using System.Runtime.CompilerServices;
using Jint.Native;
using Jint.Native.Function;
using Jint.Runtime.Continuations;
using Jint.Runtime.Interop;
using Environment = Jint.Runtime.Environments.Environment;

namespace Jint.Runtime.Interpreter.Expressions;

internal sealed partial class JintCallExpression
{
    private readonly object _hostCallStateKey = new();

    private JsValue EvaluateHostContinuationCall(EvaluationContext context, HostContinuationFrame hostFrame)
    {
        var engine = context.Engine;
        HostCallSuspendData? hostCallData = null;
        if (hostFrame.IsResuming && hostFrame.Data.TryGet(_hostCallStateKey, out hostCallData)
            && hostCallData!.Stage is HostCallSuspendStage.Operation or HostCallSuspendStage.Child)
        {
            return ResumeHostCall(engine, hostFrame, hostCallData, _hostCallStateKey, this, _calleeExpression);
        }

        object reference;
        Reference? referenceRecord;
        JsValue func;
        JsValue thisObject;
        if (hostCallData?.Stage == HostCallSuspendStage.Arguments)
        {
            reference = hostCallData.Reference!;
            referenceRecord = hostCallData.ReferenceRecord;
            func = hostCallData.Function!;
            thisObject = hostCallData.ThisObject;
        }
        else
        {
            JsValue? fastFunc = null;
            var fastThis = JsValue.Undefined;
            if (_calleeMember is { IsFastCallEligible: true } member && !engine._resolverWatchesValueBase)
            {
                fastFunc = member.GetCalleeForCall(context, out fastThis);
                if (hostFrame.IsSuspended)
                {
                    return fastFunc;
                }
                if (!IsCallableFlagged(fastFunc))
                {
                    fastFunc = null;
                }
            }

            if (fastFunc is not null)
            {
                func = fastFunc;
                thisObject = fastThis;
                referenceRecord = null;
                reference = fastFunc;
            }
            else
            {
                var calleeReference = _calleeExpression.Evaluate(context);
                referenceRecord = calleeReference as Reference;
                if (hostFrame.IsSuspended)
                {
                    engine._referencePool.Return(referenceRecord);
                    return calleeReference as JsValue ?? JsValue.Undefined;
                }
                if (ReferenceEquals(calleeReference, ShortCircuited))
                {
                    return ShortCircuit();
                }

                func = engine.GetValue(calleeReference, false);
                if (func.IsNullOrUndefined() && _expression.IsOptional())
                {
                    engine._referencePool.Return(referenceRecord);
                    return ShortCircuit();
                }
                if (ReferenceEquals(func, engine.Realm.Intrinsics.Eval))
                {
                    engine._referencePool.Return(referenceRecord);
                    InvocationScopeProfile.ValidateCallable(engine, func);
                    Throw.Error(engine, "Eval is not supported inside an implicit host-continuation call chain.");
                }

                if (referenceRecord is not null)
                {
                    if (referenceRecord.IsPropertyReference)
                    {
                        thisObject = referenceRecord.ThisValue;
                    }
                    else
                    {
                        var baseValue = referenceRecord.Base;
                        if (engine._resolverWatchesUnresolvable
                            && (baseValue.IsNullOrUndefined() || referenceRecord.IsUnresolvableReference)
                            && engine._referenceResolver.TryUnresolvableReference(engine, referenceRecord, out var value))
                        {
                            thisObject = value;
                        }
                        else
                        {
                            thisObject = ((Environment) baseValue).WithBaseObject();
                        }
                    }
                }
                else
                {
                    thisObject = JsValue.Undefined;
                }
                reference = calleeReference;
            }
        }

        if (engine.InvocationScopeInput is not null)
        {
            var admitted = false;
            try
            {
                // Resolve and admit the actual callable before argument expressions can
                // start host effects. The continuation dispatch bypasses the ordinary lane.
                if (!func.IsObject() && engine._resolverWatchesCallee
                    && engine._referenceResolver.TryGetCallable(engine, reference, out var resolved))
                {
                    func = resolved;
                }
                InvocationScopeProfile.ValidateCallable(engine, func);
                admitted = true;
            }
            finally
            {
                if (!admitted)
                {
                    ClearHostArgumentCallData(hostFrame, hostCallData);
                    engine._referencePool.Return(referenceRecord);
                }
            }
        }

        JsValue[] arguments;
        bool rented;
        // 以下清理都放在 finally 而不是 catch 后重抛，理由见 ScriptFunction.ExecuteHostContinuationFrame。
        var evaluated = false;
        try
        {
            arguments = _arguments.ArgumentListEvaluation(context, this, out rented);
            evaluated = true;
        }
        finally
        {
            if (!evaluated)
            {
                // 参数恢复中的异常也可能被当前 frame 的 JS catch 捕获，不能留下旧调用目标。
                ClearHostArgumentCallData(hostFrame, hostCallData);
                engine._referencePool.Return(referenceRecord);
            }
        }
        if (hostFrame.IsSuspended)
        {
            hostCallData ??= hostFrame.Data.GetOrCreate<HostCallSuspendData>(_hostCallStateKey);
            if (hostCallData.Stage == HostCallSuspendStage.None)
            {
                hostCallData.Stage = HostCallSuspendStage.Arguments;
                hostCallData.Reference = reference;
                hostCallData.ReferenceRecord = referenceRecord;
                hostCallData.Function = func;
                hostCallData.ThisObject = thisObject;
            }
            if (rented)
            {
                engine._jsValueArrayPool.ReturnArray(arguments);
            }
            return func;
        }

        HostOperation? pendingOperation;
        HostContinuationFrame? pendingChild;
        JsValue result;
        var invoked = false;
        try
        {
            if (!func.IsObject()
                && (!engine._resolverWatchesCallee || !engine._referenceResolver.TryGetCallable(engine, reference, out func)))
            {
                ThrowMemberIsNotFunction(referenceRecord, reference, engine);
            }
            if (!IsCallableFlagged(func))
            {
                ThrowReferenceNotFunction(referenceRecord, reference, engine);
            }
            InvocationScopeProfile.ValidateCallable(engine, func);
            result = InvokeHostContinuationTarget(
                engine, hostFrame, func, thisObject, arguments, _calleeExpression, out pendingOperation, out pendingChild);
            invoked = true;
        }
        finally
        {
            if (!invoked)
            {
                ClearHostArgumentCallData(hostFrame, hostCallData);
            }
            if (rented)
            {
                engine._jsValueArrayPool.ReturnArray(arguments);
            }
            engine._referencePool.Return(referenceRecord);
        }

        if (SuspendHostCall(hostFrame, _hostCallStateKey, this, hostCallData, pendingOperation, pendingChild))
        {
            return result;
        }

        ClearHostArgumentCallData(hostFrame, hostCallData);
        return result;
    }

    // 调用已解析并通过准入的目标，并取出它在当前 frame 留下的挂起操作或子 frame。
    internal static JsValue InvokeHostContinuationTarget(
        Engine engine,
        HostContinuationFrame hostFrame,
        JsValue func,
        JsValue thisObject,
        JsValue[] arguments,
        JintExpression calleeExpression,
        out HostOperation? pendingOperation,
        out HostContinuationFrame? pendingChild)
    {
        JsValue result;
        if (IsFunctionFlagged(func))
        {
            var functionInstance = Unsafe.As<Function>(func);
            var callStack = engine.CallStack;
            var recursionDepth = callStack.Push(functionInstance, calleeExpression, engine.ExecutionContext);
            if (recursionDepth > engine._maxRecursionDepth)
            {
                Throw.RecursionDepthOverflowException(callStack);
            }
            try
            {
                result = functionInstance is ScriptFunction { CanUseHostContinuation: true } scriptFunction
                    ? scriptFunction.CallWithHostContinuation(thisObject, arguments, hostFrame)
                    : functionInstance is ScriptFunction otherScriptFunction
                        ? otherScriptFunction.CallWithStackFrame(thisObject, arguments)
                        : functionInstance is HostContinuationFunction hostFunction
                            ? hostFunction.CallWithHostContinuation(thisObject, arguments, hostFrame)
                            : functionInstance is MethodInfoFunction methodInfoFunction
                                ? methodInfoFunction.CallWithHostContinuation(thisObject, arguments, hostFrame)
                            : functionInstance is HostAwaitableFunction hostAwaitableFunction
                                ? hostAwaitableFunction.CallWithHostContinuation(thisObject, arguments, hostFrame)
                                : functionInstance is DelegateWrapper delegateWrapper
                                    ? delegateWrapper.CallWithHostContinuation(thisObject, arguments, hostFrame)
                                : functionInstance.Call(thisObject, arguments);
            }
            finally
            {
                callStack.TryPop(out _);
            }
        }
        else
        {
            result = Unsafe.As<ICallable>(func).Call(thisObject, arguments);
        }

        pendingChild = null;
        if (hostFrame.TryTakePendingOperation(out pendingOperation))
        {
            return result;
        }
        if (hostFrame.TryTakePendingChild(out pendingChild))
        {
            return result;
        }
        if (hostFrame.IsSuspended)
        {
            Throw.InvalidOperationException("A host continuation frame suspended without an operation or child logical frame.");
        }
        return result;
    }

    // 有挂起操作或子 frame 时把它记入 stateKey 的挂起数据，并以 suspensionNode 为恢复点挂起当前 frame。
    internal static bool SuspendHostCall(
        HostContinuationFrame hostFrame,
        object stateKey,
        object suspensionNode,
        HostCallSuspendData? data,
        HostOperation? pendingOperation,
        HostContinuationFrame? pendingChild)
    {
        if (pendingOperation is not null)
        {
            data ??= hostFrame.Data.GetOrCreate<HostCallSuspendData>(stateKey);
            data.ClearCallTarget();
            data.Stage = HostCallSuspendStage.Operation;
            data.Operation = pendingOperation;
            hostFrame.TrackSuspendedOperation(pendingOperation);
            hostFrame.Suspend(suspensionNode);
            return true;
        }
        if (pendingChild is not null)
        {
            data ??= hostFrame.Data.GetOrCreate<HostCallSuspendData>(stateKey);
            data.ClearCallTarget();
            data.Stage = HostCallSuspendStage.Child;
            data.ChildFrame = pendingChild;
            hostFrame.TrackSuspendedChild(pendingChild);
            hostFrame.Suspend(suspensionNode);
            return true;
        }
        return false;
    }

    // 恢复在 suspensionNode 处挂起的调用；stateKey 与 calleeExpression 由所属调用点提供。
    internal static JsValue ResumeHostCall(
        Engine engine,
        HostContinuationFrame hostFrame,
        HostCallSuspendData data,
        object stateKey,
        object suspensionNode,
        JintExpression calleeExpression)
    {
        if (data.Stage == HostCallSuspendStage.Operation)
        {
            var operation = data.Operation
                ?? throw new InvalidOperationException("The suspended host call has no operation.");
            hostFrame.Data.Clear(stateKey);
            hostFrame.ReleaseSuspendedOperation(operation);
            hostFrame.ConsumeResumePoint(suspensionNode);
            return operation.ConsumeAndConvert(engine);
        }
        if (data.Stage != HostCallSuspendStage.Child || data.ChildFrame is null)
        {
            throw new InvalidOperationException("The suspended host call has an invalid resume state.");
        }

        var childFrame = data.ChildFrame;
        var function = childFrame.Function
            ?? throw new InvalidOperationException("The suspended child frame has no script function.");
        var callStack = engine.CallStack;
        var recursionDepth = callStack.Push(function, calleeExpression, engine.ExecutionContext);
        if (recursionDepth > engine._maxRecursionDepth)
        {
            Throw.RecursionDepthOverflowException(callStack);
        }

        JsValue result;
        var resumed = false;
        try
        {
            result = function.ResumeHostContinuation(childFrame);
            resumed = true;
        }
        finally
        {
            try
            {
                if (!resumed)
                {
                    hostFrame.Data.Clear(stateKey);
                    hostFrame.ReleaseSuspendedChild(childFrame);
                    hostFrame.ConsumeResumePoint(suspensionNode);
                }
            }
            finally
            {
                callStack.TryPop(out _);
            }
        }
        if (childFrame.IsSuspended)
        {
            hostFrame.Suspend(suspensionNode);
            return JsValue.Undefined;
        }

        hostFrame.Data.Clear(stateKey);
        hostFrame.ReleaseSuspendedChild(childFrame);
        hostFrame.ConsumeResumePoint(suspensionNode);
        return result;
    }

    private void ClearHostArgumentCallData(HostContinuationFrame hostFrame, HostCallSuspendData? data)
    {
        if (data?.Stage == HostCallSuspendStage.Arguments)
        {
            data.ClearCallTarget();
            data.Stage = HostCallSuspendStage.None;
            hostFrame.Data.Clear(_hostCallStateKey);
        }
    }
}
