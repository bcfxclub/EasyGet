using System.Xml.Linq;
using EasyGet.Models;
using EasyGet.Services;
using EasyGet.Services.Agent;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EasyGet.Tests;

public sealed class ArchitectureTests
{
    public static TheoryData<Type, string, string[]> Modules => new()
    {
        { typeof(DownloadTask), "EasyGet.Core", [] },
        { typeof(DownloadQueue), "EasyGet.Application", ["EasyGet.Core"] },
        { typeof(AgentHost), "EasyGet.Agent", ["EasyGet.Core", "EasyGet.Application"] },
        { typeof(HistoryService), "EasyGet.Infrastructure", ["EasyGet.Core", "EasyGet.Application"] },
        { typeof(App), "EasyGet", ["EasyGet.Core", "EasyGet.Application", "EasyGet.Infrastructure", "EasyGet.Agent"] }
    };

    [Theory]
    [MemberData(nameof(Modules))]
    public void ProjectAndCompiledDependenciesPointInwards(Type entry, string name, string[] allowed)
    {
        var assembly = entry.Assembly;
        Assert.Equal(name, assembly.GetName().Name);
        var path = name switch
        {
            "EasyGet" => "EasyGet.csproj",
            "EasyGet.Agent" => Path.Combine("agent", "src", name, $"{name}.csproj"),
            _ => Path.Combine("src", name, $"{name}.csproj")
        };
        var project = XDocument.Load(TestRepositoryPaths.GetRootPath(path));
        var dependencies = project.Descendants("ProjectReference")
            .Select(reference => Path.GetFileNameWithoutExtension(reference.Attribute("Include")!.Value))
            .ToArray();
        Assert.Equal(allowed.Order(), dependencies.Order());

        var referenced = assembly.GetReferencedAssemblies().Select(reference => reference.Name!).ToArray();
        Assert.All(referenced.Where(reference => reference.StartsWith("EasyGet", StringComparison.Ordinal)),
            reference => Assert.Contains(reference, allowed));
        if (name != "EasyGet")
        {
            Assert.DoesNotContain(referenced, reference =>
                reference is "PresentationFramework" or "PresentationCore" or "WindowsBase"
                    || reference.StartsWith("Microsoft.Web.WebView2", StringComparison.Ordinal));
        }
        if (name is "EasyGet.Core" or "EasyGet.Application" or "EasyGet.Agent")
        {
            Assert.DoesNotContain(referenced, reference =>
                reference is "WTelegramClient" or "Microsoft.Data.Sqlite" or "System.Security.Cryptography.ProtectedData");
        }
    }

    [Fact]
    public void StandaloneAgentHasNoDesktopProjectOrWindowsDesktopFrameworkReference()
    {
        var root = TestRepositoryPaths.GetRootPath(Path.Combine("agent", "src", "EasyGet.Agent.Cli"));
        var project = XDocument.Load(Path.Combine(root, "EasyGet.Agent.Cli.csproj"));
        Assert.Equal("Exe", project.Descendants("OutputType").Single().Value);
        Assert.Equal("easyget-agent", project.Descendants("AssemblyName").Single().Value);
        Assert.DoesNotContain(project.Descendants(), node => node.Name.LocalName is "UseWPF" or "UseWindowsForms");
        Assert.Empty(project.Descendants("FrameworkReference"));
        var projects = project.Descendants("ProjectReference")
            .Select(element => Path.GetFileNameWithoutExtension(element.Attribute("Include")!.Value)).Order();
        Assert.Equal(["EasyGet.Agent", "EasyGet.Infrastructure"], projects);
    }

    [Fact]
    public void DesktopGraphResolvesSharedDownloadAndCollectionServicesWithIsolatedStorage()
    {
        using var folder = new TestDirectory();
        var services = DesktopServices.Create();
        services.AddSingleton(_ => new ConfigService(folder.Path("config")));
        services.AddSingleton(_ => new HistoryService(folder.Path("history.db")));
        services.AddSingleton(_ => new TaskQueuePersistenceService(folder.Path("queue.json")));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });

        Assert.Same(provider.GetRequiredService<ConfigService>(), provider.GetRequiredService<IAppSettings>());
        Assert.Same(provider.GetRequiredService<IMediaDownloadProvider>(), provider.GetRequiredService<ICollectionPlaylistClient>());
        Assert.IsType<DownloadManager>(provider.GetRequiredService<DownloadQueue>());
        Assert.NotNull(provider.GetRequiredService<CollectionRefreshCoordinator>());
        Assert.NotNull(provider.GetRequiredService<FirstRunReadinessService>());
    }

    [Fact]
    public void ApplicationResourcesHaveStablePackUris()
    {
        using var stream = typeof(App).Assembly.GetManifestResourceStream("EasyGet.g.resources");
        Assert.NotNull(stream);
        using var resources = new System.Resources.ResourceReader(stream!);
        var names = resources.Cast<System.Collections.DictionaryEntry>().Select(entry => (string)entry.Key).ToArray();
        foreach (var key in new[] { "app.baml", "mainwindow.baml", "themes/generic.baml", "assets/app.png",
                     "views/downloadview.baml", "views/batchdownloadview.baml", "views/historyview.baml",
                     "views/settingsview.baml", "views/managedloginwindow.baml" })
            Assert.Contains(key, names);
    }

    [Fact]
    public void DesktopProvidesExactlyTheSupportedThemeKeys()
        => Assert.Equal(Enum.GetNames<ThemeKey>().Order(), ThemeManager.Palettes.Select(p => p.Name).Order());

    [Fact]
    public async Task InvalidAgentInputCannotConstructPlatformServicesOrAccessUserState()
    {
        using var input = new StringReader("""{"command":"download","urls":["file:///invalid"]}""");
        using var output = new MemoryStream();
        var calls = 0;
        var result = await AgentHost.RunAsync(["--agent"], input, output, (_, _) =>
        {
            calls++;
            throw new InvalidOperationException();
        });
        Assert.Equal(0, calls);
        Assert.Equal(2, result);
        Assert.Contains("invalid_request", System.Text.Encoding.UTF8.GetString(output.ToArray()));
    }
}
