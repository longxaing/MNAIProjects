using System.IO.Compression;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using MnaiWork.BuildExecution;
using MnaiWork.Api.Configuration;
using MnaiWork.Api.Data;
using MnaiWork.Api.Infrastructure;
using MnaiWork.Api.Models;
using MnaiWork.Api.Storage;
using MnaiWork.Api.Agent.Workflows;
using Microsoft.Extensions.Options;

namespace MnaiWork.Api.Agent.Tools;

public sealed class CreateProjectWorkspaceTool : IAgentTool
{
    private const string TemplatePrefix = "MnaiWork.Api.Agent.ProjectTemplate/";
    private static readonly Regex SlugPattern = new(
        "^[a-z0-9](?:[a-z0-9-]{1,22}[a-z0-9])?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IFileStorage _storage;
    private readonly IServiceScopeFactory _scopeFactory;

    internal static bool IsValidSlug(string? slug) => slug is not null && SlugPattern.IsMatch(slug);

    public CreateProjectWorkspaceTool(
        IFileStorage storage,
        IServiceScopeFactory scopeFactory)
    {
        _storage = storage;
        _scopeFactory = scopeFactory;
    }

    public string Name => "create_project_workspace";

    public string Description =>
        "Create a new immutable React + ASP.NET Core project source ZIP from the platform template. " +
        "The template includes a solution, npm lockfile, xUnit unit/integration tests, Vitest, and " +
        "Playwright. Requires exact user approval after a Mermaid architecture proposal.";

    public string ParametersSchema => """
    {
      "type": "object",
      "properties": {
        "projectSlug": {
          "type": "string",
          "description": "3-24 lowercase letters, numbers, or hyphens; start and end alphanumeric."
        }
      },
      "required": ["projectSlug"]
    }
    """;

    public async Task<ToolResult> ExecuteAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        var slug = arguments.TryGetProperty("projectSlug", out var slugElement)
            ? slugElement.GetString()
            : null;
        if (!IsValidSlug(slug))
        {
            return ToolResult.Fail(
                "projectSlug must be 3-24 lowercase letters, numbers, or hyphens and start/end alphanumeric.");
        }

        using (var scope = _scopeFactory.CreateScope())
        {
            var messages = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
            var history = await context.ReadHistoryAsync(messages, ct);
            var approvalError = SoftwareFactoryApprovals.ValidateArchitecture(history);
            if (approvalError is not null)
            {
                return ToolResult.Fail(approvalError);
            }
            var existingRevision = SoftwareFactoryApprovals.FindLatestSourceRevision(history, slug!);
            if (existingRevision is not null)
            {
                return ToolResult.Fail(
                    $"Project '{slug}' already exists. Continue from latest sourceArchiveFileId=" +
                    $"{existingRevision.Id} with update_project_workspace.");
            }
        }

        var files = LoadTemplateFiles();
        ProjectArchive.Validate(files);

        var archive = ProjectArchive.Create(files);
        var artifact = await _storage.UploadAsync(
            new ArtifactOwner(context.UserId, context.ThreadId),
            $"{slug}-source.zip",
            ArtifactKind.SourceZip,
            archive,
            "application/zip",
            ct);
        return ToolResult.Ok(
            $"Project workspace created from the platform template. " +
            $"sourceArchiveFileId={artifact.Id}; files={files.Count}; sizeBytes={archive.Length}. " +
            "Replace or delete placeholder tests (tests/backend.unit/CalculatorTests.cs, fixture-notes tests, " +
            "src/frontend/tests/e2e/contract.spec.ts), update src/frontend/acceptance.json, and keep " +
            "src/frontend/package.json dependencies and package-lock.json unchanged (use inline SVG icons).",
            artifact);
    }

    internal static Dictionary<string, string> LoadTemplateFiles()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resourceName in assembly.GetManifestResourceNames()
                     .Where(name => name.StartsWith(TemplatePrefix, StringComparison.Ordinal)))
        {
            var path = resourceName[TemplatePrefix.Length..].Replace('\\', '/');
            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Embedded project template '{resourceName}' is missing.");
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            files[ProjectArchive.NormalizePath(path)] = reader.ReadToEnd();
        }
        return files;
    }
}

public sealed class ProjectFileChange
{
    public string Path { get; set; } = string.Empty;
    public string? Content { get; set; }
    public bool Delete { get; set; }
}

public sealed class UpdateProjectWorkspaceRequest
{
    public string ProjectSlug { get; set; } = string.Empty;
    public string? SourceArchiveFileId { get; set; }
    public List<ProjectFileChange> Files { get; set; } = new();
}

