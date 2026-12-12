using CopilotSessionTracker.Core;

namespace CopilotSessionTracker.Tests;

public sealed class SessionSearchMatcherTests
{
    private static readonly SessionSearchTarget PrSession = new(
        Id: "eec125ce-ea63-41b0-943f-74e746456f60",
        Name: "Refactor Codeowners Configuration",
        WorkingDirectory: @"D:\repo\work\agent-framework.worktrees\owner-refactor",
        Repository: "microsoft/agent-framework",
        Branch: "rogerbarreto/owner-refactor",
        References: new[]
        {
            new SessionReference(SessionReferenceKind.PullRequest, 10721, "microsoft/agent-framework"),
            new SessionReference(SessionReferenceKind.Issue, 10717, "microsoft/agent-framework"),
        });

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Codeowners")]
    [InlineData("eec125ce")]
    [InlineData("owner-refactor")]
    [InlineData("rogerbarreto/owner-refactor")]
    [InlineData("10721")]
    [InlineData("#10721")]
    [InlineData("pr:10721")]
    [InlineData("pr:#10721")]
    [InlineData("pr 10721")]
    [InlineData("PR #10721")]
    [InlineData("pull request 10721")]
    [InlineData("issue:10717")]
    [InlineData("issue #10717")]
    [InlineData("microsoft/agent-framework#10721")]
    [InlineData("agent-framework#10721")]
    [InlineData("https://github.com/microsoft/agent-framework/pull/10721")]
    [InlineData("https://github.com/microsoft/agent-framework/pull/10721/files")]
    [InlineData("github.com/microsoft/agent-framework/issues/10717")]
    [InlineData("has:pr")]
    [InlineData("has:issue")]
    [InlineData("pr:")]
    [InlineData("issue:")]
    [InlineData("agent-framework 10721")]
    [InlineData("codeowners pr:10721")]
    public void Matches_SupportedQueries_ReturnsTrue(string query)
    {
        Assert.True(SessionSearchMatcher.Matches(PrSession, query));
    }

    [Theory]
    [InlineData("pr:10717")] // 10717 is an issue, not a PR
    [InlineData("issue:10721")] // 10721 is a PR, not an issue
    [InlineData("https://github.com/microsoft/semantic-kernel/pull/10721")] // wrong repo
    [InlineData("https://github.com/microsoft/agent-framework/issues/10721")] // wrong kind
    [InlineData("semantic-kernel#10721")] // wrong repo
    [InlineData("99999")]
    [InlineData("codeowners 99999")]
    public void Matches_NonMatchingQueries_ReturnsFalse(string query)
    {
        Assert.False(SessionSearchMatcher.Matches(PrSession, query));
    }

    [Fact]
    public void Matches_WorkingDirectoryWithSpaces_PreservesSubstringMatching()
    {
        var session = new SessionSearchTarget(
            Id: "abc",
            Name: "Notes",
            WorkingDirectory: @"C:\Users\alice\OneDrive - Example\Projects",
            Repository: null,
            Branch: null,
            References: null);

        Assert.True(SessionSearchMatcher.Matches(session, "OneDrive - Example"));
        Assert.False(SessionSearchMatcher.Matches(session, "has:pr"));
    }
}
