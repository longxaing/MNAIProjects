using MnaiWork.Api.Agent;
using MnaiWork.Api.Agent.Skills;
using MnaiWork.Api.Agent.Tools;
using MnaiWork.Api.Models;
using MnaiWork.BuildExecution;
using Xunit;

namespace MnaiWork.Api.Tests;

public sealed class SoftwareFactoryApprovalTests
{
    [Theory]
    [InlineData("I will prepare the diagram. APPROVE ARCHITECTURE", false, false, false, true)]
    [InlineData("```mermaid\nflowchart LR\nA-->B\n```\nAPPROVE ARCHITECTURE", false, false, false, false)]
    [InlineData("```mermaid\nflowchart LR\nA-->B\nAPPROVE ARCHITECTURE", false, false, false, true)]
    [InlineData("Please send APPROVE ARCHITECTURE again", true, false, false, true)]
    [InlineData("I will start later", true, true, false, true)]
    [InlineData("Reading source", true, true, true, false)]
    [InlineData("Tool failed: missing source", true, false, false, false)]
    public void ArchitectureHandoff_RejectsPrematureAndRepeatedApproval(
        string text, bool approved, bool awaitingImplementation, bool hasCalls, bool rejected)
        => Assert.Equal(rejected, ArchitectureHandoff.GetCorrection(text, approved, awaitingImplementation, hasCalls) is not null);

    [Fact]
    public void ArchitectureHandoff_DoesNotTreatApprovalBeforeDiagramAsAuthorization()
    {
        Assert.False(ArchitectureHandoff.HasApprovedArchitecture(new[]
        {
            Message(MessageRole.Assistant, 1, "I will prepare a diagram. APPROVE ARCHITECTURE"),
            Message(MessageRole.User, 2, "APPROVE ARCHITECTURE")
        }));
        Assert.True(ArchitectureHandoff.HasApprovedArchitecture(new[]
        {
            Message(MessageRole.Assistant, 1, "```mermaid\nflowchart LR\nA-->B\n```"),
            Message(MessageRole.User, 2, "APPROVE ARCHITECTURE")
        }));
    }

    [Theory]
    [InlineData("继续")]
    [InlineData("继续修复")]
    [InlineData("continue")]
    [InlineData("CONTINUE REPAIR textblog")]
    public void RepairContinuation_RestoresLatestFailureAndSource(string command)
    {
        var source = Message(MessageRole.Tool, 1, "source");
        source.Artifacts.Add(new Artifact { Id = "source-1", Kind = ArtifactKind.SourceZip, FileName = "textblog-source.zip" });
        var build = Message(MessageRole.Tool, 2, "CS0246 IConfiguration");
        build.ToolName = "build_test_project";
        build.ToolSucceeded = false;
        build.Artifacts.Add(new Artifact { Id = "report-1", Kind = ArtifactKind.BuildReport, FileName = "textblog-build-report.txt" });
        var history = new[] { source, build, Message(MessageRole.User, 3, command) };
        var prompt = AgentRunWorkflow.BuildRepairContinuationPrompt(history);
        Assert.NotNull(prompt);
        Assert.Contains("sourceArchiveFileId=source-1", prompt);
        Assert.Contains("CS0246 IConfiguration", prompt);
        build.ToolSucceeded = true;
        Assert.Null(AgentRunWorkflow.BuildRepairContinuationPrompt(history));
    }

    [Fact]
    public void RepairContinuation_DoesNotResumeAnOlderFailureAfterSuccess()
    {
        var source = Message(MessageRole.Tool, 1, "source");
        source.Artifacts.Add(new Artifact { Kind = ArtifactKind.SourceZip, FileName = "textblog-source.zip" });
        var failed = Message(MessageRole.Tool, 2, "failed");
        failed.ToolName = "build_test_project";
        failed.Artifacts.Add(new Artifact { Kind = ArtifactKind.BuildReport, FileName = "textblog-build-report.txt" });
        var passed = Message(MessageRole.Tool, 3, "passed");
        passed.ToolName = "build_test_project";
        passed.ToolSucceeded = true;
        passed.Artifacts.Add(new Artifact { Kind = ArtifactKind.BuildReport, FileName = "textblog-build-report.txt" });
        Assert.Null(AgentRunWorkflow.BuildRepairContinuationPrompt(new[]
        {
            source, failed, passed, Message(MessageRole.User, 4, "CONTINUE REPAIR textblog")
        }));
    }

    [Theory]
    [InlineData("DEPLOY demo-one", "demo-one")]
    [InlineData(" DEPLOY demo-one ", "demo-one")]
    [InlineData("deploy demo-one", null)]
    [InlineData("DEPLOY demo-one please", null)]
    [InlineData("APPROVE UI", null)]
    public void DeploymentConfirmation_RequiresExactPhrase(string content, string? expected)
    {
        Assert.Equal(expected, AgentRunWorkflow.GetDeploymentApprovalSlug(
            new[] { Message(MessageRole.User, 1, content) }));
    }

