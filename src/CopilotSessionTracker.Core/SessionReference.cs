using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace CopilotSessionTracker.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SessionReferenceKind
{
    PullRequest,
    Issue,
    Reference,
}

/// <summary>
/// A GitHub pull request or issue reference associated with a Copilot CLI session.
/// </summary>
public sealed record SessionReference(
    SessionReferenceKind Kind,
    int Number,
    string? Repository = null)
{
    /// <summary>Compact badge text such as <c>PR #10721</c>, <c>Issue #10717</c>, or <c>#10721</c>.</summary>
    [JsonIgnore]
    public string ShortDisplay => Kind switch
    {
        SessionReferenceKind.PullRequest => $"PR #{Number}",
        SessionReferenceKind.Issue => $"Issue #{Number}",
        _ => $"#{Number}",
    };

    /// <summary>Full label including repository when known (e.g. <c>PR microsoft/agent-framework#10721</c>).</summary>
    [JsonIgnore]
    public string FullDisplay
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Repository))
            {
                return ShortDisplay;
            }

            return Kind switch
            {
                SessionReferenceKind.PullRequest => $"PR {Repository}#{Number}",
                SessionReferenceKind.Issue => $"Issue {Repository}#{Number}",
                _ => $"{Repository}#{Number}",
            };
        }
    }

    /// <summary>GitHub web URL when both repository and kind (PR or Issue) are known.</summary>
    [JsonIgnore]
    public string? Url
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Repository))
            {
                return null;
            }

            return Kind switch
            {
                SessionReferenceKind.PullRequest => $"https://github.com/{Repository}/pull/{Number}",
                SessionReferenceKind.Issue => $"https://github.com/{Repository}/issues/{Number}",
                _ => null,
            };
        }
    }

    /// <summary>
    /// Canonicalizes, deduplicates, and merges raw extracted references for a single session.
    /// </summary>
    public static IReadOnlyList<SessionReference> Normalize(IEnumerable<SessionReference> rawReferences)
    {
        if (rawReferences is null)
        {
            return Array.Empty<SessionReference>();
        }

        // Canonicalize repository casing and drop invalid numbers.
        var cleaned = new HashSet<SessionReference>();
        foreach (var item in rawReferences)
        {
            if (item.Number <= 0)
            {
                continue;
            }

            var repo = NormalizeRepository(item.Repository);
            cleaned.Add(new SessionReference(item.Kind, item.Number, repo));
        }

        if (cleaned.Count == 0)
        {
            return Array.Empty<SessionReference>();
        }

        // Upgrade repo-less PullRequest/Issue mentions when there is a single unambiguous
        // untyped Reference (e.g. "owner/repo#123") with the same number in the session.
        var upgraded = new HashSet<SessionReference>(cleaned);
        foreach (var item in cleaned)
        {
            if (item.Repository is not null || item.Kind == SessionReferenceKind.Reference)
            {
                continue;
            }

            var matchingRefRepos = cleaned
                .Where(other => other.Kind == SessionReferenceKind.Reference
                    && other.Number == item.Number
                    && other.Repository is not null)
                .Select(other => other.Repository!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (matchingRefRepos.Count == 1)
            {
                var repo = matchingRefRepos[0];
                var oppositeKind = item.Kind == SessionReferenceKind.PullRequest
                    ? SessionReferenceKind.Issue
                    : SessionReferenceKind.PullRequest;

                if (!cleaned.Contains(new SessionReference(oppositeKind, item.Number, repo)))
                {
                    upgraded.Remove(item);
                    upgraded.Add(new SessionReference(item.Kind, item.Number, repo));
                }
            }
        }

        // On GitHub, pull requests and issues share one numbering sequence per repository,
        // and REST endpoints like /issues/{n}/comments are also used for PRs. Collapse
        // lower-specificity entries (repo-less, untyped Reference, or same-repo Issue when
        // the same repo+number is confirmed as a PullRequest).
        var typedWithRepo = upgraded
            .Where(r => r.Repository is not null && r.Kind != SessionReferenceKind.Reference)
            .ToList();

        var prRepoKeys = new HashSet<(string Repo, int Number)>(
            typedWithRepo
                .Where(r => r.Kind == SessionReferenceKind.PullRequest)
                .Select(r => (r.Repository!, r.Number)));

        var typedRepoKeys = new HashSet<(string Repo, int Number)>(
            typedWithRepo.Select(r => (r.Repository!, r.Number)));

        var typedKindNumbers = new HashSet<(SessionReferenceKind Kind, int Number)>(
            typedWithRepo.Select(r => (r.Kind, r.Number)));

        var anyTypedNumbers = new HashSet<int>(
            upgraded.Where(r => r.Kind != SessionReferenceKind.Reference).Select(r => r.Number));

        var result = new List<SessionReference>(upgraded.Count);
        foreach (var item in upgraded)
        {
            if (item.Kind == SessionReferenceKind.Issue
                && item.Repository is not null
                && prRepoKeys.Contains((item.Repository, item.Number)))
            {
                continue;
            }

            if (item.Repository is null
                && item.Kind != SessionReferenceKind.Reference
                && typedKindNumbers.Contains((item.Kind, item.Number)))
            {
                continue;
            }

            if (item.Kind == SessionReferenceKind.Reference)
            {
                if (item.Repository is not null && typedRepoKeys.Contains((item.Repository, item.Number)))
                {
                    continue;
                }

                if (item.Repository is null && anyTypedNumbers.Contains(item.Number))
                {
                    continue;
                }
            }

            result.Add(item);
        }

        result.Sort(static (a, b) =>
        {
            var kindCmp = a.Kind.CompareTo(b.Kind);
            if (kindCmp != 0)
            {
                return kindCmp;
            }

            // Place repo-qualified entries before repo-less ones for readability.
            if (a.Repository is null != b.Repository is null)
            {
                return a.Repository is null ? 1 : -1;
            }

            var repoCmp = StringComparer.OrdinalIgnoreCase.Compare(a.Repository, b.Repository);
            if (repoCmp != 0)
            {
                return repoCmp;
            }

            return a.Number.CompareTo(b.Number);
        });

        return result;
    }

    public static string? NormalizeRepository(string? repository)
    {
        if (string.IsNullOrWhiteSpace(repository))
        {
            return null;
        }

        var trimmed = repository.Trim().Trim('/');
        return trimmed.Length == 0 ? null : trimmed.ToLowerInvariant();
    }
}
