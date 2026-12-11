using System.Text.Json;
using System.Text.RegularExpressions;
using MnaiWork.Api.Models;

namespace MnaiWork.Api.Agent;

internal static class BuildEvidence
{
    internal static bool IsContinuation(IReadOnlyList<ChatMessage> history)
    {
        var content = history.LastOrDefault(message => message.Role == MessageRole.User)?.Content.Trim();
        return content is "继续" or "继续修复" or "continue" or "Continue" or "APPROVE UI"
            || content?.StartsWith("CONTINUE REPAIR ", StringComparison.Ordinal) == true;
    }

    internal static string? LatestProjectSlug(IReadOnlyList<ChatMessage> history)
    {
        var source = history.Where(message => message.Role == MessageRole.Tool)
            .OrderBy(message => message.Sequence)
            .SelectMany(message => message.Artifacts
                .Where(artifact => artifact.Kind == ArtifactKind.SourceZip))
            .LastOrDefault();
        const string suffix = "-source.zip";
        return source is not null && source.FileName.EndsWith(suffix, StringComparison.Ordinal)
            ? source.FileName[..^suffix.Length]
            : null;
    }

    internal static bool UsesChinese(IReadOnlyList<ChatMessage> history) => UseChineseReply(history);

    internal static string? GetBlockingReply(IReadOnlyList<ChatMessage> history)
    {
        var source = history.Where(message => message.Role == MessageRole.Tool)
            .OrderBy(message => message.Sequence)
            .SelectMany(message => message.Artifacts
                .Where(artifact => artifact.Kind == ArtifactKind.SourceZip)
                .Select(artifact => (message.Sequence, Artifact: artifact)))
            .LastOrDefault();
        const string suffix = "-source.zip";
        if (source.Artifact is null || !source.Artifact.FileName.EndsWith(suffix, StringComparison.Ordinal)) return null;
        var slug = source.Artifact.FileName[..^suffix.Length];
        var build = history.Where(message => message.Role == MessageRole.Tool && message.ToolName == "build_test_project")
            .OrderBy(message => message.Sequence)
            .LastOrDefault(message => Argument(message, "projectSlug") == slug
                || message.Artifacts.Any(artifact => artifact.Kind == ArtifactKind.BuildReport
                    && artifact.FileName == $"{slug}-build-report.txt"));
        var chinese = UseChineseReply(history);
        var prefix = chinese
            ? $"项目 {slug} 的当前源码尚未通过完整构建验收，不能确认截图或部署包已生成，也不能进入 UI 审批或部署预览。"
            : $"The current source for project {slug} has not passed complete build verification. Screenshots and deployment packages are not confirmed; UI approval and deployment preview cannot proceed.";
        if (build is null || build.Sequence < source.Sequence)
            return prefix + (chinese
                ? "\n最新源码需要重新执行 build_test_project；修改源码不等于构建成功。"
                : "\nRun build_test_project against the latest source. Updating source is not a successful build.");
        if (build.ToolSucceeded != true)
        {
            return prefix + "\n" + FormatUserDiagnostic(build.Content, slug, chinese);
        }
        if (Argument(build, "sourceArchiveFileId") != source.Artifact.Id)
            return prefix + (chinese
                ? "\n成功记录没有关联到当前源码版本，需要重新构建确认。"
                : "\nThe successful record is not linked to the current source revision. Rebuild to verify it.");
        if (!HasArtifact(build, ArtifactKind.BackendPackage, $"{slug}-backend.zip")
            || !HasArtifact(build, ArtifactKind.FrontendPackage, $"{slug}-frontend.zip")
            || !HasArtifact(build, ArtifactKind.UiScreenshot, $"{slug}-ui-desktop.png")
            || !HasArtifact(build, ArtifactKind.UiScreenshot, $"{slug}-ui-mobile.png"))
            return prefix + (chinese
                ? "\n成功记录缺少前后端 ZIP 或桌面、移动端截图，产物不完整。"
                : "\nThe successful record is missing backend/frontend ZIPs or desktop/mobile screenshots. Build artifacts are incomplete.");
        return null;
    }

