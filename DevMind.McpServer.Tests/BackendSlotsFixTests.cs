// File: BackendSlotsFixTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Final-review fixes for the concurrent-slots work:
//   * a "default" job now takes the directory lock too (slot -> directory),
//     so it shares the tree with a named-backend job — both directions;
//   * default jobs with no backends block still start in queue order;
//   * cancelling a default job waiting for the directory frees the slot;
//   * AcquireMultiAsync queue order on a 1-slot named backend (several
//     jobs in DIFFERENT trees): the ahead.Count == 0 guard is load-bearing.

using System.Diagnostics;
using DevMind.McpServer;
using Xunit;

namespace DevMind.McpServer.Tests
{
    [Collection(ProcessEnvironmentCollection.Name)]
    public sealed class BackendSlotsFixTests : IDisposable
    {
        private readonly string _root;
        private readonly string _tasksDir;
        private readonly string _lockDir;
        private readonly string? _priorTasksDir;
        private readonly string? _priorEndpoint;
        private readonly string? _priorServerType;


        public BackendSlotsFixTests()
        {
            _root = Path.Combine(Path.GetTempPath(), $"devmind_slots_fix_{Guid.NewGuid():N}");
            _tasksDir = Path.Combine(_root, "tasks");
            _lockDir = Path.Combine(_root, "slots");
            Directory.CreateDirectory(_tasksDir);
            Directory.CreateDirectory(_lockDir);
            _priorTasksDir = Environment.GetEnvironmentVariable("DEVMIND_TASKS_DIR");
            _priorEndpoint = Environment.GetEnvironmentVariable("DEVMIND_ENDPOINT");
            _priorServerType = Environment.GetEnvironmentVariable("DEVMIND_SERVER_TYPE");
            Environment.SetEnvironmentVariable("DEVMIND_TASKS_DIR", _tasksDir);
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DEVMIND_TASKS_DIR", _priorTasksDir);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", _priorEndpoint);
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", _priorServerType);
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private string GitDir(string name)
        {
            string d = Path.Combine(_root, name);
            Directory.CreateDirectory(Path.Combine(d, ".git"));
            return d;
        }

        private AgentJobManager NewManager() => new AgentJobManager
        {
            SlotLockPath = Path.Combine(_lockDir, "base.lock"),
            SlotPollInterval = TimeSpan.FromMilliseconds(50),
        };

        private static ScriptedLlmServer GatedServer(Task gate, params int[] gated) =>
            new ScriptedLlmServer(async (post, stream, ct) =>
            {
                if (gated.Contains(post)) await gate.WaitAsync(ct);
                await ScriptedLlmServer.WriteSseAsync(stream,
                    ScriptedLlmServer.ToolCallEvent("task_done", "{\"summary\":\"done\"}", $"call_{post}"));
            });

