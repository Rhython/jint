using Jint.Runtime.Continuations;

namespace Jint.Tests.Runtime;

public sealed class HostAwaitableAdapterAdmissionTests
{
    [Theory]
    [InlineData(typeof(Task))]
    [InlineData(typeof(ValueTask))]
    [InlineData(typeof(Task<int>))]
    [InlineData(typeof(ValueTask<int>))]
    [InlineData(typeof(Task<string>))]
    [InlineData(typeof(ValueTask<string>))]
    public void OnlySupportedClosedFrameworkAwaitablesHaveAdapters(Type returnType)
        => Assert.NotNull(HostAwaitableAdapter.ForReturnType(returnType));

    [Theory]
    [InlineData(typeof(Task<>))]
    [InlineData(typeof(ValueTask<>))]
    [InlineData(typeof(object))]
    [InlineData(typeof(TaskCompletionSource<int>))]
    [InlineData(typeof(DerivedTask))]
    public void UnknownOrOpenAwaitablesAreNotReflected(Type returnType)
        => Assert.Null(HostAwaitableAdapter.ForReturnType(returnType));

    private sealed class DerivedTask : Task
    {
        public DerivedTask() : base(static () => { }) { }
    }
}
