using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MnaiWork.Api.Agent.Skills;
using MnaiWork.Api.Agent.Tools;
using MnaiWork.Api.Configuration;
using MnaiWork.Api.Data;
using MnaiWork.Api.Infrastructure;
using MnaiWork.Api.Models;
using Microsoft.Extensions.Options;

namespace MnaiWork.Api.Agent.Workflows;

public sealed class LangGraphHarness
{
    private readonly WorkflowClient _client;
    private readonly WorkflowModel _model;
    private readonly IWorkflowOperations _operations;
    private readonly IMessageRepository _messages;
    private readonly IRunRepository _runs;
    private readonly IAgentEventBus _bus;
    private readonly ToolRegistry _tools;
    private readonly AgentSkillRegistry _skills;
    private readonly WorkflowHarnessOptions _options;
    private readonly ILogger<LangGraphHarness> _logger;

    public LangGraphHarness(WorkflowClient client, WorkflowModel model, IWorkflowOperations operations,
        IMessageRepository messages, IRunRepository runs, IAgentEventBus bus, ToolRegistry tools,
        AgentSkillRegistry skills, IOptions<WorkflowHarnessOptions> options, ILogger<LangGraphHarness> logger)
    {
        _client = client; _model = model; _operations = operations; _messages = messages; _runs = runs;
        _bus = bus; _tools = tools; _skills = skills; _options = options.Value; _logger = logger;
    }

