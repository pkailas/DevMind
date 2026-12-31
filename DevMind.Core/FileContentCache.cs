// File: FileContentCache.cs  v1.1
// Copyright (c) iOnline Consulting LLC. All rights reserved.

using System;
using System.Collections.Generic;

namespace DevMind
{
    public class FileContentCache
    {
        /// <summary>
        /// Maximum number of files held in the cache. When full, inserting a new file evicts the
        /// least-recently-accessed entry so a long session's distinct-file working set stays bounded.
        /// </summary>
        private const int MaxEntries = 200;

        private readonly Dictionary<string, CachedFile> _cache = new Dictionary<string, CachedFile>(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new object();

        public void Store(string filename, string content)
        {
            lock (_gate)
            {
                // At capacity and adding a genuinely new key → drop the least-recently-used entry first.
                // (Overwriting an existing key doesn't grow the cache, so no eviction needed there.)
                if (_cache.Count >= MaxEntries && !_cache.ContainsKey(filename))
                    EvictLeastRecentlyUsed();

                _cache[filename] = new CachedFile(content);
            }
        }

        public string GetLineRange(string filename, int startLine, int endLine)
        {
            CachedFile cached;
            lock (_gate) { if (!_cache.TryGetValue(filename, out cached)) return null; }
            cached.Touch();
            string[] lines = cached.Lines;
            int start = Math.Max(1, startLine) - 1;          // convert to 0-based
            int end   = Math.Min(lines.Length, endLine) - 1; // clamp to actual line count
            if (start > end || start >= lines.Length) return null;
            return string.Join("\n", lines, start, end - start + 1);
        }

        public string GetFull(string filename)
        {
            CachedFile cached;
            lock (_gate) { if (!_cache.TryGetValue(filename, out cached)) return null; }
            cached.Touch();
            return cached.Content;
        }

        public int GetLineCount(string filename)
        {
            CachedFile cached;
            lock (_gate) { if (!_cache.TryGetValue(filename, out cached)) return -1; }
            cached.Touch();
            return cached.Lines.Length;
        }

        public bool Contains(string filename)
        {
            CachedFile cached;
            lock (_gate) { if (!_cache.TryGetValue(filename, out cached)) return false; }
            cached.Touch();
            return true;
        }

        public void Invalidate(string filename)
        {
            lock (_gate) _cache.Remove(filename);
        }

        /// <summary>
        /// Evicts the entry when the on-disk file at <paramref name="sourcePath"/> was
        /// modified AFTER the entry was stored — the out-of-band-write staleness fix
        /// (field evidence: task agents rewrote files while the MCP session kept serving
        /// cached content, producing false grep negatives and stale reads). A missing or
        /// unreadable file also evicts. Callers' own writes stay fresh: they Store()
        /// immediately after writing, so the entry is never older than that write.
        /// </summary>
        public void InvalidateIfStale(string filename, string sourcePath)
        {
            if (string.IsNullOrEmpty(sourcePath)) return;
            lock (_gate)
            {
                if (!_cache.TryGetValue(filename, out var cached)) return;
                try
                {
                    if (!System.IO.File.Exists(sourcePath)
                        || System.IO.File.GetLastWriteTimeUtc(sourcePath) > cached.StoredAtUtc)
                        _cache.Remove(filename);
                }
                catch
                {
                    _cache.Remove(filename); // can't verify freshness — a re-read is cheaper than a lie
                }
            }
        }

        public void InvalidateAll()
        {
            lock (_gate) _cache.Clear();
        }

        /// <summary>
        /// Removes the entry with the oldest <see cref="CachedFile.LastAccess"/>. Linear scan over
        /// at most <see cref="MaxEntries"/> entries — cheap and avoids a parallel ordering structure.
        /// </summary>
        private void EvictLeastRecentlyUsed()
        {
            string oldestKey = null;
            DateTime oldest = DateTime.MaxValue;
            foreach (var kvp in _cache)
            {
                if (kvp.Value.LastAccess < oldest)
                {
                    oldest = kvp.Value.LastAccess;
                    oldestKey = kvp.Key;
                }
            }
            if (oldestKey != null)
                _cache.Remove(oldestKey);
        }

        private sealed class CachedFile
        {
            public string Content { get; }
            public string[] Lines { get; }

            /// <summary>Last time this entry was stored or read — drives LRU eviction.</summary>
            public DateTime LastAccess { get; private set; }

            /// <summary>When the entry was stored — compared against the source file's
            /// on-disk mtime by <see cref="InvalidateIfStale"/>.</summary>
            public DateTime StoredAtUtc { get; }

            public CachedFile(string content)
            {
                Content = content;
                Lines = content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                LastAccess = DateTime.UtcNow;
                StoredAtUtc = DateTime.UtcNow;
            }

            public void Touch() => LastAccess = DateTime.UtcNow;
        }
    }
}
