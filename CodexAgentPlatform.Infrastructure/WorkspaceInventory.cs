using CodexAgentPlatform.Application;
using Microsoft.EntityFrameworkCore;

namespace CodexAgentPlatform.Infrastructure;

internal static class WorkspaceInventory
{
    private sealed record Link(string Workspace, string? ProjectId, string? WorkId, string ConversationId, bool InUse);

    internal sealed record Entry(string WorkspaceId, string[] ProjectIds, string[] WorkIds, bool InUse);
    internal sealed record Inspection(Entry Workspace, long UserFileCount, long PlatformFileCount)
    {
        public bool IsEmpty => UserFileCount == 0;
    }

    internal static bool IsId(string? id) =>
        Guid.TryParseExact(id, "N", out var value) && id == value.ToString("N");

    internal static async Task<object> ListAsync(PlatformDb db, PlatformPaths paths, Agent agent, int offset, CancellationToken ct)
    {
        PlatformPaths.CheckLinks(paths.Workspaces);
        var links = (await LinksAsync(db, null, ct)).ToLookup(x => x.Workspace, StringComparer.Ordinal);
        var page = Directory.EnumerateDirectories(paths.Workspaces)
            .Where(directory => IsId(Path.GetFileName(directory)) &&
                !File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            .Select(directory => Path.GetFileName(directory)!)
            .Order(StringComparer.Ordinal)
            .Where(id => IsVisible(agent, links[id]))
            .Skip(offset).Take(51)
            .Select(id => Describe(id, links[id]))
            .ToArray();
        return new { items = page.Take(50).ToArray(), nextOffset = page.Length > 50 ? (int?)checked(offset + 50) : null };
    }

    internal static async Task<Inspection> InspectAsync(PlatformDb db, PlatformPaths paths, Agent agent,
        string workspaceId, CancellationToken ct)
    {
        if (!IsId(workspaceId)) throw new ArgumentException("Invalid managed workspace identifier.");
        var links = await LinksAsync(db, workspaceId, ct);
        if (!IsVisible(agent, links))
            throw new UnauthorizedAccessException("This workspace is outside the agent's project scope.");
        var directory = ExistingDirectory(paths, workspaceId);
        return await InspectDirectoryAsync(db, Describe(workspaceId, links), directory, ct);
    }

    internal static async Task<Inspection> InspectDirectoryAsync(PlatformDb db, Entry workspace, string directory,
        CancellationToken ct)
    {
        PlatformPaths.CheckLinks(directory);
        // A staged photo is disposable only when its exact path matches a stored upload.
        // Other entries under chat-images (including symlinks) may belong to the user.
        var photoRoot = Path.Combine(directory, "chat-images");
        var stagedPhotos = new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(photoRoot) && !File.GetAttributes(photoRoot).HasFlag(FileAttributes.ReparsePoint))
        {
            var conversations = (await LinksAsync(db, workspace.WorkspaceId, ct))
                .Select(x => x.ConversationId).Distinct().ToArray();
            var uploads = await (from photo in db.MessagePhotos.AsNoTracking()
                                 join message in db.Messages on photo.MessageId equals message.Id
                                 where conversations.Contains(message.ConversationId)
                                 select new { photo.Id, photo.Name, photo.ContentType }).ToListAsync(ct);
            foreach (var photo in uploads)
                stagedPhotos.Add(Path.Combine(photoRoot, photo.Id, ChatPhotos.StagedName(photo.Name, photo.ContentType)));
        }

        long userFiles = 0, platformFiles = 0;
        var directories = new Stack<string>();
        directories.Push(directory);
        while (directories.TryPop(out var next))
        {
            PlatformPaths.CheckLinks(next);
            foreach (var item in new DirectoryInfo(next).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                var attributes = item.Attributes;
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    userFiles++;
                else if (attributes.HasFlag(FileAttributes.Directory))
                    directories.Push(item.FullName);
                else if (stagedPhotos.Contains(item.FullName))
                    platformFiles++;
                else
                    userFiles++;
            }
        }
        return new(workspace, userFiles, platformFiles);
    }

    internal static string ExistingDirectory(PlatformPaths paths, string workspaceId)
    {
        if (!IsId(workspaceId)) throw new ArgumentException("Invalid managed workspace identifier.");
        var directory = Path.Combine(paths.Workspaces, workspaceId);
        if (!Directory.Exists(directory))
            throw new InvalidOperationException("The workspace directory does not exist.");
        PlatformPaths.CheckLinks(directory);
        return directory;
    }

    private static bool IsVisible(Agent agent, IEnumerable<Link> links) =>
        links.All(link => ToolAccess.AllowsProject(agent, link.ProjectId));

    private static Entry Describe(string id, IEnumerable<Link> links) =>
        new(id, links.Select(x => x.ProjectId).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToArray(),
            links.Select(x => x.WorkId).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToArray(),
            links.Any(x => x.InUse));

    private static async Task<List<Link>> LinksAsync(PlatformDb db, string? workspaceId, CancellationToken ct)
    {
        var work = db.Work.AsNoTracking().Where(w => workspaceId == null || w.Workspace == workspaceId);
        var runs = db.Runs.AsNoTracking().Where(r => r.Workspace != null && (workspaceId == null || r.Workspace == workspaceId));
        var finished = new[] { WorkStatus.Completed, WorkStatus.Cancelled, WorkStatus.Failed, WorkStatus.Interrupted };
        var busyRuns = ChatStore.Active.Append(WorkStatus.Paused).ToArray();
        var now = DateTime.UtcNow;
        var outstanding = db.Approvals.Where(a => a.Kind != WorkspaceDeletion.Kind &&
            (a.Status == "Executing" || ((a.Status == "Pending" || a.Status == "Approved") && a.ExpiresAtUtc > now)));
        var workLinks = await work.Select(w => new Link(w.Workspace, w.ProjectId, w.Id, w.ConversationId,
            !finished.Contains(w.Status) || outstanding.Any(a => a.ConversationId == w.ConversationId))).ToListAsync(ct);
        var runLinks = await runs.Select(r => new
        {
            Workspace = r.Workspace!, r.ProjectId, r.WorkId, r.ConversationId,
            InUse = busyRuns.Contains(r.Status) || outstanding.Any(a => a.ConversationId == r.ConversationId)
        }).Distinct().ToListAsync(ct);
        workLinks.AddRange(runLinks.Select(r => new Link(r.Workspace, r.ProjectId, r.WorkId, r.ConversationId, r.InUse)));
        return workLinks;
    }
}
