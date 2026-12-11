using System.Text.Json;
using MnaiWork.Api.Agent.Tools;
using MnaiWork.Api.Agent.Workflows;
using MnaiWork.Api.Configuration;
using MnaiWork.Api.Models;
using Xunit;

namespace MnaiWork.Api.Tests;

public sealed class WorkflowEvidenceTests
{
    [Fact]
    public void PackagesAreRejectedAfterSourceChangesOrALaterBuildFails()
    {
        var (source, build) = SuccessfulBuild();
        var history = new List<ChatMessage> { source, build };
        Assert.Null(SoftwareFactoryApprovals.ValidateBuildPackages(history, build, "demo"));
        var revised = Source("source-2", 3);
        history.Add(revised);
        Assert.Contains("latest source", SoftwareFactoryApprovals.ValidateBuildPackages(history, build, "demo"));
        Assert.False(WorkflowEvidence.IsCurrentBuild(WorkflowEvidence.Read(history, "demo")));
        history.Remove(revised);
        var failure = new ChatMessage { Sequence = 3, Role = MessageRole.Tool,
            ToolName = "build_test_project", ToolSucceeded = false,
            ToolArguments = JsonSerializer.SerializeToElement(new { projectSlug = "demo", sourceArchiveFileId = "source-1" }) };
        history.Add(failure);
        Assert.NotNull(SoftwareFactoryApprovals.ValidateBuildPackages(history, build, "demo"));
        Assert.False(WorkflowEvidence.IsCurrentBuild(WorkflowEvidence.Read(history, "demo")));
    }

    [Fact]
    public void ABuildWithoutPersistedSourceArgumentsIsNotDeploymentEvidence()
    {
        var (source, build) = SuccessfulBuild();
        build.ToolArguments = null;
        Assert.NotNull(SoftwareFactoryApprovals.ValidateBuildPackages(new[] { source, build }, build, "demo"));
        Assert.False(WorkflowEvidence.IsCurrentBuild(WorkflowEvidence.Read(new[] { source, build }, "demo")));
    }

    [Fact]
    public void EvidenceDoesNotMixProjectsOrReturnPartialPackageSets()
    {
        var (source, build) = SuccessfulBuild();
        var other = Source("other-source", 3);
        other.Artifacts[0].FileName = "other-source.zip";
        var history = new[] { source, build, other };
        var evidence = WorkflowEvidence.Read(history, "demo");
        Assert.Equal("source-1", evidence["sourceArchiveFileId"]);
        Assert.True(WorkflowEvidence.IsCurrentBuild(evidence));
        build.Artifacts.RemoveAll(artifact => artifact.FileName == "demo-ui-mobile.png");
        evidence = WorkflowEvidence.Read(history, "demo");
        Assert.False(WorkflowEvidence.IsCurrentBuild(evidence));
        Assert.False(evidence.ContainsKey("backendPackageFileId"));
    }

    [Fact]
    public void ArchitectureApprovalIsBoundToTheActualLatestDiagram()
    {
        var architecture = new ChatMessage { Sequence = 1, Role = MessageRole.Assistant,
            Content = "```mermaid\nflowchart LR\nA-->B\n```" };
        var approval = new ChatMessage { Sequence = 2, Role = MessageRole.User, Content = "APPROVE ARCHITECTURE" };
        var first = WorkflowEvidence.Read(new[] { architecture, approval });
        Assert.Equal(first["architectureHash"], first["approvedArchitectureHash"]);
        var revision = new ChatMessage { Sequence = 3, Role = MessageRole.Assistant,
            Content = "```mermaid\nflowchart LR\nA-->C\n```" };
        var revised = WorkflowEvidence.Read(new[] { architecture, approval, revision });
        Assert.NotEqual(first["architectureHash"], revised["architectureHash"]);
        Assert.False(revised.ContainsKey("approvedArchitectureHash"));
    }

    [Fact]
    public void FailedPreviewDoesNotRestoreAnOlderFingerprint()
    {
        var (source, build) = SuccessfulBuild();
        var preview = new ChatMessage { Sequence = 3, Role = MessageRole.Tool, ToolName = "preview_azure_project",
            ToolSucceeded = true, Content = $"DeploymentFingerprint: {new string('a', 64)}.",
            ToolArguments = JsonSerializer.SerializeToElement(new { projectSlug = "demo", backendPackageFileId = "backend", frontendPackageFileId = "frontend" }) };
        var history = new List<ChatMessage> { source, build, preview };
        Assert.True(WorkflowEvidence.Read(history).ContainsKey("deploymentFingerprint"));
        history.Add(new ChatMessage { Sequence = 4, Role = MessageRole.Tool, ToolName = "preview_azure_project",
            ToolSucceeded = false, Content = "What-if failed", ToolArguments = preview.ToolArguments });
        Assert.False(WorkflowEvidence.Read(history).ContainsKey("deploymentFingerprint"));
    }