public sealed class UpdateProjectWorkspaceTool : IAgentTool
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IFileStorage _storage;

    public UpdateProjectWorkspaceTool(IServiceScopeFactory scopeFactory, IFileStorage storage)
    {
        _scopeFactory = scopeFactory;
        _storage = storage;
    }

    public string Name => "update_project_workspace";

    public string Description =>
        "Create or update an immutable generated-project source ZIP. Supply complete UTF-8 text " +
        "files. Batch all files for one logical implementation or repair into a single call; each " +
        "call creates a complete source revision. To continue editing, pass the latest " +
        "sourceArchiveFileId returned by this tool.";

    public string ParametersSchema => """
    {
      "type": "object",
      "properties": {
        "projectSlug": { "type": "string" },
        "sourceArchiveFileId": { "type": "string" },
        "files": {
          "type": "array",
          "items": {
            "type": "object",
            "properties": {
              "path": { "type": "string" },
              "content": { "type": "string" },
              "delete": { "type": "boolean", "default": false }
            },
            "required": ["path"]
          }
        }
      },
      "required": ["projectSlug", "files"]
    }
    """;

    public async Task<ToolResult> ExecuteAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        UpdateProjectWorkspaceRequest? request;
        try
        {
            request = arguments.Deserialize<UpdateProjectWorkspaceRequest>(JsonDefaults.Options);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is null || request.Files.Count == 0)
        {
            return ToolResult.Fail("At least one project file change is required.");
        }
        if (!CreateProjectWorkspaceTool.IsValidSlug(request.ProjectSlug))
        {
            return ToolResult.Fail(
                "projectSlug must be 3-24 lowercase letters, numbers, or hyphens and start/end alphanumeric.");
        }
        if (string.IsNullOrWhiteSpace(request.SourceArchiveFileId))
        {
            return ToolResult.Fail(
                "sourceArchiveFileId is required. Create the approved project workspace first.");
        }

        using (var scope = _scopeFactory.CreateScope())
        {
            var messages = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
            var history = await context.ReadHistoryAsync(messages, ct);
            var approvalError = SoftwareFactoryApprovals.ValidateSourceChangeAuthorization(
                history,
                request.ProjectSlug);
            if (approvalError is not null)
            {
                return ToolResult.Fail(approvalError);
            }
            var revisionError = SoftwareFactoryApprovals.ValidateLatestSourceRevision(
                history,
                request.ProjectSlug,
                request.SourceArchiveFileId);
            if (revisionError is not null)
            {
                return ToolResult.Fail(revisionError);
            }
        }

        Dictionary<string, string> files;
        try
        {
            files = await LoadSourceFilesAsync(request.SourceArchiveFileId, context.ThreadId, ct);
            foreach (var change in request.Files)
            {
                var path = ProjectArchive.NormalizePath(change.Path);
                if (change.Delete)
                {
                    files.Remove(path);
                }
                else
                {
                    files[path] = change.Content
                        ?? throw new InvalidDataException($"File '{path}' is missing content.");
                }
            }
            ProjectArchive.Validate(files);
            WorkspacePreflight.Validate(files, request.Files);
        }
        catch (InvalidDataException ex)
        {
            return ToolResult.Fail(ex.Message);
        }

        var archive = ProjectArchive.Create(files);
        var artifact = await _storage.UploadAsync(
            new ArtifactOwner(context.UserId, context.ThreadId),
            $"{request.ProjectSlug}-source.zip",
            ArtifactKind.SourceZip,
            archive,
            "application/zip",
            ct);
        return ToolResult.Ok(
            $"Project workspace updated. sourceArchiveFileId={artifact.Id}; " +
            $"changedFiles={request.Files.Count}; totalFiles={files.Count}; sizeBytes={archive.Length}.",
            artifact);
    }

    private async Task<Dictionary<string, string>> LoadSourceFilesAsync(
        string? sourceArchiveFileId,
        string threadId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourceArchiveFileId))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        using var scope = _scopeFactory.CreateScope();
        var messages = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
        var artifact = await ThreadArtifacts.FindAsync(messages, threadId, sourceArchiveFileId, ct);
        if (artifact is null || artifact.Kind != ArtifactKind.SourceZip)
        {
            throw new InvalidDataException(
                "sourceArchiveFileId must reference a source ZIP from this conversation.");
        }
        var content = await _storage.ReadBytesAsync(artifact.BlobPath, ct)
            ?? throw new InvalidDataException("The source ZIP no longer exists in storage.");
        return ProjectArchive.Read(content);
    }
}

