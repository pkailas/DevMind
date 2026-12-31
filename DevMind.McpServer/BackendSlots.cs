// File: BackendSlots.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Per-backend concurrent job slots (part 2 of the named-backends work). A backend
// with "slots": N owns N lock files (job-slot.<name>.<i>.lock) in the directory
// of SlotLockPath and ONE ticket queue (on the first slot file). Only the waiter
// whose ticket sorts first may try the slot files, taking the first free one, so
// cross-process FIFO holds while up to N jobs run at once on that backend.
// "default" keeps the single legacy file (job-slot.lock) and its ticket folder.

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DevMind.McpServer
{
    internal static class BackendSlots
    {
        /// <summary>Lock file for backend slot <paramref name="index"/> (0-based).</summary>
        internal static string SlotLockPathFor(string basePath, string backend, int index)
        {
            if (string.Equals(backend, "default", StringComparison.OrdinalIgnoreCase))
                return basePath;
            string dir = Path.GetDirectoryName(basePath) ?? "";
            string safe = Uri.EscapeDataString(backend.ToLowerInvariant());
            return Path.Combine(dir, $"job-slot.{safe}.{index}.lock");
        }

        /// <summary>Ticket queue anchor: the first slot file (its ".tickets" folder).</summary>
        internal static string TicketAnchor(string basePath, string backend) =>
            SlotLockPathFor(basePath, backend, 0);

        /// <summary>Directory-lock file for a working-dir key (SHA-256 hex of the
        /// normalised key), beside the slot locks.</summary>
        internal static string DirectoryLockPath(string basePath, string key)
        {
            string dir = Path.GetDirectoryName(basePath) ?? "";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key.ToLowerInvariant()));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2"));
            return Path.Combine(dir, $"job-slot.dir.{sb}.lock");
        }

        /// <summary>Nearest ancestor of <paramref name="workingDir"/> containing a
        /// .git directory or .git file (worktrees keep their own key), else the
        /// full path. Normalised, case-insensitive.</summary>
        internal static string DirectoryKey(string workingDir)
        {
            try
            {
                string dir = Path.GetFullPath(workingDir);
                while (true)
                {
                    string gitDir = Path.Combine(dir, ".git");
                    if (Directory.Exists(gitDir) || File.Exists(gitDir))
                        return NormalizeKey(dir);
                    string? parent = Path.GetDirectoryName(dir);
                    if (parent == null || string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase))
                        return NormalizeKey(workingDir);
                    dir = parent;
                }
            }
            catch { return NormalizeKey(workingDir); }
        }

        private static string NormalizeKey(string path) =>
            Path.GetFullPath(path).TrimEnd('\\', '/').ToLowerInvariant();
    }
}
