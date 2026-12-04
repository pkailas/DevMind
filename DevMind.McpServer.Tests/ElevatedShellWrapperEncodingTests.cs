// File: ElevatedShellWrapperEncodingTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-79 for the elevated_shell wrapper: the tool writes its elev-*.ps1 wrapper and runs it with
// `powershell.exe -File`. The wrapper used to be written UTF-8 WITHOUT a BOM, and Windows
// PowerShell 5.1 reads a BOM-less script as ANSI — so a user command containing non-ASCII text
// (an em dash in a string decodes as "â€"", whose last byte is a curly quote that closes the
// string) failed with "The string is missing the terminator" before the command ran.
//
// These tests cover the wrapper-writing seam only: no UAC prompt is triggered, no elevated
// process is started.

using System.Text;
using Xunit;

namespace DevMind.McpServer.Tests;

public sealed class ElevatedShellWrapperEncodingTests : IDisposable
{
    private static readonly byte[] Bom = { 0xEF, 0xBB, 0xBF };
    private readonly string _dir;

    public ElevatedShellWrapperEncodingTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"devmind_elev_enc_{Guid.NewGuid():N}");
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

    private string WrapperPath(string name = "elev-test.ps1") => Path.Combine(_dir, name);

    // ── The wrapper file is UTF-8 WITH a BOM ────────────────────────────────
    [Fact]
    public void WriteElevatedWrapper_WritesUtf8WithBom()
    {
        string path = WrapperPath();

        DevMindTools.WriteElevatedWrapper(path, DevMindTools.BuildElevatedWrapper("Write-Output 'ok'", Path.Combine(_dir, "elev-test.out.txt")));

        Assert.True(HasBom(path), "the elevated_shell wrapper was written without a BOM (H-79)");
    }

    // ── A command with non-ASCII text survives the write intact ─────────────
    [Fact]
    public void WriteElevatedWrapper_NonAsciiCommand_StaysUtf8()
    {
        string path = WrapperPath();
        string command = "Write-Output \"A \u2014 B\"";   // an em dash inside a "..." string

        DevMindTools.WriteElevatedWrapper(path, DevMindTools.BuildElevatedWrapper(command, Path.Combine(_dir, "elev-test.out.txt")));

        byte[] b = File.ReadAllBytes(path);
        Assert.True(HasBom(path));
        string text = new UTF8Encoding(true).GetString(b);
        Assert.Contains("Write-Output \"A \u2014 B\"", text);
        Assert.DoesNotContain("â", text);   // the ANSI mis-read PowerShell 5.1 makes of a BOM-less file
    }

    // ── The wrapper body is the transcript-capturing shape the tool needs ───
    [Fact]
    public void BuildElevatedWrapper_CapturesAllStreamsAndExitCode()
    {
        string wrapper = DevMindTools.BuildElevatedWrapper("Get-Service", @"C:\tmp\elev-1.out.txt");

        Assert.Contains("$ErrorActionPreference = 'Continue'", wrapper);
        Assert.Contains("& {\nGet-Service\n} *>&1 | Out-File -FilePath 'C:\\tmp\\elev-1.out.txt' -Encoding utf8", wrapper);
        Assert.Contains("exit $LASTEXITCODE", wrapper);
    }

    [Fact]
    public void BuildElevatedWrapper_EscapesSingleQuotesInTheOutputPath()
    {
        string wrapper = DevMindTools.BuildElevatedWrapper("x", @"C:\it's\out.txt");

        Assert.Contains("Out-File -FilePath 'C:\\it''s\\out.txt'", wrapper);
    }
}
