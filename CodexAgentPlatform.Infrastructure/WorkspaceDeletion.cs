using System.Text.Json;
using CodexAgentPlatform.Application;
using Microsoft.EntityFrameworkCore;

namespace CodexAgentPlatform.Infrastructure;

internal static class WorkspaceDeletion
{
    internal const string Kind = "DeleteWorkspace";
    private sealed record Target(string WorkId, string Workspace, string? ProjectId, DateTime WorkUpdatedAtUtc);

    internal static async Task<ApprovalReply> RequestAsync(
        PlatformDb db, PlatformPaths paths, ChatRun caller, string workId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var work = await db.Work.AsNoTracking().SingleOrDefaultAsync(w => w.Id == workId &&
            w.AgentId == caller.AgentId && w.ProjectId == caller.ProjectId, ct)
            ?? throw new InvalidOperationException("Choose one of your completed work items in the current project.");
        var target = new Target(work.Id, work.Workspace, work.ProjectId, work.UpdatedAtUtc);
        await ValidateAsync(db, work, target, caller.AgentId, ct);
        ExistingDirectory(paths, target.Workspace);
        var payload = JsonSerializer.Serialize(target);
        var now = DateTime.UtcNow;
        var approval = await db.Approvals.FirstOrDefaultAsync(a => a.Kind == Kind && a.Payload == payload &&
            a.AgentId == caller.AgentId && a.ConversationId == caller.ConversationId &&
            a.Status == "Pending" && a.ExpiresAtUtc > now, ct);
        if (approval is null)
        {
            approval = new Approval
            {
                Kind = Kind, Payload = payload, AgentId = caller.AgentId, ConversationId = caller.ConversationId,
                Scope = $"Permanently delete local files for “{work.Title}” (workspace {target.Workspace}). Chat and work history are retained."
            };
            db.Approvals.Add(approval);
            db.Events.Add(new Activity { AgentId = caller.AgentId, ConversationId = caller.ConversationId,
                ProjectId = work.ProjectId, WorkId = work.Id, Kind = "ApprovalRequested", Detail = approval.Scope });
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(approval.Id, approval.Scope, approval.Status, approval.ExpiresAtUtc);
    }

    internal static async Task<string> ExecuteAsync(
        PlatformDb db, PlatformPaths paths, Approval approval, Agent agent, CancellationToken ct)
    {
        if (approval.DecidedBy != PlatformUser.OwnerId || !ToolAccess.Has(agent, ToolAccess.DeleteWorkspaces))
            throw new InvalidOperationException("Workspace deletion requires manual owner approval and the delete workspace permission.");
        var target = JsonSerializer.Deserialize<Target>(approval.Payload)
            ?? throw new InvalidOperationException("Invalid workspace approval.");
        if (!ToolAccess.AllowsProject(agent, target.ProjectId))
            throw new InvalidOperationException("The requesting agent no longer has access to this project.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var work = await db.Work.AsNoTracking().SingleOrDefaultAsync(w => w.Id == target.WorkId, ct)
            ?? throw new InvalidOperationException("The associated work item no longer exists.");
        await ValidateAsync(db, work, target, agent.Id, ct);
        var directory = ExistingDirectory(paths, target.Workspace);
        var detached = Path.Combine(paths.Workspaces, $".deleted-workspace-{approval.Id}");
        Directory.Move(directory, detached);
        try
        {
            await db.Threads.Where(t => t.Workspace.StartsWith(target.Workspace + ":")).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            Directory.Move(detached, directory);
            throw;
        }
        try { Directory.Delete(detached, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"The workspace was detached, but some files remain in {Path.GetFileName(detached)}.", ex);
        }
        return $"Workspace {target.Workspace} deleted. Chat and work history retained.";
    }

    private static async Task ValidateAsync(PlatformDb db, WorkItem work, Target target, string agentId, CancellationToken ct)
    {
        if (work.AgentId != agentId || work.ProjectId != target.ProjectId || work.Workspace != target.Workspace ||
            work.UpdatedAtUtc != target.WorkUpdatedAtUtc ||
            work.Status is not (WorkStatus.Completed or WorkStatus.Cancelled or WorkStatus.Failed or WorkStatus.Interrupted))
            throw new InvalidOperationException("The workspace must belong to a finished work item owned by the requesting agent.");
        if (!Guid.TryParseExact(target.Workspace, "N", out _))
            throw new InvalidOperationException("Invalid managed workspace identifier.");
        if (await db.Work.AnyAsync(w => w.Workspace == target.Workspace && w.Id != work.Id, ct) ||
            await db.Runs.AnyAsync(r => r.Workspace == target.Workspace &&
                (r.AgentId != agentId || r.ProjectId != target.ProjectId ||
                 r.Status == WorkStatus.Paused || Enumerable.Contains(ChatStore.Active, r.Status)), ct))
            throw new InvalidOperationException("The workspace is shared or still in use.");
        if (await db.Approvals.AnyAsync(a => a.Kind != Kind && a.ConversationId == work.ConversationId &&
                (a.Status == "Executing" || ((a.Status == "Pending" || a.Status == "Approved") &&
                    a.ExpiresAtUtc > DateTime.UtcNow)), ct))
            throw new InvalidOperationException("Resolve outstanding operations in the workspace conversation before deleting.");
    }

    private static string ExistingDirectory(PlatformPaths paths, string workspace)
    {
        var directory = Path.Combine(paths.Workspaces, workspace);
        if (!Directory.Exists(directory))
            throw new InvalidOperationException("The workspace directory does not exist.");
        PlatformPaths.CheckLinks(directory);
        return directory;
    }
}
