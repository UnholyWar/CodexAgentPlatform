using CodexAgentPlatform.Application;
using Microsoft.EntityFrameworkCore;

namespace CodexAgentPlatform.Infrastructure;

public static class AgentDeletion
{
    public static async Task<bool> DeleteAsync(PlatformDb db, PlatformPaths paths, string agentId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var agent = await db.Agents.SingleOrDefaultAsync(x => x.Id == agentId, ct)
            ?? throw new InvalidOperationException("This agent no longer exists.");

        var active = ChatStore.Active.Append(WorkStatus.Paused).ToArray();
        var now = DateTime.UtcNow;
        if (await db.Runs.AnyAsync(r => r.AgentId == agentId && active.Contains(r.Status), ct) ||
            await db.Approvals.AnyAsync(a => a.AgentId == agentId &&
                (a.Status == "Executing" || ((a.Status == "Pending" || a.Status == "Approved") && a.ExpiresAtUtc > now)), ct))
            throw new InvalidOperationException("Finish the agent's active sessions and approvals before deleting it.");

        var notes = db.Notes.Where(n => n.AgentId == agentId && n.ProjectId == null);
        var revisions = db.Revisions.Where(r => notes.Any(n => n.Id == r.NoteId));
        var revisionNames = await revisions.Select(r => r.Path).Distinct().ToListAsync(ct);
        var files = revisionNames.Select(name => MemoryStore.RevisionPath(paths, name)).ToList();
        var agentDirectory = WorkspaceMemory.AgentDirectory(paths, agentId);
        if (Directory.Exists(agentDirectory))
        {
            PlatformPaths.CheckLinks(agentDirectory);
            files.Add(Path.Combine(agentDirectory, "identity.md"));
        }

        await revisions.ExecuteDeleteAsync(ct);
        await notes.ExecuteDeleteAsync(ct);
        await db.Threads.Where(t => t.AgentId == agentId).ExecuteDeleteAsync(ct);
        await db.Runs.Where(r => r.AgentId == agentId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.ThreadId, (string?)null).SetProperty(r => r.TurnId, (string?)null), ct);
        await db.Work.Where(w => w.AgentId == agentId).ExecuteUpdateAsync(s => s
            .SetProperty(w => w.CodexThreadId, (string?)null), ct);
        await db.Work.Where(w => w.AgentId == agentId && active.Contains(w.Status)).ExecuteUpdateAsync(s => s
            .SetProperty(w => w.Status, WorkStatus.Cancelled)
            .SetProperty(w => w.CompletedAtUtc, now)
            .SetProperty(w => w.UpdatedAtUtc, now), ct);
        await db.Conversations.Where(c => c.CoordinatorAgentId == agentId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.CoordinatorAgentId, (string?)null), ct);
        db.Agents.Remove(agent);
        db.Events.Add(new Activity { AgentId = agentId, Kind = "AgentDeleted", Detail = agent.Name });
        await db.SaveChangesAsync(ct);

        var staged = new List<(string Original, string Staged)>();
        try
        {
            foreach (var file in files)
            {
                if (!File.Exists(file)) continue;
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Symbolic links are not allowed in agent context files.");
                var pending = file + $".{Guid.NewGuid():N}.delete";
                File.Move(file, pending);
                staged.Add((file, pending));
            }
            await transaction.CommitAsync(ct);
        }
        catch
        {
            foreach (var (original, pending) in staged)
                File.Move(pending, original);
            throw;
        }

        var allFilesDeleted = true;
        foreach (var (_, pending) in staged)
        {
            try { File.Delete(pending); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { allFilesDeleted = false; }
        }
        return allFilesDeleted;
    }
}