    [Fact]
    public void ExistingProjectDeploymentParametersAreNotReplacedByDefaults()
    {
        var (source, build) = SuccessfulBuild();
        var preview = new ChatMessage { Sequence = 3, Role = MessageRole.Tool,
            ToolName = "preview_azure_project", ToolSucceeded = true,
            ToolArguments = JsonSerializer.SerializeToElement(new { projectSlug = "demo",
                cosmosDatabaseName = "notes", cosmosContainerName = "records", healthCheckPath = "/live" }) };
        var evidence = WorkflowEvidence.Read(new[] { source, build, preview });
        Assert.Equal("notes", evidence["cosmosDatabaseName"]);
        Assert.Equal("records", evidence["cosmosContainerName"]);
        Assert.Equal("/live", evidence["healthCheckPath"]);
    }

    [Theory]
    [InlineData("https://harness.internal", true)]
    [InlineData("http://127.0.0.1:5126", true)]
    [InlineData("http://public.example", false)]
    [InlineData("https://user:password@example.test", false)]
    [InlineData("file:///local", false)]
    public void EnabledHarnessDoesNotSendItsKeyOverRemotePlaintextOrCredentialUrls(string url, bool valid)
    {
        Assert.Equal(valid, new WorkflowHarnessOptions { Enabled = true, BaseUrl = url, ApiKey = new string('x', 32) }.IsValid());
    }

    [Fact]
    public void ANewExecutionDoesNotImportAnotherProjectsSourceDuringArchitectureApproval()
    {
        var oldSource = Source("alpha-source", 1);
        oldSource.WorkflowExecutionId = "alpha-flow";
        var proposal = new ChatMessage { WorkflowExecutionId = "beta-flow", Role = MessageRole.Assistant,
            Sequence = 2, Content = "```mermaid\nflowchart LR\nBeta-->Api\n```" };
        var approval = new ChatMessage { WorkflowExecutionId = "beta-flow", Role = MessageRole.User,
            Sequence = 3, Content = "APPROVE ARCHITECTURE" };
        AddReceipt(approval, proposal);
        var scoped = WorkflowEvidence.ForExecution(new[] { oldSource, proposal, approval }, "beta-flow");
        var evidence = WorkflowEvidence.Read(scoped);
        Assert.Equal(evidence["architectureHash"], evidence["approvedArchitectureHash"]);
        Assert.False(evidence.ContainsKey("projectSlug"));
        Assert.False(evidence.ContainsKey("sourceArchiveFileId"));
    }

    [Fact]
    public void ProjectIterationIgnoresUnrelatedDiagramsAndApprovalsButKeepsItsOwnHistory()
    {
        var proposal = new ChatMessage { WorkflowExecutionId = "factory-original", Role = MessageRole.Assistant,
            Sequence = 1, Content = "```mermaid\nflowchart LR\nApp-->Api\n```" };
        var approval = new ChatMessage { WorkflowExecutionId = "factory-original", Role = MessageRole.User,
            Sequence = 2, Content = "APPROVE ARCHITECTURE" };
        AddReceipt(approval, proposal);
        var source = Source("source-1", 3);
        source.WorkflowExecutionId = "factory-original";
        var unrelated = new ChatMessage { WorkflowExecutionId = "document-flow", Role = MessageRole.Assistant,
            Sequence = 4, Content = "```mermaid\nflowchart LR\nDifferent-->Diagram\n```" };
        var user = new ChatMessage { WorkflowExecutionId = "factory-iteration", Role = MessageRole.User,
            Sequence = 5, Content = "Change the button color" };
        var selection = SelectSource("factory-iteration", "source-1", 6);
        var history = new[] { proposal, approval, source, unrelated, user, selection };
        var expected = WorkflowEvidence.Read(new[] { proposal, approval, source });
        var scoped = WorkflowEvidence.ForExecution(history, "factory-iteration");
        Assert.Equal(expected, WorkflowEvidence.Read(scoped));
        Assert.DoesNotContain(unrelated, scoped);
        Assert.Contains(user, scoped);
        var revisedProposal = new ChatMessage { WorkflowExecutionId = "factory-iteration", Role = MessageRole.Assistant,
            Sequence = 7, Content = "```mermaid\nflowchart LR\nApp-->NewApi\n```" };
        var foreignApproval = new ChatMessage { WorkflowExecutionId = "other-factory", Role = MessageRole.User,
            Sequence = 8, Content = "APPROVE ARCHITECTURE" };
        scoped = WorkflowEvidence.ForExecution(history.Concat(new[] { revisedProposal, foreignApproval }).ToArray(),
            "factory-iteration", "demo");
        Assert.False(WorkflowEvidence.Read(scoped).ContainsKey("approvedArchitectureHash"));
    }

