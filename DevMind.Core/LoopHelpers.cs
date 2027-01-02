// File: LoopHelpers.cs  v1.2
// Copyright (c) iOnline Consulting LLC. All rights reserved.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace DevMind
{
    /// <summary>
    /// Pure static helpers extracted from the agentic loop driver.
    /// No WPF or VS-SDK dependencies — safe for use in DevMind.Core.
    /// </summary>
    public static class LoopHelpers
    {
        private static string _cachedMSBuildPath;

        /// <summary>
        /// Returns true if the shell command would execute (run) a program or test host.
        /// This is the denylist used by <c>BufferedAgenticHost.NoExecute</c>: when set, these
        /// specific invocations are blocked. Build commands are NOT considered execution.
        ///
        /// The denylist is deliberately named and bypassable (cmd /c, encoded commands,
        /// Start-Process). The guarantee is the LAYER (three spawn surfaces gated), not
        /// an exhaustive pattern — callers should state the denylist plainly in the tool
        /// description and error message.
        /// </summary>
        public static bool IsExecutableCommand(string command)
        {
            if (string.IsNullOrEmpty(command)) return false;
            string cmd = command.Trim().ToLowerInvariant();

            // dotnet run / dotnet exec / dotnet test — explicit run/exec/test invocations.
            if (cmd.Contains("dotnet run") || cmd.Contains("dotnet exec") || cmd.Contains("dotnet test"))
                return true;

            // Script interpreters — ANY invocation. `python --version` is technically
            // inspection, but any invocation of a script interpreter can execute code, so
            // we err on the safe side and deny all (see the classifier tests for this
            // deliberately-ambiguous case). First-word prefix so unrelated prose that
            // merely contains the word later does not match.
            if (WordPrefix(cmd, "python") || WordPrefix(cmd, "node") || WordPrefix(cmd, "deno")
                || WordPrefix(cmd, "bun") || WordPrefix(cmd, "npx"))
                return true;

            // npm/yarn dev-server and test runs — `npm run build` is a BUILD and must stay
            // allowed (see the classifier tests); only test/start/serve are execution.
            if (cmd.StartsWith("npm test") || cmd.StartsWith("npm run test")
                || cmd.StartsWith("npm run start") || cmd.StartsWith("npm run serve")
                || cmd.StartsWith("yarn test") || cmd.StartsWith("yarn start") || cmd.StartsWith("yarn serve"))
                return true;

            // Executables / scripts run directly. A per-token extension check, NOT a raw
            // substring: a substring match on ".exe" would fire on a path anywhere in the
            // argument list (e.g. `git log --grep foo.exe`), while a command token that
            // ends in an executable/script extension is what we actually want to deny
            // (`.\foo.exe`, `dotnet foo.dll`, `powershell .\script.ps1`).
            foreach (string tok in TokenizeForExecCheck(cmd))
            {
                if (tok.EndsWith(".exe", StringComparison.Ordinal)
                    || tok.EndsWith(".dll", StringComparison.Ordinal)
                    || tok.EndsWith(".apphost", StringComparison.Ordinal)
                    || tok.EndsWith(".ps1", StringComparison.Ordinal)
                    || tok.EndsWith(".bat", StringComparison.Ordinal)
                    || tok.EndsWith(".cmd", StringComparison.Ordinal))
                    return true;
            }

            // Download-then-execute patterns (PowerShell).
            if ((cmd.Contains("iwr") || cmd.Contains("invoke-webrequest"))
                && (cmd.Contains("iex") || cmd.Contains("invoke-expression")))
                return true;

            return false;
        }

        private static bool WordPrefix(string lowerCmd, string word)
        {
            int firstSpace = lowerCmd.IndexOf(' ');
            string firstWord = firstSpace < 0 ? lowerCmd : lowerCmd.Substring(0, firstSpace);
            return firstWord.StartsWith(word, StringComparison.Ordinal);
        }

        private static string[] TokenizeForExecCheck(string lowerCmd)
        {
            // Strip quotes so "C:\path\with space\app.exe" tokenizes as one token.
            return lowerCmd
                .Replace("\"", " ")
                .Split(new[] { ' ', '\t', '\r', '\n', ';', '|' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>
        /// After the executor processes tool calls, injects tool result messages into
        /// conversation history so the model sees the outcome on the next turn.
        /// </summary>
        public static void InjectToolResultMessages(ILlmClient llmClient,
            List<ToolCallResult> toolCalls, ExecutionResult result, List<ResponseBlock> executedBlocks)
        {
            foreach (var tc in toolCalls)
            {
                string resultContent = BuildToolResultContent(tc, result, executedBlocks);
                llmClient.AddToolResultMessage(tc.Id, resultContent, tc.Name);
            }
        }

        /// <summary>
        /// A write tool's success text followed by the write-time lint lines ("[LINT] ...") for
        /// the files it wrote (H-19). Unchanged when no rule fired, so a clean write's result is
        /// byte-identical to what it always was.
        /// </summary>
        private static string WithLintNotes(string body, IEnumerable<string> paths, ExecutionResult result)
        {
            if (result.LintNotes == null || result.LintNotes.Count == 0 || paths == null) return body;
            var sb = new StringBuilder(body);
            foreach (string p in paths.Distinct(StringComparer.OrdinalIgnoreCase))
                if (result.LintNotes.TryGetValue(p, out List<string> notes))
                    foreach (string n in notes)
                        sb.Append('\n').Append(n);
            return sb.ToString();
        }

        /// <summary>
        /// web_fetch's ToolResultContents key: the url for the first page (the key it always had),
        /// "url @offset=N" for a later page, so two pages of one URL in a turn stay distinct.
        /// Nothing parses this key back into a URL; it labels the result (training log) and is
        /// the fallback lookup when a call has no id.
        /// </summary>
        public static string WebFetchResultKey(string url, int offset)
            => offset > 0 ? $"{url ?? ""} @offset={offset}" : url ?? "";

        /// <summary>
        /// Builds the result content string for a single tool call based on the execution result.
        /// </summary>
        public static string BuildToolResultContent(ToolCallResult tc, ExecutionResult result,
            List<ResponseBlock> executedBlocks)
        {
            // H-53/H-54: the call was not run — its argument error IS the result.
            if (tc.ArgumentError != null)
                return $"[TOOL ERROR] {tc.ArgumentError}";

            // H-55: read-side results filed under this call's own id win over the
            // filename-keyed map, where a grep and a read of one file overwrote each other.
            if (tc.ResultId != null && result.ToolResultsByCallId != null &&
                result.ToolResultsByCallId.TryGetValue(tc.ResultId, out string callContent))
                return callContent;

            // External MCP tools have open-ended names, so they cannot be switch cases. Their
            // results are keyed by tool_call id (McpToolName.ResultKey), not by an argument.
            if (McpToolName.TryParse(tc.Name, out _, out _))
            {
                if (result.ToolResultContents != null &&
                    result.ToolResultContents.TryGetValue(McpToolName.ResultKey(tc.ResultId), out string mcpContent))
                    return mcpContent;
                if (result.Errors != null && result.Errors.Count > 0)
                    return $"[MCP call failed: {string.Join("; ", result.Errors)}]";
                return "[MCP result not available]";
            }

            switch (tc.Name)
            {
                case "read_file":
                case "grep_file":
                case "diff_file":
                    {
                        string key = tc.Arguments?.TryGetValue("filename", out string fn) == true ? fn : null;
                        if (key != null && result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue(key, out string fileContent))
                            return fileContent;
                        return "[File content not available]";
                    }

                case "find_in_files":
                    {
                        string key = tc.Arguments?.TryGetValue("glob", out string g) == true ? g : null;
                        if (key != null && result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue(key, out string findContent))
                            return findContent;
                        return "[Search results not available]";
                    }

                case "list_files":
                    {
                        string key = tc.Arguments?.TryGetValue("glob", out string lg) == true ? lg : null;
                        if (key != null && result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue(key, out string listContent))
                            return listContent;
                        return "[ERROR: list_files result not captured]";
                    }

                case "patch_file":
                    {
                        // ExecutionResult.Errors can hold errors from OTHER tools executed in the
                        // same iteration, so only attribute entries this tool owns: every
                        // producer site in AgenticExecutor records patch failures under one of
                        // the two prefixes below (resolve/apply failure-or-throw, and user
                        // cancel/reject), so the filter is exhaustive.
                        var patchErrors = result.Errors != null
                            ? result.Errors.Where(e =>
                                e.StartsWith("[PATCH-FAILED:", StringComparison.Ordinal) ||
                                e.StartsWith("[PATCH-SKIPPED:", StringComparison.Ordinal) ||
                                // Plan mode's refusal: without it the model was told the
                                // find-text matched nothing.
                                e.StartsWith("[PATCH-REFUSED:", StringComparison.Ordinal))
                              .ToList()
                            : null;

                        string patchBody = null;
                        if (result.PatchedPaths != null && result.PatchedPaths.Count > 0)
                        {
                            // Success header plus any post-patch context echoes (fresh view around
                            // each edit) so the model can patch again without a separate READ.
                            // Keyed by full path. Byte-identical to the historical output when
                            // nothing failed.
                            string header = $"[PATCH applied to {string.Join(", ", result.PatchedPaths)}]";
                            var echoes = new StringBuilder();
                            foreach (var p in result.PatchedPaths.Distinct())
                                if (result.ToolResultContents != null &&
                                    result.ToolResultContents.TryGetValue(p, out string ctx) &&
                                    !string.IsNullOrEmpty(ctx))
                                    echoes.Append('\n').Append(ctx);
                            patchBody = echoes.Length > 0 ? header + "\n" + echoes.ToString().TrimStart('\n') : header;
                        }

                        if (patchErrors != null && patchErrors.Count > 0)
                        {
                            // Always report the failures, whether or not anything also succeeded:
                            // a previous version returned the success header alone on a partial
                            // success, telling the model the call worked and never naming the
                            // file that did not change. Cite PatchesFailed as a cross-check on
                            // the listed errors for a model that cannot see the transcript.
                            string failureLine = patchErrors.Count == result.PatchesFailed
                                ? $"[PATCH-FAILED: {string.Join("; ", patchErrors)}]"
                                : $"[PATCH-FAILED: {string.Join("; ", patchErrors)} ({patchErrors.Count} of {result.PatchesFailed} recorded patch failures shown)]";
                            return patchBody != null
                                ? WithLintNotes(patchBody + "\n" + failureLine, result.PatchedPaths, result)
                                : failureLine;
                        }

                        if (patchBody != null)
                            return WithLintNotes(patchBody, result.PatchedPaths, result);

                        // Nothing was patched and no patch failure was recorded. Do NOT report
                        // this as "[PATCH processed]" — that reads as success for a call that
                        // did nothing. The realistic cause is that the patch's find-text matched
                        // nothing, so no patch block resolved and the executor returned early
                        // without touching any file.
                        return $"[PATCH_FILE FAILED: no file was patched. The patch's find-text matched nothing in the target file, so no patch block resolved and the file was NOT modified. Re-READ the file and retry with the exact current text.]";
                    }

                case "create_file":
                    if (result.FilesCreated != null && result.FilesCreated.Count > 0)
                        return WithLintNotes($"[File created: {string.Join(", ", result.FilesCreated)}]", result.FilesCreated, result);
                    // Nothing was written — the host returned null (path outside the
                    // allowed write roots, write guard, pending merge conflict) or threw.
                    // MUST be reported as a failure: "[File created]" made an agent
                    // believe the file existed and retry against a file that was never
                    // written. (Hosts return null only on refusal — there is no
                    // "succeeded but empty" case, so this branch is pure failure.)
                    return BuildWriteFailure(
                        "create_file",
                        GetToolPathArg(tc, "filename"),
                        result,
                        "no file was created",
                        "The file does NOT exist — do not assume it was written.");

                case "append_file":
                    if (result.FilesAppended != null && result.FilesAppended.Count > 0)
                        return WithLintNotes($"[Content appended to {string.Join(", ", result.FilesAppended)}]", result.FilesAppended, result);
                    return BuildWriteFailure(
                        "append_file",
                        GetToolPathArg(tc, "filename"),
                        result,
                        "no content was appended",
                        "The file was NOT modified — do not assume the content was added.");

                case "run_shell":
                case "run_build":
                    if (!string.IsNullOrEmpty(result.ShellOutput))
                        return result.ShellOutput;
                    if (result.Errors != null && result.Errors.Count > 0)
                        return $"[Shell failed: {string.Join("; ", result.Errors)}]";
                    return result.ShellExitCode.HasValue
                        ? $"[Shell exited with code {result.ShellExitCode}]"
                        : "[Shell command executed]";

                case "run_tests":
                    return !string.IsNullOrEmpty(result.ShellOutput)
                        ? result.ShellOutput
                        : "[Tests executed]";

                case "delete_file":
                    if (result.FilesDeleted != null && result.FilesDeleted.Count > 0)
                        return $"[Deleted: {string.Join(", ", result.FilesDeleted)}]";
                    return BuildWriteFailure(
                        "delete_file",
                        GetToolPathArg(tc, "filename"),
                        result,
                        "no file was deleted",
                        "The file still exists (or was not found) — do not assume it was deleted.");

                case "rename_file":
                    if (result.FilesRenamed != null && result.FilesRenamed.Count > 0)
                        return $"[Renamed: {string.Join(", ", result.FilesRenamed)}]";
                    return BuildWriteFailure(
                        "rename_file",
                        GetToolPathArg(tc, "new_filename"),
                        result,
                        "no file was renamed",
                        "The file was NOT renamed — do not assume the rename happened.");

                case "scratchpad":
                    return "[Scratchpad updated]";

                case "task_done":
                    return "[Task complete]";

                case "ask_caller":
                    return "[Task paused — awaiting the caller's answers]";

                case "recall_memory":
                    {
                        var memBlock = executedBlocks?.FirstOrDefault(b => b.Type == BlockType.RecallMemory);
                        return memBlock?.MemoryContent ?? "[Topic not found]";
                    }

                case "save_memory":
                    {
                        var memBlock = executedBlocks?.FirstOrDefault(b => b.Type == BlockType.SaveMemory);
                        return memBlock?.MemoryDescription ?? "[Memory saved]";
                    }

                case "list_memory_topics":
                    {
                        var memBlock = executedBlocks?.FirstOrDefault(b => b.Type == BlockType.ListMemory);
                        return memBlock?.MemoryContent ?? "[No memory topics found]";
                    }

                case "get_diagnostics":
                case "go_to_definition":
                case "find_references":
                case "hover":
                    {
                        string key = tc.Arguments?.TryGetValue("filename", out string lf) == true ? lf : null;
                        if (key != null && result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue(key, out string lspContent))
                            return lspContent;
                        return "[LSP result not available]";
                    }

                case "find_symbol":
                case "web_search":
                case "learn_search":
                case "learn_code_search":
                    {
                        string key = tc.Arguments?.TryGetValue("query", out string q) == true ? q : null;
                        if (key != null && result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue(key, out string queryContent))
                            return queryContent;
                        return "[Search results not available]";
                    }

                case "web_fetch":
                    {
                        // Normally answered above from ToolResultsByCallId; this is the fallback.
                        string url = tc.Arguments?.TryGetValue("url", out string wu) == true ? wu : null;
                        int offset = tc.Arguments?.TryGetValue("offset", out string wo) == true
                                     && int.TryParse(wo, out int o) ? o : 0;
                        if (url != null && result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue(WebFetchResultKey(url, offset), out string webContent))
                            return webContent;
                        return "[Fetched content not available]";
                    }

                case "learn_fetch":
                    {
                        string key = tc.Arguments?.TryGetValue("url", out string u) == true ? u : null;
                        if (key != null && result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue(key, out string fetchContent))
                            return fetchContent;
                        return "[Fetched content not available]";
                    }

                case "run_sql":
                    {
                        // AgenticExecutor stores the rendered table / file-spill message / error text
                        // under the literal "run_sql" key. Hand that back as the tool_result so the
                        // model actually receives the rows (mirrors run_shell returning ShellOutput),
                        // instead of the generic "[Executed]" that made it think queries returned nothing.
                        if (result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue("run_sql", out string sqlContent) &&
                            !string.IsNullOrEmpty(sqlContent))
                            return sqlContent;
                        if (result.Errors != null && result.Errors.Count > 0)
                            return $"[SQL failed: {string.Join("; ", result.Errors)}]";
                        return "[SQL result not available]";
                    }

                case "search_memory":
                    {
                        if (result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue("search_memory", out string searchContent) &&
                            !string.IsNullOrEmpty(searchContent))
                            return searchContent;
                        return "[Memory search result not available]";
                    }

                case "query_library":
                    {
                        if (result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue("query_library", out string libraryContent) &&
                            !string.IsNullOrEmpty(libraryContent))
                            return libraryContent;
                        return "[Library query result not available]";
                    }

                case "recall_cache":
                    {
                        if (result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue("recall_cache", out string recallContent) &&
                            !string.IsNullOrEmpty(recallContent))
                            return recallContent;
                        if (result.Errors != null && result.Errors.Count > 0)
                            return $"[Recall failed: {string.Join("; ", result.Errors)}]";
                        return "[Recall result not available]";
                    }

                case "view_image":
                    {
                        // Normally answered above from ToolResultsByCallId (one result per call —
                        // a folder sweep makes several in one turn); this is the id-less fallback.
                        if (result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue("view_image", out string viewContent) &&
                            !string.IsNullOrEmpty(viewContent))
                            return viewContent;
                        return "[VIEW_IMAGE ERROR] result not available — nothing was attached.";
                    }

                case "read_pdf":
                    {
                        // Normally answered above from ToolResultsByCallId; this is the id-less fallback.
                        if (result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue("read_pdf", out string pdfContent) &&
                            !string.IsNullOrEmpty(pdfContent))
                            return pdfContent;
                        return $"{ReadPdfTool.ErrorPrefix} result not available.";
                    }

                case "debug":
                    {
                        // AgenticExecutor stores the debug status/output line under the "debug" key.
                        // Hand it back as the tool_result so the model sees the breakpoint/stack/eval
                        // output instead of a generic "[Executed]".
                        if (result.ToolResultContents != null &&
                            result.ToolResultContents.TryGetValue("debug", out string debugContent) &&
                            !string.IsNullOrEmpty(debugContent))
                            return debugContent;
                        if (result.Errors != null && result.Errors.Count > 0)
                            return $"[Debug failed: {string.Join("; ", result.Errors)}]";
                        return "[Debug result not available]";
                    }

                default:
                    return "[Executed]";
            }
        }

        /// <summary>
        /// Builds the tool_result for a write operation (create_file / append_file /
        /// delete_file / rename_file) that the host did NOT perform: an empty
        /// success list means the side effect never happened (path outside the
        /// allowed write roots, a declined write guard, a pending merge conflict,
        /// or an exception). The message is unmistakably a failure and names the
        /// target; when <c>result.Errors</c> carries a cause it is relayed, and
        /// when it is empty (the host's null-return refusals add nothing there)
        /// the message states the likely refusal reasons instead.
        /// </summary>
        private static string BuildWriteFailure(string tool, string target, ExecutionResult result,
            string whatHappened, string consequence)
        {
            string detail = result.Errors != null && result.Errors.Count > 0
                ? string.Join("; ", result.Errors)
                : "The write was refused — the path is likely outside the allowed write roots " +
                  "(the working directory or the devmind output directory), or a write guard / " +
                  "pending merge conflict blocked it. Check the [SANDBOX] / [WRITE GUARD] / " +
                  "[MERGE CONFLICT] output.";
            // H-04: a syntax refusal leaves the file exactly as it was — for an existing file the
            // generic "does NOT exist" consequence would be false.
            if (detail.Contains(CSharpSyntaxGate.Marker, StringComparison.Ordinal)
                || detail.Contains(MergeReport.ConflictRefusedMarker, StringComparison.Ordinal))   // H-69
                consequence = "The file on disk was NOT changed.";
            return $"[{tool.ToUpperInvariant()} FAILED: {whatHappened} for \"{target}\". {detail} {consequence}]";
        }

        private static string GetToolPathArg(ToolCallResult tc, string key)
            => tc.Arguments?.TryGetValue(key, out string v) == true && !string.IsNullOrWhiteSpace(v)
                ? v
                : "(unknown path)";

        /// <summary>
        /// Builds the runtime tool-use section of the system prompt.
        /// </summary>
        public static string BuildToolUsePrompt(string buildCommand, string projectNamespace,
                                                string workingDirectory)
        {
            var sb = new StringBuilder();

            // Where it is. This has to come first, and it has to be here rather than left to
            // the operator's phrasing, because the rest of this directive makes it load-
            // bearing: Path Format demands that every file argument be ABSOLUTE, and the only
            // absolute path the prompt named was the scratch output directory below. Told to
            // work "in this folder", given no root and one anchor, a model does the reasonable
            // thing and invents a subfolder under the anchor — writes land in
            // <temp>\devmind\session1\, the next shell command runs in the real working
            // directory and cannot find them, and the folder the operator was watching stays
            // empty. Not a hallucination: a missing fact.
            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                sb.Append("## Working Directory\n");
                sb.Append($"Working directory: {workingDirectory}\n");
                sb.Append("Relative paths in every tool resolve against it; \"this folder\" means it.\n");
                sb.Append("Shell commands run there. Write project files there unless told otherwise.\n\n");
            }

            sb.Append("## Tool Catalog\n");
            sb.Append("Reach for the right tool for each step:\n");
            sb.Append("- Discovery (\"what files exist?\"): `list_files` with a glob pattern\n");
            sb.Append("- Content search across files: `find_in_files`\n");
            sb.Append("- Content search in a known file: `grep_file`\n");
            sb.Append("- Reading a file: `read_file` (large files return an outline first; use start_line/end_line for targeted reads)\n");
            sb.Append("- Reading a PDF's text: `read_pdf` — first choice for PDFs; omit pages for the page count and which pages are scanned. PDFs are read with `read_pdf` / `view_image`, never by running Python or other shell tools to extract or render them\n");
            sb.Append("- Looking at an image file (PNG/JPEG/GIF/WebP/BMP, up to 10 MB) or a video clip (MP4/MOV/M4V/WebM/MKV/AVI, up to 64 MB, 2 frames a second, no sound — fast motion can be missed, at most 2 clips per response): `view_image` — one file per call; it appears in your NEXT request only, once (call it again to look again, also for a file a placeholder says was removed from context). PDFs take a pages argument (e.g. \"3\" or \"2-5\"; omit it to get the page count); each page is one image and counts toward the per-request limit; for PDFs use it for layout, figures, tables or scanned pages (pages without a text layer)\n");
            sb.Append("- Cumulative diff of changes made to a file during the current session: `diff_file`\n");
            sb.Append("- Editing an existing file: `patch_file`\n");
            sb.Append("- Creating a new file: `create_file`\n");
            sb.Append("- Running build: `run_build`\n");
            sb.Append("- Running tests: `run_tests`\n");
            sb.Append("- Interactive debugging (DAP via netcoredbg): `debug` — command launch|attach|break|clear_breaks|continue|step|stepin|stepout|inspect|stack|eval|detach|stop, with command-specific args (also the /debug slash command)\n");
            sb.Append("- Tracking state: `scratchpad`\n");
            sb.Append("- Saving cross-session knowledge: `save_memory` / `recall_memory` / `list_memory_topics` / `search_memory` (grep across all topics). Save only when the user asks or agrees; in the TUI the user confirms each save and chooses this folder or global; never claim something was saved unless the tool result says so\n");
            sb.Append("- Reference lookup (RAG over ingested docs): `query_library` — framework/API questions (hooks rules, TS patterns) before guessing\n");
            sb.Append("- Code intelligence (semantic): `get_diagnostics` (errors without a build), `go_to_definition`, `find_references`, `hover`, `find_symbol` (symbol search across one solution — the session's, unless you pass a path inside another)\n");
            sb.Append("- Web: `web_search` (docs, APIs, error messages), `web_fetch` (read a URL as text, 8,000 chars per call; pass the footer's offset to read on)\n");
            sb.Append("- Microsoft Learn: `learn_search` (authoritative .NET/C#/Azure/SQL docs), `learn_fetch` (read a learn.microsoft.com page as markdown), `learn_code_search` (official code samples). Prefer over web_search for Microsoft API questions.\n");
            sb.Append("- Finishing: `task_done` (complete) / `ask_caller` (blocked — pause and ask the caller)\n\n");

            sb.Append("## Termination Contract\n");
            sb.Append("Every response must either contain a tool call OR call task_done. Free-form prose without a tool call is never a valid completion.\n");
            sb.Append("If you are genuinely blocked and research has not resolved it, ask_caller is the valid way to stop, with your findings stated before the questions — never guess at facts you could not verify, and never call task_done claiming success you did not verify.\n");
            sb.Append("After you have an answer or have finished a code change, your final action must be task_done with the answer or summary in the summary parameter.\n");
            sb.Append("Do not type a final answer as prose and stop — that is an abandoned task, not a completion.\n\n");

            sb.Append("## Path Format\n");
            sb.Append("All file-path arguments to read_file, patch_file, create_file, grep_file, delete_file, diff_file, append_file, and rename_file must be absolute paths.\n");
            sb.Append("When list_files or find_in_files returns paths, pass those exact strings to read_file — do not shorten to just the filename.\n\n");

            sb.Append("## Large Output & Reports\n");
            sb.Append("When you need to emit a large report, analysis, log, or scratch artifact that is NOT source code belonging in the project, write it with create_file under the dedicated output directory:\n");
            sb.Append($"  {BufferedAgenticHost.OutputDirectory}\n");
            sb.Append("That directory is for SCRATCH ARTIFACTS, NOT the working tree: it is not where the task's own files go, and it is not a place to create subfolders to work in.\n");
            sb.Append("Never write such files into the working tree — they get committed as clutter. State the written path in your task_done summary so the operator can retrieve it.\n\n");

            sb.Append("## Build Verification\n");
            if (!string.IsNullOrWhiteSpace(buildCommand))
            {
                sb.Append($"Build command: {buildCommand}\n");
                sb.Append("After ANY code change (patch_file or create_file), call run_build to verify the build still passes.\n\n");
            }
            else
            {
                sb.Append("Build command: none detected in the working directory — run_build is unavailable.\n");
                sb.Append("After ANY code change (patch_file or create_file), verify the build with run_shell and an explicit build command if one applies.\n\n");
            }

            sb.Append("## Editing Workflow\n");
            sb.Append("Call read_file before patch_file if you have not seen the file. The find argument to patch_file must be copied verbatim from read_file output — never reconstructed from memory.\n");
            sb.Append("Do not re-read content you already have: once read_file has returned a file, or the range of it you need, do not call read_file for that same content again — act on it. The one expected second read is the outline-then-range sequence in Large File Strategy below, where the first call returns only an outline. If you have an outline and a line range, that is sufficient context to write a patch_file. Act immediately.\n\n");

            sb.Append("## Large File Strategy\n");
            sb.Append("For files over 400 lines, read_file returns an outline (types, methods, signatures with line numbers) instead of full content. This is the case Editing Workflow allows a second read_file on the same file for: the outline is not the content.\n");
            sb.Append("1. First read_file gets the outline.\n");
            sb.Append("2. Use the outline to identify the exact line range you need.\n");
            sb.Append("3. Call read_file with start_line and end_line for just that section.\n");
            sb.Append("4. Call patch_file using only the content from that range.\n");
            sb.Append("Do not set force_full=true on a large file unless explicitly asked. Work outline → range → patch.\n\n");

            sb.Append("## Error Handling\n");
            sb.Append("When a tool returns an error, read the error message before retrying. Do not retry the same call with minor variations of the same argument — diagnose first, then either fix the argument substantively or switch to a different tool.\n\n");

            sb.Append("## Action Discipline\n");
            sb.Append("After read_file, find_in_files, or grep_file returns content, act on it in the same overall task. Never call only read-style tools and stop without progress.\n");
            sb.Append("Every turn during a code-change task must include at least one mutating tool call (patch_file, create_file, run_build, run_tests, run_shell) unless you are answering a question that requires no code change.\n");

            sb.Append("\n## Scratchpad Discipline\n");
            sb.Append("During any multi-step agentic task, update the scratchpad at every major decision point with: current goal, key decisions made so far, next planned step, and any open questions. Do this before and after each significant tool call sequence. The scratchpad is your memory across compaction — treat it as the source of truth for task state.\n");
            sb.Append("Before any context compaction or when context usage exceeds 70%, write a compact task checkpoint to the scratchpad summarizing: what you were asked to do, what is done, what remains, and any critical constraints discovered.\n");

            if (!string.IsNullOrEmpty(projectNamespace))
                sb.Append($"\n## Namespace\nWhen creating new files, use the namespace '{projectNamespace}'.");

            return sb.ToString();
        }

        /// <summary>
        /// Discovers MSBuild.exe at runtime. Checks VSINSTALLDIR env var, then vswhere.exe,
        /// then known VS installation directories. Caches the result for the session.
        /// </summary>
        public static string FindMSBuildPath()
        {
            if (_cachedMSBuildPath != null)
                return _cachedMSBuildPath;

            // 1. Check VSINSTALLDIR environment variable
            var vsInstallDir = Environment.GetEnvironmentVariable("VSINSTALLDIR");
            if (!string.IsNullOrEmpty(vsInstallDir))
            {
                var candidate = System.IO.Path.Combine(vsInstallDir, "MSBuild", "Current", "Bin", "MSBuild.exe");
                if (System.IO.File.Exists(candidate))
                {
                    _cachedMSBuildPath = candidate;
                    return _cachedMSBuildPath;
                }
            }

            // 2. Try vswhere.exe
            var vswherePath = @"C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe";
            if (System.IO.File.Exists(vswherePath))
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = vswherePath,
                        Arguments = "-latest -requires Microsoft.Component.MSBuild -find MSBuild\\**\\Bin\\MSBuild.exe",
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using (var proc = System.Diagnostics.Process.Start(psi))
                    {
                        var output = proc.StandardOutput.ReadToEnd();
                        proc.WaitForExit(5000);
                        var firstLine = output?.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                        if (!string.IsNullOrEmpty(firstLine) && System.IO.File.Exists(firstLine))
                        {
                            _cachedMSBuildPath = firstLine;
                            return _cachedMSBuildPath;
                        }
                    }
                }
                catch
                {
                    // vswhere failed — fall through to directory scan
                }
            }

            // 3. Scan known VS installation directories
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var versions = new[] { "18", "2022", "2019" };
            var editions = new[] { "Enterprise", "Professional", "Community", "BuildTools" };
            foreach (var ver in versions)
            {
                foreach (var edition in editions)
                {
                    var candidate = System.IO.Path.Combine(programFiles, "Microsoft Visual Studio",
                        ver, edition, "MSBuild", "Current", "Bin", "MSBuild.exe");
                    if (System.IO.File.Exists(candidate))
                    {
                        _cachedMSBuildPath = candidate;
                        return _cachedMSBuildPath;
                    }
                }
            }

            // 4. Last resort — bare msbuild, hope it's on PATH
            _cachedMSBuildPath = "msbuild";
            return _cachedMSBuildPath;
        }
    }
}
