using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using CodexAgentPlatform.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CodexAgentPlatform.Infrastructure;

public sealed partial class Operations
{
    private static readonly SemaphoreSlim NpmPublication = new(1);
    private static readonly HttpClient ProductionHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });

    private async Task<string> ActiveProductionWorkspaceAsync(PlatformDb db, ChatRun run, Agent agent, CancellationToken ct)
    {
        if (run.ProjectId is null || run.Workspace is null || !ToolAccess.AllowsProject(agent, run.ProjectId))
            throw new UnauthorizedAccessException("Select a project with an active workspace.");
        if (run.WorkspaceResourceId is not { } id)
            return paths.Workspace(run.Workspace);

        var (workspaceId, directory) = await WorkspaceAttachment.ResolveAsync(db, paths, run, agent, id, ct);
        if (workspaceId != run.Workspace)
            throw new InvalidOperationException("The workspace registration changed. Attach it again.");
        return directory;
    }

    internal async Task<object> SynthesizeAudioAsync(PlatformDb db, ChatRun run, Agent agent, JsonElement args, CancellationToken ct)
    {
        var workspace = await ActiveProductionWorkspaceAsync(db, run, agent, ct);
        var id = args.String("id");
        var resource = await db.Resources.AsNoTracking().SingleOrDefaultAsync(r =>
            r.Id == id && r.ProjectId == run.ProjectId && !r.IsGlobal && r.Kind == ResourceKind.ApiConnection, ct);
        if (resource is null)
            throw new InvalidOperationException("Select an API connection in the current project.");

        var credential = resource;
        if (resource.ConnectionSourceId is { } sourceId)
        {
            var source = await db.Resources.AsNoTracking().SingleOrDefaultAsync(r => r.Id == sourceId, ct);
            ResourceRegistration.ValidateConnection(resource, source);
            credential = source!;
        }
        if (IsElevenLabs(resource.Address) && IsElevenLabs(credential.Address))
        {
            if (credential.VaultId is not { } vaultId || !vault.Configured)
                throw new InvalidOperationException("The API connection requires a saved credential.");
            return await SynthesizeElevenLabsAsync(workspace, vaultId, args.String("voiceId")!, args.String("text")!, ct);
        }

        throw new InvalidOperationException("This API connection does not support audio synthesis. The supported endpoint is https://api.elevenlabs.io.");
    }

    private async Task<object> SynthesizeElevenLabsAsync(string workspace, string vaultId, string voice, string text, CancellationToken ct)
    {
        if (voice.Length > 64 || !voice.All(char.IsAsciiLetterOrDigit) || text.Length > 5000)
            throw new ArgumentException("Use a valid ElevenLabs voice ID and up to 5000 characters.");

        var output = Path.Combine(workspace, "output");
        PlatformPaths.CheckLinks(output);
        Directory.CreateDirectory(output);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://api.elevenlabs.io/v1/text-to-speech/{voice}?output_format=mp3_44100_128");
        request.Headers.Add("xi-api-key", (await vault.ReadAsync(vaultId, ct)).Trim());
        request.Content = JsonContent.Create(new { text, model_id = "eleven_multilingual_v2" });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        using var response = await ProductionHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"ElevenLabs returned HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentType?.MediaType != "audio/mpeg")
            throw new InvalidOperationException("ElevenLabs did not return MP3 audio.");

        var file = Path.Combine(output, "elevenlabs-" + Guid.NewGuid().ToString("N") + ".mp3");
        await SaveResponseAsync(response, file, 32 * 1024 * 1024, timeout.Token);
        return new { path = file, format = "mp3", provider = "ElevenLabs" };
    }

    private static bool IsElevenLabs(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.IdnHost == "api.elevenlabs.io" && uri.Port == 443 &&
        uri.AbsolutePath == "/" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    private static async Task<long> SaveResponseAsync(HttpResponseMessage response, string file, long limit, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > limit)
            throw new InvalidOperationException("The download exceeds its size limit.");
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        var created = false;
        try
        {
            await using var destination = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            var buffer = new byte[65536];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > limit) throw new InvalidOperationException("The download exceeds its size limit.");
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            if (total == 0) throw new InvalidOperationException("The download was empty.");
            return total;
        }
        catch
        {
            if (created) File.Delete(file);
            throw;
        }
    }

    internal async Task<object> InstallNpmAsync(PlatformDb db, ChatRun run, Agent agent, string? relative, CancellationToken ct)
    {
        using var scope = logger?.BeginScope("npm_install run {RunId} workspace {Workspace}", run.Id, run.Workspace);
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Package installation requires the Linux Bubblewrap runner.");
        var workspace = await ActiveProductionWorkspaceAsync(db, run, agent, ct);
        relative ??= ".";
        if (Path.IsPathRooted(relative))
            throw new ArgumentException("Use a workspace-relative directory.");
        var directory = Path.GetFullPath(relative, workspace);
        var child = Path.GetRelativePath(workspace, directory);
        if (child == ".." || child.StartsWith("../", StringComparison.Ordinal))
            throw new ArgumentException("The package directory must be inside the active workspace.");
        PlatformPaths.CheckLinks(directory);

        var stage = Directory.CreateDirectory(Path.Combine(paths.Data, "platform-npm-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            foreach (var name in new[] { "package.json", "package-lock.json" })
            {
                var file = new FileInfo(Path.Combine(directory, name));
                if (!file.Exists || file.Length > 8 * 1024 * 1024 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"A regular {name} file of at most 8 MiB is required.");
                File.Copy(file.FullName, Path.Combine(stage, name));
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(8));
            var token = timeout.Token;
            var packages = ReadNpmPackages(Path.Combine(stage, "package-lock.json"));
            var downloads = Directory.CreateDirectory(Path.Combine(stage, "downloads"));
            long remaining = 768L * 1024 * 1024;
            for (var i = 0; i < packages.Length; i++)
            {
                using var response = await FetchNpmTarballAsync(packages[i].Uri, token);
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"npm registry returned HTTP {(int)response.StatusCode}.");
                remaining -= await SaveResponseAsync(response, Path.Combine(downloads.FullName, $"{i}.tgz"), remaining, token);
            }

            await File.WriteAllTextAsync(Path.Combine(stage, "integrities.json"),
                JsonSerializer.Serialize(packages.Select(p => p.Integrity)), token);
            await File.WriteAllTextAsync(Path.Combine(stage, "prepare.cjs"), PrepareNpmCache, token);
            await RunNpmSandboxAsync(stage, token);
            var installed = Path.Combine(stage, "node_modules");
            Directory.CreateDirectory(installed);
            await NpmPublication.WaitAsync(token);
            try { await PublishNodeModulesAsync(directory, installed, token); }
            finally { NpmPublication.Release(); }
            return new { directory, downloaded = packages.Length, lifecycleScripts = "disabled" };
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("npm_install timed out during registry download, installation or publication.", ex);
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    private static async Task<HttpResponseMessage> FetchNpmTarballAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            return await ProductionHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.NameResolutionError)
        {
            throw new IOException("The platform server could not resolve registry.npmjs.org.", ex);
        }
    }

    private static (Uri Uri, string Integrity)[] ReadNpmPackages(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        if (!document.RootElement.TryGetProperty("lockfileVersion", out var version) ||
            version.GetInt32() is not (2 or 3) ||
            !document.RootElement.TryGetProperty("packages", out var entries) || entries.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Use a public npm lockfile with lockfileVersion 2 or 3.");

        var packages = new HashSet<(Uri, string)>();
        foreach (var entry in entries.EnumerateObject())
        {
            if (entry.Name == "") continue;
            var content = entry.Value;
            var resolved = content.String("resolved");
            var integrity = content.String("integrity");
            // Bundled dependencies are extracted from their verified parent tarball.
            if (resolved is null && content.TryGetProperty("inBundle", out var bundled) && bundled.ValueKind == JsonValueKind.True)
                continue;
            if (!Uri.TryCreate(resolved, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.IdnHost != "registry.npmjs.org" || uri.Port != 443 || uri.UserInfo.Length != 0 ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0 || !uri.AbsolutePath.EndsWith(".tgz", StringComparison.Ordinal) ||
                integrity is null || !ValidNpmIntegrity(integrity))
                throw new ArgumentException("Every external package must have a public npm tarball URL and a SHA-512 integrity hash.");
            packages.Add((uri, integrity));
        }
        if (packages.Count > 3000)
            throw new ArgumentException("The lockfile exceeds the package limit.");
        return packages.ToArray();
    }

    private static bool ValidNpmIntegrity(string integrity)
    {
        if (!integrity.StartsWith("sha512-", StringComparison.Ordinal) || integrity.Length != 95) return false;
        Span<byte> digest = stackalloc byte[64];
        return Convert.TryFromBase64Chars(integrity.AsSpan(7), digest, out var length) && length == 64;
    }

    internal async Task PublishNodeModulesAsync(string directory, string installed, CancellationToken ct)
    {
        PlatformPaths.CheckLinks(directory);
        var publication = Directory.CreateDirectory(Path.Combine(directory, ".platform-npm-" + Guid.NewGuid().ToString("N"))).FullName;
        var target = Path.Combine(directory, "node_modules");
        var previous = Path.Combine(publication, "previous");
        var restorePending = false;
        try
        {
            var copy = new ProcessStartInfo("/usr/bin/cp")
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            foreach (var argument in new[] { "-a", "--", installed, publication })
                copy.ArgumentList.Add(argument);
            await RunProductionProcessAsync(copy, "Copying node_modules", ct);
            ct.ThrowIfCancellationRequested();
            PlatformPaths.CheckLinks(directory);
            // A fresh install has no target. Check the leaf for dangling links as well.
            if (new DirectoryInfo(target).LinkTarget is not null)
                throw new IOException("Symbolic links are not allowed at the node_modules target.");
            if (Directory.Exists(target))
            {
                Directory.Move(target, previous);
                restorePending = true;
            }
            try
            {
                Directory.Move(Path.Combine(publication, "node_modules"), target);
            }
            catch
            {
                if (restorePending)
                {
                    Directory.Move(previous, target);
                    restorePending = false;
                }
                throw;
            }
            restorePending = false;
        }
        finally
        {
            if (!restorePending) Directory.Delete(publication, recursive: true);
        }
    }

    private const string PrepareNpmCache = """
        const fs = require('node:fs');
        const cacache = require('/usr/local/lib/node_modules/npm/node_modules/cacache');
        const { pipeline } = require('node:stream/promises');
        async function main() {
          const integrities = JSON.parse(fs.readFileSync('integrities.json', 'utf8'));
          for (const [i, integrity] of integrities.entries()) {
            await pipeline(fs.createReadStream('downloads/' + i + '.tgz'),
              cacache.put.stream('/job/cache/_cacache', 'package:' + i, { integrity }));
          }
        }
        main().catch(error => { console.error(error.code || error.message); process.exitCode = 1; });
        """;

    private async Task RunNpmSandboxAsync(string stage, CancellationToken ct)
    {
        var start = new ProcessStartInfo("/usr/bin/bwrap")
        {
            WorkingDirectory = stage,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        start.Environment.Clear();
        foreach (var argument in new[]
        {
            "--unshare-all", "--die-with-parent", "--ro-bind", "/usr", "/usr",
            "--symlink", "usr/lib", "/lib", "--symlink", "usr/lib64", "/lib64",
            "--dev", "/dev", "--tmpfs", "/tmp", "--bind", stage, "/job",
            "--chdir", "/job", "--setenv", "PATH", "/usr/local/bin:/usr/bin", "--setenv", "HOME", "/tmp",
            "/usr/bin/sh", "-ec",
            "node prepare.cjs && npm ci --offline --ignore-scripts --no-audit --no-fund --userconfig /tmp/user.npmrc --globalconfig /tmp/global.npmrc --cache /job/cache"
        })
            start.ArgumentList.Add(argument);
        await RunProductionProcessAsync(start, "npm sandbox", ct);
    }

    private async Task RunProductionProcessAsync(ProcessStartInfo start, string operation, CancellationToken ct)
    {
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new IOException($"Could not start {operation}.");
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "{Operation} could not start {Executable} in {Directory} as {User}",
                operation, start.FileName, start.WorkingDirectory, Environment.UserName);
            throw;
        }
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await LogFailureAsync();
            throw;
        }
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0)
        {
            await LogFailureAsync();
            throw new InvalidOperationException($"{operation} failed (exit {process.ExitCode}): " + TextLimits.Clip(await stderr, 1800));
        }

        async Task LogFailureAsync()
        {
            logger?.LogError("{Operation} ({Executable}) in {Directory} as {User} exited {ExitCode}. stdout={Stdout} stderr={Stderr}",
                operation, start.FileName, start.WorkingDirectory, Environment.UserName, process.ExitCode,
                TextLimits.Clip(await stdout, 8192), TextLimits.Clip(await stderr, 8192));
        }
    }
}
