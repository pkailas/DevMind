// File: TuiNewFileEncodingTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-79 on the TUI skin's host: a NEW PowerShell script (.ps1/.psm1/.psd1) is written UTF-8 WITH a
// BOM — Windows PowerShell 5.1 reads a BOM-less script as ANSI, so an em dash inside a "..." string
// breaks the parse ("The string is missing the terminator"). Every other extension stays BOM-less
// (H-22), and an EXISTING file keeps whatever it had: an existing BOM-less .ps1 that is overwritten,
// appended to or patched stays BOM-less.
//
// TuiAgenticHost is the interactive skin's IAgenticHost; it shares TextFileFormat.WriteNew /
// WritePreserving with the headless host, and the headless tests
// (TextFileFormatPowerShellBomTests) prove the rule at that choke point. These tests pin the TUI's
// own call sites (its create/append/overwrite/patch paths are separate code), so a TUI-side
// regression — a new file written with File.WriteAllText's default, say — shows up here.
//
// Threading: same as TuiMergeConflictTests — with no running Terminal.Gui application the host
// writes transcript spans straight into the editor document, which only its creating thread may
// touch, so each case runs on one dedicated thread with a single-threaded SynchronizationContext.

using System.Collections.Concurrent;
using System.Text;
using Xunit;

namespace DevMind.TUI.Tests
{
    public sealed class TuiNewFileEncodingTests : IDisposable
    {
        private static readonly byte[] Bom = { 0xEF, 0xBB, 0xBF };
        private readonly string _dir;

        public TuiNewFileEncodingTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_tui_enc_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private string PathOf(string name) => Path.Combine(_dir, name);

        private static bool HasBom(string path)
        {
            byte[] b = File.ReadAllBytes(path);
            return b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;
        }

        private static string Text(string path) => new UTF8Encoding(false).GetString(File.ReadAllBytes(path)).TrimStart('\uFEFF');

        /// <summary>An existing file written as raw bytes, BOM as requested.</summary>
        private string WriteBytes(string name, string text, bool bom)
        {
            string path = PathOf(name);
            byte[] body = new UTF8Encoding(false).GetBytes(text);
            File.WriteAllBytes(path, bom ? Bom.Concat(body).ToArray() : body);
            return path;
        }

        // ── create_file: a new PowerShell script gets a BOM ────────────────────

        [Theory]
        [InlineData("new-script.ps1")]
        [InlineData("New-Module.PSM1")]
        [InlineData("New-Manifest.Psd1")]
        public Task CreateNewFile_PowerShellScript_GetsBom(string name) => SingleThread.Run(async () =>
        {
            IAgenticHost host = new TuiAgenticHost(_dir, new Terminal.Gui.Editor.Editor());

            Assert.NotNull(await host.SaveFileAsync(PathOf(name), "Write-Host 'ok'\n", fromToolCall: true));

            Assert.True(HasBom(PathOf(name)), $"the TUI host wrote a new {Path.GetExtension(name)} without a BOM (H-79)");
            Assert.Equal("Write-Host 'ok'\n", Text(PathOf(name)).Replace("\r\n", "\n"));
        });

        [Theory]
        [InlineData("COMMIT_MSG.txt", "fix: subject\n")]
        [InlineData("New.cs", "class New { }\n")]
        [InlineData("deploy.sh", "echo hi\n")]
        [InlineData("run.cmd", "echo hi\r\n")]
        [InlineData("run.bat", "echo hi\r\n")]
        public Task CreateNewFile_NonPowerShell_GetsNoBom_PerH22(string name, string content) => SingleThread.Run(async () =>
        {
            IAgenticHost host = new TuiAgenticHost(_dir, new Terminal.Gui.Editor.Editor());

            Assert.NotNull(await host.SaveFileAsync(PathOf(name), content, fromToolCall: true));

            Assert.False(HasBom(PathOf(name)), $"the TUI host put a BOM on a new {Path.GetExtension(name)} (H-22)");
        });