    [Fact]
    public void ProjectHistoryIncludesLaterBuildAttemptsFromExecutionsThatReuseItsSource()
    {
        var (source, build) = SuccessfulBuild();
        source.WorkflowExecutionId = "original";
        build.WorkflowExecutionId = "rebuild";
        var failure = new ChatMessage { WorkflowExecutionId = "later-rebuild", Role = MessageRole.Tool,
            Sequence = 3, ToolName = "build_test_project", ToolSucceeded = false,
            ToolArguments = JsonSerializer.SerializeToElement(new { projectSlug = "demo", sourceArchiveFileId = "source-1" }) };
        var scoped = WorkflowEvidence.ForExecution(new[] { source, build, failure }, "iteration", "demo");
        Assert.Contains(build, scoped);
        Assert.Contains(failure, scoped);
        Assert.False(WorkflowEvidence.IsCurrentBuild(WorkflowEvidence.Read(scoped, "demo")));
    }

    [Fact]
    public void LegacySourceCanBeImportedButUnscopedArchitectureAndApprovalCannot()
    {
        var source = Source("legacy-source", 3);
        var diagram = new ChatMessage { Role = MessageRole.Assistant, Sequence = 1,
            Content = "```mermaid\nflowchart LR\nUnscoped-->Diagram\n```" };
        var approval = new ChatMessage { Role = MessageRole.User, Sequence = 2, Content = "APPROVE ARCHITECTURE" };
        var user = new ChatMessage { WorkflowExecutionId = "new-flow", Role = MessageRole.User, Sequence = 4, Content = "Improve the UI" };
        var selection = SelectSource("new-flow", "legacy-source", 5);
        var scoped = WorkflowEvidence.ForExecution(new[] { diagram, approval, source, user, selection }, "new-flow");
        var evidence = WorkflowEvidence.Read(scoped);
        Assert.Equal("legacy-source", evidence["sourceArchiveFileId"]);
        Assert.False(evidence.ContainsKey("architectureHash"));
        Assert.False(evidence.ContainsKey("approvedArchitectureHash"));
        Assert.Contains(user, scoped);
        Assert.NotNull(SoftwareFactoryApprovals.ValidateArchitecture(scoped));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectingAnOlderSourceImportsItsProjectInsteadOfTheNewestProject(bool legacy)
    {
        var alpha = Source("alpha-source", 1);
        alpha.WorkflowExecutionId = legacy ? null : "alpha-flow";
        alpha.Artifacts[0].FileName = "alpha-source.zip";
        var beta = Source("beta-source", 2);
        beta.WorkflowExecutionId = legacy ? null : "beta-flow";
        beta.Artifacts[0].FileName = "beta-source.zip";
        var selection = SelectSource("iteration", "alpha-source", 3);
        var scoped = WorkflowEvidence.ForExecution(new[] { alpha, beta, selection }, "iteration");
        Assert.Equal("alpha", WorkflowEvidence.Read(scoped)["projectSlug"]);
        Assert.Contains(alpha, scoped);
        Assert.DoesNotContain(beta, scoped);
        Assert.False(WorkflowEvidence.Read(WorkflowEvidence.ForExecution(new[] { alpha, beta }, "new-flow"))
            .ContainsKey("projectSlug"));
        selection.ToolSucceeded = false;
        Assert.Null(WorkflowEvidence.SelectedProject(new[] { alpha, beta, selection }, "iteration"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedOrStaleApprovalCannotAuthorizeAnotherFlowsLatestArchitecture(bool staleReceipt)
    {
        var alpha = Source("source-a", 1);
        alpha.WorkflowExecutionId = "flow-a";
        var beta = Source("source-b", 2);
        beta.WorkflowExecutionId = "flow-b";
        var proposal = new ChatMessage { WorkflowExecutionId = "flow-b", Role = MessageRole.Assistant,
            Sequence = 3, Content = "```mermaid\nflowchart LR\nApp-->NewApi\n```" };
        var rejected = new ChatMessage { WorkflowExecutionId = "flow-a", Role = MessageRole.User,
            Sequence = 4, Content = "APPROVE ARCHITECTURE" };
        if (staleReceipt)
        {
            AddReceipt(rejected, proposal);
            rejected.WorkflowApproval!.Binding["architectureHash"] = "previous-architecture";
        }
        var selection = SelectSource("iteration", "source-b", 5);
        var scoped = WorkflowEvidence.ForExecution(new[] { alpha, beta, proposal, rejected, selection }, "iteration");
        Assert.Contains(rejected, scoped);
        Assert.False(WorkflowEvidence.Read(scoped).ContainsKey("approvedArchitectureHash"));
        Assert.NotNull(SoftwareFactoryApprovals.ValidateArchitecture(scoped));
        Assert.NotNull(SoftwareFactoryApprovals.ValidateSourceChangeAuthorization(scoped, "demo"));
        AddReceipt(rejected, proposal);
        Assert.Equal(WorkflowEvidence.ArchitectureHash(proposal), WorkflowEvidence.Read(scoped)["approvedArchitectureHash"]);
    }

    [Theory]
    [InlineData("execution")]
    [InlineData("turn")]
    [InlineData("handler")]
    public void AnArchitectureReceiptMustMatchItsExecutionLaterTurnAndGate(string mismatch)
    {
        var proposal = new ChatMessage { WorkflowExecutionId = "flow", Role = MessageRole.Assistant,
            Sequence = 1, Content = "```mermaid\nflowchart LR\nApp-->Api\n```" };
        var approval = new ChatMessage { WorkflowExecutionId = "flow", Role = MessageRole.User,
            Sequence = 2, Content = "APPROVE ARCHITECTURE" };
        AddReceipt(approval, proposal);
        if (mismatch == "execution") approval.WorkflowApproval!.ExecutionId = "other-flow";
        if (mismatch == "turn") approval.WorkflowApproval!.AfterTurnId = approval.Id;
        if (mismatch == "handler") approval.WorkflowApproval!.Handler = "ui";
        Assert.False(WorkflowEvidence.Read(new[] { proposal, approval }).ContainsKey("approvedArchitectureHash"));
    }

    private static void AddReceipt(ChatMessage approval, ChatMessage architecture) => approval.WorkflowApproval = new()
    {
        ExecutionId = approval.WorkflowExecutionId!, ActionId = "accepted-gate", AfterTurnId = "earlier-turn",
        Handler = "architecture", ExpectedPhrase = "APPROVE ARCHITECTURE",
        Binding = new() { ["architectureHash"] = WorkflowEvidence.ArchitectureHash(architecture) }
    };

    private static ChatMessage SelectSource(string executionId, string sourceId, long sequence) => new()
    {
        WorkflowExecutionId = executionId, Role = MessageRole.Tool, ToolName = "read_project_workspace",
        ToolSucceeded = true, Sequence = sequence,
        ToolArguments = JsonSerializer.SerializeToElement(new { sourceArchiveFileId = sourceId })
    };

    private static ChatMessage Source(string id, long sequence) => new()
    {
        Role = MessageRole.Tool, ToolSucceeded = true, Sequence = sequence,
        Artifacts = new() { new Artifact { Id = id, Kind = ArtifactKind.SourceZip, FileName = "demo-source.zip" } }
    };

    private static (ChatMessage Source, ChatMessage Build) SuccessfulBuild()
    {
        var build = new ChatMessage { Sequence = 2, Role = MessageRole.Tool, ToolName = "build_test_project", ToolSucceeded = true,
            ToolArguments = JsonSerializer.SerializeToElement(new { projectSlug = "demo", sourceArchiveFileId = "source-1" }),
            Artifacts = new()
            {
                new Artifact { Id = "backend", Kind = ArtifactKind.BackendPackage, FileName = "demo-backend.zip" },
                new Artifact { Id = "frontend", Kind = ArtifactKind.FrontendPackage, FileName = "demo-frontend.zip" },
                new Artifact { Id = "desktop", Kind = ArtifactKind.UiScreenshot, FileName = "demo-ui-desktop.png" },
                new Artifact { Id = "mobile", Kind = ArtifactKind.UiScreenshot, FileName = "demo-ui-mobile.png" }
            } };
        return (Source("source-1", 1), build);
    }
}
