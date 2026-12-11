using System.Net.Http.Headers;
using System.Net.Http.Json;
using MnaiWork.Api.Configuration;
using MnaiWork.Api.Infrastructure;
using MnaiWork.Api.Models;
using Microsoft.Extensions.Options;

namespace MnaiWork.Api.Agent.Workflows;

public sealed class WorkflowClient
{
    private readonly HttpClient _http;
    public WorkflowClient(HttpClient http, IOptions<WorkflowHarnessOptions> options)
    {
        _http = http;
        var settings = options.Value;
        _http.BaseAddress = new Uri(settings.BaseUrl.TrimEnd('/') + "/");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        _http.Timeout = TimeSpan.FromSeconds(60);
        _http.MaxResponseContentBufferSize = 128 * 1024;
    }

    public Task<WorkflowSnapshot> OpenAsync(AgentRun run, string turnId, CancellationToken ct) =>
        PostAsync("v1/open", new
        {
            ownerId = run.UserId, threadId = run.ThreadId, runId = run.Id, turnId,
            workflowId = run.WorkflowId, executionId = run.WorkflowExecutionId
        }, ct);

    public Task<WorkflowSnapshot> ResumeAsync(AgentRun run, WorkflowAction action, WorkflowResult result, CancellationToken ct) =>
        PostAsync("v1/resume", new
        {
            ownerId = run.UserId, threadId = run.ThreadId, executionId = run.WorkflowExecutionId,
            actionId = action.Id, result
        }, ct);

    private async Task<WorkflowSnapshot> PostAsync(string path, object payload, CancellationToken ct)
    {
        // Retrying HTTP here could cross an acknowledgement boundary. A subsequent run reconciles
        // the durable action result instead; never fall back to the ungated legacy runner.
        using var response = await _http.PostAsJsonAsync(path, payload, JsonDefaults.Options, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Workflow service returned HTTP {(int)response.StatusCode}; no legacy fallback was attempted.");
        return await response.Content.ReadFromJsonAsync<WorkflowSnapshot>(JsonDefaults.Options, ct)
            ?? throw new InvalidOperationException("Workflow service returned an empty response.");
    }
}
