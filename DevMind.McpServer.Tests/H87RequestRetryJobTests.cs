// File: H87RequestRetryJobTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-87, the McpServer side: request_retries and replies_lost in the live
// result and the result sidecar. The loop behaviour itself is pinned in
// DevMind.Core.Tests\H87ConnectionLostSessionTests.cs.

using System.Text.Json;
using Xunit;

namespace DevMind.McpServer.Tests
{
    [Collection(ProcessEnvironmentCollection.Name)]
    public sealed class H87RequestRetryJobTests
    {
        [Fact]
        public void Sidecar_PersistsRetryAndLostCounts()
        {
            var job = new AgentJob
            {
                Id = "job-h87counts",
                Prompt = "p",
                WorkingDirectory = @"C:\temp\hermetic",
                State = AgentJobState.Done,
                Result = new HeadlessAgentResult
                {
                    Answer = "done",
                    RequestRetries = 2,
                    RepliesLost = 1,
                },
            };
            AgentJobManager.WriteResultSidecar(job);

            using var doc = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(AgentJobManager.TranscriptDir, "job-h87counts.result.json")));
            Assert.Equal(2, doc.RootElement.GetProperty("request_retries").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("replies_lost").GetInt32());
        }

        [Fact]
        public async Task TaskResult_ExposesRetryAndLostCounts()
        {
            var job = new AgentJob
            {
                Id = "job-h87live",
                Prompt = "p",
                WorkingDirectory = @"C:\temp\hermetic",
                State = AgentJobState.Done,
                Result = new HeadlessAgentResult
                {
                    Answer = "done",
                    RequestRetries = 1,
                    RepliesLost = 3,
                },
            };
            AgentJobManager.WriteResultSidecar(job);
            using var mgr = new AgentJobManager();
            using var doc = JsonDocument.Parse(await new AgentTaskTools(mgr).TaskResult(job.Id, CancellationToken.None));
            var result = doc.RootElement.GetProperty("result");
            Assert.Equal(1, result.GetProperty("request_retries").GetInt32());
            Assert.Equal(3, result.GetProperty("replies_lost").GetInt32());
        }
    }
}
