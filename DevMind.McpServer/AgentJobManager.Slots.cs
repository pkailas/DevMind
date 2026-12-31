// File: AgentJobManager.Slots.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Per-backend slot acquisition (part 2). A job on a named backend first takes
// the working-directory lock, then a backend slot (directory -> slot). A
// "default" job takes the single legacy slot FIRST, then the working-directory
// lock (slot -> directory): the two orders are deliberately different, and
// both release slot first, then directory, at the very end of the job.
//
// Why the two orders cannot deadlock. The only locks are the legacy slot,
// per-backend slot files, and per-directory locks. A named job holding a
// directory waits only for its OWN backend's slots — it never waits for the
// legacy slot, and the legacy slot is held only by default jobs. A default
// job holding the legacy slot waits only for the directory lock — it never
// waits for a backend slot. So a cycle would need a named job waiting on a
// default job's slot while a default job waits on that named job's directory;
// the named job waits only on its own backend's slots, never on the legacy
// slot, so no such cycle exists. A default job waiting for the directory
// reports working_dir_busy (its legacy slot is held, but no other job can
// be waiting on a backend slot it holds — it holds none).
//
// On installs with no "backends" block every job is default and the
// directory lock is always free (the legacy slot serializes them first),
// so queue order is exactly today's. A job waiting on a directory holds
// neither a backend slot nor a slot ticket, so it never blocks jobs behind
// it; a default job waiting on the directory holds the legacy slot, which
// only other default jobs wait on.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace DevMind.McpServer
{
    internal sealed partial class AgentJobManager
    {
        /// <summary>Fresh slots for a continuation: re-read from config at
        /// continue time (default 1 when the backend is gone/unreadable).</summary>
        internal static int FreshBackendSlots(string backend)
        {
            try
            {
                var cfg = DevMind.TuiConfig.Load();
                if (cfg?.Backends != null && cfg.Backends.TryGetValue(backend, out var bc))
                    return Math.Clamp(bc.Slots, 1, 16);
            }
            catch { /* fall through */ }
            return 1;
        }

        internal static int SlotsForBackend(string backend, DevMind.TuiConfig config)
        {
            if (config?.Backends != null && config.Backends.TryGetValue(backend, out var bc))
                return Math.Clamp(bc.Slots, 1, 16);
            return 1;
        }

        internal static bool IsDefaultBackend(string backend) =>
            string.Equals(backend, "default", StringComparison.OrdinalIgnoreCase);

        private static JobSlotOwner OwnerFor(AgentJob job) => new JobSlotOwner
        {
            JobId = job.Id,
            Pid = Environment.ProcessId,
            ProcessStartUtc = JobProcess.OwnStartUtc,
            PromptSnippet = AgentJob.Snippet(job.Prompt, 120),
            WorkingDir = job.WorkingDirectory,
        };

        /// <summary>Publish a wait change and write the state file when it
        /// changes (same discipline as the legacy path).</summary>
        private void PublishWait(AgentJob job, JobSlotWait? wait, string? firstLine)
        {
            JobSlotWait? previous = job.WaitingFor;
            if (wait == null ? previous == null : wait.SameAs(previous)) return;
            job.WaitingFor = wait;
            if (wait == null) return;
            if (previous == null && firstLine != null)
                job.AppendTail(firstLine);
            lock (_lock)
            {
                if (job.State == AgentJobState.Queued) JobStateFiles.Write(job);
            }
        }

        private async Task<MachineJobSlot> AcquireDirectoryLockAsync(AgentJob job, CancellationToken ct)
        {
            string key = BackendSlots.DirectoryKey(job.WorkingDirectory);
            string path = BackendSlots.DirectoryLockPath(SlotLockPath, key);
            var owner = OwnerFor(job);
            return await MachineJobSlot.AcquireAsync(path, owner, job.QueuedAtUtc, SlotPollInterval,
                wait => PublishWait(job, wait, wait == null ? null :
                    $"\n[job] waiting for the working directory: {(wait.Reason == "working_dir_busy" ? "held by" : "queued behind")} {wait.JobId ?? "another job"} (pid {wait.Pid})\n"),
                ct).ConfigureAwait(false);
        }

        private async Task<MachineJobSlot> AcquireBackendSlotAsync(AgentJob job, CancellationToken ct)
        {
            int slots = Math.Clamp(job.BackendSlots, 1, 16);
            int preferred = job.PreferredSlot >= 0 && job.PreferredSlot < slots ? job.PreferredSlot : 0;
            var paths = new string[slots];
            for (int i = 0; i < slots; i++)
                paths[i] = BackendSlots.SlotLockPathFor(SlotLockPath, job.Backend, i);
            return await MachineJobSlot.AcquireMultiAsync(paths, preferred, OwnerFor(job),
                job.QueuedAtUtc, SlotPollInterval,
                wait => PublishWait(job, wait, wait == null ? null :
                    $"\n[job] waiting for the {job.Backend} job slot: {(wait.Reason == "machine_slot_held" ? "held by" : "queued behind")} {wait.JobId ?? "another job"} (pid {wait.Pid})\n"),
                ct).ConfigureAwait(false);
        }

        /// <summary>Acquire the locks for <paramref name="job"/>: directory then
        /// slot (named backend), or legacy slot then directory (default — see
        /// the header for why the orders cannot deadlock). On any failure the
        /// lock already taken is released before the exception propagates, so
        /// a cancelled waiter never leaks a lock. Returns both handles.</summary>
        private async Task<(MachineJobSlot slot, MachineJobSlot? dirLock)> AcquireLocksAsync(AgentJob job)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.Cts.Token, _shutdownCts.Token);
            if (IsDefaultBackend(job.Backend))
            {
                var slot = await AcquireMachineSlotAsync(job).ConfigureAwait(false);
                try
                {
                    var directoryLock = await AcquireDirectoryLockAsync(job, linked.Token).ConfigureAwait(false);
                    return (slot, directoryLock);
                }
                catch
                {
                    slot.Dispose();
                    throw;
                }
            }

            var dirLock = await AcquireDirectoryLockAsync(job, linked.Token).ConfigureAwait(false);
            try
            {
                var slot = await AcquireBackendSlotAsync(job, linked.Token).ConfigureAwait(false);
                return (slot, dirLock);
            }
            catch
            {
                dirLock.Dispose();
                throw;
            }
        }
    }
}