    public async Task RunAsync(AgentRunRequest request, CancellationToken ct)
    {
        var run = await _runs.GetAsync(request.ThreadId, request.RunId, ct);
        if (run is null) return;
        long sequence = 0;
        void Emit(AgentEvent entry) => _bus.Publish(run.Id, entry with { RunId = run.Id, Seq = Interlocked.Increment(ref sequence) });
        try
        {
            if (run.UserId != request.UserId) throw new InvalidOperationException("Run owner mismatch.");
            var user = await CurrentUserMessageAsync(run, ct);
            run.UserMessageId = user.Id;
            run.Status = RunStatus.Running;
            await _runs.UpsertAsync(run, ct);
            Emit(new AgentEvent { Type = "run", Status = "running" });
            var snapshot = await _client.OpenAsync(run, user.Id, ct);
            if (snapshot.NeedsRouting)
            {
                var active = snapshot.ActiveExecutions.ToList();
                if (active.Count == 0 && snapshot.ActiveExecution is { } legacy) active.Add(legacy);
                active = active.Where(item => (item.Status is "running" or "waiting") && item.Action is not null).ToList();
                var command = RoutingCommand(user.Content);
                WorkflowSnapshot? selected = null;
                string? workflow = null;
                if (command[0] == "RESUME" && active.Count > 0)
                    selected = command.Length == 2 ? active.SingleOrDefault(item => item.ExecutionId == command[1]) : null;
                else if (command[0] == "START" && (active.Count > 0
                    || command.Length >= 2 && snapshot.Workflows.Any(item => item.Id == command[1])))
                    workflow = command.Length >= 2 ? snapshot.Workflows.FirstOrDefault(item => item.Id == command[1])?.Id : null;
                else
                {
                    var previous = (await _messages.ListAsync(run.ThreadId, ct))
                        .LastOrDefault(message => message.Role == MessageRole.User && message.Id != user.Id);
                    if (previous?.WorkflowExecutionId is { } chosen && IsSelection(previous.Content, chosen))
                        selected = active.SingleOrDefault(item => item.ExecutionId == chosen);
                    if (selected is null && active.Count <= 1)
                    {
                        var current = active.SingleOrDefault();
                        var route = current?.Action is { } pending && (current.Status != "waiting"
                            || user.Content.Trim() == pending.ExpectedPhrase || IsApprovalCommand(user.Content))
                            ? "__resume_current" : await _model.RouteAsync(user, snapshot.Workflows, current, ct);
                        if (route == "__resume_current") selected = current;
                        else workflow = route;
                    }
                }
                if (selected is null && workflow is null)
                {
                    var history = await _messages.ListAsync(run.ThreadId, ct);
                    var choices = "Select a workflow without approving or answering its pending gate:\n"
                        + string.Join("\n", active.Select(item =>
                        {
                            var original = history.FirstOrDefault(message => message.Role == MessageRole.User
                                && message.WorkflowExecutionId == item.ExecutionId)?.Content ?? "";
                            return $"- RESUME {item.ExecutionId} ({item.WorkflowId}, {item.Action?.Name}"
                                + (item.Evidence.TryGetValue("projectSlug", out var project) ? $", {project}" : "") + ") "
                                + original[..Math.Min(original.Length, 200)].Replace('\r', ' ').Replace('\n', ' ');
                        }))
                        + "\nTo start a separate task, send START <workflowId> followed by your request. Registered workflows: "
                        + string.Join(", ", snapshot.Workflows.Select(item => item.Id));
                    await PublishAsync(run, choices, Emit, "workflow-routing-" + run.Id, ct);
                    run.Status = RunStatus.Completed;
                    run.Error = null;
                    await _runs.UpsertAsync(run, ct);
                    Emit(new AgentEvent { Type = "run", Status = "completed" });
                    return;
                }
                if (selected is not null) run.WorkflowExecutionId = selected.ExecutionId;
                else run.WorkflowId = workflow;
                snapshot = await _client.OpenAsync(run, user.Id, ct);
            }
            run.WorkflowId = snapshot.WorkflowId;
            run.WorkflowVersion = snapshot.WorkflowVersion;
            run.WorkflowExecutionId = snapshot.ExecutionId;
            await _runs.UpsertAsync(run, ct);
            if (user.WorkflowExecutionId is not null && user.WorkflowExecutionId != snapshot.ExecutionId)
                throw new InvalidOperationException("A user turn cannot switch workflow executions.");
            user.WorkflowExecutionId = snapshot.ExecutionId;
            await _messages.UpsertAsync(user, ct);
            // A lost acknowledgement can expose a gate that the previous run never presented.
            var initialApprovalId = snapshot.Action?.Kind == "approval" && !IsSelection(user.Content, snapshot.ExecutionId)
                && (string.IsNullOrEmpty(snapshot.Action.ExpectedPhrase)
                    || await WasPresentedAsync(run, snapshot.Action, user, ct))
                ? snapshot.Action.Id : null;

            for (var index = 0; ; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (snapshot.Status is "completed" or "failed")
                {
                    run.Status = snapshot.Status == "completed" ? RunStatus.Completed : RunStatus.Failed;
                    run.Error = snapshot.Error;
                    break;
                }
                if (index >= _options.MaxActionsPerRun) throw new InvalidOperationException("Graph action budget exhausted; no actions were replayed.");
                var action = snapshot.Action ?? throw new InvalidOperationException("Workflow has no pending action.");
                _logger.LogInformation("Workflow {Workflow}@{Version} execution {Execution} node {Node}",
                    run.WorkflowId, run.WorkflowVersion, run.WorkflowExecutionId, action.Name);
                user = await CurrentUserMessageAsync(run, ct);
                WorkflowResult result;
                if (action.Kind == "approval")
                {
                    if (action.Id != initialApprovalId || user.Id == action.AfterTurnId
                        || IsApprovalCommand(user.Content) && user.Content.Trim() != action.ExpectedPhrase)
                    {
                        var prompt = string.IsNullOrEmpty(action.ExpectedPhrase) ? action.Instructions
                            : (action.Instructions + "\nReply exactly: " + action.ExpectedPhrase).Trim();
                        await PublishAsync(run, prompt, Emit, "workflow-prompt-" + Hash(action.Id + ":" + run.Id), ct, action.Id);
                        run.Status = RunStatus.Completed;
                        break;
                    }
                    result = await ApprovalAsync(run, action, user, snapshot.Evidence, ct);
                }
                else
                {
                    var currentSnapshot = snapshot;
                    result = await _operations.ExecuteOnceAsync(run.UserId, run.ThreadId, snapshot.ExecutionId, action.Id, run.Id,
                        attempt => ExecuteAsync(run, action, currentSnapshot.Evidence, user, attempt, Emit, ct), ct);
                }
                snapshot = await _client.ResumeAsync(run, action, result, ct);
            }
            await _runs.UpsertAsync(run, ct);
            if (run.Status == RunStatus.Failed)
                Emit(new AgentEvent { Type = "error", Error = run.Error ?? "Workflow stage failed." });
            Emit(new AgentEvent { Type = "run", Status = run.Status == RunStatus.Completed ? "completed" : "failed", Error = run.Error });
        }
        catch (WorkflowApprovalRequiredException ex)
        {
            await PublishAsync(run, ex.Message, Emit, "workflow-reconfirm-" + run.Id, ct);
            run.Status = RunStatus.Completed;
            run.Error = null;
            await _runs.UpsertAsync(run, ct);
            Emit(new AgentEvent { Type = "run", Status = "completed" });
        }
        catch (Exception ex)
        {
            run.Status = ex is OperationCanceledException ? RunStatus.Canceled : RunStatus.Failed;
            run.Error = ex.Message;
            _logger.LogError(ex, "Workflow run {RunId} stopped without legacy fallback.", run.Id);
            try { await _runs.UpsertAsync(run, CancellationToken.None); }
            catch (Exception persistError) { _logger.LogError(persistError, "Cannot persist workflow run {RunId}.", run.Id); }
            Emit(new AgentEvent { Type = "error", Error = run.Error });
            Emit(new AgentEvent { Type = "run", Status = run.Status == RunStatus.Canceled ? "canceled" : "failed", Error = run.Error });
        }
        finally
        {
            _skills.ClearRun(run.Id);
            Emit(new AgentEvent { Type = "done" });
            _bus.Complete(run.Id);
        }
    }