public sealed class ReadProjectWorkspaceTool : IAgentTool
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IFileStorage _storage;

    public ReadProjectWorkspaceTool(IServiceScopeFactory scopeFactory, IFileStorage storage)
    {
        _scopeFactory = scopeFactory;
        _storage = storage;
    }

    public string Name => "read_project_workspace";

    public string Description =>
        "List files, search all files for text, or read up to 12 UTF-8 text files in one call from " +
        "a generated source ZIP in this conversation. Prefer query to locate symbols and paths to " +
        "read related product and test files together during repairs.";

    public string ParametersSchema => """
    {
      "type": "object",
      "properties": {
        "sourceArchiveFileId": { "type": "string" },
                "path": { "type": "string", "description": "Read one file; omit to list all files." },
                "query": {
                    "type": "string",
                    "description": "Case-insensitive literal text to search across workspace files."
                },
                "paths": {
                    "type": "array",
                    "description": "Read up to 12 related files in one call.",
                    "items": { "type": "string" },
                    "maxItems": 12
                }
      },
      "required": ["sourceArchiveFileId"]
    }
    """;

    public async Task<ToolResult> ExecuteAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        if (!arguments.TryGetProperty("sourceArchiveFileId", out var idElement)
            || idElement.GetString() is not { Length: > 0 } fileId)
        {
            return ToolResult.Fail("sourceArchiveFileId is required.");
        }

        using var scope = _scopeFactory.CreateScope();
        var messages = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
        var artifact = await ThreadArtifacts.FindAsync(messages, context.ThreadId, fileId, ct);
        if (artifact is null || artifact.Kind != ArtifactKind.SourceZip)
        {
            return ToolResult.Fail("The source ZIP does not exist in this conversation.");
        }
        var content = await _storage.ReadBytesAsync(artifact.BlobPath, ct);
        if (content is null)
        {
            return ToolResult.Fail("The source ZIP no longer exists in storage.");
        }

        try
        {
            var files = ProjectArchive.Read(content);
            var requestedPath = arguments.TryGetProperty("path", out var pathElement)
                ? pathElement.GetString()
                : null;
            var requestedPaths = arguments.TryGetProperty("paths", out var pathsElement)
                && pathsElement.ValueKind == JsonValueKind.Array
                ? pathsElement.EnumerateArray()
                    .Select(item => item.GetString())
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Cast<string>()
                    .ToList()
                : new List<string>();
            if (!string.IsNullOrWhiteSpace(requestedPath))
            {
                requestedPaths.Insert(0, requestedPath);
            }
            requestedPaths = requestedPaths.Distinct(StringComparer.Ordinal).ToList();
            var query = arguments.TryGetProperty("query", out var queryElement)
                ? queryElement.GetString()
                : null;
            if (!string.IsNullOrWhiteSpace(query))
            {
                if (query.Length > 200)
                {
                    return ToolResult.Fail("Workspace search query must not exceed 200 characters.");
                }
                var matches = files
                    .OrderBy(file => file.Key, StringComparer.Ordinal)
                    .SelectMany(file => file.Value
                        .Split('\n')
                        .Select((line, index) => new { file.Key, Line = index + 1, Text = line.TrimEnd('\r') }))
                    .Where(match => match.Text.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .Take(200)
                    .Select(match => $"{match.Key}:{match.Line}: {match.Text}")
                    .ToArray();
                return ToolResult.Ok(matches.Length == 0
                    ? $"No workspace matches for '{query}'."
                    : string.Join("\n", matches));
            }
            if (requestedPaths.Count == 0)
            {
                return ToolResult.Ok(string.Join("\n", files.Keys.OrderBy(path => path)));
            }
            if (requestedPaths.Count > 12)
            {
                return ToolResult.Fail("At most 12 workspace files can be read in one call.");
            }

            var output = new StringBuilder();
            foreach (var requested in requestedPaths)
            {
                var path = ProjectArchive.NormalizePath(requested);
                if (!files.TryGetValue(path, out var text))
                {
                    return ToolResult.Fail($"File '{path}' was not found in the source ZIP.");
                }
                if (output.Length > 0)
                {
                    output.AppendLine();
                }
                output.AppendLine($"===== {path} =====");
                output.AppendLine(FormatWithLineNumbers(text));
                if (output.Length > 100_000)
                {
                    output.AppendLine("[combined output truncated]");
                    break;
                }
            }
            return ToolResult.Ok(output.ToString());
        }
        catch (InvalidDataException ex)
        {
            return ToolResult.Fail(ex.Message);
        }
    }

    private static string FormatWithLineNumbers(string text)
    {
        var bounded = text.Length > 30_000 ? text[..30_000] : text;
        var lines = bounded.Split('\n');
        var sb = new StringBuilder(bounded.Length + lines.Length * 7);
        for (var i = 0; i < lines.Length; i++)
        {
            sb.Append($"{i + 1,4}: {lines[i].TrimEnd('\r')}\n");
        }
        if (text.Length > 30_000)
        {
            sb.AppendLine("[truncated]");
        }
        return sb.ToString().TrimEnd('\n');
    }
}

public sealed class BuildTestProjectRequest
{
    public string ProjectSlug { get; set; } = string.Empty;
    public string SourceArchiveFileId { get; set; } = string.Empty;
    public string SolutionPath { get; set; } = "GeneratedApp.sln";
    public string BackendProjectPath { get; set; } = "src/backend/GeneratedApp.Api.csproj";
    public string FrontendDirectory { get; set; } = "src/frontend";
}

