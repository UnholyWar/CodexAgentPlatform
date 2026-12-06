using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon;
using Amazon.CloudFormation;
using Amazon.CloudFormation.Model;
using Amazon.CloudWatchLogs;
using Amazon.CloudWatchLogs.Model;
using Amazon.Runtime;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using CodexAgentPlatform.Application;
using Microsoft.EntityFrameworkCore;
using InvalidOperationException = System.InvalidOperationException;

namespace CodexAgentPlatform.Infrastructure;

public sealed partial class Operations
{
    private const string AwsReadSessionPolicy = """
        {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":[
          "sts:GetCallerIdentity","cloudformation:ListStacks","cloudformation:DescribeStackEvents",
          "logs:FilterLogEvents"],"Resource":"*"}]}
        """;

    private sealed record AwsSourceCredential(string? AccessKeyId, string? SecretAccessKey, string? SessionToken, string? ExternalId);

    private static readonly JsonSerializerOptions AwsCredentialJson = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"\Aarn:aws:iam::[0-9]{12}:role/[A-Za-z0-9_+=,.@/-]{1,576}\z")]
    private static partial Regex AwsRoleArn();

    [GeneratedRegex(@"\A[a-z]{2}(?:-[a-z]+){1,3}-[0-9]{1,2}\z")]
    private static partial Regex AwsRegionName();

    public static void ValidateAwsConnection(Resource resource)
    {
        if (resource.IsGlobal || string.IsNullOrWhiteSpace(resource.ProjectId) || resource.ConnectionSourceId is not null)
            throw new ArgumentException("Use a project-specific AWS connection with its own vault credential.");
        if (!AwsRoleArn().IsMatch(resource.Address))
            throw new ArgumentException("Enter a commercial AWS IAM role ARN, such as arn:aws:iam::123456789012:role/ProjectDiagnostics.");
    }

    public static void ValidateAwsSourceCredential(string secret) => _ = ParseAwsSourceCredential(secret);

    private static AwsSourceCredential ParseAwsSourceCredential(string secret)
    {
        AwsSourceCredential? source;
        try { source = JsonSerializer.Deserialize<AwsSourceCredential>(secret, AwsCredentialJson); }
        catch (JsonException) { throw new ArgumentException("Enter AWS source credentials as valid JSON."); }
        if (source is null || string.IsNullOrWhiteSpace(source.AccessKeyId) || string.IsNullOrWhiteSpace(source.SecretAccessKey))
            throw new ArgumentException("AWS source credentials require accessKeyId and secretAccessKey.");
        return source;
    }

    internal async Task<object> ReadAwsAsync(PlatformDb db, ChatRun run, Agent agent, string operation,
        JsonElement args, CancellationToken ct)
    {
        if (run.ProjectId is null || !ToolAccess.AllowsProject(agent, run.ProjectId) || !ToolAccess.Has(agent, ToolAccess.AwsRead))
            throw new UnauthorizedAccessException("AWS tools require access to the active project and the AWS read permission.");

        var id = args.String("id");
        var resource = await db.Resources.AsNoTracking().SingleOrDefaultAsync(r =>
            r.Id == id && r.ProjectId == run.ProjectId && !r.IsGlobal && r.Kind == ResourceKind.AwsConnection, ct)
            ?? throw new UnauthorizedAccessException("Choose an AWS connection belonging to the active project.");
        ValidateAwsConnection(resource);
        if (!vault.Configured || resource.VaultId is not { } vaultId)
            throw new InvalidOperationException("The AWS connection needs a source credential in the platform vault.");

        var regionName = args.String("region")!;
        if (!AwsRegionName().IsMatch(regionName) || regionName.StartsWith("cn-", StringComparison.Ordinal) ||
            regionName.StartsWith("us-gov-", StringComparison.Ordinal) || regionName.StartsWith("us-iso", StringComparison.Ordinal) ||
            !RegionEndpoint.EnumerableAllRegions.Any(region => region.SystemName == regionName))
            throw new ArgumentException("Choose a supported commercial AWS region.");

        var region = RegionEndpoint.GetBySystemName(regionName);
        var stack = args.String("stack");
        var logGroup = args.String("logGroup");
        var nextToken = args.String("nextToken");
        if (stack?.Length > 1024 || logGroup?.Length > 512 || nextToken?.Length > 8192)
            throw new ArgumentException("An AWS request argument exceeds its size limit.");

        long logStart = 0;
        if (operation == "aws_cloudwatch_log_events")
        {
            var now = DateTimeOffset.UtcNow;
            var startTime = args.String("startTime");
            if (startTime is null && nextToken is null)
                logStart = now.AddHours(-1).ToUnixTimeMilliseconds();
            else if (!long.TryParse(startTime, NumberStyles.None, CultureInfo.InvariantCulture, out logStart) ||
                logStart < now.AddDays(-1).ToUnixTimeMilliseconds() || logStart > now.ToUnixTimeMilliseconds())
                throw new ArgumentException("Use an epoch-millisecond startTime within the last 24 hours. Reuse it when paging.");
        }

        var sessionName = $"platform-{Guid.NewGuid():N}";
        db.Events.Add(new Activity { AgentId = agent.Id, ProjectId = run.ProjectId, ConversationId = run.ConversationId,
            WorkId = run.WorkId, Kind = "AwsReadRequested", Detail = $"{operation} · {resource.Name} ({resource.Id}) · {regionName} · {sessionName}" });
        await db.SaveChangesAsync(ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        try
        {
            var source = ParseAwsSourceCredential(await vault.ReadAsync(vaultId, token));
            AWSCredentials credential = string.IsNullOrWhiteSpace(source.SessionToken)
                ? new BasicAWSCredentials(source.AccessKeyId, source.SecretAccessKey)
                : new SessionAWSCredentials(source.AccessKeyId, source.SecretAccessKey, source.SessionToken);
            using var sts = new AmazonSecurityTokenServiceClient(credential, region);
            var session = await sts.AssumeRoleAsync(new AssumeRoleRequest
            {
                RoleArn = resource.Address,
                ExternalId = source.ExternalId,
                DurationSeconds = 900,
                Policy = AwsReadSessionPolicy,
                RoleSessionName = sessionName
            }, token);
            var assumed = new SessionAWSCredentials(session.Credentials.AccessKeyId, session.Credentials.SecretAccessKey,
                session.Credentials.SessionToken);

            switch (operation)
            {
                case "aws_get_identity":
                    using (var client = new AmazonSecurityTokenServiceClient(assumed, region))
                    {
                        var result = await client.GetCallerIdentityAsync(new GetCallerIdentityRequest(), token);
                        return new { result.Account, result.Arn, region = regionName };
                    }
                case "aws_cloudformation_list_stacks":
                    using (var client = new AmazonCloudFormationClient(assumed, region))
                    {
                        var result = await client.ListStacksAsync(new ListStacksRequest { NextToken = nextToken }, token);
                        var stacks = (result.StackSummaries ?? []).Where(item => item.StackStatus?.Value != "DELETE_COMPLETE")
                            .Select(item => new { item.StackId, item.StackName, status = item.StackStatus?.Value, item.CreationTime, item.LastUpdatedTime });
                        return new { stacks, result.NextToken };
                    }
                case "aws_cloudformation_stack_events":
                    using (var client = new AmazonCloudFormationClient(assumed, region))
                    {
                        var result = await client.DescribeStackEventsAsync(new DescribeStackEventsRequest { StackName = stack }, token);
                        var events = (result.StackEvents ?? []).Take(20).Select(item => new { item.Timestamp,
                            item.LogicalResourceId, item.ResourceType, status = item.ResourceStatus?.Value,
                            reason = item.ResourceStatusReason is { } reason ? TextLimits.Clip(reason, 1000) : null });
                        return new { stack, events };
                    }
                case "aws_cloudwatch_log_events":
                    using (var client = new AmazonCloudWatchLogsClient(assumed, region))
                    {
                        var result = await client.FilterLogEventsAsync(new FilterLogEventsRequest
                        {
                            LogGroupName = logGroup,
                            StartTime = logStart,
                            Limit = 20,
                            NextToken = nextToken
                        }, token);
                        var events = (result.Events ?? []).Select(item => new { item.Timestamp, item.LogStreamName,
                            message = item.Message is { } message ? TextLimits.Clip(message, 1000) : null });
                        return new { logGroup, events, startTime = logStart.ToString(CultureInfo.InvariantCulture), result.NextToken };
                    }
                default:
                    throw new InvalidOperationException("Unsupported AWS read operation.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("The AWS request timed out.");
        }
        catch (AmazonServiceException ex)
        {
            var code = ex.ErrorCode;
            if (string.IsNullOrEmpty(code) || code.Length > 100 || !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                code = "ServiceError";
            throw new InvalidOperationException($"AWS rejected the request ({code}, HTTP {(int)ex.StatusCode}).");
        }
    }
}
