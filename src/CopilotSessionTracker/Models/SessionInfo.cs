using System;
using System.Collections.Generic;
using System.Linq;
using CopilotSessionTracker.Core;
using Microsoft.UI.Xaml;

namespace CopilotSessionTracker.Models;

/// <summary>
/// A local Copilot CLI session, sourced from a folder under ~/.copilot/session-state
/// and enriched with metadata from ~/.copilot/session-store.db.
/// </summary>
public sealed class SessionInfo
{
    public required string Id { get; init; }

    /// <summary>
    /// Human-friendly session name from <c>workspace.yaml</c> (what Copilot CLI shows), with
    /// <c>session-store.db</c> "summary" as a fallback for auto-titled sessions.
    /// </summary>
    public string Name { get; init; } = "(unnamed session)";

    public string WorkingDirectory { get; init; } = string.Empty;

    public string? Repository { get; init; }

    public string? Branch { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>
    /// Timestamp of the most recent recorded conversation turn (the last time the user
    /// actually interacted with this session). Null when the session has no turns.
    /// </summary>
    public DateTimeOffset? LastInteractionAt { get; init; }

    /// <summary>
    /// Best available "last worked on" time: the last conversation turn if present,
    /// otherwise the session's updated/created timestamp.
    /// </summary>
    public DateTimeOffset? LastActivityAt => LastInteractionAt ?? UpdatedAt ?? CreatedAt;

    /// <summary>Number of user/assistant round trips recorded for this session.</summary>
    public int TurnCount { get; init; }

    /// <summary>
    /// GitHub pull request and issue references discovered from this session's
    /// <c>events.jsonl</c> (served from the incremental local cache).
    /// </summary>
    public IReadOnlyList<SessionReference> References { get; init; } = Array.Empty<SessionReference>();

    public bool HasReferences => References.Count > 0;

    public Visibility ReferencesVisibility => References.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Compact single-line summary of linked PRs and issues shown in the session row.</summary>
    public string ReferencesDisplay
    {
        get
        {
            if (References.Count == 0)
            {
                return string.Empty;
            }

            const int maxShown = 5;
            var text = string.Join(" · ", References.Take(maxShown).Select(r => r.ShortDisplay));
            if (References.Count > maxShown)
            {
                text += $" (+{References.Count - maxShown} more)";
            }

            return text;
        }
    }

    /// <summary>Full repository-qualified PR/issue summary for tooltips and the Peek dialog.</summary>
    public string ReferencesFullDisplay =>
        References.Count == 0
            ? string.Empty
            : string.Join(", ", References.Select(r => r.FullDisplay));

    public string ShortId => Id.Length >= 8 ? Id[..8] : Id;

    public string CreatedDisplay => FormatLocal(CreatedAt);

    public string UpdatedDisplay => FormatLocal(UpdatedAt);

    public string LastActivityDisplay => FormatLocal(LastActivityAt);

    public string WorkingDirectoryDisplay =>
        string.IsNullOrWhiteSpace(WorkingDirectory) ? "(no working directory)" : WorkingDirectory;

    public string RepositoryDisplay => string.IsNullOrWhiteSpace(Repository) ? "—" : Repository!;

    /// <summary>Tooltip for the session cell, combining repository, branch, directory, and PR/issue links.</summary>
    public string LocationTooltip
    {
        get
        {
            var lines = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(Repository))
            {
                lines.Add($"Repository: {Repository}");
            }

            if (!string.IsNullOrWhiteSpace(Branch))
            {
                lines.Add($"Branch: {Branch}");
            }

            lines.Add($"Directory: {WorkingDirectoryDisplay}");

            if (References.Count > 0)
            {
                lines.Add($"PRs / Issues: {ReferencesFullDisplay}");
            }

            return string.Join('\n', lines);
        }
    }

    private static string FormatLocal(DateTimeOffset? value) =>
        value is null ? "—" : value.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}
