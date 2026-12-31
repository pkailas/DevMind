// File: BackendSlotsTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Concurrent job slots per backend. Real AgentJobManager + AgentTaskTools against
// gated ScriptedLlmServer stubs, private lock/tasks dirs, serial collection.
// Each test proves a matrix row by observing Running/Queued state, SlotIndex,
// waiting_for, and stub request counts — never a fixed sleep as proof.

using System.Diagnostics;
using System.Text.Json;
using DevMind.McpServer;
using Xunit;

namespace DevMind.McpServer.Tests
{
    [Collection(ProcessEnvironmentCollection.Name)]
    public sealed class BackendSlotsTests : IDisposable
    {
        private readonly string _root;
        private readonly string _tasksDir;
        private readonly string _lockDir;
        private readonly string _globalDir;
        private readonly string? _priorTasksDir;
        private readonly string? _priorGlobalDir;
        private readonly string? _priorEndpoint;
        private readonly string? _priorApiKey;

        public BackendSlotsTests()
        {
            _root = Path.Combine(Path.GetTempPath(), $"devmind_slots_{Guid.NewGuid():N}");
            _tasksDir = Path.Combine(_root, "tasks");
            _lockDir = Path.Combine(_root, "slots");
            _globalDir = Path.Combine(_root, "global");
            Directory.CreateDirectory(_globalDir);
            Directory.CreateDirectory(_tasksDir);
            Directory.CreateDirectory(_lockDir);
            _priorTasksDir = Environment.GetEnvironmentVariable("DEVMIND_TASKS_DIR");
            _priorGlobalDir = Environment.GetEnvironmentVariable("DEVMIND_GLOBAL_DIR");
            _priorEndpoint = Environment.GetEnvironmentVariable("DEVMIND_ENDPOINT");
            _priorApiKey = Environment.GetEnvironmentVariable("DEVMIND_API_KEY");
            Environment.SetEnvironmentVariable("DEVMIND_TASKS_DIR", _tasksDir);
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _globalDir);
            Environment.SetEnvironmentVariable("DEVMIND_API_KEY", null);
            Environment.SetEnvironmentVariable("DEVMIND_SERVER_TYPE", "llama");
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DEVMIND_TASKS_DIR", _priorTasksDir);
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", _priorGlobalDir);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", _priorEndpoint);
            Environment.SetEnvironmentVariable("DEVMIND_API_KEY", _priorApiKey);
            // Remove junctions first: Directory.Delete on a junction deletes the
            // target through the link, so never let the recursive delete see one.
            foreach (string link in _junctions)
            {
                try { Directory.Delete(link, recursive: false); } catch { /* already gone */ }
            }
            try { Directory.Delete(_root, recursive: true); } catch { }
        }

        private readonly List<string> _junctions = new();

        /// <summary>Create a junction (no admin needed) from <paramref name="link"/>
        /// to <paramref name="target"/> and remember it for Dispose cleanup.</summary>
        private void MakeJunction(string link, string target)
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            })!.WaitForExit();
            Assert.True(Directory.Exists(link), $"junction not created: {link}");
            _junctions.Add(link);
        }

        private string WorkDir(string name)
        {
            string d = Path.Combine(_root, name);
            Directory.CreateDirectory(d);
            return d;
        }

        private string GitDir(string name)
        {
            string d = WorkDir(name);
            Directory.CreateDirectory(Path.Combine(d, ".git"));
            return d;
        }

        private AgentJobManager NewManager()
        {
            var mgr = new AgentJobManager
            {
                SlotLockPath = Path.Combine(_lockDir, "base.lock"),
                SlotPollInterval = TimeSpan.FromMilliseconds(50),
            };
            return mgr;
        }

        private void WriteConfig(string json) =>
            File.WriteAllText(Path.Combine(_globalDir, "devmind.json"), json);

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

        private static Task WaitForTerminal(AgentJob job) =>
            WaitUntil(() => job.State is not (AgentJobState.Queued or AgentJobState.Running));

        private async Task<AgentJob> WaitForDone(AgentJob job, int timeoutMs = 20000)
        {
            await WaitUntil(() => job.State is not (AgentJobState.Queued or AgentJobState.Running), timeoutMs);
            Assert.Equal(AgentJobState.Done, job.State);
            return job;
        }

        private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

        private string ConfigWithSlots(string serverUrl, int slots) =>
            "{ \"backends\": { \"007\": { \"endpoint\": \"" + serverUrl + "\", \"slots\": " + slots +
            " } }, \"defaultBackend\": \"007\" }";

        // ── pure helpers ──────────────────────────────────────────────────────

        [Fact]
        public void SlotLockPathFor_DefaultKeepsLegacyPath()
        {
            Assert.Equal("C:\\locks\\base.lock", BackendSlots.SlotLockPathFor("C:\\locks\\base.lock", "default", 0));
            Assert.Equal("C:\\locks\\base.lock", BackendSlots.SlotLockPathFor("C:\\locks\\base.lock", "default", 3));
        }

        [Fact]
        public void SlotLockPathFor_NamedBackend_UsesEscapedLowerName()
        {
            string p = BackendSlots.SlotLockPathFor("C:\\locks\\base.lock", "007", 2);
            Assert.EndsWith("job-slot.007.2.lock", p);
            Assert.NotEqual(BackendSlots.SlotLockPathFor("C:\\locks\\base.lock", "STRATA", 0),
                BackendSlots.SlotLockPathFor("C:\\locks\\base.lock", "strata ", 0));
            Assert.Equal("job-slot.%20.0.lock", Path.GetFileName(
                BackendSlots.SlotLockPathFor("C:\\locks\\base.lock", " ", 0)));
        }

        [Fact]
        public void DirectoryKey_FindsNearestGitAncestor()
        {
            string repo = GitDir("repo");
            string sub = Path.Combine(repo, "sub");
            Directory.CreateDirectory(sub);
            Assert.Equal(BackendSlots.DirectoryKey(repo), BackendSlots.DirectoryKey(sub));
            string plain = WorkDir("plain");
            string plain2 = WorkDir("plain2");
            Assert.Equal(Path.GetFullPath(plain).ToLowerInvariant(), BackendSlots.DirectoryKey(plain));
            Assert.NotEqual(BackendSlots.DirectoryKey(plain), BackendSlots.DirectoryKey(plain2));
        }

        [Fact]
        public void DirectoryKey_JunctionToRepo_SharesKeyWithRealPath()
        {
            string repo = GitDir("real_repo");
            string link = Path.Combine(_root, "link_repo");
            MakeJunction(link, repo);
            Assert.Equal(BackendSlots.DirectoryKey(repo), BackendSlots.DirectoryKey(link));
            Assert.Equal(BackendSlots.DirectoryKey(repo), BackendSlots.DirectoryKey(Path.Combine(link, ".git")));
        }

        [Fact]
        public void DirectoryKey_FolderBelowJunctionedParent_SharesKeyWithRealPath()
        {
            string realParent = GitDir("real_parent");
            string realSub = Path.Combine(realParent, "sub");
            Directory.CreateDirectory(realSub);
            string linkParent = Path.Combine(_root, "link_parent");
            MakeJunction(linkParent, realParent);
            string linkSub = Path.Combine(linkParent, "sub");
            Assert.Equal(BackendSlots.DirectoryKey(realParent), BackendSlots.DirectoryKey(linkSub));
            Assert.Equal(BackendSlots.DirectoryKey(realSub), BackendSlots.DirectoryKey(linkSub));
            // A plain (no-.git) folder below a junctioned parent keys by the real path.
            string plainReal = WorkDir("plain_real");
            string plainLink = Path.Combine(_root, "plain_link");
            MakeJunction(plainLink, plainReal);
            Assert.Equal(BackendSlots.DirectoryKey(plainReal), BackendSlots.DirectoryKey(plainLink));
        }

        [Fact]
        public void DirectoryKey_MissingDirectory_ReturnsKeyWithoutThrowing()
        {
            string missing = Path.Combine(_root, "missing_repo");
            string key = BackendSlots.DirectoryKey(missing); // must not throw
            Assert.Equal(Path.GetFullPath(missing).TrimEnd('\\', '/').ToLowerInvariant(), key);
            string missingSub = Path.Combine(missing, "sub");
            Assert.Equal(Path.GetFullPath(missingSub).TrimEnd('\\', '/').ToLowerInvariant(),
                BackendSlots.DirectoryKey(missingSub));
        }

        [Fact]
        public void DirectoryKey_SeparateWorktrees_StillDiffer()
        {
            string repo1 = GitDir("repo1");
            string repo2 = GitDir("repo2");
            string link1 = Path.Combine(_root, "link1");
            MakeJunction(link1, repo1);
            Assert.NotEqual(BackendSlots.DirectoryKey(repo1), BackendSlots.DirectoryKey(repo2));
            Assert.NotEqual(BackendSlots.DirectoryKey(link1), BackendSlots.DirectoryKey(repo2));
        }

        [Fact]
        public void DirectoryKey_WorktreeGitFile_IsItsOwnKey()
        {
            string repo = GitDir("repo");
            string wt = Path.Combine(_root, "wt");
            Directory.CreateDirectory(wt);
            File.WriteAllText(Path.Combine(wt, ".git"), "gitdir: ../repo/.git");
            Assert.NotEqual(BackendSlots.DirectoryKey(repo), BackendSlots.DirectoryKey(wt));
        }

        // ── matrix: slots 4, four trees ──────────────────────────────────────

        [Fact]
        public async Task FourJobsOnSlots4_DifferentTrees_AllRunAtOnce()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1, 2, 3, 4);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 4));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);

            var jobs = new List<AgentJob>();
            for (int i = 0; i < 4; i++)
            {
                string json = await tools.TaskStart("p", GitDir("tree" + i), backend: "007");
                jobs.Add(mgr.List().First(j => j.Id == Parse(json).GetProperty("job_id").GetString()));
            }

            await WaitUntil(() => jobs.All(j => j.State == AgentJobState.Running));
            Assert.Equal(4, jobs.Select(j => j.SlotIndex).Distinct().Count());
            Assert.Equal(new[] { 0, 1, 2, 3 }, jobs.Select(j => j.SlotIndex!.Value).OrderBy(x => x).ToArray());

            gate.SetResult();
            foreach (var j in jobs) await WaitForDone(j);
        }

        // ── matrix: fifth job queues ─────────────────────────────────────────

        [Fact]
        public async Task FifthJobOnSlots4_QueuesMachineSlotHeld()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1, 2, 3, 4);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 4));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);
            var jobs = new List<AgentJob>();
            for (int i = 0; i < 4; i++)
            {
                await tools.TaskStart("p", GitDir("t" + i), backend: "007");
                jobs.Add(mgr.List().First());
            }
            await WaitUntil(() => jobs.All(j => j.State == AgentJobState.Running));

            await tools.TaskStart("p", GitDir("t5"), backend: "007");
            var fifth = mgr.List().First();
            await WaitUntil(() => fifth.WaitingFor != null);
            Assert.Equal(AgentJobState.Queued, fifth.State);
            Assert.Equal("machine_slot_held", fifth.WaitingFor!.Reason);
            Assert.Null(fifth.SlotIndex);

            gate.SetResult();
            foreach (var j in jobs.Concat(new[] { fifth })) await WaitForDone(j);
            Assert.NotNull(fifth.SlotIndex);
        }

        // ── matrix: same tree blocks, other tree starts ──────────────────────

        [Fact]
        public async Task SameTreeSecondJob_WaitsWorkingDirBusy_OtherTreeStarts()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);

            string tree = GitDir("shared");
            await tools.TaskStart("p", tree, backend: "007");
            var first = mgr.List().First();
            await WaitUntil(() => first.State == AgentJobState.Running);

            await tools.TaskStart("p", tree, backend: "007");
            var second = mgr.List().First();
            await WaitUntil(() => second.WaitingFor != null);
            Assert.Equal("working_dir_busy", second.WaitingFor!.Reason);
            Assert.Equal(AgentJobState.Queued, second.State);
            Assert.Null(second.SlotIndex);
            Assert.Contains("waiting for the working directory", second.GetTail());

            await tools.TaskStart("p", GitDir("other"), backend: "007");
            var third = mgr.List().First();
            // SlotIndex is set only on entering Running — the job may finish
            // (post 2 is ungated) before a poll sees Running, so wait on it.
            await WaitUntil(() => third.SlotIndex != null);
            Assert.Equal(AgentJobState.Queued, second.State);

            gate.SetResult();
            await WaitForDone(first);
            await WaitForDone(third);
            await WaitForDone(second);
        }

        // ── matrix: worktrees do not block ───────────────────────────────────

        [Fact]
        public async Task TwoJobsSameRepoDifferentWorktrees_BothRun()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1, 2);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);

            string repo = GitDir("repo");
            string wt = Path.Combine(_root, "wt");
            Directory.CreateDirectory(wt);
            File.WriteAllText(Path.Combine(wt, ".git"), "gitdir: ../repo/.git");

            await tools.TaskStart("p", repo, backend: "007");
            await tools.TaskStart("p", wt, backend: "007");
            var jobs = mgr.List();
            await WaitUntil(() => jobs.All(j => j.State == AgentJobState.Running));
            gate.SetResult();
            foreach (var j in jobs) await WaitForDone(j);
        }

        // ── matrix: separate backends run together ────────────────────────────

        [Fact]
        public async Task JobsOnDifferentBackends_DifferentTrees_RunTogether()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var s1 = GatedServer(gate.Task, 1);
            using var s2 = GatedServer(gate.Task, 1);
            WriteConfig("{ \"backends\": { \"007\": { \"endpoint\": \"" + s1.BaseUrl +
                "\", \"slots\": 1 }, \"strata\": { \"endpoint\": \"" + s2.BaseUrl +
                "\", \"slots\": 1 } }, \"defaultBackend\": \"007\" }");
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);

            await tools.TaskStart("p", GitDir("a"), backend: "007");
            await tools.TaskStart("p", GitDir("b"), backend: "strata");
            var jobs = mgr.List();
            await WaitUntil(() => jobs.All(j => j.SlotIndex != null));
            gate.SetResult();
            foreach (var j in jobs) await WaitForDone(j);
        }

        // ── matrix: directory lock shared across backends ────────────────────

        [Fact]
        public async Task JobsOnDifferentBackends_SameTree_SecondWaits()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var s1 = GatedServer(gate.Task, 1);
            using var s2 = GatedServer(gate.Task, 1);
            WriteConfig("{ \"backends\": { \"007\": { \"endpoint\": \"" + s1.BaseUrl +
                "\", \"slots\": 2 }, \"strata\": { \"endpoint\": \"" + s2.BaseUrl +
                "\", \"slots\": 2 } }, \"defaultBackend\": \"007\" }");
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);

            string tree = GitDir("shared");
            await tools.TaskStart("p", tree, backend: "007");
            var first = mgr.List().First();
            await WaitUntil(() => first.SlotIndex != null);
            await tools.TaskStart("p", tree, backend: "strata");
            var second = mgr.List().First();
            await WaitUntil(() => second.WaitingFor != null);
            Assert.Equal("working_dir_busy", second.WaitingFor!.Reason);
            gate.SetResult();
            await WaitForDone(first);
            await WaitForDone(second);
        }

        // ── matrix: cancel a directory waiter ────────────────────────────────

        [Fact]
        public async Task CancelDirectoryWaiter_ReleasesAndNextProceeds()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);

            string tree = GitDir("shared");
            await tools.TaskStart("p", tree, backend: "007");
            var first = mgr.List().First();
            await WaitUntil(() => first.State == AgentJobState.Running);
            await tools.TaskStart("p", tree, backend: "007");
            var second = mgr.List().First();
            await WaitUntil(() => second.WaitingFor != null);

            await tools.TaskCancel(second.Id);
            Assert.Equal(AgentJobState.Cancelled, second.State);
            Assert.Null(second.WaitingFor);

            await tools.TaskStart("p", tree, backend: "007");
            var third = mgr.List().First();
            gate.SetResult();
            await WaitForDone(first);
            await WaitForDone(third);
        }

        // ── matrix: cancel a slot waiter ────────────────────────────────────

        [Fact]
        public async Task CancelSlotWaiter_ReleasesAndNextProceeds()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 1));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);

            await tools.TaskStart("p", GitDir("a"), backend: "007");
            var first = mgr.List().First();
            await WaitUntil(() => first.SlotIndex != null);
            await tools.TaskStart("p", GitDir("b"), backend: "007");
            var second = mgr.List().First();
            await WaitUntil(() => second.WaitingFor != null);
            Assert.Equal("machine_slot_held", second.WaitingFor!.Reason);

            await tools.TaskCancel(second.Id);
            Assert.Equal(AgentJobState.Cancelled, second.State);
            Assert.Null(second.WaitingFor);

            await tools.TaskStart("p", GitDir("c"), backend: "007");
            var third = mgr.List().First();
            gate.SetResult();
            await WaitForDone(first);
            await WaitForDone(third);
        }

        // ── matrix: no backends = legacy serial, no slot, no id_slot ────────

        [Fact]
        public async Task NoBackends_SerialAndSlotNullAndNoIdSlot()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1);
            Environment.SetEnvironmentVariable("DEVMIND_ENDPOINT", server.BaseUrl);
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);

            await tools.TaskStart("p", WorkDir("a"));
            var first = mgr.List().First();
            await WaitUntil(() => first.State == AgentJobState.Running);
            Assert.Null(first.SlotIndex);

            await tools.TaskStart("p", WorkDir("b"));
            var second = mgr.List().First();
            await WaitUntil(() => second.WaitingFor != null);
            Assert.Equal("machine_slot_held", second.WaitingFor!.Reason);
            Assert.Equal(AgentJobState.Queued, second.State);

            gate.SetResult();
            await WaitForDone(first);
            await WaitForDone(second);
            Assert.Null(second.SlotIndex);
        }

        // ── visibility: status/list carry slot ────────────────────────────────

        [Fact]
        public async Task StatusAndList_CarrySlot()
        {
            using var server = GatedServer(Task.CompletedTask);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);

            string json = await tools.TaskStart("p", GitDir("v"), backend: "007");
            var job = mgr.List().First();
            await WaitForDone(job);

            var status = Parse(await tools.TaskStatus(job.Id));
            Assert.Equal(0, status.GetProperty("slot").GetInt32());
            var list = Parse(await tools.TaskList());
            var entry = list.GetProperty("jobs").EnumerateArray().First(e =>
                e.GetProperty("job_id").GetString() == job.Id);
            Assert.Equal(0, entry.GetProperty("slot").GetInt32());
        }

        // ── slots lowered while running ──────────────────────────────────────

        [Fact]
        public async Task SlotsLowered_RunningJobsFinish_NewJobsUseLowerRange()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = GatedServer(gate.Task, 1, 2);
            WriteConfig(ConfigWithSlots(server.BaseUrl, 2));
            using var mgr = NewManager();
            var tools = new AgentTaskTools(mgr);

            await tools.TaskStart("p", GitDir("a"), backend: "007");
            await tools.TaskStart("p", GitDir("b"), backend: "007");
            var jobs = mgr.List();
            await WaitUntil(() => jobs.All(j => j.State == AgentJobState.Running));

            WriteConfig(ConfigWithSlots(server.BaseUrl, 1));
            await tools.TaskStart("p", GitDir("c"), backend: "007");
            var third = mgr.List().First();
            Assert.Equal(1, third.BackendSlots);
            gate.SetResult();
            foreach (var j in jobs.Concat(new[] { third })) await WaitForDone(j);
        }
    }
}
