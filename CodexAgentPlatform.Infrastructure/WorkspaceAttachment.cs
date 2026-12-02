using CodexAgentPlatform.Application;
using Microsoft.EntityFrameworkCore;

namespace CodexAgentPlatform.Infrastructure;

internal sealed record WorkspaceAttachment(string ResourceId, string WorkspaceId, string Directory, string SessionId)
{
    internal static async Task<(string WorkspaceId, string Directory)> ResolveAsync(PlatformDb db, PlatformPaths paths,
        ChatRun run, Agent agent, string resourceId, CancellationToken ct)
    {
        if (run.ProjectId is null || !ToolAccess.AllowsProject(agent, run.ProjectId) ||
            !ToolAccess.Has(agent, ToolAccess.AttachWorkspace) || !ToolAccess.Has(agent, "workspace") ||
            !ToolAccess.Has(agent, ToolAccess.ProjectResources))
            throw new UnauthorizedAccessException("Workspace attachment requires access to the current project and its workspaces.");

        var address = await db.Resources.AsNoTracking()
            .Where(r => r.Id == resourceId && r.ProjectId == run.ProjectId && !r.IsGlobal && r.Kind == ResourceKind.LocalWorkspace)
            .Select(r => r.Address).SingleOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("The LocalWorkspace resource was not found in the current project.");

        var directory = ResolveDirectory(paths, address, out var workspaceId)
            ?? throw new ArgumentException("The resource must reference an existing managed workspace or a directory within one.");
        await WorkspaceInventory.RequireVisibleAsync(db, paths, agent, workspaceId!, ct);
        if (!System.IO.Directory.Exists(directory))
            throw new InvalidOperationException("The registered workspace directory does not exist.");
        PlatformPaths.CheckLinks(directory);
        var active = ChatStore.Active.Append(WorkStatus.Paused).ToArray();
        if (await db.Runs.AnyAsync(r => r.Id != run.Id && r.Workspace == workspaceId && Enumerable.Contains(active, r.Status), ct))
            throw new InvalidOperationException("The workspace is already in use.");

        return (workspaceId!, directory);
    }

    internal static string? TryResolveId(PlatformPaths paths, string address)
    {
        ResolveDirectory(paths, address, out var workspaceId);
        return workspaceId;
    }

    private static string? ResolveDirectory(PlatformPaths paths, string address, out string? workspaceId)
    {
        workspaceId = null;
        if (WorkspaceInventory.IsId(address))
        {
            workspaceId = address;
            return Path.Combine(paths.Workspaces, address);
        }

        if (!Path.IsPathFullyQualified(address)) return null;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(address)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }

        var relative = Path.GetRelativePath(paths.Workspaces, full);
        var first = relative.Split(Path.DirectorySeparatorChar, 2)[0];
        if (!WorkspaceInventory.IsId(first)) return null;
        workspaceId = first;
        return full;
    }
}