    private async Task<WorkflowResult> ExecuteAsync(AgentRun run, WorkflowAction action,
        IReadOnlyDictionary<string, string> evidence, ChatMessage user, WorkflowAttempt attempt,
        Action<AgentEvent> emit, CancellationToken ct)
    {
        if (action.Kind == "tool" && action.Handler is ("preview_azure_project" or "deploy_azure_project")
            && user.Id != action.AfterTurnId)
        {
            if (run.WorkflowId == "software-factory" && run.WorkflowVersion >= 2)
                return new WorkflowResult { Ok = true, Status = "needs_input", TurnId = user.Id };
            var phrase = action.Handler == "preview_azure_project" ? SoftwareFactoryApprovals.UiPhrase
                : "DEPLOY " + action.Arguments["projectSlug"].GetString();
            if (user.Content.Trim() != phrase) throw new WorkflowApprovalRequiredException(phrase);
        }
        foreach (var name in action.Skills)
            if (!_skills.TryLoad(run.Id, name, out _)) throw new InvalidOperationException($"Unknown workflow skill: {name}.");
        var stageEvidence = new Dictionary<string, string>(evidence);
        if (!stageEvidence.ContainsKey("projectSlug"))
        {
            var selected = WorkflowEvidence.SelectedProject(await _messages.ListAsync(run.ThreadId, ct), run.WorkflowExecutionId!);
            if (selected is not null) stageEvidence["projectSlug"] = selected;
        }
        var selectProject = run.WorkflowId == "software-factory" && action.Name == "intake";
        if (run.WorkflowId == "software-factory" && action.Kind == "agent" && action.ReplyPolicy == "source")
        {
            var scoped = WorkflowEvidence.ForExecution(await _messages.ListAsync(run.ThreadId, ct), run.WorkflowExecutionId!,
                stageEvidence.GetValueOrDefault("projectSlug"));
            var current = WorkflowEvidence.Read(scoped, stageEvidence.GetValueOrDefault("projectSlug"));
            if (!evidence.TryGetValue("approvedArchitectureHash", out var approvedSourceArchitecture)
                || current.GetValueOrDefault("architectureHash") != approvedSourceArchitecture
                || current.GetValueOrDefault("approvedArchitectureHash") != approvedSourceArchitecture)
                return new WorkflowResult { Ok = true, Status = "replan", TurnId = user.Id, Evidence = current };
        }
        var status = "complete";
        ToolResult? toolResult = null;
        if (action.Kind == "agent")
        {
            (string Status, string Reply) stage;
            try
            {
                stage = await _model.ExecuteAsync(run, action, stageEvidence,
                    (name, args) => ExecuteToolAsync(run, name, args, stageEvidence, selectProject, attempt, emit, ct), ct);
            }
            catch (WorkflowBudgetException ex)
            {
                stage = ("needs_input", ex.Message);
            }
            await CurrentUserMessageAsync(run, ct);
            status = stage.Status;
            // Implementation chatter is not build evidence. Show real tool/artifact events, then
            // let the deterministic build node decide whether a success can be reported.
            if (action.ReplyPolicy is not ("internal" or "source") || status == "needs_input")
                await PublishAsync(run, stage.Reply, emit, null, ct);
        }
        else if (action.Kind == "tool")
        {
            var arguments = JsonSerializer.SerializeToElement(action.Arguments, JsonDefaults.Options);
            toolResult = await ExecuteToolAsync(run, action.Handler, arguments, stageEvidence, selectProject, attempt, emit, ct);
            if (action.Handler is "preview_azure_project" or "deploy_azure_project"
                || action.Handler == "build_test_project" && !toolResult.Success)
                await PublishAsync(run, toolResult.Output, emit, null, ct);
        }
        else if (action.Kind != "method" || action.Handler != "validate_current_build")
            throw new InvalidOperationException("Unknown workflow action handler.");

        var history = WorkflowEvidence.ForExecution(await _messages.ListAsync(run.ThreadId, ct), run.WorkflowExecutionId!,
            stageEvidence.GetValueOrDefault("projectSlug"));
        var actual = WorkflowEvidence.Read(history, stageEvidence.GetValueOrDefault("projectSlug"));
        var ok = toolResult?.Success ?? true;
        if (action.ReplyPolicy == "source" && status is not ("replan" or "needs_input")
            && !evidence.ContainsKey("sourceArchiveFileId")
            && !history.Any(message => message.RunId == run.Id && message.Role == MessageRole.Tool
                && message.ToolSucceeded == true && message.Artifacts.Any(artifact => artifact.Kind == ArtifactKind.SourceZip)))
            ok = false;
        if (action.Kind == "method" || action.Handler == "build_test_project")
            ok &= WorkflowEvidence.IsCurrentBuild(actual);
        if (action.Kind == "method" && (!evidence.TryGetValue("approvedArchitectureHash", out var approved)
            || actual.GetValueOrDefault("architectureHash") != approved || actual.GetValueOrDefault("approvedArchitectureHash") != approved))
        {
            ok = false;
            status = "replan";
        }
        if (action.ReplyPolicy == "architecture")
        {
            var latest = ContextManager.FindLatestArchitecture(history);
            if (latest?.RunId != run.Id || !actual.ContainsKey("architectureHash")) status = "needs_input";
            actual = actual.Where(pair => pair.Key == "architectureHash").ToDictionary(pair => pair.Key, pair => pair.Value);
        }
        if (action.Handler == "preview_azure_project") ok &= actual.ContainsKey("deploymentFingerprint");
        return new WorkflowResult
        {
            Ok = ok, Status = status, TurnId = user.Id, Evidence = actual,
            Repairable = toolResult is not null && AgentRunWorkflow.RequiresCodeRepair(toolResult),
            FailureSignature = toolResult?.Success == false ? Truncate(AgentRunWorkflow.GetFailureSignature(toolResult.Output), 2000) : null,
            Error = ok ? null : Truncate(toolResult?.Output ?? "Current source/build evidence is incomplete.", 4000)
        };
    }

