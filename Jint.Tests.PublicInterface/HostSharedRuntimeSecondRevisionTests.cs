#nullable enable
#pragma warning disable xUnit1031
using Jint.Native;
using Jint.Runtime;

namespace Jint.Tests.PublicInterface;

public sealed partial class HostSharedRuntimeTests
{
    [Fact]
    public void LateNativeSiblingFailurePreservesTheFirstJavaScriptFailure()
    {
        using var engine = new Engine();
        var later = new InvalidOperationException("later native failure");
        engine.SetValue("fail", new Action(() => throw later));
        engine.Modules.Add("first", "await Promise.resolve(); throw new Error('first failure');");
        engine.Modules.Add("later", "await new Promise(resolve => globalThis.release=resolve); fail();");
        engine.Modules.Add("root", "import 'first'; import 'later';");
        var operation = engine.Modules.StartImport("root");
        engine.Advanced.ProcessTasks();
        Assert.True(operation.IsFaulted);
        var first = Assert.Throws<PromiseRejectedException>(() => operation.GetResult()).RejectedValue;
        Assert.Equal("first failure", first.AsObject().Get("message").AsString());
        engine.Invoke(engine.GetValue("release"));
        Assert.Same(later, Assert.Throws<InvalidOperationException>(() => engine.Advanced.ProcessTasks()));
        var replay = Assert.Throws<JavaScriptException>(() => engine.Modules.Import("root"));
        Assert.Same(first, replay.Error);
    }

    [Fact]
    public void EveryImportOperationObservesItsAsyncCycleRootsFailure()
    {
        using var engine = new Engine();
        var original = new InvalidOperationException("cycle failed");
        engine.SetValue("fail", new Action(() => throw original));
        engine.Modules.Add("a", "import 'b'; await Promise.resolve(); fail(); export const a=1;");
        engine.Modules.Add("b", "import 'a'; export const b=1;");
        var a = engine.Modules.StartImport("a");
        var b = engine.Modules.StartImport("b");
        Assert.Same(original, Assert.Throws<InvalidOperationException>(() => engine.Advanced.ProcessTasks()));
        foreach (var operation in new[] {a, b})
        {
            Assert.True(operation.IsCompleted);
            Assert.True(operation.IsFaulted);
            Assert.Same(original, Assert.Throws<InvalidOperationException>(() => operation.GetResult()));
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void InterruptedAsyncInitializationAlsoHasATerminalState(bool budget, bool ownAwait, bool startImport)
    {
        using var engine = new Engine(options => options.MaxStatements(200));
        var original = new InvalidOperationException("async initialization failure");
        engine.SetValue("fail", new Action(() => throw original));
        engine.Modules.Add("ready", "await Promise.resolve();");
        engine.Modules.Add("root", (ownAwait ? "await Promise.resolve();" : "import 'ready';") + (budget ? "for(;;){}" : "fail();"));
        Exception failure;
        if (startImport)
        {
            var operation = engine.Modules.StartImport("root");
            failure = Assert.ThrowsAny<Exception>(() => engine.Advanced.ProcessTasks());
            Assert.True(operation.IsCompleted);
            Assert.True(operation.IsFaulted);
            Assert.NotNull(operation.Error);
            Assert.Same(failure, Assert.ThrowsAny<Exception>(() => operation.GetResult()));
        }
        else failure = Assert.ThrowsAny<Exception>(() => engine.Modules.Import("root"));
        if (budget) Assert.IsType<StatementsCountOverflowException>(failure);
        else Assert.Same(original, failure);
        Assert.Same(failure, Assert.ThrowsAny<Exception>(() => engine.Modules.Import("root")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InterruptedModuleEvaluationRetainsItsOriginalFailure(bool budget, bool cycle)
    {
        using var engine = new Engine(options => options.MaxStatements(200));
        var original = new InvalidOperationException("host initialization failure");
        engine.SetValue("fail", new Action(() => throw original));
        engine.Modules.Add("good", "export function run(){return 42;}");
        engine.Modules.Import("good");
        engine.Modules.Add("root", "import 'bad'; export const value=1;");
        engine.Modules.Add("bad", (cycle ? "import 'root'; " : "") + (budget ? "for(;;){}" : "fail();"));
        var failure = Assert.ThrowsAny<Exception>(() => engine.Modules.Import("root"));
        if (budget) Assert.IsType<StatementsCountOverflowException>(failure);
        else Assert.Same(original, failure);
        Assert.Same(failure, Assert.ThrowsAny<Exception>(() => engine.Modules.Import("root")));
        Assert.Same(failure, Assert.ThrowsAny<Exception>(() => engine.Modules.Import("bad")));
    }
}
