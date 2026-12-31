// File: NearlineCache.cs  v8.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DevMind
{
    /// <summary>
    /// Two-tier cache for content trimmed from conversation context by MicroCompactToolResults.
    /// Tier 1 is a small in-memory LRU (hot); when it overflows, entries spill to Tier 2, a
    /// per-session temp-file backend (cold). The public surface (Store/Retrieve/Contains/Clear/
    /// Count/Keys/EstimatedTokens) is unchanged from the single-tier version, so callers don't change.
    /// Single-user, single-threaded usage (driven from the LLM turn); no locking.
    /// </summary>
    public sealed class NearlineCache
    {
        // Tier 1 — in-memory hot cache.
        private const int MaxMemoryEntries = 50;

        // Tier 2 — disk cold cache limits (memory + disk combined).
        private const int MaxTotalEntries = 1_000;
        private const long MaxDiskBytes = 500L * 1024 * 1024; // 500 MB

        private readonly Dictionary<string, NearlineCacheEntry> _memory =
            new Dictionary<string, NearlineCacheEntry>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, DiskEntry> _disk =
            new Dictionary<string, DiskEntry>(StringComparer.OrdinalIgnoreCase);

        // Maps a short, model-referenceable handle ("nl-N") to the cache key it was minted for, so
        // the model can recall a compacted entry by its breadcrumb handle via the recall_cache tool.
        private readonly Dictionary<string, string> _handleToKey =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private long _handleCounter; // monotonic; "nl-{N}" starts at 1 per session

        private long _useCounter;   // monotonic stamp source for memory-tier LRU
        private long _diskBytes;    // running sum of spilled file sizes
        private string _sessionDir; // captured on first spill so Clear() deletes the right folder
        private string _folderId; // headless job id override; null = SessionId.Get()

        /// <summary>Headless sessions use their job id as the spill folder id, so
        /// concurrent jobs never share a folder. A continuation reuses its session
        /// and keeps the folder.</summary>
        public void SetSessionFolderId(string folderId)
        {
            if (!string.IsNullOrWhiteSpace(folderId))
                _folderId = folderId;
        }

        /// <summary>The folder id this cache spills under.</summary>
        internal string FolderIdForTest => _folderId ?? SessionId.Get();

        // Cumulative session counters (surfaced via CacheStats / the /cache command).
        private long _memoryHits;
        private long _diskHits;
        private long _evictionsToDisk;
        private long _diskEvictions;
        private long _diskWriteFailures;

        /// <summary>Snapshot of cache gauges and cumulative counters for diagnostics and /cache.</summary>
        public NearlineCacheStats CacheStats => new NearlineCacheStats(
            _memory.Count, _disk.Count, _diskBytes, _handleToKey.Count,
            _memoryHits, _diskHits, _evictionsToDisk, _diskEvictions, _diskWriteFailures);

        /// <summary>
        /// Stores content under the given key, replacing any existing entry. New entries land in
        /// the memory tier; if that exceeds the cap, the least-recently-used entry spills to disk.
        /// Mints a short handle ("nl-N") for the entry, records it in the handle index, and returns
        /// it so the caller can embed it in the breadcrumb for later recall via recall_cache.
        /// </summary>
        /// <param name="key">Cache key (e.g. "tool:{toolCallId}", "read:{filename}", "shell:{turn}").</param>
        /// <param name="content">The original content being trimmed from context.</param>
        /// <param name="breadcrumb">The compact replacement string left in context.</param>
        /// <returns>The minted handle (e.g. "nl-7").</returns>
        public string Store(string key, string content, string breadcrumb)
        {
            // Re-store supersedes any prior disk copy of the same key.
            if (_disk.TryGetValue(key, out var stale))
            {
                DeleteDiskFile(stale);
                _disk.Remove(key);
            }

            // Re-store also supersedes any prior handle(s) for this key: the old breadcrumb that
            // referenced them has been replaced, so they can never be recalled again. Purging here
            // keeps _handleToKey bounded to one live handle per key instead of growing on every Store.
            PurgeHandlesForKey(key);

            _memory[key] = new NearlineCacheEntry(key, content, breadcrumb, DateTime.UtcNow)
            {
                LastUse = ++_useCounter
            };

            string handle = "nl-" + (++_handleCounter);
            _handleToKey[handle] = key;

            if (_memory.Count > MaxMemoryEntries)
                EvictLruToDisk();

            return handle;
        }

        /// <summary>Resolves a breadcrumb handle ("nl-N") to its cache key, or null if unknown.</summary>
        public string GetKeyForHandle(string handle)
        {
            if (handle != null && _handleToKey.TryGetValue(handle, out string key))
                return key;
            return null;
        }

        /// <summary>
        /// Snapshot of live handle → key pairs (one live handle per key), oldest first by
        /// handle number. Used to advertise recallable content after a brainwash, when the
        /// breadcrumbs that carried the handles have been discarded along with the conversation.
        /// </summary>
        public IReadOnlyList<KeyValuePair<string, string>> Handles
        {
            get
            {
                var list = new List<KeyValuePair<string, string>>(_handleToKey);
                list.Sort((a, b) => HandleNumber(a.Key).CompareTo(HandleNumber(b.Key)));
                return list;
            }
        }

        private static long HandleNumber(string handle)
        {
            return handle != null && handle.StartsWith("nl-", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(handle.Substring(3), out long n) ? n : 0;
        }

        /// <summary>
        /// Returns the cached content, or null if not found. Checks the memory tier first, then disk.
        /// Disk hits are returned directly with NO promotion back into the memory tier.
        /// </summary>
        public string Retrieve(string key)
        {
            if (_memory.TryGetValue(key, out var mem))
            {
                mem.LastUse = ++_useCounter; // touch for LRU
                _memoryHits++;
                return mem.Content;
            }

            if (_disk.TryGetValue(key, out var disk))
            {
                try
                {
                    string content = File.ReadAllText(disk.Path, Encoding.UTF8);
                    _diskHits++;
                    return content;
                }
                catch (Exception ex)
                {
                    DevMindLog.Write($"[NearlineCache] disk read failed for '{key}': {ex.Message}");
                    // Drop the broken index entry so we don't keep trying a dead file.
                    _diskBytes -= disk.SizeBytes;
                    if (_diskBytes < 0) _diskBytes = 0;
                    _disk.Remove(key);
                    PurgeHandlesForKey(key); // key is now gone from both tiers — drop its dead handle(s)
                    return null;
                }
            }

            return null;
        }

        /// <summary>Check if a key exists in either tier.</summary>
        public bool Contains(string key) => _memory.ContainsKey(key) || _disk.ContainsKey(key);

        /// <summary>
        /// UTC time the entry was stored (trimmed from context), or null if the key is unknown.
        /// Note this is the TRIM time, not the time the underlying tool result was produced —
        /// callers using it as a staleness bound should treat it as an upper bound only.
        /// </summary>
        public DateTime? GetCachedAtUtc(string key)
        {
            if (_memory.TryGetValue(key, out var mem)) return mem.CachedAt;
            if (_disk.TryGetValue(key, out var disk)) return disk.CachedAt;
            return null;
        }

        /// <summary>
        /// Clear both tiers, the counters, and delete this session's spill folder.
        /// Called on session reset (/new, /restart). NOT called on brainwash.
        /// </summary>
        public void Clear()
        {
            _memory.Clear();
            _disk.Clear();
            _handleToKey.Clear();
            _handleCounter = 0;
            _diskBytes = 0;
            _useCounter = 0;
            _memoryHits = 0;
            _diskHits = 0;
            _evictionsToDisk = 0;
            _diskEvictions = 0;
            _diskWriteFailures = 0;

            // Delete the captured session folder. Use the captured path (not a fresh SessionId.Get())
            // because /new resets the session id before this runs — we must delete the OLD folder.
            if (_sessionDir != null)
            {
                try
                {
                    if (Directory.Exists(_sessionDir))
                        Directory.Delete(_sessionDir, recursive: true);
                }
                catch (Exception ex)
                {
                    DevMindLog.Write($"[NearlineCache] session dir delete failed: {ex.Message}");
                }
                _sessionDir = null;
            }
        }

        /// <summary>Total entries across both tiers (for diagnostics and context summaries).</summary>
        public int Count => _memory.Count + _disk.Count;

        /// <summary>
        /// Builds a human-readable manifest of every cache entry, newest first.
        /// Format: one line per entry showing handle (or "(no handle)"), key, and breadcrumb.
        /// Capped at ~20,000 chars with a trailing "(+N more entries)" line if exceeded.
        /// </summary>
        public string BuildManifest()
        {
            if (Count == 0)
                return "Nearline cache is empty.";

            // Build a combined list of all entries with their handle info and breadcrumbs,
            // sorted newest-first by handle number (descending).
            var entries = new List<(string Handle, string Key, string Breadcrumb)>(Count);

            // Memory-tier entries
            foreach (var kvp in _memory)
            {
                string handle = GetHandleForKey(kvp.Key);
                entries.Add((handle, kvp.Key, kvp.Value.Breadcrumb));
            }

            // Disk-tier entries
            foreach (var kvp in _disk)
            {
                string handle = GetHandleForKey(kvp.Key);
                entries.Add((handle, kvp.Key, kvp.Value.Breadcrumb));
            }

            // Sort newest-first by handle number (entries without handles go to the end)
            entries.Sort((a, b) =>
            {
                long na = !string.IsNullOrEmpty(a.Handle) ? HandleNumber(a.Handle) : -1;
                long nb = !string.IsNullOrEmpty(b.Handle) ? HandleNumber(b.Handle) : -1;
                return nb.CompareTo(na); // descending
            });

            var sb = new StringBuilder();
            sb.Append($"Nearline cache manifest — {entries.Count} entries (retrieve any with recall_cache(\"nl-N\") or recall_cache(\"key\")):\n");

            const int maxChars = 20_000;
            int truncated = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                string handlePart = !string.IsNullOrEmpty(e.Handle) ? e.Handle : "(no handle)";
                string line = $"{handlePart}  {e.Key}  {e.Breadcrumb}\n";

                if (sb.Length + line.Length > maxChars && i < entries.Count - 1)
                {
                    truncated = entries.Count - i;
                    break;
                }
                sb.Append(line);
            }

            if (truncated > 0)
                sb.Append($"(+{truncated} more entries)\n");

            return sb.ToString();
        }

        /// <summary>Find the live handle for a given key, or null if none.</summary>
        private string GetHandleForKey(string key)
        {
            foreach (var kvp in _handleToKey)
                if (string.Equals(kvp.Value, key, StringComparison.OrdinalIgnoreCase))
                    return kvp.Key;
            return null;
        }

        /// <summary>
        /// Rough total cached size in tokens (for diagnostics): in-memory content chars plus
        /// on-disk byte sizes (≈ chars for UTF-8 text), divided by 4.
        /// </summary>
        public int EstimatedTokens
        {
            get
            {
                long chars = 0;
                foreach (var entry in _memory.Values)
                    chars += entry.Content?.Length ?? 0;
                chars += _diskBytes;
                return (int)(chars / 4);
            }
        }

        /// <summary>All cache keys across both tiers (for diagnostic and summarization context).</summary>
        public IEnumerable<string> Keys
        {
            get
            {
                foreach (var k in _memory.Keys) yield return k;
                foreach (var k in _disk.Keys) yield return k;
            }
        }

        // ── internals ────────────────────────────────────────────────────────

        /// <summary>
        /// Removes every handle that maps to <paramref name="key"/>. Called when a key is superseded
        /// or evicted from both tiers so the handle index stays bounded to live entries rather than
        /// growing one entry per Store() for the life of the session.
        /// </summary>
        private void PurgeHandlesForKey(string key)
        {
            if (_handleToKey.Count == 0) return;
            List<string> dead = null;
            foreach (var kvp in _handleToKey)
            {
                if (string.Equals(kvp.Value, key, StringComparison.OrdinalIgnoreCase))
                    (dead ??= new List<string>()).Add(kvp.Key);
            }
            if (dead != null)
                foreach (string handle in dead)
                    _handleToKey.Remove(handle);
        }

        private void EvictLruToDisk()
        {
            string lruKey = null;
            long min = long.MaxValue;
            foreach (var kvp in _memory)
            {
                if (kvp.Value.LastUse < min)
                {
                    min = kvp.Value.LastUse;
                    lruKey = kvp.Key;
                }
            }
            if (lruKey == null) return;

            var victim = _memory[lruKey];
            if (TrySpillToDisk(victim))
            {
                _memory.Remove(lruKey);
                _evictionsToDisk++;
                EnforceDiskLimits();
            }
            // On spill failure the entry stays in memory (per spec); memory may briefly exceed the cap.
        }

        private bool TrySpillToDisk(NearlineCacheEntry entry)
        {
            try
            {
                string dir = EnsureSessionDir();
                string path = Path.Combine(dir, HashKey(entry.Key) + ".bin");
                File.WriteAllText(path, entry.Content ?? "", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                long size = new FileInfo(path).Length;
                _disk[entry.Key] = new DiskEntry(entry.Key, entry.Breadcrumb, entry.CachedAt, path, size);
                _diskBytes += size;
                return true;
            }
            catch (Exception ex)
            {
                _diskWriteFailures++;
                DevMindLog.Write($"[NearlineCache] spill write failed for '{entry.Key}': {ex.Message}");
                return false;
            }
        }

        private void EnforceDiskLimits()
        {
            // Evict oldest-by-CachedAt disk entries until within BOTH the total-entry and disk-byte caps.
            while (_disk.Count > 0 && (Count > MaxTotalEntries || _diskBytes > MaxDiskBytes))
            {
                string oldestKey = null;
                DateTime oldest = DateTime.MaxValue;
                foreach (var kvp in _disk)
                {
                    if (kvp.Value.CachedAt < oldest)
                    {
                        oldest = kvp.Value.CachedAt;
                        oldestKey = kvp.Key;
                    }
                }
                if (oldestKey == null) break;

                DeleteDiskFile(_disk[oldestKey]);
                _disk.Remove(oldestKey);
                PurgeHandlesForKey(oldestKey); // evicted from both tiers — drop its dead handle(s)
                _diskEvictions++;
            }
        }

        private void DeleteDiskFile(DiskEntry entry)
        {
            try
            {
                if (File.Exists(entry.Path))
                    File.Delete(entry.Path);
            }
            catch (Exception ex)
            {
                DevMindLog.Write($"[NearlineCache] file delete failed for '{entry.Key}': {ex.Message}");
            }
            _diskBytes -= entry.SizeBytes;
            if (_diskBytes < 0) _diskBytes = 0;
        }

        private string EnsureSessionDir()
        {
            if (_sessionDir == null)
                _sessionDir = SessionDirFor(_folderId ?? SessionId.Get());
            Directory.CreateDirectory(_sessionDir);
            return _sessionDir;
        }

        private static string SessionDirFor(string sessionId)
            => Path.Combine(Path.GetTempPath(), "DevMind", sessionId, "nearline");

        // Raw keys ("tool:call_x", "read:C:\\path") aren't filesystem-safe, so spill files are named by
        // the SHA-256 of the key. The real key→path mapping lives in the in-memory disk index, so
        // retrieval never needs to reverse the filename.
        private static string HashKey(string key)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key ?? ""));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>
        /// Best-effort startup cleanup: deletes the <c>nearline</c> spill folder under
        /// <c>%TEMP%\DevMind\{sessionId}\</c> for any session id NOT in <paramref name="keepSessionIds"/>
        /// (i.e. not resumable from history, and not the current session). Synchronous and never throws —
        /// intended to be called from a fire-and-forget background task at launch. Only touches
        /// <c>nearline</c> subfolders, so other temp data (patch backups, McpServer, SQL output) is left alone.
        /// </summary>
        public static void CleanupOrphaned(IEnumerable<string> keepSessionIds)
        {
            try
            {
                string root = Path.Combine(Path.GetTempPath(), "DevMind");
                if (!Directory.Exists(root)) return;

                var keep = new HashSet<string>(keepSessionIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

                foreach (string sessionDir in Directory.GetDirectories(root))
                {
                    try
                    {
                        string nearlineDir = Path.Combine(sessionDir, "nearline");
                        if (!Directory.Exists(nearlineDir)) continue; // not a nearline session folder

                        string sessionId = Path.GetFileName(sessionDir);
                        if (keep.Contains(sessionId)) continue; // resumable or current — preserve
                        // Headless job folders (job-*) belong to live McpServer jobs,
                        // so skip them while recent (sessions expire after 60 min idle;
                        // 24 h is a generous safety margin). Older ones are crashed
                        // leftovers and are reclaimed as before.
                        if (sessionId.StartsWith("job-", StringComparison.OrdinalIgnoreCase)
                            && Directory.GetLastWriteTimeUtc(nearlineDir) > DateTime.UtcNow - TimeSpan.FromHours(24))
                            continue;

                        Directory.Delete(nearlineDir, recursive: true);
                    }
                    catch (Exception ex)
                    {
                        DevMindLog.Write($"[NearlineCache] cleanup of '{sessionDir}' failed: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                DevMindLog.Write($"[NearlineCache] cleanup scan failed: {ex.Message}");
            }
        }

        /// <summary>Disk-tier index entry — metadata only; the content lives in the spill file.</summary>
        private readonly record struct DiskEntry(string Key, string Breadcrumb, DateTime CachedAt, string Path, long SizeBytes);
    }

    /// <summary>
    /// In-memory (hot-tier) entry. Holds the original content, the breadcrumb left in context, and
    /// the time it was cached. <see cref="LastUse"/> is a mutable LRU stamp used only by the cache.
    /// </summary>
    public sealed class NearlineCacheEntry
    {
        public string Key { get; }
        public string Content { get; }
        public string Breadcrumb { get; }
        public DateTime CachedAt { get; }

        /// <summary>Monotonic last-use stamp for memory-tier LRU eviction (internal bookkeeping).</summary>
        public long LastUse { get; set; }

        public NearlineCacheEntry(string key, string content, string breadcrumb, DateTime cachedAt)
        {
            Key = key;
            Content = content;
            Breadcrumb = breadcrumb;
            CachedAt = cachedAt;
        }
    }

    /// <summary>Readonly snapshot of NearlineCache gauges and cumulative session counters.</summary>
    public readonly record struct NearlineCacheStats(
        int MemoryEntries,
        int DiskEntries,
        long DiskBytes,
        int HandleEntries,
        long MemoryHits,
        long DiskHits,
        long EvictionsToDisk,
        long DiskEvictions,
        long DiskWriteFailures);
}
