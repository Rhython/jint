using Jint.Native;
using Jint.Native.AsyncFunction;
using Jint.Native.AsyncGenerator;
using Jint.Native.Function;
using Jint.Native.Generator;
using Jint.Runtime.Continuations;

namespace Jint.Runtime.Environments;

internal readonly struct ExecutionContext
{
    internal ExecutionContext(
        IScriptOrModule? scriptOrModule,
        Environment lexicalEnvironment,
        Environment variableEnvironment,
        PrivateEnvironment? privateEnvironment,
        Realm realm,
        JsScope? invocationScope,
        GlobalBindingMode bindingMode,
        GeneratorInstance? generator = null,
        Function? function = null,
        ParserOptions? parserOptions = null,
        AsyncFunctionInstance? asyncFunction = null,
        AsyncGeneratorInstance? asyncGenerator = null,
        bool strict = false,
        HostContinuationFrame? hostContinuationFrame = null)
    {
        ScriptOrModule = scriptOrModule;
        LexicalEnvironment = lexicalEnvironment;
        VariableEnvironment = variableEnvironment;
        PrivateEnvironment = privateEnvironment;
        Realm = realm;
        InvocationScope = invocationScope;
        BindingMode = bindingMode;
        Function = function;
        Generator = generator;
        ParserOptions = parserOptions;
        AsyncFunction = asyncFunction;
        AsyncGenerator = asyncGenerator;
        Strict = strict;
        HostContinuationFrame = hostContinuationFrame;
    }

    public readonly IScriptOrModule? ScriptOrModule;
    public readonly Environment LexicalEnvironment;
    public readonly Environment VariableEnvironment;
    public readonly PrivateEnvironment? PrivateEnvironment;
    public readonly Realm Realm;
    public readonly JsScope? InvocationScope;
    public readonly GlobalBindingMode BindingMode;
    public readonly Function? Function;
    public readonly GeneratorInstance? Generator;
    public readonly ParserOptions? ParserOptions;
    public readonly AsyncFunctionInstance? AsyncFunction;
    public readonly AsyncGeneratorInstance? AsyncGenerator;
    public readonly HostContinuationFrame? HostContinuationFrame;

    /// <summary>
    /// Whether the code running in this execution context is strict-mode code. Established once when
    /// the context is pushed (from the statically-known JintFunctionDefinition.Strict /
    /// script / module strictness) and popped for free with the context, replacing the former
    /// thread-static StrictModeScope push/pop. Because generator/async suspension saves and re-pushes
    /// the whole struct, this survives suspend/resume automatically.
    /// </summary>
    public readonly bool Strict;

    public bool Suspended => Generator?._generatorState == GeneratorState.SuspendedYield;

    public bool AsyncSuspended => AsyncFunction?._state == AsyncFunctionState.SuspendedAwait;

    /// <summary>
    /// Returns the active suspendable (Generator, AsyncFunction, or AsyncGenerator) if any.
    /// </summary>
    public ISuspendable? Suspendable
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get => (ISuspendable?) Generator
            ?? (ISuspendable?) AsyncFunction
            ?? (ISuspendable?) AsyncGenerator
            ?? HostContinuationFrame;
    }

    /// <summary>
    /// Whether the current execution context is suspended.
    /// True if either generator is suspended at yield or async function is suspended at await.
    /// </summary>
    public bool IsSuspended
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get => Suspendable?.IsSuspended == true;
    }

    public ExecutionContext UpdateLexicalEnvironment(Environment lexicalEnvironment)
    {
        return new ExecutionContext(ScriptOrModule, lexicalEnvironment, VariableEnvironment, PrivateEnvironment, Realm, InvocationScope, BindingMode, Generator, Function, ParserOptions, AsyncFunction, AsyncGenerator, Strict, HostContinuationFrame);
    }

    public ExecutionContext UpdateVariableEnvironment(Environment variableEnvironment)
    {
        return new ExecutionContext(ScriptOrModule, LexicalEnvironment, variableEnvironment, PrivateEnvironment, Realm, InvocationScope, BindingMode, Generator, Function, ParserOptions, AsyncFunction, AsyncGenerator, Strict, HostContinuationFrame);
    }

    public ExecutionContext UpdatePrivateEnvironment(PrivateEnvironment? privateEnvironment)
    {
        return new ExecutionContext(ScriptOrModule, LexicalEnvironment, VariableEnvironment, privateEnvironment, Realm, InvocationScope, BindingMode, Generator, Function, ParserOptions, AsyncFunction, AsyncGenerator, Strict, HostContinuationFrame);
    }

    public ExecutionContext UpdateStrict(bool strict)
    {
        return new ExecutionContext(ScriptOrModule, LexicalEnvironment, VariableEnvironment, PrivateEnvironment, Realm, InvocationScope, BindingMode, Generator, Function, ParserOptions, AsyncFunction, AsyncGenerator, strict, HostContinuationFrame);
    }

    public ExecutionContext UpdateGenerator(GeneratorInstance generator)
    {
        return new ExecutionContext(ScriptOrModule, LexicalEnvironment, VariableEnvironment, PrivateEnvironment, Realm, InvocationScope, BindingMode, generator, Function, ParserOptions, AsyncFunction, AsyncGenerator, Strict, HostContinuationFrame);
    }

    public ExecutionContext UpdateAsyncFunction(AsyncFunctionInstance asyncFunction)
    {
        return new ExecutionContext(ScriptOrModule, LexicalEnvironment, VariableEnvironment, PrivateEnvironment, Realm, InvocationScope, BindingMode, Generator, Function, ParserOptions, asyncFunction, AsyncGenerator, Strict, HostContinuationFrame);
    }

    public ExecutionContext UpdateAsyncGenerator(AsyncGeneratorInstance asyncGenerator)
    {
        return new ExecutionContext(ScriptOrModule, LexicalEnvironment, VariableEnvironment, PrivateEnvironment, Realm, InvocationScope, BindingMode, Generator, Function, ParserOptions, AsyncFunction, asyncGenerator, Strict, HostContinuationFrame);
    }

    /// <summary>
    /// https://tc39.es/ecma262/#sec-getthisenvironment
    /// </summary>
    internal Environment GetThisEnvironment()
    {
        // The loop will always terminate because the list of environments always
        // ends with the global environment which has a this binding.
        var lex = LexicalEnvironment;
        while (true)
        {
            if (lex is not null)
            {
                if (lex.HasThisBinding())
                {
                    return lex;

                }

                lex = lex._outerEnv;
            }
        }
    }

    /// <summary>
    /// Clears stale completed-await caches at loop iteration boundaries.
    /// Only clears when NOT resuming, since resuming needs cached values from prior awaits.
    /// </summary>
    internal void ClearCompletedAwaitsIfNotResuming()
    {
        var asyncFn = AsyncFunction;
        if (asyncFn is null || !asyncFn._isResuming)
        {
            asyncFn?._completedAwaits?.Clear();
        }

        var asyncGen = AsyncGenerator;
        if (asyncGen is not null && !asyncGen._isResuming)
        {
            asyncGen._completedAwaits?.Clear();
        }
    }

    internal GeneratorKind GetGeneratorKind()
    {
        if (AsyncGenerator is not null)
        {
            return GeneratorKind.Async;
        }

        if (Generator is null)
        {
            return GeneratorKind.NonGenerator;
        }

        return GeneratorKind.Sync;
    }
}
