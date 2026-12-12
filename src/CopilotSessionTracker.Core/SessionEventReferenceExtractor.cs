using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CopilotSessionTracker.Core;

/// <summary>
/// Mutable accumulator passed across sequential <c>events.jsonl</c> lines during a full
/// or incremental scan. Tracking <see cref="PendingToolCalls"/> across incremental passes
/// ensures that a PR/issue creation tool started in one refresh and completed in the next
/// still captures the returned PR or issue number.
/// </summary>
public sealed class SessionEventScanState
{
    internal const int MaxPendingToolCalls = 32;

    public HashSet<SessionReference> References { get; }

    public Dictionary<string, string> PendingToolCalls { get; }

    public SessionEventScanState(
        IEnumerable<SessionReference>? existingReferences = null,
        IDictionary<string, string>? existingPendingToolCalls = null)
    {
        References = existingReferences is null
            ? new HashSet<SessionReference>()
            : new HashSet<SessionReference>(existingReferences);

        PendingToolCalls = existingPendingToolCalls is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(existingPendingToolCalls, StringComparer.Ordinal);
    }

    public void AddReference(SessionReferenceKind kind, int number, string? repository = null)
    {
        if (number <= 0)
        {
            return;
        }

        References.Add(new SessionReference(kind, number, SessionReference.NormalizeRepository(repository)));
    }

    public void TrackPendingToolCall(string toolCallId, string toolKind)
    {
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            return;
        }

        // Prevent unbounded growth if aborted turns leave uncompleted tool calls behind.
        if (PendingToolCalls.Count >= MaxPendingToolCalls && !PendingToolCalls.ContainsKey(toolCallId))
        {
            var firstKey = string.Empty;
            foreach (var key in PendingToolCalls.Keys)
            {
                firstKey = key;
                break;
            }

            if (firstKey.Length > 0)
            {
                PendingToolCalls.Remove(firstKey);
            }
        }

        PendingToolCalls[toolCallId] = toolKind;
    }
}

/// <summary>
/// Extracts GitHub pull request and issue references from individual <c>events.jsonl</c>
/// lines while filtering out noisy non-conversation events (such as <c>system.message</c>
/// custom instructions or bulk file-read tool outputs).
/// </summary>
public static partial class SessionEventReferenceExtractor
{
    private const string ToolKindCreate = "create";
    private const string ToolKindView = "view";
    private const int MaxUrlsForViewCompletion = 5;

    private static readonly byte[] UserMessageToken = Encoding.UTF8.GetBytes("\"user.message\"");
    private static readonly byte[] AssistantMessageToken = Encoding.UTF8.GetBytes("\"assistant.message\"");
    private static readonly byte[] ToolStartToken = Encoding.UTF8.GetBytes("\"tool.execution_start\"");
    private static readonly byte[] ToolCompleteToken = Encoding.UTF8.GetBytes("\"tool.execution_complete\"");
    private static readonly byte[] TaskCompleteToken = Encoding.UTF8.GetBytes("\"session.task_complete\"");

