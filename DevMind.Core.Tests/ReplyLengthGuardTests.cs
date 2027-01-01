// File: ReplyLengthGuardTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-85: the per-reply length limit. Pure guard state (counting, the three-in-a-row
// stop, the complete-reply reset, the next-request note) plus the devmind.json
// "maxReplyTokens" load/save behaviour. The session behaviour through the real
// headless loop is in ReplyLengthCutoffSessionTests.

using System;
using System.IO;
using System.Text.Json;
using Xunit;

namespace DevMind.Core.Tests
{
    [Collection(ProcessEnvironmentCollection.Name)]
    public class ReplyLengthGuardTests : IDisposable
    {
        private readonly string _dir;
        private readonly string _path;
        private readonly string? _priorGlobalDir;

        public ReplyLengthGuardTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_h85cfg_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            _path = Path.Combine(_dir, "devmind.json");
            _priorGlobalDir = Environment.GetEnvironmentVariable("DEVMIND_GLOBAL_DIR");
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _dir);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _priorGlobalDir);
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        [Fact]
        public void MissingOrNonNumeric_ReadsAsTheDefault()
        {
            File.WriteAllText(_path, "{}");
            Assert.Equal(ReplyLengthGuard.DefaultMaxReplyTokens, TuiConfig.LoadFrom(_path).MaxReplyTokens);

            File.WriteAllText(_path, "{ \"maxReplyTokens\": \"30000\" }");
            Assert.Equal(ReplyLengthGuard.DefaultMaxReplyTokens, TuiConfig.LoadFrom(_path).MaxReplyTokens);

            File.WriteAllText(_path, "{ \"maxReplyTokens\": true }");
            Assert.Equal(ReplyLengthGuard.DefaultMaxReplyTokens, TuiConfig.LoadFrom(_path).MaxReplyTokens);
        }

        [Fact]
        public void NumericValueIsTakenAsWritten_IncludingZeroAndNegative()
        {
            File.WriteAllText(_path, "{ \"maxReplyTokens\": 5000 }");
            Assert.Equal(5000, TuiConfig.LoadFrom(_path).MaxReplyTokens);

            File.WriteAllText(_path, "{ \"maxReplyTokens\": 0 }");
            Assert.Equal(0, TuiConfig.LoadFrom(_path).MaxReplyTokens);

            File.WriteAllText(_path, "{ \"maxReplyTokens\": -1 }");
            Assert.Equal(-1, TuiConfig.LoadFrom(_path).MaxReplyTokens);
        }

        [Fact]
        public void RoundTripsThroughSave()
        {
            new TuiConfig { MaxReplyTokens = 12345 }.Save();
            using (var doc = JsonDocument.Parse(File.ReadAllText(_path)))
                Assert.Equal(12345, doc.RootElement.GetProperty("maxReplyTokens").GetInt32());
            Assert.Equal(12345, TuiConfig.LoadFrom(_path).MaxReplyTokens);

            new TuiConfig { MaxReplyTokens = 0 }.Save();
            Assert.Equal(0, TuiConfig.LoadFrom(_path).MaxReplyTokens);
        }

        [Fact]
        public void ZeroOrNegativeMeansNoLimit()
        {
            Assert.False(new ReplyLengthGuard(0).ExceedsLimit(1_000_000));
            Assert.False(new ReplyLengthGuard(-5).ExceedsLimit(1_000_000));
        }

        [Fact]
        public void ExceedsOnlyAboveTheLimit()
        {
            var guard = new ReplyLengthGuard(10);
            Assert.False(guard.ExceedsLimit(0));
            Assert.False(guard.ExceedsLimit(10));
            Assert.True(guard.ExceedsLimit(11));
        }

        [Fact]
        public void ThirdConsecutiveCutoffStopsTheTurn_AndACompleteReplyResets()
        {
            var guard = new ReplyLengthGuard(10);
            Assert.False(guard.ObserveCutoff());
            Assert.False(guard.ObserveCutoff());
            guard.ObserveComplete();
            Assert.Equal(0, guard.ConsecutiveCutoffs);
            Assert.False(guard.ObserveCutoff());
            Assert.False(guard.ObserveCutoff());
            Assert.True(guard.ObserveCutoff());
            Assert.Equal(5, guard.Cutoffs);
        }

        [Fact]
        public void NoteSaysTheReplyWasDiscarded_AndHowToWriteLargeFiles()
        {
            string note = ReplyLengthGuard.Note(40000, 30000);
            Assert.Contains("40,000", note, StringComparison.Ordinal);
            Assert.Contains("nothing from it was used", note, StringComparison.Ordinal);
            Assert.Contains("one small next step", note, StringComparison.Ordinal);
            Assert.Contains("create_file", note, StringComparison.Ordinal);
            Assert.Contains("append_file", note, StringComparison.Ordinal);
        }
    }
}
