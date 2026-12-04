// File: EditPreservesFormatTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The MCP write_file / append_file / patch_file tools write an EXISTING file back with the BOM
// (or lack of one) and dominant line ending it had. They used to force UTF-8 without BOM on
// .ps1/.cmd/.bat/.sh (stripping the BOM Windows PowerShell 5.1 needs — job-1676) and UTF-8
// WITH a BOM on everything else (adding one to files that never had it). New files are UTF-8
// without BOM whatever the extension (H-22: a BOM'd commit-message file put U+FEFF in the
// subject) EXCEPT a new PowerShell script, which gets a BOM — Windows PowerShell 5.1 reads a
// BOM-less script as ANSI, so an em dash in a string breaks the parse (H-79).

using System.Text;
using Xunit;

namespace DevMind.McpServer.Tests
{
    public sealed class EditPreservesFormatTests : IDisposable
    {
        private static readonly byte[] Bom = { 0xEF, 0xBB, 0xBF };
        private readonly string _dir;
        private readonly McpServices _svc;
        private readonly DevMindTools _tools;

        public EditPreservesFormatTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_mcp_fmt_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            _svc = new McpServices(_dir);
            _tools = new DevMindTools(_svc);
        }

        public void Dispose()
        {
            _svc.Dispose();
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

        [Fact]
        public async Task WriteFile_OverBomCrlfPs1_KeepsBomAndCrlf()
        {
            string path = WriteBytes("Install.ps1", "# old\r\n", bom: true);

            string r = await _tools.WriteFile(path, "# new\nWrite-Host 'Grüße'\n");

            Assert.StartsWith("write_file: overwrote", r);
            Assert.True(HasBom(path), "write_file stripped the BOM from a .ps1");
            Assert.Equal("# new\r\nWrite-Host 'Grüße'\r\n", Text(path));
        }

        [Fact]
        public async Task WriteFile_OverNoBomCs_AddsNoBom()
        {
            string path = WriteBytes("A.cs", "class A {}\n", bom: false);

            await _tools.WriteFile(path, "class B {}\n");

            Assert.False(HasBom(path), "write_file added a BOM to a file that had none");
            Assert.Equal("class B {}\n", Text(path));
        }

        [Fact]
        public async Task WriteFile_OverBomCs_KeepsBom()
        {
            string path = WriteBytes("Legacy.cs", "class A {}\n", bom: true);

            await _tools.WriteFile(path, "class B {}\n");

            Assert.True(HasBom(path), "write_file stripped the BOM from a file that had one");
            Assert.Equal("class B {}\n", Text(path));
        }

        [Theory]
        [InlineData("COMMIT_MSG.txt", "fix: subject\n")]
        [InlineData("New.cs", "class New { }\n")]       // valid C#: write_file now syntax-gates .cs (H-04)
        [InlineData("new.sh", "echo hi\n")]
        [InlineData("new.cmd", "echo hi\r\n")]
        [InlineData("new.bat", "echo hi\r\n")]
        public async Task WriteFile_NewFile_HasNoBom(string name, string content)
        {
            string path = Path.Combine(_dir, name);

            string r = await _tools.WriteFile(path, content);

            Assert.StartsWith("write_file: created", r);
            Assert.False(HasBom(path), "write_file put a BOM on a new file");
        }

        // H-79: a NEW PowerShell script is the one exception — Windows PowerShell 5.1 reads a
        // BOM-less script as ANSI, so an em dash inside a "..." string breaks its parse.
        [Theory]
        [InlineData("new.ps1")]
        [InlineData("new.psm1")]
        [InlineData("new.psd1")]
        [InlineData("NEW.PS1")]                        // case-insensitive extension
        public async Task WriteFile_NewPowerShellScript_HasBom_PerH79(string name)
        {
            string path = Path.Combine(_dir, name);

            string r = await _tools.WriteFile(path, "Write-Host 'ok'\n");

            Assert.StartsWith("write_file: created", r);
            Assert.True(HasBom(path), $"write_file wrote a new {Path.GetExtension(name)} without a BOM (H-79)");
        }

        [Fact]
        public async Task CreateFile_NewPowerShellScript_HasBom_PerH79()
        {
            string path = Path.Combine(_dir, "helper.ps1");

            string r = await _tools.CreateFile(path, "Write-Host 'ok'\n");

            Assert.StartsWith("create_file: created", r);
            Assert.True(HasBom(path), "create_file wrote a new .ps1 without a BOM (H-79)");
            Assert.Equal("Write-Host 'ok'\n", Text(path).Replace("\r\n", "\n"));
        }

        [Fact]
        public async Task CreateFile_NewTxt_KeepsNoBom_PerH22()
        {
            string path = Path.Combine(_dir, "COMMIT_MSG2.txt");

            await _tools.CreateFile(path, "fix: subject\n");

            Assert.False(HasBom(path), "create_file put a BOM on a new .txt (H-22)");
        }

        [Fact]
        public async Task AppendFile_NewPowerShellScript_HasBom_PerH79()
        {
            string path = Path.Combine(_dir, "appended.ps1");

            string r = await _tools.AppendFile(path, "$a = 1\n");

            Assert.StartsWith("append_file: created", r);
            Assert.True(HasBom(path), "append_file created a new .ps1 without a BOM (H-79)");
        }

        // ── Rule 2: an EXISTING BOM-less .ps1 is never "fixed up" by an edit ──────

        [Fact]
        public async Task WriteFile_OverNoBomPs1_StaysNoBom()
        {
            string path = WriteBytes("Plain.ps1", "$a = 1\n", bom: false);

            await _tools.WriteFile(path, "$a = 2\n");

            Assert.False(HasBom(path), "write_file added a BOM to an existing BOM-less .ps1 (rule 2)");
            Assert.Equal("$a = 2\n", Text(path));
        }

        [Fact]
        public async Task AppendFile_OverNoBomPs1_StaysNoBom()
        {
            string path = WriteBytes("Plain.ps1", "$a = 1\n", bom: false);

            await _tools.AppendFile(path, "$b = 2\n");

            Assert.False(HasBom(path), "append_file added a BOM to an existing BOM-less .ps1 (rule 2)");
            Assert.Equal("$a = 1\n$b = 2\n", Text(path));
        }

        [Fact]
        public async Task PatchFile_OverNoBomPs1_StaysNoBom()
        {
            string path = WriteBytes("Plain.ps1", "$a = 1\n", bom: false);

            await _tools.PatchFile(path, find: "$a = 1", replace: "$a = 2");

            Assert.False(HasBom(path), "patch_file added a BOM to an existing BOM-less .ps1 (rule 2)");
            Assert.Equal("$a = 2\n", Text(path));
        }

        [Fact]
        public async Task CreateFile_NewFile_HasNoBom()
        {
            // H-22 repro: a commit-message file written by the tool, then `git commit -F`,
            // gave a subject starting with U+FEFF.
            string path = Path.Combine(_dir, "COMMIT_MSG.txt");

            string r = await _tools.CreateFile(path, "fix: subject\n");

            Assert.StartsWith("create_file: created", r);
            Assert.False(HasBom(path), "create_file put a BOM on a new file");
            // H-30 picks the line ending from the surroundings (pinned in NewFileLineEndingToolTests);
            // the text itself is unchanged apart from that.
            Assert.Contains(Text(path), new[] { "fix: subject\r\n", "fix: subject\n" });
        }

        [Fact]
        public async Task AppendFile_NewFile_HasNoBom()
        {
            string path = Path.Combine(_dir, "notes.md");

            string r = await _tools.AppendFile(path, "# notes\n");

            Assert.StartsWith("append_file: created", r);
            Assert.False(HasBom(path), "append_file put a BOM on a new file");
        }

        [Fact]
        public async Task AppendFile_BomFile_NeverInsertsBomMidFile()
        {
            string path = WriteBytes("Log.cs", "// one\n", bom: true);

            await _tools.AppendFile(path, "// two\n");
            await _tools.AppendFile(path, "// three\n");

            byte[] b = File.ReadAllBytes(path);
            Assert.True(HasBom(path), "append_file stripped the leading BOM");
            Assert.Equal(-1, IndexOfBom(b, from: 3));
            Assert.Equal("// one\n// two\n// three\n", Text(path));
        }

        private static int IndexOfBom(byte[] b, int from)
        {
            for (int i = from; i + 2 < b.Length; i++)
                if (b[i] == 0xEF && b[i + 1] == 0xBB && b[i + 2] == 0xBF) return i;
            return -1;
        }

        [Fact]
        public async Task AppendFile_BomCrlfPs1_KeepsBom_AppendedTextIsCrlf()
        {
            string path = WriteBytes("Tasks.ps1", "$a = 1\r\n", bom: true);

            string r = await _tools.AppendFile(path, "$b = 2\n");

            Assert.StartsWith("append_file: appended", r);
            Assert.True(HasBom(path), "append_file stripped the BOM from a .ps1");
            Assert.Equal("$a = 1\r\n$b = 2\r\n", Text(path));
        }

        [Fact]
        public async Task AppendFile_NoBomCs_AddsNoBom()
        {
            string path = WriteBytes("B.cs", "// one\n", bom: false);

            await _tools.AppendFile(path, "// two\n");

            Assert.False(HasBom(path), "append_file added a BOM to a file that had none");
            Assert.Equal("// one\n// two\n", Text(path));
        }

        [Fact]
        public async Task PatchFile_BomCrlfPs1_KeepsBomAndCrlf()
        {
            string path = WriteBytes("Setup.ps1", "$x = 1\r\n$y = 2\r\n", bom: true);

            string r = await _tools.PatchFile(path, find: "$x = 1", replace: "$x = 10");

            Assert.StartsWith("patch_file: applied", r);
            Assert.True(HasBom(path), "patch_file stripped the BOM from a .ps1");
            Assert.Equal("$x = 10\r\n$y = 2\r\n", Text(path));
        }

        [Fact]
        public async Task PatchFile_NoBomFile_AddsNoBom()
        {
            string path = WriteBytes("C.cs", "int x = 1;\n", bom: false);

            await _tools.PatchFile(path, find: "int x = 1;", replace: "int x = 2;");

            Assert.False(HasBom(path));
            Assert.Equal("int x = 2;\n", Text(path));
        }
    }
}
