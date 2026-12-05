using System.IO;
using PN532.Contracts;
using PN532.Desktop.Hosting;
using PN532.Platform;

namespace PN532.Tests;

[TestClass]
public sealed class HostTests
{
    private sealed class BaseService;

    private sealed class BrokenService;

    private sealed class Fake(string id, Action<IModuleContext>? register = null, params string[] dependencies) : IModule
    {
        public ModuleDescriptor Descriptor { get; } = new(id, id, new Version(1, 0), dependencies);

        public void Register(IModuleContext context) => register?.Invoke(context);
    }

    [TestMethod]
    public void FailedAndDisabledModulesLeaveNoServicesAndOthersLoad()
    {
        var host = new ModuleHost();
        host.Initialize(
            [
                new Fake("child", null, "broken"),
                new Fake("broken", c =>
                {
                    c.AddService(new BrokenService());
                    throw new InvalidOperationException("boom");
                }),
                new Fake("off", c => c.AddService(new BrokenService())),
                new Fake("base", c => c.AddService(new BaseService())),
            ],
            new HashSet<string> { "off" });

        Assert.IsNotNull(host.GetService<BaseService>());
        Assert.IsNull(host.GetService<BrokenService>());
        var states = host.States.ToDictionary(s => s.Descriptor.Id, s => s.Status);
        Assert.AreEqual(ModuleStatus.Loaded, states["base"]);
        Assert.AreEqual(ModuleStatus.Failed, states["broken"]);
        Assert.AreEqual(ModuleStatus.DependencyUnavailable, states["child"]);
        Assert.AreEqual(ModuleStatus.Disabled, states["off"]);
    }

    [TestMethod]
    public void DuplicateServiceFailsTheSecondModuleOnly()
    {
        var host = new ModuleHost();
        host.Initialize(
            [new Fake("a", c => c.AddService(new BaseService())), new Fake("b", c => c.AddService(new BaseService()))],
            new HashSet<string>());

        Assert.IsTrue(host.IsLoaded("a"));
        Assert.AreEqual(ModuleStatus.Failed, host.States.Single(s => s.Descriptor.Id == "b").Status);
    }

    [TestMethod]
    public void BuiltInModulesLoadInEveryReleaseCombination()
    {
        foreach (var disabled in new[] { Array.Empty<string>(), ["chameleon"], ["reader", "chameleon"] })
        {
            var host = new ModuleHost();
            host.Initialize(ModuleCatalog.All, disabled.ToHashSet());
            // The Chameleon module is only present with -p:IncludeChameleon=true.
            Assert.AreEqual(ModuleCatalog.All.Count(m => !disabled.Contains(m.Descriptor.Id)),
                host.States.Count(s => s.Status == ModuleStatus.Loaded));
        }
    }

    [TestMethod]
    public void UnknownShellFallsBackToDefaultWithDiagnostic()
    {
        var (shell, problem) = ShellCatalog.Select("modern");
        Assert.AreEqual("modern", shell.Info.Id);
        Assert.IsNull(problem);

        (shell, problem) = ShellCatalog.Select("nope");
        Assert.AreEqual("modern", shell.Info.Id);
        Assert.IsNotNull(problem);
    }

    [TestMethod]
    public void ShellChoiceIsSavedAndReloaded()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pn532-{Guid.NewGuid():N}.json");
        try
        {
            var modules = new ModuleHost();
            var host = new AppHost(modules, new AppSettings(), path, ShellCatalog.All.Select(s => s.Info).ToList());
            host.SelectShellForNextStart("modern");

            var (settings, problem) = AppSettings.Load(path);
            Assert.IsNull(problem);
            Assert.AreEqual("modern", settings.Shell);
            Assert.ThrowsExactly<ArgumentException>(() => host.SelectShellForNextStart("nope"));

            File.WriteAllText(path, "{\"shell\":\"modern\"}", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            (settings, problem) = AppSettings.Load(path);
            Assert.IsNull(problem);
            Assert.AreEqual("modern", settings.Shell);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void DamagedSettingsFallBackToDefaultsWithDiagnostic()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{\"disabledModules\":[\"chameleon\"]}");
            var (settings, problem) = AppSettings.Load(path);
            Assert.IsNull(problem);
            CollectionAssert.AreEqual(new[] { "chameleon" }, settings.DisabledModules.ToArray());

            File.WriteAllText(path, "{ broken");
            (settings, problem) = AppSettings.Load(path);
            Assert.IsNotNull(problem);
            Assert.AreEqual(0, settings.DisabledModules.Count);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