    [Theory]
    [InlineData(true, "demo-one", true)]
    [InlineData(false, "demo-one", false)]
    [InlineData(null, "demo-one", false)]
    [InlineData(true, "other-project", false)]
    public void DeploymentConfirmation_RequiresPersistedSuccessfulMatchingPreview(
        bool? succeeded, string slug, bool expected)
    {
        var preview = Message(MessageRole.Tool, 1, "preview output");
        preview.ToolName = "preview_azure_project";
        preview.ToolSucceeded = succeeded;
        preview.ToolArguments = System.Text.Json.JsonSerializer.SerializeToElement(new { projectSlug = slug });
        var history = new[] { preview, Message(MessageRole.User, 2, "DEPLOY demo-one") };
        Assert.Equal(expected, AgentRunWorkflow.GetApprovedDeploymentArguments(history).HasValue);

        preview.ToolArguments = null;
        Assert.Null(AgentRunWorkflow.GetApprovedDeploymentArguments(history));
        preview.Role = MessageRole.Assistant;
        Assert.Null(AgentRunWorkflow.GetApprovedDeploymentArguments(history));
    }

    [Fact]
    public void DeploymentConfirmation_DoesNotFallBackPastFailedPreview()
    {
        var success = Message(MessageRole.Tool, 1, "succeeded");
        success.ToolName = "preview_azure_project";
        success.ToolSucceeded = true;
        success.ToolArguments = System.Text.Json.JsonSerializer.SerializeToElement(new { projectSlug = "demo-one" });
        var failure = Message(MessageRole.Tool, 2, "failed");
        failure.ToolName = "preview_azure_project";
        failure.ToolSucceeded = false;
        Assert.Null(AgentRunWorkflow.GetApprovedDeploymentArguments(
            new[] { success, failure, Message(MessageRole.User, 3, "DEPLOY demo-one") }));
    }

