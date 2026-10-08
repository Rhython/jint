using Jint.Native;
using Jint.Runtime;

namespace Jint.Tests.PublicInterface;

public sealed class HostScopedAwaitableSynchronousTests
{
    [Theory]
    [InlineData("LoadTask")]
    [InlineData("LoadValueTask")]
    [InlineData("NotifyTask")]
    [InlineData("NotifyValueTask")]
    public void ScopedMethodRejectsDeclaredAwaitableBeforeBody(string method)
    {
        using var engine = new Engine(options => options.ExperimentalFeatures = ExperimentalFeature.TaskInterop);
        var service = new Service();
        engine.SetValue("api", service);
        var scope = engine.Advanced.CreateScope();
        engine.Execute("function run() { return api." + method + "(); }", scope);
        var function = engine.GetValue("run", scope);

        Assert.Throws<JavaScriptException>(() => engine.Call(function, scope, JsValue.Undefined, []));
        Assert.Throws<JavaScriptException>(() => engine.Evaluate("api." + method + "()", scope));
        Assert.Equal(0, service.Calls);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("valueTask")]
    [InlineData("voidTask")]
    [InlineData("voidValueTask")]
    public void ScopedDelegateRejectsDeclaredAwaitableBeforeBody(string kind)
    {
        using var engine = new Engine(options => options.ExperimentalFeatures = ExperimentalFeature.TaskInterop);
        var service = new Service();
        Delegate callback = kind switch
        {
            "task" => new Func<Task<string>>(service.LoadTask),
            "valueTask" => new Func<ValueTask<string>>(service.LoadValueTask),
            "voidTask" => new Func<Task>(service.NotifyTask),
            _ => new Func<ValueTask>(service.NotifyValueTask)
        };
        engine.SetValue("load", callback);
        var scope = engine.Advanced.CreateScope();
        engine.Execute("function run() { return load(); }", scope);
        var function = engine.GetValue("run", scope);

        Assert.Throws<JavaScriptException>(() => engine.Call(function, scope, JsValue.Undefined, []));
        Assert.Throws<JavaScriptException>(() => engine.Evaluate("load()", scope));
        Assert.Equal(0, service.Calls);
        Assert.Null(engine.Advanced.CurrentInvocationScope);
    }

    public sealed class Service
    {
        public int Calls { get; private set; }
        public Task<string> LoadTask() { Calls++; return Task.FromResult("ok"); }
        public ValueTask<string> LoadValueTask() { Calls++; return ValueTask.FromResult("ok"); }
        public Task NotifyTask() { Calls++; return Task.CompletedTask; }
        public ValueTask NotifyValueTask() { Calls++; return ValueTask.CompletedTask; }
    }
}
