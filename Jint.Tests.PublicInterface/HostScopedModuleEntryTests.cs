#nullable enable
using Jint.Runtime.Modules;

namespace Jint.Tests.PublicInterface;

public sealed class HostScopedModuleEntryTests
{
    [Fact]
    public void ScopedHostCallbackRejectsImplicitModuleImportBeforeLoaderEffects()
    {
        var loader = new CountingLoader();
        using var engine = new Engine(options => options.EnableModules(loader));
        engine.SetValue("load", new Action(() => engine.Modules.Import("entry")));
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<InvalidOperationException>(() => engine.Evaluate("load()", scope));
        Assert.Equal(0, loader.Resolutions);
        Assert.Equal(0, loader.Loads);
        Assert.Null(engine.Advanced.CurrentInvocationScope);

        engine.Evaluate("load()");
        Assert.Equal(1, loader.Resolutions);
        Assert.Equal(1, loader.Loads);
    }

    [Fact]
    public void ScopedHostCallbackRejectsImplicitModuleRecordExecution()
    {
        using var engine = new Engine();
        var resolved = new ResolvedSpecifier(new ModuleRequest("entry", []), "entry", null, SpecifierType.Bare);
        var module = ModuleFactory.BuildSourceTextModule(engine, resolved, "export const value = 1;");
        engine.SetValue("link", new Action(module.Link));
        var scope = engine.Advanced.CreateScope();

        Assert.Throws<InvalidOperationException>(() => engine.Evaluate("link()", scope));
        Assert.Null(engine.Advanced.CurrentInvocationScope);
        engine.Evaluate("link()");
    }

    private sealed class CountingLoader : IModuleLoader
    {
        internal int Resolutions;
        internal int Loads;
        public ResolvedSpecifier Resolve(string? referencingModuleLocation, ModuleRequest request)
        {
            Resolutions++;
            return new ResolvedSpecifier(request, request.Specifier, null, SpecifierType.Bare);
        }
        public Jint.Runtime.Modules.Module LoadModule(Engine engine, ResolvedSpecifier resolved)
        {
            Loads++;
            return ModuleFactory.BuildSourceTextModule(engine, resolved, "export const value = 1;");
        }
    }
}