    private async Task<ToolResult> ExecuteToolAsync(AgentRun run, string name, JsonElement args,
        Dictionary<string, string> evidence, bool selectProject, WorkflowAttempt attempt, Action<AgentEvent> emit, CancellationToken ct)
    {
        await CurrentUserMessageAsync(run, ct);
        emit(new AgentEvent { Type = "tool", Tool = name, ToolStatus = "started" });
        string? sourceProject = null;
        if (name == "read_project_workspace" && args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("sourceArchiveFileId", out var sourceId) && sourceId.ValueKind == JsonValueKind.String)
            sourceProject = WorkflowEvidence.ProjectForSource(await _messages.ListAsync(run.ThreadId, ct), sourceId.GetString()!);
        ToolResult result;
        if (!_skills.IsToolAvailable(run.Id, name) || !_tools.TryGet(name, out var tool))
            result = ToolResult.Fail("This tool is not registered or its server-side skill is not loaded.");
        else if (evidence.TryGetValue("projectSlug", out var slug)
            && (sourceProject is not null && sourceProject != slug
                || args.ValueKind == JsonValueKind.Object && args.TryGetProperty("projectSlug", out var selected)
                    && (selected.ValueKind != JsonValueKind.String || selected.GetString() != slug)))
            result = ToolResult.Fail("A workflow execution cannot switch project slugs.");
        else if (!evidence.ContainsKey("projectSlug") && name == "update_project_workspace")
            result = ToolResult.Fail("Select an existing project during intake or create a workspace before updating source.");
        else
        {
            var toolProject = evidence.GetValueOrDefault("projectSlug") ?? sourceProject;
            if (toolProject is null && name is ("create_project_workspace" or "build_test_project" or "preview_azure_project" or "deploy_azure_project")
                && args.ValueKind == JsonValueKind.Object
                && args.TryGetProperty("projectSlug", out var requestedProject) && requestedProject.ValueKind == JsonValueKind.String)
                toolProject = requestedProject.GetString();
            if (name is not ("list_my_files" or "read_my_file" or "read_attachment" or "get_deployment_profile"
                or "read_project_workspace" or "list_azure_project_resources" or "get_azure_project_resource" or "preview_azure_project"))
                attempt.MarkSideEffect();
            result = await tool.ExecuteAsync(args, new ToolContext(run.ThreadId, run.UserId, run.Id, run.UserMessageId,
                run.WorkflowExecutionId, toolProject), ct);
        }
        var message = new ChatMessage
        {
            ThreadId = run.ThreadId, RunId = run.Id, WorkflowExecutionId = run.WorkflowExecutionId, Role = MessageRole.Tool, ToolName = name,
            ToolArguments = name is "build_test_project" or "preview_azure_project" or "deploy_azure_project"
                || selectProject && name == "read_project_workspace" && result.Success ? args.Clone() : null,
            ToolSucceeded = result.Success, Content = result.Output, Artifacts = result.Artifacts.ToList(),
            Sequence = await _messages.GetNextSequenceAsync(run.ThreadId, ct)
        };
        await _messages.AddAsync(message, ct);
        if (result.Success && selectProject && sourceProject is not null) evidence.TryAdd("projectSlug", sourceProject);
        if (result.Success && name is ("create_project_workspace" or "update_project_workspace"))
        {
            var source = result.Artifacts.FirstOrDefault(artifact => artifact.Kind == ArtifactKind.SourceZip
                && artifact.FileName.EndsWith("-source.zip", StringComparison.Ordinal));
            if (source is not null) evidence.TryAdd("projectSlug", source.FileName[..^"-source.zip".Length]);
        }
        emit(new AgentEvent { Type = "tool", Tool = name, MessageId = message.Id,
            ToolStatus = result.Success ? "completed" : "failed", Summary = result.Output });
        foreach (var artifact in result.Artifacts) emit(new AgentEvent { Type = "artifact", MessageId = message.Id, Artifact = artifact });
        return result;
    }

