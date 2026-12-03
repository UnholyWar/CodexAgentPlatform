using System.Text.Json;
using CodexAgentPlatform.Application;
using CodexAgentPlatform.Infrastructure;
using Xunit;

namespace CodexAgentPlatform.Tests;

public sealed class ProductionToolPermissionTests
{
    [Theory]
    [InlineData("workspace.inventory", true, true)]
    [InlineData("workspace.list", true, false)]
    [InlineData("workspace.inspect", false, true)]
    public void WorkspaceInventoryPreservesLegacyScope(string permissions, bool list, bool inspect)
    {
        var tools = ToolNames(permissions);
        Assert.Equal(list, tools.Contains("workspace_list"));
        Assert.Equal(inspect, tools.Contains("workspace_inspect"));
        Assert.DoesNotContain("workspace_request_delete", tools);
    }

    [Theory]
    [InlineData("workspace,packages", true, false)]
    [InlineData("workspace,media.generate", false, true)]
    [InlineData("workspace", false, false)]
    [InlineData("packages,media.generate", false, false)]
    public void ProductionToolsRequireTheirCategoryAndWorkspace(string permissions, bool install, bool audio)
    {
        var tools = ToolNames(permissions);
        Assert.Equal(install, tools.Contains("npm_install"));
        Assert.Equal(audio, tools.Contains("audio_synthesize"));
    }

    [Fact]
    public async Task NpmPublicationSupportsFirstInstallAndReinstallAndRejectsDanglingLinks()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var storage = await TestStorage.CreateAsync();
        var operations = new Operations(storage, storage.Paths, new Vault(storage.Paths, null));
        var directory = storage.Paths.Workspace(Guid.NewGuid().ToString("N"));
        var installed = Directory.CreateDirectory(Path.Combine(storage.Paths.Data, "node_modules")).FullName;
        var target = Path.Combine(directory, "node_modules");
        var file = Path.Combine(installed, "package.txt");
        foreach (var version in new[] { "first", "second" })
        {
            await File.WriteAllTextAsync(file, version);
            await operations.PublishNodeModulesAsync(directory, installed, default);
            Assert.Equal(version, await File.ReadAllTextAsync(Path.Combine(target, "package.txt")));
        }

        Directory.Delete(target, recursive: true);
        Directory.CreateSymbolicLink(target, "missing");
        await Assert.ThrowsAsync<IOException>(() => operations.PublishNodeModulesAsync(directory, installed, default));
        Assert.Equal("missing", new DirectoryInfo(target).LinkTarget);
    }

    private static string?[] ToolNames(string permissions) => AgentTools.Describe(new Agent { AllowedTools = permissions })
        .Select(tool => JsonSerializer.SerializeToElement(tool).GetProperty("name").GetString()).ToArray();
}
