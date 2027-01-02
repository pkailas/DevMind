// File: ToolRegistry.cs  v8.1
// Copyright (c) iOnline Consulting LLC. All rights reserved.

using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace DevMind
{
    /// <summary>
    /// Builds the OpenAI-compatible <c>tools</c> JArray for structured tool calling.
    /// Each DevMind directive is represented as a function tool with JSON Schema parameters.
    /// </summary>
    public static class ToolRegistry
    {
        private static int _cachedToolCount = -1;

        /// <summary>
        /// Number of tools in the registry, computed once from <see cref="BuildToolsArray"/>
        /// so the count can never drift from the actual tool set. For UI display (status bars).
        /// </summary>
        public static int ToolCount
        {
            get
            {
                int count = _cachedToolCount;
                if (count < 0)
                {
                    count = BuildToolsArray().Count;
                    _cachedToolCount = count;
                }
                return count;
            }
        }

        /// <summary>
        /// The static catalogue followed by <paramref name="extra"/> — the external MCP tools
        /// (<c>mcp__&lt;server&gt;__&lt;tool&gt;</c>, already in OpenAI function format) of the
        /// servers a session has started. Each extra is deep-cloned, so the caller's cached
        /// objects are never parented into (or mutated through) a request.
        /// <para>
        /// The no-argument overload stays exactly the static set: ToolCatalogueRegistryParityTests
        /// and <see cref="ToolCount"/> read it, and dynamic tools are out of that parity test's
        /// scope by design — they are not in the prompt catalogue and vary per session.
        /// </para>
        /// </summary>
        public static JArray BuildToolsArray(IEnumerable<JObject> extra)
        {
            var tools = BuildToolsArray();
            if (extra == null) return tools;
            foreach (var tool in extra)
                if (tool != null)
                    tools.Add(tool.DeepClone());
            return tools;
        }

        /// <summary>
        /// Builds the complete static tools array for inclusion in the chat completion request.
        /// </summary>
        public static JArray BuildToolsArray()
        {
            var tools = new JArray();

            // ── read_file ────────────────────────────────────────────────────
            tools.Add(MakeTool("read_file",
                "Read a file from the project. Files under 400 lines return full content; " +
                "larger files return an outline (class/method/property declarations with line numbers). " +
                "Use start_line/end_line for targeted reads after reviewing the outline. " +
                "Set force_full to true only when you need the entire file regardless of size. " +
                "READ the file before PATCHing — never patch a file you have not seen. " +
                "Git variants: set filename to 'git log' (recent commits) or 'git diff' (working changes). " +
                "For git log, use start_line as the count (default 10, max 50). " +
                "For git diff, append args to filename: 'git diff --staged', 'git diff HEAD~1', 'git diff filename.cs'.",
                Required("filename", "string", "Absolute file path, or 'git log'/'git diff' for git operations — e.g., 'C:\\Projects\\MyApp\\Services\\UserService.cs'. Always pass the full absolute path that list_files or find_in_files returned; do not shorten to just the filename."),
                Optional("start_line", "integer", "1-based start line for a targeted range read"),
                Optional("end_line", "integer", "1-based end line for a targeted range read"),
                Optional("force_full", "boolean", "When true, bypasses the outline threshold and returns the full file content")));

            // ── create_file ──────────────────────────────────────────────────
            tools.Add(MakeTool("create_file",
                "Create a new file with the given content. Use for brand-new files only — " +
                "use patch_file to edit existing files. Do not wrap content in code fences.",
                Required("filename", "string", "Absolute file path — e.g., 'C:\\Projects\\MyApp\\Services\\UserService.cs'. Always pass the full absolute path that list_files or find_in_files returned; do not shorten to just the filename."),
                Required("content", "string", "The complete source code for the new file")));

            // ── append_file ──────────────────────────────────────────────────
            tools.Add(MakeTool("append_file",
                "Append content to the end of an existing file. Use this when you need to add content " +
                "incrementally to a file without replacing existing content. If the file does not exist, it will be created.",
                Required("filename", "string", "Absolute file path — e.g., 'C:\\Projects\\MyApp\\Services\\UserService.cs'. Always pass the full absolute path that list_files or find_in_files returned; do not shorten to just the filename."),
                Required("content", "string", "Content to append to the end of the file")));

            // ── patch_file ───────────────────────────────────────────────────
            tools.Add(MakeTool("patch_file",
                "Edit an existing file by replacing exact text. When a file needs MORE THAN ONE change, " +
                "pass ALL of them in a single call via the 'edits' array (one {find, replace} per change) " +
                "instead of calling patch_file repeatedly — they apply atomically in one step. Use the " +
                "top-level find/replace only for a single change. The find text must be copied verbatim " +
                "from read_file output — never reconstructed from memory. Whitespace-normalized matching is " +
                "applied (CRLF and indentation differences ignored). If a find matches multiple locations, " +
                "the patch is rejected — provide more context to disambiguate. Always read_file first if you " +
                "have not seen the file. After any code change, call run_build to verify the build still passes.",
                Required("filename", "string", "Absolute file path — e.g., 'C:\\Projects\\MyApp\\Services\\UserService.cs'. Always pass the full absolute path that list_files or find_in_files returned; do not shorten to just the filename."),
                Optional("find", "string", "Single edit: exact text to find (verbatim from read_file output). Omit when using 'edits'."),
                Optional("replace", "string", "Single edit: replacement text. Omit when using 'edits'."),
                EditsArrayParam()));

           // ── run_shell ────────────────────────────────────────────────────
            tools.Add(MakeTool("run_shell",
                "Execute a shell command and return its output. " +
                "The output (stdout and stderr together, as UTF-8 text) comes back inline in this tool's result — very long " +
                "output is shortened with the full text kept for recall_cache — so redirecting it to a file and reading the " +
                "file back is unnecessary. A > or 2> redirect you do need writes UTF-8. " +
                "Commands run via powershell.exe. Default timeout: 300s for builds, tests, restores and package installs " +
                "(dotnet build/test/restore/publish/pack/run/ef, msbuild, npm/pnpm/yarn install/ci/run/test/build, nuget restore, vstest.console), " +
                "60s for everything else; pass timeout_seconds when a command legitimately needs longer. " +
                "Use this for git commands, one-off scripts, and operations no other tool covers. " +
                "Quote paths in assignments ($p = 'C:\\dir\\file.txt'): PowerShell runs an unquoted path as a command. " +
                "Start-Process -Wait also waits for every descendant, including build servers (VBCSCompiler) that outlive dotnet build/publish, " +
                "so run builds directly (& dotnet publish ...; check $LASTEXITCODE) rather than through Start-Process -Wait. " +
                "Child processes started by the command are terminated when the call returns unless detach=true " +
                "(e.g. Start-Process an app you check in a later call; stop it yourself when done). " +
                "Do NOT use run_shell to list, search, or find files — use list_files for enumeration, " +
                "find_in_files for content search across files, or grep_file for content search in a known file. " +
                "Use run_build for build commands and run_tests for tests.",
                Required("command", "string", "The shell command to execute"),
                Optional("timeout_seconds", "integer", "Override the default command timeout in seconds. Use when a command legitimately needs longer than its default. Omit or pass 0/negative to use the default (300s for build/test/restore/install commands via DEVMIND_SHELL_TIMEOUT, 60s otherwise via DEVMIND_SHELL_TIMEOUT_SHORT)."),
                Optional("detach", "boolean", "When true, processes the command starts keep running after the call returns (default false: they are terminated on return). A timeout still kills them.")));

            // ── grep_file ────────────────────────────────────────────────────
            tools.Add(MakeTool("grep_file",
                "Search a single file for lines matching a pattern (case-insensitive substring; " +
                "'|' separates OR alternatives; no other regex syntax). " +
                "Returns matching lines with 1-based line numbers. Capped at 50 matches. " +
                "Use grep_file to locate code, then read_file with a targeted range, then patch_file. " +
                "Prefer grep_file + targeted read_file over sequential full-file reads.",
                Required("pattern", "string", "Search text: case-insensitive substring; '|' separates OR alternatives; no other regex. Metacharacters like \\ ^ $ * + ? ( ) [ ] { } . match literally and will usually find nothing."),
                Required("filename", "string", "Absolute file path — e.g., 'C:\\Projects\\MyApp\\Services\\UserService.cs'. Always pass the full absolute path that list_files or find_in_files returned; do not shorten to just the filename."),
                Optional("start_line", "integer", "1-based start line to restrict the search window"),
                Optional("end_line", "integer", "1-based end line to restrict the search window")));

            // ── find_in_files ────────────────────────────────────────────────
            tools.Add(MakeTool("find_in_files",
                "Search across multiple files by glob pattern for lines matching a text pattern. " +
                "Pattern is a case-insensitive SUBSTRING with one extension: '|' separates OR " +
                "alternatives. Other regex syntax is NOT supported. " +
                "Returns filename:line:content for each hit, capped at 100 results. " +
                "Use find_in_files when you need to know where something is used across the project. " +
                "Use grep_file when you already know which file to search. " +
                "Requires a content search pattern — cannot be used for bare file enumeration; use list_files for that.",
                Required("pattern", "string", "Search text: case-insensitive substring; '|' separates OR alternatives; no other regex. Metacharacters like \\ ^ $ * + ? ( ) [ ] { } . match literally and will usually find nothing."),
                Required("glob", "string", "Glob pattern to match files (e.g., '*.cs', 'Services/*.cs'). Use '**/*.cs' to recurse."),
                Optional("start_line", "integer", "1-based start line to restrict the search window within each file"),
                Optional("end_line", "integer", "1-based end line to restrict the search window within each file")));

            // ── delete_file ──────────────────────────────────────────────────
            tools.Add(MakeTool("delete_file",
                "Delete a file from disk. Use only when explicitly asked to remove a file. " +
                "Do not use delete_file speculatively — only when the task requires file removal.",
                Required("filename", "string", "Absolute file path — e.g., 'C:\\Projects\\MyApp\\Services\\UserService.cs'. Always pass the full absolute path that list_files or find_in_files returned; do not shorten to just the filename.")));

            // ── rename_file ──────────────────────────────────────────────────
            tools.Add(MakeTool("rename_file",
                "Rename or move a file on disk. The old file is closed in the editor and the new file is opened. " +
                "Does not update references in other files — use find_in_files + patch_file to update imports.",
                Required("old_filename", "string", "Current absolute file path — e.g., 'C:\\Projects\\MyApp\\Services\\OldName.cs'. Always pass the full absolute path that list_files or find_in_files returned."),
                Required("new_filename", "string", "New absolute file path — e.g., 'C:\\Projects\\MyApp\\Services\\NewName.cs'.")));

            // ── diff_file ────────────────────────────────────────────────────
            tools.Add(MakeTool("diff_file",
                "Show all changes made to a file during this conversation as a unified-style diff. " +
                "Use diff_file after multiple patches to verify cumulative changes before confirming task completion. " +
                "Information-gathering only — does not modify files.",
                Required("filename", "string", "Absolute file path — e.g., 'C:\\Projects\\MyApp\\Services\\UserService.cs'. Always pass the full absolute path that list_files or find_in_files returned; do not shorten to just the filename.")));

           // ── run_tests ────────────────────────────────────────────────────
            tools.Add(MakeTool("run_tests",
                "Run dotnet test and return structured pass/fail results. " +
                "Output is compact — only failed tests show details. " +
                "Use run_tests after making changes to verify correctness. " +
                "It builds the test project and its references first, so it always tests your latest edits; " +
                "a build failure is returned instead of test results. A test that hangs for 45s is killed and named. " +
                "Default timeout is 300s (overridable via timeout_seconds or DEVMIND_SHELL_TIMEOUT env var). " +
                "If tests fail, fix the code with patch_file and run_tests again.",
                Optional("project", "string", "Project file name (e.g., 'MyProject.csproj') or its path (relative to the working directory or absolute). If omitted, the FIRST top-level .csproj file in the working directory is used — omitting does NOT run the whole suite, and the call fails if the working directory has no top-level .csproj files. To run a specific project, pass its name or path."),
                Optional("filter", "string", "Test filter expression (e.g., 'FullyQualifiedName~SomeTest' or 'ClassName.MethodName')"),
                Optional("timeout_seconds", "integer", "Override the default timeout in seconds. Use for large test suites. Omit or pass 0/negative to use the default (from DEVMIND_SHELL_TIMEOUT env var or 300s fallback).")));

            // ── scratchpad ───────────────────────────────────────────────────
            tools.Add(MakeTool("scratchpad",
                "Track your state across turns. Use to record your current goal, files being edited, " +
                "status (PLANNING/PATCHING/BUILDING/DONE), last action, and next step. " +
                "Format: Goal, Files, Status, Last, Next — one line each.",
                Required("content", "string", "Scratchpad content for state tracking")));

            // ── task_done ────────────────────────────────────────────────────
            tools.Add(MakeTool("task_done",
                "Signal that the current task is complete. " +
                "EVERY task ends with task_done — this is the only valid way to finish. " +
                "There is no exception for short tasks, simple questions, or single-file reads. " +
                "After you have the answer, your final action MUST be task_done with the answer in the summary parameter. " +
                "Do NOT type the final answer as prose and stop — that is not a completion, that is an abandoned task. " +
                "For code-change tasks, emit task_done only when all steps are finished " +
                "(code applied, build verified, tests passing) — do not emit mid-task. " +
                "For read-only tasks (answering questions, searching, summarizing, looking up information), " +
                "emit task_done as soon as you have the answer — " +
                "do not continue probing, but also do not skip task_done.",
                Optional("summary", "string",
                    "Required for read-only tasks: place the actual answer to the user's question here. " +
                    "For code-change tasks: brief summary of what was accomplished.")));

            // ── ask_caller ───────────────────────────────────────────────────
            tools.Add(MakeTool("ask_caller",
                "Pause the task and ask the delegating caller questions you cannot answer yourself. " +
                "Use ONLY when you are blocked on a consequential decision (data semantics, destructive " +
                "changes, conflicting requirements), or when the same failure keeps recurring after you " +
                "researched it (LSP tools, query_library, web_search). NOT for minor choices — make a " +
                "reasonable assumption and note it in your task_done summary instead. " +
                "The task ends in a needs_input state; the caller answers and resumes this conversation " +
                "with full context, so asking a good question is cheap — guessing wrong is expensive. " +
                "Lead with findings: fill 'tried' before you write 'questions', because the caller " +
                "has not read this code and answers from what you send it.",
                Required("questions", "string", "1-3 specific, numbered questions the caller can answer directly."),
                Required("tried", "string",
                    "Your findings first: what you established, naming files and lines, then what you " +
                    "tried, what each attempt produced, and why it did not resolve the blocker. " +
                    "Questions with nothing established behind them cannot be answered.")));

            // ── recall_memory ─────────────────────────────────────────────────
            tools.Add(MakeTool("recall_memory",
                "Recall previously saved knowledge about a topic. Returns the content of a memory " +
                "topic file. Use this when you need context about a project convention, debugging " +
                "insight, or file purpose that was saved in a previous session. " +
                "Call list_memory_topics first if you're not sure what topics are available.",
                Required("topic", "string", "The topic slug to recall (e.g., 'auth-system', 'build-quirks')")));

            // ── save_memory ──────────────────────────────────────────────────
            tools.Add(MakeTool("save_memory",
                "Save knowledge that should persist across sessions. Only save when the user asks you " +
                "to or agrees to it — never on your own initiative; if something seems worth keeping, " +
                "ask the user first. In the TUI the user is asked to confirm each save and to choose " +
                "this folder or global (all folders). Never claim something was saved unless this " +
                "tool's result says it was saved. Topics are overwritten if they already exist — " +
                "include all relevant content, not just additions.",
                Required("topic", "string", "Slug for the topic (e.g., 'auth-system', 'build-quirks')"),
                Required("content", "string", "The knowledge to save — conventions, insights, patterns"),
                Optional("description", "string", "Short one-line description for the memory index")));

            // ── list_memory_topics ────────────────────────────────────────────
            tools.Add(MakeTool("list_memory_topics",
                "List all available memory topics with their descriptions from the memory index. " +
                "Use this to see what knowledge has been saved in previous sessions before " +
                "recalling a specific topic."));

            // ── search_memory ────────────────────────────────────────────────
            tools.Add(MakeTool("search_memory",
                "Search ACROSS all memory topic files for lines matching a pattern " +
                "(case-insensitive substring; '|' separates OR alternatives — same semantics as grep_file). " +
                "Returns topic:line: content hits. Use this to find which topic covers a subject " +
                "when the topic slug isn't obvious, then recall_memory the matching topic.",
                Required("pattern", "string", "Search pattern (case-insensitive substring; '|' separates OR alternatives)")));

            // ── query_library ────────────────────────────────────────────────
            tools.Add(MakeTool("query_library",
                "Semantic (RAG) search over the document library — ingested reference documents " +
                "(framework guides, API references, design docs). Returns provenance-labelled excerpts. " +
                "Use this for framework/reference questions (e.g. React hooks rules, TypeScript patterns) " +
                "instead of guessing from memory. If the library is not configured or has no coverage, " +
                "the result says so — then proceed with your own knowledge or web_search.",
                Required("question", "string", "Natural-language question to retrieve reference excerpts for"),
                Optional("top_k", "integer", "Number of excerpts to retrieve (default 6)"),
                Optional("doc_filter", "string",
                    "Optional case-insensitive document-name filter. Restricts candidates to documents whose name contains " +
                    "the value (top_k is computed over the filtered set, not trimmed afterward). A leading '!' inverts: " +
                    "exclude documents whose name contains the remainder. " +
                    "Examples: doc_filter: \"InstallationGuide\" (only that doc family), doc_filter: \"!SDK\" " +
                    "(everything except the SDK corpus). Omit or leave empty for the whole library.")));

            // ── list_files ───────────────────────────────────────────────────
            tools.Add(MakeTool("list_files",
                "List files matching a glob pattern under the project root. Returns absolute paths, " +
                "alphabetically sorted, capped at 200 results. " +
                "Use this to enumerate files by name or extension when you need to know what files exist " +
                "before reading them — for example, before read_file when you are unsure of the exact filename, " +
                "or to survey all files of a given type. " +
                "Skips build artifacts (bin, obj) and version control metadata (.vs, .git, node_modules, packages) automatically. " +
                "Do NOT use run_shell with dir/ls/find just to enumerate files — use list_files instead.",
                Required("glob", "string",
                    "Glob pattern to match files (e.g., '*.cs' for all C# files, 'Services/*.cs' for files in Services/, " +
                    "'Test*.cs' for files starting with Test). Required — always specify a pattern."),
                Optional("recursive", "boolean",
                    "If true (default), searches all subdirectories. If false, only the project root directory.")));

            // ── run_build ────────────────────────────────────────────────────
            tools.Add(MakeTool("run_build",
                "Run the project build command. Call this after ANY code change (patch_file or create_file). " +
                "The build command is auto-detected from the working directory: VSIX projects " +
                "(detected via .vsixmanifest) use MSBuild with /p:DeployExtension=false; Node projects " +
                "(package.json) use npm/bun run build; other projects use dotnet build against the first " +
                ".sln/.slnx (or .csproj) found. " +
                "No parameters needed — the system knows the correct build command."));

            // ── LSP tools (per-extension language servers) ─────────────────
            tools.Add(MakeTool("get_diagnostics",
                "Return errors and warnings for a source file without a full build. " +
                ".cs uses csharp-ls; .ts/.tsx/.js/.jsx uses typescript-language-server.",
                Required("filename", "string",
                    "Absolute path to a .cs, .ts, .tsx, .js, or .jsx file.")));

            tools.Add(MakeTool("go_to_definition",
                "Navigate to the definition of the symbol at the given position. " +
                "Returns file:line:column. Line and character are 1-based.",
                Required("filename", "string", "Absolute path to a supported source file."),
                Required("line", "integer", "1-based line number."),
                Required("character", "integer", "1-based character (column) position.")));

            tools.Add(MakeTool("find_references",
                "Find all references to the symbol at the given position. Line and character are 1-based.",
                Required("filename", "string", "Absolute path to a supported source file."),
                Required("line", "integer", "1-based line number."),
                Required("character", "integer", "1-based character (column) position.")));

            tools.Add(MakeTool("hover",
                "Return type signature and documentation for the symbol at the given position. " +
                "Line and character are 1-based.",
                Required("filename", "string", "Absolute path to a supported source file."),
                Required("line", "integer", "1-based line number."),
                Required("character", "integer", "1-based character (column) position.")));

            tools.Add(MakeTool("find_symbol",
                "Find a type or member across the whole solution by name (semantic, solution-wide). " +
                "Use this to answer \"where is X defined?\" when you do NOT already have a file+position — " +
                "prefer it over find_in_files text search for locating a type or member. " +
                "Returns kind, name, file:line:col, and containing type, capped at 50.",
                Required("query", "string", "Symbol name or substring to search for (e.g. \"LanguageServerHost\", \"GetDiagnostics\")."),
                Optional("max_results", "integer", "Max results (default 50, capped at 100)."),
                Optional("language", "string", "Language to search: \"csharp\" (default) or \"typescript\"."),
                Optional("path", "string", "Optional file OR directory inside the solution to search. " +
                    "Omitted, the search is scoped to the session working directory's solution, which " +
                    "may be a different repository than the one you are asking about.")));

            // ── Web tools ────────────────────────────────────────────────────
            tools.Add(MakeTool("web_search",
                "Search the web. Returns a ranked list of results with title, URL, and snippet. " +
                "Use for looking up documentation, APIs, error messages, or any information " +
                "that requires current web content.",
                Required("query", "string", "Search query string."),
                Optional("max_results", "integer", "Maximum number of results to return (default 10, max 20).")));

           tools.Add(MakeTool("web_fetch",
                "Fetch a URL and return its content as clean text. HTML is stripped to readable text; " +
                "PDFs and Office documents are converted to Markdown. " +
                "Use for reading documentation pages, GitHub files, API references, papers, or vendor support articles. " +
                "Returns at most 8,000 characters per call. When more remains, the result ends with " +
                "\"[web_fetch: showing characters A-B of N. Call web_fetch again with the same url and offset=B to continue.]\" — " +
                "call again with that offset to read the next page (later pages come from a short-lived cache, not a re-fetch).",
                Required("url", "string", "URL to fetch."),
                Optional("offset", "integer", "Character offset to start from (default 0). Use the offset named in the previous page's footer.")));

            // ── Microsoft Learn tools (learn.microsoft.com via the hosted Learn MCP server) ──
            tools.Add(MakeTool("learn_search",
                "Search official Microsoft documentation (learn.microsoft.com). Returns up to 10 results " +
                "with title, URL, and excerpt. Prefer this over web_search for .NET, C#, Azure, SQL Server, " +
                "and other Microsoft/Azure API documentation questions — it returns authoritative, curated docs.",
                Required("query", "string", "Search query string."),
                Optional("max_results", "integer", "Maximum number of results to return (default 10, max 10).")));

            tools.Add(MakeTool("learn_fetch",
                "Fetch a specific learn.microsoft.com page and return its content as markdown. " +
                "Use after learn_search to read a full article, or when you have a direct learn.microsoft.com URL. " +
                "Prefer over web_fetch for Microsoft documentation pages — it returns clean markdown.",
                Required("url", "string", "learn.microsoft.com URL to fetch.")));

            tools.Add(MakeTool("learn_code_search",
                "Search official Microsoft code samples. Returns up to 10 results with title, URL, " +
                "and code excerpt. Prefer this over web_search when looking for .NET, C#, or Azure code " +
                "examples — it returns curated, official samples.",
                Required("query", "string", "Search query string."),
                Optional("max_results", "integer", "Maximum number of results to return (default 10, max 10).")));

            // ── run_sql ────────────────────────────────────────────────────
            tools.Add(MakeTool("run_sql",
                "Execute a read-only SQL query against a database. " +
                "Providers: SQL Server, and SQLite when the connection string is clearly SQLite (a Filename key, or a " +
                "Data Source of :memory: or a .db / .sqlite / .sqlite3 file) — SQLite is always opened read-only and a " +
                "missing file is not created. Any other string is treated as SQL Server. " +
                "Only SELECT statements are allowed by default. " +
                "Results are returned as a compact text table. " +
                "If the query returns more rows than maxRows, only the first maxRows are shown " +
                "with a 'showing X of N' note. " +
                "The connection is resolved in precedence order: explicit connection_string, then " +
                "named connection_name (devmind.json sqlConnections), then appsettings.json (DefaultConnection). " +
                "If no connection is configured (named connection or an appsettings in the working dir), the connection " +
                "string is typically in the target repo's appsettings.json or appsettings.Development.json under " +
                "ConnectionStrings:DefaultConnection — read it and pass it as connectionString. " +
                "The connection string is never logged or echoed.",
                Required("query", "string", "SQL SELECT statement to execute (read-only)."),
                Optional("connection_string", "string", "Full connection string, used verbatim (overrides connection_name and appsettings). e.g. read from the target repo's appsettings.json ConnectionStrings:DefaultConnection. Never logged or echoed."),
                Optional("connection_name", "string", "Connection string name/key from devmind.json sqlConnections. Blank uses DefaultConnection from appsettings.json."),
                Optional("max_rows", "integer", "Maximum rows to return (default 100)."),
                Optional("command_timeout", "integer", "Command timeout in seconds (default 30)."),
                Optional("allow_write", "boolean", "Allow non-SELECT statements (default false — read-only).")));

            // ── debug ────────────────────────────────────────────────────────
            // Hand-built (not MakeTool) because it needs an enum command plus a nested
            // command-specific args object — shapes the flat Required/Optional helpers can't express.
            tools.Add(MakeDebugTool());

            // ── recall_cache / list_cache ──────────────────────────────────────
            tools.Add(MakeTool("recall_cache",
                "Retrieve the full content of a compacted or excerpted tool result from the nearline cache. " +
                "Accepts a breadcrumb handle (e.g. nl-7) or a cache key (e.g. read:file.cs, tool:call_3). " +
                "Use when a breadcrumb or excerpt marker references cached content you need to inspect.",
                Required("handle", "string", "The cache handle from a breadcrumb (\"nl-7\") or a cache key (\"read:file.cs\").")));

            tools.Add(MakeTool("list_cache",
                "List every entry currently recallable from the nearline cache (handle, key, and a one-line description of the content). " +
                "Use this when a breadcrumb or summary indicates content was compacted away and you need to find the right handle to recall."));

            // ── view_image ───────────────────────────────────────────────────
            tools.Add(MakeTool("view_image",
                "Look at an image file (PNG, JPEG, GIF, WebP or BMP, up to 10 MB), a video clip (MP4, MOV, M4V, WebM, MKV or AVI, up to 64 MB), " +
                "or pages of a PDF. It is attached to your NEXT request only, once — call view_image again to look at it again " +
                "(also when a placeholder says it was removed from context). One file per call; to go through a folder, list_files it " +
                "and call view_image for several files in one response (at most 10 images per response, at most 2 clips). Clips are " +
                "sampled at 2 frames a second with no sound, so very fast motion can be missed. For a PDF, pass pages: each page " +
                "is one image and counts toward that limit; omit pages to get the PDF's page count. To read a PDF's text use read_pdf " +
                "first; view_image is for its layout, figures, tables or scanned pages.",
                Required("path", "string", "Absolute path of the image, video clip or PDF file (as list_files returned it); relative paths resolve like read_file's."),
                Optional("pages", "string", "PDFs only: the page or page range to view, e.g. \"3\" or \"2-5\" (\"all\" for every page). Omit to get the page count. Ignored for image files.")));

            // ── read_pdf ─────────────────────────────────────────────────────
            tools.Add(MakeTool("read_pdf",
                "Read a PDF's text layer — the first choice for any PDF. Omit pages to get the page count, which pages have " +
                "text and which are scanned (no text layer — look at those with view_image and pages). With pages, returns " +
                "each page's text under a '--- page N ---' line, up to " +
                ReadPdfTool.MaxOutputChars.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " characters per call; " +
                "a longer range ends with a note naming the pages to read next. Never extract or render PDFs with Python or " +
                "other shell tools.",
                Required("path", "string", "Absolute path of the PDF file (as list_files returned it); relative paths resolve like read_file's."),
                Optional("pages", "string", "The page or page range to read, e.g. \"3\" or \"2-5\" (\"all\" for every page). Omit for the page count and the text/scanned page lists.")));

            return tools;
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        /// <summary>
        /// Builds the <c>debug</c> tool: an enum <c>command</c> plus an optional nested
        /// <c>args</c> object whose fields depend on the command. Mirrors the /debug slash command.
        /// </summary>
        private static JObject MakeDebugTool()
        {
            var argsProperties = new JObject
            {
                ["project"]     = PropSchema("string",  "launch: path to the .csproj/.fsproj (or its directory) to build and launch under the debugger."),
                ["pid_or_name"] = PropSchema("string",  "attach: process id (e.g. \"40948\") or process name (e.g. \"MyApp\") to attach to."),
                ["file"]        = PropSchema("string",  "break: absolute source file path for the breakpoint."),
                ["line"]        = PropSchema("integer", "break: 1-based line number for the breakpoint."),
                ["variable"]    = PropSchema("string",  "inspect: name of the variable to inspect in the current stopped frame."),
                ["expression"]  = PropSchema("string",  "eval: expression to evaluate in the current stopped frame.")
            };

            var argsSchema = new JObject
            {
                ["type"] = "object",
                ["description"] = "Command-specific arguments. launch: {project}. attach: {pid_or_name}. " +
                    "break: {file, line}. inspect: {variable}. eval: {expression}. " +
                    "continue/step/stepin/stepout/stack/clear_breaks/detach/stop take no args.",
                ["properties"] = argsProperties,
                ["additionalProperties"] = false
            };

            var commandSchema = new JObject
            {
                ["type"] = "string",
                ["enum"] = new JArray("launch", "attach", "break", "clear_breaks", "continue", "step",
                    "stepin", "stepout", "inspect", "stack", "eval", "detach", "stop"),
                ["description"] = "The debug operation to perform."
            };

            var parameters = new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject
                {
                    ["command"] = commandSchema,
                    ["args"] = argsSchema
                },
                ["required"] = new JArray("command"),
                ["additionalProperties"] = false
            };

            return new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = "debug",
                    ["description"] =
                        "Drive an interactive DAP debugging session via netcoredbg — the same engine as the /debug slash command. " +
                        "Launch a project or attach to a running process, set/clear breakpoints, control execution " +
                        "(continue/step/stepin/stepout), and inspect program state (stack, inspect a variable, eval an expression) " +
                        "while stopped. Breakpoint hits and debuggee output stream to the transcript. " +
                        "Commands: launch {project}; attach {pid_or_name}; break {file, line}; clear_breaks; continue; step; " +
                        "stepin; stepout; inspect {variable}; stack; eval {expression}; detach; stop. " +
                        "Set breakpoints before launch/attach; inspect/stack/eval require the debuggee to be stopped at a breakpoint or step. " +
                        "AVAILABILITY: TUI only — the console/headless skin has no debugger and returns an error for every debug call, " +
                        "so never plan a task around one in a non-TUI run. " +
                        "LIFECYCLE (required): you MUST end any debug session you started with detach or stop before you call task_done, " +
                        "so you never leave netcoredbg attached to a stranded process.",
                    ["parameters"] = parameters
                }
            };
        }

        private static JObject PropSchema(string type, string description)
        {
            return new JObject
            {
                ["type"] = type,
                ["description"] = description
            };
        }

        private static JObject MakeTool(string name, string description, params JProperty[] properties)
        {
            var requiredArr = new JArray();
            var propsObj = new JObject();

            foreach (var prop in properties)
            {
                propsObj.Add(prop);
                // Properties whose description does not start with "[optional]" are required
                var propObj = (JObject)prop.Value;
                if (propObj["description"]?.ToString().StartsWith("[optional]") != true)
                {
                    requiredArr.Add(prop.Name);
                }
            }

            var parameters = new JObject
            {
                ["type"] = "object",
                ["properties"] = propsObj
            };

            if (requiredArr.Count > 0)
            {
                parameters["required"] = requiredArr;
            }

            // additionalProperties = false for strict schema compliance
            parameters["additionalProperties"] = false;

            return new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = name,
                    ["description"] = description,
                    ["parameters"] = parameters
                }
            };
        }

        private static JProperty Required(string name, string type, string description)
        {
            return new JProperty(name, new JObject
            {
                ["type"] = type,
                ["description"] = description
            });
        }

        private static JProperty Optional(string name, string type, string description)
        {
            return new JProperty(name, new JObject
            {
                ["type"] = type,
                ["description"] = "[optional] " + description
            });
        }

        /// <summary>The <c>edits</c> array-of-{find,replace} parameter for batched patch_file calls.</summary>
        private static JProperty EditsArrayParam()
        {
            return new JProperty("edits", new JObject
            {
                ["type"] = "array",
                ["description"] = "[optional] Batch of edits applied to this file in ONE atomic call — " +
                    "strongly preferred whenever a file needs several changes (one call, not many). Each item " +
                    "is a {find, replace} pair. When provided, the top-level find/replace are ignored.",
                ["items"] = new JObject
                {
                    ["type"] = "object",
                    ["properties"] = new JObject
                    {
                        ["find"]    = PropSchema("string", "Exact text to find (verbatim from read_file output)."),
                        ["replace"] = PropSchema("string", "Replacement text.")
                    },
                    ["required"] = new JArray("find", "replace"),
                    ["additionalProperties"] = false
                }
            });
        }
    }
}