        private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 30000)
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(sw.ElapsedMilliseconds < timeoutMs, "condition not reached in time");
                await Task.Delay(10);
            }
        }

        private static async Task WaitForDone(AgentJob job, int timeoutMs = 20000)
        {
            await WaitUntil(() => job.State is not (AgentJobState.Queued or AgentJobState.Running), timeoutMs);
            Assert.Equal(AgentJobState.Done, job.State);
        }

        // A default job holds the legacy slot AND the tree's directory lock,
        // so a named job in the same tree must wait (working_dir_busy).
        [Fact]
        public async Task DefaultJobRunning_NamedJobInSameTree_WaitsWorkingDirBusy()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);
            using var mgr = NewManager();
            string tree = GitDir("shared");
            var first = mgr.Start("p0", tree, 10, 10, allowCommit: false, verifyBuild: false);
            await WaitUntil(() => first.State == AgentJobState.Running);
            var second = mgr.Start("p1", tree, 10, 10, allowCommit: false, verifyBuild: false,
                backend: "007", backendEndpoint: server.BaseUrl, backendSlots: 2);
            await WaitUntil(() => second.WaitingFor != null);
            Assert.Equal("working_dir_busy", second.WaitingFor!.Reason);
            Assert.Equal(AgentJobState.Queued, second.State);
            gate.SetResult();
            await WaitForDone(first);
            await WaitForDone(second);
        }

        // The reverse: a named job holds the directory lock, so a default job
        // in the same tree waits for the directory (after taking the legacy slot).
        [Fact]
        public async Task NamedJobRunning_DefaultJobInSameTree_WaitsWorkingDirBusy()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);
            using var mgr = NewManager();
            string tree = GitDir("shared");
            var first = mgr.Start("p0", tree, 10, 10, allowCommit: false, verifyBuild: false,
                backend: "007", backendEndpoint: server.BaseUrl, backendSlots: 2);
            await WaitUntil(() => first.SlotIndex != null);
            var second = mgr.Start("p1", tree, 10, 10, allowCommit: false, verifyBuild: false);
            await WaitUntil(() => second.WaitingFor != null);
            Assert.Equal("working_dir_busy", second.WaitingFor!.Reason);
            Assert.Equal(AgentJobState.Queued, second.State);
            gate.SetResult();
            await WaitForDone(first);
            await WaitForDone(second);
        }

        // No backends block: every job is default, the directory lock is
        // always free (the legacy slot serializes first), queue order holds
        // even when jobs share trees.
        [Fact]
        public async Task DefaultJobsSharingTrees_StillStartInQueueOrder()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);
            using var mgr = NewManager();
            string tree = GitDir("shared");
            var jobs = new List<AgentJob>();
            for (int i = 0; i < 5; i++)
                jobs.Add(mgr.Start("p" + i, tree, 10, 10, allowCommit: false, verifyBuild: false));
            await WaitUntil(() => jobs[0].State == AgentJobState.Running);
            gate.SetResult();
            foreach (var j in jobs) await WaitForDone(j);
            Assert.Equal(5, server.Bodies.Count);
            for (int i = 0; i < 5; i++)
                Assert.Contains("\"p" + i + "\"", server.Bodies.ElementAt(i));
        }

        // Cancelling a default job while it waits for the directory must
        // release the legacy slot it already took (no leaked lock).
        [Fact]
        public async Task CancellingDefaultJobWaitingForDirectory_FreesTheLegacySlot()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);
            using var mgr = NewManager();
            string tree = GitDir("shared");
            var first = mgr.Start("p0", tree, 10, 10, allowCommit: false, verifyBuild: false,
                backend: "007", backendEndpoint: server.BaseUrl, backendSlots: 2);
            await WaitUntil(() => first.SlotIndex != null);
            var second = mgr.Start("p1", tree, 10, 10, allowCommit: false, verifyBuild: false);
            await WaitUntil(() => second.WaitingFor != null);
            Assert.Equal("working_dir_busy", second.WaitingFor!.Reason);
            Assert.True(mgr.Cancel(second.Id));
            await WaitUntil(() => second.State == AgentJobState.Cancelled);
            Assert.Null(second.WaitingFor);
            // The legacy slot must be free again: a fresh default job in
            // another tree starts immediately once the named job releases.
            gate.SetResult();
            await WaitForDone(first);
            var third = mgr.Start("p2", GitDir("other"), 10, 10, allowCommit: false, verifyBuild: false);
            await WaitForDone(third);
            Assert.True(MachineJobSlot.TryAcquire(mgr.SlotLockPath,
                new JobSlotOwner { JobId = "probe", Pid = Environment.ProcessId }) != null);
        }

        // An unexpected exception while waiting for a lock (here: a negative poll
        // interval makes Task.Delay throw) must END the job - Failed, with a result
        // file and no lock left behind - never leave it Queued forever.
        [Theory]
        [InlineData("default")]
        [InlineData("007")]
        public async Task ExceptionWhileWaitingForALock_FailsTheJob_WithResultFile_AndNoLeakedLock(string backend)
        {
            using var mgr = NewManager();
            mgr.SlotPollInterval = TimeSpan.FromMilliseconds(-5);
            string tree = GitDir("t");
            string slotPath = BackendSlots.SlotLockPathFor(mgr.SlotLockPath, backend, 0);
            string dirPath = BackendSlots.DirectoryLockPath(mgr.SlotLockPath, BackendSlots.DirectoryKey(tree));
            var probe = new JobSlotOwner { JobId = "probe", Pid = Environment.ProcessId, ProcessStartUtc = JobProcess.OwnStartUtc };
            // Hold the SECOND lock this backend takes, so the first one is already taken when it throws.
            string held = backend == "default" ? dirPath : slotPath;
            string first = backend == "default" ? slotPath : dirPath;
            using var holder = MachineJobSlot.TryAcquire(held, probe);
            Assert.NotNull(holder);

            var job = mgr.Start("p", tree, 10, 10, allowCommit: false, verifyBuild: false,
                backend: backend, backendEndpoint: "http://127.0.0.1:9/v1", backendSlots: 1);
            string sidecar = Path.Combine(_tasksDir, job.Id + ".result.json");
            await WaitUntil(() => job.State == AgentJobState.Failed && File.Exists(sidecar), 10000);
            Assert.False(string.IsNullOrEmpty(job.Error));
            Assert.NotNull(job.EndedAtUtc);
            Assert.Null(job.WaitingFor);
            MachineJobSlot? again = null;
            await WaitUntil(() => (again = MachineJobSlot.TryAcquire(first, probe)) != null, 5000);
            again!.Dispose();
        }

        // Several jobs in DIFFERENT trees on a 1-slot named backend must

        // start in queue order: the first holds the only slot (gated), the
        // rest wait behind it. Without the ahead.Count == 0 guard in
        // AcquireMultiAsync, a later waiter could grab the slot first when
        // the holder releases — the waiters poll independently, and the
        // one that happens to poll first after the release wins.
        [Fact]
        public async Task OneSlotBackend_DifferentTrees_StartInQueueOrder()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            using var mgr = NewManager();
            // First job alone first: it takes the only slot and parks at the model.
            var first = mgr.Start("p0", GitDir("tree0"), 10, 10, allowCommit: false,
                verifyBuild: false, backend: "007", backendEndpoint: server.BaseUrl, backendSlots: 1);
            await WaitUntil(() => first.SlotIndex != null);
            // Then the rest, while the slot is held: each takes its ticket and waits.
            var jobs = new List<AgentJob> { first };
            for (int i = 1; i < 4; i++)
                jobs.Add(mgr.Start("p" + i, GitDir("tree" + i), 10, 10, allowCommit: false,
                    verifyBuild: false, backend: "007", backendEndpoint: server.BaseUrl, backendSlots: 1));
            await WaitUntil(() => jobs.Skip(1).All(j => j.WaitingFor != null));
            gate.SetResult();
            foreach (var j in jobs) await WaitForDone(j);
            Assert.Equal(4, server.Bodies.Count);
            for (int i = 0; i < 4; i++)
                Assert.Contains("\"p" + i + "\"", server.Bodies.ElementAt(i));
        }
    }
}
