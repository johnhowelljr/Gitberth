using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Agents;
using Gitberth.Audit;
using Gitberth.Data;

namespace Gitberth.Tests;

/// <summary>
/// Calling an agent tool as the HTTP API and MCP do (<see cref="AgentEndpoints.InvokeAsync"/>), on the services Program.cs
/// registers (<see cref="PageRig"/>'s, on CT 101's containers): its status code and JSON, or its error's words.
/// </summary>
internal static class AgentToolCalls
{
    public static readonly ApiCaller Admin = new(1, "ci-agent", ApiAccess.Admin, AuditVia.Api, "10.0.0.9");

    public static async Task<(int Status, JsonNode Body)> CallAsync(IServiceProvider services, string tool, object? args = null, ApiCaller? caller = null,
        CancellationToken ct = default)
    {
        var dict = args is null ? new Dictionary<string, object?>()
            : JsonSerializer.SerializeToElement(args).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        var (status, body) = await AgentEndpoints.InvokeAsync(ToolCatalog.Find(tool) ?? throw new InvalidOperationException(tool), caller ?? Admin, dict, services, ct);
        return (status, JsonNode.Parse(body)!);
    }

    public static Task<(int Status, JsonNode Body)> CallAsync(this PageRig page, string tool, object? args = null) => CallAsync(page.Services, tool, args);

    /// <summary>The tool's refusal: its status and words.</summary>
    public static async Task<(int Status, string Error)> RefusedAsync(this PageRig page, string tool, object? args = null)
    {
        var (status, body) = await CallAsync(page.Services, tool, args);
        return (status, body["error"]?.GetValue<string>() ?? $"(no error) {body.ToJsonString()}");
    }

    /// <summary>The tool's answer, which must be a 200.</summary>
    public static async Task<JsonNode> OkAsync(this PageRig page, string tool, object? args = null)
    {
        var (status, body) = await CallAsync(page.Services, tool, args);
        Assert.True(status == 200, $"{tool}: {status} {body.ToJsonString()}");
        return body;
    }

    public static string Str(this JsonNode node, string name) => node[name]?.GetValue<string>() ?? throw new InvalidOperationException($"No {name} in {node.ToJsonString()}");

    /// <summary>A deploy of an app, as the queue keeps it.</summary>
    public static async Task<int> DeploymentAsync(this PageRig page, int appId, DeployStatus status, string? image = null, DateTime? finished = null)
    {
        var dep = new Deployment
        {
            AppId = appId, Status = status, Trigger = DeployTrigger.Manual, ImageTag = image, CommitSha = "1d2948cc693a7e1f", QueuedAt = DateTime.UtcNow.AddMinutes(-5),
            FinishedAt = status is DeployStatus.Queued or DeployStatus.Building ? null : finished ?? DateTime.UtcNow.AddMinutes(-4),
        };
        await page.Rig.AddAsync(dep);
        return dep.Id;
    }
}

/// <summary>A service provider without some of the services: a tool class asked for is made anew, its optional services absent.</summary>
internal sealed class WithoutServices(IServiceProvider inner, params Type[] hidden) : IServiceProvider
{
    public object? GetService(Type serviceType) => hidden.Contains(serviceType) ? null : inner.GetService(serviceType);
}