public sealed class BuildTestProjectTool : IAgentTool
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IFileStorage _storage;
    private readonly BuildExecutor _executor;
    private readonly IOptionsMonitor<BuildExecutionOptions> _options;

    public BuildTestProjectTool(
        IServiceScopeFactory scopeFactory,
        IFileStorage storage,
        BuildExecutor executor,
        IOptionsMonitor<BuildExecutionOptions> options)
    {
        _scopeFactory = scopeFactory;
        _storage = storage;
        _executor = executor;
        _options = options;
    }

    public string Name => "build_test_project";

    public string Description =>
        "Build and test an immutable source ZIP in an isolated E2B sandbox using a fixed " +
        "restore, build, .NET tests, frontend tests, frontend build, Playwright E2E, and publish " +
        "pipeline. Successful builds return desktop/mobile screenshots plus deployment packages.";

    public string ParametersSchema => """
    {
      "type": "object",
      "properties": {
        "projectSlug": { "type": "string" },
        "sourceArchiveFileId": { "type": "string" },
        "solutionPath": { "type": "string", "default": "GeneratedApp.sln" },
        "backendProjectPath": { "type": "string", "default": "src/backend/GeneratedApp.Api.csproj" },
        "frontendDirectory": { "type": "string", "default": "src/frontend" }
      },
      "required": ["projectSlug", "sourceArchiveFileId"]
    }
    """;

    public async Task<ToolResult> ExecuteAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        BuildTestProjectRequest? request;
        try
        {
            request = arguments.Deserialize<BuildTestProjectRequest>(JsonDefaults.Options);
        }
        catch (JsonException)
        {
            request = null;
        }
        if (request is null || string.IsNullOrWhiteSpace(request.SourceArchiveFileId))
        {
            return ToolResult.Fail("A valid sourceArchiveFileId is required.");
        }
        if (!CreateProjectWorkspaceTool.IsValidSlug(request.ProjectSlug))
        {
            return ToolResult.Fail("A valid projectSlug is required.");
        }
        if (!_options.CurrentValue.Enabled)
        {
            return ToolResult.Fail("E2B build execution is disabled by the Cosmos deployment profile.");
        }

        using var scope = _scopeFactory.CreateScope();
        var messages = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
        var history = await context.ReadHistoryAsync(messages, ct);
        var revisionError = SoftwareFactoryApprovals.ValidateLatestSourceRevision(
            history,
            request.ProjectSlug,
            request.SourceArchiveFileId);
        if (revisionError is not null)
        {
            return ToolResult.Fail(revisionError);
        }
        var source = await ThreadArtifacts.FindAsync(
            messages, context.ThreadId, request.SourceArchiveFileId, ct);
        if (source is null || source.Kind != ArtifactKind.SourceZip)
        {
            return ToolResult.Fail("The source ZIP does not exist in this conversation.");
        }
        var sourceBytes = await _storage.ReadBytesAsync(source.BlobPath, ct);
        if (sourceBytes is null)
        {
            return ToolResult.Fail("The source ZIP no longer exists in storage.");
        }

        try
        {
            var response = await _executor.ExecuteAsync(
                sourceBytes,
                request.SolutionPath,
                request.BackendProjectPath,
                request.FrontendDirectory,
                ct,
                $"{context.UserId}:{context.ThreadId}:{request.ProjectSlug}");
            var owner = new ArtifactOwner(context.UserId, context.ThreadId);
            var reportBytes = Encoding.UTF8.GetBytes(BuildReport(response));
            var report = await _storage.UploadAsync(
                owner,
                $"{request.ProjectSlug}-build-report.txt",
                ArtifactKind.BuildReport,
                reportBytes,
                "text/plain; charset=utf-8",
                ct);

            if (!response.Succeeded)
            {
                return ToolResult.Fail(
                    BuildFailureDiagnostics.Create(response, report.Id, sourceBytes),
                    new[] { report });
            }

            var backendBytes = DecodePackage(
                response.BackendPackageBase64, "backend", 48 * 1024 * 1024);
            var frontendBytes = DecodePackage(
                response.FrontendPackageBase64, "frontend", 24 * 1024 * 1024);
            var desktopBytes = DecodePackage(
                response.DesktopScreenshotBase64, "desktop UI screenshot", 5 * 1024 * 1024);
            var mobileBytes = DecodePackage(
                response.MobileScreenshotBase64, "mobile UI screenshot", 5 * 1024 * 1024);
            var desktop = await _storage.UploadAsync(
                owner,
                $"{request.ProjectSlug}-ui-desktop.png",
                ArtifactKind.UiScreenshot,
                desktopBytes,
                "image/png",
                ct);
            var mobile = await _storage.UploadAsync(
                owner,
                $"{request.ProjectSlug}-ui-mobile.png",
                ArtifactKind.UiScreenshot,
                mobileBytes,
                "image/png",
                ct);
            var backend = await _storage.UploadAsync(
                owner,
                $"{request.ProjectSlug}-backend.zip",
                ArtifactKind.BackendPackage,
                backendBytes,
                "application/zip",
                ct);
            var frontend = await _storage.UploadAsync(
                owner,
                $"{request.ProjectSlug}-frontend.zip",
                ArtifactKind.FrontendPackage,
                frontendBytes,
                "application/zip",
                ct);

            return ToolResult.Ok(
                $"Build and all tests passed. buildReportFileId={report.Id}; " +
                $"desktopScreenshotFileId={desktop.Id}; mobileScreenshotFileId={mobile.Id}; " +
                $"backendPackageFileId={backend.Id}; frontendPackageFileId={frontend.Id}. " +
                "Show both screenshots to the user and wait for APPROVE UI before Azure preview.",
                new[] { report, desktop, mobile, backend, frontend });
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or InvalidDataException
            or HttpRequestException
            or TaskCanceledException
            or FormatException)
        {
            return ToolResult.Fail(
                $"E2B build execution failed: {ex.Message} " +
                "Verify the E2B API key, template ID, template runner, and E2B service availability.");
        }
    }

    private static byte[] DecodePackage(string? content, string name, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new InvalidOperationException($"Build execution omitted the {name} package.");
        }
        var bytes = Convert.FromBase64String(content);
        if (bytes.Length == 0 || bytes.Length > maxBytes)
        {
            throw new InvalidDataException(
                $"Build execution returned an invalid {name} size.");
        }
        return bytes;
    }

    private static string BuildReport(BuildProjectResponse response)
    {
        var report = new StringBuilder();
        report.AppendLine(response.Summary);
        if (!string.IsNullOrWhiteSpace(response.BuildId))
        {
            report.AppendLine($"BuildId: {response.BuildId}");
        }
        foreach (var step in response.Steps)
        {
            report.AppendLine();
            report.AppendLine($"## {step.Name}: {(step.Succeeded ? "passed" : "failed")} " +
                $"(exit={step.ExitCode}, durationMs={step.DurationMilliseconds})");
            report.AppendLine(step.Output);
        }
        return report.ToString();
    }
}

