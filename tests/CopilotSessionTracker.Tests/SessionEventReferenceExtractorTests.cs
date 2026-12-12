using System.Text;
using CopilotSessionTracker.Core;

namespace CopilotSessionTracker.Tests;

public sealed class SessionEventReferenceExtractorTests
{
    private static void Feed(SessionEventScanState state, params string[] jsonLines)
    {
        foreach (var line in jsonLines)
        {
            var ok = SessionEventReferenceExtractor.TryProcessUtf8Line(Encoding.UTF8.GetBytes(line), state);
            Assert.True(ok);
        }
    }

    [Fact]
    public void ConversationMessages_ExtractsUrlsMentionsAndIgnoresPlainCounts()
    {
        var state = new SessionEventScanState();
        Feed(
            state,
            """{"type":"user.message","data":{"content":"Please check https://github.com/microsoft/agent-framework/pull/10721 and issue #10717"}}""",
            """{"type":"assistant.message","data":{"content":"This fixes 3 tests, fixes #10666, and aligns with dotnet/sdk#56656 and PR 10722."}}""");

        var refs = SessionReference.Normalize(state.References);

        Assert.Contains(new SessionReference(SessionReferenceKind.PullRequest, 10721, "microsoft/agent-framework"), refs);
        Assert.Contains(new SessionReference(SessionReferenceKind.PullRequest, 10722, null), refs);
        Assert.Contains(new SessionReference(SessionReferenceKind.Issue, 10717, null), refs);
        Assert.Contains(new SessionReference(SessionReferenceKind.Issue, 10666, null), refs);
        Assert.Contains(new SessionReference(SessionReferenceKind.Reference, 56656, "dotnet/sdk"), refs);
        Assert.DoesNotContain(refs, r => r.Number == 3);
    }

    [Fact]
    public void SystemMessageAndCustomInstructionBoilerplate_AreIgnored()
    {
        var state = new SessionEventScanState();
        Feed(
            state,
            """{"type":"system.message","data":{"content":"Use a name such as PR #1234 (agent-framework) Feature description."}}""",
            """{"type":"user.message","data":{"content":"Hello","transformedContent":"Use PR #1234 as example.\n<copilot_pr_context>\nrepo_full_name: microsoft/agent-framework\npr_number: 9600\npr_url: https://github.com/microsoft/agent-framework/pull/9600\n</copilot_pr_context>"}}""");

        var refs = SessionReference.Normalize(state.References);

        var single = Assert.Single(refs);
        Assert.Equal(new SessionReference(SessionReferenceKind.PullRequest, 9600, "microsoft/agent-framework"), single);
    }

    [Fact]
    public void NativeCreateTools_CaptureCreatedPrAndIssueFromToolCompletion()
    {
        var state = new SessionEventScanState();
        Feed(
            state,
            """{"type":"tool.execution_start","data":{"toolCallId":"call_1","toolName":"create_pull_request","arguments":{"base_branch":"main","title":"Upgrade SDK"}}}""",
            """{"type":"tool.execution_complete","data":{"toolCallId":"call_1","success":true,"result":{"content":"Created pull request #15040 in microsoft/semantic-kernel (https://github.com/microsoft/semantic-kernel/pull/15040). Do NOT repeat the PR number."}}}""",
            """{"type":"tool.execution_start","data":{"toolCallId":"call_2","toolName":"create_issue","arguments":{"title":"Stabilize tests"}}}""",
            """{"type":"tool.execution_complete","data":{"toolCallId":"call_2","success":true,"result":{"content":"Created issue #9587 in microsoft/agent-framework (https://github.com/microsoft/agent-framework/issues/9587)."}}}""");

        var refs = SessionReference.Normalize(state.References);

        Assert.Equal(2, refs.Count);
        Assert.Contains(new SessionReference(SessionReferenceKind.PullRequest, 15040, "microsoft/semantic-kernel"), refs);
        Assert.Contains(new SessionReference(SessionReferenceKind.Issue, 9587, "microsoft/agent-framework"), refs);
        Assert.Empty(state.PendingToolCalls);
    }

