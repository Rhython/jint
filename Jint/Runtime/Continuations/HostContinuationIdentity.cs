namespace Jint.Runtime.Continuations;

/// <summary>
/// Opaque identity of one run, permanently associated with its originating Engine generation.
/// Identity is compared by reference and is never reused.
/// </summary>
public sealed class HostContinuationIdentity
{
    private HostContinuationDiagnostic? _lastDiagnostic;
    internal HostContinuationIdentity(Guid generation) => EngineGeneration = generation;

    /// <summary>The generation of the Engine that created this run.</summary>
    public Guid EngineGeneration { get; }

    /// <summary>
    /// The latest failure affecting this run, including one caught by script. A fatal Engine
    /// failure retains its originating identity, which may belong to another affected run.
    /// </summary>
    public HostContinuationDiagnostic? LastDiagnostic => System.Threading.Volatile.Read(ref _lastDiagnostic);

    internal void Report(HostContinuationDiagnostic diagnostic)
        => System.Threading.Volatile.Write(ref _lastDiagnostic, diagnostic);
}
