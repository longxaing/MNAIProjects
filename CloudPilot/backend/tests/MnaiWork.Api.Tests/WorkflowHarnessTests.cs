using System.Net;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.ClientModel;
using System.ClientModel.Primitives;
using OpenAI.Responses;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using MnaiWork.Api.Agent;
using MnaiWork.Api.Agent.Skills;
using MnaiWork.Api.Agent.Tools;
using MnaiWork.Api.Agent.Workflows;
using MnaiWork.Api.Configuration;
using MnaiWork.Api.Data;
using MnaiWork.Api.Deployment;
using MnaiWork.Api.Infrastructure;
using MnaiWork.Api.Models;
using Xunit;
using MessageRole = MnaiWork.Api.Models.MessageRole;

#pragma warning disable OPENAI001

namespace MnaiWork.Api.Tests;

public sealed class WorkflowHarnessTests
{
    [Fact]
    public async Task ArchitectureApprovalDoesNotAttachAnOlderProjectsSource()
    {
        var oldSource = new ChatMessage { WorkflowExecutionId = "alpha", Role = MessageRole.Tool,
            ToolSucceeded = true, Sequence = 1, Artifacts = new()
            { new Artifact { Kind = ArtifactKind.SourceZip, FileName = "alpha-source.zip", Id = "old-source" } } };
        var proposal = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.Assistant,
            Sequence = 2, Content = "```mermaid\nflowchart LR\nBeta-->Api\n```" };
        var hash = WorkflowEvidence.Read(new[] { proposal })["architectureHash"];
        var initial = Snapshot("waiting", new WorkflowAction { Id = "approve", Kind = "approval",
            Handler = "architecture", AfterTurnId = "old-turn", ExpectedPhrase = "APPROVE ARCHITECTURE",
            Binding = new() { ["architectureHash"] = hash } });
        initial.Evidence["architectureHash"] = hash;
        using var fixture = new Fixture(initial, "APPROVE ARCHITECTURE", oldSource, proposal);
        await fixture.RunAsync();
        var sent = Assert.Single(fixture.Http.Results);
        Assert.Equal("approved", sent.Status);
        Assert.Equal(hash, sent.Evidence["approvedArchitectureHash"]);
        Assert.False(sent.Evidence.ContainsKey("projectSlug"));
        Assert.False(sent.Evidence.ContainsKey("sourceArchiveFileId"));
        Assert.Equal("execution-1", fixture.Messages.Items.Last(message => message.Role == MessageRole.User).WorkflowExecutionId);
        var receipt = fixture.Messages.Items.Single(message => message.Id == "user-turn").WorkflowApproval!;
        Assert.Equal("approve", receipt.ActionId);
        Assert.Equal("execution-1", receipt.ExecutionId);
        Assert.Equal("old-turn", receipt.AfterTurnId);
        Assert.Equal(hash, receipt.Binding["architectureHash"]);
    }

    [Theory]
    [InlineData("preview_azure_project", "APPROVE UI")]
    [InlineData("deploy_azure_project", "DEPLOY demo")]
    public async Task InterruptedApprovalAdjacentActionReconfirmsBeforeEnteringTheTool(string handler, string phrase)
    {
        var initial = Snapshot("running", new WorkflowAction { Id = "interrupted", Kind = "tool", Handler = handler,
            AfterTurnId = "old-turn", Arguments = new() { ["projectSlug"] = JsonSerializer.SerializeToElement("demo") } });
        var waiting = Snapshot("waiting", new WorkflowAction { Id = "reconfirm", Kind = "approval",
            AfterTurnId = "user-turn", ExpectedPhrase = phrase });
        using var fixture = new Fixture(initial, "continue");
        fixture.Http.AfterResume = waiting;
        await fixture.RunAsync();
        Assert.Equal("needs_input", Assert.Single(fixture.Http.Results).Status);
        Assert.Contains(fixture.Messages.Items, message => message.Role == MessageRole.Assistant && message.Content.Contains(phrase));
        Assert.Equal(RunStatus.Completed, fixture.Runs.Run.Status);
    }

    [Fact]
    public async Task CompletedDeploymentResultIsReusedBeforeReconfirmationLogic()
    {
        var initial = Snapshot("running", new WorkflowAction { Id = "deploy", Kind = "tool", Handler = "deploy_azure_project",
            AfterTurnId = "old-turn" });
        using var fixture = new Fixture(initial, "continue");
        fixture.Operations.Cached = new WorkflowResult { Ok = true, TurnId = "old-turn" };
        await fixture.RunAsync();
        Assert.Equal("old-turn", Assert.Single(fixture.Http.Results).TurnId);
        Assert.Equal(0, fixture.Operations.Executions);
        Assert.DoesNotContain(fixture.Messages.Items, message => message.Role == MessageRole.Assistant);
        Assert.Equal(RunStatus.Completed, fixture.Runs.Run.Status);
    }

    [Fact]
    public async Task ReusingAnOldPreviewDoesNotConsumeContinueAsFeedbackOnTheNewDeploymentGate()
    {
        var initial = Snapshot("running", new WorkflowAction { Id = "preview", Kind = "tool",
            Handler = "preview_azure_project", AfterTurnId = "old-turn" });
        using var fixture = new Fixture(initial, "continue");
        fixture.Operations.Cached = new WorkflowResult { Ok = true, TurnId = "old-turn" };
        fixture.Http.AfterResume = Snapshot("waiting", new WorkflowAction { Id = "deploy-approval", Kind = "approval",
            Handler = "deployment", ExpectedPhrase = "DEPLOY demo", AfterTurnId = "old-turn" });
        await fixture.RunAsync();
        Assert.Single(fixture.Http.Results);
        Assert.Equal(0, fixture.Operations.Executions);
        Assert.Contains(fixture.Messages.Items, message => message.Role == MessageRole.Assistant && message.Content.Contains("DEPLOY demo"));
        Assert.Equal(RunStatus.Completed, fixture.Runs.Run.Status);
    }

    [Fact]
    public async Task NormalFailedSnapshotEmitsAnErrorBeforeDone()
    {
        var initial = Snapshot("failed");
        initial.Error = "Current source/build evidence is incomplete.";
        using var fixture = new Fixture(initial, "continue");
        await fixture.RunAsync();
        var events = new List<AgentEvent>();
        await foreach (var item in fixture.Subscription.Reader.ReadAllAsync()) events.Add(item);
        Assert.Contains(events, item => item.Type == "error" && item.Error == initial.Error);
        Assert.True(events.FindIndex(item => item.Type == "error") < events.FindIndex(item => item.Type == "done"));
        Assert.Equal(RunStatus.Failed, fixture.Runs.Run.Status);
    }

    [Fact]
    public async Task DirectToolArgumentsPreserveArraysObjectsNumbersBooleansAndNull()
    {
        const string arguments = """
            {"title":"Report","blocks":[{"type":"table","header":["A"],"rows":[["B"]]}],
             "options":{"enabled":true,"count":2,"optional":null}}
            """;
        var initial = Snapshot("running", new WorkflowAction { Id = "generate", Kind = "tool", Handler = "generate_docx",
            AfterTurnId = "user-turn", Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments)! });
        initial.WorkflowId = "document";
        var tool = new CaptureTool();
        using var fixture = new Fixture(initial, "Generate the report", tools: new[] { tool });
        await fixture.RunAsync();
        Assert.Equal(1, tool.Calls);
        Assert.Equal("B", tool.Arguments.GetProperty("blocks")[0].GetProperty("rows")[0][0].GetString());
        Assert.True(tool.Arguments.GetProperty("options").GetProperty("enabled").GetBoolean());
        Assert.Equal(2, tool.Arguments.GetProperty("options").GetProperty("count").GetInt32());
        Assert.Equal(JsonValueKind.Null, tool.Arguments.GetProperty("options").GetProperty("optional").ValueKind);
        Assert.True(Assert.Single(fixture.Http.Results).Ok);
    }

    [Fact]
    public async Task AnAgentStageCannotCreateASecondProjectAfterItsFirstSourceWrite()
    {
        var tool = new SourceTool();
        var initial = Snapshot("running", new WorkflowAction { Id = "implement", Kind = "agent", Handler = "model",
            ReplyPolicy = "source", Skills = new() { "software-factory" }, Tools = new() { tool.Name } });
        var proposal = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.Assistant,
            Sequence = 1, Content = "```mermaid\nflowchart LR\nAlpha-->Api\n```" };
        var approval = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.User,
            Sequence = 2, Content = "APPROVE ARCHITECTURE", WorkflowApproval = new()
            {
                ExecutionId = "execution-1", ActionId = "architecture-gate", AfterTurnId = "original-turn",
                Handler = "architecture", ExpectedPhrase = "APPROVE ARCHITECTURE",
                Binding = new() { ["architectureHash"] = WorkflowEvidence.ArchitectureHash(proposal) }
            } };
        initial.Evidence["approvedArchitectureHash"] = WorkflowEvidence.ArchitectureHash(proposal);
        using var fixture = new Fixture(initial, "Implement Alpha", proposal, approval,
            tools: new[] { tool }, modelHandler: new SourceModelHttp());
        await fixture.RunAsync();
        Assert.Equal(1, tool.Calls);
        Assert.Contains(fixture.Messages.Items, message => message.ToolSucceeded == false
            && message.Content.Contains("cannot switch project slugs"));
        Assert.Equal("alpha", Assert.Single(fixture.Http.Results).Evidence["projectSlug"]);
    }

    [Fact]
    public async Task ScopedToolHistoryStillRejectsANewerTurnFromAnotherExecution()
    {
        using var fixture = new Fixture(Snapshot("completed"), "continue");
        fixture.Messages.Items.Add(new ChatMessage { Id = "newer-turn", Role = MessageRole.User,
            WorkflowExecutionId = "other-execution", Sequence = 4, Content = "APPROVE UI" });
        var context = new ToolContext("thread-1", "user-1", "run-1", "user-turn", "execution-1", "demo");
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.ReadHistoryAsync(fixture.Messages, CancellationToken.None));
    }

    [Fact]
    public async Task AnUnboundIntakeCanReadAnExplicitlySelectedExistingProject()
    {
        var source = new ChatMessage { WorkflowExecutionId = "original-flow", Role = MessageRole.Tool,
            ToolSucceeded = true, Sequence = 1, Artifacts = new()
            { new Artifact { Id = "existing-source", Kind = ArtifactKind.SourceZip, FileName = "demo-source.zip" } } };
        var initial = Snapshot("running", new WorkflowAction { Id = "read", Name = "intake", Kind = "tool",
            Handler = "read_project_workspace", AfterTurnId = "user-turn", Skills = new() { "software-factory" },
            Arguments = new() { ["sourceArchiveFileId"] = JsonSerializer.SerializeToElement("existing-source") } });
        var tool = new WorkspaceReadTool();
        using var fixture = new Fixture(initial, "Inspect the current application", source, tools: new[] { tool });
        tool.Messages = fixture.Messages;
        await fixture.RunAsync();
        Assert.Equal("existing-source", tool.SourceId);
        Assert.True(Assert.Single(fixture.Http.Results).Ok);
    }

    [Fact]
    public async Task IntakeBindsTheReadSourceEvenWhenAnotherProjectIsNewer()
    {
        var alpha = new ChatMessage { WorkflowExecutionId = "alpha-original", Role = MessageRole.Tool,
            ToolSucceeded = true, Sequence = 1, Artifacts = new()
            { new Artifact { Id = "alpha-source", Kind = ArtifactKind.SourceZip, FileName = "alpha-source.zip" } } };
        var beta = new ChatMessage { WorkflowExecutionId = "beta-original", Role = MessageRole.Tool,
            ToolSucceeded = true, Sequence = 2, Artifacts = new()
            { new Artifact { Id = "beta-source", Kind = ArtifactKind.SourceZip, FileName = "beta-source.zip" } } };
        var initial = Snapshot("running", new WorkflowAction { Id = "read", Name = "intake", Kind = "tool",
            Handler = "read_project_workspace", Skills = new() { "software-factory" },
            Arguments = new() { ["sourceArchiveFileId"] = JsonSerializer.SerializeToElement("alpha-source") } });
        var tool = new WorkspaceReadTool();
        using var fixture = new Fixture(initial, "Change Alpha's colors", alpha, beta, new[] { tool });
        tool.Messages = fixture.Messages;
        await fixture.RunAsync();
        var result = Assert.Single(fixture.Http.Results);
        Assert.True(result.Ok);
        Assert.Equal("alpha", result.Evidence["projectSlug"]);
        Assert.Equal("alpha-source", result.Evidence["sourceArchiveFileId"]);
        Assert.Equal("alpha-source", tool.SourceId);
        Assert.Equal("alpha-source", fixture.Messages.Items.Single(message => message.ToolName == tool.Name)
            .ToolArguments!.Value.GetProperty("sourceArchiveFileId").GetString());
    }

    [Theory]
    [InlineData("APPROVE ARCHITECTURE")]
    [InlineData("RESUME unknown")]
    [InlineData("START unknown")]
    public async Task AmbiguousOrUnknownSelectionPromptsWithoutAdvancingAnyGate(string content)
    {
        var alpha = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.User, Sequence = 1, Content = "Create Alpha" };
        var beta = new ChatMessage { WorkflowExecutionId = "execution-2", Role = MessageRole.User, Sequence = 2, Content = "Create Beta" };
        using var fixture = new Fixture(Routing(), content, alpha, beta);
        await fixture.RunAsync();
        Assert.Empty(fixture.Http.Results);
        Assert.Equal(0, fixture.Operations.Executions);
        Assert.Contains(fixture.Messages.Items, message => message.Role == MessageRole.Assistant
            && message.Content.Contains("RESUME execution-1") && message.Content.Contains("RESUME execution-2")
            && message.Content.Contains("Create Alpha") && message.Content.Contains("Create Beta")
            && message.Content.Contains("START <workflowId>"));
        Assert.Null(fixture.Messages.Items.Single(message => message.Id == "user-turn").WorkflowExecutionId);
        Assert.Equal(RunStatus.Completed, fixture.Runs.Run.Status);
    }

    [Fact]
    public async Task SelectingAnExecutionDoesNotTreatTheSelectionAsGateFeedback()
    {
        var routing = Routing();
        using var fixture = new Fixture(routing, "RESUME execution-1");
        fixture.Http.AfterOpen = routing.ActiveExecutions[0];
        await fixture.RunAsync();
        Assert.Empty(fixture.Http.Results);
        Assert.Equal("execution-1", fixture.Runs.Run.WorkflowExecutionId);
        Assert.Contains(fixture.Messages.Items, message => message.Role == MessageRole.Assistant
            && message.Content.Contains("Reply exactly: APPROVE ARCHITECTURE"));
    }

    [Fact]
    public async Task TheTurnAfterSelectionCanApproveOnlyTheSelectedExecution()
    {
        var selection = new ChatMessage { Id = "select-turn", WorkflowExecutionId = "execution-1", Role = MessageRole.User,
            Content = "RESUME execution-1", Sequence = 1 };
        var proposal = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.Assistant,
            Sequence = 2, Content = "```mermaid\nflowchart LR\nAlpha-->Api\n```" };
        var routing = Routing();
        routing.ActiveExecutions[0].Action!.Binding["architectureHash"] = WorkflowEvidence.Read(new[] { proposal })["architectureHash"];
        using var fixture = new Fixture(routing, "APPROVE ARCHITECTURE", selection, proposal);
        fixture.Http.AfterOpen = routing.ActiveExecutions[0];
        await fixture.RunAsync();
        Assert.Equal("approved", Assert.Single(fixture.Http.Results).Status);
        Assert.Equal("execution-1", fixture.Runs.Run.WorkflowExecutionId);
        Assert.Equal("execution-1", fixture.Http.Opens.Last().GetProperty("executionId").GetString());
    }

    [Fact]
    public async Task StartCanOpenAnIndependentGraphWhileOtherExecutionsWait()
    {
        using var fixture = new Fixture(Routing(), "START document\nCreate a report");
        fixture.Http.AfterOpen = new WorkflowSnapshot { WorkflowId = "document", WorkflowVersion = 2,
            ExecutionId = "document-execution", Status = "completed" };
        await fixture.RunAsync();
        Assert.Equal("document", fixture.Http.Opens.Last().GetProperty("workflowId").GetString());
        Assert.Equal("document-execution", fixture.Runs.Run.WorkflowExecutionId);
        Assert.Empty(fixture.Http.Results);
        Assert.Equal(RunStatus.Completed, fixture.Runs.Run.Status);
    }

    [Fact]
    public async Task ClarificationRoutingIncludesTheOriginalTaskAndPendingQuestion()
    {
        var original = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.User,
            Sequence = 1, Content = "Create a quarterly presentation" };
        var question = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.Assistant,
            Sequence = 2, Content = "Which color and how many slides?" };
        var waiting = Snapshot("waiting", new WorkflowAction { Id = "document-input", Name = "input", Kind = "approval",
            Handler = "input", AfterTurnId = "original-turn" });
        waiting.WorkflowId = "document";
        var routing = new WorkflowSnapshot { NeedsRouting = true, ActiveExecutions = new() { waiting },
            Workflows = new() { new WorkflowCatalogItem { Id = "document" }, new WorkflowCatalogItem { Id = "conversation" } } };
        var model = new SourceModelHttp(route: true);
        using var fixture = new Fixture(routing, "Blue, ten slides", original, question, modelHandler: model);
        fixture.Http.AfterOpen = waiting;
        await fixture.RunAsync();
        Assert.Equal("approved", Assert.Single(fixture.Http.Results).Status);
        Assert.Contains(original.Content, model.RequestBody);
        Assert.Contains(question.Content, model.RequestBody);
        Assert.Equal("execution-1", fixture.Runs.Run.WorkflowExecutionId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SourceReadsCannotSwitchABoundProjectOrSelectOutsideIntake(bool bound)
    {
        var source = new ChatMessage { WorkflowExecutionId = "beta-original", Role = MessageRole.Tool,
            ToolSucceeded = true, Sequence = 1, Artifacts = new()
            { new Artifact { Id = "beta-source", Kind = ArtifactKind.SourceZip, FileName = "beta-source.zip" } } };
        var initial = Snapshot("running", new WorkflowAction { Id = "read", Name = bound ? "intake" : "architecture",
            Kind = "tool", Handler = "read_project_workspace", Skills = new() { "software-factory" },
            Arguments = new() { ["sourceArchiveFileId"] = JsonSerializer.SerializeToElement("beta-source") } });
        if (bound) initial.Evidence["projectSlug"] = "alpha";
        var tool = new WorkspaceReadTool();
        using var fixture = new Fixture(initial, "Inspect source", source, tools: new[] { tool });
        tool.Messages = fixture.Messages;
        await fixture.RunAsync();
        Assert.Equal(!bound, Assert.Single(fixture.Http.Results).Ok);
        Assert.Equal(bound ? null : "beta-source", tool.SourceId);
        Assert.Null(fixture.Messages.Items.Single(message => message.ToolName == tool.Name).ToolArguments);
        Assert.False(fixture.Http.Results[0].Evidence.ContainsKey("projectSlug"));
    }

    [Theory]
    [InlineData("continue")]
    [InlineData("APPROVE UI")]
    public async Task AnUnpresentedUiGateCannotConsumeTheRecoveryTurn(string content)
    {
        var initial = Snapshot("waiting", new WorkflowAction { Id = "ui-gate", Kind = "approval", Handler = "ui",
            AfterTurnId = "build-turn", ExpectedPhrase = "APPROVE UI" });
        using var fixture = new Fixture(initial, content, gatePresented: false);
        await fixture.RunAsync();
        Assert.Empty(fixture.Http.Results);
        Assert.Equal(0, fixture.Operations.Executions);
        Assert.Contains(fixture.Messages.Items, message => message.WorkflowGateActionId == "ui-gate"
            && message.Content.Contains("Reply exactly: APPROVE UI"));
        Assert.Equal(RunStatus.Completed, fixture.Runs.Run.Status);
    }

    [Fact]
    public async Task AShownUiGateCanConsumeALaterExactApproval()
    {
        var initial = Snapshot("waiting", new WorkflowAction { Id = "ui-gate", Kind = "approval", Handler = "ui",
            AfterTurnId = "build-turn", ExpectedPhrase = "APPROVE UI" });
        initial.WorkflowId = "document";
        using var fixture = new Fixture(initial, "APPROVE UI");
        await fixture.RunAsync();
        Assert.Equal("approved", Assert.Single(fixture.Http.Results).Status);
    }

    [Fact]
    public async Task APromptPostedAfterTheUserTurnCannotAuthorizeThatEarlierTurn()
    {
        var initial = Snapshot("waiting", new WorkflowAction { Id = "ui-gate", Kind = "approval", Handler = "ui",
            AfterTurnId = "build-turn", ExpectedPhrase = "APPROVE UI" });
        using var fixture = new Fixture(initial, "APPROVE UI", gatePresented: false);
        fixture.Messages.Items.Add(new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.Assistant,
            Sequence = 4, WorkflowGateActionId = "ui-gate", Content = "Reply exactly: APPROVE UI" });
        await fixture.RunAsync();
        Assert.Empty(fixture.Http.Results);
    }

    [Fact]
    public async Task ExistingServerGeneratedPromptIdsAreRecognizedWithoutNewMetadata()
    {
        var proposal = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.Assistant,
            Sequence = 1, Content = "```mermaid\nflowchart LR\nApp-->Api\n```" };
        var initial = Snapshot("waiting", new WorkflowAction { Id = "approve", Kind = "approval", Handler = "architecture",
            AfterTurnId = "old-turn", ExpectedPhrase = "APPROVE ARCHITECTURE",
            Binding = new() { ["architectureHash"] = WorkflowEvidence.ArchitectureHash(proposal) } });
        using var fixture = new Fixture(initial, "APPROVE ARCHITECTURE", proposal, gatePresented: false);
        var id = "workflow-prompt-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("approve:old-run"))).ToLowerInvariant();
        fixture.Messages.Items.Add(new ChatMessage { Id = id, RunId = "old-run", WorkflowExecutionId = "execution-1",
            Role = MessageRole.Assistant, Sequence = 2, Content = "Reply exactly: APPROVE ARCHITECTURE" });
        await fixture.RunAsync();
        Assert.Equal("approved", Assert.Single(fixture.Http.Results).Status);
        Assert.NotNull(fixture.Messages.Items.Single(message => message.Id == "user-turn").WorkflowApproval);
    }

    [Fact]
    public async Task ARejectedPhraseIsNotAnApprovalForAnotherFlowsArchitecture()
    {
        var source = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.Tool,
            ToolSucceeded = true, Sequence = 1, Artifacts = new()
            { new Artifact { Id = "source-a", Kind = ArtifactKind.SourceZip, FileName = "demo-source.zip" } } };
        var proposal = new ChatMessage { WorkflowExecutionId = "execution-2", Role = MessageRole.Assistant,
            Sequence = 3, Content = "```mermaid\nflowchart LR\nApp-->NewApi\n```" };
        var initial = Snapshot("waiting", new WorkflowAction { Id = "ui-gate", Kind = "approval", Handler = "ui",
            AfterTurnId = "old-turn", ExpectedPhrase = "APPROVE UI" });
        using var fixture = new Fixture(initial, "APPROVE ARCHITECTURE", source, proposal);
        fixture.Messages.Items.Add(new ChatMessage { WorkflowExecutionId = "execution-2", Role = MessageRole.Tool,
            ToolSucceeded = true, Sequence = 2, Artifacts = new()
            { new Artifact { Id = "source-b", Kind = ArtifactKind.SourceZip, FileName = "demo-source.zip" } } });
        await fixture.RunAsync();
        Assert.Empty(fixture.Http.Results);
        Assert.Null(fixture.Messages.Items.Single(message => message.Id == "user-turn").WorkflowApproval);
        var scoped = WorkflowEvidence.ForExecution(await fixture.Messages.ListAsync("thread-1"), "iteration", "demo");
        Assert.False(WorkflowEvidence.Read(scoped).ContainsKey("approvedArchitectureHash"));
    }

    [Fact]
    public async Task UnverifiableHistoricalApprovalReplansBeforeEnteringSourceTools()
    {
        var proposal = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.Assistant,
            Sequence = 1, Content = "```mermaid\nflowchart LR\nApp-->Api\n```" };
        var rawApproval = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.User,
            Sequence = 2, Content = "APPROVE ARCHITECTURE" };
        var tool = new SourceTool();
        var initial = Snapshot("running", new WorkflowAction { Id = "implement", Kind = "agent", Handler = "model",
            ReplyPolicy = "source", Skills = new() { "software-factory" }, Tools = new() { tool.Name } });
        initial.Evidence["approvedArchitectureHash"] = WorkflowEvidence.ArchitectureHash(proposal);
        using var fixture = new Fixture(initial, "Change the button color", proposal, rawApproval, tools: new[] { tool });
        await fixture.RunAsync();
        Assert.Equal("replan", Assert.Single(fixture.Http.Results).Status);
        Assert.Equal(0, tool.Calls);
    }

    [Theory]
    [InlineData("ui", "APPROVE UI", false)]
    [InlineData("deployment", "DEPLOY demo", false)]
    [InlineData("ui", "APPROVE UI", true)]
    [InlineData("deployment", "DEPLOY demo", true)]
    public async Task PackageGatesRequireAVerifiableArchitectureReceipt(string handler, string phrase, bool accepted)
    {
        var proposal = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.Assistant,
            Sequence = 1, Content = "```mermaid\nflowchart LR\nApp-->Api\n```" };
        var rawApproval = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.User,
            Sequence = 2, Content = "APPROVE ARCHITECTURE" };
        if (accepted) rawApproval.WorkflowApproval = new()
        {
            ExecutionId = "execution-1", ActionId = "architecture-gate", AfterTurnId = "proposal-turn",
            Handler = "architecture", ExpectedPhrase = "APPROVE ARCHITECTURE",
            Binding = new() { ["architectureHash"] = WorkflowEvidence.ArchitectureHash(proposal) }
        };
        var initial = Snapshot("waiting", new WorkflowAction { Id = "package-gate", Kind = "approval", Handler = handler,
            AfterTurnId = "old-turn", ExpectedPhrase = phrase,
            Binding = new() { ["architectureHash"] = WorkflowEvidence.ArchitectureHash(proposal) } });
        initial.Evidence["approvedArchitectureHash"] = WorkflowEvidence.ArchitectureHash(proposal);
        using var fixture = new Fixture(initial, phrase, proposal, rawApproval);
        await fixture.RunAsync();
        Assert.Equal(accepted ? "approved" : "stale", Assert.Single(fixture.Http.Results).Status);
        Assert.Equal(0, fixture.Operations.Executions);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task NativeDeploymentPackageLoadingRequiresReceiptsOnlyForHarnessHistories(bool scoped, bool accepted)
    {
        var messages = new MemoryMessages();
        var execution = scoped ? "execution-1" : null;
        var proposal = new ChatMessage { WorkflowExecutionId = execution, Role = MessageRole.Assistant,
            Sequence = 1, Content = "```mermaid\nflowchart LR\nApp-->Api\n```" };
        var approval = new ChatMessage { WorkflowExecutionId = execution, Role = MessageRole.User,
            Sequence = 2, Content = "APPROVE ARCHITECTURE" };
        if (accepted) approval.WorkflowApproval = new()
        {
            ExecutionId = execution!, ActionId = "architecture-gate", AfterTurnId = "proposal-turn",
            Handler = "architecture", ExpectedPhrase = "APPROVE ARCHITECTURE",
            Binding = new() { ["architectureHash"] = WorkflowEvidence.ArchitectureHash(proposal) }
        };
        messages.Items.AddRange(new[] { proposal, approval, new ChatMessage { Id = "deploy-turn",
            WorkflowExecutionId = execution, Role = MessageRole.User, Sequence = 3, Content = "DEPLOY demo" } });
        using var services = new ServiceCollection().AddSingleton<IMessageRepository>(messages).BuildServiceProvider();
        var (packages, error) = await DeploymentPackages.LoadAsync(services.GetRequiredService<IServiceScopeFactory>(), null!,
            new AzureProjectDeploymentRequest { ProjectSlug = "demo", BackendPackageFileId = "backend", FrontendPackageFileId = "frontend" },
            new ToolContext("thread-1", "user-1", "run-1", "deploy-turn", execution, "demo"),
            UiApprovalMode.CoveredByMatchingPreview, CancellationToken.None);
        Assert.Null(packages);
        Assert.Contains(scoped && !accepted ? "APPROVE ARCHITECTURE" : "same successful build", error);
    }

    [Fact]
    public async Task AnUnboundImplementStageCannotAdoptAnExistingProjectViaUpdateWorkspace()
    {
        var alphaSource = new ChatMessage { WorkflowExecutionId = "alpha-flow", Role = MessageRole.Tool,
            ToolSucceeded = true, Sequence = 1, Artifacts = new()
            { new Artifact { Id = "alpha-source", Kind = ArtifactKind.SourceZip, FileName = "alpha-source.zip" } } };
        var proposal = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.Assistant,
            Sequence = 2, Content = "```mermaid\nflowchart LR\nBeta-->Api\n```" };
        var approval = new ChatMessage { WorkflowExecutionId = "execution-1", Role = MessageRole.User,
            Sequence = 3, Content = "APPROVE ARCHITECTURE", WorkflowApproval = new()
            {
                ExecutionId = "execution-1", ActionId = "architecture-gate", AfterTurnId = "proposal-turn",
                Handler = "architecture", ExpectedPhrase = "APPROVE ARCHITECTURE",
                Binding = new() { ["architectureHash"] = WorkflowEvidence.ArchitectureHash(proposal) }
            } };
        var updateTool = new UpdateStubTool();
        var initial = Snapshot("running", new WorkflowAction { Id = "implement", Kind = "agent", Handler = "model",
            ReplyPolicy = "source", Skills = new() { "software-factory" }, Tools = new() { updateTool.Name } });
        initial.Evidence["approvedArchitectureHash"] = WorkflowEvidence.ArchitectureHash(proposal);
        using var fixture = new Fixture(initial, "Implement Beta", alphaSource, proposal,
            tools: new[] { updateTool }, modelHandler: new UpdateModelHttp(), third: approval);
        await fixture.RunAsync();
        Assert.Equal(0, updateTool.Calls);
        Assert.Contains(fixture.Messages.Items, message => message.ToolSucceeded == false
            && message.Content.Contains("Select an existing project during intake"));
        Assert.False(Assert.Single(fixture.Http.Results).Ok);
    }

    [Theory]
    [InlineData("START building a todo app")]
    [InlineData("RESUME my career summary")]
    public async Task NormalMessagesStartingWithRoutingKeywordsRouteNormallyWhenNoFlowsAreActive(string content)
    {
        var routing = new WorkflowSnapshot { NeedsRouting = true, ActiveExecutions = new(),
            Workflows = new() { new WorkflowCatalogItem { Id = "software-factory" }, new WorkflowCatalogItem { Id = "conversation" } } };
        var model = new SourceModelHttp(route: true, routeTo: "software-factory");
        using var fixture = new Fixture(routing, content, modelHandler: model);
        fixture.Http.AfterOpen = Snapshot("completed");
        await fixture.RunAsync();
        Assert.NotNull(model.RequestBody);
        Assert.Contains(content, model.RequestBody);
        Assert.Equal("software-factory", fixture.Http.Opens.Last().GetProperty("workflowId").GetString());
    }

    private static WorkflowSnapshot Routing()
    {
        var first = Snapshot("waiting", new WorkflowAction { Id = "alpha-gate", Kind = "approval",
            Name = "architecture_approval", Handler = "architecture", ExpectedPhrase = "APPROVE ARCHITECTURE", AfterTurnId = "old-turn" });
        var second = Snapshot("waiting", new WorkflowAction { Id = "beta-gate", Kind = "approval",
            Name = "architecture_approval", Handler = "architecture", ExpectedPhrase = "APPROVE ARCHITECTURE", AfterTurnId = "old-turn" });
        second.ExecutionId = "execution-2";
        return new WorkflowSnapshot { NeedsRouting = true, ActiveExecutions = new() { first, second },
            Workflows = new() { new WorkflowCatalogItem { Id = "software-factory" }, new WorkflowCatalogItem { Id = "document" } } };
    }

    private static WorkflowSnapshot Snapshot(string status, WorkflowAction? action = null) => new()
    {
        ExecutionId = "execution-1", WorkflowId = "software-factory", WorkflowVersion = 2,
        Status = status, Action = action
    };

    private sealed class Fixture : IDisposable
    {
        public MemoryMessages Messages { get; } = new();
        public MemoryRuns Runs { get; } = new();
        public MemoryOperations Operations { get; } = new();
        public ScriptedHttp Http { get; }
        public AgentEventSubscription Subscription { get; }
        private readonly HttpClient _http;
        private readonly HttpClient? _modelHttp;
        private readonly LangGraphHarness _harness;

        public Fixture(WorkflowSnapshot initial, string userText, ChatMessage? first = null, ChatMessage? second = null,
            IEnumerable<IAgentTool>? tools = null, HttpMessageHandler? modelHandler = null, bool gatePresented = true,
            ChatMessage? third = null)
        {
            if (first is not null) Messages.Items.Add(first);
            if (second is not null) Messages.Items.Add(second);
            if (third is not null) Messages.Items.Add(third);
            if (gatePresented)
            {
                IEnumerable<WorkflowSnapshot> candidates = initial.NeedsRouting ? initial.ActiveExecutions : new[] { initial };
                foreach (var candidate in candidates.Where(item => item.Action?.Kind == "approval"))
                    Messages.Items.Add(new ChatMessage { Id = "workflow-prompt-test-" + candidate.Action!.Id,
                        WorkflowExecutionId = candidate.ExecutionId, Role = MessageRole.Assistant,
                        WorkflowGateActionId = candidate.Action.Id, Content = "Reply exactly: " + candidate.Action.ExpectedPhrase,
                        Sequence = Messages.Items.Select(message => message.Sequence).DefaultIfEmpty().Max() + 1 });
            }
            Messages.Items.Add(new ChatMessage { Id = "user-turn", Role = MessageRole.User, Content = userText,
                ThreadId = "thread-1", Sequence = Math.Max(3, Messages.Items.Select(message => message.Sequence).DefaultIfEmpty().Max() + 1) });
            Http = new ScriptedHttp(initial);
            _http = new HttpClient(Http);
            var options = Options.Create(new WorkflowHarnessOptions());
            var bus = new AgentEventBus();
            Subscription = bus.Subscribe("run-1");
            var registry = new ToolRegistry(tools ?? Array.Empty<IAgentTool>());
            var skills = new AgentSkillRegistry(new[] { new SoftwareFactorySkill() });
            WorkflowModel? model = null;
            if (modelHandler is not null)
            {
                _modelHttp = new HttpClient(modelHandler);
                var responses = new ResponsesClient(new ApiKeyCredential("test-only"), new ResponsesClientOptions
                { Endpoint = new Uri("https://model.test/v1"), Transport = new HttpClientPipelineTransport(_modelHttp) });
                var modelOptions = Options.Create(new AzureOpenAiOptions { MaxToolIterations = 4 });
                model = new WorkflowModel(responses, new ContextManager(responses, modelOptions, NullLogger<ContextManager>.Instance),
                    Messages, registry, skills, null!, modelOptions);
            }
            _harness = new LangGraphHarness(new WorkflowClient(_http, options), model!, Operations, Messages, Runs,
                bus, registry, skills,
                options, NullLogger<LangGraphHarness>.Instance);
        }

        public Task RunAsync() => _harness.RunAsync(new AgentRunRequest("run-1", "thread-1", "user-1"), CancellationToken.None);
        public void Dispose() { Subscription.Dispose(); _http.Dispose(); _modelHttp?.Dispose(); }
    }

    private sealed class ScriptedHttp(WorkflowSnapshot initial) : HttpMessageHandler
    {
        public WorkflowSnapshot? AfterOpen { get; set; }
        public WorkflowSnapshot AfterResume { get; set; } = Snapshot("completed");
        public List<WorkflowResult> Results { get; } = new();
        public List<JsonElement> Opens { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var resume = request.RequestUri!.AbsolutePath.EndsWith("/resume", StringComparison.Ordinal);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var snapshot = initial;
            if (resume)
            {
                Results.Add(body.RootElement.GetProperty("result").Deserialize<WorkflowResult>(JsonDefaults.Options)!);
                snapshot = AfterResume;
            }
            else
            {
                Opens.Add(body.RootElement.Clone());
                if (body.RootElement.TryGetProperty("executionId", out _) || body.RootElement.TryGetProperty("workflowId", out _))
                    snapshot = AfterOpen ?? initial;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(snapshot, JsonDefaults.Options)) };
        }
    }

    private sealed class MemoryOperations : IWorkflowOperations
    {
        public WorkflowResult? Cached { get; set; }
        public int Executions { get; private set; }
        public async Task<WorkflowResult> ExecuteOnceAsync(string userId, string threadId, string executionId,
            string actionId, string runId, Func<WorkflowAttempt, Task<WorkflowResult>> execute, CancellationToken ct)
        {
            if (Cached is not null) return Cached;
            Executions++;
            return await WorkflowOperations.ExecuteAttemptAsync(new WorkflowOperation(), execute, _ => Task.CompletedTask, ct);
        }
    }

    private sealed class CaptureTool : IAgentTool
    {
        public string Name => "generate_docx";
        public string Description => "Capture a structured document spec.";
        public string ParametersSchema => "{}";
        public int Calls { get; private set; }
        public JsonElement Arguments { get; private set; }
        public Task<ToolResult> ExecuteAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
        { Calls++; Arguments = arguments.Clone(); return Task.FromResult(ToolResult.Ok("Captured")); }
    }

    private sealed class SourceTool : IAgentTool
    {
        public string Name => "create_project_workspace";
        public string Description => "Save source.";
        public string ParametersSchema => "{\"type\":\"object\"}";
        public int Calls { get; private set; }
        public Task<ToolResult> ExecuteAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
        {
            Calls++;
            var slug = arguments.GetProperty("projectSlug").GetString();
            return Task.FromResult(ToolResult.Ok("Source saved", new Artifact
            { Id = "source-" + slug, Kind = ArtifactKind.SourceZip, FileName = slug + "-source.zip" }));
        }

    }

    private sealed class WorkspaceReadTool : IAgentTool
    {
        public IMessageRepository Messages { get; set; } = null!;
        public string Name => "read_project_workspace";
        public string Description => "Read project source.";
        public string ParametersSchema => "{\"type\":\"object\",\"properties\":{\"sourceArchiveFileId\":{\"type\":\"string\"}},\"required\":[\"sourceArchiveFileId\"]}";
        public string? SourceId { get; private set; }
        public async Task<ToolResult> ExecuteAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
        {
            var history = await context.ReadHistoryAsync(Messages, ct);
            var requested = arguments.GetProperty("sourceArchiveFileId").GetString();
            SourceId = history.SelectMany(message => message.Artifacts).SingleOrDefault(artifact =>
                artifact.Kind == ArtifactKind.SourceZip && artifact.Id == requested)?.Id;
            return SourceId is null ? ToolResult.Fail("Source not found") : ToolResult.Ok("Source found");
        }
    }

    private sealed class UpdateStubTool : IAgentTool
    {
        public string Name => "update_project_workspace";
        public string Description => "Update source.";
        public string ParametersSchema => "{\"type\":\"object\"}";
        public int Calls { get; private set; }
        public Task<ToolResult> ExecuteAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
        { Calls++; return Task.FromResult(ToolResult.Ok("Updated")); }
    }

    private sealed class UpdateModelHttp : HttpMessageHandler
    {
        private int _calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var call = ++_calls;
            var completed = JsonSerializer.Serialize(new
            {
                type = "response.completed", sequence_number = 1,
                response = new
                {
                    id = $"response-{call}", @object = "response", created_at = 0, status = "completed", model = "test-model",
                    output = new[] { new { type = "function_call", id = $"item-{call}", call_id = $"call-{call}", status = "completed",
                        name = call == 1 ? "update_project_workspace" : "complete_workflow_stage",
                        arguments = call == 1
                            ? "{\"projectSlug\":\"alpha\",\"sourceArchiveFileId\":\"alpha-source\",\"files\":[]}"
                            : "{\"status\":\"complete\",\"reply\":\"Done\"}" } }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                $"event: response.completed\ndata: {completed}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }

    private sealed class SourceModelHttp(bool route = false, string routeTo = "__resume_current") : HttpMessageHandler
    {
        private int _calls;
        public string? RequestBody { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(ct);
            var call = ++_calls;
            var completed = JsonSerializer.Serialize(new
            {
                type = "response.completed", sequence_number = 1,
                response = new
                {
                    id = $"response-{call}", @object = "response", created_at = 0, status = "completed", model = "test-model",
                    output = new[] { new { type = "function_call", id = $"item-{call}", call_id = $"call-{call}", status = "completed",
                        name = route ? "select_workflow" : call < 3 ? "create_project_workspace" : "complete_workflow_stage",
                        arguments = route ? JsonSerializer.Serialize(new { workflowId = routeTo })
                            : call < 3 ? JsonSerializer.Serialize(new { projectSlug = call == 1 ? "alpha" : "beta" })
                            : "{\"status\":\"complete\",\"reply\":\"Saved\"}" } }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                $"event: response.completed\ndata: {completed}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }

    private sealed class MemoryMessages : IMessageRepository
    {
        public List<ChatMessage> Items { get; } = new();
        public Task<IReadOnlyList<ChatMessage>> ListAsync(string threadId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ChatMessage>>(Items.OrderBy(message => message.Sequence).ToArray());
        public Task<ChatMessage> AddAsync(ChatMessage message, CancellationToken ct = default)
        { Items.Add(message); return Task.FromResult(message); }
        public Task<ChatMessage> UpsertAsync(ChatMessage message, CancellationToken ct = default)
        {
            var index = Items.FindIndex(item => item.Id == message.Id);
            if (index >= 0) Items[index] = message;
            else Items.Add(message);
            return Task.FromResult(message);
        }
        public Task<ChatMessage?> GetAsync(string threadId, string messageId, CancellationToken ct = default)
            => Task.FromResult(Items.FirstOrDefault(message => message.Id == messageId));
        public Task<long> GetNextSequenceAsync(string threadId, CancellationToken ct = default)
            => Task.FromResult(Items.Select(message => message.Sequence).DefaultIfEmpty().Max() + 1);
        public Task DeleteByThreadAsync(string threadId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class MemoryRuns : IRunRepository
    {
        public AgentRun Run { get; private set; } = new() { Id = "run-1", ThreadId = "thread-1", UserId = "user-1", UserMessageId = "user-turn" };
        public Task<AgentRun?> GetAsync(string threadId, string runId, CancellationToken ct = default) => Task.FromResult<AgentRun?>(Run);
        public Task<AgentRun> UpsertAsync(AgentRun run, CancellationToken ct = default)
        { Run = run; return Task.FromResult(run); }
        public Task<AgentRun> CreateAsync(AgentRun run, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteByThreadAsync(string threadId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
