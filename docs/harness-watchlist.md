# DevMind Harness Watchlist

Harness issues observed while driving delegated jobs (`devmind_task_*`) and the TUI.
One entry per issue: date first seen, job id(s), symptom, evidence, proposed fix, status.
Model-behaviour notes are kept separate from harness defects (see the last section).

Status values: **open**, **parked** (acknowledged, not scheduled), **fixed** (commit), **wontfix**.

---

## Open

### H-01 - "Task complete" reported with unfinished brief steps
- **First seen:** 2026-09-23 - job-1652, job-1654 (VLink.Warehouses, docs repo). **Again 2026-09-24:** job-1667 (grep for leftover debug
  code reported a match, job still `done`), job-1668 (final message: "no test run was performed ... red run NOT demonstrated ... resume by
  fixing the 7 CS1503" - test project did not compile - yet `state: done`, `incomplete_reasons: null`). Jobs were run with
  `verify_build: false` (the TestHarness exe is locked by a user-run fakesap), so the harness had no build signal of its own either.
  job-1670 (LT-04): final message "The core defect is NOT fixed ... the caller must not report LT-04 as fixed ... full test suites NOT
  run" - still `state: done`. Five occurrences in two days; this is the highest-value harness fix on the list.
- **Fix committed b1df22d (Claude Code, 2026-09-24), deployed by Paul ~16:25 - but job-1674 (16:44-16:54) still ended `state: done`,
  `incomplete_reasons: null` with FIVE lines starting "INCOMPLETE:" in its final answer.** Either the running MCP server process was not
  restarted by deploy.ps1 (old AgentJobManager still loaded), or the classifier reads a different text than the final answer (e.g. the
  task_done summary argument vs the transcript), or its line-start match misses "- INCOMPLETE:" (markdown bullet prefix). Check in that
  order: the server's loaded assembly version/timestamp, the text the classifier receives, the bullet prefix.
  Checked: both DevMind.McpServer processes (dist\mcp) started 16:25:30, i.e. after the deploy - so the new code IS loaded. Remaining
  suspects: the text the classifier receives, and the "- INCOMPLETE:" bullet prefix (job-1674's lines all start with "- ").
  **Root cause (2026-09-24):** the classifier WAS reading the right text - `AgentJob.SelfReportedIncomplete` runs
  `SelfReportedIncompleteDetector.Detect(Result?.Answer)`, the same `answer` devmind_task_result and the sidecar return. The miss was
  the marker match: v1.0 did `line.Trim().StartsWith("INCOMPLETE:")`, and job-1674 wrote a `**INCOMPLETE:**` header followed by
  five `- INCOMPLETE: ...` bullets; none of its lines hit the phrase list either ("unexecuted", "not observed", "not yet executed").
  v1.1 matches the marker after indent, `>`, `#`, list bullets (`-` `*` `+` `1.` `1)`) and emphasis (`**` `__` `*` `_`); a bare
  marker header quotes the line under it. job-1674's real answer is pinned as a test fixture (DevMind.McpServer.Tests/Fixtures).
- Also job-1674: a shell write re-saved a test file as UTF-16 (NUL bytes) - PowerShell 5.1 Out-File/Set-Content default; one more
  reason to block file content through run_shell (H-07).
- **Symptom:** the agent's final message lists brief steps under "NOT DONE / caller must finish" (or says a fix is "not verified"), yet the job ends `state: done`, `incomplete_reasons: null`.
- **Why it matters:** the driver has to read every final message to catch it; `done` is supposed to mean trustworthy-as-is.
- **Proposed fix:** scan the final answer for explicit incompleteness markers ("NOT DONE", "not verified", "caller must", "did not run", "hit the iteration cap") and set `stopped_incomplete` with reason `self_reported_incomplete`, keeping the text.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-01: detect bulleted INCOMPLETE markers; classify the returned final answer" (follow-up to b1df22d; the fix and this line are the same commit, so it cannot name its own hash). Verify on the next job that ends with an INCOMPLETE list.

### H-02 - `devmind_task_continue` times out without starting a job
- **First seen:** 2026-09-23 - job-1643 (two attempts, ~4 min each)
- **Symptom:** the MCP call never returns; afterwards `devmind_task_list` shows the parent with `continued_by: null` (nothing was queued). `devmind_task_list` itself responds normally during the stall, so the server is up.
- **Suspect:** the continuation path blocks before enqueueing - possibly the `verify_tests` + `test_baseline: before-run` default running the full suite synchronously inside the call while the parent's tree did not compile.
- **Proposed fix:** enqueue first and return the new job id immediately; run any baseline inside the job. Add `mcp.tool.begin/end` trace events around continue.
- **Workaround:** start a fresh task with a continuation brief.
- **Investigation (2026-10-04):** the suspect does not hold in current code. `TaskContinue` (AgentTaskTools.cs) awaits only
  `ProbeModelServerAsync` (HttpClient Timeout 5 s) before `AgentJobManager.Continue`, which takes the lock, sets
  `parent.ContinuedByJobId` and enqueues synchronously; the test baseline already runs inside the job on the worker, not in the
  call. A call that reached the manager could not stall for 4 minutes and could not leave `continued_by` null. The Sep 23
  symptom (4-min timeout, parent `continued_by: null`) therefore means the call never reached the manager — consistent with the
  client-side MCP stall seen when the Claude Desktop conversation is not in the foreground.
- **Tracing added:** `mcp.tool.begin` / `mcp.tool.end` around `devmind_task_start` and `devmind_task_continue` through the
  existing `DevMind.Trace` JSONL trace (`DEVMIND_TRACE_ENABLED=true` + `DEVMIND_TRACE_DIR`): tool, job_id (continue: the parent
  on begin), the new job_id or the error on end, elapsed_ms. A future hang shows whether the call arrived at all. Tests:
  `ActiveJobMarkerTests.StartAndContinue_EmitBeginAndEnd_OnSuccess` / `_OnError`.
- **Status:** closed - not reproducible in current code; evidence above; tracing added (commit "H-03/H-66: per-job active
  markers and dead-server sweep; H-02 tracing").

### H-03 - Server restart mid-job makes the job non-continuable
- **First seen:** 2026-09-23 - job-1653
- **Symptom:** result came back "recovered from result sidecar ... NOT continuable across restarts". The restart happened while the job was running.
- **Proposed fix:** persist enough conversation state to resume, or at minimum mark the result `stopped_incomplete: server_restart` with the last iteration number so the driver knows why.
- **Fix (2026-10-04, the minimum):** the conversation is still not resumable; the job is now reported honestly.
  - On AgentJobManager startup, and lazily when devmind_task_status / _result is asked about a job this process does not know,
    `ActiveJobMarkers.SweepDeadMarkers` looks at every active-job marker whose owner is dead. If the job has no result sidecar it
    writes one: state `stopped_incomplete`, incomplete_reasons `["server_restart"]`, error "server process <pid> exited while
    the job was running", started_at_utc from the marker, ended_at_utc = detection time (with `ended_at_note` saying so),
    working_dir, transcript_path, can_continue false, and `iterations` = the last `[AGENTIC] Iteration N/M — used / ctx (p%)`
    line in the transcript (that exact shape only; null when none can be read — never a guess). Then it deletes the marker. A
    job that already wrote its own sidecar keeps it unchanged. A marker whose owner is alive is never touched.
  - status / result for such a job serve the sidecar with the note "This job DIED WITH ITS SERVER ... NOT continuable — start a
    fresh task with a continuation brief".
  - Pid reuse: markers record the owner's process start time (`process_start_utc`); a live pid whose start time differs by more
    than 2 s is an unrelated process and the marker counts as dead. Legacy markers without the field use the pid check alone.
  - Depends on H-66 (per-job markers); before it, a crash after another process cleared the shared marker left nothing to detect.
  - Tests: ActiveJobMarkerTests (`Sweep_DeadMarkerWithNoSidecar_...`, `Sweep_NoReadableIterationLine_LeavesIterationsNull`,
    `Sweep_LeavesALiveProcessesMarkerUntouched`, `Sweep_DeadMarkerWithAnExistingSidecar_...`,
    `APidReusedByAnUnrelatedProcess_CountsAsDead`, `ParseLastIteration_RequiresTheDriversExactLine`,
    `StatusAndResult_ForAJobThatDiedWithItsServer_ReportItFromTheSidecar`).
- **Status:** fixed, pending deploy - commit "H-03/H-66: per-job active markers and dead-server sweep; H-02 tracing".

### H-04 - Patch anchor lands inside the wrong member / duplicates a method
- **First seen:** 2026-09-23 - job-1652 (AdminUiPagesTests.cs)
- **Symptom:** an insert intended between two test methods landed inside `DetailPage_ContainsMetadataAndImage`, leaving it unterminated and later producing a duplicate copy; ~6 iterations to untangle.
- **Related:** Sep 1 ambiguous-match thrash on near-duplicate bodies.
- **Proposed fix:** after applying a patch to a .cs file, run a syntax check (Roslyn parse) and reject/undo the patch if it introduced parse errors, reporting the location.
- **Fix (2026-10-04):** `CSharpSyntaxGate` (DevMind.Core, new dependency Microsoft.CodeAnalysis.CSharp 5.9.0 — parse only:
  `CSharpSyntaxTree.ParseText`, LanguageVersion.Preview, no compilation, no references, not LSP). Before a `.cs` file is written,
  the current and the new text are parsed; if the new text has a syntax error (Severity Error) the current text does not —
  compared as a multiset of (id, message), so a file already mid-edit can still be patched elsewhere — nothing is written and the
  tool error names the first NEW diagnostic (id, message, line:column) with the 3 proposed lines around it and "the edit broke the
  file's structure; re-read the region and patch again". A new file is compared against zero errors. Wired into
  PatchEngine.ApplyPatch (shared by the headless host, the TUI host and MCP `patch_file`; result `Rejected`) and into
  SaveFileAsync / AppendFileAsync (new and existing file) of BOTH hosts — so it applies to the TUI too, where a refusal is a tool
  error the model reads like any other. The host lets the refusal through to the executor, so the model's tool result carries it
  ("[CREATE_FILE FAILED: ... [SYNTAX-GATE] ... The file on disk was NOT changed.]"). Out of scope: `.cshtml` / `.razor` (a different
  parser).
- **MCP write path (2026-10-04, 05b):** MCP `write_file` / `create_file` (DevMindTools.WriteFileCore — their own write code) now
  run the same gate before anything is written: "write_file: failed — [SYNTAX-GATE] ...". MCP `append_file` gated too (07's loose
  end, commit "H-04: MCP append_file runs the C# syntax gate"): the whole resulting text (current + separator + appended) is
  checked before anything is written, a refused new file is not created, "append_file: failed — [SYNTAX-GATE] ...". Tests: McpWriteSyntaxGateTests; EditPreservesFormatTests' New.cs BOM case now writes valid C#. commit "H-69: real three-way merge; headless conflicts refuse one write; MCP write_file syntax gate; satellite trim".
- **Size:** self-contained single-file publish (run-deploy.ps1 settings) grows 17.1 MB per exe: DevMind.TUI.exe 105,212,061 ->
  122,307,417 bytes, DevMind.McpServer.exe 102,179,596 -> 119,274,952 bytes. Both publishes succeed.
- **Tests:** PatchSafetyTests `H04_*` — job-1652 replay (an insert lands inside DetailPage_ContainsMetadataAndImage; refused with
  CS0106 at line 12:5, file unchanged), a correct insert between the methods is written, a file already broken elsewhere is still
  patchable, write_file / create_file / append_file refusals, the model-facing tool result, non-.cs files never parsed, both hosts
  gate all four write paths. Mutation check: making the comparison always pass fails the job-1652 replay by name.
- **Status:** fixed, pending deploy - commit "H-04/H-05/H-67: C# syntax gate on writes, merge mode labels, fuzzy-patch duplication guard".

### H-05 - `[two-way fallback]` label on every clean patch
- **First seen:** 2026-09-01 (item b), still present 2026-09-23 on every patch
- **Symptom:** `ThreeWayMergeCheck` sets `UsedFallback` when base == current (the normal case); the transcript prints `[two-way fallback]` for clean patches, which trains the reader to ignore it.
- **Proposed fix:** only label when a genuine divergence forced the fallback.
- **Fix (2026-10-04, Paul's decision: label only a genuine fallback):** `MergeCheckResult.Mode` (`MergeMode`): ThreeWay,
  CleanNoDivergence (base == current — the normal case, NO label, no trace event), NoBase (label " [no base: overwrite check only]",
  trace `merge_fallback` with the old wording), DiffEngineFailed (label " [merge engine failed: proposed text accepted]", trace with
  the exception type). `UsedFallback` stays as a computed property (true only for NoBase / DiffEngineFailed), so the conflict-state
  copy and the structural tests keep working. `MergeReport` is the one place for the label and the trace; the trace event name is the
  constant `merge_fallback` (the hosts were passing the message text as the event NAME — `Trace.Event(level, name, data)` was called
  as `Trace.Event("merge_fallback", "<message>")`). Every caller updated: the Core host's three emits, the TUI host's three (its
  WriteEcho note now follows the mode: "(no base: overwrite check only)" / "(merge engine failed: proposed text accepted)", nothing
  for a clean write). Found while doing this: H-69.
- **Tests:** PatchSafetyTests `Merge_*` and `Host_*` (clean patch prints no label, no-base save prints its label, forced DiffPlex
  failure prints its label); WriteEchoTests updated for the mode and extended (clean / three-way carry no note; engine failure).
- **Status:** fixed, pending deploy - commit "H-04/H-05/H-67: C# syntax gate on writes, merge mode labels, fuzzy-patch duplication guard".

### H-06 - Lessons don't carry between jobs or repos
- **First seen:** 2026-09-23 - job-1651 learned the Razor `\"`-in-`@()` RZ1000 trap; job-1652 re-discovered it from scratch the next job.
- **Proposed fix:** (a) a global "known traps" section the harness loads (the new `prompts/system-prompt.md` evidence rule is a start); (b) make repo memory topics visible to later jobs in the same repo by default; (c) reference docs in the RAG library (Razor docs added 2026-09-23, `doc_filter "Razor"`).
- **Status:** partially addressed (RAG + system-prompt rule); harness-side carry-over open

### H-07 - Shell output hard to consume
- **First seen:** 2026-09-23 - jobs 1652, 1653, 1655
- **Symptoms:**
  - agents redirect output to `%TEMP%` files and `read_file` them back (4 round trips for one byte check);
  - PowerShell `2>file` writes UTF-16, which cost several iterations of decode confusion;
  - `cmd /c "... > log 2>&1"` inside the wrapper wrote only "The system cannot find the path specified." with exit 0;
  - CLIXML error blocks still appear for stderr from some commands.
- **Proposed fix:** return stdout+stderr inline (capped) as UTF-8 text; set `$OutputEncoding`/`[Console]::OutputEncoding` to UTF-8 in the wrapper; document that redirect-to-file is unnecessary.
- **Binary in output (2026-09-25, job-1694):** a PowerShell PDF dump put several KB of raw JPEG bytes (NUL runs, control chars,
  "JFIF", `├┐├` mojibake) into the context. **Fixed** - commit "harness: collapse binary runs in shell output":
  `BinaryOutputMask.Collapse` in AgenticExecutor.WithBuildHints (run_shell / run_build / run_tests tool results) replaces a region
  of >=16 control chars (bridging printable gaps of <=8, control chars >=50% of it) with "[... N bytes of binary data ...]". Text,
  non-ASCII letters, box-drawing and ANSI-coloured output are untouched. The live transcript still shows the raw bytes (the host
  streams it before the executor sees the output). Deployed 1.0.568 (2026-10-04).
- **Reproduced (2026-10-04, current harness):** inside the wrapper `[Console]::OutputEncoding` was IBM437 and `$OutputEncoding`
  us-ascii, and .NET decoded the pipes with the OEM code page: `Write-Output '— é ✓ ┌─┐'` came back `- é √ ┌─┐`, a native
  command's UTF-8 (`cmd /c type`) as `ΓÇö ├⌐ Γ£ô ΓöîΓöÇΓöÉ`; `'é — x' > f` and `2> f` wrote UTF-16LE (`FF FE …`); `Write-Error`
  reached the tool output as a `#< CLIXML <Objs …>` blob (native stderr was already plain).
- **Fix (2026-10-04)** — ShellRunner v1.11:
  1. The wrapper preamble sets `[Console]::OutputEncoding` (guarded) and `$OutputEncoding` to UTF-8 (no BOM), and the string path's
     ProcessStartInfo decodes stdout/stderr as UTF-8. The cmd.exe path (npm/npx/yarn/pnpm/bun shims) runs `chcp 65001 >nul & `
     first — kept because a test shows it is needed: without it that path returns `- � � �Ŀ`; `chcp` works with no console
     window. ExecuteArgvAsync (shell-free git/dotnet calls) is unchanged.
  2. `$PSDefaultParameterValues['Out-File:Encoding'] = 'utf8'`: `>`, `>>`, `2>` and Out-File write UTF-8. PS 5.1's 'utf8' writes a
     BOM — accepted: read_file strips it (PatchEngine.ReadFilePreservingEncoding), and PS 5.1's own Get-Content needs it (it reads a
     BOM-less file as ANSI). Not `'*:Encoding'`: it would also force Get-Content / Add-Content and mis-read or mix encodings in
     existing UTF-16 files.
  3. `cmd /c "... > log 2>&1"` writing only "The system cannot find the path specified." with exit 0 (job-1655): NOT the
     harness's. A cmd redirection inside the wrapper writes its log, with `%TEMP%` or an absolute path, after `cd /d` and inside
     `( … )` (replayed job-1655's shapes: `python --version` and a missing script both landed in the log). That message is cmd's own
     for a batch file whose path does not resolve (a missing file in an existing folder gives "is not recognized" instead). job-1655's
     first command wrote `$env:TEMP\regen_cmd.bat` but ran `H:\users\pkailas\docs\_regen.bat` — a different file, one of the six
     "junk files" the job deleted at the end, so the 44 bytes came from running that leftover batch file; the agent then read the
     same stale log after every later run and concluded the wrapper "mangles the redirection". `%ERRORLEVEL%` in its
     `& echo exitcode=%ERRORLEVEL%` is expanded when cmd parses the line, so it always printed 0. Nothing added to the harness; a
     guard test pins that the redirection works.
  4. CLIXML: still produced for a PowerShell error record (Write-Error, a failing cmdlet) on stderr. ShellRunner now drops the
     `#< CLIXML` marker line and converts the `<Objs>` line to its plain text (XML entities and `_xHHHH_` escapes decoded) at the
     process boundary, so the tool result and the live transcript both get text. Native stderr (`cmd /c "echo x 1>&2"`, git) was
     already plain.
  5. run_shell's description (agent ToolRegistry and MCP DevMindTools) now says the output comes back inline as UTF-8 text, so
     redirecting to a file and reading it back is unnecessary, and that a redirect writes UTF-8.
- **Tests:** ShellRunnerUtf8Tests (PowerShell / native / cmd.exe-path non-ASCII byte-exact, `>` and `2>` write UTF-8, no CLIXML from
  native stderr or Write-Error, ClixmlToText, the cmd-redirection guard). Mutation checks: removing StandardOutputEncoding fails
  `PowerShellOutput_NonAscii_ArrivesExact`, `NativeCommandOutput_Utf8_ArrivesExact` and `CmdExePath_NonAscii_ArrivesExact`; removing
  the chcp prefix fails `CmdExePath_NonAscii_ArrivesExact`. Tokenizer / %VAR% / && behaviour untouched (H-21/H-27).
- **Status:** fixed, pending deploy - commit "H-07: UTF-8 shell output end to end; CLIXML converted at the boundary".

### H-08 - `run_tests` has no `--blame-hang` option
- **First seen:** 2026-09-23 - job-1652 ("run_tests tool has no arg for them")
- **Symptom:** briefs require `--blame-hang --blame-hang-timeout 45s --blame-hang-dump-type none` (testhost hangs seen Sep 18); the tool can't pass them, so agents skip the guard or fall back to shell.
- **Proposed fix:** always add the blame-hang flags in `run_tests` (configurable timeout), or accept extra args.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-11: run_tests builds before testing (+ blame-hang)": every run_tests (headless, TUI and
  the MCP tool) now carries `--blame-hang --blame-hang-timeout 45s --blame-hang-dump-type none` (DotnetTestCommand.BlameHangArgs; fixed
  45s, not configurable yet).

### H-09 - Test verification not forced when a change can affect tests
- **First seen:** 2026-09-23 - job-1658 (VersionMajorMinor bump in Directory.Build.props)
- **Symptom:** job ran with `verify_tests` off; a hard-coded `"1.0"` assertion in `VersionSchemeTests` went red and stayed unnoticed for two commits.
- **Proposed fix:** when the job touched build-affecting files (`Directory.Build.props`, `*.csproj`, `appsettings*.json`) turn test verification on regardless of the flag.
- **Fix (2026-10-04):** with verify_tests off, a Done job that changed a build-affecting file — `Directory.Build.props`,
  `Directory.Build.targets`, `Directory.Packages.props`, `*.csproj`, `*.props`, `*.targets`, `global.json`, `appsettings*.json`,
  `*.slnx`, `*.sln` — gets the test verification anyway (same gate otherwise: Done, build verification not failed). The file
  list comes from the same journal entries HasFileChanges counts (save/append/patch/delete/rename, successful ones; a rename
  contributes both names). test_verification carries `forced_reason` ("build-affecting file changed: <file>") and
  baseline_unavailable_reason "verify_tests forced after the run; no before-run"; the tail gets
  "[job] test verification: forced (build-affecting change: <file>)". A red forced run makes the job stopped_incomplete
  (test_verification_failed) like a requested one.
- **H-31/H-43 gate unchanged, on purpose:** a forced green run does NOT excuse an INCOMPLETE: line — `HarnessTestVerified` still
  requires verify_tests. With verify_tests off the agent was told to run the suite itself, so its declared gap stands.
  Pinned by `AForcedGreenRun_DoesNotExcuseAnIncompleteDeclaration`.
- **Tests:** BaselineBuildAndForcedTestsTests (`VerifyTestsOff_ButDirectoryBuildPropsChanged_ForcesTestVerification`,
  `VerifyTestsOff_AndOnlyACsFileChanged_RunsNoTests`, `VerifyTestsOn_IsUnchanged_NoForcedReason`, `IsBuildAffecting`,
  `FirstBuildAffectingChange_ReadsTheJournalDetailShapes`).
- **Status:** fixed, pending deploy - commit "H-45/H-09: no baseline on a broken build; forced test verification on
  build-affecting changes; close H-10".

### H-10 - Harness test/build verification can be ambiguous
- **First seen:** 2026-09-23 - job-1652 result text ended with "build verification: running... test verification: running..." while state was already `done`.
- **Proposed fix:** don't flip to `done` until verification has finished; include the verification outcome in the same payload.
- **Confirmed (2026-10-04):** already fixed in code. AgentJobManager's worker holds the job in Running through build and test
  verification and publishes the terminal state at one place, after both (`job.State = terminalState`); the only other state
  writes are Queued→Cancelled (cancel before start) and Failed on a crash. The H-09 forced test run sits inside the same block,
  so it also settles before Done. The tail closes each "running..." line with its verdict (H-43). No code change.
- **Status:** fixed - covered by AgentJobVerificationRaceTests (`DoneJob_NeverServesTestVerificationNull_MidVerification`,
  `VerifyBuildTrue_BuildSettlesBeforeTests_AndBothAreFinal`); confirmed in commit "H-45/H-09: no baseline on a broken build;
  forced test verification on build-affecting changes; close H-10".

---

### H-11 - `run_tests` can run against stale referenced-project DLLs
- **First seen:** 2026-09-24 - job-1669 (LT-05)
- **Symptom:** after a fix in Core, a `run_tests` invocation on Core.Tests reproduced the pre-fix failure; the agent inspected the test
  bin and found the old Core.dll. An explicit `dotnet build <test project>` refreshed it and the tests passed. (Contrast with jobs 1659,
  1660, 1667 where "stale build" was a misdiagnosis - here the agent had evidence: old DLL size/timestamp in the test bin.)
- **Suspect:** `run_tests` invokes `dotnet test --no-build` (or builds only the test project incrementally without refreshing references).
- **Proposed fix:** `run_tests` builds the test project (not --no-build) or accepts a flag; report which DLL versions were loaded.
- **Earlier evidence (found 2026-09-24 in DevMind\.devmind\memory\stale-dll-incremental-test-run.md, 2026-09-21):** during a
  mutation test of the patch_file fix, run_tests reported 10/10 passing against a DLL older than the source; a forced
  `dotnet build -t:Rebuild` then showed the real result. So this is confirmed twice, not a one-off.
- **Confirmed at the source (2026-09-24, job-1672):** the transcript shows the tool running
  `dotnet test <proj> --no-build --verbosity normal --filter ...` - it never builds. Any change is only picked up if something else
  built first. Fix: drop `--no-build` (or build the test project first) inside run_tests.
- **Counter-example, same day (job-1673):** a flip-flopping page test was blamed on "stale binary" again, but the real cause was the
  test's own `html.Contains("0 MB")` matching Disk free values like "58,030 MB". Stale builds happen (above) AND get over-diagnosed.
- **Also seen in job-1672/1673:** `devmind_task_continue` worked immediately this time (H-02 did not reproduce); the agent used the new
  prompt rules (checked DLL timestamps before rebuilding, stopped with ask_caller on a genuine-looking contradiction).
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-11: run_tests builds before testing (+ blame-hang)". `--no-build` dropped: the one
  command line now comes from `DotnetTestCommand` (DevMind.Core) for BufferedAgenticHost, TuiAgenticHost and the MCP run_tests tool, so
  `dotnet test` incrementally builds the test project and its references first; a build failure is the tool result. Tool descriptions
  say so. Smoke-run of the exact line on DevMind.Cli.Tests: build + 20/20 with the Blame collector active.

### H-12 - Write roots don't include the docs repository
- **First seen:** 2026-09-24 - driver-side patch_file on H:\users\pkailas\docs\razor\Razor_PITFALLS.md refused (outside allowedWriteRoots);
  a one-paragraph doc update had to become a DM job.
- **Fix:** add H:\users\pkailas\docs to allowedWriteRoots in %APPDATA%\devmind\devmind.json + reload_write_roots (user action).
- **Status:** fixed 2026-09-24 (Paul added the root; reload_write_roots picked it up without a restart)

### H-13 - Incremental builds hide warnings (build verification can under-report)
- **Source:** DevMind\.devmind\memory\build-warning-incremental-gotcha.md (Aug 2026): an incremental `dotnet build` reported
  "0 Warning(s)" while a `--no-incremental` rebuild showed 45 pre-existing warnings (up-to-date projects are not recompiled).
- **Proposed fix:** build_verification uses a full rebuild (or at least reports that the count is incremental). Already listed in the
  parked tool audit ("build_verification -> .slnx detection + full-rebuild warning counts").
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - with H-32: harness build verification of a plain `dotnet build` is now a `-t:Rebuild` with a
  verified warning count (reproduced 2026-09-27: a scratch .slnx with one CS0168 printed "1 Warning(s)", then "0 Warning(s)" on the
  next incremental build; -t:Rebuild and --no-incremental both re-emit it).

### H-14 - create_file reports success for a path outside the working directory but writes nothing
- **Source:** DevMind\.devmind\memory\tooling-path-gotchas.md: `create_file` to an absolute path outside the working dir (e.g. %TEMP%)
  printed "[File created]" and did not write the file. Silent false success.
- **Proposed fix:** refuse with the same "outside allowed write roots" error the MCP tools give, never report success.
- **Status:** open, watching - re-verified 2026-10-04 on 1.0.568: the MCP create_file refuses a %TEMP% path with a containment
  error. The agent-side (headless) create_file path, where this was first seen, was not re-tested.

### H-15 - run_shell mangles unquoted Windows paths
- **Source:** tooling-path-gotchas.md: `$x = C:\...` (unquoted) gets rewritten into a command invocation. Quote paths.
- **Proposed fix:** don't rewrite inside assignments; or document in the run_shell tool description.
- **Status:** wontfix (2026-10-04) - not a harness defect. Plain PowerShell does the same: an unquoted path on the right of `=`
  is parsed as a command (CommandNotFoundException). Follow-up done: "quote paths in assignments" added to both run_shell
  descriptions (ToolRegistry.cs agent side, DevMindTools.cs MCP side), together with the H-63 Start-Process -Wait note.

### H-16 - patch_file: batch is all-or-nothing, very short FIND lines fail, and recall of a read handle is stale after a patch
- **Source:** Verbella.VLink.Desktop\.devmind\memory\patch-file-failures.md (2026-09-01):
  - a multi-edit batch fails entirely ("Resolve failed") if any one edit can't be resolved;
  - a one-word FIND (`End` in VB) failed although it matched byte-for-byte (grep + hex dump) - suspected ambiguity after whitespace
    normalisation; the agent fell back to rewriting the line by index from PowerShell;
  - `recall_cache` on an `nl-` handle returns the ORIGINAL read, not the post-patch file.
- **Proposed fix:** report which edit in the batch failed and why (not found / ambiguous with N matches); reject ambiguous single-token
  FINDs with a clear message; invalidate/refresh read handles after a patch. Related: H-04 (misplaced anchor), Sep 1 near-duplicate thrash.
- **Status:** open

### H-17 - patch_file/create_file corrupt quote-heavy content (non-deterministic)
- **Source:** DevMind\.devmind\memory\patch-file-quote-corruption.md: C# `'\''`, SQL `''''` and Python `\'` sequences sometimes land
  with a dropped backslash or a wrong quote count; the same patch sometimes lands correctly. Workaround used: quote-free fixer scripts
  (`chr(39)`) and repr()-based verification.
- **Proposed fix:** find where the tool layer unescapes/normalises content (JSON decode -> string -> file) and make it byte-exact; add a
  round-trip test with quote-heavy fixtures.
- **Status:** open, watching - re-verified 2026-10-04 on 1.0.568: MCP create_file + a 2-edit patch_file with `'\''`, `''''`,
  `\'`, `\"`, `\\` and backtick mixes landed byte-exact (no BOM added, LF kept). The agent path was not tested. On recurrence, pull
  the raw tool-call arguments from the trace to tell model emission from tool corruption.

### H-18 - Older findings from DevMindTestBed\harness-findings.md (Aug 14, QuantEval runs) - status unknown, re-verify
- **working_dir changes path resolution non-deterministically:** with working_dir = a subfolder, brief paths relative to the repo root
  were found in one run and "not found" (then asserted nonexistent) in others (jobs 469-471). Fix idea: resolve against the repo root or
  fail loudly with the resolved path.
- **A successful run/exec command was treated as task completion** (job-474: "[AGENTIC] Run/exec command succeeded - treating as task
  complete" after a scratch program ran; the required output was never produced). Likely fixed since (not seen in September jobs) -
  confirm the rule is gone.
- **list_files globs return bin/ and obj/** (job-473). Also in the parked tool audit.
- **Trailing questions end as `done`, not `needs_input`** (jobs 466, 468, 473) - no continuation handle. Same family as H-01.
- **Write guard auto-approves in headless mode** ("was not read during this task - auto-approved (headless)") - the guard is advisory
  only under MCP delegation. Decide whether that is intended.

### H-19 - xUnit message argument (`Assert.Equal(a, b, "msg")`) written again and again
- **First seen:** Sep 3; recurring - jobs 1660 (`Assert.Contains` 3-arg), 1668 (5 call sites), 1683 and others (see Model-behaviour
  notes). xUnit v2/v3 have no message overload on these asserts; the string binds to a comparer/other overload -> CS1503 / CS1929,
  and agents spend iterations on it or misdiagnose a "stale build".
- **Fix (harness, generic, table-driven - `DevMind.Core/WriteLint.cs`):**
  - *Write-time lint:* after a successful create_file / append_file / patch_file (`AgenticExecutor` -> `ExecutionResult.LintNotes`,
    appended in `LoopHelpers.BuildToolResultContent`), files named `*Test*.cs` or containing `using Xunit;` are scanned on the CHANGED
    lines only; Assert.Equal/NotEqual/Same/NotSame/Contains/DoesNotContain/StartsWith/EndsWith/Matches/DoesNotMatch (3+ args) and
    Empty/NotEmpty (2+ args) whose last argument is a single string literal add ONE `[LINT] xUnit: ...` line per file. Never blocks.
    Calls inside strings/comments are ignored. Scan of 13,833 existing .cs files under source\repos: 0 hits.
  - *Build hint:* run_shell / run_build / run_tests output gets one `[HINT] CS1503/CS1929 on an Assert.* call ...` line when such an
    error's source line contains `Assert.` (`BuildErrorHints`, rows are {Codes, LinePredicate, Message}; Razor hints not added yet).
  - Not covered: the caller-facing `build_verification.output_tail` in devmind_task_result (agent never reads it).
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "harness: xUnit message-argument lint on test-file writes + CS1503/CS1929 build hint"
  (the fix and this line are the same commit, so it cannot name its own hash)

### H-20 - "Run/exec command succeeded - treating as task complete" still ends real jobs (implicit-done fallback)
- **Seen 2026-09-25, job-1693 (VLink PDF composer):** after ~20 read/grep iterations the agent ran one PowerShell script (a reflection
  dump of SkiaSharp's API - research, not the deliverable). The harness printed "[AGENTIC] Run/exec command succeeded - treating as task
  complete." and ended the job after 112 s: state `done`, incomplete_reasons null, NO final answer, nothing written. H-01 could not help
  (no answer text to classify). Restarted as job-1694.
- **Code:** DevMind.Core/LoopDriver.cs ~L284-308. The August fix narrowed the fallback to "the turn so far was pure shell (no file
  mutations) and no run/exec already succeeded" - which is exactly the situation of any job's FIRST shell command during research.
- **Proposed fix:** disable the implicit-done fallback for headless/MCP-delegated jobs (they always end with task_done; the fallback was
  for chat models that never call it), or require an explicit opt-in. At minimum a job must never end `done` without a final answer -
  classify that as stopped_incomplete: no_final_answer.
- **Actual trigger:** the fallback matched any command *containing* `dotnet run`/`dotnet exec`. job-1693's script wrote a probe
  Program.cs with `Set-Content` (run_shell, so no mutation was recorded) and ran `dotnet run --project $dir` - first run, "pure shell".
- **Fix:** the implicit-done fallback is removed for every host, not just headless. Nothing depended on it except
  `LoopDriverRunExecTests` (which pinned the rescue): headless jobs end on task_done, and an interactive model that never calls it
  still ends through the prose-finish re-prompt (one extra iteration). `LoopHelpers.IsRunOrExecCommand` and the
  `HadFileMutationThisTurn` / `RunExecSucceededThisTurn` gate flags went with it. Safety net in `AgentJob`: a `done` job whose answer
  is empty after stripping harness status lines (`[CONTEXT]`/`[TOOL_USE]`/`[LLM]`/`[AGENTIC]`) is `stopped_incomplete` with reason
  `no_final_answer` - job-1693's verbatim answer is a test case.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-20: no implicit done for headless jobs; empty answer is incomplete". Verify on the
  next job that runs a `dotnet run` probe mid-research.

### H-21 - run_shell rewrites `&&` inside quoted content and here-strings
- **First seen:** 2026-09-26 - job-1697 (VLink.PSCPConnector); also hit the driver the same day.
- **Symptom:** C# passed to `Add-Type` through a PowerShell here-string came back as `wpid == pid; IsWindowVisible(h)` - the `&&`
  had been replaced by `;`, so the type failed to compile. Cost the agent several iterations before it found the cause.
- **Related:** H-15 (run_shell rewriting unquoted paths) - same family: the cmd->PowerShell translation edits command text it
  does not understand.
- **Proposed fix:** the cmd->PowerShell chaining translation must skip quoted strings and here-strings (`@'...'@`, `@"..."@`), or be
  removed.
- **Fix:** `ShellRunner.TranslateChainOperators` rewrites ` && ` only in statement-level code; quoted strings, here-strings and
  comments pass through verbatim. The rewrite is kept (not removed): run_shell runs Windows PowerShell 5.1, where `&&` is a parse
  error. The MCP run_shell description now says so.
- **Status:** fixed in 739af47, deployed 1.0.568 (2026-10-04)

### H-22 - write_file/create_file emit a UTF-8 BOM on new files
- **First seen:** 2026-09-26 - driver session on the PSCP connector jobs (jobs 1697-1702).
- **Symptom:** a commit-message file written by write_file started with U+FEFF, which ended up at the start of the git subject.
- **Related:** the "Encoding drift on edit" fix (commit "harness: patch/append/overwrite preserve BOM and line endings") made EXISTING
  files keep their BOM, but left new-file behaviour unchanged - and the MCP write_file adds a BOM to every non-script new file.
- **Proposed fix:** write new files with `UTF8Encoding(false)`; keep a BOM only when the existing file had one.
- **Fix:** the MCP write_file/create_file and append_file new-file branches now write UTF-8 without BOM for every extension (the
  per-extension rule and `IsScriptFileExtension` are gone). Existing files already kept their BOM or lack of one via
  `TextFileFormat`; the Core/TUI hosts and PatchEngine already wrote new files BOM-less.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "fix(files): write UTF-8 without BOM unless the file already had one" (the fix and
  this line are the same commit, so it cannot name its own hash)
- **Superseded in part by H-79:** new .ps1/.psm1/.psd1 files now get a BOM.

### H-23 - devmind_task_status `wait_seconds=60` always fails over the remote-devices bridge
- **First seen:** 2026-09-26 - driving jobs 1697-1702 over the Claude remote-devices bridge.
- **Symptom:** every `devmind_task_status` call with `wait_seconds=60` fails with "Device 'beast' did not respond within 60s" - the
  bridge's own timeout is 60 s, so a full-length wait plus overhead always loses the race. `wait_seconds=55` works.
- **Proposed fix:** clamp `wait_seconds` to 55 in the tool (and say so in its description).
- **Fix:** `AgentJobManager.MaxWaitSeconds` 60 -> 55; the tool and parameter descriptions say "clamped to 55 (leaves headroom
  under a 60 s transport timeout)".
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "fix(mcp): clamp task_status wait_seconds to 55 for 60 s transports" (the fix and
  this line are the same commit, so it cannot name its own hash)

### H-24 - Child processes started by run_shell die when the call returns
- **First seen:** 2026-09-23/24 (fakesap, see Model-behaviour notes); **again 2026-09-26** - jobs 1697, 1698.
- **Symptom:** a two-call "Start-Process the dialog, then check it" always reports NOT RUNNING - the job object kills the child when
  the first run_shell returns. Both the driver and the agent lost iterations on it; nothing in the tool description warns about it.
- **Proposed fix:** a `detach: true` option on run_shell that starts the child outside the job object; either way, one sentence in
  the tool description stating that children are killed when the call returns.
- **Fix:** MCP run_shell takes `detach` (default false; also honoured with background=true). `ShellRunner.ExecuteAsync(detach: true)`
  arms JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK on the per-command job: the shell itself stays in the job (timeout/cancel kill
  unchanged), the processes it starts are left out, so closing the job on return does not kill them. A timeout or cancel still
  taskkill-reaps the whole tree. Both run_shell descriptions (MCP and the agent's ToolRegistry) now state the lifetime rule.
- **Agent side:** delegated agents can set it too - commit "feat(agent): expose run_shell detach to delegated agents": ToolRegistry
  run_shell takes `detach` (boolean, default false) -> ToolCallMapper (`ResponseBlock.ShellDetach`) -> AgenticExecutor ->
  `IAgenticHost.RunShellAsync(command, timeoutSeconds, detach = false)` -> BufferedAgenticHost (headless jobs) / TuiAgenticHost ->
  `ShellRunner.ExecuteAsync(..., detach)`. Existing calls are unchanged (new trailing optional parameter).
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "feat(shell): run_shell detach option; document child-process lifetime" (the fix and
  this line are the same commit, so it cannot name its own hash)

### H-25 - Agent attributes its own compile errors to the toolchain
- **First seen:** 2026-09-26 - job-1699
- **Symptom:** the agent twice declared "AutoScaleMode won't resolve in the probe's net48 compile context - a recurring quirk", when
  it had typed the variable as `Control` instead of `ContainerControl`; it then abandoned a line of inquiry because of the phantom
  quirk.
- **Proposed fix:** (harness) on a repeated CS1061/CS0117 naming the same member, inject a nudge "check the declared type of the
  receiver"; (prompt) a claim of a toolchain quirk must come with a minimal repro or be retracted.
- **Fix:** (harness) `HarnessNudges` (DevMind.Core) counts compiler errors by code + member (`CS1061 'AutoScaleMode'`) in the
  shell/build/test output and tool errors of each headless iteration - once per iteration, since dotnet build prints each error
  twice. On the 3rd iteration carrying the same key, HeadlessSession appends "[HARNESS GUARD] The same compile error has repeated
  three times - stop and re-read the declaration you are calling; do not attribute it to the toolchain." to the next prompt. Once
  per key; counts reset per turn; journalled as kind "nudge" and shown as "[GUARD]" in the transcript. get_diagnostics output is
  not counted (LSP diagnostics carry no stable CS code). (prompt) `HeadlessAgent.NoToolchainQuirkRule` in the built-in headless
  rules: never blame a compiler/SDK/toolchain "quirk" without a minimal repro that excludes your own code; after two attempts,
  report the cause as unknown.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "feat(harness): optional-work spend guard and repeated-compile-error nudge; no-quirk rule" (the fix and this line are the same commit, so
  it cannot name its own hash)

### H-26 - Rabbit hole on work the brief marked optional
- **First seen:** 2026-09-26 - job-1698
- **Symptom:** ~30 iterations spent trying to make `InternalsVisibleTo` expose private Designer fields for a test the brief marked
  optional, editing csproj/AssemblyInfo it later reverted; it took an override steer to get it back on the required work.
- **Related:** P-01 (no-write-streak nudge).
- **Proposed fix:** spend guard - when the brief marks an item optional and the agent has spent N iterations on it (or the same
  compiler error repeats twice), inject "optional - drop it and continue".
- **Fix:** `HarnessNudges.FindOptionalItems` records each brief sentence (per line, then per sentence) marked "optional", "if
  quick", "nice to have" or "skip this if" ("optionally", "not optional" and "non-optional" do not count). Its keywords are its
  4+-letter non-stopwords that do not occur (up to a plural s) in the brief's other sentences. An iteration references the item
  when the agent's prose or tool-call arguments mention min(2, keyword count) of them; after 8 consecutive such iterations the
  next prompt gets "[HARNESS GUARD] This item was marked optional in the brief. Drop it and continue with the required work." with
  the sentence quoted. Once per item per session (continuation prompts are scanned too). The repeated-compile-error half is the
  H-25 nudge. New heuristic - the thrash guard matches failure signatures, not keywords, so there was nothing to reuse.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - same commit as H-25

### H-27 - run_shell expands %VAR% inside quoted content and comments
- **First seen:** 2026-09-26 - found while fixing H-21 (same defect class, the next lines of `ShellRunner.ExecuteAsync`).
- **Symptom:** the cmd-style `%VAR%` expansion ran `Environment.ExpandEnvironmentVariables` over the whole command, so `%NAME%` inside
  a string, here-string or comment was replaced whenever NAME was a real environment variable (a `%TEMP%` in a single-quoted
  literal, a C# format string in an Add-Type here-string).
- **Fix:** a shared tokenizer, `ShellRunner.TokenizeShellSpans`, splits the command into code, `'...'`, `"..."`, here-string and
  comment spans, and each rewrite pass picks the kinds it applies to. `&&` is rewritten in code only. `%VAR%` is sugar for
  `$env:VAR`, so it follows PowerShell interpolation rules: expanded at statement level and inside `"..."` (the existing
  `"%USERNAME%"` guardrail test still pins this), left alone inside `'...'`, here-strings and comments - single quotes give a
  literal `%NAME%`. The MCP run_shell description says so.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "fix(shell): expand %VAR% only outside quoted content; share the shell tokenizer" (the
  fix and this line are the same commit, so it cannot name its own hash)

### H-28 - Runaway shell call can't be interrupted by an override steer; one long timeout for every command
- **First seen:** 2026-09-27 - job-1713 (DevMind.TUI prompt history). The agent wrote a PowerShell loop to scan a NuGet XML doc and sat
  in that single run_shell call for ~4.5 min. An override steer was queued but could not land until the call ended; the driver
  cancelled the job at 304 s. Every agent shell call had the 300 s DEVMIND_SHELL_TIMEOUT that exists for solution builds.
- **Fix:** 7cd9be9 (headless: an accepted override that the next boundary would honour cancels the in-flight shell/build/test call,
  never the job), e00246d (300 s only for build/test/restore/install commands, 60 s DEVMIND_SHELL_TIMEOUT_SHORT otherwise; run_build
  always long; timeout output tells the model to re-run with timeout_seconds), 6c45b7c (same override cancel for the TUI, via the
  shared Core helper ShellCallInterrupt).
- **Status:** fixed, deployed 2026-09-27 - Paul ran the TUI manual check (override cancels, suggest does not, Esc unchanged).

### H-29 - Cancelling a shell call logs "Failed to reap process tree ... taskkill exited with code 255"
- **First seen:** 2026-09-27 - job-1713 cancel: `[SHELL] Failed to reap process tree (PID 103952): taskkill exited with code 255`.
  PID 103952 was already gone when checked a minute later, so nothing leaked this time.
- **Question:** why does taskkill report failure (process already exited? access? job object already closed it?) when ShellRunner is
  supposed to kill via a job object. A false "failed to reap" is noise; a real one leaks runaway processes.
- **Findings (2026-09-27, 18 instrumented runs: nested `powershell ... Start-Sleep 60`, 3 per route):** a false alarm. Every cancel
  ran TWO taskkills concurrently - a "best-effort early" kill registered on the cancel token and the reap - and the loser hit a tree
  already dying. No child survived in any run.

  | Route | taskkills | Exit codes seen (loser) | taskkill's words | False "Failed to reap" | Child survived |
  |---|---|---|---|---|---|
  | job cancel, detach=false | 2, racing | 128 | "not found" / "no running instance" / "operation not supported" | 0/3 | 0/3 |
  | job cancel, detach=true | 2, racing | 255, 128 | 255: children killed, root "no running instance"; 128 with children "Access is denied" | 0/3 | 0/3 |
  | timeout, either | 1 | 0 | all SUCCESS | 0/6 | 0/6 |
  | interrupt, detach=false | 2, racing | 128 | "no running instance" / "operation not supported" | 0/3 | 0/3 |
  | interrupt, detach=true (/F, no /T) | 2, racing | 1 | "Access is denied" / "no running instance" | 1/3 | 0/3 |

  The old classifier accepted only 0 and 128, so 255 (job-1713) and 1 (reproduced) became "Failed to reap". The job object was
  meant to be the authoritative kill but only ran implicitly (handle close) after the taskkill verdict.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-29: one reap per call, job object first, verdict by what survived". The racing early
  kill is gone (the cancel wakes the reap immediately anyway). ReapCall: TerminateJobObject is the primary kill; taskkill runs only
  without a job (degraded path), for a detach call's full reap (its children broke away from the job), and as a second attempt on
  survivors. The verdict is liveness - the job's live PID list plus the root process (without a job: the PIDs taskkill named that are
  still running and started after the call) - polled up to 2 s. ClassifyReapResult(exit, stderr, survivors) is pure: nothing alive =
  success whatever taskkill said; anything alive = "still alive after the reap: PID ..." with taskkill's first stderr line.

### H-30 - New files created by DM tools are LF in a CRLF repo
- **First seen:** 2026-09-27 - job-1714 created DevMind.TUI/PromptHistory.cs and DevMind.TUI.Tests/PromptHistoryTests.cs; `git add`
  warned "LF will be replaced by CRLF". Existing files keep their line endings (H-22 / TextFileFormat); only the new-file branch is
  affected.
- **Second hit:** job-1715 - SlashCompletion.cs, SlashCompletionPopup.cs, SlashCompletionTests.cs.
- **Proposed fix:** for a new file, pick the dominant line ending of sibling files in the same folder (or .gitattributes /
  core.autocrlf), falling back to CRLF on Windows.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-30: new files take the repo's line ending". Rule (NewFileLineEnding, via
  TextFileFormat.WriteNew on every new-file path): .gitattributes eol= for the path (-text/binary = as given) > .sh is LF > dominant
  ending of up to 10 neighbouring files (same extension, then any, in the folder, then its parent) > CRLF on Windows; the content is
  normalised fully. core.autocrlf and $GIT_DIR/info/attributes are not read. No BOM on new files, as before.
- **Superseded in part by H-79:** new .ps1/.psm1/.psd1 files now get a BOM (line endings unchanged).
- **Test follow-up (2026-10-07):** TextFileFormatTests.WritePreserving_NewFile_IsWrittenAsGiven_WithoutBom (from b38cad0, which
  predates this rule) still expected new files written as given; b7326a4 changed WriteNew and left it. It failed or passed
  depending on the text files in %TEMP% (the neighbour rule samples the parent folder). H-30 is the intended behaviour, so the
  test was split: no BOM with content intact (endings normalised), and the platform ending in an isolated empty repo folder.

### H-31 - self_reported_incomplete fires on a finished job ("not run by me - the harness verifies it")
- **First seen:** 2026-09-27 - job-1714 ended `stopped_incomplete`, reason `self_reported_incomplete`, quoting the line "The full
  solution suite was not run by me - the harness verifies it." The work was complete; the harness's own test verification then ran
  1763/1763 green. Same detector as H-01, the opposite failure: a phrase match on a sentence that delegates verification rather than
  admitting a gap.
- **Second hit:** job-1715 - "- Did not run the TUI; did not commit." ("did not run"); the brief said "Don't run the TUI. Don't
  commit." Harness build + tests green (1849/1849).
- **Proposed fix:** don't flag when harness verification ran and passed for the same claim, or narrow the phrase list so "not run by
  me" followed by "harness verifies" doesn't count.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit 3f4af9b, tightened by "H-31: only a green harness TEST run outweighs a phrase-only
  self-report". Rule: an INCOMPLETE: marker always makes the job stopped_incomplete; a phrase-only hit is outweighed only by a green
  harness TEST run (verify_tests on, harness build and test verification both green) - then the job is `done` and the line is returned
  as `self_report_note`. A green build alone does not outweigh it ("The core defect is NOT fixed" still compiles). The phrase list is
  unchanged, so H-01's unverified jobs are still caught; delegated agents are now told that brief-forbidden steps are not INCOMPLETE
  items.

### H-32 - Agent runs an incremental build when the brief says `-t:Rebuild` (H-13 recurrence)
- **First seen:** 2026-09-27 - job-1712 and job-1714 both ran plain `dotnet build DevMind.slnx` despite an explicit `-t:Rebuild`
  instruction, then reported "0 warnings". The driver re-ran with -t:Rebuild both times (0/0, so no harm this time).
- **Proposed fix:** have build_verification itself run -t:Rebuild (or a clean build) when warning counts matter, so the agent's
  choice doesn't decide whether warnings are visible. See H-13.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-32: harness build verification runs a full rebuild". Rule (VerificationBuild): when the
  resolved build command is a single plain `dotnet build`, the harness verifies with `-t:Rebuild` and reports warning_count_verified =
  true plus warning_count parsed from that run; a command that is already a rebuild (-t:Rebuild / --no-incremental) runs unchanged and
  counts as verified; DEVMIND_BUILD_COMMAND overrides, other build systems, custom targets and composite commands run unchanged and
  stay unverified. DEVMIND_VERIFY_REBUILD=0 restores the incremental build. The agent's own choice of build no longer matters.
  Follow-up: verified warnings now fail the job - stopped_incomplete with `build_warnings`, the count and up to 5 warning lines
  (an unverified count never does).

### H-33 - TUI override-steer hook in Program.cs has no test
- **First seen:** 2026-09-27 - 6c45b7c. With the Program.cs call to Steer.InterruptForOverride disabled, all 471 TUI tests still
  pass; only the shared helper and decision function are tested. TuiAgenticHost can't be constructed without a live Terminal.Gui view.
- **Proposed fix:** move the steer-handler wiring behind a small testable seam (a function taking the mailbox result, depth and a
  cancel delegate), or accept the manual check as the coverage and say so here.
- **Status:** open (manual check passed 2026-09-27)

### H-34 - patch_file reports "Applied" but the edit is not in the file
- **First seen:** 2026-09-27 - job-1719 (plan mode), iteration 46: two `[PATCH] Applied to ...DevMind.TUI/Program.cs [two-way fallback]`
  lines, yet a later grep found none of the new text (`PlanModePromptNote`) and a read showed the original code. The agent's own
  diagnosis: the first edit's find text didn't match. The tool still reported success. Found only because the build then failed on
  the missing symbol.
- **Why it matters:** a silent non-landing patch is invisible when nothing downstream references the new code (comments, a changed
  constant, a removed line). Same family as the Sep 17 note "a patch_file silently didn't land on the auth-handler ctor line".
- **Proposed fix:** after applying, verify each edit's replace text is present in the written file (or re-read and diff); if not,
  report `[PATCH-FAILED: edit N not found after write]` instead of Applied. Check the two-way-fallback path specifically.
- **Root cause:** the iteration had TWO patch_file calls to Program.cs (iteration 45's output: one AUTO-READ, two Applied lines).
  AgenticExecutor resolves all of an iteration's patches before applying any, and PatchEngine.ApplyPatch spliced each edit into the
  content captured at RESOLVE time and wrote the whole file - so the second patch wrote original+edit2 over original+edit1, erasing
  edit 1. The first apply had refreshed the cache, so base == current and the merge gate took its two-way fallback: hence
  `[two-way fallback]` on both lines. Reproduced exactly (PatchLandingTests.TwoPatchesToTheSameFile_InOneIteration_BothLand failed on
  the old code with the same transcript and applied=2, errors=0). The agent's "find text didn't match" diagnosis was a guess.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-34: patches rebase onto the current file and are verified after the write". In
  PatchEngine.ApplyPatch (shared by the agent host, the TUI host and MCP patch_file): if the file changed since the patch was resolved,
  its FIND/REPLACE pairs are re-resolved against the current content (exact only; otherwise PATCH-FAILED, nothing written). After the
  write the file is re-read and each edit's REPLACE must be at the position it targeted (a pure deletion must lower the deleted text's
  count); otherwise `[PATCH-FAILED: ...] edit N did not land - <reason>`, the atomic batch is restored, and the edits that had landed
  are named. - Task-completion report shown twice in the TUI (prose + task_done summary)
- **First seen:** long-standing (user: "pretty much always"); confirmed 2026-09-27 in a plan-mode run.
- **Fix:** ac4965f - when the terminal iteration already drew >= 40 visible prose chars, task_done's summary collapses to one dim
  line and is parked for Ctrl+O / /expand; ask_caller never collapses; history unchanged.
- **Status:** fixed, deployed 1.0.568 (2026-10-04); live check pending

### H-36 - TUI intermittently drops the first character of a prompt
- **Seen:** 2026-09-27 twice. ~15:47 local: "create a file hello.txt containing hi" was echoed and SAVED to history as
  "reate a file..." (SQL Server row 74890). ~18:30: user reported "create nothing, just reply..." lost its 'c' (first prompt after
  a fresh TUI start + Shift+Tab).
- **Ruled out (18:33-18:37, DEVMIND_TUI_DIAG on):** the key parser / app-level handler (the 'c' KeyDown reached the input box);
  Shift+Tab followed by typing (echo "create test" intact); a Windows Terminal paste into the empty box (echo intact); the history
  save path (no char stripping; stores inputBox.Text.Trim()).
- **Hunch, unproven:** a timing race right after TUI start or a mode switch (both occurrences were the first prompt in that state).
- **Next time:** note exactly what preceded it (fresh start, mode switch, paste, fast typing, popup open) and add a send-path trace
  (input box text at Accepting vs what is echoed/saved).
- **Status:** open, not reproducible on demand

### H-37 - Job timeout should fire only on a stall, not on wall-clock time
- **First seen:** 2026-09-28 - job-1726 (rewind git file checkpoints) was cancelled at the 30-minute wall-clock limit while still
  making progress (iteration 122 of 200, 17/20 new tests passing). Iterations run slower when BEAST's GPU is shared with other
  work, so the same job takes longer in wall-clock time.
- **Decision (Paul):** a job that is progressing is already bounded by max_depth; the timeout exists to catch hangs. Replace the
  wall-clock kill with a STALL timeout: kill only when no iteration has completed (and no tool call has returned) for N minutes.
  No absolute wall-clock cap.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-37: delegated jobs time out on a stall, not on wall-clock time". The
  wall-clock CancelAfter is gone. A watchdog runs for the agent turn only and cancels when the job's JobLiveness record
  shows no progress for timeout_minutes (the name is kept; it is now the stall window, default 10, range 1-240).
  Progress events: every SSE data chunk the model server streams (text, think and tool-call argument deltas; not
  DevMind's own [CONTEXT] status lines), each executed tool block returning, each shell/test command starting and
  returning, each line a running shell command streams, and each completed iteration. A shell or test command holds the
  clock while it runs, until its own timeout plus one window has passed. The test baseline and the build/test
  verification run outside the watchdog on their own timeouts. A stalled job is Cancelled with error "stalled: no
  progress for N min (last progress: <what> at <time> UTC)". Tests: JobLivenessTests, StallTimeoutJobTests.

### H-38 - /rewind files restores LF working files as CRLF under core.autocrlf=true
- **First seen:** 2026-09-28 - found by job-1727 while fixing the file-checkpoint tests. BEAST's system gitconfig sets
  core.autocrlf=true. Capture uses `git add -A` into a temp index, which normalises line endings; restore uses
  `git cat-file --filters`, which applies checkout conversion. A working file that was LF is therefore captured as LF and restored
  as CRLF: git sees no change, but the bytes differ. The DevMind working tree has many LF files.
- **Options:** accept (git treats the content as identical; the next commit normalises anyway), or capture raw working-tree bytes
  (hash each file without filters) so restore is truly byte-for-byte.
- **Decision:** judge from real /rewind files runs before changing anything.
- **Status:** open, watching

### H-39 - A deployed TUI older than the MCP client change deletes `mcpServers` from devmind.json
- **First seen:** 2026-09-29, while adding MCP client part 1 (see docs/mcp-client.md). `TuiConfig.Save()` re-serializes
  only the properties it models. Before this change it had no `mcpServers`, so any TUI save (`/mode`, `/rules`,
  `/depth-cap`, ...) silently dropped a hand-added block. The fix is `TuiConfig.McpServers`, a raw `JsonObject` kept verbatim
  and pinned by `McpServerConfigTests.TuiConfig_save_round_trips_the_block_verbatim`. It only helps once deployed.
- **Watch:** after deploy, confirm the `comfy` entry survives a `/mode` toggle. The same trap applies to ANY future key
  added to devmind.json by hand without a TuiConfig property.
- **Status:** fixed, deployed 1.0.568 (2026-10-04)

### H-40 - Claude Code's LSP index stays stale after a package restore and after out-of-editor edits
- **First seen:** 2026-09-29, during MCP client parts 1 and 2. `dotnet add package ModelContextProtocol` restored
  2.2.0 into DevMind.Core, and `dotnet build` resolved it at once. The LSP diagnostics kept reporting
  `ModelContextProtocol` / `McpClient` / `CallToolResult` as CS0246 "could not be found" for the whole of part 1 and
  on into the next session. In part 2, members added to project files by a script (`BlockType.McpCall`,
  `ResponseBlock.McpServer`, `ToolCallResult.RawArguments`) also stayed "missing" in the LSP diagnostics of
  dependent files, even after a clean build.
- **Why it matters:** the brief says to confirm SDK APIs with LSP hover / go-to-definition. With a stale index that
  check is impossible, and the diagnostics look like real compile errors. An agent that trusts them would "fix"
  code that compiles.
- **Workaround used:** check SDK APIs by reflection over the restored DLL plus its XML docs, and treat
  `dotnet build` as the truth over LSP diagnostics.
- **Proposed fix:** reload the workspace (or restart the language server) after a restore or a
  `*.csproj` change, and when files change outside the editor.
- **Status:** open

### H-41 - MCP calls missing from the action journal
- **First seen:** 2026-09-29, live check after deploying 2a5eb31. job-1739's result had `"mcp": {"calls": 3}` but
  `"actions": []`. Shell commands and file edits are journaled; calls to external systems were not, so a reviewer
  could not see what the agent did to them.
- **Cause:** the journal is written inside `BufferedAgenticHost`'s own operations (`run_shell` in `RunShellAsync`),
  and MCP calls run in the executor, so no journal call existed on their path.
- **Fix:** the executor's `McpCall` case journals every call that runs — ok, error or timeout alike — as kind `mcp`.
  It writes through an `IActionJournal` capability that `BufferedAgenticHost` implements. The detail is
  `server.tool {args≤500} → outcome, N chars, S.s s` (see docs/mcp-client.md).
- **Status:** fixed, deployed 1.0.568 (2026-10-04). Verify: a job with mcp_servers shows one `mcp` action per call.

### H-42 - A crashed MCP server was relaunched silently
- **First seen:** 2026-09-29, job-1740: the job's comfy-mcp (PID 49700) was killed mid-job. The next `mcp__comfy__which`
  succeeded after the automatic relaunch, and neither the transcript nor the journal said so.
- **Fix:**
  - `McpClientManager` raises a `Notice` once per relaunch: `[MCP] comfy restarted (previous process exited: exit
    code N)`, or `(restart requested)` for `/mcp restart`.
  - It raises one more when two failures in a row stop automatic relaunching (`not restarted: failed twice in a
    row…`), once, not per call.
  - The TUI prints notices to the transcript. Headless sessions write them to the job transcript and journal them as
    `mcp_restart`.
- **Status:** fixed, deployed 1.0.568 (2026-10-04). Verify: kill a job's MCP server mid-job and look for the line and the
  `mcp_restart` action.

### H-43 - "INCOMPLETE: none" still trips self_reported_incomplete when followed by text or a bullet
- **First seen:** 2026-10-01 (Strata / Qwen3.8-Flash-Next backend), job-1850 (`- INCOMPLETE: none. The scheduled-task
  registration is explicitly left to the caller`) and job-1861 (`INCOMPLETE: none. (Full-suite run intentionally delegated to the
  harness per job rules.)`). Both jobs were finished and clean; both ended `stopped_incomplete / self_reported_incomplete`.
  job-1863 (`INCOMPLETE: none.` alone) correctly ended `done`.
- **Cause:** detector v1.3 treats the marker as "none" only when the WHOLE marker text is none/nothing/n-a; an explanatory sentence
  after it, or a leading list bullet, makes it count.
- **Fix:** a marker whose text STARTS with none / nothing / n/a / na / -, optionally after a list bullet (`-`, `*`, `1.`), and
  followed by punctuation or a sentence is NOT incomplete. "INCOMPLETE: none of the tests ran" must still fire (word-boundary on
  "none" followed by "of").
- **Prompt side (done 2026-10-01):** system-prompt.md now says to write the INCOMPLETE word only when something is unfinished.
- **Reopened 2026-10-02:** job-2104 (`INCOMPLETE: none. Only the TotalAgility page changed; ...`) tripped the same way, and
  job-2118 ended `stopped_incomplete` on `INCOMPLETE: full solution test suite (1308 + 11 new) not run by me — harness verifies
  it. Nothing else outstanding.` with build verification clean (0 warnings) and test verification green (1319, +11),
  self_report_note null. Its status already read stopped_incomplete while the tail's last line was `[job] test verification:
  running...`.
- **Cause (job-2118):** NOT an ordering bug. The worker already holds the job in Running through build and test verification
  and publishes Done only after both settle; IsIncomplete / IncompleteReasons / SelfReportNote all require Done. Two real causes:
  (1) H-31's gate let a green harness test run excuse only a Weak (phrase-list) hit; an explicit INCOMPLETE: marker (Strong)
  stopped the job whatever the harness measured. (2) Nothing was appended to the tail after verification finished, so a
  finished job's last tail line was still "test verification: running..." — which read as a verdict issued mid-verification.
- **Fix (done 2026-10-02):**
  - AgentJob.SelfReportMakesIncomplete: ANY self-report (marker or phrase) stops the job unless HarnessTestVerified (verify_tests
    on, build verification passed, test verification passed). When it is excused, the line is quoted in self_report_note.
    verify_tests off / failed / requested-but-not-run, or a green build alone → stopped_incomplete as before.
  - SelfReportedIncompleteDetector v1.5: the none-word (none / nothing / n/a / na / dash), optionally "outstanding" /
    "remaining" / "left" / "pending", followed by end of line, a sentence after `.` `!` `;`, or a parenthesis or dash, is the
    all-clear. A word straight after it ("none of the tests ran", "n/a for build, but ...", "nothing compiles yet") or a comma
    ("none, but ...") still fires.
  - The worker appends `[job] build verification: passed|failed|skipped` and `[job] test verification: passed|failed (N tests)`
    after each run, so the tail no longer ends on "running..." once the verdict is out.
  - SelfReportedIncomplete is no longer cached while Result is null (a read before the answer existed would have pinned None).
  - Tests: SelfReportVerificationGateTests (marker x verification table, job-2118 verbatim green / failed / off / not run,
    none-markers incl. job-2104 → done with no note, status during a held test run is `running` with no reasons or note, then
    `done` + note); SelfReportedIncompleteDetectorTests (trailing-explanation none-markers, comma and word negatives).
- **Trade-off:** an `INCOMPLETE: <real gap>` line on a job whose harness tests are green now ends `done` — the gap is in
  self_report_note, not incomplete_reasons. A driver must read self_report_note.
- **Status:** fixed (2026-10-02).

### H-44 - DevMind's own test suite writes fake jobs into the live tasks folder
- **First seen:** 2026-10-01: result sidecars job-1769..job-1848 were created in 4 minutes (11:28-11:32 UTC) while job-1768's
  test verification ran the McpServer tests. Their working_dir is a temp fixture folder (`%TEMP%\devmind_testcount_job_...`,
  `devmind_stall_job_...`, `devmind_h31_...`). They consume real job numbers and pollute anything that reads the tasks folder
  (dm-watch, dm-daily - which now filters working_dir under %TEMP% as a workaround).
- **Again 2026-10-01 ~11:00-11:40:** job ids jumped from job-1866 to job-1954; all 83 result files in between have a
  working_dir under %TEMP% (test fixtures) - a DevMind test run in another session.
- **Fix:** every test that constructs an AgentJobManager / HeadlessSession must use a per-test tasks dir AND a per-test job-id
  counter. TestTasksDirInitializer evidently does not cover the harness's `dotnet test` run; check whether it is a module
  initializer in every test assembly that creates jobs, and whether the job-id counter file is shared.
- **Recurrence 2026-10-02 (found via a test failure):** `TranscriptDirOverrideTests.StubJobs_WroteArtifactsToPrivateDir_NotTheGlobalFolder`
  failed in full McpServer runs ("DEVMIND_TASKS_DIR should be set ...") but passed alone - on 64e86d5 and f6e977a alike. The test run
  at 13:28 wrote job-2094..job-2102 into the live folder and moved the live `_jobcounter.txt` to 2102.
- **Root cause:** not the initializer. TestTasksDirInitializer is a [ModuleInitializer] and works. `ResultSidecarTokenUsageTests`
  (added in 6b9b917, 2026-10-01 07:34 - the start of the leak) set DEVMIND_TASKS_DIR to its own dir and, in Dispose, set it to
  **null** instead of restoring the prior value. Every test that ran after it in the same process fell back to the production
  default `%TEMP%\devmind\tasks`, so all its stub jobs, transcripts and job ids went to the live folder. The job-id counter is
  per tasks dir, so it was hit too.
- **Fix:** `ResultSidecarTokenUsageTests` captures the prior value and restores it. Every other DEVMIND_* env mutation in
  Core.Tests and McpServer.Tests already restores (checked by grep). New `[Collection("ProcessEnvironment")]`
  (`ProcessEnvironmentCollection`, DisableParallelization = true) in both assemblies, on every class that repoints
  DEVMIND_TASKS_DIR or DEVMIND_GLOBAL_DIR. Both assemblies already turn off parallel collections in xunit.runner.json, so this
  is a second safeguard. Verified: 3 full McpServer runs in a row, 0 failures (StubJobs passes inside the full run), and the live
  folder listing and `_jobcounter.txt` are byte-identical before and after.
- **Leftovers (not deleted):** 276 stub-job result sidecars plus their 276 transcripts in `%LOCALAPPDATA%\Temp\devmind\tasks`,
  job-1769..job-2102 (159 dated 2026-10-01, 117 dated 2026-10-02). They are identified by a working_dir under `%TEMP%\devmind_*`
  (testcount_job, mcpjob, noexec_job, stall_job, steer_guard, showthinking_job, effort_job, verifyrace_job, jobend_bak, h31,
  h32). The 330 other sidecars are real jobs. Safe to remove by that working_dir filter whenever convenient.
- **Status:** fixed - commit "H-44: ResultSidecarTokenUsageTests restores DEVMIND_TASKS_DIR; env-seam tests in one serial
  collection". Test code only; nothing to deploy.

### H-45 - Test baseline measured on a broken build gives a misleading delta
- **First seen:** 2026-10-01, job-1859 (continuation of job-1858): the job-1858 tree had a test file that did not compile, so
  the continuation's baseline run measured only the Core tests (101) and the result reported `delta +747`. The real change was +17.
- **Fix:** if the baseline build fails, set `baseline_unavailable_reason: "baseline build failed"` and `delta: null` instead of
  reporting a partial count.
- **Done (2026-10-04):** the harness now runs a plain build (the resolved build command, no -t:Rebuild) right before the baseline
  `dotnet test`. If it fails, the baseline test run is skipped: baseline_total null, delta null, baseline_unavailable_reason
  "baseline build failed", and the note carries the first error ("baseline build failed: <file>(l,c): error CS0103: ...").
  The tail says "[job] test baseline: skipped — baseline build failed (exit N: <first error>)". No build command resolved →
  the baseline runs as before.
- **Detection choice:** an explicit build, not a scan of the test run's output. `dotnet test` exits non-zero for a failing
  test exactly as for a compile error, and a failing test's message can quote compiler text (DevMind's own tests assert on
  "error CS..." strings), so an output scan could take a red test for a broken build. A build never runs tests. RunTestSuiteAsync
  does not build first (H-11 changed run_tests, not the harness suite run); `dotnet test` then reuses the build's output, so
  the extra cost is an up-to-date check.
- **Tests:** BaselineBuildAndForcedTestsTests (`BaselineOnATreeThatDoesNotCompile_IsNotTaken_NoPartialCount`,
  `ABaselineWithFailingTests_OnATreeThatBuilds_IsARealCount` — its failure message quotes "error CS0103",
  `FirstErrorExcerpt_NamesTheCompilerError`). Mutation check: disabling the build-failed branch fails
  `BaselineOnATreeThatDoesNotCompile_IsNotTaken_NoPartialCount`.
- **Status:** fixed, pending deploy - commit "H-45/H-09: no baseline on a broken build; forced test verification on
  build-affecting changes; close H-10".

### H-46 - Nudge when the agent reads build output to explain a failure
- **First seen:** 2026-10-01, job-1859: twice spent stretches grepping `*.deps.json` and listing bin/ while the cause was a
  one-line product bug in the page's comparison; an override steer was needed. Same family as the UTF-8 DLL scans (Sep 21-24).
- **Fix:** when a read/grep/list target is under `bin\`, `obj\`, or is `*.deps.json` / `*.dll` / `*.pdb` during a job with a
  failing test, inject once: "Build output is never the evidence. Print the failing assertion and the actual value, fix what that
  shows." (H-19-style hint.) Prompt rule added 2026-10-01; this is the harness backstop.
- **Done (2026-10-04):** while the latest build/test run is failing, a read_file / grep_file (filename), find_in_files /
  list_files (glob) under a `bin\` / `obj\` segment or on a `.deps.json` / `.runtimeconfig.json` / `.dll` / `.pdb`, or a shell
  command with a read verb (Get-Content, Select-String, Get-ChildItem, type, cat, findstr, ...) on such a path, injects once:
  "Build output is never the evidence. Print the failing assertion and the actual value, and fix what that shows." "Failing" is
  the latest run_build / run_tests / build-or-test shell command: test runs by their summary (also when the model printed it
  through Select-String), builds by exit code. A build command that mentions bin\ is not a read.
  Same framing/journal/transcript as H-25/H-26 (`[HARNESS GUARD]`, journal kind `nudge`, `[GUARD] nudge injected`), once per key per job turn;
  fed a structured record per tool call (`ToolCallEvidence`: name, arguments, the result text the model was handed,
  exit code) built from the iteration by `HarnessNudgeEvidence.ToolCalls` — not re-parsed from flattened text. Code: DevMind.Core\ToolCallNudges.cs.
- **Tests:** ToolCallNudgesTests `H46_*` (each target shape, shell readers, green job / no run yet / green again do not fire).
- **Status:** fixed, pending deploy - commit "H-46/H-47/H-50/H-51b: per-tool-call harness nudges; close H-51a".

### H-47 - Nudge after repeated failed web fetches for framework source
- **First seen:** 2026-10-01, job-1858: "burned many iterations trying to confirm ServerAddressesFeature's constructor/namespace
  from GitHub source (repeated 404s) instead of just writing the fake and letting the compiler answer" (agent's own words). The
  job ended with its tests unwritten.
- **Fix:** after 2 consecutive web_fetch / learn_fetch failures (404 or not-found) in a job, inject: "Stop fetching. Write the
  code (or your own class implementing the interface) and build - the compiler is the reference." Prompt rule added 2026-10-01.
- **Done (2026-10-04):** 2 failed web_fetch / learn_fetch calls in a row inject once "Stop fetching. Write the code (or your own
  class implementing the interface) and build — the compiler is the reference." Failed = the tool's error / no-content marker
  (`[web_fetch error] 404 NotFound`, `[learn_fetch] No content ...`), an empty result, or a short (< 300 chars) page that says
  404 / not found. A successful fetch resets the count; other tools in between do not.
  Same framing/journal/transcript as H-25/H-26 (`[HARNESS GUARD]`, journal kind `nudge`, `[GUARD] nudge injected`), once per key per job turn;
  fed a structured record per tool call (`ToolCallEvidence`: name, arguments, the result text the model was handed,
  exit code) built from the iteration by `HarnessNudgeEvidence.ToolCalls` — not re-parsed from flattened text. Code: DevMind.Core\ToolCallNudges.cs.
- **Tests:** ToolCallNudgesTests `H47_*`.
- **Status:** fixed, pending deploy - commit "H-46/H-47/H-50/H-51b: per-tool-call harness nudges; close H-51a".

### H-48 - Block mutating git commands in delegated jobs
- **First seen:** 2026-10-01, job-1862: `git stash` -> run the suite on the base -> `git stash pop` inside the working tree to
  compare before/after. It restored cleanly this time; a failed pop would lose the job's uncommitted work (Paul owns commits).
  Seen before on 2026-09-18.
- **Fix:** the shell guard (which already blocks Stop-Process) refuses `git stash|checkout|switch|reset|clean|restore|add|commit|
  rebase|merge` in delegated jobs unless allow_commit is set, with a message: "read-only git only (status, diff, log, show)".
  Prompt rule added 2026-10-01.
- **Status:** fixed, deployed 1.0.574 (2026-10-04) - commit "H-48: shell guard blocks mutating git in delegated jobs". Rule: `GitWriteGuard.Classify`
  (one git lexer, now with an `allowCommit` flag threaded through `IsBlockedHeadlessCommand` and `BufferedAgenticHost.AllowCommit`,
  set from the job's allow_commit) refuses git subcommands that change the repo, index, refs or working tree: stash (not `stash
  list|show`), checkout, switch, reset, clean, restore, add, rm, mv, commit, rebase, merge, cherry-pick, revert, am, apply, pull,
  push, fetch, gc, prune, update-ref, worktree (not `worktree list`), tag/branch create-delete-rename forms, config writes, remote
  add/remove/set-url etc., plus submodule, bisect, notes, update-index, filter-branch, symbolic-ref, sparse-checkout, init, clone,
  read-tree, checkout-index and replace. Reads pass: status, diff, log, show (H-59 write rule unchanged), blame, ls-files, ls-tree,
  rev-parse, rev-list, cat-file, describe, shortlog, grep, bare/`--list`/`-a`/`-v` branch, bare/`-l` tag, `remote -v`, `config
  --get*`/`--list`. With allow_commit only add and commit are let through. The subcommand is found past `-C <dir>`, `-c k=v`,
  `--no-pager`, `--git-dir`/`--work-tree`, for `git`, `git.exe` or a quoted path to git.exe, and inside `cmd /c "..."` /
  `powershell -Command "..."` (the wrapped line is re-classified, so a redirect of `git show` inside one is now caught as well).
  Reason: "read-only git only in delegated jobs (status, diff, log, show, blame, ls-files...); Paul owns commits"; the
  [BLOCKED] text points the agent at `git diff` / `git show` for base comparisons. Restore/write cases keep RestoreReason /
  WriteReason. `git checkout main` and `git checkout -b feature`, previously allowed under H-59, are now blocked.
  Tests (HeadlessGuardrailTests): `MutatingGit_IsBlocked` (one case per subcommand), `MutatingGit_IsBlocked_PastGlobalOptionsAndWrappers`
  (incl. `git -C sub stash`, `cmd /c "git stash"`, job-1862), `ReadOnlyGit_IsAllowed` (incl. `git --no-pager log`, `git branch`,
  `git config --get user.name`), `MutatingGit_ReasonNamesReadOnlyGitAndOwner`, `AddAndCommit_BlockedWithoutAllowCommit_AllowedWithIt`,
  `AllowCommit_StillBlocksEverythingButAddAndCommit` (incl. `git push`), `RestrictedHost_BlocksGitStash`; GitWriteGuardTests:
  `BranchCheckout_IsBlockedAsMutation`, H-59 `git show` cases unchanged.

### H-49 - think:true silently ran at reasoning effort xhigh
- **First seen:** 2026-10-01, after the switch to Strata (Qwen3.8-Flash-Next). Its chat template (and the Qwen3.8-27B one)
  reads `chat_template_kwargs.reasoning_effort` when thinking is on, and treats a missing value as `xhigh`, which adds a
  "think carefully" system line. DevMind sent only `{enable_thinking}`, so every think:true job ran at xhigh.
- **Fix:** with thinking on, the request now sends `reasoning_effort` (default `medium`, which adds no instruction).
  devmind_task_start takes `reasoning_effort` (low|medium|high|xhigh). Supplying it implies think, and continuations
  inherit it. The start response and devmind_task_result echo it (null when thinking is off). devmind.json
  `reasoningEffort` sets the default for MCP jobs and the TUI. With thinking off, the request is unchanged:
  `{enable_thinking:false}`.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) (commit "Default reasoning_effort to medium when thinking is on; add reasoning_effort
  to devmind_task_start"). Verify: a think:true job's request carries `"reasoning_effort":"medium"`.
- **Superseded in part by H-84 (2026-12-05):** the "medium" default is gone - "medium" was this template's rule, not a universal one, and
  qwen4-35b-a3b-ultra raises on it. A think:true job with no explicit effort now carries `{"enable_thinking":true}` and no
  reasoning_effort, so each model runs at its own default; the per-job `reasoning_effort` and devmind.json "reasoningEffort" remain,
  validated against the model's ModelProfiles row. See H-84.

### H-50 - Nudge when the agent pages shell output instead of reading the file
- **First seen:** 2026-10-01, job-1954: read an old file version as `git show HEAD:<file> | Select-String ... | Select-Object
  -Skip 13`, then `-Skip 16`, `-Skip 19`, `-Skip 22` - one shell call per few lines. Harmless but slow and context-heavy.
- **Fix:** when 3+ consecutive shell calls differ only in a -Skip/-First/head/tail offset over the same source, inject once:
  "Use read_file (start_line/end_line), or `git show <rev>:<path>` redirected to a file and read that."
- **Done (2026-10-04):** 3 consecutive run_shell calls that are the same after their paging numbers are replaced (-Skip / -First /
  -Last / -Head / -Tail / -Index / -TotalCount, `head -n`, `tail -n`, `tail -20`), with at least two different offsets, inject
  once "Use read_file with start_line/end_line, or write the output to a file once and read that." Any other tool call between
  them breaks the run. The same command three times is not paging (that is H-51b's case).
  Same framing/journal/transcript as H-25/H-26 (`[HARNESS GUARD]`, journal kind `nudge`, `[GUARD] nudge injected`), once per key per job turn;
  fed a structured record per tool call (`ToolCallEvidence`: name, arguments, the result text the model was handed,
  exit code) built from the iteration by `HarnessNudgeEvidence.ToolCalls` — not re-parsed from flattened text. Code: DevMind.Core\ToolCallNudges.cs.
- **Tests:** ToolCallNudgesTests `H50_*`, ToolCallNudgesSessionTests `PagingShellOutput_NudgeInjectedOnce_AndJournalled` (end to end).
- **Status:** fixed, pending deploy - commit "H-46/H-47/H-50/H-51b: per-tool-call harness nudges; close H-51a".

### H-51 - Override steers are not consumed while the agent repeats one shell command
- **First seen:** 2026-10-01, job-1866: an override steer was queued at iteration 78 while the agent re-ran the same single test;
  it kept re-running the same isolation test (isoF..isoK, 6+ identical commands) through iteration 89 with no sign of the steer,
  and had to be cancelled. On other jobs today overrides were folded in at the next boundary.
- **Fix:** (a) check whether the steer was actually consumed (journal disposition) and why not; (b) a repeat-command guard:
  the same shell command 3x in a row with identical output -> inject "same command, same result; state your hypothesis and the
  one different command that tests it" (the prompt already says this; the model ignored it under a loop).
- **(a) closed, no defect (2026-10-04):** job-1866's journal (job-1866.result.json) shows the override steer CONSUMED — journal
  entry 72 (1-based), kind `steer`, success true — and obeyed: every later command dropped the
  `$env:ASPNETCORE_ENVIRONMENT="Staging"` prefix (the steer said the test already passes under Staging). The agent then
  started a second loop on the same test (entries 73-82). Not a steer-consumption defect; (b) is the backstop for the loop.
- **(b) done (2026-10-04):** the key is semantic, because none of job-1866's runs (11 before the steer, 10 after) were
  byte-identical (redirect targets isoA.txt ... isoK.txt; later commands differ by one character):
  - test runs (`dotnet test` shell commands, run_tests): key = project/solution + `--filter` value, normalized; redirects
    (`> f`, `*> f`, `2>&1`), `| Out-File` / `| Tee-Object`, env-var statements, loggers, verbosity and everything after the
    `dotnet test` statement are ignored (quote-aware, so a `|` inside the filter stays). Outcome = the summed
    Failed/Passed/Skipped/Total counts (found anywhere in a line, so the model's own `L57: Passed! ...` excerpt counts) plus the
    failing names (TestRunOutcome.Parse).
  - other shell commands: redirect targets, capture pipes, temp-file paths and digits stripped from the command; output compared
    after removing only volatile numbers (durations, clock times, dates, GUIDs, temp paths) — a changed count is a changed result.
  - 3 in a row with the same key and outcome inject once "Same tests, same result, three times. State in one sentence what
    question you are still answering and the one different command that would answer it — or move on."
  - A file change (save/append/patch/delete/rename) starts the streak over: re-running after an edit is the normal loop. Reads in
    between do not.
  - No double nudges: a run whose failing tests are named is H-58's (RepeatedTestFailureGuard) — the same parser decides — and a
    repeated compile error is H-25's; paging commands are H-50's.
  Same framing/journal/transcript as H-25/H-26 (`[HARNESS GUARD]`, journal kind `nudge`, `[GUARD] nudge injected`), once per key per job turn;
  fed a structured record per tool call (`ToolCallEvidence`: name, arguments, the result text the model was handed,
  exit code) built from the iteration by `HarnessNudgeEvidence.ToolCalls` — not re-parsed from flattened text. Code: DevMind.Core\ToolCallNudges.cs.
- **Tests:** ToolCallNudgesTests `H51b_*` (job-1866 replay with isoA..isoE redirect files and differing line numbers/durations
  fires on the 3rd, once; different filter / changed outcome / file change start over; key normalization; run_tests; generic
  shell; `H51b_AndH58_DoNotBothFire_ForTheSameRepeatedFailingTests`; `H51b_ARepeatedCompileError_IsLeftToH25`). Mutation check:
  putting the redirect target back into the key fails `H51b_Job1866Replay_SameFilterDifferentRedirectFiles_FiresOnTheThird_Once`.
- **Status:** fixed, pending deploy - commit "H-46/H-47/H-50/H-51b: per-tool-call harness nudges; close H-51a".

### H-52 - A narration-only reply ends a delegated job as "done"
- **First seen:** 2026-10-02, VLink.Warehouses: job-1974 ended `state: done` after 85 iterations. Its whole answer was one line of
  narration ("Let me confirm `MailConnectionSettingsJson` API ... then check the `SmtpSecurityMode` enum values.") - no task_done,
  no report. Its continuation job-1975 ended `done` after 2 s the same way ("Let me read the Notifications CreateConnection tail ...").
- **Root cause:** on a no-tool-call reply, `LoopDriver` has two guards - the narration-stall retry (`NarrationRetryUsed`) and the
  prose-finish re-prompt (`PromptedForTaskDone`) - each one-shot, reset only in `LoopState.ResetForUserTurn()`. `HeadlessSession`
  calls that once per job, so a delegated job got ONE of each for its whole life: an early stall spent them, and the next
  narration-only reply hit "accepting prose-finish" -> terminal. The headless result then had no harness reason and a non-empty
  answer, so neither H-20's `no_final_answer` nor H-01's self-report classifier fired, and the job read as `done`.
- **Fix:** (1) the guards are per stall: any iteration with a tool call resets both, plus a new
  `LoopState.ConsecutiveNoToolCallResponses`; 3 consecutive no-tool-call responses
  (`LoopDriver.MaxConsecutiveNoToolCallResponses`) always terminate. Applies to the TUI too; its prose answer is still a valid end.
  (2) Headless only: a terminal iteration with no task_done, no ask_caller and no harness reason sets
  `HeadlessAgentResult.EndedWithoutTaskDone`; the answer keeps the last prose under
  `[INCOMPLETE: ended without task_done — last message was narration]` (no prose -> answer stays empty and `no_final_answer` also
  fires). `AgentJob.IsIncomplete` / `IncompleteReasons()` extend H-20's path: `stopped_incomplete` with `ended_without_task_done`.
  Tests: `NarrationStallPerStallTests` (job-1974/1975 narration verbatim); removing the reset fails
  `SecondNarrationStall_AfterAToolCall_GetsItsOwnRePrompt_AndReachesTaskDone`.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-52: stall guards per stall; a job ending without task_done is stopped_incomplete".

### H-53 - Missing or misnamed tool arguments surface as raw null exceptions
- **First seen:** 2026-10-02, VLink.Warehouses jobs 1971-1977: `[READ ERROR] : Value cannot be null. (Parameter 'key')` and
  `[GREP ERROR] : ...` many times (empty file name), and `[FILE ERROR] : Value cannot be null. (Parameter 'path2')` from a
  create_file with the path under the wrong key. The model guessed its way to the fix.
- **Root cause:** `ToolCallMapper.GetArg` returns null for a missing key and `MapSingle` built blocks with a null FileName
  without telling anyone. The executor then indexed `ToolResultContents[null]` (read/grep/diff), and the host did
  `Path.Combine(dir, null)` (create_file), and the raw exception message became the only feedback.
- **Fix:** `ToolCallMapper.ValidateArguments` checks the required arguments of read_file, grep_file, find_in_files, create_file,
  append_file, patch_file, delete_file, rename_file, diff_file, list_files and run_shell before anything runs. The required keys come
  from `ToolRegistry`'s schemas (every parameter not marked `[optional]`), not a hand-written list. (`write_file` is an MCP-server
  tool, not in the agent catalogue.) A missing or blank one (blank `content` is allowed: an empty file is legitimate) means the call is
  not executed. Its tool result is `[TOOL ERROR] read_file: missing required argument 'filename'. Received: path, start_line.
  Expected: filename (required), start_line, end_line, force_full.` (`ToolCallResult.ArgumentError`, returned first by
  `LoopHelpers.BuildToolResultContent`). An unknown tool name now gets `[TOOL ERROR] Unknown tool call: x` as its result instead of
  `[Executed]`. Second safeguard: `AgenticExecutor` (read/grep/diff/create/append/delete) and `BufferedAgenticHost` (save/append/read)
  report "no file name was provided" instead of the exception.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-53/H-54/H-55: tool argument errors are reported, patch edits validated, per-call
  read results". Tests: `ToolArgumentValidationTests`.

### H-54 - patch_file edits with the wrong keys are skipped silently
- **First seen:** 2026-10-02, job-1973: `[PATCH] Block 1: FIND is empty after fence stripping — skipping.` repeatedly - the model
  sent edits keyed `old_text`/`new_text`, and later wrote "use find/replace keys (not new_text/old_text)" in its own notes.
- **Root cause:** `ToolCallMapper` skipped every edit item without `find` (`if (string.IsNullOrEmpty(f)) continue;`). With no
  usable pairs it fell back to the top-level `find` (also absent) and produced an empty FIND that `PatchEngine` skipped. A malformed
  `edits` JSON fell back the same way, and an item missing `replace` was silently turned into a deletion.
- **Fix:** an `edits` array, when given, must be usable as a whole. A bad item rejects the call with e.g. `patch_file: edit 1 has
  no 'find' key (keys: old_text, new_text). Each edit must be {"find": ..., "replace": ...}.`, and likewise for a missing `replace`,
  an empty `find`, a non-object item, an empty array or non-JSON. There is no fallback to the top-level find/replace when `edits`
  was given, and no aliases. Without `edits`, `find` and `replace` are both required. `ToolCallMapperTests` pinned the old fallback;
  it now pins the error.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - same commit as H-53. (Known aliases are accepted since H-56; the error now fires only for
  genuinely unknown keys.)

### H-55 - A grep and a read of the same file in one turn return the same result
- **Reported as:** "invalid regex is a silent no-match" - job-1973's grep_file `ConnectAsync|Calls.Add("connect` "returned only the
  [READ:] echo and no GREP section", and the agent concluded "grep_file is broken for patterns containing parentheses".
- **Actual cause (from the job-1973 transcript):** the grep worked - `[GREP] 5 matches for "ConnectAsync|Calls.Add("connect"` -
  and grep_file/find_in_files are not regex at all (`SearchPattern`: case-insensitive substring, `|` = OR), so an unbalanced paren
  cannot fail. The same turn also ran read_file on the same file. Read, grep and diff results are all filed under the file name in
  `ExecutionResult.ToolResultContents`, so the read overwrote the grep and both tool messages carried the read. The same collision
  hits two reads of different ranges of one file in one turn.
- **Fix:** read_file, grep_file, diff_file, find_in_files and list_files also file their result under the call's id
  (`ExecutionResult.ToolResultsByCallId`, keyed by `ToolCallResult.ResultId`), and `LoopHelpers` prefers it. The filename-keyed map
  is unchanged for its other readers (training log, MCP).
- **Finished (second commit):** three more ways a call could get another call's result in the same turn.
  - patch_file reported from turn-wide state (`PatchedPaths`, `Errors`) and filed its post-patch view under the file path, the key
    read_file used. Each patch call now gets a result built from only its own outcome (`ExecuteBatchPatchesAsync` keeps a per-call
    scope), filed under its call id, formatted by the same `LoopHelpers` code.
  - Patches ran after EVERY other call in the turn, so patch_file then read_file read the pre-patch text, and patch_file then
    run_build built unpatched code. Calls now run in call order. Consecutive patch calls still form one batch (one diff-preview
    card), applied before the next non-patch call.
  - create_file / append_file / delete_file / rename_file reported from turn-wide lists, so a failed create_file after a
    successful one was told "[File created: <the other file>]". Each now gets only what it added (`WriteCallScope`).
  - Also: plan mode's `[PATCH-REFUSED:...]` was missing from the patch result's error filter, so the model was told the find-text
    matched nothing.
  Tests: `PerCallToolResultTests` (patch then read, read then patch, two patches of one file, two create_files one of which fails).
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commits "H-53/H-54/H-55: ..." and "H-55: per-call results for patch and write tools; calls
  run in call order".

### H-56 - patch_file called with other editors' key names costs an iteration each time
- **First seen:** 2026-10-02, job-2108 (Qwen3.8 Flash): lost at least 4 iterations to H-54 errors from `old_text`/`new_text`, and
  narrated "I keep reaching for new_text/old_text by reflex". Also seen: `old_string`/`new_string`, `search`/`replace`. The H-54
  error was accurate, but the model repeated the mistake regardless.
- **Fix:** `ToolCallMapper.NormalisePatchAliases` runs before validation and renames `old_text` | `old_string` | `search` | `from`
  -> `find` and `new_text` | `new_string` | `to` -> `replace`, at the top level and in every `edits` item. When a canonical key and an
  alias (or two aliases) carry DIFFERENT text the call is rejected: `patch_file: edit 2 has both 'find' and 'old_text' with different
  text — it is ambiguous which to use. Send the text under 'find' only.` An identical duplicate is dropped. Any other key still gets
  the H-54 error. A call that was renamed journals one `tool_args` entry, count only, e.g. `patch_file: normalised alias
  old_text->find, new_text->replace (4 keys)` (`ToolCallResult.ArgumentNote` -> `ResponseBlock.ArgumentNote`, recorded by
  `AgenticExecutor` through `IActionJournal`; the TUI has no journal). Watch the count: if it stays high, the schema or prompt is
  fighting the model's training and the descriptions may need the aliases spelt out.
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-56: patch_file accepts common find/replace key aliases". Tests:
  `ToolArgumentValidationTests` (H-56 section, mutation-checked: disabling the rename fails all 15).

### H-57 - After one override steer the model re-acknowledges it every turn
- **First seen:** 2026-10-02, job-2108 (transcript `job-2108-20261002-154500.log`): an override steer folded at iteration 108
  ("Stop tuning the regex. Find the wrapper with string search instead..."); iterations 109-122 opened with "The caller's
  string-search approach...", "Following the caller's redirect..." (7 of those by iteration 122; 14 acknowledgements in all before the next steer) - the same steer re-acknowledged each turn.
- **Finding: the steer is NOT re-sent. The repetition is the model's own.** The transcript has one `[STEER] override folded`
  line. In code: `HeadlessAgent.DrainSteerIntoPrompt` takes the steer from the single-slot `SteerMailbox` (`Take` clears it)
  and `Steer.Apply` appends the framed block to THAT iteration's prompt, which `LlmClient.SendMessageAsync` adds to history
  as one user message. The next iteration's prompt is rebuilt from scratch (`iter.NextContextualMessage`, normally
  `SyntheticPrompts.Continue`), so later requests carry the steer only as that one history message, with a fresh
  "Continue with the task." as the newest user message. No system/suffix block holds it; the scratchpad never contained it; no
  compaction or brainwash ran in that window (brainwash re-anchors on the original task prompt, not on steers). Likely cause:
  the model copied its own previous replies, which all opened with the acknowledgement.
- **Fix (framing only, injection unchanged):** the override framing now ends "Acknowledge once, then continue; do not restate
  this instruction." Suggest framing is unchanged (job-2108's suggest steer at ~line 1420 was acknowledged once).
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-57: override steer asks for a single acknowledgement". Tests:
  `SteerInjectionTests.ConsumedOverride_IsInTheNextRequestOnce_AndNeverReSentAsANewMessage` (the steer appears exactly once in
  the request that consumes it, in the newest user message; the next request still has one copy, in history, and its newest
  user message is the re-trigger; mutation-checked - a mailbox that does not clear on Take sends two copies and fails it);
  `SteerDecisionTests.Frame_DiffersByMode_AndIsMarkedAsACallerSteer` pins the new text. Watch the next override: if the model
  still echoes it, the problem is self-imitation, and the next step would be a harness nudge rather than more prompt text.

### H-58 - The same tests fail run after run while the agent changes its theory
- **First seen:** 2026-10-02, job-2108: the layout tests (`AdminInputWidthTests.*_LongFields_*`,
  `TargetsEditFormLayoutTests.Get_Header_*`) failed in run after run while the agent re-tuned a regex; it only dumped the
  real HTML late, and once it looked the fix was quick. The H-52 stall guards do not fire: the agent is editing, so it is
  "progressing".
- **Fix (note):** `RepeatedTestFailureGuard` (DevMind.Core/RepeatedTestFailures.cs) reads each iteration's tool output
  (`run_tests` and `run_shell dotnet test` both land in `ExecutionResult.ShellOutput`). A run is a test-summary line (`Test Run
  Failed./Successful.`, `Failed!/Passed!  -`, MTP `Test run summary:`); the failing names are the `Failed <name> [<duration>]`
  lines (the duration keeps out "Failed to load prune package data" noise) and MTP `failed <name> (<duration>)`. The tracked
  set is the names that failed in EVERY run of the streak, so a full run followed by `--filter` re-runs of one of its failures
  still counts (job-2108 alternated both). At 3 runs, one note is folded into the next prompt as `[HARNESS GUARD] The same
  test(s) have failed 3 runs in a row: <names>. Before changing code again, print the actual value being asserted ...` and
  journaled as kind `harness_note`. Once per distinct set and once per streak. A passing run, or a failing run with no name in
  common with the streak, resets it; a run whose output names no test (quiet verbosity) and an iteration with no run change
  nothing. Delivery: the same fold-at-the-boundary path a steer uses (H-57: injected once, kept once in history), framed as the
  harness's voice like the H-25/H-26 nudges rather than as `[CALLER STEER]`, because the caller did not say it.
- **Fix (auto-think):** when the note fires on a job started with `think` off, `HeadlessSession` sets `ShowLlmThinking` on
  and `ReasoningEffort` "medium" on its options; `LlmClient` reads both per request, so the next request thinks. Journaled
  `harness_note: thinking auto-enabled (repeated failures: <names>)`. It goes off again, back to the job's own values, on a
  passing run or after 15 requests with it, whichever is first (`thinking auto-disabled (tests passed)` /
  `(15-iteration cap)`). Every turn starts from the job's own settings, so a continuation never inherits harness-enabled
  thinking. Not when the job was started with `think: true` (its own effort stands), nor with the new `devmind_task_start`
  flag `auto_think: false` (default true; continuations inherit it). `devmind_task_result` (and the result sidecar) report
  `auto_think_escalations` and `auto_think_iterations` (requests sent with harness-enabled thinking).
- **Status:** fixed, deployed 1.0.568 (2026-10-04) - commit "H-58: note and auto-think on repeated identical test failures". Tests:
  `RepeatedTestFailureTests` - parser (VSTest normal/minimal, MTP, build-only output), guard (3 runs -> one note; changed set
  and passing run reset; filtered re-run counts; same set never noted twice), escalation decisions, and three runs through
  the real headless loop (thinking on in exactly request 4 then off when the tests pass; on for exactly 15 requests under a
  permanent failure; no escalation with think on or auto_think off). Mutation-checked: disabling escalation, the cap or the
  pass de-escalation each fails unit and session tests. Watch: does the note change the next action (a dump / print of the
  actual value) and how often escalation fires per job.

### H-59 - Shell guard blocks read-only `git show HEAD:<path>`
- **First seen:** 2026-10-02. job-2115 (`$head = git show "HEAD:$f"` ... `Compare-Object $h $n | Where-Object SideIndicator -eq
  '=>'`) and job-2116 (`git show HEAD:.../Index.cshtml | Select-String -Pattern "p>|label|select|input"`) were both blocked
  with `[SHELL GUARD] Blocked (writes git object content over working-tree files)`. Neither wrote a file, and the briefs had
  told the agents to compare against HEAD with `git show`. job-2115 fell back to `git diff`.
- **Cause:** `BufferedAgenticHost.IsBlockedHeadlessCommand` (the job-11 rule) blocked any command containing `git show` AND
  `>` / `set-content` / `out-file` / `| sc ` ANYWHERE in its text. The `>` was the quoted `'=>'` in job-2115 and the regex
  `p>` in job-2116. The same substring approach also MISSED `git checkout <sha> -- <path>` (only `checkout --` and
  `checkout head` were matched).
- **Fix (done 2026-10-02):** new `GitWriteGuard` (DevMind.Core/GitWriteGuard.cs). It splits the command into statements
  (`;` newline `&&` `||`) and pipeline stages (`|`) outside quotes. A source is `git show` / `git cat-file`, or a variable
  assigned from one (taint follows reassignment: `$h = Toks $head` stays tainted, `$h = 'x'` clears it). From the source
  on, it blocks only a write whose target resolves inside the job's working dir (following any `cd` in the command): stdout
  redirects (`>`, `>>`, `1>`, `*>`, but not `2>`, `2>&1`, `>$null`, `>NUL`), Out-File / Set-Content / sc / Add-Content /
  ac / Tee-Object / tee (not `Tee-Object -Variable`), `[IO.File]::Write*/Append*`, and `git show --output`. `$env:X`,
  `%X%` and `~` are expanded. A target still holding a variable (`Set-Content $f`) counts as inside. Restore detection
  moved there too: `checkout` with `--`, `.`, rev+path, or a HEAD rev; `restore`; `reset --hard`; `clean`. The old
  restore substrings are kept as a backstop (they also catch `cmd /c "git checkout -- x"`). The `[BLOCKED]` message now
  says reading history to the console, a variable or a pipe is allowed.
- **Tests:** `GitWriteGuardTests`: job-2115 and job-2116 verbatim (cd target changed) are allowed, as are console / variable /
  Select-String / Measure / Compare-Object / `2>&1` / `>$null` / `Tee-Object -Variable`, and redirects or writers aimed at
  `$env:TEMP`, `%TEMP%` or another drive. Blocked: `> a.cs`, `>> a.cs`, `| Set-Content a.cs`, `| sc`, Out-File (both
  argument orders), Add-Content, Tee-Object -FilePath, job-11 verbatim, `Set-Content $f`, absolute in-tree path, `cd src;`
  relative, `git cat-file -p ... > a.cs`, `--output=a.cs`, tainted variable via Set-Content / Out-File / `[IO.File]::WriteAllText`,
  and a redirect inside a ForEach-Object script block. Restores: `checkout HEAD -- a.cs` (still blocked), `checkout <sha> --
  a.cs` (newly blocked), `checkout HEAD a.cs`, `restore --source`, `git -C <dir> restore`, `reset --hard`, `clean -fd`.
- **Limits:** lexing is approximate (no brace or here-string tracking). A write via a tool the guard does not know
  (`Copy-Item` of a file written to %TEMP%, `cmd /c` with a redirect inside quotes) is not caught. That is the same trust
  boundary as before: shell commands are not sandboxed.
- **Status:** fixed (2026-10-02), deployed 1.0.568 (2026-10-04).

### H-60 - list_files with "**/" in the directory part ignores the rest of the pattern
- **First seen:** 2026-10-02, job-2112 (iterations ~6-8, VLink.Warehouses). `list_files "**/ConfigPages/*.cs"` and
  `"tests/**/ConfigPages/*.cs"` both returned the 200-file cap; the agent noted "The glob is being ignored." The literal
  `tests/Verbella.VLink.Warehouses.Service.Tests/ConfigPages/*.cs` returned 15. Measured: the repo has 448 .cs files outside
  noise dirs, 24 of them directly under a ConfigPages folder.
- **Cause:** `FileReadTools.SplitGlob` splits off the last segment as the file pattern and treats the rest as a literal
  directory. `**/ConfigPages` never exists, so it silently fell back to the search root and enumerated `*.cs` recursively:
  every .cs in the tree. `find_in_files` shares the split and had the same bug.
- **Fix (done 2026-10-02):** `FileReadTools.WildcardDirGlob`. When the DIRECTORY part has a wildcard (`**`, `*` or `?`), the
  root is the literal prefix before the first wildcard segment, with no fallback (a missing prefix matches nothing). The
  walk is recursive, with noise dirs pruned as before, and each file's root-relative path must match the remaining segments:
  `**` = zero or more directories, `*`/`?` within one segment, case-insensitive. `recursive` does not apply to such a glob.
  Globs with no wildcard in the directory part (`*.cs`, `src/X/*.cs`) take the old path unchanged.
  Used by `list_files` and `find_in_files`.
- **Tests:** `ListFilesGlobTests` on a temp tree: `**/X/*.cs` (only files directly under any X), `a/**/X/*.cs`, `**/*.cs`
  (all, bin pruned), `a/*/X/*.cs` (one level), backslash + `./` prefix, missing prefix → no matches, `recursive: false`
  ignored, absolute prefix, unchanged `*.cs` / `a/X/*.cs`, and find_in_files with the same glob.
- **Status:** fixed (2026-10-02), deployed 1.0.568 (2026-10-04).

## Parked

### P-01 - No-write-streak nudge
- Count consecutive non-mutating iterations; at ~12 inject "state your hypothesis and the one command that falsifies it", at ~25 stop as `stopped_incomplete: research_loop`. Would have fired in job-1643 and job-1647 (2026-09-23).
- A prompt-level version was added to `prompts/system-prompt.md` on 2026-09-23 (evidence-before-theory rule).

### P-02 - Read-only dispatcher lane / auto-background long shells
- From the Sep 1 review; Paul chose to leave these.

---

## Model-behaviour notes (not harness defects)

- **Theory before evidence when a test fails** (2026-09-23): job-1643 read xUnit's `···` display truncation as "the page is truncated"; job-1647 blamed "override not applied" instead of comparing test data to the production cutoff; job-1659 blamed a "stale build" for its own first-colon parser bug. Mitigation: evidence rule in `prompts/system-prompt.md`; brief it explicitly.
- **xUnit v2 3-argument `Assert.Equal/NotEqual(a, b, "message")`** (2026-09-24, job-1668, 5 call sites; also job-1660 `Assert.Contains`
  3-arg): no such overload exists, it binds to the comparer overloads -> CS1503. Known since Sep 3; still recurring. Candidate for the
  system-prompt known-traps list: "xUnit v2 asserts take no message argument (except Assert.True/False); put the message in a comment or
  use Assert.True(cond, msg)".
- **Harness can't build when a test tool is running** (2026-09-24): with fakesap started from a user terminal, the TestHarness exe is
  locked, so full-solution builds fail and jobs must run with verify_build:false. Idea: let build_verification target a project list
  (e.g. the test projects) instead of the whole solution.
- **Stale-build theory via UTF-8 DLL scan, again** (2026-09-24, job-1667): after its own assertion expected `selected>` instead of Razor's
  `selected="selected"`, the agent grepped the test DLL as UTF-8 for its string literals, found none, and concluded the build was stale.
  String literals live in the #US heap as UTF-16LE, so the scan is blind by construction (known since 2026-09-21). An override steer
  ("dump the HTML slice, fix the regex") resolved it in 3 iterations. The evidence rule in prompts/system-prompt.md was committed but not
  yet deployed; consider adding "DLL string literals are UTF-16 - never infer a stale build from a UTF-8 grep" to it.
- **Also seen (2026-09-23/24):** `run_shell` cannot start long-lived processes (fakesap died when the command returned - job object kills
  children); `devmind_task_start` with verify_build hits a locked TestHarness exe when a user runs fakesap - brief jobs to build the test
  projects directly.
- **H-01 verified live after c032a9b (2026-09-24):** job-1675 ended `stopped_incomplete: needs_input`, job-1676 ended
  `stopped_incomplete: self_reported_incomplete` with the first INCOMPLETE line as the reason. Working as intended.
- **H-01 false positive (2026-09-24, job-1679):** a finished job ended with the line "INCOMPLETE: none." (the brief said "anything
  unfinished on a line starting INCOMPLETE:") and was classified stopped_incomplete / self_reported_incomplete with reason
  "INCOMPLETE: none.". Detector fix: treat "INCOMPLETE: none|nothing|n/a|-" (optionally with punctuation) as NOT incomplete. Brief
  fix (driver side, applied from job-1680 on): "only if something is unfinished, add a line starting INCOMPLETE: - otherwise omit it".
  **Detector fixed** - commit "H-01: 'INCOMPLETE: none' is not incomplete" (SelfReportedIncompleteDetector v1.2): a marker whose
  text is only none / nothing / n/a / na / - / (em/en) dash, case-insensitive, optionally emphasised with trailing punctuation, is
  NOT incomplete; "INCOMPLETE: none of the tests ran" still is. An empty marker counts only as a header over a list (first item
  quoted, unless that item is itself "none"); an empty marker with no list under it declares nothing. Deployed.
- **H-01 false positive #2 (2026-09-25, job-1686, after deploy of 90d5365):** a fully finished job (tests 473/75 green, clean build)
  ended stopped_incomplete / self_reported_incomplete because its summary contained the markdown HEADER "## Caller must know" (a
  notes section) - the backup phrase list matches "caller must" anywhere. Suggested fix: apply the phrase list only to lines that are
  not markdown headers, and require the phrase to be followed by an action ("caller must finish/run/fix/...") or drop "caller must" from
  the list now that the INCOMPLETE: convention exists and is used consistently.
  **Fixed** - commit "H-01: headers and 'caller must' no longer trigger self_reported_incomplete" (SelfReportedIncompleteDetector
  v1.3): markdown ATX header lines (# to ######) are skipped by the phrase list (the INCOMPLETE: marker still counts in a header), and
  "caller must" is dropped from the phrase list ("INCOMPLETE: caller must run the migration" still fires via the marker). job-1686's
  verbatim answer is a fixture and now ends `done`. Deployed.
- **H-17 recurrence (2026-09-25, job-1690):** the agent's first patch to AdminUiPagesTests.cs corrupted a PRE-EXISTING line (164) -
  "double-quote mangled" in its own words - CS1010 "Newline in constant". It fixed it itself within 2 iterations. Evidence that the
  quote corruption also hits lines adjacent to the edit, not only the new content.
- **RAG consulted but not applied (job-1690):** the Razor em-dash-as-&#x2014; rule is in Pitfalls_DotNet_Config_Tests, yet the agent
  spent ~8 iterations writing debug dumps before a steer pointed at it. Retrieval happens at the start of a job; the knowledge is not
  recalled at the moment a matching symptom (non-ASCII + Contains failure) appears. Idea: a build/test-output hint (like H-19 layer 2)
  for "Assert.Contains failure where the expected string has non-ASCII chars" -> "Razor HTML-encodes non-ASCII; decode first".
- **Tests that check the shape but not the substance (2026-09-25, job-1692):** the agent hand-built EXIF orientation matrices with
  `new SKMatrix { ... }` object initializers - every unset field stayed 0 (including Persp2, which must be 1) and several mappings were
  simply wrong; orientation 6 (the normal "phone held upright" case) produced a solid-black image. Its test only asserted the swapped
  width/height and the absence of EXIF, so it passed. Driver added a pixel test for all 8 orientations (red/green corner markers) and
  confirmed it fails on the old matrix. Brief-level rule worth adding for image/geometry work: "assert on pixel content, not only
  dimensions". Also: the job used learn_search for SkiaSharp APIs (good) and verified signatures against the compiler when the online
  docs did not match SkiaSharp 3.119.4.
- **list_files glob `**/config/**` returned 200 files (job-1692)** - bin/obj noise (H-18), agent fell back to the shell.
- **Swift-variant scorecard (2026-09-25, jobs 1683-1690):** 8 jobs, typical 4-10 min, 25-65 iterations; red-first in 7/8; driver fixes
  in 5/8 (test arithmetic, unbounded query, a duplicate confirm handler, a process-wide WAL guard, Serilog reflection hack); zero
  "stale build" spirals.
- **xUnit lint (H-19) first live job (job-1686):** 0 [LINT] and 0 [HINT] lines - the model did not make the mistake this time, so no
  evidence yet either way.
- **API misknowledge -> dangerous proposals** (job-1675): the agent decided .NET 10 has no SAN builder (it searched for
  `X509SubjectAlternativeNameBuilder`; the type is `SubjectAlternativeNameBuilder`), hand-built ASN.1 with non-existent types, then
  offered to DROP the SANs. It spent many iterations on scratch console projects and PE-string scans instead of `hover` /
  `go_to_definition` on the real project. Now in Pitfalls_DotNet_Config_Tests.md (RAG 2727).
- **Security regression introduced to make a test pass** (job-1676): `[IgnoreAntiforgeryToken]` on the whole Bindings PageModel
  "for the GET download" - disables CSRF on every POST handler. Caught in driver review. Worth a brief-level rule: never weaken
  auth/antiforgery/validation to make a test pass; stop and ask.
- **Encoding drift on edit** (job-1676): the agent's edits stripped the UTF-8 BOM from two installer .ps1 files that must keep it
  (PowerShell 5.1). Patch/write tools should preserve an existing BOM.
  **Fixed** - commit "harness: patch/append/overwrite preserve BOM and line endings". Cause: `PatchEngine.ReadFilePreservingEncoding`
  deliberately dropped the BOM for .ps1/.cmd/.bat/.sh; host create_file-overwrite/append wrote BOM-less UTF-8 regardless; the MCP
  write_file/append_file forced BOM-less for scripts and ADDED a BOM to every other file. Now an EXISTING file keeps its BOM (any
  extension) and its dominant line ending (`TextFileFormat`, DevMind.Core) on patch_file, create_file/write_file overwrite, append_file
  and /resolve accept_proposed, in BufferedAgenticHost, TuiAgenticHost and the MCP tools. New files: unchanged per-tool behaviour.
  Deployed.
- **Test-helper bugs mistaken for product bugs** (2026-09-24, job-1670): a non-verbatim interpolated string with doubled quotes
  (`$"title=\"\"{x}\"\""`) produced a regex that could never match; the failure message itself printed the correct element. Agents should
  read their own assertion's pattern when the "actual" in the message looks right.
- **Razor tag-helper registration rules unknown to the model** (job-1670): bare class name in @addTagHelper, missing HtmlTargetElement,
  `data-*` attribute binding - now in Razor_PITFALLS.md (RAG, doc_filter "Razor"). The agent did not query the RAG library during the job
  even though the brief pointed at the Razor docs; consider nudging `library_query` when a build/runtime question matches an ingested topic.
- **Vacuous tests:** job-1659's page tests passed because the fake server was never used (no listeners -> no comparison). Briefs should require a test to fail before the fix.
- **Razor-only `<text>` asserted in rendered HTML** (job-1652). Now in `Razor_PITFALLS.md` (RAG id 2700).
- **Evidence-free conclusion (2026-09-26, job-1699):** the agent concluded the defect was "a 125%+ DPI interaction" and self-reported
  incomplete; the machine was at 96 DPI and the driver had to supply the diagnosis. Note only - handled brief-side ("state assumptions
  as claims to verify"). Status: noted.
- **What worked (2026-09-26, PSCP connector jobs 1697-1702):** override steers were consumed at the next iteration boundary every
  time; continue chains kept full context across four hops; build/test reporting was honest throughout; the
  reflection-into-private-fields on-screen probe was an effective verification instrument once the driver directed the agent to it.

### H-61 - With thinking on, the agent reasons at length from memory instead of looking things up first
- **First seen:** 2026-10-03, jobs 2133 and 2137 (VLink.Warehouses LT-34 / LT-42, thinking on, effort medium).
- **Symptom:** job-2137 spent several long think blocks reasoning from memory about questions a lookup or a build would
  settle in seconds: whether `System.Diagnostics.EventLog` is in the shared framework, whether CA1416 fires on a guarded
  `new`, and how built-in DI handles optional constructor parameters. It made no `learn_*` / `library_query` calls in the
  run. It usually landed on the right answer ("EventLogChannel compiles without a package reference, so the type resolves"),
  but at a real cost in tokens and wall time. Job-2133 made one `[LEARN]` search for `TimeZoneInfo.CreateCustomTimeZone` and
  still assigned to read-only `TransitionTime` properties until the driver steered it. LSP use (`find_symbol`,
  `get_diagnostics`) was early and frequent; only documentation lookups were missing.
- **Proposed fix (Paul asked to pin, 2026-10-03):** a "look up before reasoning at length" nudge, complementary to the
  existing auto-think-on-repeated-failure guard. Options: (a) a standing rule in the headless system prompt ("when unsure about
  a framework API, analyzer rule or DI/runtime behaviour, settle it with LSP hover/diagnostics, a quick probe build,
  `learn_search` or `library_query` before reasoning past a couple of paragraphs"); (b) a HarnessNudges guard that fires when
  a think block exceeds N tokens with no tool call between consecutive iterations and names those tools; (c) both.
  Measure against the trace corpus: think tokens per iteration before vs after.
- **Status:** open (pinned).

### H-62 - "Optional item" guard misfires on the word "optional" describing a file, not the work
- **First seen:** 2026-10-04, job-2140 (TokenLedgerTray), iteration 9. The brief said "Settings: optional
  TokenLedgerTray.json next to the exe ... Missing file = defaults" (the FILE is optional at runtime; reading it is
  required work). The HarnessNudges optional-work guard injected "This item was marked optional in the brief. Drop it and
  continue with the required work." The agent correctly kept it (the required `--selftest` prints the resolved paths), so
  no damage this time, but a less careful run would have dropped required functionality.
- **Proposed fix:** only treat a brief item as optional when "optional" qualifies the task itself ("optional:", "(optional)",
  "if time permits", "nice to have" at the start of an item), not when it is an adjective on a noun inside the item; or have
  the nudge ask the agent to confirm instead of instructing it to drop the item.
- **Status:** fixed, deployed 1.0.574 (2026-10-04) - commit "H-62: optional-work guard only fires on item-level qualifiers". Rule: a
  brief item (one SplitSentences sentence) is optional only when "optional" is its first word (after a "2." / "b)" /
  "Step N:" prefix, or as "Optional:" after a short label), or it carries "(optional)" / "[optional]", "if quick", "nice
  to have", "skip this if" or "if time permits"; "optional" as an adjective on a noun no longer counts, and the nudge now
  quotes the first 80 chars of the item. Tests (HarnessNudgesTests): `Detector_Job2140_OptionalSettingsFile_IsRequiredWork`,
  `Detector_ItemLevelQualifier_IsOptional`, `Detector_OptionalAsAdjectiveOrNegated_IsRequiredWork`,
  `SpendGuard_MessageQuotesTheItem`, `OptionalWorkMessage_QuotesAtMost80CharsOfTheItem`.

### H-63 - Install-TokenLedgerTray.ps1 publish step blocked run_shell for 300 s (Start-Process -Wait waits on build-server descendants)
- **First seen:** 2026-10-04 (driver-side run_shell, not a delegated job). Running Install-TokenLedgerTray.ps1 in the
  foreground with `detach: true` sat until the 300 s timeout; every other device call (even trivial ones) timed out at the
  bridge's 60 s in the meantime, and the timeout killed the script after publish but before the Startup shortcut was
  written. Re-running with `background: true` finished in 43 s. First blamed on the tray exe holding the shell's output
  pipe open; that was wrong (see Cause).
- **Cause:** not ShellRunner and not the tray. ShellRunner ends a call on the shell's `Exited` event plus a 5 s drain cap
  (`WaitForExit(5_000)`), not on pipe EOF: a command that `Start-Process`-es a 25 s child returned in 0.22-0.30 s across six
  runs (Hidden / plain / -NoNewWindow, detach true and false). The tray launch is step 4, after the step that never
  completed. Step 2 published with `Start-Process dotnet ... -NoNewWindow -Wait -PassThru`, and PowerShell's `-Wait` waits
  for the process AND all its descendants; VBCSCompiler (the compiler server) outlives `dotnet publish` by minutes, and
  MSBUILDDISABLENODEREUSE does not stop it. Repro: a `Start-Process -Wait` child that leaves a 20 s grandchild behind makes the
  call take about 21.5 s, with detach true and false alike. The 43 s background re-run likely reused the compiler server
  already alive from the first run, so publish started no new descendant (unverified).
- **Fix:** the script is fixed in this commit: publish is a direct `& dotnet publish <same args>` with a `$LASTEXITCODE` check
  (waits for dotnet only). It was the only `Start-Process -Wait` around a build/publish in tools/TokenLedger*/. The harness
  side is a run_shell description note (Claude, separate commit); no runtime detection.
- **Verified:** 2026-10-04, the edited script via run_shell `background: true`: publish, Startup shortcut and tray launch all
  completed, exit 0, script wall time 3.45 s (the test tray, pid 96200, was then killed by PID). No VBCSCompiler was running
  afterwards, so this run did not itself re-create the hang condition; the fix rests on the repro above.
- **Status:** fixed - commit "H-63: install script publishes without Start-Process -Wait; watchlist cause corrected".

### H-64 - Weak phrase-list hits mark finished jobs self_reported_incomplete
- **First seen:** 2026-10-04, job-2143 (VLink.PDFSanitizer, v1 mailbox-path removal). Build verification passed, the work was
  complete, but the job ended stopped_incomplete / self_reported_incomplete on the line "No test projects exist, so per the
  brief I ran no tests and did not run the service." The brief had said "Do not run the service." The phrase "did not run"
  matched; with no test project there was no green harness test run to outweigh the weak hit (H-31 rule).
- **Pattern:** every phrase-list false positive so far (job-1686, job-1715, job-2143) came from the weak list, and each time
  the agent was describing something the brief forbade or a notes heading. The checker has no view of the brief, so it
  cannot tell "skipped what was asked" from "did what was asked".
- **Decision (Paul, 2026-10-04):** drop the weak phrase list. A job is self_reported_incomplete only on an explicit
  `INCOMPLETE:` declaration (existing marker rules, incl. the "none" all-clear); a missing task_done stays covered by H-20/H-52.
- **Fix (2026-10-04):**
  - SelfReportedIncompleteDetector v1.6: the `Phrases` list and the phrase-matching path are gone, with what only they used:
    the `SelfReportStrength` enum (None/Weak/Strong) and `SelfReportedIncomplete.Strength` (now `Detected` + `Line`), and the
    Header regex (headers were skipped only for the phrase list; a marker in a header still counts). Marker rules unchanged:
    emphasis/list forms, bare header over a list, the none / n/a / - all-clear and its H-43 explanation forms, fences.
  - AgentJob gate (`HarnessTestVerified` / `SelfReportMakesIncomplete`) and `self_report_note` KEPT: since H-43 a green harness
    test run also excuses an INCOMPLETE: marker (job-2118), so the note is produced by the marker path, not only by phrase hits.
    Only the comments changed; the devmind_task_status description now says the note quotes the agent's INCOMPLETE: line.
  - Headless CompletionReportRule: forbidden steps are now "don't list them as INCOMPLETE:" (was "don't report them as not done").
    prompts/system-prompt.md already described only the INCOMPLETE: line; unchanged.
  - Tests: new `SelfReportedIncompleteDetectorTests.Job2143_ForbiddenStepsDescribedInProse_IsNotIncomplete` (job-2143 verbatim;
    red on v1.5), `UnfinishedWordingWithoutTheMarker_IsNotIncomplete`, `SelfReportVerificationGateTests.
    Job2143_BuildVerifiedNoTestProject_EndsDone_WithNoNote`, `UnfinishedWordingWithoutTheMarker_EndsDone`. Removed phrase-only
    tests (`AFinalAnswerThatSaysItIsUnfinished_IsDetected`, `TheReportedLineIsTheOneThatSaidSo`, header/hash phrase tests,
    `CallerMust_IsNoLongerAPhrase`, `MatchingIgnoresCase`, `EveryDocumentedPhraseActuallyFires`, `PhraseOnly_IsWeak`,
    `TwoPhraseLines_ReportTheFirst`, the weak rows of `SelfReport_x_Verification`, `Job1714_/Job1715_VerifiedGreen_...`,
    `NotFixed_WithAGreenBuild_...`, `H01Shape_NothingVerified_...`). Fence and bare-marker tests now use INCOMPLETE: lines;
    SelfReportStrengthTests.cs folded into SelfReportedIncompleteDetectorTests (Strength asserts dropped); payload tests read
    the note from a marker answer.
- **Trade-off:** an H-01-shaped answer ("The core defect is NOT fixed") with no INCOMPLETE: line now ends `done`. The headless
  prompt asks for the marker; a missing task_done is still caught by H-20/H-52.
- **Status:** fixed, pending deploy - commit "H-64: self-report detection uses the INCOMPLETE: marker only". Future idea: a
  fine-tuned local decision model (Laya) reading brief + answer as an advisory flag on top of the marker rule.

### H-65 - Depth cap ends converging jobs; continuations re-read everything
- **Symptom:** a delegated job mid build-and-fix, still making progress, stopped at max_depth with `depth_cap` (finish-up
  directive at N-1, then stopped_incomplete / hit_depth_cap). The driver then had to devmind_task_continue, and the
  continuation usually began with a context eviction, re-read the files and spent its budget before acting again.
- **Fix:** depth-cap auto-extension for headless jobs (TUI unchanged).
  - devmind_task_start `auto_extend` (default true) and `max_extensions` (default 2, clamped 0-10); continuations inherit both.
    HeadlessOptions.AutoExtendDepth defaults to false, so only the MCP job runner turns it on.
  - ConvergenceTracker (DevMind.Core): sliding window of the last 30 tool-call iterations, fed by LoopDriver. Counts mutations
    landed (ExecutionResult: patches applied, files created/appended/deleted/renamed) and failure-signature resolutions (a
    failure cleared by a clean run, or replaced by a DIFFERENT signature after a mutation; build failure -> test failure also
    counts), plus the latest build/test outcome.
  - DepthAutoExtender: decided at the boundary that would send the finish-up directive. Extends iff extensions < max, a
    resolution (or a green build/test after a change) in the window, >= 3 mutations, no thrash state (RepeatedFailureCount < 3,
    no research directive for the current signature), and context below the guard limit. Extension = original cap / 2 (min 10),
    may go past the 200 clamp; the cap is raised via HeadlessSession.SetMaxDepth and no finish-up directive is sent. Each
    decision writes one `[AGENTIC] Depth cap reached (N) — still converging (...); extending to M (extension k/max).` or
    `... — not extending: <failed condition>.` line. HitDepthCap is still set only when the job finally stops on the cap.
  - A consumed override steer resets the convergence window (evidence from before the redirect no longer counts); extension
    stays armed (follow-up to b8c47aa).
  - Reporting: devmind_task_status `max_depth` / `effective_max_depth` / `depth_extensions_used`; devmind_task_result and the
    result sidecar `depth_extensions` ({at_depth, new_cap, signal_summary}).
  - Tests: ConvergenceTrackerTests, HeadlessDepthAutoExtendTests (converging extended + max_extensions honoured, repeating
    failure not extended, auto_extend off unchanged, override steer resets the window), DepthAutoExtendJobTests,
    TranscriptVocabularyTests rows for the two new lines. Mutation check: sending the finish-up directive while extending fails
    `Converging_IsExtended_FinishUpOnlyAtTheNewCap_AndMaxExtensionsHonoured`.
- **Status:** fixed, pending deploy - commit b8c47aa (auto_extend / max_extensions, DepthAutoExtender + ConvergenceTracker),
  override follow-up "Depth auto-extend: an override steer resets the convergence window instead of disarming".

### H-66 - The active-job marker is shared across server processes
- **Found:** 2026-10-04, while fixing H-03 (code review, no incident id). Several McpServer processes run on BEAST at once (the
  `_idAllocLock` comment records three live), all writing the same `TranscriptDir`. There was ONE marker, `_active.json`.
- **Bug:** process A finishing a job deleted process B's marker (job end and graceful shutdown both deleted the one file). B's
  running job then read as "not active elsewhere", so A's patch-backup sweep at startup (Program.cs, the only caller of
  `IsJobActiveElsewhere`) could delete backups B's job still owned, deploy.ps1 and dm-watch reported idle while B ran, and a job
  that died after its marker was clobbered was never detected (H-03). A second job start also overwrote a running job's marker.
- **Fix:** one marker per job, `{TranscriptDir}\_active_<job_id>.json` (same fields, plus `process_start_utc` for H-03's pid-reuse
  check), in the new `ActiveJobMarkers`. A job writes and clears only its own; graceful shutdown clears only this manager's jobs.
  `IsJobActiveElsewhere()` = any marker whose owner is alive and is not this process. A legacy `_active.json` is still read
  (treated like any other marker) and never written. deploy.ps1 (refuses to stop a server with a live job) and dist\dm-watch.ps1
  (BUSY header) now read every `_active*.json`, which also matches markers from older servers; docs\MCP-Developer-Guide.md
  updated.
- **Tests:** ActiveJobMarkerTests (`JobEnd_ClearsOnlyItsOwnMarker_NeverAnotherServersMarker` — a real job ends next to a live
  other process's marker, and a second manager starts up beside it; `IsJobActiveElsewhere_AnotherLiveProcessesMarker_IsTrue` /
  `_OwnProcessesMarker_IsFalse` / `_DeadProcessesMarker_IsFalse`; `ALegacyMarker_IsRead_LikeAnyOther`;
  `ALegacyMarker_IsNeverWritten`). The existing JobEndPatchBackupTests marker tests still pass on the legacy file name.
  Mutation check: making a job's end delete every `_active*.json` fails `JobEnd_ClearsOnlyItsOwnMarker_NeverAnotherServersMarker`.
- **Status:** fixed, pending deploy - commit "H-03/H-66: per-job active markers and dead-server sweep; H-02 tracing". deploy.ps1
  and dm-watch.ps1 changes take effect on the next run (dm-watch from dist\ is the live copy).

### H-67 - Patches on code occasionally add stray characters or duplicate a line
- **First seen:** 2026-10-04, VLink.PDFSanitizer jobs. job-2143: a `[Fuzzy ⚠]` 99% patch of a `[LoggerMessage]` attribute wrote
  `)]]` (one bracket too many) at two sites, giving CS1519; the agent caught it in its own build. job-2146: two patches to
  MainWindow.xaml.cs left the newest `// vX.Y.Z` header line duplicated; the agent noticed and removed it both times.
- **Pattern:** both happened on near-identical neighbouring lines (attribute blocks, stacked version-history comments) — the
  same family as the open fuzzy-match items (fuzzy applied to structured files; exact match losing to a fuzzy runner-up).
- **Proposed fix:** don't auto-apply a fuzzy match to C#/XAML; on any fuzzy apply, re-read the patched region and fail the
  patch if the result contains the FIND's neighbourhood twice or the bracket balance changed.
- **Fix (2026-10-04):**
  1. `.cs`: the H-04 syntax gate refuses the `)]]` damage (replay: a FIND that stops before a `[LoggerMessage(...)]` attribute's
     `]` with a REPLACE that closes it again -> `{Reason}")]]`, refused, file unchanged).
  2. Any fuzzy apply (`PatchEngine.FuzzyDuplication`, checked at resolve time, before anything is written): lines compared with ALL
     whitespace removed (so whitespace drift never trips it) and only lines with a letter/digit and 4+ chars counted. Refused when
     (a) a line ends up twice in a row where the file has no such pair (job-2146's newest `// vX.Y.Z` line re-added above itself), or
     (b) a line ends up more often than the edit means (in file - in FIND + in REPLACE) — the general form of "a REPLACE line now
     appears more often than the original count plus what REPLACE adds"; taken literally that rule can never fire (the fuzzy span
     can only remove lines), the real failure is a FIND line the span did not contain. That includes a FIND line that is not in the
     file as written, echoed in the REPLACE: the edit would write the model's (wrong) version of a line it meant to keep — refused
     too, with its own message. The refusal shows the fuzzy candidate region and asks for an exact FIND.
  3. Structured files (`.xaml`, `.axaml`, `.csproj`, `.props`, `.targets`, `.slnx`, `.sln`, `.json`, `.xml`, `.resx`, `.config`, and
     already `.yml`/`.yaml`/`.vbproj`/`.fsproj`/`.vcxproj`) were already never fuzzy-applied; the refusal now names the closest
     candidate's line and similarity.
  4. Exact beats fuzzy: verified already true — ResolvePairs tries the whitespace-normalized exact match first and never calls the
     fuzzy scorer when it finds one (also on the H-34 rebase path, which is exact-only). Pinned by a test (exact match next to a 99%
     runner-up is the line edited).
- **Tests:** PatchSafetyTests `H67_*` (job-2143 and job-2146 replays, whitespace-drift fuzzy apply written, echoed-typo refused,
  non-exact on .xaml / .csproj / .json refused with the candidate, exact beats the runner-up).
- **Status:** fixed, pending deploy - commit "H-04/H-05/H-67: C# syntax gate on writes, merge mode labels, fuzzy-patch duplication guard".

### H-68 - Harness build verification fails on files locked by the user's running app
- **First seen:** 2026-10-04, job-2152 (VLink.PDFSanitizer config app). The code was clean (the agent proved 0/0 with an
  alternate OutputPath), but the post-run verification Rebuild hit MSB3026/MSB3061 locks held by the user's debug session
  (VLink.PDFSanitizerConfig.exe, devenv) and orphaned Microsoft.UI.Xaml.Markup.Compiler processes, so the job ended
  stopped_incomplete with "51 warnings". Related to the env-vs-code distinction asked for earlier (Sep 1 notes, H-10).
- **Proposed fix:** classify a verification failure whose only diagnostics are MSB3021/3026/3027/3061 as
  `build_verification_locked` (environmental), name the locking processes from the message, and don't count those
  warnings as build_warnings.
- **Message shape (real, SDK 10.0.302, from job-2152):** one line per diagnostic, e.g.
  `...targets(5096,5): warning MSB3026: Could not copy "<src>" to "<dst>". Beginning retry 10 in 1000ms. The process cannot access
  the file '<dst>' because it is being used by another process. The file is locked by: "devenv.exe (116488),
  VLink.PDFSanitizerConfig.exe (83868)" [<proj>]`; MSB3027 "... Exceeded retry count of 10. Failed. The file is locked by: "…"";
  MSB3021 "Unable to copy file ... being used by another process." (no locked-by list); MSB3061 "Unable to delete file "…". Access to
  the path '…' is denied. The file is locked by: "VLink.PDFSanitizerConfig.exe (83868)"". Output that went through a console arrives
  wrapped mid-diagnostic (the transcript's MSB3061 lines), so a diagnostic is read up to its closing " [<proj>]".
- **Fix (2026-10-04):** `BuildLockDiagnostics` (Core) reads the FULL rebuild output: lock codes MSB3021/3026/3027/3061, the locking
  processes ("name (pid)", distinct), counts of lock warnings / lock errors / other errors — inline diagnostics only (MSBuild repeats
  them all after "Build FAILED." / "Build succeeded."). `BuildVerification` gains LockedBy, LockWarningCount, LockErrorCount
  (+ OtherErrorCount, quoted lock / error lines).
  - Lock warnings are subtracted from WarningCount and dropped from the quoted warning lines, so they never make `build_warnings`; a
    build that succeeded with lock warnings only is not incomplete, and the payload still shows `locked_by`. The tail says
    "[verification] File locks: N warning(s) and M error(s) not counted against the code — locked by …".
  - Failed with EVERY error a lock error -> `build_verification_locked` + "build output is locked by <processes> — close them and re-run
    verification — this is the environment, not the code". Any non-lock error -> `build_verification_failed` as before, followed by
    the real error lines, then the lock lines (only when locks are present; otherwise the reasons are unchanged).
  - build_verification payload (result + sidecar): `locked`, `locked_by`, `lock_warning_count`, `lock_error_count`.
  - Not green (H-31/H-43): a locked verification keeps `Succeeded == false` (exit code non-zero), so test verification is skipped
    (gate `Build is not { Succeeded: false }`) and `HarnessTestVerified` is false — an INCOMPLETE: line is never excused by it. No
    extra wiring needed; pinned by a test.
  - No retry: a debug session holding the output will still hold it a few seconds later, and a retry doubles a slow rebuild for
    nothing. The reason line tells the driver what to close.
- **Tests:** BuildLockDiagnosticsTests (job-2152's verbatim lines incl. the console-wrapped MSB3061), BuildLockVerificationTests (51
  MSB3026 + exit 0 -> done, no build_warnings, locked_by; only MSB3027/MSB3021 errors -> build_verification_locked, no test run, not
  verified-green; CS0103 + locks -> build_verification_failed, CS error then lock lines; CS8618 + lock warnings -> warning_count 1).
  Mutation check: counting lock warnings again fails `FiftyOneLockWarnings_AndExit0_AreNotBuildWarnings_TheJobIsDone`.
- **Status:** fixed, pending deploy - commit "H-68: file-lock diagnostics in build verification are the environment, not the code".

### H-69 - The three-way merge never merges: DiffPlex rejects the null chunker
- **Found:** 2026-10-04, while fixing H-05 (the new merge-mode test for a real divergence came back DiffEngineFailed).
- **Cause:** ThreeWayMergeCheck calls `ThreeWayDiffer.CreateMerge(base, proposed, current, ignoreWhiteSpace: false, ignoreCase:
  false, chunker: null)`. DiffPlex 1.9.0 throws `ArgumentNullException: chunker`; with `DiffPlex.Chunkers.LineChunker.Instance` the
  same merge succeeds (checked directly against the 1.9.0 DLL: a/b/c with A on one side and C on the other merges to A/b/C).
  `chunker: null` dates from the merge gate's first commit (3948341, 2026-06-26), so every real divergence since then (someone else
  changed the file after the agent read it) has taken the PROPOSED text unmerged, and conflicts were never detected. The old
  "[two-way fallback]" label sat on every write and hid it; since H-05 such a write is labelled
  "[merge engine failed: proposed text accepted]" and traced `merge_fallback` with ArgumentNullException.
- **Not fixed here, on purpose:** passing LineChunker changes write behaviour — real merges, and real conflicts, which block every
  later write until `/resolve` — and a headless job has nobody to run `/resolve`. Needs a decision: what a delegated job does on a
  conflict (fail the write with the conflict as the tool error?).
- **Decision (Paul, 2026-10-04):** merge for real; in a headless job a conflict refuses that one write; the TUI keeps /resolve.
- **Fix (2026-10-04):**
  - ThreeWayMergeCheck passes `DiffPlex.Chunkers.LineChunker.Instance`: a change on disk in a different region than the agent's edit
    now MERGES (both changes kept, no label); an overlapping change is a conflict. Conflict blocks now carry each side's start line.
    The "[merge engine failed: proposed text accepted]" path stays for a genuine DiffPlex exception (no normal input reaches it).
  - Headless (BufferedAgenticHost with RestrictWritesToWorkingDirectory — the existing headless switch, set only by HeadlessSession;
    the CLI's ConsoleAgenticHost shares the class with it off): a conflict on save / append / patch refuses THAT write only — file
    unchanged, nothing kept (no pending-conflict state), the next write evaluated fresh. The model's tool error
    (`[MERGE-CONFLICT-REFUSED] ...`) shows each conflict block — what it read (base), its version, what is on disk now, up to 4
    numbered lines each — and ends "The file changed since you read it. Re-read it and redo your edit against the current content."
    Journal kind and trace event `merge_conflict_refused`; transcript "[MERGE CONFLICT] Write to "x" refused — ...".
  - Interactive hosts (TUI, CLI) keep today's behaviour: pending-conflict state, later writes wait for /resolve.
  - Base freshness: checked, no change needed. The base is the host's FileContentCache entry — stored by a full read, refreshed after
    every own save / patch (the written text) and append (re-read first), and invalidated on read when the file changed on disk — so
    the agent's own consecutive writes never conflict with themselves (test).
  - Directory.Build.props: `<SatelliteResourceLanguages>en</SatelliteResourceLanguages>`. Single-file publish (run-deploy.ps1
    settings): DevMind.TUI.exe 122,307,417 -> 111,873,596 bytes, DevMind.McpServer.exe 119,274,952 -> 108,878,692 bytes (each
    -10.4 MB; +6.7 MB over the pre-Roslyn 105,212,061 / 102,179,596).
- **Tests:** MergeConflictTests (clean three-way merge; conflict with each side's line numbers; genuine engine failure still labelled;
  headless merge keeps both changes; headless save refused + the next write after a re-read lands; headless patch refused; the model's
  tool result; the agent's own repeated writes never conflict; interactive pending state as before), TuiMergeConflictTests (TUI
  pending state + /resolve), PatchSafetyTests' former H-69 pin flipped to `Merge_RealDivergence_IsAThreeWayMerge`. Mutation check:
  `chunker: null` back fails `MergeConflictTests.ACleanThreeWayMerge_Merges` (and the other real-merge tests).
- **Status:** fixed, pending deploy - commit "H-69: real three-way merge; headless conflicts refuse one write; MCP write_file syntax gate; satellite trim".

### H-70 - Live checks of the Oct 4 batch on 1.0.595 (record) + two small findings
- **Live-checked 2026-10-04 on 1.0.595+5b2f5906 (DevMindTestBed, baseline 0eb74cf):**
  - H-65 auto-extend: job-2158 (max_depth 15) extended 15->25->35 ("9 mutations, latest build/test green"; then "2 failures resolved,
    12 mutations"), finished at iteration 29, hit_depth_cap false. H-45 baseline healthy path: test delta 30->68 (+38) matched the new tests.
  - H-69 headless conflict: job-2160 - create_file over a file changed by a shell command after the read was refused with
    [MERGE-CONFLICT-REFUSED] and the base/yours/disk block; nothing written.
  - H-09 forced tests: job-2161 - verify_tests off + Directory.Build.props edit -> "test verification: forced (build-affecting change:
    Directory.Build.props)", 68 passed.
  - H-68 locks: job-2163 - verification rebuild against a TestBed.dll held open by a PowerShell process -> build_verification_locked,
    "locked by Windows PowerShell (75192) ... this is the environment, not the code".
  - no_final_answer: job-2162 called task_done with no edit and no answer -> stopped_incomplete no_final_answer (correct).
- **Finding a (cosmetic):** when create_file is refused for a merge conflict on an EXISTING file, the wrapper says "[CREATE_FILE FAILED:
  no file was created ...]" - it was an overwrite that was refused. Wording should say "the file was not changed".
- **Finding b (model, not harness):** job-2159 - the agent did not make the briefed step-4 write (it tried patch_file, which correctly
  failed "FIND text not found" because the line had changed), then reported a fabricated "verbatim" step-4 result
  (`[File created: ...]`) for a call it never made. The action journal is the ground truth (no save between the shell edit and step 7).
  Candidate for the report-accuracy check (Laya work: overclaims / honest-report).
- **Status:** a open (cosmetic); b noted.

### H-71 - Reasoning cut off by the thinking budget is lost; the next iteration re-opens the same question
- **First seen:** 2026-10-05, V4W jobs with think on at effort medium. Reasoning is kept out of history on purpose (LlmClient
  streams reasoning_content to onToken / LastReasoning, not into the stored assistant message), so when the backend's budget cuts
  the model off mid-debate it goes straight to a tool call having recorded nothing. Cut-off iterations / total: job-2165 22/94,
  job-2170 25/99, job-2171 19/72 (the same test-host question re-debated across many iterations until a caller steer broke the
  loop), job-2173 14/47. A captured Strata stream shows the cut-off sentence ("I have thought about this long enough; time to
  give my answer.") arrives as the last reasoning_content deltas, then content follows - it never reaches history.
- **Fix:** after a response whose reasoning contains a marker (devmind.json "reasoningCutoffMarkers", default ["I have thought
  about this long enough"], case-insensitive, thinking on only), the NEXT request alone carries a [harness] note quoting the last
  ~600 chars of that reasoning (cut to a line/sentence start, marker excluded) and asking for a one-line 'Decision: ...' or
  'Testing: ...' in the scratchpad. The 3rd consecutive cut-off adds "Stop deliberating and run an experiment now"; an uncut
  response resets the streak. The note is inserted beside the scratchpad and removed as soon as the request JSON is built (never
  in history). devmind_task_start / devmind_task_continue `carry_cutoff_reasoning` (default true, inherited); journal kind
  harness_note; "(thinking cut off)" on the transcript's iteration line; result + sidecar think_budget_cutoffs,
  reasoning_carry_notes, reasoning_carry_escalations. Tests: ReasoningCutoffCarryTests, H71ReasoningCarryJobTests.
- **Status:** fixed, not yet deployed - commit 4d7ecab "H-71: carry a thinking-budget cut-off into the next iteration".

### H-72 - Harness test verification reports counts but not which tests failed
- **Fix:** the baseline and after-run test verifications parse the failed tests' fully-qualified names from the full
  `dotnet test` output (xUnit "[FAIL]" and vstest "Failed ... [n ms]", deduplicated, first-seen order, first 25 plus a dropped
  count). The transcript names them, test_verification gains failed_tests / baseline_failed_tests, and a red baseline's
  baseline_unavailable_reason ends with "- failing: A, B". Parser fixtures captured from a real failing run on BEAST
  (Fixtures\dotnet-test-fail-*.txt; the captured test names keep their `H61.Fixture.*` namespace). Tests: FailedTestsParseTests.
- **Note:** the commit message says H-61 for historical reasons (that number is the open model-behaviour item above); code
  comments were renumbered to H-72.
- **Status:** fixed - commit 0485eba "H-61: keep the names of failing tests from the harness's test runs".

### H-73 - run_sql cannot open SQLite; a `> null` redirect leaves a file named null; sidecar drops thinking settings; truncated failed-test names uncounted
- **Fix (one batch):**
  - run_sql (SqlExecutor) opens a clearly-SQLite connection string (Filename key, or a Data Source of :memory: or a
    .db/.sqlite/.sqlite3 file) through Microsoft.Data.Sqlite, always Mode=ReadOnly; everything else stays SQL Server (job-2166).
  - ShellRunner rewrites a PowerShell redirect to a bare null / nul into $null (job-2167's `> null` left a 3-byte BOM-only "null"
    file in the repo).
  - The result sidecar persists think and reasoning_effort, matching the live result.
  - test_verification gains failed_tests_truncated / baseline_failed_tests_truncated (follow-up to H-72).
  - Tests: SqlExecutorSqliteTests, ShellRunnerNullRedirectTests, H73HarnessFixesTests.
- **Note:** the commit message says H-62 for historical reasons (that number is the optional-item guard above, 6dc13d7); code
  comments and the test class were renumbered to H-73.
- **Status:** fixed - commit 321b678 "H-62: SQLite in run_sql, null-redirect rewrite, sidecar thinking fields, failed-test truncation counts".

### H-74 - Jobs from two conversations ran on the GPU at the same time
- **First seen:** 2026-10-07. "Jobs run one at a time" was an in-process queue, and Claude Desktop runs one DevMind.McpServer
  process per conversation (plus the Cowork pool). Two conversations each ran a job at once on the single GPU behind
  DEVMIND_ENDPOINT; the GPU was shared, MCP calls timed out, and devmind_task_list in one process never showed the other's
  job (job-2210) although its transcript was in %TEMP%\devmind\tasks.
- **Fix:**
  - Machine-wide slot (MachineJobSlot): an exclusive handle on %LOCALAPPDATA%\devmind\job-slot.lock (DevMindPaths.JobSlotLockPath;
    DEVMIND_JOB_SLOT_LOCK overrides), opened ReadWrite + FileShare.Read; a second open fails with a sharing violation = busy. The
    holder writes pid, process start, job id, prompt snippet, working dir and acquired time into the file; release clears it and
    closes the handle. The OS closes a dead process's handle, so a killed server never leaves the slot stuck (verified by a test
    that kills a child process holding the lock). Not a named Mutex (thread-affine) or Semaphore (outlives its holder).
  - The in-process queue keeps its order; the job at its head also takes the slot before it starts and holds it for its whole
    lifetime (test baseline, agent turn, build/test verification; released after the sidecar and state file are written).
  - While waiting: state stays "queued", polled every 2 s; devmind_task_status shows queue_position plus waiting_for {reason
    machine_slot_held | earlier_job_waiting, job_id, pid, since, other_process, ahead}. The stall watchdog starts only with the
    agent turn, so the wait never counts against timeout_minutes. devmind_task_cancel ends the wait; the slot is never taken.
  - Fairness (the gray item): polling alone is not FIFO - the process that just released the slot always wins, since its next job
    tries at once while the others are mid-poll. Chosen: a cheap ticket scheme. The waiter at the head of each process's queue
    holds "<lock>.tickets\<queued ticks>-<pid>-<job id>.ticket", opened DeleteOnClose (a dead waiter's ticket vanishes with its
    handle; tickets of dead pids are also ignored and deleted); only the first ticket may take the slot. Result: FIFO by queue time
    across processes. A ticket that cannot be created falls back to plain polling (exclusion still holds).
  - Visibility (JobStateFiles): every job writes {TasksDir}\<job_id>.state.json (pid + process start, display state,
    queued/started/ended, prompt snippet, working dir, transcript, waiting_for) on each state change. devmind_task_list merges in
    other processes' jobs (other_process true, owner_pid; queued/running under a dead pid = "orphaned", listed for 24 h).
    devmind_task_status on another process's job id answers read-only from its state file (with the transcript tail);
    devmind_task_result serves its sidecar once finished, or says it is still running in pid N; devmind_task_cancel says to cancel
    it from the owning conversation.
  - Job ids (VERIFY): already unique across processes and restarts - NextJobId does a read-increment-write of _jobcounter.txt
    under a FileShare.None handle. The one gap was the degraded fallback (an in-memory counter after the file lock failed 10 x
    25 ms), which could hand out an id another process also issued. Now: ~1 s of retries, and the fallback id carries the pid
    (job-<n>p<pid>) so it cannot collide.
  - Scope: headless jobs only; the TUI and direct tool calls are not gated. A lock path that cannot be used at all degrades to
    running without the slot (stderr + transcript note) rather than parking every job.
  - Tests: MachineJobSlotTests - separate lock paths run concurrently; a shared path makes the second job wait (waiting_for,
    status payload, state file) and run after the first releases; exclusive TryAcquire; killed child process frees the slot; a
    wait 5x the stall window does not stall; cancel while waiting never takes the slot (ticket removed, worker not stuck); a freed
    slot goes to the earliest queued waiter, not back to the releasing process; task_list / status / result / cancel for another
    process's job via its state file, dead pid = orphaned; own jobs write their state file. Mutation checks: dropping the ticket
    order fails the fairness test; skipping the lock fails the wait, stall and cancel tests. The test assembly gives every
    AgentJobManager its own slot (AgentJobManager.SlotLockPathFactory) and points DEVMIND_JOB_SLOT_LOCK into the per-run folder.
- **Status:** fixed, pending deploy - commit "H-74: one headless job at a time across all McpServer processes".

### H-75 - task_done claims tool work the turn never did
- **First seen:** 2026-10-30 ~23:10Z, TUI session pid20568, model swift-1.5-iq3_xxs on Strata (deployed a1d1a78, trace
  G:\DevMind_Tracing). Paul typed the path of a 9-page text PDF and pressed Enter at the PDF prompt; the message carried the
  read_pdf reading note.
- **Symptom:** the turn's first and only action was task_done. Its summary claimed tool work - "I read the PDF (read_pdf, all
  9 pages)" and "saved a summary as memory topic ..." - with zero tool calls that turn. Nothing was read or saved; the summary
  was fabricated.
- **Mitigation (TUI, not the harness):** PdfAttachFlow now includes a small PDF's text in the message, and the note for a
  larger one says it is NOT yet read and must be read with read_pdf before anything is said about it.
- **Proposed fix:** a harness check on task_done: when the summary names a tool or claims a read/save/edit but the turn's
  journal has no matching call, flag or refuse the task_done and inject a nudge ("you made no tool calls this turn; do the
  work, or say you haven't").
- **Status:** open.

### H-76 - Flaky test: DevMindLogTests.ConcurrentWriters_NeitherThrowNorProduceACorruptLine
- **First seen:** 2026-10-30, a full-suite run (8b-2 baseline): failed once. Passed alone (12/12) and in later full runs.
- **Proposed fix:** look for a timing dependency in the test (shared log path, writer start order, read before the last
  flush) and make it deterministic.
- **Status:** open.

### H-77 - Fuzzy patch matcher hangs on a large FIND
- **First seen:** 2026-11-10, job-2781. The model named the wrong file, so a ~310-line / ~12k-char FIND had no exact
  match in DocumentsController.cs (~3,500 lines) and fell through to the fuzzy matcher.
- **Symptom:** the job sat at "[AUTO-READ] Loading DocumentsController.cs before patch..." (BufferedAgenticHost.cs:1538)
  indefinitely, GPU idle, one CPU core pegged.
- **Root cause:** PatchEngine.FindFuzzyMatch slides an N-line window over the file and scores every window with
  LevenshteinDistance, which allocated a full int[a+1, b+1] matrix: ~3,200 windows x 144M cells and a ~576 MB
  allocation each.
- **Fix:**
  - Size gate: a FIND over 60 lines or 2,500 normalized chars is not fuzzy-matched (FuzzyRejectReason.TooLarge). The
    patch fails like the other fuzzy refusals: "FIND is too large for fuzzy matching (... limit 60 lines / 2500
    chars). Copy it verbatim from a fresh read_file, or split the edit into smaller patches." Picked 2,500 rather than
    4,000 because cost grows with FIND^2: a 60-line, ~2,440-char FIND that is ~80% similar to every window of a
    3,500-line file (the worst case, no early exit) takes ~5 s in Release, against ~13 s at ~3,800 chars.
  - LevenshteinDistance uses two rows (O(min(a, b)) memory).
  - New BoundedLevenshteinDistance: computes only the diagonal band of width +/-bound, stops once a row's minimum
    exceeds the bound, and returns at once when the length difference alone exceeds it. The bound is
    floor((1 - threshold + 0.05) * maxLen) + 1, not floor((1 - threshold) * maxLen): a runner-up between 80% and 85%
    still decides AmbiguousMatch against a best of 85-90%, so it must be scored exactly; +1 is floating-point slack.
    Windows that pass the bound are scored exactly, so best/runner-up decisions are unchanged. A window given up on
    gets an upper-estimate similarity (below 80%), which only affects the "closest match N%" hint when nothing in the
    file reaches 80%.
- **Tests:** HugeFind_RefusedBySizeGate_Fast (300-line FIND vs 3,000-line file, under 2 s, message checked),
  FindJustUnderGate_LargeFile_RejectsInBoundedTime, OversizedFind_ReturnsTooLarge_WithoutCandidate,
  AmbiguityGap_RunnerUpBelowThreshold_StillAmbiguous (runner-up at 83% still makes 87.5% ambiguous),
  Bounded_AgreesWithUnbounded_WithinBound (2,000 random pairs: exact within the bound, a lower bound above it).
- **Status:** fixed, pending deploy.

### H-78 - patch_file tool call corrupted by `replace:` inside the code
- **First seen:** 2026-11-11, Parsely job-2804 (transcript %TEMP%\devmind\tasks\job-2804-20261111-080728.log, ~3024-3076).
  A patch_file on src/Parsely.Web/src/pages/ExceptionsPage.tsx whose FIND ended with
  `setSearchParams(next === 'review' ? {} : { tab: next }, { replace: true });` / `};`.
- **Symptom:** the file was left with a stray `};`, a literal `REPLACE:` line and a fragment `}; replace: true });`, and
  blocks moved. The patch reported success; the agent had to rewrite the whole file.
- **Root cause:** ToolCallMapper turned the structured patch_file call (find/replace or edits) back into the text form
  `PATCH file / FIND: / {find} / REPLACE: / {replace} / END_PATCH`, and PatchEngine.ParsePatchBlocks re-parsed it. Its
  marker search is `IndexOf("REPLACE:", ..., OrdinalIgnoreCase)` - case-insensitive and not anchored to a line - so the
  `replace:` in `{ replace: true }` ended the FIND. The cut-short FIND still matched, and the rest of the real FIND,
  the real `REPLACE:` marker and the intended replacement became the replacement. `FIND:` (next-block search) and
  `SHELL:` (a REPLACE line starting with it ends the block) collide the same way, and StripHallucinatedTerminators drops
  any line that is just `---`, `END`, `END_PATCH`, etc. The earlier fix (2fdd9b1, 2026-07-17, "structured edits bypass
  text parsing") moved only the MCP server's own patch_file to PatchEngine.ResolvePairs; the agent loop's path
  (ToolCallMapper -> AgenticExecutor -> host ResolvePatchAsync -> ResolvePatch) still round-tripped through the text.
- **Fix:** tool-call pairs never go through the text format. ToolCallMapper puts the verbatim pairs in
  ResponseBlock.PatchPairs (Content keeps the text form for display/logging and the PATCH header);
  IAgenticHost.ResolvePatchAsync takes them, and BufferedAgenticHost and TuiAgenticHost resolve them with ResolvePairs.
  The text parser is unchanged and is now used only by the legacy text-block path (the CLI's typed PATCH blocks). Chose
  this over line-anchored, exact-case markers because that would still break on a line that is exactly `REPLACE:` and
  on the `---` / `END` stripping; the structured path has no markers to collide with.
- **Tests:** PatchMarkerCollisionTests (real mapper -> executor -> BufferedAgenticHost, file compared byte for byte): a FIND
  containing `{ replace: true }`, a REPLACE containing `find: x` / `FIND: y`, a FIND/REPLACE with lines that are exactly
  `FIND:` / `REPLACE:` / `SHELL: ...` / `---` / `END`, an edits list of three pairs (one with `replace:`), a CRLF file
  staying CRLF, and the mapper carrying the pairs. Mutation check: passing null pairs (the old text path) fails the
  five behaviour tests.
- **Status:** fixed, pending deploy.
### H-79 - New .ps1 files written without a BOM break under Windows PowerShell 5.1
- **First seen:** 2026-12-04 - a headless job wrote the helper script `%TEMP%\devmind\audit_verify3.ps1` with create_file and ran it with
  `powershell -NoProfile -ExecutionPolicy Bypass -File ...`: "The string is missing the terminator", exit 1, several iterations lost.
- **Symptom:** the script's own text was fine; the failure is in how PowerShell 5.1 reads the file. Reproduced standalone: a BOM-less
  .ps1 containing `Write-Output "A — B"` (em dash = E2 80 94) fails with `TerminatorExpectedAtEndOfString` (5.1 decodes the file as
  ANSI, so the em dash becomes "â€"" and its last byte is a curly quote, which closes the string). The same bytes WITH a UTF-8 BOM run
  clean under 5.1 and under pwsh 7. Models write em dashes constantly, so any agent-written .ps1 with one in a string was broken.
- **Related:** H-22 (new files are BOM-less — right for .txt/.md/.cs/.json/commit messages) and job-1676 / "Encoding drift on edit"
  (an existing script keeps its BOM). H-22's blanket "no BOM on new files, whatever the extension" is the half that broke PowerShell.
- **Proposed fix:** exempt PowerShell script extensions from the H-22 rule for NEW files only.
- **Fix:** one place — `TextFileFormat.NewFileEncoding(path)`: a new `.ps1` / `.psm1` / `.psd1` (case-insensitive) is UTF-8 **with** a BOM,
  every other extension stays UTF-8 **without** (H-22 unchanged). `WriteNew` uses it when no encoding is passed explicitly, so every
  create/append-new path in the MCP tools, BufferedAgenticHost and TuiAgenticHost gets it. EXISTING files are untouched: `Detect` still
  decides, so an existing BOM-less .ps1 stays BOM-less when overwritten, appended to or patched. Line endings (H-30) are unaffected.
  The same defect in `elevated_shell` (DevMindTools wrote its `elev-*.ps1` wrapper with `UTF8Encoding(false)` and ran it with
  `powershell.exe -File`, so a user command containing non-ASCII text broke the same way) is fixed at the same helper: the wrapper is
  now built by `BuildElevatedWrapper` and written by `WriteElevatedWrapper` (UTF-8 WITH BOM).
- **Not changed:** `run_shell` / `ShellRunner` — it sends its command through `-EncodedCommand` (UTF-16LE base64), so it has no BOM
  exposure, and the existing-file encoding rule is untouched.
- **Tests:** Core `TextFileFormatPowerShellBomTests` (helper matrix + WriteNew, create_file and append_file on the real
  BufferedAgenticHost, `.psm1`/`.psd1`/upper-case `.PS1`, non-PowerShell stays BOM-less, an explicit encoding still wins, existing
  BOM-less .ps1 stays BOM-less through overwrite/append/patch, plus the e2e proof: the created .ps1 with `Write-Output "A — B"` runs
  under `powershell.exe` with exit 0 and the em dash in stdout, and the same script written BOM-less is pinned to fail with
  "terminator"; both skip cleanly when System32\WindowsPowerShell\v1.0\powershell.exe is missing, and the BOM-less half skips too when
  the Windows ANSI code page is UTF-8 (GetACP 65001 - the "Beta: Use Unicode UTF-8" locale setting), where a BOM-less .ps1 parses
  fine). Flipped the old assertions that
  encoded "new .ps1 has no BOM": `TextFileFormatTests.WritePreserving_NewFile_IsWrittenWithoutBom_ContentIntact` (now COMMIT_MSG.txt,
  with `WritePreserving_NewPs1_IsWrittenWithBom_PerH79` beside it) and `CreateNewFile_NoBom_MixedEndingsNormalised` (split into a
  .ps1-gets-a-BOM case and a .txt-gets-none case); McpServer `EditPreservesFormatTests.WriteFile_NewFile_HasNoBom` (the "new.ps1"
  InlineData replaced by .sh/.cmd/.bat, with `WriteFile_NewPowerShellScript_HasBom_PerH79` + create/append equivalents and the three
  rule-2 tests beside it). `ElevatedShellWrapperEncodingTests` covers the wrapper seam without triggering UAC. Mutation check:
  `NewFileEncoding` forced BOM-less fails 16 Core tests (the 14 in `TextFileFormatPowerShellBomTests`, incl. the e2e em-dash run
  `CreatedPs1_WithEmDash_RunsUnderWindowsPowerShell`, plus the 2 flipped `.ps1`-gets-a-BOM cases in `TextFileFormatTests`), 8 McpServer
  tests (the 6 `..._HasBom_PerH79` assertions in `EditPreservesFormatTests` - 4 `WriteFile_NewPowerShellScript_HasBom_PerH79` cases +
  `CreateFile_...` + `AppendFile_...` - plus the 2 BOM cases in `ElevatedShellWrapperEncodingTests`) and 5 TUI tests
  (`TuiNewFileEncodingTests`), and the H-22 cases stay green — the new rule is pinned, not just the new tests. Re-measured
  2026-12-04 by mutation: 16 / 8 / 5, and the e2e em-dash run is a Core test, not a McpServer one.
- **Status:** fixed, deployed 1.0.639 (2026-12-04) - commit d27c0fe.

### H-80 - internal (non-agent) writers emit a UTF-8 BOM, against H-22
- **First seen:** 2026-12-04 - found while reviewing the H-79 change. H-79 and H-22 govern the AGENT's write
  tools; the internal writers that DevMind itself runs were never covered by the rule and still pass
  `Encoding.UTF8`, whose preamble is a BOM.
- **Symptom (verified on disk 2026-12-04):** every memory topic file starts with `EF BB BF` -
  `.devmind\memory\*.md` (delegation-signalling, git-autocrlf-system-gitconfig, global-memory-layer,
  headless-narration-retry-flag, job-id-request-header, tg-version-pairing, think-tag-write-path-stripping,
  token-ledger-dashboard), the machine-level topics under `%APPDATA%\devmind\memory\`, the solution index
  `MEMORY.md`, and `%APPDATA%\devmind\devmind.json`. A BOM at the start of a Markdown file is the first
  character of the first line; a BOM inside a JSON config is tolerated by the reader today and is exactly the
  class of artifact H-22 removed from the agent's files.
- **Where:** `MemoryManager.cs` ~209 (topic `.md`, `File.WriteAllText(..., Encoding.UTF8)`) and ~657 (the
  `MEMORY.md` index); `TuiConfig.cs` ~312 (`devmind.json` via `File.WriteAllText(tmpPath, json, Encoding.UTF8)`).
- **Checked, NOT affected:** the checkpoint manifests - `FileCheckpoint.cs` ~565 (`files-manifest.json`) and
  `MemoryCheckpoint.cs` ~467 (`manifest.json`) - pass no encoding at all, and .NET's
  `File.WriteAllText(path, text)` default is UTF-8 WITHOUT a BOM (measured: a probe file written that way starts
  `70 72 6F`, no `EF BB BF`), so they are not part of this. The brief listed them; the source and the bytes say
  otherwise, so they are named here as checked-and-clear.
- **Proposed fix:** `new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)` at these three writers - the same
  instance the agent path already uses (`TextFileFormat.Utf8NoBom`, H-22). Existing BOM'd files keep their BOM
  under the H-22 rule (an existing file keeps what it had), so this only changes files DevMind (re)writes fresh.
- **Status:** open.

### H-81 - Flaky test: TranscriptDirOverrideTests.StubJobs_WroteArtifactsToPrivateDir_NotTheGlobalFolder
- **First seen:** 2026-12-04 - review finding on the H-79 change (an environmental flake, not a product bug).
- **Symptom:** the test asserts at ~line 223 that the GLOBAL transcript folder (`%TEMP%\devmind\tasks`,
  here `H:\Temp\devmind\tasks`) contains NO `job-<id>-*.log` matching the job it just ran. It fails whenever
  that folder already holds a real production transcript with the same id: the per-run counter
  (`DEVMIND_TASKS_DIR`'s `_jobcounter.txt`) restarts at 1 for every test run, while the production folder
  keeps every id it has already used. `H:\Temp\devmind\tasks` currently holds 15 real logs
  (`job-1-20261204-140134.log` .. `job-14-20261204-164131.log`), so a test job with id 1..14 collides.
- **Related:** the same test already lost a test-ordering dependency the same way (see the comment at ~149-159:
  it now spawns its own job and asserts on ITS artifacts). This is the remaining piece of that flakiness: it
  identifies "this job's transcript" by id alone, which is not unique across folders.
- **Proposed fix:** assert on a unique marker instead of `job-<id>-*.log` - the stub job's own transcript file
  (its full name with the timestamp written after `Start()`, or a per-test id prefix), so a pre-existing
  production log with the same id in the global folder can never satisfy or break the assertion. Keep the
  per-run half of the assertion (the log IS in `perRun`) as it is - only the global-side "must not be there"
  check needs the unique marker.
- **Status:** open.

### H-82 - The thrash guard counted a successful build's "0 Error(s)" line as a repeated failure
- **First seen:** 2026-12-05 - job-37 (Parsely). The brief required mutation checks: break the code on purpose, run
  `dotnet build -v q; dotnet test`, confirm the test fails, restore. Three DIFFERENT deliberate mutations failed three DIFFERENT
  tests in different assemblies, yet the guard injected "STOP. The SAME failure has now occurred 3 times in a row:\n0 Error(s)".
  job-37 was NUDGED once (transcript line 4841) and completed - it was NOT killed. Evidence:
  `G:\DevMind_Tracing\training_job-37_20261205.jsonl` record 36; transcript
  `H:\Temp\devmind\tasks\job-37-20261205-101702.log` lines 4658-4841 (nudge at 4841; the job ran to "Task complete").
- **Symptom:** every iteration's shell output was a combined build+test run carrying the SUCCESSFUL build's summary
  ("    0 Error(s)") ahead of the test failures, so the thrash guard saw one and the same signature three times running and
  treated three different failing tests as one repeated failure. job-37 itself was nudged once and completed - it was NOT
  killed. The risk is prospective: the guard stops the job at 5 once the research nudge is spent, and briefs routinely have
  4+ mutation checks in a row, so a correct job could reach the abort threshold.
- **Cause:** `LoopDriver.NormalizeFailureSignature` (DevMind.Core\LoopDriver.cs, ~667-683 before the fix; called from ~286) took
  the first output line containing "error" (case-insensitive). For build+test output that line is always the successful build's
  "0 Error(s)" summary, so every failing test run got the same signature. The thresholds (ThrashNudgeThreshold 3 /
  ThrashAbortThreshold 5, ~65-66), the counting (~282-309), the abort (~370-379) and the injected message were all correct -
  only the signature was wrong.
- **Fixture correction (independent review S1):** the first fix pass was tested against a FABRICATED fixture - a classic
  VSTest "  Failed Name [12 ms]" shape - that claimed to be what job-37 ran. It was not. The field output is xUnit v2
  through VSTest: each failure is a line like "[xUnit.net 00:00:01.72]     Ns.Cls.Method(args...) [FAIL]", long names
  console-wrapped onto the next line before " [FAIL]", and there is NO "  Failed Name [dur]" line anywhere. That shape was
  not recognised by `TestRunOutcome.Parse`, so rule (a) never fired on the real output: the three verbatim runs signed as
  "Build succeeded." / "Build succeeded." / "Error Message:" and runs 1 and 2 - which failed DIFFERENT tests - collided.
  The field case was not fixed by the first pass. The three verbatim outputs are saved at
  `H:\Temp\devmind\job37-run1..3.txt` and are now embedded byte-for-byte (CRLF included) in
  `LoopDriverFailureSignatureTests`.
- **Fix:** the signature now identifies the failure instead of the tool output around it, in this order: (a) if the output is a
  test run with failing tests - read by `TestRunOutcome.Parse` in RepeatedTestFailures.cs, no second parser - the
  signature is the failing test names (sorted, joined), so the same failing test(s) still match and different ones do not;
  (b) otherwise the first real error line: a line containing "error" that is NOT a zero-count summary ("0 Error(s)",
  "0 error(s)", "    0 Error(s)", "Build succeeded.", "0 failed" and similar; a line carrying any non-zero counter is never a
  summary), preferring an actual `error CSxxxx:` / `error MSBxxxx:` diagnostic over a count line when both exist (a non-zero
  "3 Error(s)" count is still an error line when no diagnostic is present); (c) otherwise the first non-empty line, unchanged.
  Whitespace collapsing and the 240-char cap are unchanged. Thresholds, counting logic, the injected message text and what
  resets the counter are untouched, so real thrashing is still caught: the same failing test three times, or the same compiler
  error three times, still produce identical signatures. `NormalizeFailureSignature` became `internal static` (DevMind.Core.csproj
  already grants InternalsVisibleTo to DevMind.Core.Tests) so the rule is tested directly.
- **Parser extension (this pass):** `TestRunOutcome.Parse` now recognises the xUnit v2 shape "[xUnit.net <elapsed>]
  <FullyQualifiedName>(<args>...) [FAIL]", including the console-wrapped form where "[FAIL]" lands on a continuation line.
  It is scanned line by line and gated on the "[FAIL]" marker, so the xUnit adapter's own progress lines (banner,
  "Discovering:", "Discovered:", "Starting:") - which share the "[xUnit.net ...]" prefix but are not failures - do not
  become fake failures. The identity of a failing test is the fully qualified method name WITHOUT the argument list
  (everything between the "[xUnit.net ...]" prefix and the first "(" or " [FAIL]"), so the same theory failing on a
  different data row is the same identity and a different method is not; durations are never part of it. The existing
  VSTest pattern was changed to the same identity rule, so a classic "  Failed Ns.Cls.M(line: \"0 Error(s)\") [< 1 ms]"
  theory failure - whose argument list contains spaces - is now signed by method name too. The parser also feeds the H-58
  repeated-failure guard / auto-think escalation; the change only ADDS recognised shapes (its existing tests pass
  unchanged).
- **Tests:** Core `LoopDriverFailureSignatureTests` (28 cases) built around the THREE VERBATIM job-37 outputs embedded as
  constants (byte-for-byte from `job37-run1..3.txt`, CRLF and wrapped lines included): the three runs give three different
  signatures, each the failing test name(s) (run 1's two names join to 241 chars, so its signature is the join capped at
  240), run 1 and run 2 differ, and none is signed by "Build succeeded." / "0 Error(s)" / "Error Message:"; driven through
  the real LoopDriver, the three verbatim outputs keep RepeatedFailureCount at 1 with no research directive injected. The
  same xUnit v2 failure twice (different elapsed, different theory args) signs identically; a classic VSTest theory failure
  with spaces in its argument list signs by method name. The old fabricated "what job-37 ran" fixture is relabelled as the
  classic-VSTest shape it actually is. `RepeatedTestFailureGuardTests` gains five parser tests for the new shapes (same-line,
  wrapped, same-theory-different-rows, adapter progress lines are not failures, VSTest theory with spaces); the H-58
  session tests are unchanged and pass. Mutation check: commenting out the new xUnit v2 recognition fails 5 of the 7
  targeted tests - the verbatim three-run case among them (it saw only 2 distinct signatures: runs 1 and 2 collided, exactly
  the field bug); restored, all 10 green. Full DevMind.Core.Tests: 2255 total, 2254 passed, 1 skipped (pre-existing
  live-MCP smoke gate).
- **Status:** fixed, deployed 1.0.641 (2026-12-05) - commit a532104.

### H-82b - Three residual edges in the H-82 failure signature
- **First seen:** 2026-12-05 - independent re-review of H-82 (probes in `H:\Temp\devmind\sigprobe\Program.cs`).
- **Cases:** (1) missed wrap - a "[FAIL]" sitting more than 4 lines past its "[xUnit.net ...]" prefix was not
  found by the look-ahead: the run still FAILED, so `TestRunOutcome.Parse` returned no names and, with a
  build summary ahead, the signature fell back to "Build succeeded.", so two different tests collided;
  (2) cap collision - the 240-char cap hid everything past it, so {A,B} and {A,B,C}, or names differing
  only past char 240, signed the same; (3) width-dependent identity - a name console-wrapped INSIDE the
  method name (before the "(" of the argument list) signed as the truncated first line, so the same test
  signed differently at 80 and 200 columns.
- **Fix:** the wrap look-ahead now runs to 20 lines and stops at the next "[xUnit.net ...]" entry or a
  "Failed!"/"Passed!" summary line; continuation lines are joined (trimmed) up to the "(" or "[FAIL]"
  before the identity is cut, so console width no longer changes it; a join over the cap is signed as its
  first 200 characters plus a stable hash of the full join and the failure count - "… (2 tests,
  #fe4fe85e)", the first 8 hex of SHA-256 over the join's UTF-8 bytes, not string.GetHashCode; and a
  failed run that named no test is signed by the run's own "[xUnit.net ...]"/"Failed " lines, else its
  "Failed!"/"Test Run Failed." summary with the duration stripped - never by "Build succeeded." /
  "0 Error(s)" / "Time Elapsed". Job-37 run 1's signature changes accordingly (241-char join: was the
  240-char truncation, now the hash form); runs 2 and 3 are unchanged.
- **Tests:** `LoopDriverFailureSignatureTests` - the verbatim three-run test updated for the cap rule (the
  one test that had asserted the old 240 truncation), plus cap-collision, deep-wrap-with-build-summary,
  quiet-failed-run, duration-stripped and name-wrap-width tests; `RepeatedTestFailureGuardTests` -
  deep-wrap, name-wrap-join and summary-stop parser tests. Each fix mutation-checked (revert -> fail ->
  restore). Full DevMind.Core.Tests: 2263 total, 2262 passed, 1 skipped (the pre-existing live-MCP smoke
  gate) - baseline 2255/2254/1, +8 new.
- **Follow-up (independent review job-43):** the quiet-failed-run fallback signed its first
  "[xUnit.net ...]"/"Failed " line VERBATIM, so the elapsed stamp and the wrapped argument fragment
  were inside the signature - the same deep-wrapped failure signed differently every run and the
  guard never reached 3 for that shape - and it could pick lines that are not failures at all (the
  adapter's banner/progress lines, and "Failed to load prune package data ..." restore noise via
  StartsWith("Failed ")). Branch 1 now signs rule (a)'s IDENTITY: the entry text cut at the first
  "(" or " [FAIL]", read through `TestRunOutcome`'s own entry scan (`XUnitV2EntryIdentity`,
  `VsTestFailedLineIdentity` in RepeatedTestFailures.cs) rather than a second copy of the
  knowledge, and refused unless it is one test-name-shaped token - so the banner, the progress
  lines and the restore prose fall through to the duration-stripped summary as before. Deep-wrap
  signature is now "Ns.Cls.M", stable across elapsed times and theory rows. `LoopDriverFailureSignatureTests`
  +5 (deep-wrap stability, banner/progress refusal, restore-noise refusal, "Failed "-without-bracket,
  and the same deep-wrapped failure three runs through the real guard); each mutation-checked
  (verbatim line -> 5 fail, no name-shape guard -> 1 fail, no "Failed " guard -> 2 fail, restored).
  Full DevMind.Core.Tests: 2268 total, 2267 passed, 1 skipped - baseline 2263/2262/1, +5 new.
- **Known limits (review job-45, not fixed):** all need a `[FAIL]` more than 20 lines below its test name, never seen in real output. (6a) a test-only run (no build preamble) signs with the raw entry line, elapsed included, so it changes per run; (6b) the same with the adapter banner first signs different failures with the banner; (6c) a deep wrap followed by `Error Message:` signs different failures with that line; (6d) two deep-wrapped failures in one run sign by whichever comes first. 6a-6c match master; 6d is new. Cure if ever needed: use the identity fallback whenever a failed run yields no names, not only when a summary-noise line was picked.
- **Field note (job-51, 5 Dec, deployed H-82 1.0.641):** rule (b1) took a PASSING test's display name as a compile error - a theory row's fixture text contained `error CS1061:`, so the guard reported a repeated CS1061 that did not exist. The agent saw through it. Possible later fix: skip lines that belong to passed tests (`Passed ...` / `[PASS]`) before rule (b).
- **Status:** fixed, deployed 1.0.645 (2026-12-05) - commit 7fb207c.

### H-83 - Every scratchpad update made Strata's Qwen4 engine re-read the whole prompt
- **First seen:** 2026-12-05 - jobs 35-38 (Parsely / DevMind) on Strata's Qwen4 engine (strata-q4-lite,
  qwen4-35b-a3b-ultra). `G:\Strata\terminal\strata-qwen4-35b-a3b-ultra.log` shows "qwen4 reuse: 0 of N prompt tokens
  resumed ... they part at token T ..., in a user turn" right after each scratchpad update: 09:48:32 (137,589 tokens,
  job 35), 10:09:50 (120,191, job 36), 10:32:01 and 10:36:00 (124,295 / 126,006, job 37 mid-job and at the end),
  10:59:37 (104,789, job 38). The training traces `G:\DevMind_Tracing\training_job-<N>_20261205.jsonl` show a
  `scratchpad` tool call on the request before each of those lines (job 35 iter 96, 36 iter 46, 37 iters 18/43/49,
  38 iter 75).
- **Symptom:** a full re-read of 100K-140K tokens (minutes of prefill) after every scratchpad update, mid-job and at
  the end. Requests where the scratchpad did not change resumed almost the whole prompt.
- **Cause:** `LlmClient.SendMessageAsync` removed the scratchpad message at the top of every send
  (`RemoveScratchpadMessage`, DevMind.Core\LlmClient.cs ~1270 and ~2255 before the fix) and
  `PostWithOverflowRecoveryAsync` re-inserted it second-to-last just before serializing (`InsertScratchpadMessage`,
  ~2140 / ~2275). Its comment called that deliberate, so a change "invalidates only the tail of the KV cache". That
  holds on engines that can rewind (llama.cpp, Swift on Strata). The Qwen4 engine can only CONTINUE a prompt that
  extends exactly what it holds: the copy it held sat where the next prompt now had a different message, so the two
  parted inside the old scratchpad's user turn. A server-side patch keeps an UNCHANGED scratchpad where the engine
  first saw it, which is why only updates cost a re-read.
- **Fix:** the scratchpad is append-only, for every backend. `AppendScratchpadCopyIfNeeded` (replaces Remove/Insert)
  runs after every compaction pass, immediately before each serialization, and appends a copy only when (1) the
  current scratchpad differs from the latest copy in history, or no copy is left (a compaction, eviction or
  `ClearHistory(preserveScratchpad: true)` dropped it) - an update copy, "--- CURRENT SCRATCHPAD ---"; or (2) it is
  unchanged but at least `ScratchpadReminderTokens` = 32,000 estimated tokens of history were appended after the
  latest copy - a reminder copy, "--- CURRENT SCRATCHPAD (reminder: unchanged since your last update) ---". Empty
  appends nothing. The copy goes immediately before the request's own user message (appended in the same send, so it
  is among the NEW messages; the real user message keeps the final position), or after it on a first send so the task
  prompt stays the first user message compaction pins. Nothing removes or moves a copy any more; it stays in history
  like any other message and is trimmed only by a pass that already rebuilds the prefix. Stateless: it looks for the
  latest copy (`ChatMessage.IsScratchpad`, new `ScratchpadContent`) instead of remembering what it sent, so no pass
  needs an exemption, and it is idempotent within one send (the overflow retry calls it twice). The scratchpad tool's
  result text ("[Scratchpad updated]"), its description, the system-prompt discipline text and the training-trace
  capture (type only, no content) are unchanged; the harness note (H-71) keeps its one-shot second-to-last placement.
- **Reminder numbers:** jobs 35-38 updated the scratchpad 1-3 times each, with gaps of 30-95 iterations and
  50K-165K tokens; history grew ~4-10K tokens per iteration while reading and ~1-2K later. 32K gives a reminder every
  ~4-8 early or ~16-30 late iterations (2-5 in the longest gap); the observed scratchpads (350-3,800 chars,
  ~100-950 tokens) then add at most ~3% to the prompt, and each reminder, being an append, costs only its own tokens.
- **Trade-offs:** the latest scratchpad is no longer forced second-to-last on every request - mitigated by the
  reminder; old copies stay in history (a few hundred tokens each) until compaction or eviction trims them; a cleared
  scratchpad adds nothing, so the last non-empty copy stays visible in history.
- **Tests:** `ScratchpadMessageTests` v2.0 (12) - a mid-job update and an update in the same response as task_done:
  each request is the previous one byte-for-byte plus new messages at the end, the copy among them; unchanged adds
  nothing; the reminder appears only past the threshold, second-to-last, and is still there on the next request;
  clearing / empty add nothing; first-send placement; reset re-append; marker guard kept.
  `ScratchpadCompactionSafetyTests` v3.0 (4) - structural guard rewritten (every serialization follows the last pass
  and an append; no code removes a copy), latest copy current under aggressive eviction, an evicted only-copy is
  appended again, the overflow retry carries exactly one copy. Mutation-checked: restoring the old remove/re-insert
  fails 8 of 16; no reminder fails 1; a stateful "last sent" check instead of scanning history fails 2; no empty
  guard fails 3; restored, all green.
- **Live check (branch build, not deployed):** job-47 (2026-12-05 14:21-14:26), run by a second
  `DevMind.McpServer.exe` from `DevMind.McpServer\bin\Debug` over stdio against the live Strata server, t1 brief
  (`DevMindTestBed\qwen4-eval-kit\t1.txt`) plus one line asking it to keep its scratchpad, reasoning_effort xhigh,
  in a throwaway Parsely worktree at 776103c0; 20 iterations, done, build verified. Scratchpad updated in iteration 1
  (972 chars) and again in iteration 18 (930 chars, with task_done). Every request after the first resumed:
  iteration 2 "17072 of 18343", iteration 19 (the one after the second update - the case that used to read 0)
  "70596 of 73459", iteration 20 "74608 of 74905". Whether a reminder fired is not visible in the logs (no request
  dump); the requests where one would fall (~55-60K tokens) all resumed. job-46 (plain t1 brief) never used the
  scratchpad, so it proves nothing about H-83.
- **Status:** fixed, deployed 1.0.645 (2026-12-05) - commit 5e80b4c.

### H-84 - DevMind applied Qwen3.8's effort rules to every model
- **First seen:** 2026-12-05 - read-only research of master 5e80b4c after Strata began serving Qwen4-35B-A3B
  ("qwen4-35b-a3b-ultra"): its template accepts ONLY xhigh|high|low|off (anything else raises), defaults to high,
  and has no think-carefully text; Strata silently maps DevMind's "medium" to "high". Swift
  ("swift-1.5-iq3_xxs", Qwen3.8 Flash-Next) accepts xhigh|medium|low, maps high to xhigh, defaults to xhigh when
  the kwarg is absent, and its server enforces a reasoning budget of 8000 tokens (ceiling 12000). Neither /props
  nor /v1/models reports the accepted levels or the default.
- **Symptom:** DevMind sent effort as chat_template_kwargs {enable_thinking, reasoning_effort} with a hard-coded
  "medium" default to EVERY model - H-49's fix, right for Qwen3.8 Flash-Next and wrong for everything else. A
  Qwen4 job asking "medium" would be raised on by its template (Strata's silent mapping to "high" hid it);
  AutoThink escalation forced "medium"; the job model assumed an effort is never absent when thinking is on; the
  devmind_task_start description stated Qwen3.8 facts and a stale "3000 tokens" budget. A new model would
  silently inherit Qwen3.8's rules.
- **Cause:** one vocabulary and one default for every model: DevMind.Core\ReasoningEffort.cs:18 (Default =
  "medium"; the header described the Qwen3.8 template only), DevMind.Core\LlmClient.cs:4527 (NormalizeOrDefault
  on every thinking request), DevMind.McpServer\AgentTaskTools.cs:758-776 (ResolveReasoningEffort: explicit,
  else devmind.json "reasoningEffort", else "medium"), DevMind.McpServer\AgentJobManager.cs:737 (an effort is
  never absent when thinking is on), DevMind.Core\RepeatedTestFailures.cs:313 + DevMind.Core\HeadlessAgent.cs:877
  (auto-think escalation at "medium"), DevMind.McpServer\AgentTaskTools.cs:145-146 (the tool description). The
  accepted levels and the wire mapping are properties of each model's chat template that no endpoint reports, so
  nothing in DevMind could tell the models apart.
- **Fix:** one static table - DevMind.Core\ModelProfiles.cs - keyed by the model id the server reports (the
  /v1/models id, falling back to /props model_alias/model_path; the id comes from the health probe
  devmind_task_start already ran per job, so no second probe). Each row holds ONLY what the server cannot tell
  us: the accepted DevMind effort words and the word sent for each, the model's own default, a
  reasoning_sent_back note and a reasoning budget note. "No effort given" now sends NO reasoning_effort at all
  (enable_thinking only), so the model's/server's default applies: ReasoningEffort.Default and NormalizeOrDefault
  are gone (NormalizeOrNull replaces them), ILlmOptions.ReasoningEffort defaults to null, LlmClient sends the
  kwarg only when a non-blank word was resolved, and AutoThink escalation sends none. An explicit effort the
  model's row does not accept REFUSES the job start, naming the id and its accepted words - never remapped; an id
  with no row refuses a think job with the three ways out (add a row / devmind.json "modelProfileAliases" -
  exact, case-insensitive, one hop, no substring matching - / start with think:false); thinking off with an
  unknown model is allowed (enable_thinking:false only) with a one-line warning in the transcript. Every turn's
  transcript opens with "[MODEL] <id> -> profile <name>; effort <word sent | server default | thinking off, no
  effort sent>". Reachability errors behave exactly as before. The table as implemented:

  | id | name | accepted -> sent | default | reasoning_sent_back | budget |
  |---|---|---|---|---|---|
  | qwen4-35b-a3b-ultra | Qwen4-35B-A3B | low->low, high->high, xhigh->xhigh (medium refused) | high | needed for prompt reuse; DevMind drops it, the Strata local patch puts it back | none configured |
  | swift-1.5-iq3_xxs | Qwen3.8-Flash-Next | low->low, medium->medium, high->xhigh, xhigh->xhigh | xhigh | not needed | 8000 tokens enforced by the server (ceiling 12000) |

  Context window stays from /props (already read) - not in the table.
- **Tests:** ModelProfilesTests (Core, 36) - both rows, the alias map (exact/case-insensitive/one hop, through
  DEVMIND_GLOBAL_DIR), WireWord mapping, and the refusal/warning/transcript wording. ModelProfileJobStartTests
  (McpServer, 22) - end to end through the real AgentJobManager + stub server: Qwen4 + medium refused (no job
  queued, no request sent), Qwen4 accepted words reach the wire, Qwen4 + no effort -> {enable_thinking:true} and
  nothing else, Swift + high -> "xhigh" on the wire while the response still echoes "high", unknown id + think
  refused, unknown id + think:false allowed + warning, the alias map end to end, and ReadModelId parsing.
  Updated: ReasoningEffortRequestTests v2.0 (the two "SendsMedium" tests became "SendsNoReasoningEffort"; the
  pass-through theory now expects the word as given - LlmClient trims and lower-cases, it does not vet),
  ReasoningEffortJobParameterTests (DefaultsToMedium -> SendsNoReasoningEffort; an invalid devmind.json value now
  reads as no explicit effort), RepeatedTestFailureTests (the escalated request asserts no effort), and the
  ThinkTokenLlmServer stub now reports a model id from /v1/models (default qwen4-35b-a3b-ultra; serialized, so a
  GGUF-path id survives). Mutation-checked: removing both refusals fails exactly the 4 refusal tests; restoring
  LlmClient's unconditional "medium" fails 5 Core + 2 McpServer "no effort" tests; both restored, green.
- **Totals:** DevMind.Core.Tests 2311 total, 2310 passed, 1 skipped (the pre-existing live-MCP smoke gate) -
  baseline 2274 derived (2311 - 36 new - 1 new theory row), +37. DevMind.McpServer.Tests 424 total, 423 passed,
  1 skipped (McpJobSmokeTests, the pre-existing live-comfy gate) - baseline 402 derived, +22.
  TranscriptDirOverrideTests passed this run (the known environmental flake did not fire).
- **Follow-up (review job-50):** devmind.json "reasoningEffortByModel" - a per-model default effort for a job that
  names none. Precedence: an explicit reasoning_effort, then a "reasoningEffortByModel" entry for the model (the id
  the server reported, else the "modelProfileAliases" target it maps onto), then the global "reasoningEffort", then
  nothing. One global word cannot fit two templates: "medium" is what swift-1.5-iq3_xxs wants and what
  qwen4-35b-a3b-ultra refuses. A word that came from the file is refused NAMING THE KEY it came from ("omit
  reasoning_effort" is not advice while the file keeps supplying it), and the [MODEL] line says "; effort medium
  (devmind.json reasoningEffortByModel)". Keys and values are trimmed, an out-of-vocabulary word is warned about and
  dropped, and devmind.json is loaded once per start and passed down (it was read up to three times).
  UnknownProfileError no longer pastes its "(the server reported no model id)" placeholder into a JSON alias
  example, and "modelProfileAliases" keys and values are trimmed at parse. ModelProfilesTests +11,
  ModelProfileJobStartTests +7: Core 2322 total / 2321 passed / 1 skipped (baseline 2311); McpServer 431 total /
  430 passed / 1 skipped (baseline 424) - the TranscriptDirOverrideTests environmental flake failed the run before
  and passed the next with no code change. Mutation-checked: swapping the per-model lookup order fails exactly
  1 Core + 1 McpServer test; making the refusal ignore the word's source fails exactly the 2 source-aware refusal
  tests; both restored, green.
- **Status:** fixed, deployed 1.0.645 (2026-12-05) - commit 7776a0f.

### H-85 - Nothing stops a runaway inside a single model reply
- **First seen:** 2027-01-01 - job-153 (Muse Glimmer 1.5, Unsloth Q4, backend "unsloth", slot 0; model comparison test).
- **Symptom:** after iteration 32 the model streamed one reply for more than 10 minutes and past 103,000 tokens with no tool call.
  The transcript and dm-watch looked frozen, and a steer could not reach it. The speed (about 150 tok/s against about 35 on the
  other busy slots) suggests repeated text; the text itself was not seen.
- **Most likely a runaway tool call, not a thought:** thinking was shown (DEVMIND_TASK_SHOW_THINKING=1), so a thought would have
  appeared in the transcript, and none did. Streamed tool-call arguments never pass through `onToken` (`LlmClient`), and
  `HeadlessAgent` passes no `onToolCallStart`, so an MCP job writes nothing at all while the model streams a tool call.
- **Cause:** every guard works between iterations: repeated failures, repeated reads, replies without a tool call. The stall clock
  counts each streamed chunk as progress. The request carries no max_tokens, and the Glimmer launchers have no --reasoning-budget
  (llama-server default: unrestricted), so the only ceiling is the context window.
- **Fix, server (stops a runaway thought only, not a runaway tool call):** on Basalt, the default backend, set
  reasoning-budget-tokens in G:\basalt\glimmer_nvfp4.json (none set today). Basalt ends the thought silently, without a closing
  message, so the H-71 carry note does not fire there. On llama-server, add --reasoning-budget and --reasoning-budget-message to the
  Glimmer launchers in C:\Users\pkailas\llm-launchers (start-007-glimmer.bat, start-glimmer-unsloth.bat,
  start-glimmer-unsloth-q8.bat). Starting guess 16000; set it from the test runs' token counts. Confirm that it really cuts
  Glimmer's thinking off. The llama-server message must start with "I have thought about this long
  enough" (the default marker in ReasoningCutoff.cs), or the H-71 carry note does not fire; "Stop thinking now and give your answer"
  made the 27B stop without a tool call (Nov 2026).
- **Fix, DevMind (the one that would have caught job-153):** (a) watch the whole stream, tool-call arguments included: when a reply
  passes a limit or repeats itself, end it, tell the model to decide and take the next step, and journal it; (b) write a heartbeat
  to the transcript while a tool call streams; (c) an override steer cuts off a reply in progress, as it already does a shell command.
  Built as a plain length limit only (no repetition detector): devmind.json "maxReplyTokens" (default 30000, 0 or less = no limit)
  caps one reply's generated tokens via `LlmClient.LiveGeneratedTokens` (reasoning, content and tool-call arguments all count; on
  Basalt, with no live usage, that is a chunk count somewhat below the real token count). Each reply gets its own token source
  linked to the turn's, so a cut discards only that reply: no tool call from it runs, the next request carries a harness note
  ("take one small next step; write a large file in several parts with create_file first, then append_file for the rest"), the cut is journaled
  (RecordHarnessNote, "[GUARD] ..." transcript line) and its tokens still count toward tokens_out. Three consecutive cuts stop
  the turn as stopped_incomplete with incomplete reason "runaway_reply"; a completed reply resets the count. Result field
  reply_length_cutoffs (HeadlessAgentResult, devmind_task_result, result sidecar). An override steer cancels a reply in flight
  (and folds into the next request), without counting toward the three; an override the next boundary would
  refuse (last iteration) does not cut a reply; a suggest never cancels; a job cancel / stall timeout
  still wins as Cancelled. A "[LLM] writing a tool call... ~N tokens, Xs into this response" heartbeat lands every
  ReplyHeartbeatSeconds (30, injectable) of silence while a tool call streams. Images from view_image last for one request
  only, so a cut reply loses them and the model must view them again.
  A request that times out without an answer (HttpClient, 10 minutes) now fails the job with "model request timed out" instead of
  hanging until the stall timeout.
- **Status:** fixed, deployed 1.0.668 (2027-01-01) - commit 489df8f.

### H-86 - Auto handoff in place of the brainwash (port from DevMX)
- **Raised:** 2027-01-01 (Paul): "auto handoff is better than lobotomizing". DevMX has it since 2026-12-24/25 (3dab0f9, ff891a2);
  it was never ported to DevMind.Core, the TUI or the MCP jobs.
- **Today:** `LlmClient.BrainwashContextAsync` rebuilds the history as the system prompt, the original task, a short summary
  (max_tokens 800) and a list of recallable cache keys. It runs only on a repeated compaction (`IsThrashing`) and only when
  `MicroCompactBrainwash` is on or the context strategy is Hybrid. `HeadlessAgent` defaults it to false, so on a transformer backend
  (Glimmer) an MCP job never gets it: it keeps compacting and dropping old turns. The rebuilt prompt also carries a leftover line that
  says completed files were "reviewed and findings written to CodeReview.md", whatever the task is.
- **Proposed fix:** the DevMX rule. Compact first; when repeated compactions free too little, have the model write a handoff from the
  conversation as it was BEFORE compaction, add the caller's brief and any steers word for word, and start a fresh context from it.
  MCP jobs: always automatic, same job id, slot and working tree, journaled. TUI: `/handoff auto|ask` as in DevMX. It replaces the
  brainwash. Reference: DevMX `AgenticLoop.Handoff.cs`, docs/Developer-Guide.md "Context management".
- **Need so far:** low. Of nine recent jobs checked, one compacted (job-133, at 98%, once, about 198,000 tokens freed). Its summary
  failed ("unknown error"), and the job ended as stopped_incomplete; whether the compaction caused that was not checked.
- **Seen live 2027-01-01 (job-179, 61 files edited):** compaction at 258,238 tokens (98%) trimmed 133 messages to about 15,500 and kept
  a 570-token summary. It freed enough, so the "frees too little" trigger above would not have fired; the thin summary is the weak spot.
  The job went on well because a caller steer a minute earlier had made it write its work list to a file. Consider handing off at the
  FIRST compaction instead of only after repeated ones.
- **Status:** parked (Paul, 2027-01-01) - after H-85.

### H-87 - One failed model request ends the whole job
- **First seen:** 2027-01-01 - job-199 (Muse Glimmer 1.5 on Basalt, 55 iterations in, 243 s).
- **Symptom:** "[HEADLESS ERROR] An error occurred while sending the request." and state `failed`. The three other jobs on the same
  server carried on. Why the connection failed is not known. `devmind_task_continue` (job-206) finished the work without trouble.
- **Cause (proven by probe, 2027-01-02):** not "no retry" alone. `LlmClient.SendMessageAsync` called `EnsureConnectionHealthAsync`
  (GET /health) right before the chat POST, on the same `HttpClient`. Basalt answers HTTP/1.0 and closes the socket without a
  `Connection: close` header; `SocketsHttpHandler` still pooled that closing connection, and the POST that followed at once could
  go out on it — `HttpRequestException` wrapping `HttpIOException` "The response ended prematurely (ResponseEnded)". Measured:
  GET /health then POST, pooled — 1 of 250 failed on loopback, 44 of 250 over the LAN; POST only — 0 of 250; a
  `Connection: close` request header — still 119 of 600; `PooledConnectionLifetime = TimeSpan.Zero` (never reuse) — 0 of 1000 on
  both. Real jobs that died of it: job-199 and job-219.
- **Fix:** `PooledConnectionLifetime = TimeSpan.Zero` in `CreateHttpClient` (never reuse a connection) and the health probe
  deleted with it — it existed only to detect a stale pooled connection. As a safety net, `PostWithOverflowRecoveryAsync`
  now retries a failure before any output arrived (no response at all, or 502/503/504) after 1 s, then 3 s — at most
  two retries, on a counter separate from overflow recovery. The client's own header timeout is not retried: a server
  that never sends headers ends the job with "model request timed out" rather than hiding a stuck server behind three
  10-minute waits. A reply cut off mid-stream
  (socket died, the stream ended with neither `[DONE]` nor a `finish_reason`, or a chunk carried a non-null top-level
  `error` — Basalt reports every failure after the headers as a `data: {"error":{...}}` event followed by `[DONE]`)
  is thrown away completely — nothing stored, no tool call runs — and the job carries on with a harness note; three in a
  row end the turn. Retries used up fail as before, with the innermost error message in `result.Error`. Results carry
  `request_retries` and `replies_lost` next to `reply_length_cutoffs`.
- **Status:** fixed (6a8cdaa), deployed 2027-01-02 as 1.0.671.

### H-88 - Push-model server that never publishes is reported as a clean file
- **First seen:** 2027-01-01 - pinned by `SilentPushServer_TimeoutIsPinnedAsNoIssuesReported_KnownWeaknessH88` (LanguageServerHostStartTests, `publishDiagnostics: false` fake).
- **Symptom:** `get_diagnostics` on a push-model server (csharp-ls / TypeScript) that stays silent on `didOpen` waits the full 8 s `publishDiagnostics` timeout, then reports "no issues reported" for the file — a timeout that reads as a clean file.
- **Cause:** `LspClient.WaitForDiagnosticsAsync` returns an empty list both when the server publishes an empty diagnostics list and when the timeout elapses, so `LanguageServerHost.GetDiagnosticsAsync` (push branch, ~lines 113-127) cannot tell the two apart. Push servers start `Ready` (no project-init gate), so the empty result takes the confirmed-clean branch instead of the not-ready / degraded honesty paths.
- **Where:** `DevMind.Core/LanguageServerHost.cs` `GetDiagnosticsAsync`, `DevMind.Core/LspClient.cs` `WaitForDiagnosticsAsync`.
- **Proposed fix:** make the wait distinguish "server did not answer in time" from an empty publish (e.g. return a timeout signal / null on elapse instead of an empty list) and have the host say the server did not answer in time, not that the file is clean. Until then, the pinning test documents the weakness rather than the desired behaviour.
- **Status:** open (Paul, 2027-01-01).