internal static class BuildFailureDiagnostics
{
    private static readonly Regex AnsiEscape = new(
        "\\x1B(?:[@-_][0-?]*[ -/]*[@-~]|\\[[0-?]*[ -/]*[@-~])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex TempWorkspacePrefix = new(
        @"(?:[A-Za-z]:)?[^\s()\[\]""']*?[\\/]mnai-build[\\/][0-9a-f]{32}[\\/]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ProjectFilePath = new(
        @"(?<path>(?:src|tests)[\\/][^():\r\n]+?\.(?:cs|csproj|ts|tsx|js|jsx|json))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ProjectFileLocation = new(
        @"(?<path>(?:src|tests)[\\/][^():\r\n]+?\.(?:cs|csproj|ts|tsx|js|jsx|json))(?:\((?<line>\d+)(?:,\d+)?\)|:(?<line>\d+))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string Create(BuildProjectResponse response, string reportId, byte[]? sourceBytes = null)
    {
        var failedStep = response.Steps.LastOrDefault(step => !step.Succeeded);
        var raw = failedStep?.Output ?? response.Summary;
        var diagnostic = AnsiEscape.Replace(raw, string.Empty).Trim();
        if (diagnostic.Length > 12_000)
        {
            diagnostic = "[earlier output truncated]\n" + diagnostic[^12_000..];
        }

        var signature = ExtractSignature(diagnostic, response.Summary, failedStep?.Name);
        var implicatedFiles = ProjectFilePath.Matches(diagnostic)
            .Select(match => match.Groups["path"].Value.Replace('\\', '/'))
            .Distinct(StringComparer.Ordinal)
            .Take(12)
            .ToArray();
        var codeContext = ExtractCodeContext(diagnostic, sourceBytes);
        var passedStages = string.Join(
            ", ",
            response.Steps.Where(step => step.Succeeded).Select(step => step.Name));
        var extraGuidance = new StringBuilder();
        if (string.Equals(failedStep?.Name, "npm ci", StringComparison.Ordinal)
            || diagnostic.Contains("from lock file", StringComparison.OrdinalIgnoreCase))
        {
            extraGuidance.Append("\nRestore the template src/frontend/package.json and src/frontend/package-lock.json without adding or modifying npm dependencies/versions; replace un-locked imports (such as icon libraries) with inline SVG or CSS.");
        }
        if (diagnostic.Contains("Calculator", StringComparison.Ordinal)
            && (diagnostic.Contains("CS0103", StringComparison.Ordinal)
                || diagnostic.Contains("CalculatorTests.cs", StringComparison.Ordinal)))
        {
            extraGuidance.Append("\ntests/backend.unit/CalculatorTests.cs references the removed template Calculator class. Delete it in update_project_workspace ({\"path\":\"tests/backend.unit/CalculatorTests.cs\",\"delete\":true}) or replace it with unit tests for your actual domain.");
        }
        return $"""
            Build/test failed. Do not ask the user to diagnose it and do not change the architecture.
            buildReportFileId={reportId}
            failedStage={failedStep?.Name ?? "pipeline setup"}
            exitCode={failedStep?.ExitCode.ToString() ?? "not available"}
            passedStages={passedStages}
            implicatedFiles={(implicatedFiles.Length == 0 ? "not detected" : string.Join(", ", implicatedFiles))}
            summary={response.Summary}

            failureSignature:
            {signature}

            failedStageDiagnostic:
            {diagnostic}{codeContext}

            Repair the latest SourceZip using this evidence. Read implicatedFiles together with the
            nearest product or test counterpart in one batch. Update all implicated product and test
            files together, preserve valid tests and deployment contracts, then rerun build_test_project.{extraGuidance}
            """;
    }

    private static string ExtractCodeContext(string diagnostic, byte[]? sourceBytes)
    {
        if (sourceBytes is null || sourceBytes.Length == 0)
        {
            return string.Empty;
        }

        Dictionary<string, string> files;
        try
        {
            files = ProjectArchive.Read(sourceBytes);
        }
        catch (InvalidDataException)
        {
            return string.Empty;
        }

        var locations = new List<(string Path, int Line)>();
        foreach (Match match in ProjectFileLocation.Matches(diagnostic))
        {
            var path = match.Groups["path"].Value.Replace('\\', '/');
            if (!int.TryParse(match.Groups["line"].Value, out var line) || line < 1)
            {
                continue;
            }
            if (!locations.Contains((path, line)))
            {
                locations.Add((path, line));
                if (locations.Count == 3)
                {
                    break;
                }
            }
        }

        if (locations.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder("\n\ncodeContext:\n");
        foreach (var (path, line) in locations)
        {
            if (!files.TryGetValue(path, out var text))
            {
                continue;
            }
            var lines = text.Split('\n');
            if (line > lines.Length)
            {
                continue;
            }
            var start = Math.Max(1, line - 8);
            var end = Math.Min(lines.Length, line + 8);
            sb.AppendLine($"{path} (around line {line}):");
            for (var current = start; current <= end; current++)
            {
                var marker = current == line ? ">>" : "  ";
                sb.AppendLine($"{marker}{current,4}: {lines[current - 1].TrimEnd('\r')}");
            }
        }
        return sb.Length > "\n\ncodeContext:\n".Length ? sb.ToString().TrimEnd() : string.Empty;
    }

    private static string ExtractSignature(string diagnostic, string fallback, string? failedStage)
    {
        var significant = diagnostic
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Contains("error", StringComparison.OrdinalIgnoreCase)
                || line.Contains("failed", StringComparison.OrdinalIgnoreCase)
                || line.Contains("exception", StringComparison.OrdinalIgnoreCase)
                || line.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                || line.Contains("expected", StringComparison.OrdinalIgnoreCase)
                || line.Contains("received", StringComparison.OrdinalIgnoreCase)
                || line.Contains("locator", StringComparison.OrdinalIgnoreCase)
                || line.Contains("HTTP 5", StringComparison.OrdinalIgnoreCase))
            .Select(line => TempWorkspacePrefix.Replace(line, string.Empty).Replace('\\', '/'))
            .Distinct(StringComparer.Ordinal)
            .Take(24)
            .ToList();
        var body = significant.Count > 0 ? string.Join('\n', significant) : fallback;
        return string.IsNullOrWhiteSpace(failedStage) ? body : $"{failedStage}\n{body}";
    }
}

internal static class WorkspacePreflight
{
    private static readonly Regex StatementImport = new(
        @"(?m)^\s*(?:import|export)\s+(?:type\s+)?(?:[^;\r\n{}]*|\{[^}]*\}|[^;\r\n{}]*\{[^}]*\})\s+from\s+[""'](?<spec>[^""']+)[""']|(?m)^\s*import\s+[""'](?<spec>[^""']+)[""']|\bimport\(\s*[""'](?<spec>[^""']+)[""']\s*\)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(200));

    public static void Validate(
        Dictionary<string, string> files,
        IReadOnlyList<ProjectFileChange> changes)
    {
        ValidatePlaceholderCalculatorTests(files);
        if (!files.Keys.Any(path => path.StartsWith("src/frontend/", StringComparison.Ordinal)))
        {
            return;
        }

        var template = CreateProjectWorkspaceTool.LoadTemplateFiles();
        if (!template.TryGetValue("src/frontend/package.json", out var templatePackageJson)
            || !template.TryGetValue("src/frontend/package-lock.json", out var templateLockJson))
        {
            return;
        }

        var lockTouched = changes.Any(change =>
            string.Equals(ProjectArchive.NormalizePath(change.Path), "src/frontend/package-lock.json", StringComparison.Ordinal));
        if (lockTouched)
        {
            if (!files.TryGetValue("src/frontend/package-lock.json", out var modifiedLock)
                || !string.Equals(NormalizeNewlines(modifiedLock), NormalizeNewlines(templateLockJson), StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "Do not modify or delete src/frontend/package-lock.json. Restore the template package-lock.json and keep its locked dependencies.");
            }
        }
        else if (!files.TryGetValue("src/frontend/package-lock.json", out var existingLock)
            || !string.Equals(NormalizeNewlines(existingLock), NormalizeNewlines(templateLockJson), StringComparison.Ordinal))
        {
            files["src/frontend/package-lock.json"] = templateLockJson;
        }

        if (!files.TryGetValue("src/frontend/package.json", out var currentPackageJson))
        {
            throw new InvalidDataException(
                $"src/frontend/package.json is required. Restore it as:\n{templatePackageJson}");
        }

        var allowedPackages = ValidatePackageJson(currentPackageJson, templatePackageJson);
        ValidateFrontendImports(files, allowedPackages);
        ValidateAcceptanceContract(files);
    }

    private static void ValidatePlaceholderCalculatorTests(IReadOnlyDictionary<string, string> files)
    {
        if (files.TryGetValue("tests/backend.unit/CalculatorTests.cs", out var calcTest)
            && calcTest.Contains("Calculator.", StringComparison.Ordinal)
            && files.ContainsKey("src/backend/Program.cs")
            && !files.Any(pair => pair.Key.StartsWith("src/backend/", StringComparison.Ordinal)
                && pair.Key.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                && pair.Value.Contains("class Calculator", StringComparison.Ordinal)))
        {
            throw new InvalidDataException(
                "tests/backend.unit/CalculatorTests.cs still references the removed template Calculator class and would fail dotnet build. " +
                "Pass {\"path\":\"tests/backend.unit/CalculatorTests.cs\",\"delete\":true} or replace it with unit tests for your backend domain.");
        }
    }

    private static HashSet<string> ValidatePackageJson(string currentJson, string templateJson)
    {
        JsonDocument currentDoc;
        try
        {
            currentDoc = JsonDocument.Parse(currentJson);
        }
        catch (JsonException)
        {
            throw new InvalidDataException($"src/frontend/package.json is not valid JSON. Restore it as:\n{templateJson}");
        }

        using (currentDoc)
        using (var templateDoc = JsonDocument.Parse(templateJson))
        {
            var currentRoot = currentDoc.RootElement;
            var templateRoot = templateDoc.RootElement;
            if (currentRoot.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException($"src/frontend/package.json must be a JSON object. Restore it as:\n{templateJson}");
            }

            var templateDeps = ReadStringMap(templateRoot, "dependencies");
            var templateDevDeps = ReadStringMap(templateRoot, "devDependencies");
            var templateScripts = ReadStringMap(templateRoot, "scripts");
            var currentDeps = ReadStringMap(currentRoot, "dependencies");
            var currentDevDeps = ReadStringMap(currentRoot, "devDependencies");
            var currentScripts = ReadStringMap(currentRoot, "scripts");

            if (!MapsEqual(currentDeps, templateDeps)
                || !MapsEqual(currentDevDeps, templateDevDeps)
                || templateScripts.Any(pair => !currentScripts.TryGetValue(pair.Key, out var value) || value != pair.Value))
            {
                throw new InvalidDataException(
                    "Do not add, remove, or change npm dependencies, versions, or required scripts in src/frontend/package.json " +
                    "(npm ci runs offline against the template lockfile; use inline SVG/CSS instead of external libraries such as lucide-react). " +
                    $"Restore src/frontend/package.json to:\n{templateJson}");
            }

            var allowed = new HashSet<string>(templateDeps.Keys, StringComparer.Ordinal);
            foreach (var key in templateDevDeps.Keys)
            {
                allowed.Add(key);
            }
            return allowed;
        }
    }

    private static void ValidateFrontendImports(
        IReadOnlyDictionary<string, string> files,
        IReadOnlySet<string> allowedPackages)
    {
        foreach (var (path, content) in files)
        {
            if ((!path.StartsWith("src/frontend/src/", StringComparison.Ordinal)
                 && !path.StartsWith("src/frontend/tests/", StringComparison.Ordinal))
                || (!path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                    && !path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase)
                    && !path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                    && !path.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            foreach (Match match in StatementImport.Matches(content))
            {
                var spec = match.Groups["spec"].Value;
                if (string.IsNullOrWhiteSpace(spec)
                    || spec.StartsWith("./", StringComparison.Ordinal)
                    || spec.StartsWith("../", StringComparison.Ordinal)
                    || spec.StartsWith("/", StringComparison.Ordinal)
                    || spec.StartsWith("node:", StringComparison.Ordinal)
                    || spec.StartsWith("vite/", StringComparison.Ordinal)
                    || spec.StartsWith("virtual:", StringComparison.Ordinal))
                {
                    continue;
                }

                var packageName = ExtractPackageName(spec);
                if (!allowedPackages.Contains(packageName))
                {
                    throw new InvalidDataException(
                        $"{path} imports '{spec}', which is not installed by the template package.json/package-lock.json. " +
                        "Remove that import and use inline SVG, CSS, or existing template packages instead.");
                }
            }
        }
    }

    private static void ValidateAcceptanceContract(IReadOnlyDictionary<string, string> files)
    {
        if (!files.TryGetValue("src/frontend/acceptance.json", out var raw))
        {
            throw new InvalidDataException("src/frontend/acceptance.json is required.");
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.GetProperty("version").GetInt32() != 1)
                throw new InvalidDataException("version must be 1.");
            RequireText(root, "name");
            RequireText(root, "submitButton");
            var mutation = root.GetProperty("mutation");
            if (RequireText(mutation, "method") is not ("POST" or "PUT" or "PATCH"))
                throw new InvalidDataException("mutation.method must be POST, PUT, or PATCH.");
            RequireApiPath(mutation, "path");
            RequireApiPath(root, "readPath");
            var fields = root.GetProperty("fields");
            if (fields.ValueKind != JsonValueKind.Array || fields.GetArrayLength() is < 1 or > 12)
                throw new InvalidDataException("fields must contain 1 to 12 labelled text inputs.");
            var hasUnique = false;
            foreach (var field in fields.EnumerateArray())
            {
                RequireText(field, "label");
                hasUnique |= RequireText(field, "value").Contains("{{unique}}", StringComparison.Ordinal);
            }
            if (!hasUnique || !RequireText(root, "expectedText").Contains("{{unique}}", StringComparison.Ordinal))
                throw new InvalidDataException("A field value and expectedText must contain {{unique}}.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException or FormatException)
        {
            throw new InvalidDataException(
                $"src/frontend/acceptance.json is invalid: {ex.Message} Provide version=1, name, fields [{{label,value}}], submitButton, mutation {{method,path}}, readPath, expectedText.");
        }
    }

    private static string RequireText(JsonElement element, string property)
    {
        var value = element.GetProperty(property).GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > 500)
            throw new InvalidDataException($"{property} must be nonempty and at most 500 characters.");
        return value;
    }

    private static void RequireApiPath(JsonElement element, string property)
    {
        var path = RequireText(element, property);
        if (!path.StartsWith("/api/", StringComparison.Ordinal) || path.Contains('?') || path.Contains('#'))
            throw new InvalidDataException($"{property} must be an /api/ path without a query or fragment.");
    }

    private static string ExtractPackageName(string spec)
    {
        if (spec.StartsWith("@", StringComparison.Ordinal))
        {
            var first = spec.IndexOf('/');
            if (first > 0)
            {
                var second = spec.IndexOf('/', first + 1);
                return second > 0 ? spec[..second] : spec;
            }
        }
        var slash = spec.IndexOf('/');
        return slash > 0 ? spec[..slash] : spec;
    }

    private static Dictionary<string, string> ReadStringMap(JsonElement root, string property)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!root.TryGetProperty(property, out var section) || section.ValueKind != JsonValueKind.Object)
        {
            return map;
        }
        foreach (var entry in section.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.String)
            {
                map[entry.Name] = entry.Value.GetString()!;
            }
        }
        return map;
    }

