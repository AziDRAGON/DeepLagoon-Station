#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using Content.Client.UserInterface.Systems.Chat.Controls;
using Moq;
using NUnit.Framework;
using Robust.Shared.ContentPack;
using Robust.Shared.Log;

namespace Content.Tests.Client;

[TestFixture]
public sealed class ClientSandboxTest
{
    private const string CheckerTypeName = "Robust.Shared.ContentPack.AssemblyTypeChecker";

    [TestCase(false)]
    [TestCase(true)]
    public void ClientModulesPassEngineTypeChecks(bool shared) => CheckModule(shared);

    [TestCase("Content.Shared")]
    [TestCase("Content.Client")]
    [TestCase("Content.Shared.Database")]
    public void ClientModulePassesInstalledLauncherEngineTypeChecks(string moduleName)
    {
        var engineDirectory = Environment.GetEnvironmentVariable("SS14_LAUNCHER_ENGINE_DIR");
        if (string.IsNullOrEmpty(engineDirectory))
            Assert.Ignore("Set SS14_LAUNCHER_ENGINE_DIR to test against the installed launcher's engine DLLs.");

        engineDirectory = Path.GetFullPath(engineDirectory!);
        Assert.That(File.Exists(Path.Combine(engineDirectory, "Robust.Client.dll")), Is.True,
            $"Installed client engine missing in {engineDirectory}.");

        var moduleDirectory = ModuleDirectory ?? AppContext.BaseDirectory;
        var modulePath = Path.Combine(moduleDirectory, moduleName + ".dll");
        Assert.That(File.Exists(modulePath), Is.True, $"Client module missing at {modulePath}.");
        var enginePath = Path.Combine(engineDirectory, "Robust.Shared.dll");
        TestContext.Out.WriteLine($"Checking {modulePath} with {AssemblyName.GetAssemblyName(enginePath)} from {enginePath}.");
        var logPath = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"sandbox-{Guid.NewGuid():N}.log");
        // A collectible load context can remain visible after Unload. RobustUnitTest
        // requires a single Robust.Shared in the entire test host, even during setup.
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                typeof(ClientSandboxTest).Assembly.Location,
                "--check-client-sandbox",
                engineDirectory,
                modulePath,
                logPath,
            },
        };

        try
        {
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Failed to start sandbox check.");
            var errors = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(120_000))
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit();
                Assert.Fail($"Timed out checking {modulePath}.");
            }

            Assert.That(child.ExitCode, Is.Zero, $"{moduleName} failed the installed engine sandbox. {errors.GetAwaiter().GetResult()}");
        }
        finally
        {
            if (File.Exists(logPath))
            {
                TestContext.Out.Write(File.ReadAllText(logPath));
                File.Delete(logPath);
            }
        }
    }

    // Only used by the child process above. Normal tests run through the NUnit adapter.
    public static int Main(string[] args)
    {
        if (args is not ["--check-client-sandbox", var engineDirectory, var modulePath, var logPath])
            return 2;

        try
        {
            var context = new InstalledEngineContext(engineDirectory);
            var engine = context.LoadFromAssemblyPath(Path.Combine(engineDirectory, "Robust.Shared.dll"));
            var moduleDirectory = Path.GetDirectoryName(modulePath)!;
            var accepted = CheckInstalledModule(engine, modulePath, logPath,
                name => OpenVerificationDependency(engineDirectory, moduleDirectory, name));
            return accepted ? 0 : 1;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 2;
        }
    }

    private static bool CheckInstalledModule(Assembly engine, string modulePath, string logPath,
        Func<string, Stream?> dependencyLoader)
    {
        var logType = engine.GetType("Robust.Shared.Log.LogManager", true)!;
        using var log = (IDisposable) Activator.CreateInstance(logType)!;
        var root = logType.GetProperty("RootSawmill")!.GetValue(log);
        var handler = Activator.CreateInstance(engine.GetType("Robust.Shared.Log.FileLogHandler", true)!, logPath);
        var sawmillType = engine.GetType("Robust.Shared.Log.ISawmill", true)!;
        sawmillType.GetMethod("AddHandler")!.Invoke(root, [handler]);
        var sawmill = logType.GetMethod("GetSawmill")!.Invoke(log, ["res.typecheck"]);
        var type = engine.GetType(CheckerTypeName, true)!;
        var constructor = type.GetConstructor([sawmillType]);
        object checker;
        if (constructor != null)
        {
            checker = constructor.Invoke([sawmill]);
        }
        else
        {
            // 299.1.0 also requires an engine resource manager for its VFS fallback.
            var resources = Activator.CreateInstance(engine.GetType("Robust.Shared.ContentPack.ResourceManager", true)!, true);
            checker = Activator.CreateInstance(type, resources, sawmill)!;
        }
        type.GetProperty("VerifyIL")!.SetValue(checker, true);
        type.GetProperty("DisableTypeCheck")!.SetValue(checker, false);
        type.GetProperty("ExtraRobustLoader")!.SetValue(checker, dependencyLoader);
        return CheckAssembly(type, checker, modulePath);
    }

    private static Stream? OpenVerificationDependency(string engineDirectory, string moduleDirectory, string name)
    {
        var installed = Path.Combine(engineDirectory, name);
        if (File.Exists(installed))
            return File.OpenRead(installed);

        // The launcher loads WebView as a separate signed module.
        if (name is "Robust.Client.WebView.dll" or "SpaceWizards.CefGlue.dll")
        {
            var module = Path.Combine(moduleDirectory, name);
            if (!File.Exists(module))
                module = Path.Combine(AppContext.BaseDirectory, name);
            return File.Exists(module) ? File.OpenRead(module) : null;
        }

        // Resolve game dependencies from the selected output and leave core engine
        // and framework resolution to the installed checker.
        if (!name.StartsWith("Content.", StringComparison.Ordinal))
            return null;

        var content = Path.Combine(moduleDirectory, name);
        return File.Exists(content) ? File.OpenRead(content) : null;
    }

    private static string? ModuleDirectory
    {
        get
        {
            var path = Environment.GetEnvironmentVariable("SS14_CLIENT_MODULE_DIR");
            return string.IsNullOrEmpty(path) ? null : Path.GetFullPath(path);
        }
    }

    private static bool CheckAssembly(Type type, object checker, string file)
    {
        using var assembly = File.OpenRead(file);
        return (bool) type.GetMethod("CheckAssembly", [typeof(Stream)])!.Invoke(checker, [assembly])!;
    }

    private static void CheckModule(bool shared)
    {
        using var log = new LogManager();
        var handler = new Mock<ILogHandler>();
        log.RootSawmill.AddHandler(handler.Object);
        var resources = new Mock<IResourceManager>();
        resources.Setup(r => r.ContentFileRead(It.IsAny<Robust.Shared.Utility.ResPath>()))
            .Throws<FileNotFoundException>();
        var type = typeof(IModLoader).Assembly.GetType(CheckerTypeName, true)!;
        var checker = Activator.CreateInstance(type, resources.Object, log.GetSawmill("res.typecheck"))!;
        var module = shared ? typeof(Content.Shared.Preferences.HumanoidCharacterProfile).Assembly : typeof(ChatTabsSettings).Assembly;
        // An isolated build avoids another local build replacing the DLLs under test.
        var moduleDirectory = ModuleDirectory;
        var modulePath = moduleDirectory == null ? module.Location : Path.Combine(moduleDirectory, module.GetName().Name + ".dll");
        type.GetField("EngineModuleDirectories")!.SetValue(checker, moduleDirectory == null
            ? new[] { AppContext.BaseDirectory } : new[] { moduleDirectory, AppContext.BaseDirectory });
        var result = CheckAssembly(type, checker, modulePath);
        foreach (var invocation in handler.Invocations)
            TestContext.Out.WriteLine($"{invocation.Arguments[0]}: {invocation.Arguments[1].GetType().GetMethod("RenderMessage", new[] { typeof(IFormatProvider) })!.Invoke(invocation.Arguments[1], new object?[] { null })}");
        Assert.That(result, Is.True, $"{module.GetName().Name} must pass the engine sandbox as well as the compiler.");
    }

    private sealed class InstalledEngineContext(string directory) : AssemblyLoadContext(isCollectible: false)
    {
        private static readonly string FrameworkDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;

        protected override Assembly? Load(AssemblyName name)
        {
            var file = name.Name + ".dll";
            var installed = Path.Combine(directory, file);
            if (File.Exists(installed))
                return LoadFromAssemblyPath(installed);

            if (File.Exists(Path.Combine(FrameworkDirectory, file)))
                return null;

            throw new FileNotFoundException($"The installed engine is missing {name} in {directory}.", installed);
        }
    }
}
