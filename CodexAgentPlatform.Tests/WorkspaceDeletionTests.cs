using System.Text.Json;
using CodexAgentPlatform.Application;
using CodexAgentPlatform.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CodexAgentPlatform.Tests;

public sealed class WorkspaceDeletionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletesUnlinkedWorkspaceByIdOnlyIfStillEmpty(bool fileAddedAfterApproval)
    {
        await using var storage = await TestStorage.CreateAsync();
        await using var db = storage.CreateDbContext();
        var agent = await db.Agents.SingleAsync(a => a.Id == "developer");
        agent.AllowedTools += $",{ToolAccess.ListWorkspaces},{ToolAccess.InspectWorkspaces},{ToolAccess.DeleteWorkspaces}";
        var chat = new Conversation { AutoApprove = true };
        db.Conversations.Add(chat);
        await db.SaveChangesAsync();
        var workspaceId = Guid.NewGuid().ToString("N");
        var directory = storage.Paths.Workspace(workspaceId);
        var operations = new Operations(storage, storage.Paths, new Vault(storage.Paths, null));
        var tools = new AgentTools(storage, new MemoryStore(storage, storage.Paths), operations, storage.Paths);
        var run = new ChatRun { AgentId = agent.Id, ConversationId = chat.Id };
        async Task<JsonElement> Read(string tool, object args) =>
            JsonSerializer.SerializeToElement(await tools.RunAsync(tool, JsonSerializer.SerializeToElement(args), run, default));

        var list = await Read("workspace_list", new { });
        var entry = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(workspaceId, entry.GetProperty("WorkspaceId").GetString());
        Assert.False(entry.GetProperty("InUse").GetBoolean());

        var inspection = await Read("workspace_inspect", new { workspaceId });
        Assert.True(inspection.GetProperty("IsEmpty").GetBoolean());
        var request = Assert.IsType<ApprovalReply>(await tools.RunAsync("workspace_request_delete",
            JsonSerializer.SerializeToElement(new { workspaceId }), run, default));
        Assert.Contains(workspaceId, request.Scope);
        Assert.Contains("Empty check passed", request.Scope);
        var status = await Read("workspace_inspect", new { approvalId = request.Id });
        Assert.Equal("Pending", status.GetProperty("Status").GetString());

        await operations.DecideAsync(request.Id, true, PlatformUser.OwnerId, default);
        if (fileAddedAfterApproval)
            await File.WriteAllTextAsync(Path.Combine(directory, "preserve.txt"), "local file");

        Assert.True(await operations.ExecuteNextAsync(default));
        status = await Read("workspace_inspect", new { approvalId = request.Id });
        Assert.Equal(fileAddedAfterApproval ? "Failed" : "Completed", status.GetProperty("Status").GetString());
        Assert.Equal(fileAddedAfterApproval, Directory.Exists(directory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiresSeparatePermissionAndManualApprovalAndRechecksActivity(bool busyBeforeExecution)
    {
        await using var storage = await TestStorage.CreateAsync();
        await using var db = storage.CreateDbContext();
        var agent = await db.Agents.SingleAsync(a => a.Id == "developer");
        var chat = new Conversation { AutoApprove = true };
        var work = new WorkItem
        {
            AgentId = agent.Id, ConversationId = chat.Id, Title = "Done",
            Workspace = Guid.NewGuid().ToString("N"), Status = WorkStatus.Completed
        };
        db.AddRange(chat, work);
        await db.SaveChangesAsync();
        var directory = storage.Paths.Workspace(work.Workspace);
        await File.WriteAllTextAsync(Path.Combine(directory, "example.txt"), "local file");
        var operations = new Operations(storage, storage.Paths, new Vault(storage.Paths, null));
        var tools = new AgentTools(storage, new MemoryStore(storage, storage.Paths), operations, storage.Paths);
        var run = new ChatRun { AgentId = agent.Id, ConversationId = chat.Id };
        Task<object?> Request() => tools.RunAsync("workspace_request_delete",
            JsonSerializer.SerializeToElement(new { workId = work.Id }), run, default);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(Request);
        agent.AllowedTools += "," + ToolAccess.DeleteWorkspaces;
        await db.SaveChangesAsync();
        var request = Assert.IsType<ApprovalReply>(await Request());
        Assert.Equal("Pending", request.Status);
        Assert.True(Directory.Exists(directory));
        await operations.DecideAsync(request.Id, true, PlatformUser.OwnerId, default);
        if (busyBeforeExecution)
        {
            db.Runs.Add(new ChatRun
            {
                AgentId = agent.Id, ConversationId = chat.Id, Workspace = work.Workspace, Status = WorkStatus.Pending
            });
            await db.SaveChangesAsync();
        }

        Assert.True(await operations.ExecuteNextAsync(default));
        var approval = await db.Approvals.AsNoTracking().SingleAsync(a => a.Id == request.Id);
        Assert.Equal(busyBeforeExecution ? "Failed" : "Completed", approval.Status);
        Assert.Equal(busyBeforeExecution, Directory.Exists(directory));
        Assert.True(await db.Work.AnyAsync(w => w.Id == work.Id));
    }
}
