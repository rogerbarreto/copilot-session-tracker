using System;
using System.IO;
using System.Text.Json;
using CopilotSessionTracker.Core;

namespace CopilotSessionTracker.Tests;

public sealed class SessionReferenceCacheTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _sessionStateDir;
    private readonly string _cachePath;

    public SessionReferenceCacheTests()
    {
        _rootDir = Path.Combine(
            Path.GetTempPath(),
            "CopilotSessionTracker.Tests",
            Guid.NewGuid().ToString("N"));
        _sessionStateDir = Path.Combine(_rootDir, "session-state");
        _cachePath = Path.Combine(_rootDir, "cache", "session-refs-cache.json");
        Directory.CreateDirectory(_sessionStateDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDir))
        {
            Directory.Delete(_rootDir, recursive: true);
        }
    }

    private string WriteSessionEvents(string sessionId, params string[] lines)
    {
        var dir = Path.Combine(_sessionStateDir, sessionId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "events.jsonl");
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    [Fact]
    public void Sync_SkipsUntouchedOldSessionsAndOnlyParsesAppendedTailOnActiveSession()
    {
        const string oldSession = "11111111-1111-1111-1111-111111111111";
        const string activeSession = "22222222-2222-2222-2222-222222222222";

        WriteSessionEvents(
            oldSession,
            """{"type":"session.start","data":{"sessionId":"11111111"}}""",
            """{"type":"user.message","data":{"content":"Fix https://github.com/microsoft/agent-framework/issues/10669"}}""");

        var activePath = WriteSessionEvents(
            activeSession,
            """{"type":"session.start","data":{"sessionId":"22222222"}}""",
            """{"type":"user.message","data":{"content":"Review https://github.com/microsoft/agent-framework/pull/10720"}}""");

        var ids = new[] { oldSession, activeSession };

        // 1. Cold scan parses both sessions.
        var cache1 = new SessionReferenceCache(_cachePath);
        var (refs1, stats1) = cache1.SyncWithStats(_sessionStateDir, ids);
        Assert.Equal(2, stats1.FullScanned);
        Assert.Equal(0, stats1.SkippedUnchanged);
        Assert.Equal(0, stats1.IncrementallyUpdated);
        Assert.Equal(4, stats1.LinesParsed);
        Assert.Single(refs1[oldSession]);
        Assert.Single(refs1[activeSession]);
        Assert.True(File.Exists(_cachePath));

        var cacheTimestampBeforeNoOp = File.GetLastWriteTimeUtc(_cachePath);

        // 2. Fresh cache instance loading from disk skips both untouched sessions and does not rewrite cache.
        var cache2 = new SessionReferenceCache(_cachePath);
        var (refs2, stats2) = cache2.SyncWithStats(_sessionStateDir, ids);
        Assert.Equal(2, stats2.SkippedUnchanged);
        Assert.Equal(0, stats2.FullScanned);
        Assert.Equal(0, stats2.IncrementallyUpdated);
        Assert.Equal(0, stats2.LinesParsed);
        Assert.Equal(cacheTimestampBeforeNoOp, File.GetLastWriteTimeUtc(_cachePath));
        Assert.Contains(new SessionReference(SessionReferenceKind.Issue, 10669, "microsoft/agent-framework"), refs2[oldSession]);

        // 3. Append 2 new events to the active session only; old session stays untouched.
        File.AppendAllText(
            activePath,
            """{"type":"assistant.message","data":{"content":"Opened PR https://github.com/microsoft/agent-framework/pull/10721"}}""" + "\n"
            + """{"type":"assistant.turn_end","data":{}}""" + "\n");

        var cache3 = new SessionReferenceCache(_cachePath);
        var (refs3, stats3) = cache3.SyncWithStats(_sessionStateDir, ids);

        Assert.Equal(1, stats3.SkippedUnchanged);
        Assert.Equal(1, stats3.IncrementallyUpdated);
        Assert.Equal(0, stats3.FullScanned);
        Assert.Equal(2, stats3.LinesParsed); // Only the 2 newly appended lines were parsed.

        Assert.Equal(2, refs3[activeSession].Count);
        Assert.Contains(new SessionReference(SessionReferenceKind.PullRequest, 10720, "microsoft/agent-framework"), refs3[activeSession]);
        Assert.Contains(new SessionReference(SessionReferenceKind.PullRequest, 10721, "microsoft/agent-framework"), refs3[activeSession]);

        // Confirm LastLineNumber persisted in the cache file reflects total lines read (2 + 2 = 4).
        var persisted = JsonSerializer.Deserialize<SessionReferenceCacheData>(File.ReadAllText(_cachePath))!;
        Assert.Equal(4, persisted.Sessions[activeSession].LastLineNumber);
        Assert.Equal(2, persisted.Sessions[oldSession].LastLineNumber);
    }

    [Fact]
    public void Sync_PreservesPendingToolCallsAcrossIncrementalPasses()
    {
        const string sessionId = "33333333-3333-3333-3333-333333333333";

        // Pass 1 ends right after create_pull_request starts (before tool.execution_complete arrives).
        var path = WriteSessionEvents(
            sessionId,
            """{"type":"tool.execution_start","data":{"toolCallId":"call_pr_1","toolName":"create_pull_request","arguments":{"base_branch":"main"}}}""");

        var cache1 = new SessionReferenceCache(_cachePath);
        var (refs1, _) = cache1.SyncWithStats(_sessionStateDir, new[] { sessionId });
        Assert.Empty(refs1[sessionId]);

        // Pass 2 appends tool.execution_complete; reloaded cache must still recognize call_pr_1.
        File.AppendAllText(
            path,
            """{"type":"tool.execution_complete","data":{"toolCallId":"call_pr_1","success":true,"result":{"content":"Created pull request #15040 in microsoft/semantic-kernel (https://github.com/microsoft/semantic-kernel/pull/15040)."}}}""" + "\n");

        var cache2 = new SessionReferenceCache(_cachePath);
        var (refs2, stats2) = cache2.SyncWithStats(_sessionStateDir, new[] { sessionId });

        Assert.Equal(1, stats2.IncrementallyUpdated);
        Assert.Equal(1, stats2.LinesParsed);
        var single = Assert.Single(refs2[sessionId]);
        Assert.Equal(new SessionReference(SessionReferenceKind.PullRequest, 15040, "microsoft/semantic-kernel"), single);
    }

    [Fact]
    public void Sync_RewrittenOrTruncatedEventsFile_FallsBackToFullScan()
    {
        const string sessionId = "44444444-4444-4444-4444-444444444444";

        var path = WriteSessionEvents(
            sessionId,
            """{"type":"user.message","data":{"content":"Check PR https://github.com/microsoft/agent-framework/pull/10001"}}""",
            """{"type":"user.message","data":{"content":"Also PR https://github.com/microsoft/agent-framework/pull/10002"}}""");

        var cache = new SessionReferenceCache(_cachePath);
        var (refs1, _) = cache.SyncWithStats(_sessionStateDir, new[] { sessionId });
        Assert.Equal(2, refs1[sessionId].Count);

        // Simulate session rewind / rewrite removing the earlier lines and replacing with a longer file.
        File.WriteAllText(
            path,
            """{"type":"user.message","data":{"content":"Rewritten conversation now focused solely on https://github.com/microsoft/agent-framework/pull/10999 with extra text so length increases"}}""" + "\n");

        var (refs2, stats2) = cache.SyncWithStats(_sessionStateDir, new[] { sessionId });

        Assert.Equal(1, stats2.FullScanned);
        Assert.Equal(0, stats2.IncrementallyUpdated);
        var single = Assert.Single(refs2[sessionId]);
        Assert.Equal(new SessionReference(SessionReferenceKind.PullRequest, 10999, "microsoft/agent-framework"), single);
    }

    [Fact]
    public void Sync_IncompleteTrailingLineAtEof_RetriesCleanlyOnceFlushCompletes()
    {
        const string sessionId = "55555555-5555-5555-5555-555555555555";
        var dir = Path.Combine(_sessionStateDir, sessionId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "events.jsonl");

        // Write one complete line plus a half-flushed second line without trailing newline.
        File.WriteAllText(
            path,
            """{"type":"session.start","data":{"sessionId":"55555555"}}""" + "\n"
            + """{"type":"user.message","data":{"content":"Inspect https://github.com/microsoft/agent-framework/pull/10""");

        var cache = new SessionReferenceCache(_cachePath);
        var (refs1, _) = cache.SyncWithStats(_sessionStateDir, new[] { sessionId });
        Assert.Empty(refs1[sessionId]);

        // Finish writing the second line.
        File.AppendAllText(path, """777"}}""" + "\n");

        var (refs2, stats2) = cache.SyncWithStats(_sessionStateDir, new[] { sessionId });

        Assert.Equal(1, stats2.IncrementallyUpdated);
        Assert.Equal(1, stats2.LinesParsed);
        var single = Assert.Single(refs2[sessionId]);
        Assert.Equal(new SessionReference(SessionReferenceKind.PullRequest, 10777, "microsoft/agent-framework"), single);
    }

    [Fact]
    public void Sync_PrunesRemovedSessionsAndRecoversFromCorruptedCacheFile()
    {
        const string kept = "66666666-6666-6666-6666-666666666666";
        const string removed = "77777777-7777-7777-7777-777777777777";

        WriteSessionEvents(kept, """{"type":"user.message","data":{"content":"PR #101"}}""");
        WriteSessionEvents(removed, """{"type":"user.message","data":{"content":"PR #202"}}""");

        var cache = new SessionReferenceCache(_cachePath);
        cache.SyncWithStats(_sessionStateDir, new[] { kept, removed });

        // Remove one session from active IDs -> pruned from cache.
        var (_, pruneStats) = cache.SyncWithStats(_sessionStateDir, new[] { kept });
        Assert.Equal(1, pruneStats.Pruned);

        var persisted = JsonSerializer.Deserialize<SessionReferenceCacheData>(File.ReadAllText(_cachePath))!;
        Assert.Single(persisted.Sessions);
        Assert.True(persisted.Sessions.ContainsKey(kept));

        // Corrupt cache file -> new instance rebuilds cleanly without throwing.
        File.WriteAllText(_cachePath, "{ not valid json");
        var recovered = new SessionReferenceCache(_cachePath);
        var (refs, stats) = recovered.SyncWithStats(_sessionStateDir, new[] { kept });
        Assert.Equal(1, stats.FullScanned);
        Assert.Single(refs[kept]);
    }
}
