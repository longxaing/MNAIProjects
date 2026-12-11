using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MnaiWork.Api.Agent.Tools;
using MnaiWork.Api.Models;

namespace MnaiWork.Api.Agent.Workflows;

internal static class WorkflowEvidence
{
    private static readonly Regex Diagram = new(@"```mermaid\s*\r?\n\s*flowchart\s+(?:LR|TD)\b[^`]+```",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    private static readonly Regex Fingerprint = new(@"DeploymentFingerprint: ([A-Fa-f0-9]{64})\.",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    internal static string ArchitectureHash(ChatMessage architecture) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(architecture.Content))).ToLowerInvariant();

    internal static IReadOnlyList<ChatMessage> ForExecution(IReadOnlyList<ChatMessage> history,
        string executionId, string? projectSlug = null)
    {
        projectSlug ??= SelectedProject(history, executionId);
        var executions = new HashSet<string?> { executionId };
        if (projectSlug is not null)
        {
            foreach (var message in history.Where(message => message.Role == MessageRole.Tool
                && (Argument(message, "projectSlug") == projectSlug
                    || message.ToolSucceeded == true && message.Artifacts.Any(artifact =>
                        artifact.Kind == ArtifactKind.SourceZip && artifact.FileName == $"{projectSlug}-source.zip"))))
                executions.Add(message.WorkflowExecutionId);
        }
        // Legacy tools can identify a project, but unscoped diagrams/approval turns cannot
        // prove its architecture. Importing legacy source therefore requires fresh approval.
        return history.Where(message => executions.Contains(message.WorkflowExecutionId)
            && (message.WorkflowExecutionId is not null || message.Role == MessageRole.Tool && projectSlug is not null
                && (Argument(message, "projectSlug") == projectSlug || message.Artifacts.Any(artifact =>
                    artifact.Kind == ArtifactKind.SourceZip && artifact.FileName == $"{projectSlug}-source.zip")))).ToArray();
    }

    internal static string? ProjectForSource(IReadOnlyList<ChatMessage> history, string sourceId)
    {
        var source = history.Where(message => message.Role == MessageRole.Tool && message.ToolSucceeded == true)
            .SelectMany(message => message.Artifacts).FirstOrDefault(artifact => artifact.Kind == ArtifactKind.SourceZip
                && artifact.Id.Equals(sourceId, StringComparison.OrdinalIgnoreCase)
                && artifact.FileName.EndsWith("-source.zip", StringComparison.Ordinal));
        return source?.FileName[..^"-source.zip".Length];
    }

    internal static string? SelectedProject(IReadOnlyList<ChatMessage> history, string executionId)
    {
        // Only intake persists source-read arguments as a server-owned project selection.
        var read = history.LastOrDefault(message => message.WorkflowExecutionId == executionId
            && message.Role == MessageRole.Tool && message.ToolName == "read_project_workspace"
            && message.ToolSucceeded == true && Argument(message, "sourceArchiveFileId") is not null);
        return read is null ? null : ProjectForSource(history, Argument(read, "sourceArchiveFileId")!);
    }

    internal static Dictionary<string, string> Read(IReadOnlyList<ChatMessage> history, string? projectSlug = null)
    {
        var result = new Dictionary<string, string>();
        var architecture = ContextManager.FindLatestArchitecture(history);
        if (architecture is not null && architecture.Content.Length <= 30_000 && Diagram.IsMatch(architecture.Content))
        {
            result["architectureHash"] = ArchitectureHash(architecture);
            if (SoftwareFactoryApprovals.ValidateArchitecture(history) is null)
                result["approvedArchitectureHash"] = result["architectureHash"];
        }
        var source = history.Where(message => message.Role == MessageRole.Tool && message.ToolSucceeded == true)
            .SelectMany(message => message.Artifacts)
            .LastOrDefault(artifact => artifact.Kind == ArtifactKind.SourceZip
                && artifact.FileName.EndsWith("-source.zip", StringComparison.Ordinal)
                && (projectSlug is null || artifact.FileName == $"{projectSlug}-source.zip"));
        if (source is null) return result;
        var slug = source.FileName[..^"-source.zip".Length];
        result["projectSlug"] = slug;
        result["sourceArchiveFileId"] = source.Id;
        var previousPreview = history.LastOrDefault(message => message.Role == MessageRole.Tool
            && message.ToolName == "preview_azure_project" && message.ToolSucceeded == true
            && Argument(message, "projectSlug") == slug);
        result["cosmosDatabaseName"] = previousPreview is null ? "app" : Argument(previousPreview, "cosmosDatabaseName") ?? "app";
        result["cosmosContainerName"] = previousPreview is null ? "items" : Argument(previousPreview, "cosmosContainerName") ?? "items";
        result["healthCheckPath"] = previousPreview is null ? "/health" : Argument(previousPreview, "healthCheckPath") ?? "/health";
        var build = SoftwareFactoryApprovals.FindLatestBuild(history, slug);
        if (build?.ToolSucceeded != true || Argument(build, "sourceArchiveFileId") != source.Id) return result;
        var expected = new[]
        {
            ("backendPackageFileId", ArtifactKind.BackendPackage, $"{slug}-backend.zip"),
            ("frontendPackageFileId", ArtifactKind.FrontendPackage, $"{slug}-frontend.zip"),
            ("desktopScreenshotFileId", ArtifactKind.UiScreenshot, $"{slug}-ui-desktop.png"),
            ("mobileScreenshotFileId", ArtifactKind.UiScreenshot, $"{slug}-ui-mobile.png")
        };
        var buildEvidence = new Dictionary<string, string>();
        foreach (var (key, kind, fileName) in expected)
        {
            var artifact = build.Artifacts.SingleOrDefault(item => item.Kind == kind && item.FileName == fileName);
            if (artifact is null || string.IsNullOrWhiteSpace(artifact.Id)) return result;
            buildEvidence[key] = artifact.Id;
        }
        foreach (var pair in buildEvidence) result[pair.Key] = pair.Value;
        result["buildId"] = build.Id;
        var preview = history.LastOrDefault(message => message.Role == MessageRole.Tool
            && message.ToolName == "preview_azure_project"
            && message.Sequence > build.Sequence
            && (Argument(message, "projectSlug") is null || Argument(message, "projectSlug") == slug));
        var fingerprint = preview is null || preview.ToolSucceeded != true
            || Argument(preview, "backendPackageFileId") != result["backendPackageFileId"]
            || Argument(preview, "frontendPackageFileId") != result["frontendPackageFileId"]
            ? Match.Empty : Fingerprint.Match(preview.Content);
        if (fingerprint.Success) result["deploymentFingerprint"] = fingerprint.Groups[1].Value;
        return result;
    }

    internal static bool IsCurrentBuild(IReadOnlyDictionary<string, string> evidence) =>
        new[] { "sourceArchiveFileId", "buildId", "backendPackageFileId", "frontendPackageFileId",
            "desktopScreenshotFileId", "mobileScreenshotFileId" }.All(key => evidence.ContainsKey(key));

    internal static string? Argument(ChatMessage message, string name) =>
        message.ToolArguments is { ValueKind: System.Text.Json.JsonValueKind.Object } args
        && args.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString() : null;
}
