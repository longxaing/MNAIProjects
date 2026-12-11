using System.Net;
using System.Security.Cryptography;
using System.Text;
using MnaiWork.Api.Data;
using Microsoft.Azure.Cosmos;

namespace MnaiWork.Api.Agent.Workflows;

public sealed class WorkflowOperation
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "workflowOperation";
    public string ThreadId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string ExecutionId { get; set; } = "";
    public string ActionId { get; set; } = "";
    public string RunId { get; set; } = "";
    public WorkflowResult? Result { get; set; }
    public bool Retryable { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public interface IWorkflowOperations
{
    Task<WorkflowResult> ExecuteOnceAsync(string userId, string threadId, string executionId,
        string actionId, string runId, Func<WorkflowAttempt, Task<WorkflowResult>> execute, CancellationToken ct);
}

public sealed class WorkflowAttempt
{
    internal bool SideEffectsStarted { get; private set; }
    public void MarkSideEffect() => SideEffectsStarted = true;
}

public sealed class WorkflowOperations : IWorkflowOperations
{
    private readonly Container _container;
    public WorkflowOperations(CosmosContext context) => _container = context.Runs;

    public async Task<WorkflowResult> ExecuteOnceAsync(string userId, string threadId, string executionId,
        string actionId, string runId, Func<WorkflowAttempt, Task<WorkflowResult>> execute, CancellationToken ct)
    {
        var id = "workflow-op-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actionId))).ToLowerInvariant();
        var operation = new WorkflowOperation
        {
            Id = id, ThreadId = threadId, UserId = userId, ExecutionId = executionId, ActionId = actionId, RunId = runId
        };
        ItemResponse<WorkflowOperation> reservation;
        try
        {
            reservation = await _container.CreateItemAsync(operation, new PartitionKey(threadId), cancellationToken: ct);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            var stored = await _container.ReadItemAsync<WorkflowOperation>(id, new PartitionKey(threadId), cancellationToken: ct);
            var existing = stored.Resource;
            if (existing.UserId != userId || existing.ExecutionId != executionId || existing.ActionId != actionId)
                throw new InvalidOperationException("Workflow operation identity mismatch.");
            if (existing.Result is not null) return existing.Result;
            if (!existing.Retryable) throw new InvalidOperationException(
                "A previous attempt started this workflow action but its outcome is unknown. " +
                "It will not be replayed automatically. Reconcile persisted tool/cloud evidence before recovery.");
            operation = existing;
            operation.Retryable = false;
            operation.RunId = runId;
            reservation = await _container.ReplaceItemAsync(operation, id, new PartitionKey(threadId),
                new ItemRequestOptions { IfMatchEtag = stored.ETag }, ct);
        }

        return await ExecuteAttemptAsync(operation, execute, async token =>
        {
            await _container.ReplaceItemAsync(operation, id, new PartitionKey(threadId),
                new ItemRequestOptions { IfMatchEtag = reservation.ETag }, token);
        }, ct);
    }

    internal static async Task<WorkflowResult> ExecuteAttemptAsync(WorkflowOperation operation,
        Func<WorkflowAttempt, Task<WorkflowResult>> execute, Func<CancellationToken, Task> persist, CancellationToken ct)
    {
        var attempt = new WorkflowAttempt();
        try
        {
            operation.Result = await execute(attempt);
            await persist(ct);
            return operation.Result;
        }
        catch (Exception) when (!attempt.SideEffectsStarted)
        {
            // Only a caught failure before any effectful tool is safe to retry. Crashed/old
            // reservations remain non-retryable, and ETags fence concurrent recovery attempts.
            operation.Retryable = true;
            await persist(CancellationToken.None);
            throw;
        }
    }
}
