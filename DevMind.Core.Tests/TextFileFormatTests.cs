// File: TextFileFormatTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// An edit writes an EXISTING file back the way it found it: same BOM (or none), same dominant
// line ending. job-1676's edits (and a driver-side patch 2026-09-24) stripped the UTF-8 BOM from
// installer .ps1 files that Windows PowerShell 5.1 needs. New files keep each tool's behaviour.
//
// The host tests drive the real BufferedAgenticHost (the headless jobs' host) through
// patch_file, create_file-overwrite and append_file, and assert on the BYTES on disk.

using System.Text;
using Xunit;

namespace DevMind.Core.Tests
{
    public sealed class TextFileFormatTests : IDisposable
    {
        private static readonly byte[] Bom = { 0xEF, 0xBB, 0xBF };
        private readonly string _dir;

        public TextFileFormatTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_fmt_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        private string WriteBytes(string name, string text, bool bom)
        {
            string path = Path.Combine(_dir, name);
            byte[] body = new UTF8Encoding(false).GetBytes(text);
            File.WriteAllBytes(path, bom ? Bom.Concat(body).ToArray() : body);
            return path;
        }

        private static bool HasBom(string path)
        {
            byte[] b = File.ReadAllBytes(path);
            return b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;
        }

        private static string Text(string path) => new UTF8Encoding(false).GetString(File.ReadAllBytes(path)).TrimStart('\uFEFF');

        private static int BareLf(string s) => s.Split('\n').Length - 1 - (s.Split("\r\n").Length - 1);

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

        // ── Detection ────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("a\r\nb\r\nc\n", "\r\n")]
        [InlineData("a\nb\nc\r\n", "\n")]
        [InlineData("a\r\nb\n", "\n")]      // a tie is LF
        [InlineData("single line", null)]
        [InlineData("", null)]
        public void DominantNewLine(string content, string? expected)
        {
            Assert.Equal(expected, TextFileFormat.DominantNewLine(content));
        }

        [Fact]
        public void NormalizeLineEndings_ConvertsToTheFilesEnding()
        {
            string crlf = WriteBytes("c.txt", "x\r\ny\r\n", bom: false);
            Assert.Equal("1\r\n2\r\n3", TextFileFormat.Detect(crlf).NormalizeLineEndings("1\n2\r\n3"));

            string lf = WriteBytes("l.txt", "x\ny\n", bom: false);
            Assert.Equal("1\n2\n3", TextFileFormat.Detect(lf).NormalizeLineEndings("1\r\n2\n3"));
        }

        // A new file goes through TextFileFormat.WriteNew: UTF-8 without BOM (H-22) for every
        // extension except a PowerShell script, which gets a BOM so Windows PowerShell 5.1 can
        // parse it (H-79 — see TextFileFormatPowerShellBomTests), line ending chosen by
        // NewFileLineEnding (H-30). This test predates H-30 and used to expect the text written
        // as given; H-30 made new files take the repo's ending, defaulting to the platform's.
        // The file sits in an empty folder of its own fake repo, so no .gitattributes and no
        // neighbouring file (H-30 also samples the parent folder — %TEMP% itself, before this
        // isolation) can pick the ending: the platform default applies deterministically.
        private string IsolatedNewFilePath(string name)
        {
            string repo = Path.Combine(_dir, "repo");
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            Directory.CreateDirectory(Path.Combine(repo, "empty"));
            return Path.Combine(repo, "empty", name);
        }

        [Fact]
        public void WritePreserving_NewFile_IsWrittenWithoutBom_ContentIntact()
        {
            // H-22: a plain new file stays BOM-less. (A new .ps1 gets a BOM — H-79 — pinned in
            // TextFileFormatPowerShellBomTests and below at WritePreserving_NewPs1_IsWrittenWithBom.)
            string path = IsolatedNewFilePath("COMMIT_MSG.txt");
            TextFileFormat.WritePreserving(path, "a\nb\n");

            Assert.False(HasBom(path));
            Assert.Equal("a\nb\n", Text(path).Replace("\r\n", "\n"));
        }

        [Fact]
        public void WritePreserving_NewPs1_IsWrittenWithBom_PerH79()
        {
            string path = IsolatedNewFilePath("new.ps1");
            TextFileFormat.WritePreserving(path, "a\nb\n");

            Assert.True(HasBom(path), "a new .ps1 was written without a BOM — PowerShell 5.1 reads it as ANSI");
            Assert.Equal("a\nb\n", Text(path).Replace("\r\n", "\n"));
        }

        [Fact]
        public void WritePreserving_NewFile_TakesThePlatformLineEnding_PerH30()
        {
            string path = IsolatedNewFilePath("new.ps1");
            string written = TextFileFormat.WritePreserving(path, "a\nb\n");

            string nl = OperatingSystem.IsWindows() ? "\r\n" : "\n";
            Assert.Equal($"a{nl}b{nl}", Text(path));
            Assert.Equal(Text(path), written);   // the returned text is what is on disk
        }

        // ── patch_file (the job-1676 path) ────────────────────────────────────────