        // ── append_file creating the file ──────────────────────────────────────

        [Fact]
        public Task AppendFile_CreatingNewPs1_GetsBom() => SingleThread.Run(async () =>
        {
            IAgenticHost host = new TuiAgenticHost(_dir, new Terminal.Gui.Editor.Editor());

            Assert.NotNull(await host.AppendFileAsync(PathOf("appended.ps1"), "$a = 1\n"));

            Assert.True(HasBom(PathOf("appended.ps1")), "append_file created a new .ps1 without a BOM (H-79)");
            Assert.Equal("$a = 1\n", Text(PathOf("appended.ps1")).Replace("\r\n", "\n"));
        });

        [Fact]
        public Task AppendFile_CreatingNewTxt_GetsNoBom_PerH22() => SingleThread.Run(async () =>
        {
            IAgenticHost host = new TuiAgenticHost(_dir, new Terminal.Gui.Editor.Editor());

            Assert.NotNull(await host.AppendFileAsync(PathOf("appended.txt"), "one\n"));

            Assert.False(HasBom(PathOf("appended.txt")), "append_file put a BOM on a new .txt (H-22)");
        });

        // ── Rule 2: an EXISTING BOM-less .ps1 is never "fixed up" by an edit ───

        [Fact]
        public Task Overwrite_ExistingNoBomPs1_StaysNoBom() => SingleThread.Run(async () =>
        {
            string path = WriteBytes("Plain.ps1", "$a = 1\n", bom: false);
            IAgenticHost host = new TuiAgenticHost(_dir, new Terminal.Gui.Editor.Editor());
            await host.LoadFileContentAsync(path, forceFullRead: true);

            Assert.NotNull(await host.SaveFileAsync(path, "$a = 2\n", fromToolCall: true));

            Assert.False(HasBom(path), "an overwrite added a BOM to an existing BOM-less .ps1 (rule 2)");
            Assert.Equal("$a = 2\n", Text(path));
        });

        [Fact]
        public Task Append_ExistingNoBomPs1_StaysNoBom() => SingleThread.Run(async () =>
        {
            string path = WriteBytes("Plain.ps1", "$a = 1\n", bom: false);
            IAgenticHost host = new TuiAgenticHost(_dir, new Terminal.Gui.Editor.Editor());
            await host.LoadFileContentAsync(path, forceFullRead: true);

            Assert.NotNull(await host.AppendFileAsync(path, "$b = 2\n"));

            Assert.False(HasBom(path), "an append added a BOM to an existing BOM-less .ps1 (rule 2)");
            Assert.Equal("$a = 1\n$b = 2\n", Text(path));
        });

        [Fact]
        public Task Patch_ExistingNoBomPs1_StaysNoBom() => SingleThread.Run(async () =>
        {
            string path = WriteBytes("Plain.ps1", "$a = 1\n", bom: false);
            IAgenticHost host = new TuiAgenticHost(_dir, new Terminal.Gui.Editor.Editor());
            await host.LoadFileContentAsync(path, forceFullRead: true);

            var (resolved, why) = await host.ResolvePatchAsync($"PATCH {path}\nFIND:\n$a = 1\nREPLACE:\n$a = 2\nEND_PATCH", fromToolCall: true);
            Assert.True(resolved != null, why);
            Assert.NotNull(await host.ApplyResolvedPatchAsync(resolved!));

            Assert.False(HasBom(path), "a patch added a BOM to an existing BOM-less .ps1 (rule 2)");
            Assert.Equal("$a = 2\n", Text(path));
        });

        // ── An EXISTING BOM'd .ps1 keeps its BOM (job-1676 half of the matrix) ─────