    private async Task<WorkflowResult> ApprovalAsync(AgentRun run, WorkflowAction action, ChatMessage user,
        IReadOnlyDictionary<string, string> evidence, CancellationToken ct)
    {
        var history = WorkflowEvidence.ForExecution(await _messages.ListAsync(run.ThreadId, ct), run.WorkflowExecutionId!,
            evidence.GetValueOrDefault("projectSlug"));
        var actual = WorkflowEvidence.Read(history, evidence.GetValueOrDefault("projectSlug"));
        var stale = action.Binding.Any(pair => actual.GetValueOrDefault(pair.Key) != pair.Value);
        if (run.WorkflowId == "software-factory" && (action.Handler is "ui" or "deployment" || action.Name == "visual_input"))
            stale |= !evidence.TryGetValue("approvedArchitectureHash", out var approvedArchitecture)
                || actual.GetValueOrDefault("architectureHash") != approvedArchitecture
                || actual.GetValueOrDefault("approvedArchitectureHash") != approvedArchitecture;
        var approved = !stale && (string.IsNullOrEmpty(action.ExpectedPhrase) || user.Content.Trim() == action.ExpectedPhrase);
        if (approved && action.Handler == "architecture")
        {
            approved = action.ExpectedPhrase == SoftwareFactoryApprovals.ArchitecturePhrase
                && action.Binding.TryGetValue("architectureHash", out var hash)
                && hash == actual.GetValueOrDefault("architectureHash");
            if (approved)
            {
                if (user.WorkflowApproval is { } previous && previous.ActionId != action.Id)
                    throw new InvalidOperationException("A user turn cannot authorize another architecture gate.");
                user.WorkflowApproval = new WorkflowApprovalReceipt
                {
                    ExecutionId = run.WorkflowExecutionId!, ActionId = action.Id, AfterTurnId = action.AfterTurnId,
                    Handler = action.Handler, ExpectedPhrase = action.ExpectedPhrase, Binding = new(action.Binding)
                };
                await _messages.UpsertAsync(user, ct);
                actual["approvedArchitectureHash"] = action.Binding["architectureHash"];
            }
        }
        return new WorkflowResult { Ok = true, TurnId = user.Id, Evidence = actual,
            Status = stale ? "stale" : approved ? "approved" : "feedback" };
    }

