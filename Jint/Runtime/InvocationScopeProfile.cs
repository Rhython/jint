using System.Runtime.CompilerServices;
using Jint.Native;
using Jint.Native.Function;
using Jint.Native.Object;
using Jint.Runtime.Continuations;
using Jint.Runtime.Interop;

namespace Jint.Runtime;

/// <summary>
/// Synchronous admission rules for explicit invocation scopes. Validation never writes to
/// AST UserData: one prepared tree can still be used by both legacy and scoped entries.
/// </summary>
internal static class InvocationScopeProfile
{
    // The immutable code tree is the key; neither closures nor run scopes are retained.
    private static readonly ConditionalWeakTable<Node, ValidatedTree> _validatedTrees = new();

    private sealed class ValidatedTree
    {
        internal static readonly ValidatedTree Instance = new();
    }

    internal static void ValidateScopeParent(ObjectInstance parent)
    {
        // Scope construction runs outside an invocation envelope. Reject proxy parents
        // before examining their prototype chain, which would otherwise run a host trap.
        if (parent is JsProxy)
        {
            Reject("Proxy scope parents");
        }
    }

    internal static void Validate(Node root, Engine? engine = null)
    {
        if (_validatedTrees.TryGetValue(root, out _))
        {
            return;
        }
        if (root is Acornima.Ast.Module)
        {
            Reject("modules", engine);
        }
        var pending = new Stack<Node>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node is IFunction { Async: true } or IFunction { Generator: true })
            {
                Reject("async and generator functions", engine);
            }
            if (node is VariableDeclaration { Kind: not (VariableDeclarationKind.Var or VariableDeclarationKind.Let or VariableDeclarationKind.Const) })
            {
                Reject("resource-management declarations", engine);
            }
            switch (node.Type)
            {
                case NodeType.ImportDeclaration:
                case NodeType.ImportExpression:
                case NodeType.ExportNamedDeclaration:
                case NodeType.ExportDefaultDeclaration:
                case NodeType.ExportAllDeclaration:
                case NodeType.AwaitExpression:
                case NodeType.YieldExpression:
                case NodeType.WithStatement:
                    Reject(node.Type.ToString(), engine);
                    break;
            }
            foreach (var child in node.ChildNodes)
            {
                pending.Push(child);
            }
        }
        // Multiple engines may validate the same Prepared tree concurrently. GetValue safely
        // coalesces their markers after each independent, side-effect-free validation succeeds.
        _validatedTrees.GetValue(root, static _ => ValidatedTree.Instance);
    }

    internal static void ValidateCallable(Engine engine, JsValue value)
    {
        if (engine.InvocationScopeInput is null)
        {
            return;
        }

        // A bound target may itself be bound arbitrarily deeply. Walk rather than recurse so
        // admission does not introduce an uncatchable CLR stack overflow before call guards.
        while (value is BindFunction bound)
        {
            ValidateValue(engine, value);
            value = bound.BoundTargetFunction;
        }
        ValidateValue(engine, value);
        if (value is ScriptFunction script)
        {
            if (script.InvocationScopeClassDefinition is { } classDefinition)
            {
                Validate(classDefinition, engine);
            }
            Validate((Node) script.FunctionDeclaration!, engine);
            return;
        }
        if (value is EvalFunction or FunctionConstructor)
        {
            Reject("dynamic code creation", engine);
        }
        if (value is ClrFunction native)
        {
            // Host callbacks are admitted by the host; intrinsic delegates have an explicit
            // native owner and must obey the same operation allowset as generated functions.
            if (native.IsHostSupplied)
            {
                return;
            }
            var owner = native._func.Target?.GetType() ?? native._func.Method.DeclaringType;
            ValidateNativeOwner(owner, native, engine);
            return;
        }
        if (value is HostContinuationFunction or HostAwaitableFunction or DelegateWrapper or MethodInfoFunction or GetterFunction or SetterFunction)
        {
            return;
        }
        if (value is Function function && function.GetType().Assembly == typeof(Engine).Assembly)
        {
            ValidateNativeOwner(function.GetType(), function, engine);
        }
    }

    internal static void ValidateValue(Engine engine, JsValue value)
    {
        if (engine.InvocationScopeInput is null)
        {
            return;
        }
        if (value is ObjectInstance instance)
        {
            if (!ReferenceEquals(instance.Engine, engine))
            {
                Reject("values from another Engine", engine);
            }
            // Validate only the value being used, never walk a host object graph or run a
            // getter during admission. Constructors are checked at the invocation boundary.
            if (instance is not Function && instance.GetType().Assembly == typeof(Engine).Assembly)
            {
                var ns = instance.GetType().Namespace;
                if (string.Equals(ns, "Jint.Native", StringComparison.Ordinal)
                    && instance is not (JsObject or JsArray or JsArguments or JsError
                        or JsRegExp or JsDate or JsMap or JsSet or JsWeakMap or JsWeakSet or JsWeakRef
                        or JsArrayBuffer or JsTypedArray or JsDataView))
                {
                    Reject("this native value type", engine);
                }
                if (ns is not ("Jint.Native" or "Jint.Runtime.Interop") && !IsSynchronousNativeOwner(instance.GetType()))
                {
                    Reject("this native value type", engine);
                }
            }
            if (instance is JsProxy or JsPromise)
            {
                Reject("Proxy and native Promise values", engine);
            }
        }
    }

    private static void ValidateNativeOwner(Type? owner, Function function, Engine engine)
    {
        var ns = owner?.Namespace;
        var operation = function.InvocationScopeOperationName;
        if (string.Equals(ns, "Jint.Native.Array", StringComparison.Ordinal) && string.Equals(operation, "fromAsync", StringComparison.Ordinal))
        {
            Reject("Array.fromAsync", engine);
        }
        if (string.Equals(ns, "Jint.Native.Atomics", StringComparison.Ordinal) && string.Equals(operation, "waitAsync", StringComparison.Ordinal))
        {
            Reject("Atomics.waitAsync", engine);
        }
        if (!IsSynchronousNativeOwner(owner))
        {
            Reject("this native operation", engine);
        }
    }

    // Scopes protect the binding overlay, not the object graph or intrinsic state.
    // Synchronous built-ins may share mutable state just like ordinary nested objects.
    // Keep delayed jobs and async iterator machinery outside this profile.
    private static bool IsSynchronousNativeOwner(Type? owner)
    {
        if (string.Equals(owner?.Namespace, "Jint.Native.Iterator", StringComparison.Ordinal))
        {
            while (owner!.DeclaringType is { } declaringType) owner = declaringType;
            return owner == typeof(Jint.Native.Iterator.IteratorConstructor)
                || owner == typeof(Jint.Native.Iterator.IteratorPrototype)
                || owner == typeof(Jint.Native.Iterator.IteratorInstance)
                || owner == typeof(Jint.Native.Iterator.IteratorResult)
                || owner == typeof(Jint.Native.Iterator.IteratorHelper)
                || owner == typeof(Jint.Native.Iterator.IteratorHelperPrototype)
                || owner == typeof(Jint.Native.Iterator.WrapForValidIterator)
                || owner == typeof(Jint.Native.Iterator.WrapForValidIteratorPrototype)
                || owner == typeof(Jint.Native.Iterator.ConcatIterator)
                || owner == typeof(Jint.Native.Iterator.ZipIterator)
                || owner.IsSubclassOf(typeof(Jint.Native.Iterator.IteratorInstance))
                || owner.IsSubclassOf(typeof(Jint.Native.Iterator.IteratorHelper));
        }
        return owner?.Namespace is "Jint.Native.Object" or "Jint.Native.Array"
            or "Jint.Native.String" or "Jint.Native.Number" or "Jint.Native.Boolean"
            or "Jint.Native.Function" or "Jint.Native.Error" or "Jint.Native.AggregateError"
            or "Jint.Native.SuppressedError" or "Jint.Native.Global" or "Jint.Native.Math"
            or "Jint.Native.Json" or "Jint.Native.Reflect" or "Jint.Native.RegExp"
            or "Jint.Native.BigInt" or "Jint.Native.Symbol" or "Jint.Native.Date"
            or "Jint.Native.Map" or "Jint.Native.Set" or "Jint.Native.WeakMap"
            or "Jint.Native.WeakSet" or "Jint.Native.WeakRef" or "Jint.Native.Intl"
            or "Jint.Native.Temporal" or "Jint.Native.ArrayBuffer" or "Jint.Native.SharedArrayBuffer"
            or "Jint.Native.TypedArray" or "Jint.Native.DataView" or "Jint.Native.Atomics";
    }

    private static void Reject(string feature, Engine? engine = null)
    {
        try
        {
            Throw.NotSupportedException($"The invocation Scope profile does not support {feature}.");
        }
        catch (NotSupportedException exception)
        {
            // Rejected profile operations are known admission failures, not interpreter
            // corruption. A pending sibling run must remain usable after this run fails.
            engine?.ActiveHostContinuationRun?.ReportFailure(HostContinuationFailurePhase.Execution, exception);
            throw;
        }
    }
}