    private static readonly Regex ReplyLanguage = new(
        @"\b(?:respond|reply|answer|continue)\s+in\s+(?<language>English|Chinese)\b|(?:用|使用)\s*(?<language>英文|英语|中文|汉语)\s*(?:回复|回答)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static bool UseChineseReply(IReadOnlyList<ChatMessage> history)
    {
        var users = history.Where(message => message.Role == MessageRole.User)
            .OrderByDescending(message => message.Sequence).ToArray();
        foreach (var user in users)
        {
            var matches = ReplyLanguage.Matches(user.Content);
            if (matches.Count == 0) continue;
            var language = matches[matches.Count - 1].Groups["language"].Value;
            return language.Equals("Chinese", StringComparison.OrdinalIgnoreCase) || language is "中文" or "汉语";
        }
        var request = users.FirstOrDefault(message =>
        {
            var content = message.Content.Trim();
            return content.Length > 0 && content is not ("继续" or "继续修复")
                && !content.Equals("continue", StringComparison.OrdinalIgnoreCase)
                && !content.StartsWith("APPROVE ", StringComparison.Ordinal)
                && !content.StartsWith("DEPLOY ", StringComparison.Ordinal)
                && !content.StartsWith("CONTINUE REPAIR ", StringComparison.Ordinal);
        });
        return request?.Content.Any(character => character is >= '\u4e00' and <= '\u9fff') == true;
    }

    private static bool HasArtifact(ChatMessage build, ArtifactKind kind, string name) =>
        build.Artifacts.Any(artifact => artifact.Kind == kind && artifact.FileName == name
            && !string.IsNullOrWhiteSpace(artifact.Id));

    private static string FormatUserDiagnostic(string content, string slug, bool chinese)
    {
        if (!content.StartsWith("Build/test failed.", StringComparison.Ordinal))
        {
            var raw = content.Length > 2000 ? content[..2000] : content;
            return (chinese
                ? "最近一次构建失败或缺少明确成功记录。真实工具诊断：\n"
                : "The latest build failed or has no explicit success record. Actual tool diagnostic:\n") + raw;
        }

        var stage = ExtractLineValue(content, "failedStage=");
        var signature = ExtractSection(content, "failureSignature:", "failedStageDiagnostic:");
        if (string.IsNullOrWhiteSpace(signature))
        {
            signature = ExtractLineValue(content, "summary=") ?? string.Empty;
        }
        if (signature.Length > 1200)
        {
            signature = signature[..1200] + "\n...";
        }

        if (chinese)
        {
            var stageLine = string.IsNullOrWhiteSpace(stage) ? string.Empty : $"失败阶段：{stage}\n";
            var errorBlock = string.IsNullOrWhiteSpace(signature) ? string.Empty : $"主要报错：\n{signature}\n\n";
            return $"{stageLine}{errorBlock}完整日志可下载上方的构建报告。请回复「继续」或 `CONTINUE REPAIR {slug}` 基于当前最新源码继续修复并重新构建。";
        }
        var enStage = string.IsNullOrWhiteSpace(stage) ? string.Empty : $"Failed stage: {stage}\n";
        var enError = string.IsNullOrWhiteSpace(signature) ? string.Empty : $"Primary error:\n{signature}\n\n";
        return $"{enStage}{enError}Download the build report above for full logs. Reply `continue` or `CONTINUE REPAIR {slug}` to repair and rebuild from the latest source.";
    }

    private static string? ExtractLineValue(string content, string prefix)
    {
        foreach (var line in content.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                var value = trimmed[prefix.Length..].Trim();
                var exitIndex = value.IndexOf(" exitCode=", StringComparison.Ordinal);
                return exitIndex >= 0 ? value[..exitIndex].Trim() : value;
            }
        }
        return null;
    }

    private static string? ExtractSection(string content, string startMarker, string endMarker)
    {
        var start = content.IndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0) return null;
        start += startMarker.Length;
        var end = content.IndexOf(endMarker, start, StringComparison.Ordinal);
        return (end < 0 ? content[start..] : content[start..end]).Trim();
    }

    private static string? Argument(ChatMessage message, string name) =>
        message.ToolArguments is { ValueKind: JsonValueKind.Object } arguments
        && arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}