// File: AgentJobManager.Slots.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Per-backend slot acquisition (part 2). A job on a named backend first takes
// the working-directory lock, then a backend slot. Order is always
// directory -> slot, and release is slot first, then directory, at the very
// end of the job. "default" keeps the single legacy lock with no directory
// lock. A job waiting on a directory holds neither a slot nor a slot ticket,
// so it never blocks jobs behind it.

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

        /// <summary>Acquire directory then slot (named backend) or the single
        /// legacy lock (default). Returns both handles.</summary>
        private async Task<(MachineJobSlot slot, MachineJobSlot? dirLock)> AcquireLocksAsync(AgentJob job)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.Cts.Token, _shutdownCts.Token);
            if (IsDefaultBackend(job.Backend))
                return (await AcquireMachineSlotAsync(job).ConfigureAwait(false), null);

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
