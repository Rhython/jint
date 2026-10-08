namespace Jint.Runtime.Continuations;

/// <summary>The boundary at which a continuation failure was observed.</summary>
public enum HostContinuationFailurePhase
{
    /// <summary>Creation of the CLR request on the owner thread.</summary>
    Request,
    /// <summary>The host's CLR operation.</summary>
    Operation,
    /// <summary>Conversion of an operation result on the owner thread.</summary>
    ResultConversion,
    /// <summary>Conversion of the final script result.</summary>
    CompletionConversion,
    /// <summary>Script execution, including constraints and cancellation.</summary>
    Execution,
    /// <summary>Posting or delivery through the host scheduler.</summary>
    Scheduler,
    /// <summary>Resource cleanup or restoration of the execution baseline.</summary>
    Cleanup,
    /// <summary>The owner disposed the Engine and ended its remaining runs.</summary>
    Disposal
}

/// <summary>A failure attributed to its originating run and boundary.</summary>
public sealed class HostContinuationDiagnostic
{
    internal HostContinuationDiagnostic(HostContinuationIdentity? identity,
        HostContinuationFailurePhase phase, Exception exception, bool disablesEngine)
    {
        Identity = identity;
        Phase = phase;
        Exception = exception;
        DisablesEngine = disablesEngine;
    }

    /// <summary>The originating run, if one was active.</summary>
    public HostContinuationIdentity? Identity { get; }
    /// <summary>The failure boundary.</summary>
    public HostContinuationFailurePhase Phase { get; }
    /// <summary>The original failure.</summary>
    public Exception Exception { get; }
    /// <summary>Whether the Engine must be disposed on its owner thread.</summary>
    public bool DisablesEngine { get; }
}

internal sealed class HostContinuationRequestException(Exception cause) : Exception(cause.Message, cause);