    [GeneratedRegex(
        @"https?://github\.com/([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)/(pull|issues)/(\d+)(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex GitHubUrlRegex();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9_./-])([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)#(\d+)(?![0-9])",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex RepoHashRegex();

    [GeneratedRegex(
        @"\b(?:PR|pull\s+request)\s*#?(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PrMentionRegex();

    [GeneratedRegex(
        @"\bissue\s*#?(\d+)\b|\b(?:fixes|closes|resolves|fix|close|resolve)\s+#(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex IssueMentionRegex();

    [GeneratedRegex(
        @"repos/([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)/(pulls|issues)/(\d+)(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex GhApiPathRegex();

    [GeneratedRegex(
        @"\bgh\s+(pr|issue)\s+(view|checkout|checks|comment|edit|merge|ready|reopen|close|diff|review|update-branch|develop|pin|unpin|transfer|delete)\s+(?:(?:-R|--repo)\s+[""']?([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)[""']?\s+)?(?:#?(\d+)\b|https?://github\.com/([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)/(?:pull|issues)/(\d+)(?![0-9]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex GhSubcommandRegex();

    [GeneratedRegex(
        @"(?:-R|--repo)\s+[""']?([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)[""']?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex GhRepoFlagRegex();

    [GeneratedRegex(
        @"\bgh\s+(pr|issue)\s+create\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex GhCreateCommandRegex();

    [GeneratedRegex(
        @"\bgh\s+(?:pr\s+(?:view|status)|issue\s+view)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex GhViewOrStatusCommandRegex();

    [GeneratedRegex(
        @"Created\s+(pull request|issue)\s+#(\d+)\s+in\s+([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex CreatedResultRegex();

    [GeneratedRegex(
        @"<copilot_(pr|issue)_context>(.*?)</copilot_\1_context>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex CopilotContextBlockRegex();

    [GeneratedRegex(
        @"^\s*(repo_full_name|pr_number|issue_number|pr_url|issue_url)\s*:\s*(.+?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ContextFieldRegex();

    /// <summary>
    /// Fast UTF-8 pre-filter so uninteresting event types (<c>hook.start</c>,
    /// <c>session.usage_record</c>, <c>system.message</c>, etc.) are skipped without JSON
    /// parsing or UTF-16 decoding.
    /// </summary>
    public static bool MightBeRelevantEventLine(ReadOnlySpan<byte> utf8Line, bool hasPendingToolCalls)
    {
        if (utf8Line.IsEmpty)
        {
            return false;
        }

        if (utf8Line.IndexOf(UserMessageToken) >= 0
            || utf8Line.IndexOf(AssistantMessageToken) >= 0
            || utf8Line.IndexOf(ToolStartToken) >= 0
            || utf8Line.IndexOf(TaskCompleteToken) >= 0)
        {
            return true;
        }

        // Only inspect tool.execution_complete when a PR/issue tool call is in flight;
        // skipping bulk file-read and search completions prevents both slowness and noise.
        return hasPendingToolCalls && utf8Line.IndexOf(ToolCompleteToken) >= 0;
    }

    /// <summary>
    /// Parses one JSONL event line and records any discovered references in <paramref name="state"/>.
    /// Returns <see langword="false"/> if the line is not complete valid JSON (for example, an
    /// incomplete line still being written by an active Copilot CLI process).
    /// </summary>
    public static bool TryProcessUtf8Line(
        ReadOnlySpan<byte> utf8Line,
        SessionEventScanState state,
        bool validateCompleteJson = false)
    {
        var trimmed = TrimUtf8Whitespace(utf8Line);
        if (trimmed.IsEmpty)
        {
            return true;
        }

        if (!MightBeRelevantEventLine(trimmed, state.PendingToolCalls.Count > 0))
        {
            // For newline-terminated lines we can skip JSON parsing entirely. For an unterminated
            // trailing fragment at EOF, verify complete JSON so a mid-write nested object is not
            // mistakenly committed as a finished event line.
            return !validateCompleteJson || IsCompleteJsonValue(trimmed);
        }

        JsonDocument doc;
        try
        {
            var reader = new Utf8JsonReader(trimmed);
            if (!JsonDocument.TryParseValue(ref reader, out doc!))
            {
                return false;
            }

            if (reader.BytesConsumed != trimmed.Length)
            {
                doc.Dispose();
                return false;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            if (!TryGetString(doc.RootElement, "type", out var eventType)
                || !doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            switch (eventType)
            {
                case "user.message":
                    ProcessUserMessage(data, state);
                    break;
                case "assistant.message":
                    if (TryGetString(data, "content", out var assistantContent))
                    {
                        ExtractFromConversationText(assistantContent, state);
                    }
                    break;
                case "session.task_complete":
                    if (TryGetString(data, "summary", out var summary))
                    {
                        ExtractFromConversationText(summary, state);
                    }
                    break;
                case "tool.execution_start":
                    ProcessToolStart(data, state);
                    break;
                case "tool.execution_complete":
                    ProcessToolComplete(data, state);
                    break;
            }
        }

        return true;
    }

    private static void ProcessUserMessage(JsonElement data, SessionEventScanState state)
    {
        if (TryGetString(data, "content", out var content))
        {
            ExtractFromConversationText(content, state);
        }

        // Only parse explicit <copilot_pr_context> / <copilot_issue_context> blocks from
        // transformedContent rather than the entire string, because transformedContent also
        // embeds workspace boilerplate and custom-instruction examples (such as "PR #1234").
        if (TryGetString(data, "transformedContent", out var transformed)
            && transformed.Contains("<copilot_", StringComparison.OrdinalIgnoreCase))
        {
            ExtractFromCopilotContextBlocks(transformed, state);
        }
    }

    private static void ExtractFromCopilotContextBlocks(string text, SessionEventScanState state)
    {
        foreach (Match block in CopilotContextBlockRegex().Matches(text))
        {
            var blockKind = block.Groups[1].Value.Equals("pr", StringComparison.OrdinalIgnoreCase)
                ? SessionReferenceKind.PullRequest
                : SessionReferenceKind.Issue;
            var body = block.Groups[2].Value;

            string? repo = null;
            int? number = null;

            foreach (Match field in ContextFieldRegex().Matches(body))
            {
                var key = field.Groups[1].Value;
                var value = field.Groups[2].Value.Trim().Trim('"');

                if (key.Equals("repo_full_name", StringComparison.OrdinalIgnoreCase))
                {
                    repo = value;
                }
                else if (key.Equals("pr_number", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("issue_number", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                    {
                        number = parsed;
                    }
                }
                else if (key.Equals("pr_url", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("issue_url", StringComparison.OrdinalIgnoreCase))
                {
                    ExtractGitHubUrls(value, state);
                }
            }

            if (number is > 0)
            {
                state.AddReference(blockKind, number.Value, repo);
            }
        }
    }

    private static void ProcessToolStart(JsonElement data, SessionEventScanState state)
    {
        TryGetString(data, "toolName", out var toolName);
        TryGetString(data, "toolCallId", out var toolCallId);

        if (!data.TryGetProperty("arguments", out var args) || args.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        toolName ??= string.Empty;

        if (IsNativePrOrIssueTool(toolName))
        {
            // Native creation tools return the new PR/issue URL only in tool.execution_complete
            // and instruct the model not to repeat it in assistant.message.
            if (!string.IsNullOrEmpty(toolCallId))
            {
                state.TrackPendingToolCall(toolCallId, ToolKindCreate);
            }

            var repo = ExtractRepoFromArguments(args);
            if (TryGetPositiveInt(args, "pr_number", out var prNum)
                || TryGetPositiveInt(args, "pull_number", out prNum)
                || TryGetPositiveInt(args, "pullNumber", out prNum))
            {
                state.AddReference(SessionReferenceKind.PullRequest, prNum, repo);
            }

            if (TryGetPositiveInt(args, "issue_number", out var issueNum)
                || TryGetPositiveInt(args, "issueNumber", out issueNum))
            {
                state.AddReference(SessionReferenceKind.Issue, issueNum, repo);
            }

            if (TryGetString(args, "body", out var body))
            {
                ExtractGitHubUrls(body, state);
            }

            if (TryGetString(args, "title", out var title))
            {
                ExtractGitHubUrls(title, state);
            }

            return;
        }

        if (TryGetString(args, "command", out var command))
        {
            ExtractFromShellCommand(command, toolCallId, state);
            return;
        }

        if (toolName.Equals("web_fetch", StringComparison.OrdinalIgnoreCase)
            || toolName.Equals("send_session_message", StringComparison.OrdinalIgnoreCase)
            || toolName.Equals("create_session", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var propName in new[] { "url", "prompt", "message" })
            {
                if (TryGetString(args, propName, out var val))
                {
                    ExtractGitHubUrls(val, state);
                }
            }
        }
    }

    private static void ExtractFromShellCommand(string command, string? toolCallId, SessionEventScanState state)
    {
        if (!string.IsNullOrEmpty(toolCallId) && !command.Contains("--help", StringComparison.OrdinalIgnoreCase))
        {
            if (GhCreateCommandRegex().IsMatch(command))
            {
                state.TrackPendingToolCall(toolCallId, ToolKindCreate);
            }
            else if (GhViewOrStatusCommandRegex().IsMatch(command))
            {
                // Branch-implicit `gh pr view` / `gh pr status` has no number in the command;
                // its completion output supplies the PR URL for the current branch.
                state.TrackPendingToolCall(toolCallId, ToolKindView);
            }
        }

        ExtractGitHubUrls(command, state);

        foreach (Match m in GhApiPathRegex().Matches(command))
        {
            if (!int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                continue;
            }

            // GitHub REST API uses /issues/{n}/comments and /issues/{n}/labels for PRs too,
            // so treat /issues/{n} API calls as untyped Reference rather than forcing Issue.
            var kind = m.Groups[2].Value.Equals("pulls", StringComparison.OrdinalIgnoreCase)
                ? SessionReferenceKind.PullRequest
                : SessionReferenceKind.Reference;
            state.AddReference(kind, num, m.Groups[1].Value);
        }

        foreach (Match m in GhSubcommandRegex().Matches(command))
        {
            var kind = m.Groups[1].Value.Equals("pr", StringComparison.OrdinalIgnoreCase)
                ? SessionReferenceKind.PullRequest
                : SessionReferenceKind.Issue;

            var repo = m.Groups[3].Success ? m.Groups[3].Value
                : m.Groups[5].Success ? m.Groups[5].Value
                : null;
            var numText = m.Groups[4].Success ? m.Groups[4].Value : m.Groups[6].Value;

            if (!int.TryParse(numText, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                continue;
            }

            if (repo is null)
            {
                repo = TryFindRepoFlagOnSameLine(command, m.Index + m.Length);
            }

            state.AddReference(kind, num, repo);
        }
    }

    private static void ProcessToolComplete(JsonElement data, SessionEventScanState state)
    {
        if (!TryGetString(data, "toolCallId", out var toolCallId)
            || !state.PendingToolCalls.Remove(toolCallId, out var toolKind))
        {
            return;
        }

        var content = ExtractToolResultText(data);
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        foreach (Match m in CreatedResultRegex().Matches(content))
        {
            if (int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                var kind = m.Groups[1].Value.Equals("pull request", StringComparison.OrdinalIgnoreCase)
                    ? SessionReferenceKind.PullRequest
                    : SessionReferenceKind.Issue;
                state.AddReference(kind, num, m.Groups[3].Value);
            }
        }

        var foundUrls = new HashSet<SessionReference>();
        foreach (Match m in GitHubUrlRegex().Matches(content))
        {
            if (int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                var kind = m.Groups[2].Value.Equals("pull", StringComparison.OrdinalIgnoreCase)
                    ? SessionReferenceKind.PullRequest
                    : SessionReferenceKind.Issue;
                foundUrls.Add(new SessionReference(kind, num, SessionReference.NormalizeRepository(m.Groups[1].Value)));
            }
        }

        // For view/status outputs, ignore overly broad dumps (e.g. PR bodies linking dozens of issues)
        // while always accepting creation outputs.
        if (toolKind == ToolKindCreate || foundUrls.Count <= MaxUrlsForViewCompletion)
        {
            foreach (var r in foundUrls)
            {
                state.References.Add(r);
            }
        }
    }

    private static void ExtractFromConversationText(string text, SessionEventScanState state)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        ExtractGitHubUrls(text, state);

        foreach (Match m in RepoHashRegex().Matches(text))
        {
            if (int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                state.AddReference(SessionReferenceKind.Reference, num, m.Groups[1].Value);
            }
        }

        foreach (Match m in PrMentionRegex().Matches(text))
        {
            if (int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                state.AddReference(SessionReferenceKind.PullRequest, num);
            }
        }

        foreach (Match m in IssueMentionRegex().Matches(text))
        {
            var numText = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if (int.TryParse(numText, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                state.AddReference(SessionReferenceKind.Issue, num);
            }
        }
    }

    private static void ExtractGitHubUrls(string text, SessionEventScanState state)
    {
        if (!text.Contains("github.com/", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        foreach (Match m in GitHubUrlRegex().Matches(text))
        {
            if (int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num))
            {
                var kind = m.Groups[2].Value.Equals("pull", StringComparison.OrdinalIgnoreCase)
                    ? SessionReferenceKind.PullRequest
                    : SessionReferenceKind.Issue;
                state.AddReference(kind, num, m.Groups[1].Value);
            }
        }
    }

    private static string? TryFindRepoFlagOnSameLine(string command, int startIndex)
    {
        if (startIndex >= command.Length)
        {
            return null;
        }

        var lineEnd = command.IndexOf('\n', startIndex);
        var sliceEnd = lineEnd >= 0 ? Math.Min(lineEnd, startIndex + 160) : Math.Min(command.Length, startIndex + 160);
        var slice = command[startIndex..sliceEnd];

        var match = GhRepoFlagRegex().Match(slice);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static bool IsNativePrOrIssueTool(string toolName) =>
        toolName.Equals("create_pull_request", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("update_pull_request", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("get_pull_request", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("create_issue", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("update_issue", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("get_issue", StringComparison.OrdinalIgnoreCase)
        || toolName.EndsWith("_pull_request", StringComparison.OrdinalIgnoreCase)
        || toolName.EndsWith("_issue", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractRepoFromArguments(JsonElement args)
    {
        if (TryGetString(args, "repo_full_name", out var fullName))
        {
            return fullName;
        }

        if (TryGetString(args, "owner", out var owner) && TryGetString(args, "repo", out var repo))
        {
            return $"{owner}/{repo}";
        }

        return null;
    }

    private static string? ExtractToolResultText(JsonElement data)
    {
        if (!data.TryGetProperty("result", out var result))
        {
            return null;
        }

        if (result.ValueKind == JsonValueKind.String)
        {
            return result.GetString();
        }

        if (result.ValueKind == JsonValueKind.Object && TryGetString(result, "content", out var content))
        {
            return content;
        }

        return null;
    }

    private static bool TryGetString(JsonElement obj, string propertyName, out string value)
    {
        if (obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString();
            if (!string.IsNullOrEmpty(s))
            {
                value = s;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetPositiveInt(JsonElement obj, string propertyName, out int value)
    {
        if (obj.TryGetProperty(propertyName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var n) && n > 0)
            {
                value = n;
                return true;
            }

            if (prop.ValueKind == JsonValueKind.String
                && int.TryParse(prop.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                && parsed > 0)
            {
                value = parsed;
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static ReadOnlySpan<byte> TrimUtf8Whitespace(ReadOnlySpan<byte> span)
    {
        var start = 0;
        var end = span.Length;

        while (start < end && IsAsciiWhitespace(span[start]))
        {
            start++;
        }

        while (end > start && IsAsciiWhitespace(span[end - 1]))
        {
            end--;
        }

        return span[start..end];
    }

    private static bool IsCompleteJsonValue(ReadOnlySpan<byte> trimmed)
    {
        try
        {
            var reader = new Utf8JsonReader(trimmed);
            if (!JsonDocument.TryParseValue(ref reader, out var doc))
            {
                return false;
            }

            using (doc)
            {
                return reader.BytesConsumed == trimmed.Length;
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsAsciiWhitespace(byte b) =>
        b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n';
}
