using MnaiWork.Api.Agent.Workflows;
using Xunit;

namespace MnaiWork.Api.Tests;

public sealed class WorkflowOperationsTests
{
    [Fact]
    public async Task FailureBeforeAnEffectfulToolPersistsSafeRetryEvenAfterCancellation()
    {
        var operation = new WorkflowOperation();
        var writes = 0;
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => WorkflowOperations.ExecuteAttemptAsync(operation,
            _ => throw new OperationCanceledException(canceled.Token), token =>
            {
                Assert.False(token.IsCancellationRequested);
                Assert.True(operation.Retryable);
                writes++;
                return Task.CompletedTask;
            }, canceled.Token));
        Assert.Equal(1, writes);
        Assert.Null(operation.Result);
    }

    [Fact]
    public async Task FailureAfterEnteringAnEffectfulToolNeverEnablesReplay()
    {
        var operation = new WorkflowOperation();
        var writes = 0;
        await Assert.ThrowsAsync<IOException>(() => WorkflowOperations.ExecuteAttemptAsync(operation,
            attempt =>
            {
                attempt.MarkSideEffect();
                throw new IOException("Response was lost after publication started.");
            }, _ => { writes++; return Task.CompletedTask; }, CancellationToken.None));
        Assert.False(operation.Retryable);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task CompletedResultIsPersistedBeforeAcknowledgement()
    {
        var operation = new WorkflowOperation();
        var result = new WorkflowResult { Ok = true, TurnId = "turn-1" };
        var persisted = false;
        var actual = await WorkflowOperations.ExecuteAttemptAsync(operation, attempt =>
        {
            attempt.MarkSideEffect();
            return Task.FromResult(result);
        }, _ =>
        {
            Assert.Same(result, operation.Result);
            Assert.False(operation.Retryable);
            persisted = true;
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.True(persisted);
        Assert.Same(result, actual);
    }
}
