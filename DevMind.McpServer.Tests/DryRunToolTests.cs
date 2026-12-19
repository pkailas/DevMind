// File: DryRunToolTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// dry_run on patch_file / write_file / create_file: the reply is the diff the edit WOULD make,
// and nothing on disk changes. DevMX's manual approval mode shows this diff before it lets the
// real call through, so "nothing on disk changes" is the property that matters.

using DevMind.McpServer;
using Xunit;

namespace DevMind.McpServer.Tests
{
    public sealed class DryRunToolTests : IDisposable
    {
        private const string Original = "alpha();\nbeta();\ngamma();\n";
        private readonly string _dir;
        private readonly string _path;
        private readonly McpServices _svc;
        private readonly DevMindTools _tools;

        public DryRunToolTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_mcp_dryrun_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            _path = Path.Combine(_dir, "A.txt");
            File.WriteAllText(_path, Original);
            _svc = new McpServices(_dir);
            _tools = new DevMindTools(_svc);
        }

        public void Dispose()
        {
            _svc.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        [Fact]
        public async Task PatchFile_DryRun_ReturnsDiff_AndLeavesFileUnchanged()
        {
            byte[] before = File.ReadAllBytes(_path);

            string r = await _tools.PatchFile(_path, find: "beta();", replace: "BETA();", dry_run: true);

            Assert.StartsWith("patch_file: DRY RUN for", r);
            Assert.Contains("(confidence: Exact)", r);
            Assert.Contains("-beta();", r);
            Assert.Contains("+BETA();", r);
            Assert.Equal(before, File.ReadAllBytes(_path));
        }

        [Fact]
        public async Task PatchFile_DryRun_UnresolvableFind_ReturnsNormalFailure()
        {
            string r = await _tools.PatchFile(_path, find: "delta();", replace: "DELTA();", dry_run: true);

            Assert.StartsWith("patch_file: failed —", r);
            Assert.DoesNotContain("DRY RUN", r);
            Assert.Equal(Original, File.ReadAllText(_path));
        }

        [Fact]
        public async Task PatchFile_DryRun_ThenRealCall_Applies()
        {
            await _tools.PatchFile(_path, find: "beta();", replace: "BETA();", dry_run: true);
            string r = await _tools.PatchFile(_path, find: "beta();", replace: "BETA();");

            Assert.StartsWith("patch_file: applied to", r);
            Assert.Equal("alpha();\nBETA();\ngamma();\n", File.ReadAllText(_path));
        }

        [Fact]
        public async Task WriteFile_DryRun_OverExisting_ShowsDiff_AndLeavesFileUnchanged()
        {
            byte[] before = File.ReadAllBytes(_path);

            string r = await _tools.WriteFile(_path, "alpha();\nBETA();\ngamma();\n", dry_run: true);

            Assert.StartsWith("write_file: DRY RUN for", r);
            Assert.Contains("(overwrite)", r);
            Assert.Contains("-beta();", r);
            Assert.Contains("+BETA();", r);
            Assert.Equal(before, File.ReadAllBytes(_path));
        }

        [Fact]
        public async Task CreateFile_DryRun_NewPath_CreatesNothing()
        {
            string path = Path.Combine(_dir, "sub", "New.txt");

            string r = await _tools.CreateFile(path, "hello\n", dry_run: true);

            Assert.StartsWith("create_file: DRY RUN for", r);
            Assert.Contains("(new file)", r);
            Assert.Contains("+hello", r);
            Assert.False(File.Exists(path));
            Assert.False(Directory.Exists(Path.Combine(_dir, "sub")));
        }

        [Fact]
        public async Task CreateFile_DryRun_ExistingFile_ReturnsAlreadyExists()
        {
            string r = await _tools.CreateFile(_path, "x\n", dry_run: true);

            Assert.Contains("already exists", r);
            Assert.DoesNotContain("DRY RUN", r);
            Assert.Equal(Original, File.ReadAllText(_path));
        }

        [Fact]
        public async Task WriteFile_DryRun_CSharpSyntaxError_IsRefused()
        {
            string path = Path.Combine(_dir, "Broken.cs");

            string r = await _tools.WriteFile(path, "public class Broken {\n", dry_run: true);

            Assert.StartsWith("write_file: failed —", r);
            Assert.False(File.Exists(path));
        }
    }
}
