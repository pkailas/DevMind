// File: H85ReplyLengthJobTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-85, the McpServer side: reply_length_cutoffs in the live result and the result
// sidecar, and a runaway_reply stop making the job stopped_incomplete. The loop
// behaviour itself is pinned in DevMind.Core.Tests\ReplyLengthCutoffSessionTests.cs.

using System.Text.Json;
using Xunit;

namespace DevMind.McpServer.Tests
{
    [Collection(ProcessEnvironmentCollection.Name)]
    public sealed class H85ReplyLengthJobTests
    {
        [Fact]
        public void Sidecar_PersistsTheCutoffCount()
        {
            var job = new AgentJob
            {
                Id = "job-h85counts",
                Prompt = "p",
                WorkingDirectory = @"C:\temp\hermetic",
                State = AgentJobState.Done,
                Result = new HeadlessAgentResult
                {
                    Answer = "done",
                    ReplyLengthCutoffs = 3,
                },
            };
            AgentJobManager.WriteResultSidecar(job);

            using var doc = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(AgentJobManager.TranscriptDir, "job-h85counts.result.json")));
            Assert.Equal(3, doc.RootElement.GetProperty("reply_length_cutoffs").GetInt32());
        }

        [Fact]
        public async Task RunawayStop_IsIncomplete_AndTheSidecarServesIt()
        {
            var job = new AgentJob
            {
                Id = "job-h85runaway",
                Prompt = "p",
                WorkingDirectory = @"C:\temp\hermetic",
                State = AgentJobState.Done,
                Result = new HeadlessAgentResult
                {
                    Answer = "stopped",
                    ReplyLengthCutoffs = 3,
                    RunawayReplyStopped = true,
                },
            };

            Assert.True(job.IsIncomplete);
            Assert.Contains("runaway_reply", job.IncompleteReasons());
            Assert.Equal("stopped_incomplete", job.DisplayState);

            AgentJobManager.WriteResultSidecar(job);
            using var mgr = new AgentJobManager();
            using var doc = JsonDocument.Parse(await new AgentTaskTools(mgr).TaskResult(job.Id, CancellationToken.None));
            var result = doc.RootElement.GetProperty("result");
            Assert.Equal(3, result.GetProperty("reply_length_cutoffs").GetInt32());
            Assert.Equal("stopped_incomplete", result.GetProperty("state").GetString());
            Assert.Contains("runaway_reply", result.GetProperty("incomplete_reasons").EnumerateArray()
                .Select(e => e.GetString())!);
        }

        [Fact]
        public void CutoffsAlone_DoNotMakeTheJobIncomplete()
        {
            var job = new AgentJob
            {
                Id = "job-h85ok",
                Prompt = "p",
                WorkingDirectory = @"C:\temp\hermetic",
                State = AgentJobState.Done,
                Result = new HeadlessAgentResult
                {
                    Answer = "done",
                    ReplyLengthCutoffs = 2,
                    RunawayReplyStopped = false,
                },
            };

            Assert.False(job.IsIncomplete);
            Assert.Empty(job.IncompleteReasons());
        }
    }
}
