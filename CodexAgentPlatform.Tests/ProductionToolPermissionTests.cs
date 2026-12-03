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

    private static string?[] ToolNames(string permissions) => AgentTools.Describe(new Agent { AllowedTools = permissions })
        .Select(tool => JsonSerializer.SerializeToElement(tool).GetProperty("name").GetString()).ToArray();
}
