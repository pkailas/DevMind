// File: FakeLspServer.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Builds and launches a fake language server at test time: a bare net10.0
// console app written into a temp project and `dotnet build`-ed (no network,
// no Roslyn/csharp-ls install). It speaks LSP over stdin/stdout with
// Content-Length framing, answers "initialize" and "shutdown", exits on the
// "exit" notification, and records its pid / exit / method log in files.
//
// Behaviour knobs (environment variables, set before launch):
//   FAKE_LSP_MODE=hang          never answer "initialize"
//   FAKE_LSP_SHUTDOWN=ignore    never answer "shutdown"
//   FAKE_LSP_SHUTDOWN_DELAY_MS  delay the "shutdown" reply
//   FAKE_LSP_PID_FILE           server writes its pid here
//   FAKE_LSP_EXIT_FILE          server writes "exit" / "eof" here when it ends
//   FAKE_LSP_LOG_FILE          server appends each method it saw here

using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace DevMind.Core.Tests
{
    internal sealed class FakeLspServer : IDisposable
    {
        private readonly string _dir;
        private readonly string _exe;
        private readonly string _pidFile;
        private readonly string _exitFile;
        private readonly string _logFile;
        private Process _process;

        public string PidFile => _pidFile;
        public string ExitFile => _exitFile;
        public string LogFile => _logFile;
        public string ExePath => _exe;

        public FakeLspServer(string? mode = null, string? shutdown = null, int shutdownDelayMs = 0)
        {
            _dir = Path.Combine(Path.GetTempPath(), $"devmind_fakelsp_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
            _pidFile = Path.Combine(_dir, "pid.txt");
            _exitFile = Path.Combine(_dir, "exit.txt");
            _logFile = Path.Combine(_dir, "log.txt");
            _exe = Path.Combine(_dir, "pub", "FakeLsp.exe");

            File.WriteAllText(Path.Combine(_dir, "FakeLsp.csproj"), FakeLspProjectFile);
            File.WriteAllText(Path.Combine(_dir, "Program.cs"), FakeLspProgram);
            RunDotnetPublish(_dir);

            var psi = new ProcessStartInfo(_exe)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            if (!string.IsNullOrEmpty(mode)) psi.Environment["FAKE_LSP_MODE"] = mode;
            if (!string.IsNullOrEmpty(shutdown)) psi.Environment["FAKE_LSP_SHUTDOWN"] = shutdown;
            if (shutdownDelayMs > 0) psi.Environment["FAKE_LSP_SHUTDOWN_DELAY_MS"] = shutdownDelayMs.ToString();
            psi.Environment["FAKE_LSP_PID_FILE"] = _pidFile;
            psi.Environment["FAKE_LSP_EXIT_FILE"] = _exitFile;
            psi.Environment["FAKE_LSP_LOG_FILE"] = _logFile;

            _process = Process.Start(psi)!;
        }

        public Process Process => _process;

        public bool IsAlive()
        {
            try { return !_process.HasExited; } catch { return false; }
        }

        public int Pid
        {
            get
            {
                for (int i = 0; i < 50 && !File.Exists(_pidFile); i++)
                    System.Threading.Tasks.Task.Delay(20).Wait();
                return int.TryParse(File.ReadAllText(_pidFile).Trim(), out int pid) ? pid : 0;
            }
        }

        public string Log()
        {
            try { return File.Exists(_logFile) ? File.ReadAllText(_logFile) : ""; }
            catch { return ""; }
        }

        public void Dispose()
        {
            try
            {
                if (_process != null && !_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch { /* best effort */ }
            try { _process?.Dispose(); } catch { /* best effort */ }
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        private static void RunDotnetPublish(string dir)
        {
            var psi = new ProcessStartInfo("dotnet", $"publish \"{Path.Combine(dir, "FakeLsp.csproj")}\" -r win-x64 --self-contained -o \"{Path.Combine(dir, "pub")}\" --nologo -v q")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            if (p.ExitCode != 0)
                throw new InvalidOperationException(
                    $"FakeLSP publish failed (exit {p.ExitCode}) in {dir}.");
        }

        /// <summary>
        /// Publishes the fake server as an .exe WITHOUT launching it, so a
        /// <see cref="LanguageServerHost"/> (which launches its own child via
        /// <c>DEVMIND_LSP_SERVER_PATH</c>) can be tested against it. The
        /// host-launched child writes its pid / exit / log into the same
        /// files, so tests can find the process the host spawned.
        /// </summary>
        internal sealed class FakeLspExecutable : IDisposable
        {
            private readonly string _dir;
            public string ExePath { get; }
            public string PidFile { get; }
            public string ExitFile { get; }
            public string LogFile { get; }

            public FakeLspExecutable(string? mode = null, string? shutdown = null)
            {
                _dir = Path.Combine(Path.GetTempPath(), $"devmind_fakelsp_exe_{Guid.NewGuid():N}");
                Directory.CreateDirectory(_dir);
                PidFile = Path.Combine(_dir, "pid.txt");
                ExitFile = Path.Combine(_dir, "exit.txt");
                LogFile = Path.Combine(_dir, "log.txt");
                ExePath = Path.Combine(_dir, "pub", "FakeLsp.exe");

                File.WriteAllText(Path.Combine(_dir, "FakeLsp.csproj"), FakeLspProjectFile);
                File.WriteAllText(Path.Combine(_dir, "Program.cs"), FakeLspProgram);
                RunDotnetPublish(_dir);

                // The host launches the child inheriting the test process's
                // environment, so set the knobs here.
                if (!string.IsNullOrEmpty(mode)) Environment.SetEnvironmentVariable("FAKE_LSP_MODE", mode);
                if (!string.IsNullOrEmpty(shutdown)) Environment.SetEnvironmentVariable("FAKE_LSP_SHUTDOWN", shutdown);
                Environment.SetEnvironmentVariable("FAKE_LSP_PID_FILE", PidFile);
                Environment.SetEnvironmentVariable("FAKE_LSP_EXIT_FILE", ExitFile);
                Environment.SetEnvironmentVariable("FAKE_LSP_LOG_FILE", LogFile);
            }

            public int Pid
            {
                get
                {
                    for (int i = 0; i < 100 && !File.Exists(PidFile); i++)
                        System.Threading.Tasks.Task.Delay(20).Wait();
                    return int.TryParse(File.ReadAllText(PidFile).Trim(), out int pid) ? pid : 0;
                }
            }

            public bool ProcessAlive(int pid)
            {
                try { return pid > 0 && Process.GetProcessById(pid) is { HasExited: false }; }
                catch { return false; }
            }

            public string Log()
            {
                try { return File.Exists(LogFile) ? File.ReadAllText(LogFile) : ""; }
                catch { return ""; }
            }

            public void Dispose()
            {
                try
                {
                    int pid = File.Exists(PidFile) && int.TryParse(File.ReadAllText(PidFile).Trim(), out int p) ? p : 0;
                    if (pid > 0 && ProcessAlive(pid))
                        Process.GetProcessById(pid).Kill(entireProcessTree: true);
                }
                catch { /* best effort */ }
                try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
            }
        }

        private const string FakeLspProjectFile = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """;

        // The fake server program. Kept as a raw string literal so the C# source
        // the test writes is readable; escape sequences inside it are plain
        // backslashes in the written file.
        private const string FakeLspProgram = """
            using System;
            using System.IO;
            using System.Text;
            using System.Threading;

            // Capture stdin/stdout ONCE: each Console.OpenStandard*() call
            // returns a new wrapper, and mixing wrappers loses buffered bytes.
            Stream stdin = Console.OpenStandardInput();
            Stream stdout = Console.OpenStandardOutput();
            string pidFile = Environment.GetEnvironmentVariable("FAKE_LSP_PID_FILE");
            string exitFile = Environment.GetEnvironmentVariable("FAKE_LSP_EXIT_FILE");
            string logFile = Environment.GetEnvironmentVariable("FAKE_LSP_LOG_FILE");
            if (!string.IsNullOrEmpty(pidFile))
                File.WriteAllText(pidFile, Environment.ProcessId.ToString());
            if (!string.IsNullOrEmpty(logFile))
                File.AppendAllText(logFile, "start\n");

            string ReadMessage()
            {
                var header = new StringBuilder();
                while (true)
                {
                    int b = stdin.ReadByte();
                    if (b < 0) return null;
                    header.Append((char)b);
                    if (header.Length >= 4 && header.ToString().EndsWith("\r\n\r\n"))
                        break;
                }
                int len = 0;
                foreach (var line in header.ToString().Split("\r\n"))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(line.Substring("Content-Length:".Length).Trim(), out len);
                }
                if (len <= 0) return null;
                var buf = new byte[len];
                int read = 0;
                while (read < len)
                {
                    int n = stdin.Read(buf, read, len - read);
                    if (n <= 0) return null;
                    read += n;
                }
                return Encoding.UTF8.GetString(buf, 0, read);
            }

            void WriteMessage(string json)
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                stdout.Write(Encoding.UTF8.GetBytes("Content-Length: " + bytes.Length + "\r\n\r\n"));
                stdout.Write(bytes);
                stdout.Flush();
            }

            string GetString(string json, string key)
            {
                int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
                if (i < 0) return null;
                int colon = json.IndexOf(':', i);
                if (colon < 0) return null;
                int start = json.IndexOf('"', colon);
                if (start < 0) return null;
                int end = json.IndexOf('"', start + 1);
                if (end < 0) return null;
                return json.Substring(start + 1, end - start - 1);
            }

            bool IsNumber(string json, string key)
            {
                int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
                if (i < 0) return false;
                int colon = json.IndexOf(':', i);
                if (colon < 0) return false;
                int start = colon + 1;
                while (start < json.Length && char.IsWhiteSpace(json[start])) start++;
                return start < json.Length && char.IsDigit(json[start]);
            }

            int GetInt(string json, string key)
            {
                int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
                if (i < 0) return 0;
                int colon = json.IndexOf(':', i);
                if (colon < 0) return 0;
                int start = colon + 1;
                while (start < json.Length && char.IsWhiteSpace(json[start])) start++;
                int end = start;
                while (end < json.Length && char.IsDigit(json[end])) end++;
                return int.TryParse(json.Substring(start, end - start), out int v) ? v : 0;
            }

            while (true)
            {
                string raw = ReadMessage();
                if (raw == null) break;
                string method = GetString(raw, "method");
                bool hasId = IsNumber(raw, "id");
                int id = GetInt(raw, "id");
                if (!string.IsNullOrEmpty(logFile))
                    File.AppendAllText(logFile, method ?? "(response)\n");

                if (method == "exit")
                {
                    if (!string.IsNullOrEmpty(exitFile))
                        File.WriteAllText(exitFile, "exit\n");
                    return;
                }
                if (method == "shutdown")
                {
                    if (Environment.GetEnvironmentVariable("FAKE_LSP_SHUTDOWN") == "ignore")
                        continue;
                    int delay = int.TryParse(Environment.GetEnvironmentVariable("FAKE_LSP_SHUTDOWN_DELAY_MS"), out int d) ? d : 0;
                    if (delay > 0) Thread.Sleep(delay);
                    // Burst mode: flood the reader with notifications first, so
                    // it is dispatching (not blocked in ReadMessageAsync) when
                    // the reply arrives — the window the old _disposed guard
                    // quit in.
                    if (Environment.GetEnvironmentVariable("FAKE_LSP_SHUTDOWN") == "burst")
                    {
                        for (int i = 0; i < 30; i++)
                            WriteMessage("{\"jsonrpc\":\"2.0\",\"method\":\"window/workDoneProgress/create\",\"params\":{\"token\":\"t\" + i}}");
                    }
                    WriteMessage("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":null}");
                    continue;
                }
                if (method == "initialize")
                {
                    if (Environment.GetEnvironmentVariable("FAKE_LSP_MODE") == "hang")
                        continue;
                    WriteMessage("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"capabilities\":{}}}");
                    if (Environment.GetEnvironmentVariable("FAKE_LSP_MODE") == "flood")
                    {
                        // Flood the reader with notifications right after init, so
                        // it is dispatching (not blocked in ReadByte) when Dispose
                        // runs — the window the old _disposed guard quit in.
                        for (int i = 0; i < 200; i++)
                            WriteMessage("{\"jsonrpc\":\"2.0\",\"method\":\"window/workDoneProgress/create\",\"params\":{\"token\":\"f" + i + "\"}}");
                    }
                    continue;
                }
                if (hasId)
                {
                    WriteMessage("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":null}");
                }
            }
            if (!string.IsNullOrEmpty(exitFile))
                File.WriteAllText(exitFile, "eof\n");
            """;
    }
}