    private static bool MapsEqual(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right) =>
        left.Count == right.Count
        && left.All(pair => right.TryGetValue(pair.Key, out var value) && string.Equals(pair.Value, value, StringComparison.Ordinal));

    private static string NormalizeNewlines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
}

internal static class ProjectArchive
{
    private const int MaxFiles = 500;
    private const int MaxFileChars = 512_000;
    private const int MaxTotalChars = 8_000_000;

    public static Dictionary<string, string> Read(byte[] archiveBytes)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var stream = new MemoryStream(archiveBytes, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries.Where(entry => !string.IsNullOrEmpty(entry.Name)))
        {
            var path = NormalizePath(entry.FullName);
            if (entry.Length > MaxFileChars * 4L)
            {
                throw new InvalidDataException($"Source file '{path}' is too large.");
            }
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8, true);
            result[path] = reader.ReadToEnd();
        }
        Validate(result);
        return result;
    }

    public static byte[] Create(IReadOnlyDictionary<string, string> files)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                var entry = archive.CreateEntry(file.Key, CompressionLevel.Optimal);
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(file.Value);
            }
        }
        return stream.ToArray();
    }

    public static void Validate(IReadOnlyDictionary<string, string> files)
    {
        if (files.Count == 0 || files.Count > MaxFiles)
        {
            throw new InvalidDataException($"A workspace must contain 1-{MaxFiles} text files.");
        }
        var total = 0;
        foreach (var file in files)
        {
            _ = NormalizePath(file.Key);
            if (file.Value.Length > MaxFileChars)
            {
                throw new InvalidDataException($"Source file '{file.Key}' exceeds {MaxFileChars} characters.");
            }
            total = checked(total + file.Value.Length);
        }
        if (total > MaxTotalChars)
        {
            throw new InvalidDataException($"Workspace text exceeds {MaxTotalChars} characters.");
        }
    }

    public static string NormalizePath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim('/');
        var segments = normalized.Split('/');
        if (string.IsNullOrWhiteSpace(normalized)
            || Path.IsPathRooted(path)
            || segments.Any(segment => segment is "" or "." or "..")
            || segments.Any(segment => segment.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("dist", StringComparison.OrdinalIgnoreCase)
                || segment.Equals(".git", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"Project path '{path}' is not allowed.");
        }
        return normalized;
    }
}

