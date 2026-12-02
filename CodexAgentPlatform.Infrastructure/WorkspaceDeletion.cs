using System.Text.Json;
using CodexAgentPlatform.Application;
using Microsoft.EntityFrameworkCore;

namespace CodexAgentPlatform.Infrastructure;

internal static class WorkspaceDeletion
{
    internal const string Kind = "DeleteWorkspace";
    private sealed record Target(string? WorkId, string Workspace, string? ProjectId, DateTime WorkUpdatedAtUtc,
        WorkspaceInventory.Entry? EmptyWorkspace = null);

    internal static async Task<ApprovalReply> RequestAsync(
        PlatformDb db, PlatformPaths paths, ChatRun caller, Agent agent, string? workId, string? workspaceId,
        CancellationToken ct)
    {
        if ((workId is null) == (workspaceId is null))
            throw new ArgumentException("Supply exactly one of workspaceId and workId.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        Target target;
        WorkspaceInventory.Inspection inspection;
        if (workId is not null)
        {
            var work = await db.Work.AsNoTracking().SingleOrDefaultAsync(w => w.Id == workId &&
                w.AgentId == caller.AgentId && w.ProjectId == caller.ProjectId, ct)
                ?? throw new InvalidOperationException("Choose one of your completed work items in the current project.");
            target = new Target(work.Id, work.Workspace, work.ProjectId, work.UpdatedAtUtc);
            await ValidateAsync(db, work, target, caller.AgentId, ct);
            inspection = await WorkspaceInventory.InspectAsync(db, paths, agent, work.Workspace, ct);
        }
        else
        {
            inspection = await WorkspaceInventory.InspectAsync(db, paths, agent, workspaceId!, ct);
            RequireEmptyAndIdle(inspection);
            target = new Target(null, workspaceId!, null, default, inspection.Workspace);
        }

        var payload = JsonSerializer.Serialize(target);
        var now = DateTime.UtcNow;
        var approval = await db.Approvals.FirstOrDefaultAsync(a => a.Kind == Kind && a.Payload == payload &&
            a.AgentId == caller.AgentId && a.ConversationId == caller.ConversationId &&
            (a.Status == "Executing" || ((a.Status == "Pending" || a.Status == "Approved") && a.ExpiresAtUtc > now)), ct);
        if (approval is null)
        {
            approval = new Approval
            {
                Kind = Kind, Payload = payload, AgentId = caller.AgentId, ConversationId = caller.ConversationId,
                Scope = $"Workspace {target.Workspace} · Projects {DisplayIds(inspection.Workspace.ProjectIds)} · " +
                    $"Work items {DisplayIds(inspection.Workspace.WorkIds)} · " +
                    $"Empty check {(inspection.IsEmpty ? "passed" : "failed")} ({inspection.UserFileCount} user files, " +
                    $"{inspection.PlatformFileCount} platform files). Chat and work history are retained."
            };
            db.Approvals.Add(approval);
            db.Events.Add(new Activity { AgentId = caller.AgentId, ConversationId = caller.ConversationId,
                ProjectId = inspection.Workspace.ProjectIds.Length == 1 ? inspection.Workspace.ProjectIds[0] : null,
                WorkId = inspection.Workspace.WorkIds.Length == 1 ? inspection.Workspace.WorkIds[0] : null,
                Kind = "ApprovalRequested", Detail = approval.Scope });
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
        var target = ReadTarget(approval);
        RequireProjectAccess(agent, target);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        WorkspaceInventory.Inspection? inspection = null;
        if (target.EmptyWorkspace is { } snapshot)
        {
            inspection = await WorkspaceInventory.InspectAsync(db, paths, agent, target.Workspace, ct);
            RequireEmptyAndIdle(inspection);
            if (!snapshot.ProjectIds.SequenceEqual(inspection.Workspace.ProjectIds) ||
                !snapshot.WorkIds.SequenceEqual(inspection.Workspace.WorkIds))
                throw new InvalidOperationException("The workspace links changed after approval. Request a new deletion.");
        }
        else
        {
            var work = await db.Work.AsNoTracking().SingleOrDefaultAsync(w => w.Id == target.WorkId, ct)
                ?? throw new InvalidOperationException("The associated work item no longer exists.");
            await ValidateAsync(db, work, target, agent.Id, ct);
        }

        var directory = WorkspaceInventory.ExistingDirectory(paths, target.Workspace);
        var detached = Path.Combine(paths.Workspaces, $".deleted-workspace-{approval.Id}");
        Directory.Move(directory, detached);
        try
        {
            if (inspection is not null)
                RequireEmptyAndIdle(await WorkspaceInventory.InspectDirectoryAsync(db, inspection.Workspace, detached, ct));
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

    internal static async Task<object> ReadResultAsync(PlatformDb db, ChatRun run, Agent agent, string id, CancellationToken ct)
    {
        var approval = await db.Approvals.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id && a.Kind == Kind &&
            a.AgentId == run.AgentId && a.ConversationId == run.ConversationId, ct)
            ?? throw new UnauthorizedAccessException("This workspace deletion is not available in this conversation.");
        var target = ReadTarget(approval);
        RequireProjectAccess(agent, target);
        var status = (approval.Status is "Pending" or "Approved") && approval.ExpiresAtUtc <= DateTime.UtcNow
            ? "Expired" : approval.Status;
        return new { approval.Id, WorkspaceId = target.Workspace, Status = status, approval.Result, approval.ExpiresAtUtc };
    }

    private static Target ReadTarget(Approval approval) => JsonSerializer.Deserialize<Target>(approval.Payload)
        ?? throw new InvalidOperationException("Invalid workspace approval.");

    private static void RequireProjectAccess(Agent agent, Target target)
    {
        if (!ToolAccess.AllowsProject(agent, target.ProjectId) ||
            target.EmptyWorkspace?.ProjectIds.Any(id => !ToolAccess.AllowsProject(agent, id)) == true)
            throw new UnauthorizedAccessException("The requesting agent no longer has access to this project.");
    }

    private static string DisplayIds(string[] ids) => ids.Length == 0 ? "none" : string.Join(", ", ids);

    private static void RequireEmptyAndIdle(WorkspaceInventory.Inspection inspection)
    {
        if (inspection.Workspace.InUse)
            throw new InvalidOperationException("The workspace is still in use.");
        if (!inspection.IsEmpty)
            throw new InvalidOperationException($"The workspace contains {inspection.UserFileCount} user files.");
    }

    private static async Task ValidateAsync(PlatformDb db, WorkItem work, Target target, string agentId, CancellationToken ct)
    {
        if (work.AgentId != agentId || work.ProjectId != target.ProjectId || work.Workspace != target.Workspace ||
            work.UpdatedAtUtc != target.WorkUpdatedAtUtc ||
            work.Status is not (WorkStatus.Completed or WorkStatus.Cancelled or WorkStatus.Failed or WorkStatus.Interrupted))
            throw new InvalidOperationException("The workspace must belong to a finished work item owned by the requesting agent.");
        if (!WorkspaceInventory.IsId(target.Workspace))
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
}
