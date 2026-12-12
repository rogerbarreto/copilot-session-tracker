using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CopilotSessionTracker.Core;

public sealed class SessionReferenceCacheData
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public Dictionary<string, SessionReferenceCacheEntry> Sessions { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Per-session cache entry storing extracted PR/issue references together with the exact
/// file checkpoint (<see cref="LastLineNumber"/>, <see cref="ByteOffset"/>, and
/// <see cref="LastLineHash"/>) so unchanged sessions are skipped completely and modified
/// sessions only parse newly appended lines.
/// </summary>
public sealed class SessionReferenceCacheEntry
{
    public long LastWriteTimeUtcTicks { get; set; }

    public long FileLengthBytes { get; set; }

    public int LastLineNumber { get; set; }

    public long ByteOffset { get; set; }

    public long LastLineOffset { get; set; }

    public string? LastLineHash { get; set; }

    public List<SessionReference> References { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? PendingToolCalls { get; set; }
}

public readonly record struct SessionReferenceSyncStats(
    int SkippedUnchanged,
    int IncrementallyUpdated,
    int FullScanned,
    int Pruned,
    int LinesParsed);

/// <summary>
/// Local JSON-backed incremental cache of PR and issue references parsed from each
/// session's <c>events.jsonl</c>. Untouched sessions are skipped via file metadata without
/// opening the file; appended sessions resume directly from the cached byte offset and line
/// number; rewritten or truncated files automatically fall back to a clean full scan.
/// </summary>
public sealed class SessionReferenceCache
{
    private const int ReadBufferSize = 65536;
    private const int FingerprintEdgeBytes = 256;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _cachePath;
    private SessionReferenceCacheData? _data;

    public SessionReferenceCache(string cachePath)
    {
        if (string.IsNullOrWhiteSpace(cachePath))
        {
            throw new ArgumentException("Cache path must be provided.", nameof(cachePath));
        }

        _cachePath = cachePath;
    }

    public string CachePath => _cachePath;

    public IReadOnlyDictionary<string, IReadOnlyList<SessionReference>> Sync(
        string sessionStateDir,
        IReadOnlyCollection<string> sessionIds) =>
        SyncWithStats(sessionStateDir, sessionIds).References;

    public (IReadOnlyDictionary<string, IReadOnlyList<SessionReference>> References, SessionReferenceSyncStats Stats) SyncWithStats(
        string sessionStateDir,
        IReadOnlyCollection<string> sessionIds)
    {
        var data = EnsureLoaded();
        var results = new Dictionary<string, IReadOnlyList<SessionReference>>(
            sessionIds.Count, StringComparer.OrdinalIgnoreCase);

        var activeIds = new HashSet<string>(sessionIds, StringComparer.OrdinalIgnoreCase);
        var dirty = false;
        var skipped = 0;
        var incremental = 0;
        var fullScanned = 0;
        var totalLinesParsed = 0;

        foreach (var sessionId in sessionIds)
        {
            var eventsPath = Path.Combine(sessionStateDir, sessionId, "events.jsonl");
            var fileInfo = new FileInfo(eventsPath);
            if (!fileInfo.Exists)
            {
                results[sessionId] = Array.Empty<SessionReference>();
                continue;
            }

            if (data.Sessions.TryGetValue(sessionId, out var existing)
                && existing.LastWriteTimeUtcTicks == fileInfo.LastWriteTimeUtc.Ticks
                && existing.FileLengthBytes == fileInfo.Length)
            {
                // Untouched old session: avoid opening events.jsonl entirely.
                skipped++;
                results[sessionId] = existing.References;
                continue;
            }

            try
            {
                var outcome = UpdateSessionEntry(eventsPath, fileInfo, existing);
                data.Sessions[sessionId] = outcome.Entry;
                results[sessionId] = outcome.Entry.References;
                totalLinesParsed += outcome.LinesParsed;

                switch (outcome.Mode)
                {
                    case UpdateMode.MetadataOnly:
                        skipped++;
                        dirty = true;
                        break;
                    case UpdateMode.Incremental:
                        incremental++;
                        dirty = true;
                        break;
                    case UpdateMode.Full:
                        fullScanned++;
                        dirty = true;
                        break;
                }
            }
            catch (IOException)
            {
                // Preserve cached data if the file is momentarily inaccessible.
                results[sessionId] = existing is not null
                    ? existing.References
                    : Array.Empty<SessionReference>();
            }
            catch (UnauthorizedAccessException)
            {
                results[sessionId] = existing is not null
                    ? existing.References
                    : Array.Empty<SessionReference>();
            }
        }

        // Drop cache entries for sessions whose folders were removed.
        var pruned = 0;
        var staleIds = data.Sessions.Keys.Where(id => !activeIds.Contains(id)).ToList();
        foreach (var staleId in staleIds)
        {
            data.Sessions.Remove(staleId);
            pruned++;
            dirty = true;
        }

        if (dirty)
        {
            SaveAtomic(data);
        }

        var stats = new SessionReferenceSyncStats(skipped, incremental, fullScanned, pruned, totalLinesParsed);
        return (results, stats);
    }

    private enum UpdateMode
    {
        MetadataOnly,
        Incremental,
        Full,
    }

    private readonly record struct UpdateOutcome(SessionReferenceCacheEntry Entry, UpdateMode Mode, int LinesParsed);

    private static UpdateOutcome UpdateSessionEntry(
        string eventsPath,
        FileInfo fileInfo,
        SessionReferenceCacheEntry? existing)
    {
        // FileShare.ReadWrite | FileShare.Delete allows safe reading while Copilot CLI appends.
        using var stream = new FileStream(
            eventsPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            ReadBufferSize);

        var actualLength = stream.Length;
        var canResume = existing is not null
            && existing.ByteOffset > 0
            && actualLength >= existing.ByteOffset
            && VerifyCheckpoint(stream, existing);

        if (canResume && actualLength == existing!.ByteOffset)
        {
            // Timestamp changed (e.g. touched by sync/backup) but content up to EOF is unchanged.
            existing.LastWriteTimeUtcTicks = fileInfo.LastWriteTimeUtc.Ticks;
            existing.FileLengthBytes = actualLength;
            return new UpdateOutcome(existing, UpdateMode.MetadataOnly, LinesParsed: 0);
        }

        SessionEventScanState scanState;
        long startOffset;
        int lineNumber;
        long lastLineOffset;
        string? lastLineHash;
        UpdateMode mode;

        if (canResume)
        {
            scanState = new SessionEventScanState(existing!.References, existing.PendingToolCalls);
            startOffset = existing.ByteOffset;
            lineNumber = existing.LastLineNumber;
            lastLineOffset = existing.LastLineOffset;
            lastLineHash = existing.LastLineHash;
            mode = UpdateMode.Incremental;
        }
        else
        {
            scanState = new SessionEventScanState();
            startOffset = 0;
            lineNumber = 0;
            lastLineOffset = 0;
            lastLineHash = null;
            mode = UpdateMode.Full;
        }

        stream.Seek(startOffset, SeekOrigin.Begin);

        var linesParsed = ScanFromCurrentPosition(
            stream,
            startOffset,
            scanState,
            ref lineNumber,
            out var newByteOffset,
            ref lastLineOffset,
            ref lastLineHash,
            out var hadIncompleteTrailingLine);

        var normalizedRefs = SessionReference.Normalize(scanState.References).ToList();

        var entry = new SessionReferenceCacheEntry
        {
            // If an active CLI left an incomplete JSON fragment at EOF without a newline,
            // record FileLengthBytes as newByteOffset so the next refresh sees a length
            // mismatch and re-reads once the write completes.
            LastWriteTimeUtcTicks = fileInfo.LastWriteTimeUtc.Ticks,
            FileLengthBytes = hadIncompleteTrailingLine ? newByteOffset : actualLength,
            LastLineNumber = lineNumber,
            ByteOffset = newByteOffset,
            LastLineOffset = lastLineOffset,
            LastLineHash = lastLineHash,
            References = normalizedRefs,
            PendingToolCalls = scanState.PendingToolCalls.Count > 0
                ? new Dictionary<string, string>(scanState.PendingToolCalls, StringComparer.Ordinal)
                : null,
        };

        return new UpdateOutcome(entry, mode, linesParsed);
    }

    private static int ScanFromCurrentPosition(
        FileStream stream,
        long startOffset,
        SessionEventScanState state,
        ref int lineNumber,
        out long byteOffset,
        ref long lastLineOffset,
        ref string? lastLineHash,
        out bool hadIncompleteTrailingLine)
    {
        var readBuffer = new byte[ReadBufferSize];
        using var lineAccumulator = new MemoryStream(capacity: 4096);

        var currentLineStart = startOffset;
        var currentFilePos = startOffset;
        var committedByteOffset = startOffset;
        var linesParsed = 0;
        hadIncompleteTrailingLine = false;

        int bytesRead;
        while ((bytesRead = stream.Read(readBuffer, 0, readBuffer.Length)) > 0)
        {
            var chunkStart = 0;
            while (chunkStart < bytesRead)
            {
                var slice = readBuffer.AsSpan(chunkStart, bytesRead - chunkStart);
                var newlineIndex = slice.IndexOf((byte)'\n');

                if (newlineIndex >= 0)
                {
                    var bytesUpToNewline = newlineIndex + 1; // includes '\n'
                    var lineEndOffset = currentFilePos + bytesUpToNewline;

                    ReadOnlySpan<byte> fullLineWithNewline;
                    if (lineAccumulator.Length == 0)
                    {
                        fullLineWithNewline = slice[..bytesUpToNewline];
                    }
                    else
                    {
                        lineAccumulator.Write(slice[..bytesUpToNewline]);
                        fullLineWithNewline = lineAccumulator.GetBuffer().AsSpan(0, (int)lineAccumulator.Length);
                    }

                    // Exclude the trailing '\n' (and optional '\r') for JSON parsing.
                    var contentLength = fullLineWithNewline.Length - 1;
                    if (contentLength > 0 && fullLineWithNewline[contentLength - 1] == (byte)'\r')
                    {
                        contentLength--;
                    }

                    var lineContent = fullLineWithNewline[..contentLength];
                    if (lineContent.Length > 0)
                    {
                        SessionEventReferenceExtractor.TryProcessUtf8Line(lineContent, state);
                        lineNumber++;
                        linesParsed++;
                    }

                    lastLineOffset = currentLineStart;
                    lastLineHash = ComputeLineFingerprint(fullLineWithNewline);
                    committedByteOffset = lineEndOffset;

                    lineAccumulator.SetLength(0);
                    currentLineStart = lineEndOffset;
                    currentFilePos = lineEndOffset;
                    chunkStart += bytesUpToNewline;
                }
                else
                {
                    lineAccumulator.Write(slice);
                    currentFilePos += slice.Length;
                    chunkStart = bytesRead;
                }
            }
        }

        // Handle any trailing data at EOF without a terminating '\n'.
        if (lineAccumulator.Length > 0)
        {
            var trailingBytes = lineAccumulator.GetBuffer().AsSpan(0, (int)lineAccumulator.Length);
            var trimmedLen = trailingBytes.Length;
            if (trimmedLen > 0 && trailingBytes[trimmedLen - 1] == (byte)'\r')
            {
                trimmedLen--;
            }

            var lineContent = trailingBytes[..trimmedLen];
            if (lineContent.Length > 0)
            {
                // Only commit a non-newline-terminated line if it is complete, valid JSON;
                // otherwise leave ByteOffset before it so the next refresh reads it once flushed.
                if (SessionEventReferenceExtractor.TryProcessUtf8Line(lineContent, state, validateCompleteJson: true))
                {
                    lineNumber++;
                    linesParsed++;
                    lastLineOffset = currentLineStart;
                    lastLineHash = ComputeLineFingerprint(trailingBytes);
                    committedByteOffset = currentFilePos;
                }
                else
                {
                    hadIncompleteTrailingLine = true;
                }
            }
            else
            {
                committedByteOffset = currentFilePos;
            }
        }

        byteOffset = committedByteOffset;
        return linesParsed;
    }

    /// <summary>
    /// Verifies that the bytes of the previously committed last line still match the cached
    /// fingerprint. Detects in-place rewrites or truncations (e.g. session rewind/repair)
    /// while reading at most 512 bytes.
    /// </summary>
    private static bool VerifyCheckpoint(FileStream stream, SessionReferenceCacheEntry entry)
    {
        if (string.IsNullOrEmpty(entry.LastLineHash))
        {
            return false;
        }

        var lineLength = entry.ByteOffset - entry.LastLineOffset;
        if (lineLength <= 0 || entry.LastLineOffset < 0 || entry.ByteOffset > stream.Length)
        {
            return false;
        }

        string actualHash;
        if (lineLength <= FingerprintEdgeBytes * 2)
        {
            var buf = new byte[lineLength];
            stream.Seek(entry.LastLineOffset, SeekOrigin.Begin);
            if (!TryReadExact(stream, buf))
            {
                return false;
            }

            actualHash = ComputeLineFingerprint(buf);
        }
        else
        {
            var head = new byte[FingerprintEdgeBytes];
            var tail = new byte[FingerprintEdgeBytes];

            stream.Seek(entry.LastLineOffset, SeekOrigin.Begin);
            if (!TryReadExact(stream, head))
            {
                return false;
            }

            stream.Seek(entry.ByteOffset - FingerprintEdgeBytes, SeekOrigin.Begin);
            if (!TryReadExact(stream, tail))
            {
                return false;
            }

            actualHash = ComputeLineFingerprint(lineLength, head, tail);
        }

        return string.Equals(actualHash, entry.LastLineHash, StringComparison.Ordinal);
    }

    private static bool TryReadExact(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer, total, buffer.Length - total);
            if (n == 0)
            {
                return false;
            }

            total += n;
        }

        return true;
    }

    private static string ComputeLineFingerprint(ReadOnlySpan<byte> lineBytes)
    {
        if (lineBytes.Length <= FingerprintEdgeBytes * 2)
        {
            return ComputeLineFingerprint(lineBytes.Length, lineBytes, ReadOnlySpan<byte>.Empty);
        }

        return ComputeLineFingerprint(
            lineBytes.Length,
            lineBytes[..FingerprintEdgeBytes],
            lineBytes[^FingerprintEdgeBytes..]);
    }

    private static string ComputeLineFingerprint(
        long totalLength,
        ReadOnlySpan<byte> head,
        ReadOnlySpan<byte> tail)
    {
        Span<byte> lengthPrefix = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(lengthPrefix, totalLength);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(lengthPrefix);
        sha.AppendData(head);
        if (!tail.IsEmpty)
        {
            sha.AppendData(tail);
        }

        Span<byte> digest = stackalloc byte[32];
        sha.GetHashAndReset(digest);
        return Convert.ToHexString(digest);
    }

    private SessionReferenceCacheData EnsureLoaded()
    {
        if (_data is not null)
        {
            return _data;
        }

        try
        {
            if (File.Exists(_cachePath))
            {
                var json = File.ReadAllText(_cachePath);
                var loaded = JsonSerializer.Deserialize<SessionReferenceCacheData>(json, JsonOptions);
                if (loaded is not null && loaded.SchemaVersion == SessionReferenceCacheData.CurrentSchemaVersion)
                {
                    // Ensure case-insensitive session ID lookup after deserialization.
                    loaded.Sessions = loaded.Sessions is null
                        ? new Dictionary<string, SessionReferenceCacheEntry>(StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, SessionReferenceCacheEntry>(loaded.Sessions, StringComparer.OrdinalIgnoreCase);

                    foreach (var entry in loaded.Sessions.Values)
                    {
                        entry.References ??= new List<SessionReference>();
                    }

                    _data = loaded;
                    return _data;
                }
            }
        }
        catch (Exception)
        {
            // Corrupted or incompatible cache file: rebuild cleanly from events.jsonl.
        }

        _data = new SessionReferenceCacheData();
        return _data;
    }

    private void SaveAtomic(SessionReferenceCacheData data)
    {
        try
        {
            var directory = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = _cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var json = JsonSerializer.Serialize(data, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _cachePath, overwrite: true);
        }
        catch (Exception)
        {
            // Cache persistence is best-effort; in-memory results remain valid for this run.
        }
    }
}
