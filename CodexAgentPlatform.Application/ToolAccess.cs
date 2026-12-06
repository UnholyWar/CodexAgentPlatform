namespace CodexAgentPlatform.Application;

public static class ToolAccess
{
    public const string AttachWorkspace = "workspace.attach";
    public const string ListWorkspaces = "workspace.list";
    public const string InspectWorkspaces = "workspace.inspect";
    public const string WorkspaceInventory = "workspace.inventory";
    public const string Packages = "packages";
    public const string AwsRead = "aws.read";
    public const string GenerateMedia = "media.generate";
    public const string DeleteWorkspaces = "workspace.delete";
    public const string CreateProjects = "projects.create";
    public const string ProjectResources = "resources";
    public const string GlobalResources = "resources.global";
    public const string CreateResources = "resources.create";
    public const string CreateGitHubRepositories = "github.repositories.create";

    public static IReadOnlyDictionary<string, string> Permissions { get; } = new Dictionary<string, string>
    {
        ["memory"] = "Memory", [ProjectResources] = "Project resources", [GlobalResources] = "Global resources",
        [CreateResources] = "Create resources", [AwsRead] = "Read AWS infrastructure and logs", [CreateGitHubRepositories] = "Create GitHub repositories",
        [WorkspaceInventory] = "List and inspect workspaces", [Packages] = "Install project packages", [GenerateMedia] = "Media generation",
        ["workspace"] = "Workspace and terminal", [AttachWorkspace] = "Attach registered workspaces", [ListWorkspaces] = "List managed workspaces",
        [InspectWorkspaces] = "Inspect workspace file metadata", [DeleteWorkspaces] = "Delete managed workspaces",
        ["git"] = "Git", ["ssh"] = "SSH", ["delegate"] = "Delegation", [CreateProjects] = "Create projects"
    }.AsReadOnly();

    public static bool IsLegacyInventoryPermission(string permission) =>
        permission is ListWorkspaces or InspectWorkspaces;

    public static IEnumerable<KeyValuePair<string, string>> GrantablePermissions =>
        Permissions.Where(permission => !IsLegacyInventoryPermission(permission.Key));

    public static bool Has(Agent agent, string permission) => !agent.Archived &&
        Split(agent.AllowedTools).Contains(permission, StringComparer.Ordinal);

    public static bool HasResourcePermission(Agent agent) => Has(agent, ProjectResources) || Has(agent, GlobalResources);

    public static bool AllowsProject(Agent agent, string? project) => !agent.Archived &&
        (project is null || Split(agent.AllowedProjects).Contains(project, StringComparer.Ordinal));

    public static string[] Split(string? list) =>
        (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string ApplySelectionChanges(string current, string original, IReadOnlySet<string> selected)
    {
        var originalValues = Split(original);
        var result = Split(current).ToHashSet(StringComparer.Ordinal);
        result.ExceptWith(originalValues.Except(selected));
        result.UnionWith(selected.Except(originalValues));
        return string.Join(',', result);
    }
}