internal static class SoftwareFactoryApprovals
{
    public const string ArchitecturePhrase = "APPROVE ARCHITECTURE";
    public const string ContinueRepairPrefix = "CONTINUE REPAIR ";
    public const string UiPhrase = "APPROVE UI";

    internal static ChatMessage? FindLatestBuild(IReadOnlyList<ChatMessage> history, string slug) =>
        history.LastOrDefault(message => message.Role == MessageRole.Tool
            && string.Equals(message.ToolName, "build_test_project", StringComparison.OrdinalIgnoreCase)
            && (BuildArgument(message, "projectSlug") == slug
                || message.Artifacts.Any(artifact => artifact.FileName == $"{slug}-build-report.txt"
                    || artifact.FileName == $"{slug}-backend.zip")));

    internal static string? ValidateBuildPackages(IReadOnlyList<ChatMessage> history, ChatMessage build, string slug)
    {
        if (build.ToolSucceeded != true || FindLatestBuild(history, slug)?.Id != build.Id)
            return "Deployment packages must come from the latest successful build attempt for this project.";
        var source = FindLatestSourceRevision(history, slug);
        return source is not null && BuildArgument(build, "sourceArchiveFileId") == source.Id
            ? null : "Deployment packages are not linked to the latest source revision. Rebuild before preview or deployment.";
    }