        [Fact]
        public Task Overwrite_ExistingBomPs1_KeepsBom() => SingleThread.Run(async () =>
        {
            string path = WriteBytes("Setup.ps1", "# old\r\n", bom: true);
            IAgenticHost host = new TuiAgenticHost(_dir, new Terminal.Gui.Editor.Editor());
            await host.LoadFileContentAsync(path, forceFullRead: true);

            Assert.NotNull(await host.SaveFileAsync(path, "# new\n", fromToolCall: true));

            Assert.True(HasBom(path), "the TUI host stripped the BOM from an existing .ps1");
            Assert.Equal("# new\r\n", Text(path));
        });

        [Fact]
        public Task Append_ExistingBomPs1_KeepsBom() => SingleThread.Run(async () =>
        {
            string path = WriteBytes("Tasks.ps1", "$a = 1\r\n", bom: true);
            IAgenticHost host = new TuiAgenticHost(_dir, new Terminal.Gui.Editor.Editor());
            await host.LoadFileContentAsync(path, forceFullRead: true);

            Assert.NotNull(await host.AppendFileAsync(path, "$b = 2\n"));

            Assert.True(HasBom(path), "append stripped the BOM from an existing .ps1");
            Assert.Equal("$a = 1\r\n$b = 2\r\n", Text(path));
        });

        [Fact]
        public Task Patch_ExistingBomPs1_KeepsBom() => SingleThread.Run(async () =>
        {
            string path = WriteBytes("Install.ps1", "$x = 1\r\n", bom: true);
            IAgenticHost host = new TuiAgenticHost(_dir, new Terminal.Gui.Editor.Editor());
            await host.LoadFileContentAsync(path, forceFullRead: true);

            var (resolved, why) = await host.ResolvePatchAsync($"PATCH {path}\nFIND:\n$x = 1\nREPLACE:\n$x = 2\nEND_PATCH", fromToolCall: true);
            Assert.True(resolved != null, why);
            Assert.NotNull(await host.ApplyResolvedPatchAsync(resolved!));

            Assert.True(HasBom(path), "patch stripped the BOM from an existing .ps1");
            Assert.Equal("$x = 2\r\n", Text(path));
        });

        // A new .ps1 in a CRLF neighbourhood keeps the repo's line ending (H-30 unchanged by H-79).
        [Fact]
        public Task CreateNewFile_Ps1_KeepsRepoLineEnding_PerH30() => SingleThread.Run(async () =>
        {
            File.WriteAllText(PathOf("neighbour.ps1"), "$x = 1\r\n$y = 2\r\n", new UTF8Encoding(true));

            IAgenticHost host = new TuiAgenticHost(_dir, new Terminal.Gui.Editor.Editor());
            Assert.NotNull(await host.SaveFileAsync(PathOf("created.ps1"), "a\nb\n", fromToolCall: true));

            string text = Text(PathOf("created.ps1"));
            Assert.True(HasBom(PathOf("created.ps1")), "a new .ps1 has no BOM (H-79)");
            Assert.Equal("a\r\nb\r\n", text);   // the neighbour's CRLF won, as H-30 dictates
        });

        /// <summary>Runs an async body to completion on one dedicated thread.</summary>
        private sealed class SingleThread : SynchronizationContext
        {
            private readonly BlockingCollection<(SendOrPostCallback, object?)> _queue = new();

            public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

            public static Task Run(Func<Task> body)
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var thread = new Thread(() =>
                {
                    var ctx = new SingleThread();
                    SetSynchronizationContext(ctx);
                    Task task;
                    try { task = body(); }
                    catch (Exception ex) { done.SetException(ex); return; }
                    task.ContinueWith(_ => ctx._queue.CompleteAdding(), TaskScheduler.Default);
                    foreach (var (d, state) in ctx._queue.GetConsumingEnumerable()) d(state);
                    if (task.IsFaulted) done.SetException(task.Exception!.InnerExceptions);
                    else if (task.IsCanceled) done.SetCanceled();
                    else done.SetResult();
                });
                thread.IsBackground = true;
                thread.Start();
                return done.Task;
            }
        }
    }
}