        [Fact]
        public async Task Patch_BomPs1_KeepsBom()
        {
            string path = WriteBytes("Install.ps1", "Write-Host 'Grüße'\r\n$x = 1\r\n", bom: true);
            var host = await HostWithRead("Install.ps1");

            await Patch(host, "Install.ps1", "$x = 1", "$x = 2");

            Assert.True(HasBom(path), "patch_file stripped the BOM from a .ps1");
            Assert.Equal("Write-Host 'Grüße'\r\n$x = 2\r\n", Text(path));
        }

        [Fact]
        public async Task Patch_NoBomFile_GetsNoBom()
        {
            string path = WriteBytes("Plain.cs", "class A\n{\n    int x = 1;\n}\n", bom: false);
            var host = await HostWithRead("Plain.cs");

            await Patch(host, "Plain.cs", "int x = 1;", "int x = 2;");

            Assert.False(HasBom(path));
            Assert.Equal("class A\n{\n    int x = 2;\n}\n", Text(path));
        }

        [Fact]
        public async Task Patch_CrlfFile_StaysCrlf()
        {
            string path = WriteBytes("Crlf.cs", "class A\r\n{\r\n    int x = 1;\r\n}\r\n", bom: false);
            var host = await HostWithRead("Crlf.cs");

            await Patch(host, "Crlf.cs", "    int x = 1;", "    int x = 1;\n    int y = 2;");

            string text = Text(path);
            Assert.Equal("class A\r\n{\r\n    int x = 1;\r\n    int y = 2;\r\n}\r\n", text);
            Assert.Equal(0, BareLf(text));
        }

        // ── create_file over an existing file ──────────────────────────────────────

        [Fact]
        public async Task Overwrite_BomCrlfPs1_KeepsBomAndCrlf()
        {
            string path = WriteBytes("Setup.ps1", "# old\r\nWrite-Host 'old'\r\n", bom: true);
            var host = await HostWithRead("Setup.ps1");

            // The model sends LF content, as it almost always does.
            Assert.NotNull(await host.SaveFileAsync("Setup.ps1", "# new\nWrite-Host 'neu – ü'\n", fromToolCall: true));

            Assert.True(HasBom(path), "overwrite stripped the BOM");
            Assert.Equal("# new\r\nWrite-Host 'neu – ü'\r\n", Text(path));
        }

        [Fact]
        public async Task Overwrite_NoBomLfFile_GetsNoBom_StaysLf()
        {
            string path = WriteBytes("notes.md", "old\nlines\n", bom: false);
            var host = await HostWithRead("notes.md");

            Assert.NotNull(await host.SaveFileAsync("notes.md", "new\r\nlines\r\n", fromToolCall: true));

            Assert.False(HasBom(path));
            Assert.Equal("new\nlines\n", Text(path));
        }

        [Fact]
        public async Task CreateNewFile_Ps1_GetsBom_MixedEndingsNormalised()
        {
            // A new PowerShell script gets a BOM (H-79); mixed endings from the model are
            // normalised to ONE ending (H-30). Which one depends on the folder's surroundings —
            // _dir is empty, so NewFileLineEnding samples its parent (%TEMP%) — and is pinned in
            // NewFileLineEndingTests.
            var host = await HostWithRead();
            Assert.NotNull(await host.SaveFileAsync("brand-new.ps1", "a\r\nb\n", fromToolCall: true));

            string path = Path.Combine(_dir, "brand-new.ps1");
            Assert.True(HasBom(path), "create_file wrote a new .ps1 without a BOM (H-79)");
            Assert.Contains(Text(path), new[] { "a\r\nb\r\n", "a\nb\n" });
        }

        [Fact]
        public async Task CreateNewFile_NoBom_MixedEndingsNormalised()
        {
            // No BOM on a new non-PowerShell file (H-22); the endings half is the same rule as above.
            var host = await HostWithRead();
            Assert.NotNull(await host.SaveFileAsync("brand-new.txt", "a\r\nb\n", fromToolCall: true));

            string path = Path.Combine(_dir, "brand-new.txt");
            Assert.False(HasBom(path), "create_file put a BOM on a new .txt (H-22)");
            Assert.Contains(Text(path), new[] { "a\r\nb\r\n", "a\nb\n" });
        }

        // ── append_file ──────────────────────────────────────────────────────────

        [Fact]
        public async Task Append_BomCrlfFile_KeepsBom_AppendedTextIsCrlf()
        {
            string path = WriteBytes("Tasks.ps1", "$a = 1\r\n$b = 2", bom: true);   // no trailing newline
            var host = await HostWithRead("Tasks.ps1");

            Assert.NotNull(await host.AppendFileAsync("Tasks.ps1", "$c = 3\n$d = 4\n"));

            Assert.True(HasBom(path), "append stripped the BOM");
            string text = Text(path);
            Assert.Equal("$a = 1\r\n$b = 2\r\n$c = 3\r\n$d = 4\r\n", text);
            Assert.Equal(0, BareLf(text));
        }

        [Fact]
        public async Task Append_NoBomFile_GetsNoBom()
        {
            string path = WriteBytes("log.txt", "one\n", bom: false);
            var host = await HostWithRead("log.txt");

            Assert.NotNull(await host.AppendFileAsync("log.txt", "two\n"));

            Assert.False(HasBom(path));
            Assert.Equal("one\ntwo\n", Text(path));
        }
    }
}
