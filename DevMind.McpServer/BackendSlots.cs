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
using System.Runtime.InteropServices;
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
        /// full path. Normalised, case-insensitive. The real (junction-free) path
        /// is resolved first, so C:\link\repo and C:\real\repo share one key.</summary>
        internal static string DirectoryKey(string workingDir)
        {
            try
            {
                string dir = ResolveFinalPath(workingDir) ?? Path.GetFullPath(workingDir);
                string start = dir;
                while (true)
                {
                    string gitDir = Path.Combine(dir, ".git");
                    if (Directory.Exists(gitDir) || File.Exists(gitDir))
                        return NormalizeKey(dir);
                    string? parent = Path.GetDirectoryName(dir);
                    if (parent == null || string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase))
                        return NormalizeKey(start);
                    dir = parent;
                }
            }
            catch { return NormalizeKey(workingDir); }
        }

        private static string NormalizeKey(string path) =>
            Path.GetFullPath(path).TrimEnd('\\', '/').ToLowerInvariant();

        /// <summary>
        /// The real (junction-free) path of an existing directory, or null when it
        /// cannot be resolved (missing, network error, non-Windows). Never throws.
        /// Resolves the directory itself and every ancestor through one handle:
        /// CreateFileW with FILE_FLAG_BACKUP_SEMANTICS (no access rights, share
        /// all) + GetFinalPathNameByHandleW (VOLUME_NAME_DOS), stripping the
        /// \\?\ and \\?\UNC\ prefixes.
        /// </summary>
        private static string? ResolveFinalPath(string path)
        {
            try
            {
                IntPtr handle = CreateFileW(path, 0, 0x7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
                if (handle == new IntPtr(-1)) return null;
                try
                {
                    int len = GetFinalPathNameByHandleW(handle, null, 0, 0);
                    if (len <= 0) return null;
                    var buf = new char[len];
                    int got = GetFinalPathNameByHandleW(handle, buf, len, 0);
                    if (got <= 0) return null;
                    string result = new string(buf, 0, got);
                    if (result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                        result = @"\\" + result.Substring(8);
                    else if (result.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                        result = result.Substring(4);
                    return result;
                }
                finally { CloseHandle(handle); }
            }
            catch { return null; }
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int GetFinalPathNameByHandleW(IntPtr hFile, char[]? lpszFilePath, int cchFilePath, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}