    [Fact]
    public void ShellCommands_ExtractGhSubcommandsApiAndIgnoreNumericFlagsOrFileReads()
    {
        var state = new SessionEventScanState();
        Feed(
            state,
            """{"type":"tool.execution_start","data":{"toolCallId":"sh_1","toolName":"powershell","arguments":{"command":"gh pr checks 10646 --repo microsoft/agent-framework --watch --interval 45"}}}""",
            """{"type":"tool.execution_start","data":{"toolCallId":"sh_2","toolName":"powershell","arguments":{"command":"gh api repos/microsoft/agent-framework/issues/10646/comments"}}}""",
            """{"type":"tool.execution_start","data":{"toolCallId":"sh_3","toolName":"powershell","arguments":{"command":"gh pr create --repo microsoft/agent-framework --title \".NET 11 sample\""}}}""",
            """{"type":"tool.execution_complete","data":{"toolCallId":"sh_3","success":true,"result":{"content":"https://github.com/microsoft/agent-framework/pull/10647\n"}}}""",
            """{"type":"tool.execution_start","data":{"toolCallId":"view_1","toolName":"view","arguments":{"path":"README.md"}}}""",
            """{"type":"tool.execution_complete","data":{"toolCallId":"view_1","success":true,"result":{"content":"See unrelated https://github.com/other/lib/issues/999"}}}""");

        var refs = SessionReference.Normalize(state.References);

        Assert.Equal(2, refs.Count);
        Assert.Contains(new SessionReference(SessionReferenceKind.PullRequest, 10646, "microsoft/agent-framework"), refs);
        Assert.Contains(new SessionReference(SessionReferenceKind.PullRequest, 10647, "microsoft/agent-framework"), refs);
        Assert.DoesNotContain(refs, r => r.Number is 45 or 11 or 999);
    }

    [Fact]
    public void BranchImplicitGhPrView_CapturesUrlFromTrackedCompletion()
    {
        var state = new SessionEventScanState();
        Feed(
            state,
            """{"type":"tool.execution_start","data":{"toolCallId":"sh_view","toolName":"powershell","arguments":{"command":"gh pr view --json number,url,state"}}}""",
            """{"type":"tool.execution_complete","data":{"toolCallId":"sh_view","success":true,"result":{"content":"{\"number\":10735,\"url\":\"https://github.com/microsoft/agent-framework/pull/10735\"}"}}}""");

        var refs = SessionReference.Normalize(state.References);

        var single = Assert.Single(refs);
        Assert.Equal(new SessionReference(SessionReferenceKind.PullRequest, 10735, "microsoft/agent-framework"), single);
    }

    [Fact]
    public void Normalize_UpgradesRepoLessPullRequestUsingUnambiguousRepoReference()
    {
        var normalized = SessionReference.Normalize(new[]
        {
            new SessionReference(SessionReferenceKind.PullRequest, 10721, null),
            new SessionReference(SessionReferenceKind.Reference, 10721, "Microsoft/Agent-Framework"),
        });

        var single = Assert.Single(normalized);
        Assert.Equal(new SessionReference(SessionReferenceKind.PullRequest, 10721, "microsoft/agent-framework"), single);
    }

    [Fact]
    public void Normalize_SameRepoPullRequestSupersedesIssueAndRepoLessDuplicates()
    {
        var normalized = SessionReference.Normalize(new[]
        {
            new SessionReference(SessionReferenceKind.PullRequest, 10721, "Microsoft/Agent-Framework"),
            new SessionReference(SessionReferenceKind.PullRequest, 10721, null),
            new SessionReference(SessionReferenceKind.Reference, 10721, "microsoft/agent-framework"),
            new SessionReference(SessionReferenceKind.Issue, 10721, "microsoft/agent-framework"),
        });

        var single = Assert.Single(normalized);
        Assert.Equal(new SessionReference(SessionReferenceKind.PullRequest, 10721, "microsoft/agent-framework"), single);
    }
}
