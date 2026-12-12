using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CopilotSessionTracker.Core;

public readonly record struct SessionSearchTarget(
    string Id,
    string? Name,
    string? WorkingDirectory,
    string? Repository,
    string? Branch,
    IReadOnlyList<SessionReference>? References);

/// <summary>
/// Evaluates search queries against a session's metadata (name, id, working directory,
/// repository, branch) and cached PR/issue references. Supports plain keywords, multi-word
/// AND queries, <c>#123</c>, <c>owner/repo#123</c>, <c>pr:123</c> / <c>pr 123</c>,
/// <c>issue:123</c> / <c>issue 123</c>, <c>has:pr</c> / <c>has:issue</c>, and pasted
/// GitHub PR/issue URLs.
/// </summary>
public static partial class SessionSearchMatcher
{
    [GeneratedRegex(
        @"(?:https?://)?github\.com/([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)/(pull|issues)/(\d+)(?:[^\s]*)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex QueryGitHubUrlRegex();

    [GeneratedRegex(
        @"\b(pr|pull\s+request|issue)\s+#?(\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex TypedPhraseRegex();

    [GeneratedRegex(
        @"^(pr|issue):(?:#?(\d+))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex TypedPrefixTokenRegex();

    [GeneratedRegex(
        @"^([A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)?)#(\d+)$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex RepoHashTokenRegex();

    [GeneratedRegex(
        @"^#(\d+)$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex HashNumberTokenRegex();

    public static bool Matches(SessionSearchTarget session, string? rawQuery)
    {
        var query = rawQuery?.Trim();
        if (string.IsNullOrEmpty(query))
        {
            return true;
        }

        // Preserve exact substring matches for literal phrases such as paths containing spaces.
        if (MatchesPlainMetadata(session, query))
        {
            return true;
        }

        var remaining = query;

        // 1. Pasted GitHub PR or issue URLs (e.g. https://github.com/owner/repo/pull/10721/files).
        foreach (Match urlMatch in QueryGitHubUrlRegex().Matches(query))
        {
            var expectedRepo = SessionReference.NormalizeRepository(urlMatch.Groups[1].Value);
            var expectedKind = urlMatch.Groups[2].Value.Equals("pull", StringComparison.OrdinalIgnoreCase)
                ? SessionReferenceKind.PullRequest
                : SessionReferenceKind.Issue;

            if (!int.TryParse(urlMatch.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var expectedNumber)
                || !MatchesUrlReference(session, expectedKind, expectedRepo, expectedNumber))
            {
                return false;
            }
        }

        remaining = QueryGitHubUrlRegex().Replace(remaining, " ");

        // 2. Two-word typed phrases like "pr 10721", "pr #10721", "issue #10717".
        foreach (Match phraseMatch in TypedPhraseRegex().Matches(remaining))
        {
            var expectedKind = phraseMatch.Groups[1].Value.StartsWith("issue", StringComparison.OrdinalIgnoreCase)
                ? SessionReferenceKind.Issue
                : SessionReferenceKind.PullRequest;
            var numberPrefix = phraseMatch.Groups[2].Value;

            if (!MatchesTypedNumber(session, expectedKind, numberPrefix)
                && !MatchesPlainMetadata(session, phraseMatch.Value))
            {
                return false;
            }
        }

        remaining = TypedPhraseRegex().Replace(remaining, " ");

        // 3. Remaining whitespace-separated tokens use AND semantics across all fields.
        var tokens = remaining.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            if (!MatchesToken(session, token))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesToken(SessionSearchTarget session, string token)
    {
        if (token.Equals("has:pr", StringComparison.OrdinalIgnoreCase))
        {
            return HasKind(session.References, SessionReferenceKind.PullRequest);
        }

        if (token.Equals("has:issue", StringComparison.OrdinalIgnoreCase))
        {
            return HasKind(session.References, SessionReferenceKind.Issue);
        }

        var typedPrefix = TypedPrefixTokenRegex().Match(token);
        if (typedPrefix.Success)
        {
            var kind = typedPrefix.Groups[1].Value.Equals("issue", StringComparison.OrdinalIgnoreCase)
                ? SessionReferenceKind.Issue
                : SessionReferenceKind.PullRequest;

            if (!typedPrefix.Groups[2].Success || typedPrefix.Groups[2].Length == 0)
            {
                // Bare "pr:" or "issue:" acts as a filter for sessions with that kind of ref.
                return HasKind(session.References, kind);
            }

            return MatchesTypedNumber(session, kind, typedPrefix.Groups[2].Value)
                || MatchesPlainMetadata(session, token);
        }

        var repoHash = RepoHashTokenRegex().Match(token);
        if (repoHash.Success)
        {
            var repoFragment = repoHash.Groups[1].Value;
            var numberPrefix = repoHash.Groups[2].Value;
            return MatchesRepoHash(session, repoFragment, numberPrefix)
                || MatchesPlainMetadata(session, token);
        }

        var hashNumber = HashNumberTokenRegex().Match(token);
        if (hashNumber.Success)
        {
            var numberPrefix = hashNumber.Groups[1].Value;
            return MatchesAnyRefNumberPrefix(session.References, numberPrefix)
                || MatchesPlainMetadata(session, token);
        }

        return MatchesPlainMetadata(session, token)
            || MatchesReferenceText(session.References, token);
    }

    private static bool MatchesUrlReference(
        SessionSearchTarget session,
        SessionReferenceKind expectedKind,
        string? expectedRepo,
        int expectedNumber)
    {
        if (session.References is null || session.References.Count == 0)
        {
            return false;
        }

        var sessionRepo = SessionReference.NormalizeRepository(session.Repository);
        foreach (var r in session.References)
        {
            if (r.Number != expectedNumber)
            {
                continue;
            }

            if (r.Kind != expectedKind && r.Kind != SessionReferenceKind.Reference)
            {
                continue;
            }

            if (expectedRepo is not null)
            {
                if (r.Repository is not null)
                {
                    if (!string.Equals(r.Repository, expectedRepo, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                else if (sessionRepo is not null
                    && !string.Equals(sessionRepo, expectedRepo, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            return true;
        }

        return false;
    }

    private static bool MatchesTypedNumber(
        SessionSearchTarget session,
        SessionReferenceKind expectedKind,
        string numberPrefix)
    {
        if (session.References is null || session.References.Count == 0)
        {
            return false;
        }

        foreach (var r in session.References)
        {
            if (r.Kind != expectedKind && r.Kind != SessionReferenceKind.Reference)
            {
                continue;
            }

            if (r.Number.ToString(CultureInfo.InvariantCulture).StartsWith(numberPrefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesRepoHash(
        SessionSearchTarget session,
        string repoFragment,
        string numberPrefix)
    {
        if (session.References is null || session.References.Count == 0)
        {
            return false;
        }

        foreach (var r in session.References)
        {
            if (!r.Number.ToString(CultureInfo.InvariantCulture).StartsWith(numberPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var effectiveRepo = r.Repository ?? session.Repository;
            if (Contains(effectiveRepo, repoFragment))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesAnyRefNumberPrefix(
        IReadOnlyList<SessionReference>? references,
        string numberPrefix)
    {
        if (references is null || references.Count == 0)
        {
            return false;
        }

        foreach (var r in references)
        {
            if (r.Number.ToString(CultureInfo.InvariantCulture).StartsWith(numberPrefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasKind(IReadOnlyList<SessionReference>? references, SessionReferenceKind kind)
    {
        if (references is null || references.Count == 0)
        {
            return false;
        }

        foreach (var r in references)
        {
            if (r.Kind == kind)
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesReferenceText(IReadOnlyList<SessionReference>? references, string token)
    {
        if (references is null || references.Count == 0)
        {
            return false;
        }

        foreach (var r in references)
        {
            if (Contains(r.Number.ToString(CultureInfo.InvariantCulture), token)
                || Contains(r.Repository, token)
                || Contains(r.ShortDisplay, token)
                || Contains(r.FullDisplay, token)
                || Contains(r.Url, token))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesPlainMetadata(SessionSearchTarget session, string term) =>
        Contains(session.Name, term)
        || Contains(session.Id, term)
        || Contains(session.WorkingDirectory, term)
        || Contains(session.Repository, term)
        || Contains(session.Branch, term);

    private static bool Contains(string? source, string term) =>
        source is not null && source.Contains(term, StringComparison.OrdinalIgnoreCase);
}
