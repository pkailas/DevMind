// File: TextFileFormatPowerShellBomTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-79: a NEW PowerShell script (.ps1 / .psm1 / .psd1, case-insensitive) is written UTF-8 WITH a
// BOM. Windows PowerShell 5.1 reads a BOM-less script as ANSI, so an em dash (E2 80 94) inside a
// "..." string decodes as "â€"" — the last byte is a curly quote, which PowerShell treats as a
// closing quote: "The string is missing the terminator", exit 1, the script never runs. Models
// write em dashes constantly, so every agent-written .ps1 with one in a string broke (2026-12-04).
//
// Every OTHER extension stays UTF-8 without BOM (H-22: a BOM'd commit-message file put U+FEFF at
// the start of the git subject), and EXISTING files keep whatever they had (job-1676): an existing
// BOM-less .ps1 that is overwritten, appended to or patched stays BOM-less.
//
// The tests drive the real BufferedAgenticHost (the headless jobs' host) and assert on the BYTES
// on disk; one of them runs the created script with powershell.exe, which is the defect's proof.

using System.Diagnostics;
using System.Text;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class TextFileFormatPowerShellBomTests : IDisposable
    {
        private static readonly byte[] Bom = { 0xEF, 0xBB, 0xBF };
        // The em dash as an escape, not a raw glyph: H-79 is precisely about this character
        // (U+2014, bytes E2 80 94), so the test data must not depend on how this source file is encoded.
        private const char EmDash = '\u2014';
        private readonly string _dir;

        /// <summary>The Windows PowerShell 5.1 executable, or null when this machine has none.
        /// The two end-to-end tests parse a script with it, so they skip when it is missing.
        /// Resolved statically: the skip attribute is built before the test class is constructed.</summary>
        public static readonly string? WindowsPowerShellPath = ResolveWindowsPowerShell();

        /// <summary>The UTF-8 code page id: the ANSI code page Windows reports when the
        /// "Beta: Use Unicode UTF-8 for worldwide language support" locale setting is on.</summary>
        public const int Utf8CodePage = 65001;

        /// <summary>
        /// The Windows ANSI code page (kernel32 GetACP) — the code page Windows PowerShell 5.1
        /// decodes a BOM-less script with. It is 65001 when the "Beta: Use Unicode UTF-8 for
        /// worldwide language support" setting is on, and then ANSI decoding IS UTF-8, so a
        /// BOM-less script with an em dash parses fine: the failure test has nothing to prove and
        /// skips. This machine: 1252 (Windows-1252). Resolved statically, like the PowerShell path,
        /// because the skip attribute is built before the test class is constructed.
        /// (System.Text.Encoding.Default is NOT usable here: in .NET Core it is always UTF-8, so it
        /// would report 65001 on a 1252 machine and skip the test everywhere.)
        /// </summary>
        public static readonly int WindowsAnsiCodePage = ResolveWindowsAnsiCodePage();

        private static string? ResolveWindowsPowerShell()
        {
            if (!OperatingSystem.IsWindows()) return null;
            string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                                    "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
            return File.Exists(p) ? p : null;
        }

        private static int ResolveWindowsAnsiCodePage()
        {
            if (!OperatingSystem.IsWindows()) return 0;
            try { return (int)NativeMethods.GetACP(); } catch { return 0; }
        }

        /// <summary>UINT GetACP() — kernel32.dll, per the Win32 docs (winnls.h).</summary>
        private static class NativeMethods
        {
            [System.Runtime.InteropServices.DllImport("kernel32.dll")]
            public static extern uint GetACP();
        }

        public TextFileFormatPowerShellBomTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_ps_bom_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        private static bool HasBom(string path)
        {
            byte[] b = File.ReadAllBytes(path);
            return b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;
        }

        private static string Text(string path) => new UTF8Encoding(false).GetString(File.ReadAllBytes(path)).TrimStart('\uFEFF');

        private string Path3(string name) => Path.Combine(_dir, name);

        /// <summary>An existing file written as raw bytes, BOM as requested.</summary>
        private string WriteBytes(string name, string text, bool bom)
        {
            string path = Path3(name);
            byte[] body = new UTF8Encoding(false).GetBytes(text);
            File.WriteAllBytes(path, bom ? Bom.Concat(body).ToArray() : body);
            return path;
        }

        private async Task<IAgenticHost> HostWithRead(params string[] names)
        {
            var host = new BufferedAgenticHost(_dir) { RestrictWritesToWorkingDirectory = true };
            IAgenticHost agenticHost = host;
            foreach (string n in names)
                await agenticHost.LoadFileContentAsync(n, forceFullRead: true);
            return agenticHost;
        }

        private static async Task Patch(IAgenticHost host, string file, string find, string replace)
        {
            var (resolved, why) = await host.ResolvePatchAsync($"PATCH {file}\nFIND:\n{find}\nREPLACE:\n{replace}\nEND_PATCH", fromToolCall: true);
            Assert.True(resolved != null, why);
            var (patched, why2) = await host.ApplyResolvedPatchAsync(resolved!);
            Assert.True(patched != null, why2);
        }

        /// <summary>
        /// Runs a script with the real Windows PowerShell 5.1, BOUNDED end to end: both streams are
        /// read concurrently while the process runs (an unbounded ReadToEndAsync followed by a timed
        /// WaitForExit hangs the test on a wedged powershell.exe, and the timed-out wait makes
        /// proc.ExitCode throw), the whole run is capped at <paramref name="timeoutMs"/>, and a
        /// timeout kills the process tree and fails with the output collected so far.
        /// </summary>
        private static async Task<(int ExitCode, string Stdout, string Stderr)> RunWindowsPowerShellBounded(
            string scriptPath, int timeoutMs = 30_000)
        {
            var psi = new ProcessStartInfo
            {
                FileName = WindowsPowerShellPath!,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true,
            };

            using var proc = Process.Start(psi)!;
            using var cts = new CancellationTokenSource(timeoutMs);
            // No token on the reads: they finish as soon as the process (or the killed tree) closes
            // the pipes, and they are only awaited after the bounded wait below.
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

            bool exited = true;
            try { await proc.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { exited = false; }

            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                // Kill closes the redirected pipes, so the reads finish; cap the collection as well.
                await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(5_000));
                Assert.Fail($"powershell.exe did not exit within {timeoutMs} ms — wedged on {scriptPath}; " +
                            $"the process tree was killed. stdout: {Tail(stdoutTask)} | stderr: {Tail(stderrTask)}");
                return (0, string.Empty, string.Empty);   // unreachable: Assert.Fail throws
            }

            return (proc.ExitCode, await stdoutTask, await stderrTask);
        }

        private static string Tail(Task<string> t) =>
            t.IsCompletedSuccessfully ? t.Result : "(no output collected)";

        // ── The rule, at the single place it lives ───────────────────────────────

        [Theory]
        [InlineData("helper.ps1", true)]
        [InlineData("module.psm1", true)]
        [InlineData("manifest.psd1", true)]
        [InlineData("UPPER.PS1", true)]              // the extension check is case-insensitive
        [InlineData("Sub.Dir.PSM1", true)]
        [InlineData("COMMIT_MSG.txt", false)]        // H-22's original symptom
        [InlineData("New.cs", false)]
        [InlineData("deploy.sh", false)]
        [InlineData("run.cmd", false)]
        [InlineData("run.bat", false)]
        [InlineData("notes.md", false)]
        [InlineData("data.json", false)]
        [InlineData("LICENSE", false)]               // no extension
        public void NewFileEncoding_OnlyPowerShellScriptsGetABom(string name, bool expectBom)
        {
            var enc = TextFileFormat.NewFileEncoding(Path3(name));
            Assert.Equal(expectBom, ((UTF8Encoding)enc).GetPreamble().Length > 0);
        }

        [Theory]
        [InlineData("new.ps1", true)]
        [InlineData("new.psm1", true)]
        [InlineData("new.psd1", true)]
        [InlineData("new.PS1", true)]
        [InlineData("COMMIT_MSG.txt", false)]
        [InlineData("New.cs", false)]
        [InlineData("new.sh", false)]
        [InlineData("new.cmd", false)]
        [InlineData("new.bat", false)]
        public void WriteNew_NewFile_BomOnlyForPowerShell(string name, bool expectBom)
        {
            // An isolated empty folder of its own fake repo: no .gitattributes and no neighbour
            // can influence the line ending (H-30), so only the encoding rule is under test.
            string repo = Path.Combine(_dir, "repo-" + Path.GetFileNameWithoutExtension(name));
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            Directory.CreateDirectory(Path.Combine(repo, "empty"));
            string path = Path.Combine(repo, "empty", name);

            TextFileFormat.WriteNew(path, "a\nb\n");

            Assert.Equal(expectBom, HasBom(path));
            Assert.Equal("a\nb\n", Text(path).Replace("\r\n", "\n"));   // content intact
        }

        // An explicitly passed encoding still wins over the extension rule.
        [Fact]
        public void WriteNew_ExplicitEncoding_WinsOverTheExtensionRule()
        {
            string path = Path3("explicit.ps1");
            TextFileFormat.WriteNew(path, "a\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Assert.False(HasBom(path), "an explicit BOM-less encoding was overridden by the H-79 rule");

            string txt = Path3("explicit.txt");
            TextFileFormat.WriteNew(txt, "a\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            Assert.True(HasBom(txt), "an explicit BOM encoding was overridden by the H-22 rule");
        }

        // ── create_file (the real host path) ─────────────────────────────────────

        [Theory]
        [InlineData("new-script.ps1")]
        [InlineData("New-Module.PSM1")]
        [InlineData("New-Manifest.Psd1")]
        public async Task CreateNewFile_PowerShellScript_GetsBom(string name)
        {
            var host = await HostWithRead();
            Assert.NotNull(await host.SaveFileAsync(name, "Write-Host 'ok'\n", fromToolCall: true));

            Assert.True(HasBom(Path3(name)), $"create_file wrote a new {Path.GetExtension(name)} without a BOM (H-79)");
        }

        [Theory]
        [InlineData("COMMIT_MSG.txt", "fix: subject\n")]
        [InlineData("New.cs", "class New { }\n")]
        [InlineData("deploy.sh", "echo hi\n")]
        [InlineData("run.cmd", "echo hi\r\n")]
        [InlineData("run.bat", "echo hi\r\n")]
        public async Task CreateNewFile_NonPowerShell_GetsNoBom_PerH22(string name, string content)
        {
            var host = await HostWithRead();
            Assert.NotNull(await host.SaveFileAsync(name, content, fromToolCall: true));

            Assert.False(HasBom(Path3(name)), $"create_file put a BOM on a new {Path.GetExtension(name)} (H-22)");
        }

        // ── append_file creating the file ───────────────────────────────────────

        [Fact]
        public async Task AppendFile_CreatingNewPs1_GetsBom()
        {
            var host = await HostWithRead();
            Assert.NotNull(await host.AppendFileAsync("appended.ps1", "$a = 1\n"));

            Assert.True(HasBom(Path3("appended.ps1")), "append_file created a new .ps1 without a BOM (H-79)");
            Assert.Equal("$a = 1\n", Text(Path3("appended.ps1")).Replace("\r\n", "\n"));
        }

        [Fact]
        public async Task AppendFile_CreatingNewTxt_GetsNoBom_PerH22()
        {
            var host = await HostWithRead();
            Assert.NotNull(await host.AppendFileAsync("appended.txt", "one\n"));

            Assert.False(HasBom(Path3("appended.txt")), "append_file put a BOM on a new .txt (H-22)");
        }

        // ── Rule 2: an EXISTING BOM-less .ps1 is not "fixed up" by an edit ───────

        [Fact]
        public async Task Overwrite_ExistingNoBomPs1_StaysNoBom()
        {
            string path = WriteBytes("Plain.ps1", "$a = 1\n", bom: false);
            var host = await HostWithRead("Plain.ps1");

            Assert.NotNull(await host.SaveFileAsync("Plain.ps1", "$a = 2\n", fromToolCall: true));

            Assert.False(HasBom(path), "an overwrite added a BOM to an existing BOM-less .ps1 (rule 2)");
            Assert.Equal("$a = 2\n", Text(path));
        }

        [Fact]
        public async Task Append_ExistingNoBomPs1_StaysNoBom()
        {
            string path = WriteBytes("Plain.ps1", "$a = 1\n", bom: false);
            var host = await HostWithRead("Plain.ps1");

            Assert.NotNull(await host.AppendFileAsync("Plain.ps1", "$b = 2\n"));

            Assert.False(HasBom(path), "an append added a BOM to an existing BOM-less .ps1 (rule 2)");
            Assert.Equal("$a = 1\n$b = 2\n", Text(path));
        }

        [Fact]
        public async Task Patch_ExistingNoBomPs1_StaysNoBom()
        {
            string path = WriteBytes("Plain.ps1", "$a = 1\n", bom: false);
            var host = await HostWithRead("Plain.ps1");

            await Patch(host, "Plain.ps1", "$a = 1", "$a = 2");

            Assert.False(HasBom(path), "a patch added a BOM to an existing BOM-less .ps1 (rule 2)");
            Assert.Equal("$a = 2\n", Text(path));
        }

        // ── End-to-end proof: the script the tool created actually RUNS ─────────

        /// <summary>
        /// The defect's own repro, on the create path: a NEW .ps1 whose text contains an em dash
        /// inside a string, run with the real Windows PowerShell. Under 5.1 a BOM-less file is read
        /// as ANSI and fails with "The string is missing the terminator" (exit 1) — so this test
        /// fails without the BOM. Runs on any machine that has Windows PowerShell 5.1 (the BOM is
        /// what makes the script parse, whatever the ANSI code page is).
        /// </summary>
        [WindowsPowerShellFact]
        public async Task CreatedPs1_WithEmDash_RunsUnderWindowsPowerShell()
        {
            var host = await HostWithRead();
            string content = $"[Console]::OutputEncoding = [System.Text.Encoding]::UTF8{Environment.NewLine}" +
                             $"Write-Output \"A {EmDash} B\"{Environment.NewLine}";

            Assert.NotNull(await host.SaveFileAsync("emdash.ps1", content, fromToolCall: true));
            string path = Path3("emdash.ps1");
            Assert.True(HasBom(path), "the created .ps1 has no BOM — the H-79 rule is not applied on this path");

            var (exit, stdout, stderr) = await RunWindowsPowerShellBounded(path);

            Assert.True(exit == 0, $"powershell.exe exited {exit}: {stderr}");
            Assert.Contains(EmDash.ToString(), stdout);
        }

        /// <summary>
        /// The same script WITHOUT a BOM, written with the explicit encoding an agent's tool call
        /// can pass, is the failure the rule prevents — pinned so the e2e test above cannot be
        /// satisfied by an environment that ignores the file's encoding. The failure needs an ANSI
        /// code page that is NOT UTF-8: on a machine with the "Beta: Use Unicode UTF-8 for worldwide
        /// language support" setting (GetACP 65001) the BOM-less bytes decode as UTF-8, the script
        /// parses fine, and there is nothing to prove — so the test skips there. It runs on this
        /// machine (ANSI code page 1252).
        /// </summary>
        [WindowsPowerShellFact(requiresAnsiCodePage: true)]
        public async Task BomlessPs1_WithEmDash_DoesNotRunUnderWindowsPowerShell()
        {
            string content = $"Write-Output \"A {EmDash} B\"{Environment.NewLine}";
            string path = Path3("bomless.ps1");
            File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Assert.False(HasBom(path));

            var (exit, _, stderr) = await RunWindowsPowerShellBounded(path);

            Assert.True(exit != 0,
                $"a BOM-less .ps1 with an em dash parsed fine (exit {exit}) — this machine is not the 5.1 ANSI case; " +
                $"ANSI code page observed: {WindowsAnsiCodePage}");
            Assert.Contains("terminator", stderr, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Skips cleanly when this machine has no Windows PowerShell 5.1 (non-Windows, or a
    /// Windows edition without System32\WindowsPowerShell\v1.0\powershell.exe) — the two
    /// end-to-end tests are about that parser.
    ///
    /// requiresAnsiCodePage: true adds a second skip for a test whose premise is the ANSI decoding
    /// itself: when the Windows ANSI code page IS UTF-8 (the "Beta: Use Unicode UTF-8 for worldwide
    /// language support" setting, GetACP 65001) a BOM-less script decodes as UTF-8 and the failure
    /// cannot happen, so the test skips with a clear reason instead of failing.
    /// </summary>
    public sealed class WindowsPowerShellFactAttribute : FactAttribute
    {
        public WindowsPowerShellFactAttribute(bool requiresAnsiCodePage = false)
        {
            int acp = TextFileFormatPowerShellBomTests.WindowsAnsiCodePage;
            if (TextFileFormatPowerShellBomTests.WindowsPowerShellPath == null)
                Skip = "Windows PowerShell 5.1 (System32\\WindowsPowerShell\\v1.0\\powershell.exe) is not present on this machine.";
            else if (requiresAnsiCodePage && acp == TextFileFormatPowerShellBomTests.Utf8CodePage)
                Skip = "the Windows ANSI code page is UTF-8 (GetACP = 65001, the \"Beta: Use Unicode UTF-8 for " +
                       "worldwide language support\" locale setting): a BOM-less .ps1 is then decoded as UTF-8, " +
                       "so the em-dash parse failure this test pins cannot occur.";
        }
    }
}