    private static string? BuildArgument(ChatMessage message, string name) =>
        message.ToolArguments is { ValueKind: JsonValueKind.Object } args
        && args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ApprovesArchitecture(ChatMessage approval, ChatMessage architecture)
    {
        if (approval.Role != MessageRole.User || approval.Sequence <= architecture.Sequence
            || approval.Content.Trim() != ArchitecturePhrase) return false;
        // Harness scopes exclude these users; the legacy runner retains its original approval rule.
        if (approval.WorkflowExecutionId is null) return true;
        return approval.WorkflowApproval is { Handler: "architecture", ExpectedPhrase: ArchitecturePhrase } receipt
            && receipt.ExecutionId == approval.WorkflowExecutionId && !string.IsNullOrEmpty(receipt.ActionId)
            && !string.IsNullOrEmpty(receipt.AfterTurnId) && receipt.AfterTurnId != approval.Id
            && receipt.Binding.GetValueOrDefault("architectureHash") == WorkflowEvidence.ArchitectureHash(architecture);
    }

    public static string? ValidateArchitecture(IReadOnlyList<ChatMessage> history)
    {
        var architecture = history.LastOrDefault(message =>
            message.Role == MessageRole.Assistant
            && message.Content.Contains("```mermaid", StringComparison.OrdinalIgnoreCase));
        if (architecture?.Content.Length > 30_000)
        {
            return "The Mermaid architecture proposal is too large. Render a concise diagram before approval.";
        }
        var approval = history.LastOrDefault(message => architecture is not null && ApprovesArchitecture(message, architecture));
        return architecture is not null && approval is not null
            ? null
            : $"Show a Mermaid architecture diagram and wait for the user to send exactly " +
              $"'{ArchitecturePhrase}' before creating the project workspace.";
    }

    public static string? ValidateSourceChangeAuthorization(
        IReadOnlyList<ChatMessage> history,
        string projectSlug)
    {
        var architecture = history.LastOrDefault(message =>
            message.Role == MessageRole.Assistant
            && message.Content.Contains("```mermaid", StringComparison.OrdinalIgnoreCase));
        var approval = history.LastOrDefault(message => architecture is not null && ApprovesArchitecture(message, architecture));
        return architecture is not null && approval is not null
            ? null
            : $"The latest Mermaid architecture must be approved with exact phrase " +
              $"'{ArchitecturePhrase}' before changing project '{projectSlug}'.";
    }

    public static string? ValidateLatestSourceRevision(
        IReadOnlyList<ChatMessage> history,
        string projectSlug,
        string sourceArchiveFileId)
    {
        var latest = FindLatestSourceRevision(history, projectSlug);
        if (latest is null)
        {
            return $"No source revision exists for project '{projectSlug}'.";
        }
        return string.Equals(latest.Id, sourceArchiveFileId, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"sourceArchiveFileId is stale. Use the latest revision for project '{projectSlug}': {latest.Id}";
    }

    public static Artifact? FindLatestSourceRevision(
        IReadOnlyList<ChatMessage> history,
        string projectSlug)
    {
        var expectedName = $"{projectSlug}-source.zip";
        return history
            .OrderBy(message => message.Sequence)
            .SelectMany(message => message.Artifacts)
            .LastOrDefault(artifact =>
                artifact.Kind == ArtifactKind.SourceZip
                && string.Equals(artifact.FileName, expectedName, StringComparison.Ordinal));
    }

    public static string? ValidateUi(
        IReadOnlyList<ChatMessage> history,
        ChatMessage buildMessage)
    {
        var screenshots = buildMessage.Artifacts.Count(
            artifact => artifact.Kind == ArtifactKind.UiScreenshot);
        var latestUser = history.LastOrDefault(message => message.Role == MessageRole.User);
        return screenshots >= 2
               && latestUser is not null
               && latestUser.Sequence > buildMessage.Sequence
               && string.Equals(latestUser.Content.Trim(), UiPhrase, StringComparison.Ordinal)
            ? null
            : $"Show the desktop and mobile UI screenshots and wait for the user to send exactly " +
              $"'{UiPhrase}' before Azure preview.";
    }
}