    private async Task<bool> WasPresentedAsync(AgentRun run, WorkflowAction action, ChatMessage user, CancellationToken ct) =>
        (await _messages.ListAsync(run.ThreadId, ct)).Any(message => message.Role == MessageRole.Assistant
            && message.WorkflowExecutionId == run.WorkflowExecutionId && message.Sequence < user.Sequence
            && (message.WorkflowGateActionId == action.Id || message.WorkflowGateActionId is null && message.RunId is not null
                && message.Id == "workflow-prompt-" + Hash(action.Id + ":" + message.RunId)));

    private async Task<ChatMessage> CurrentUserMessageAsync(AgentRun run, CancellationToken ct)
    {
        if (run.UserMessageId is null) throw new InvalidOperationException("Workflow runs require a persisted user-message anchor. Drain legacy runs before enabling the harness.");
        var latest = (await _messages.ListAsync(run.ThreadId, ct)).LastOrDefault(message => message.Role == MessageRole.User)
            ?? throw new InvalidOperationException("Workflow has no user message.");
        if (latest.Id != run.UserMessageId)
            throw new InvalidOperationException("A newer user turn superseded this run. No later approval will be consumed by an earlier run.");
        return latest;
    }

    private async Task PublishAsync(AgentRun run, string content, Action<AgentEvent> emit, string? id, CancellationToken ct,
        string? gateActionId = null)
    {
        if (string.IsNullOrWhiteSpace(content) || id is not null && await _messages.GetAsync(run.ThreadId, id, ct) is not null) return;
        var message = new ChatMessage { Id = id ?? Guid.NewGuid().ToString("N"), ThreadId = run.ThreadId, RunId = run.Id,
            WorkflowExecutionId = run.WorkflowExecutionId,
            WorkflowGateActionId = gateActionId,
            Role = MessageRole.Assistant, Content = content, Sequence = await _messages.GetNextSequenceAsync(run.ThreadId, ct) };
        await _messages.AddAsync(message, ct);
        emit(new AgentEvent { Type = "message", MessageId = message.Id, Role = "assistant" });
        emit(new AgentEvent { Type = "message_done", MessageId = message.Id, Content = content });
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string Truncate(string value, int limit) => value[..Math.Min(value.Length, limit)];
    private static string[] RoutingCommand(string content) => content.Trim().Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries)
        is { Length: > 0 } parts ? parts : new[] { "" };
    private static bool IsSelection(string content, string executionId) => RoutingCommand(content)
        is ["RESUME", var selected] && selected == executionId;
    private static bool IsApprovalCommand(string content) => new[] { "APPROVE ", "DEPLOY ", "CONTINUE REPAIR " }
        .Any(prefix => content.Trim().StartsWith(prefix, StringComparison.Ordinal));
}