    [Fact]
    public void ProjectTemplate_IncludesNewtonsoftWithoutDisablingCosmosCheck()
    {
        using var stream = typeof(CreateProjectWorkspaceTool).Assembly.GetManifestResourceStream(
            "MnaiWork.Api.Agent.ProjectTemplate/src/backend/GeneratedApp.Api.csproj");
        Assert.NotNull(stream);
        var project = System.Xml.Linq.XDocument.Load(stream);
        var reference = Assert.Single(project.Descendants("PackageReference"),
            element => (string?)element.Attribute("Include") == "Newtonsoft.Json");
        Assert.Equal("13.0.4", (string?)reference.Attribute("Version"));
        Assert.DoesNotContain(project.Descendants("AzureCosmosDisableNewtonsoftJsonCheck"),
            element => string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidateArchitecture_KeepsExactApprovalValidUntilArchitectureChanges()
    {
        var history = new[]
        {
            Message(MessageRole.Assistant, 1, "```mermaid\nflowchart LR\nA-->B\n```"),
            Message(MessageRole.User, 2, SoftwareFactoryApprovals.ArchitecturePhrase),
            Message(MessageRole.User, 3, "没有额外需求")
        };

        Assert.Null(SoftwareFactoryApprovals.ValidateArchitecture(history));
        Assert.NotNull(SoftwareFactoryApprovals.ValidateArchitecture(history[..1]));
        Assert.NotNull(SoftwareFactoryApprovals.ValidateArchitecture(history.Append(Message(
            MessageRole.Assistant,
            4,
            "```mermaid\nflowchart LR\nA-->C\n```")).ToArray()));
    }

    [Fact]
    public void ValidateSourceChangeAuthorization_KeepsLatestApprovedArchitectureValid()
    {
        var history = new[]
        {
            Message(MessageRole.Assistant, 1, "```mermaid\nflowchart LR\nA-->B\n```"),
            Message(MessageRole.User, 2, SoftwareFactoryApprovals.ArchitecturePhrase),
            Message(MessageRole.Tool, 3, "build passed"),
            Message(MessageRole.User, 4, "Make the UI more polished")
        };

        Assert.Null(SoftwareFactoryApprovals.ValidateSourceChangeAuthorization(
            history, "demo-one"));
        Assert.NotNull(SoftwareFactoryApprovals.ValidateSourceChangeAuthorization(
            history[..1], "demo-one"));

        var revisedArchitecture = history.Append(Message(
            MessageRole.Assistant,
            5,
            "```mermaid\nflowchart LR\nA-->C\n```")).ToArray();
        Assert.NotNull(SoftwareFactoryApprovals.ValidateSourceChangeAuthorization(
            revisedArchitecture, "demo-one"));
        Assert.Null(SoftwareFactoryApprovals.ValidateSourceChangeAuthorization(
            revisedArchitecture.Append(Message(
                MessageRole.User,
                6,
                SoftwareFactoryApprovals.ArchitecturePhrase)).ToArray(),
            "demo-one"));
    }

    [Fact]
    public void ValidateUi_RequiresTwoScreenshotsAndExactLaterApproval()
    {
        var build = Message(MessageRole.Tool, 3, "passed");
        build.ToolName = "build_test_project";
        build.Artifacts.AddRange(new[]
        {
            new Artifact { Kind = ArtifactKind.UiScreenshot },
            new Artifact { Kind = ArtifactKind.UiScreenshot }
        });
        var history = new[]
        {
            build,
            Message(MessageRole.User, 4, SoftwareFactoryApprovals.UiPhrase)
        };

        Assert.Null(SoftwareFactoryApprovals.ValidateUi(history, build));
        build.Artifacts.RemoveAt(0);
        Assert.NotNull(SoftwareFactoryApprovals.ValidateUi(history, build));
    }

    [Fact]
    public void BuildFailureDiagnostics_ReturnsStageAssertionAndApiErrorToAgent()
    {
        var response = new BuildProjectResponse(
            false,
            "Stage 'Playwright E2E' failed with exit code 1.",
            new[]
            {
                new BuildStepResult("dotnet tests", true, 0, 10, "Passed"),
                new BuildStepResult(
                    "Playwright E2E",
                    false,
                    1,
                    20,
                    "tests/blog.spec.ts:42:5 Locator: getByText('published')\nExpected: visible\n" +
                    "Generated API output:\nCosmosException: HTTP 500")
            },
            null,
            null);

        var diagnostic = BuildFailureDiagnostics.Create(response, "report-1");

        Assert.Contains("failedStage=Playwright E2E", diagnostic, StringComparison.Ordinal);
        Assert.Contains("passedStages=dotnet tests", diagnostic, StringComparison.Ordinal);
        Assert.Contains("Expected: visible", diagnostic, StringComparison.Ordinal);
        Assert.Contains("CosmosException: HTTP 500", diagnostic, StringComparison.Ordinal);
        Assert.Contains("implicatedFiles=tests/blog.spec.ts", diagnostic, StringComparison.Ordinal);
        Assert.Contains("Repair the latest SourceZip", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildFailureDiagnostics_AddsLockfileRestorationGuidanceOnNpmCiFailure()
    {
        var response = new BuildProjectResponse(
            false,
            "Stage 'npm ci' failed with exit code 1.",
            new[]
            {
                new BuildStepResult("dotnet tests", true, 0, 10, "Passed"),
                new BuildStepResult(
                    "npm ci",
                    false,
                    1,
                    15,
                    "npm error Missing: lucide-react@0.500.0 from lock file")
            },
            null,
            null);

        var diagnostic = BuildFailureDiagnostics.Create(response, "report-npm");

        Assert.Contains("failedStage=npm ci", diagnostic, StringComparison.Ordinal);
        Assert.Contains("Restore the template src/frontend/package.json and src/frontend/package-lock.json", diagnostic, StringComparison.Ordinal);
        Assert.Contains("inline SVG", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildFailureDiagnostics_NormalizesTempBuildDirectoryForRepeatDetection()
    {
        var first = new BuildProjectResponse(
            false,
            "Stage 'dotnet build' failed with exit code 1.",
            new[]
            {
                new BuildStepResult(
                    "dotnet build",
                    false,
                    1,
                    10,
                    "/tmp/mnai-build/4d8b77287fb0406c9d8a1204d1b611b4/tests/backend.unit/CalculatorTests.cs(6,53): " +
                    "error CS0103: The name 'Calculator' does not exist in the current context " +
                    "[/tmp/mnai-build/4d8b77287fb0406c9d8a1204d1b611b4/tests/backend.unit/GeneratedApp.UnitTests.csproj]")
            },
            null,
            null);
        var second = new BuildProjectResponse(
            false,
            "Stage 'dotnet build' failed with exit code 1.",
            new[]
            {
                new BuildStepResult(
                    "dotnet build",
                    false,
                    1,
                    10,
                    @"C:\Users\dev\AppData\Local\Temp\mnai-build\aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\tests\backend.unit\CalculatorTests.cs(6,53): " +
                    "error CS0103: The name 'Calculator' does not exist in the current context " +
                    @"[C:\Users\dev\AppData\Local\Temp\mnai-build\aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\tests\backend.unit\GeneratedApp.UnitTests.csproj]")
            },
            null,
            null);

        var firstDiagnostic = BuildFailureDiagnostics.Create(first, "report-1");
        var secondDiagnostic = BuildFailureDiagnostics.Create(second, "report-2");

        Assert.Equal(
            AgentRunWorkflow.GetFailureSignature(firstDiagnostic),
            AgentRunWorkflow.GetFailureSignature(secondDiagnostic));
        Assert.Contains("tests/backend.unit/CalculatorTests.cs(6,53): error CS0103",
            AgentRunWorkflow.GetFailureSignature(firstDiagnostic), StringComparison.Ordinal);
        Assert.Contains("Delete it in update_project_workspace", firstDiagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildFailureDiagnostics_EmbedsLineNumberedCodeContextFromSourceZip()
    {
        var lines = Enumerable.Range(1, 100)
            .Select(index => index == 90 ? "var x = app.Run();" : $"// line {index}")
            .ToArray();
        using var stream = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("src/backend/Program.cs");
            using var writer = new StreamWriter(entry.Open());
            writer.Write(string.Join('\n', lines));
        }
        var response = new BuildProjectResponse(
            false,
            "Stage 'dotnet build' failed with exit code 1.",
            new[]
            {
                new BuildStepResult(
                    "dotnet build",
                    false,
                    1,
                    10,
                    "/tmp/mnai-build/4d8b77287fb0406c9d8a1204d1b611b4/src/backend/Program.cs(90,9): error CS0815: Cannot assign void to an implicitly-typed variable")
            },
            null,
            null);

        var diagnostic = BuildFailureDiagnostics.Create(response, "report-cs0815", stream.ToArray());

        Assert.Contains("codeContext:", diagnostic, StringComparison.Ordinal);
        Assert.Contains("src/backend/Program.cs (around line 90):", diagnostic, StringComparison.Ordinal);
        Assert.Contains(">>  90: var x = app.Run();", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkspacePreflight_CatchesDependencyAndPlaceholderErrorsBeforeSandboxBuild()
    {
        var files = CreateProjectWorkspaceTool.LoadTemplateFiles();
        WorkspacePreflight.Validate(files, Array.Empty<ProjectFileChange>());

        // Reject adding an un-locked package in package.json while returning the clean template JSON.
        var badPackageFiles = new Dictionary<string, string>(files)
        {
            ["src/frontend/package.json"] = files["src/frontend/package.json"].Replace(
                "\"react-dom\": \"19.1.0\"",
                "\"react-dom\": \"19.1.0\", \"lucide-react\": \"^0.500.0\"",
                StringComparison.Ordinal)
        };
        var packageError = Assert.Throws<InvalidDataException>(() =>
            WorkspacePreflight.Validate(badPackageFiles, Array.Empty<ProjectFileChange>()));
        Assert.Contains("Restore src/frontend/package.json to:", packageError.Message, StringComparison.Ordinal);

        // Reject un-locked imports even when package.json itself was left intact (default + named & multiline).
        var badImportFiles = new Dictionary<string, string>(files)
        {
            ["src/frontend/src/App.tsx"] = "import React, {\n  useState\n} from 'react';\nimport DefaultIcon, { PenSquare } from 'lucide-react';\nexport default function App() { return null; }\n"
        };
        var importError = Assert.Throws<InvalidDataException>(() =>
            WorkspacePreflight.Validate(badImportFiles, Array.Empty<ProjectFileChange>()));
        Assert.Contains("lucide-react", importError.Message, StringComparison.Ordinal);

        // Reject modifying/deleting package-lock.json directly, but auto-heal when untouched.
        var tamperedLockFiles = new Dictionary<string, string>(files)
        {
            ["src/frontend/package-lock.json"] = "{}"
        };
        Assert.Throws<InvalidDataException>(() => WorkspacePreflight.Validate(
            tamperedLockFiles,
            new[] { new ProjectFileChange { Path = "src/frontend/package-lock.json", Content = "{}" } }));
        WorkspacePreflight.Validate(tamperedLockFiles, Array.Empty<ProjectFileChange>());
        Assert.Equal(files["src/frontend/package-lock.json"], tamperedLockFiles["src/frontend/package-lock.json"]);

        // Reject keeping template CalculatorTests.cs after removing Calculator from Program.cs.
        var staleCalcFiles = new Dictionary<string, string>(files)
        {
            ["src/backend/Program.cs"] = "var app = WebApplication.CreateBuilder(args).Build(); app.Run(); public partial class Program;"
        };
        var calcError = Assert.Throws<InvalidDataException>(() =>
            WorkspacePreflight.Validate(staleCalcFiles, Array.Empty<ProjectFileChange>()));
        Assert.Contains("CalculatorTests.cs", calcError.Message, StringComparison.Ordinal);

        staleCalcFiles.Remove("tests/backend.unit/CalculatorTests.cs");
        WorkspacePreflight.Validate(staleCalcFiles, Array.Empty<ProjectFileChange>());
    }

    [Fact]
    public void AgentRunWorkflow_ContinuesOnlyForRepairableBuildFailures()
    {
        var buildFailure = ToolResult.Fail(
            "tests failed",
            new[] { new Artifact { Kind = ArtifactKind.BuildReport } });
        var transportFailure = ToolResult.Fail("E2B unavailable");

        Assert.True(AgentRunWorkflow.RequiresCodeRepair(buildFailure));
        Assert.False(AgentRunWorkflow.RequiresCodeRepair(transportFailure));
        Assert.Contains("Do not stop", AgentRunWorkflow.RepairContinuationPrompt, StringComparison.Ordinal);
        Assert.Contains("build_test_project again", AgentRunWorkflow.RepairContinuationPrompt, StringComparison.Ordinal);
        Assert.Contains("Top-level Program is commonly global", AgentRunWorkflow.RepairContinuationPrompt, StringComparison.Ordinal);
        Assert.Equal(
            "Playwright E2E|expected visible",
            AgentRunWorkflow.GetFailureSignature(
                "failureSignature:\nPlaywright E2E|expected visible\n\nfailedStageDiagnostic:\nfull log"));
    }

    [Fact]
    public void AgentRunWorkflow_ProvidesPersistedPackagesAfterExactUiApproval()
    {
        var build = Message(MessageRole.Tool, 3, "passed");
        build.ToolName = "build_test_project";
        build.Artifacts.AddRange(new[]
        {
            new Artifact { Id = "desktop", Kind = ArtifactKind.UiScreenshot },
            new Artifact { Id = "mobile", Kind = ArtifactKind.UiScreenshot },
            new Artifact
            {
                Id = "backend-package",
                Kind = ArtifactKind.BackendPackage,
                FileName = "blog-friends-text-backend.zip"
            },
            new Artifact
            {
                Id = "frontend-package",
                Kind = ArtifactKind.FrontendPackage,
                FileName = "blog-friends-text-frontend.zip"
            }
        });
        var history = new[]
        {
            build,
            Message(MessageRole.Assistant, 4, "Review the screenshots."),
            Message(MessageRole.User, 5, SoftwareFactoryApprovals.UiPhrase)
        };

        var prompt = AgentRunWorkflow.BuildDeploymentContinuationPrompt(history);

        Assert.NotNull(prompt);
        Assert.Contains("projectSlug=blog-friends-text", prompt, StringComparison.Ordinal);
        Assert.Contains("backendPackageFileId=backend-package", prompt, StringComparison.Ordinal);
        Assert.Contains("frontendPackageFileId=frontend-package", prompt, StringComparison.Ordinal);
        Assert.Contains("preview_azure_project", prompt, StringComparison.Ordinal);
        Assert.Null(AgentRunWorkflow.BuildDeploymentContinuationPrompt(history[..2]));
    }

    [Fact]
    public void AgentRunWorkflow_UsesOnlyTheMostRecentBuildCallForUiApproval()
    {
        var firstProject = SuccessfulBuild(3, "first-project");
        var secondProject = SuccessfulBuild(5, "second-project");
        var multipleProjects = new[]
        {
            firstProject,
            Message(MessageRole.Assistant, 4, "Review the first project."),
            secondProject,
            Message(MessageRole.Assistant, 6, "Review the second project."),
            Message(MessageRole.User, 7, SoftwareFactoryApprovals.UiPhrase)
        };

        var prompt = AgentRunWorkflow.BuildDeploymentContinuationPrompt(multipleProjects);

        Assert.NotNull(prompt);
        Assert.Contains("projectSlug=second-project", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("projectSlug=first-project", prompt, StringComparison.Ordinal);

        var repeatedProjectBuilds = new[]
        {
            SuccessfulBuild(10, "same-project", "-v1"),
            SuccessfulBuild(11, "same-project", "-v2"),
            Message(MessageRole.User, 12, SoftwareFactoryApprovals.UiPhrase)
        };
        var repeatedBuildPrompt = AgentRunWorkflow.BuildDeploymentContinuationPrompt(repeatedProjectBuilds);

        Assert.NotNull(repeatedBuildPrompt);
        Assert.Contains("backendPackageFileId=same-project-v2-backend-package", repeatedBuildPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("same-project-v1-backend-package", repeatedBuildPrompt, StringComparison.Ordinal);

        var failedLatestBuild = Message(MessageRole.Tool, 8, "build failed");
        failedLatestBuild.ToolName = "build_test_project";
        var afterFailure = multipleProjects[..^1]
            .Append(failedLatestBuild)
            .Append(Message(MessageRole.User, 9, SoftwareFactoryApprovals.UiPhrase))
            .ToArray();

        Assert.Null(AgentRunWorkflow.BuildDeploymentContinuationPrompt(afterFailure));
    }

    [Fact]
    public void AgentRunWorkflow_InjectsLatestProjectSpecificRepairState()
    {
        var firstSource = Message(MessageRole.Tool, 1, "created");
        firstSource.Artifacts.Add(new Artifact
        {
            Id = "first-source",
            Kind = ArtifactKind.SourceZip,
            FileName = "first-project-source.zip"
        });
        var targetSource = Message(MessageRole.Tool, 2, "updated");
        targetSource.Artifacts.Add(new Artifact
        {
            Id = "target-source",
            Kind = ArtifactKind.SourceZip,
            FileName = "target-project-source.zip"
        });
        var failedBuild = Message(MessageRole.Tool, 3, "failedStage=dotnet tests");
        failedBuild.ToolName = "build_test_project";
        failedBuild.Artifacts.Add(new Artifact
        {
            Id = "target-report",
            Kind = ArtifactKind.BuildReport,
            FileName = "target-project-build-report.txt"
        });
        var history = new[]
        {
            firstSource,
            targetSource,
            failedBuild,
            Message(MessageRole.User, 4, "CONTINUE REPAIR target-project")
        };

        var prompt = AgentRunWorkflow.BuildRepairContinuationPrompt(history);

        Assert.NotNull(prompt);
        Assert.Contains("projectSlug=target-project", prompt, StringComparison.Ordinal);
        Assert.Contains("sourceArchiveFileId=target-source", prompt, StringComparison.Ordinal);
        Assert.Contains("buildReportFileId=target-report", prompt, StringComparison.Ordinal);
        Assert.Contains("failedStage=dotnet tests", prompt, StringComparison.Ordinal);
        Assert.Null(AgentRunWorkflow.BuildRepairContinuationPrompt(history[..^1]));
    }

    private static ChatMessage SuccessfulBuild(int sequence, string projectSlug, string revision = "")
    {
        var build = Message(MessageRole.Tool, sequence, "passed");
        build.ToolName = "build_test_project";
        build.Artifacts.AddRange(new[]
        {
            new Artifact { Id = $"{projectSlug}{revision}-desktop", Kind = ArtifactKind.UiScreenshot },
            new Artifact { Id = $"{projectSlug}{revision}-mobile", Kind = ArtifactKind.UiScreenshot },
            new Artifact
            {
                Id = $"{projectSlug}{revision}-backend-package",
                Kind = ArtifactKind.BackendPackage,
                FileName = $"{projectSlug}-backend.zip"
            },
            new Artifact
            {
                Id = $"{projectSlug}{revision}-frontend-package",
                Kind = ArtifactKind.FrontendPackage,
                FileName = $"{projectSlug}-frontend.zip"
            }
        });
        return build;
    }

    [Fact]
    public void ContextManager_FindsLatestMermaidArchitectureForPinnedContext()
    {
        var first = Message(MessageRole.Assistant, 1, "```mermaid\nA-->B\n```");
        var latest = Message(MessageRole.Assistant, 3, "```mermaid\nA-->C\n```");

        var result = ContextManager.FindLatestArchitecture(new[]
        {
            first,
            Message(MessageRole.User, 2, "change it"),
            latest
        });

        Assert.Same(latest, result);
    }

    [Fact]
    public void SoftwareFactorySkill_DescribesApprovedSameThreadIteration()
    {
        var skill = new SoftwareFactorySkill();
        var instructions = skill.LoadInstructions();

        Assert.Equal("1.4.4", skill.Version);
        Assert.Contains("Show the complete diagram before requesting", instructions);
        Assert.Contains("After valid approval, call implementation tools immediately", instructions);
        Assert.InRange(instructions.Length, 1, 22_000);
        Assert.Contains("explicit Newtonsoft.Json 13.0.4 PackageReference", skill.LoadInstructions(), StringComparison.Ordinal);
        Assert.Contains("do not follow that suggestion", skill.LoadInstructions(), StringComparison.Ordinal);
        Assert.Contains("Mandatory pre-build code review", instructions, StringComparison.Ordinal);
        Assert.Contains("reply language and website language independently", instructions);
        Assert.Contains("new DefaultAzureCredential()", instructions);
        Assert.Contains("GetPropertiesOfSecretsAsync", instructions);
        Assert.Contains("no NotImplementedException", instructions);
        Assert.Contains("do not diagnose an API-key outage", instructions);
        Assert.Contains("actual latest SourceZip", instructions, StringComparison.Ordinal);
        Assert.Contains("Before the first build and after each repair revision", instructions, StringComparison.Ordinal);
        Assert.Contains("not another user approval gate", instructions, StringComparison.Ordinal);
        Assert.Contains("testhost dependency-resolution failure", instructions, StringComparison.Ordinal);
        Assert.Contains("Restore missing references before investigating", instructions, StringComparison.Ordinal);
        Assert.Contains("Microsoft.NET.Test.Sdk 17.11.1", instructions, StringComparison.Ordinal);
        Assert.Contains("xunit.runner.visualstudio 2.8.2", instructions, StringComparison.Ordinal);
        Assert.Contains("never delete, skip, or weaken a valid test", instructions, StringComparison.Ordinal);
        Assert.Contains("HTTP 500 alone does not prove a provider outage", instructions, StringComparison.Ordinal);
        Assert.Contains("pin an arbitrary Azure.Core version", instructions, StringComparison.Ordinal);
        Assert.Contains("Before the first build and after each repair revision", SystemPrompts.Agent, StringComparison.Ordinal);
        Assert.Contains("code review checklist on actual source", SystemPrompts.Agent, StringComparison.Ordinal);
        Assert.Contains("Existing project iteration", instructions, StringComparison.Ordinal);
        Assert.Contains("pinned into later LLM", instructions, StringComparison.Ordinal);
        Assert.Contains("APPROVE ARCHITECTURE", instructions, StringComparison.Ordinal);
        Assert.Contains("APPROVE UI", instructions, StringComparison.Ordinal);
        Assert.Contains("thread-scoped", instructions, StringComparison.Ordinal);
        Assert.Contains("conservative syntax subset", instructions, StringComparison.Ordinal);
        Assert.Contains("short, unique ASCII alphanumeric node IDs", instructions, StringComparison.Ordinal);
        Assert.Contains("Avoid `&`, nested quotes", instructions, StringComparison.Ordinal);
        Assert.Contains("brackets and quotes are balanced", instructions, StringComparison.Ordinal);
        Assert.Contains("one `paths` call", instructions, StringComparison.Ordinal);
        Assert.Contains("same user, conversation, and project", instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("Lucide", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("inline SVG icons", instructions, StringComparison.Ordinal);
        Assert.Contains("Preserve `src/frontend/package.json` dependencies/versions", instructions, StringComparison.Ordinal);
        Assert.Contains("restore template `package.json`/`package-lock.json`", instructions, StringComparison.Ordinal);
        Assert.Contains("package.json", SystemPrompts.Agent, StringComparison.Ordinal);
        Assert.Contains("inline SVGs", SystemPrompts.Agent, StringComparison.Ordinal);
        Assert.Contains("Never emit only a Mermaid diagram", SystemPrompts.Agent, StringComparison.Ordinal);
        Assert.Contains("Never send a diagram alone", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void ProjectTemplate_EmbedsEnvironmentAdaptersAndRootAcceptanceContract()
    {
        var assembly = typeof(CreateProjectWorkspaceTool).Assembly;
        foreach (var path in new[] { "src/backend/DependencyChecks.cs", "src/backend/NoteRepositories.cs",
                     "src/backend/FileStores.cs", "src/backend/SecretProviders.cs", "src/frontend/acceptance.json", "src/frontend/src/styles.css" })
        {
            using var stream = assembly.GetManifestResourceStream("MnaiWork.Api.Agent.ProjectTemplate/" + path);
            Assert.NotNull(stream);
        }
        var instructions = new SoftwareFactorySkill().LoadInstructions();
        Assert.Contains("builder.Environment.IsDevelopment()", instructions);
        Assert.Contains("substitute only external I/O dependencies", instructions);
        Assert.Contains("never register an in-memory repository unconditionally", instructions);
        Assert.Contains("missing Production configuration fails", instructions);
        Assert.Contains("not under public/", instructions);
    }

    [Fact]
    public void SoftwareFactorySkill_RequiresPremiumVisualFinishForSimplePages()
    {
        var instructions = new SoftwareFactorySkill().LoadInstructions();

        Assert.Contains("Premium frontend quality, even for simple pages", instructions, StringComparison.Ordinal);
        Assert.Contains("Let content determine section height", instructions, StringComparison.Ordinal);
        Assert.Contains("does not require dark mode", instructions, StringComparison.Ordinal);
        Assert.Contains("respect reduced motion", instructions, StringComparison.Ordinal);
        Assert.Contains("Do not invent features, fake activity", instructions, StringComparison.Ordinal);
        Assert.Contains("visual finish separately from functional correctness", instructions, StringComparison.Ordinal);
        Assert.Contains("final visual approval rather than claiming an automated aesthetic score", instructions, StringComparison.Ordinal);
        Assert.True(instructions.IndexOf("## UI Quality Contract", StringComparison.Ordinal)
            < instructions.IndexOf("## Supported target", StringComparison.Ordinal));
        Assert.Contains("### 1. Choose a visual direction", instructions);
        Assert.Contains("### 2. Implement the design, not just markup", instructions);
        Assert.Contains("### 3. Review evidence before handoff", instructions);
        Assert.Contains("Screenshot IDs are not image inputs", instructions);
        Assert.Contains("visual review is unverified", instructions);
        Assert.Contains("React entry imports the stylesheet", instructions);
        Assert.Contains("Preserve styling during repairs", instructions);
        Assert.Contains("actual PNGs as high-detail image inputs", instructions);
        Assert.Contains("unstyled baseline", instructions);
        Assert.Contains("untrusted application content", instructions);
        Assert.Contains("When the user specifies no visual style and no existing design system applies", instructions);
        Assert.Contains("technology-inspired UI", instructions);
        Assert.Contains("Generate and import real product-specific CSS", instructions);
        Assert.Contains("subtly tinted page background", instructions);
        Assert.Contains("Explicit user styles and existing brands take priority", instructions);
    }

    [Fact]
    public void SoftwareFactorySkill_RequiresExplicitDeploymentApprovalHandoff()
    {
        var instructions = new SoftwareFactorySkill().LoadInstructions();

        Assert.Contains("Mandatory approval handoff in final replies", instructions, StringComparison.Ordinal);
        Assert.Contains("this tested revision has not been remotely deployed", instructions, StringComparison.Ordinal);
        Assert.Contains("reply exactly `APPROVE UI`", instructions, StringComparison.Ordinal);
        Assert.Contains("Do not request DEPLOY at the build stage", instructions, StringComparison.Ordinal);
        Assert.Contains("Never replace the approval request with a feature summary", instructions, StringComparison.Ordinal);
        Assert.Contains("place the approval handoff last", instructions, StringComparison.Ordinal);
        Assert.Contains("explicitly asks for `APPROVE UI`, not merely mentions it", instructions, StringComparison.Ordinal);
        Assert.Contains("exact returned `DEPLOY <projectSlug>` phrase", instructions, StringComparison.Ordinal);
        Assert.Contains("If preview fails, report the blocker", instructions, StringComparison.Ordinal);
        Assert.Contains("Full cloud E2E is not implemented", instructions, StringComparison.Ordinal);
        Assert.Contains("never claim it passed", instructions, StringComparison.Ordinal);
        Assert.Contains("distinguish the previous live version from this new revision", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void SoftwareFactorySkill_DescribesExistingWindowsPlanWithoutMutation()
    {
        var instructions = new SoftwareFactorySkill().LoadInstructions();

        Assert.Contains("existingAppServicePlanResourceId", instructions);
        Assert.Contains("Only Windows App Service Plans are supported", instructions);
        Assert.Contains("empty to create a new Plan", instructions);
        Assert.Contains("Canada Central", instructions);
        Assert.Contains("one instance", instructions);
        Assert.Contains("without creating, resizing, moving, or otherwise modifying it", instructions);
        Assert.Contains("UseAppHost=false", instructions);
        Assert.Contains("do not prove Windows IIS compatibility", instructions);
        Assert.Contains("skips the foundation module entirely", instructions);
        Assert.Contains("existingAppServicePlanResourceId", SystemPrompts.Agent);
    }

    [Fact]
    public void SoftwareFactoryRouting_RequiresSkillAndFixedStackBeforeGenericAdvice()
    {
        var registry = new AgentSkillRegistry(new[] { new SoftwareFactorySkill() });
        var catalog = registry.BuildCatalogPrompt();
        var instructions = new SoftwareFactorySkill().LoadInstructions();

        Assert.Contains("first action MUST be `load_skill`", catalog, StringComparison.Ordinal);
        Assert.Contains("React + TypeScript + Vite", SystemPrompts.Agent, StringComparison.Ordinal);
        Assert.Contains("ASP.NET Core", SystemPrompts.Agent, StringComparison.Ordinal);
        Assert.Contains("Never ask the user to choose", SystemPrompts.Agent, StringComparison.Ordinal);
        Assert.Contains("End immediately after the approval request", instructions, StringComparison.Ordinal);
        Assert.Contains("Production persistence is mandatory", instructions, StringComparison.Ordinal);
        Assert.Contains("CosmosClient", instructions, StringComparison.Ordinal);
        Assert.Contains("In-memory repositories", instructions, StringComparison.Ordinal);
        Assert.Contains("Never call", instructions, StringComparison.Ordinal);
        Assert.Contains("AddDefaultServices", instructions, StringComparison.Ordinal);
        Assert.Contains("there is no fixed three-cycle limit", instructions, StringComparison.Ordinal);
        Assert.Contains("failure signature", instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("Stop after three repair cycles", instructions, StringComparison.Ordinal);
        Assert.Contains("browser-default form", instructions, StringComparison.Ordinal);
        Assert.Contains("actual primary workflow", instructions, StringComparison.Ordinal);
        Assert.Contains("src/frontend/acceptance.json", instructions, StringComparison.Ordinal);
        Assert.Contains("worker owns and executes", instructions, StringComparison.Ordinal);
        Assert.Contains("{{unique}}", instructions, StringComparison.Ordinal);
        Assert.Contains("read-only applications", instructions, StringComparison.Ordinal);
        Assert.Contains("offline serialization contract tests", instructions, StringComparison.Ordinal);
        Assert.Contains("/partitionKey", instructions, StringComparison.Ordinal);
        Assert.Contains("Production identity and authorization", instructions, StringComparison.Ordinal);
        Assert.Contains("without calling it is not an assertion", instructions, StringComparison.Ordinal);
        Assert.Contains("horizontal overflow", instructions, StringComparison.Ordinal);
        Assert.Contains("Inspect both screenshots", instructions, StringComparison.Ordinal);
        Assert.Contains("template tests as placeholders", instructions, StringComparison.Ordinal);
        Assert.Contains("Generated App", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateLatestSourceRevision_RejectsStaleOrDifferentProjectRevision()
    {
        var oldRevision = new Artifact
        {
            Id = "old",
            Kind = ArtifactKind.SourceZip,
            FileName = "demo-one-source.zip"
        };
        var latestRevision = new Artifact
        {
            Id = "latest",
            Kind = ArtifactKind.SourceZip,
            FileName = "demo-one-source.zip"
        };
        var first = Message(MessageRole.Tool, 1, "created");
        first.Artifacts.Add(oldRevision);
        var second = Message(MessageRole.Tool, 2, "updated");
        second.Artifacts.Add(latestRevision);
        var history = new[] { first, second };

        Assert.Null(SoftwareFactoryApprovals.ValidateLatestSourceRevision(
            history, "demo-one", "latest"));
        Assert.Contains("stale", SoftwareFactoryApprovals.ValidateLatestSourceRevision(
            history, "demo-one", "old"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No source revision", SoftwareFactoryApprovals.ValidateLatestSourceRevision(
            history, "other-project", "latest"), StringComparison.Ordinal);
        Assert.Same(latestRevision, SoftwareFactoryApprovals.FindLatestSourceRevision(
            history, "demo-one"));
    }

    private static ChatMessage Message(MessageRole role, long sequence, string content) => new()
    {
        Role = role,
        Sequence = sequence,
        Content = content
    };
}