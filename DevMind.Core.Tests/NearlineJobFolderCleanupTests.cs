// File: NearlineJobFolderCleanupTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// CleanupOrphaned: recent job-* nearline folders (live McpServer jobs) are
// preserved; older than 24 h they are crashed leftovers and are reclaimed.

using System;
using System.IO;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class NearlineJobFolderCleanupTests
    {
        [Fact]
        public void RecentJobFolder_IsPreserved()
        {
            // CleanupOrphaned scans %TEMP%\DevMind — use a unique folder name
            // under the real temp root and clean up afterwards.
            string realDir = Path.Combine(Path.GetTempPath(), "DevMind", "job-recent-" + Guid.NewGuid().ToString("N"), "nearline");
            try
            {
                Directory.CreateDirectory(realDir);
                File.WriteAllText(Path.Combine(realDir, "spill.bin"), "x");
                NearlineCache.CleanupOrphaned(Array.Empty<string>());
                Assert.True(Directory.Exists(realDir));
            }
            finally
            {
                try { Directory.Delete(Path.GetDirectoryName(realDir)!, recursive: true); } catch { }
            }
        }

        [Fact]
        public void StaleJobFolder_IsDeleted()
        {
            string realDir = Path.Combine(Path.GetTempPath(), "DevMind", "job-stale-" + Guid.NewGuid().ToString("N"), "nearline");
            try
            {
                Directory.CreateDirectory(realDir);
                File.WriteAllText(Path.Combine(realDir, "spill.bin"), "x");
                Directory.SetLastWriteTimeUtc(realDir, DateTime.UtcNow - TimeSpan.FromHours(25));
                NearlineCache.CleanupOrphaned(Array.Empty<string>());
                Assert.False(Directory.Exists(realDir));
            }
            finally
            {
                try { Directory.Delete(Path.GetDirectoryName(realDir)!, recursive: true); } catch { }
            }
        }
    }
}
