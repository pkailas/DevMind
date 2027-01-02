# DevMind MCP Server — User Guide

The DevMind MCP server gives an MCP client (Claude Code, the Claude desktop
app, DevMX, …) two distinct capabilities:

1. **Granular tools** — direct file/search/shell/build/memory/LSP operations on
   your machine, one call at a time.
2. **Task delegation** — hand a *whole coding task* to DevMind's headless
   agent, which executes it autonomously on your **local** GPU model at zero
   API token cost, and returns a structured, auditable result.

The intended division of labor: use granular tools for quick lookups; delegate
mechanical, well-scoped coding work as tasks; keep design-judgment work in the
client.

---

## Task delegation (the headless agent)

### Starting a task

`devmind_task_start(prompt, working_dir, …)` enqueues a job and returns a
`job_id` immediately. Parameters:

| Parameter | Default | Meaning |
|---|---|---|
| `prompt` | *(required)* | The task brief: goal, relevant files, constraints, and how to verify success. Write it like a brief for a junior developer. |
| `working_dir` | *(required)* | **Absolute** path of the directory the agent operates in — its sandbox. |
| `max_depth` | 40 (1–300) | Max agentic iterations. Rough sizing: verify ~25, single-file feature ~40, cross-cutting ~60. |
| `timeout_minutes` | 10 (1–240) | Stall timeout: cancelled only after this long with no progress (model output, tool call, shell output, iteration). No wall-clock limit. |
| `allow_commit` | false | Whether the agent may run `git commit`. Leave off — the caller owns version control. |
| `verify_build` | true | After the agent finishes, the job runner builds the working_dir itself and attaches `build_verification` to the result. |
| `verify_tests` | false | After a successful build verification, also run `dotnet test` and attach `test_verification`. |
| `think` | false | Enable model reasoning for this task. Costs the backend server's reasoning budget (whatever that server enforces - check its config; a server without a budget is uncapped) and adds up to that many tokens per iteration. Leave off for mechanical jobs; turn on for jobs that rearrange existing behaviour or need consequence reasoning. Muse-Glimmer-1.5 has no off switch: with `think` off its requests carry effort `low`, and the `[MODEL]` line says so. |
| `reasoning_effort` | *(none)* | The effort word while thinking is on: `low`, `medium`, `high` or `xhigh` (case-insensitive). Omit it and NO effort is sent - the request carries `enable_thinking` only, so the model runs at its OWN default - unless devmind.json names one for you (see below). Each model accepts a subset of the four words, and that is a property of its chat template that no endpoint reports: Qwen4-35B-A3B accepts `low`/`high`/`xhigh` and refuses `medium`; Swift (Qwen3.8 Flash-Next) accepts all four and sends `high` as `xhigh`; Muse-Glimmer-1.5 accepts all four as they are (default `xhigh`). An effort the model does not accept REFUSES the start, naming the model id and the words it accepts - nothing is remapped silently, and a word that came from devmind.json is refused *naming the key it came from*. Supplying it implies `think: true`; continuations inherit it. The transcript opens with one `[MODEL] <id> -> profile <name>; effort ...` line saying which profile the job runs as and which word is going on the wire. |

`devmind_task_start` health-probes the model server first and fails fast with a
clear message if it's down. The same probe reads the model id, and a model DevMind
does not know (no reasoning profile) refuses a `think` job rather than guessing its
effort rules - add the id to the profile table, or map it with devmind.json
`modelProfileAliases`, or start with `think: false`. With **no `backends` block** in
devmind.json, jobs run **one at a time across the whole machine** (single GPU — a
queue beats KV-cache thrash): every DevMind server process — one per
Claude conversation — shares one job slot. With `backends` configured, jobs on a
named backend run up to that backend's `slots` at once (see **Backends and slots**
below), still one job per git tree, and jobs on different backends run together.
Additional jobs queue with a reported position; a job waiting for another
conversation's job stays `queued`, and `devmind_task_status` shows what it is
waiting for (`waiting_for`: job id, pid, since). The stall timeout does not run
while a job waits, and a waiting job can be cancelled.
`devmind_task_list` also shows other conversations' jobs (`other_process: true`), and
`devmind_task_status` / `devmind_task_result` work on their ids (read-only).

**Backends and slots** live in `%APPDATA%\devmind\devmind.json`. A `backends`
block names model servers; `defaultBackend` names the one used when a start
omits `backend`:

```json
{
  "backends": {
    "007": { "endpoint": "http://127.0.0.1:8080/v1", "slots": 2 },
    "strata": { "endpoint": "http://127.0.0.1:8081/v1", "slots": 1 }
  },
  "defaultBackend": "007"
}
```

`slots` defaults to 1 and is capped at 16; keep it no higher than the server's
own slot count (its `-np`) — that is advice, not enforced; DevMind accepts
any value up to 16. Up to `slots` jobs run at once on that backend, in
queue order, and each job's requests carry `id_slot` **only when `slots > 1`**
so its prompt cache stays on its own slot. Only one job edits a git tree at a
time — worktrees count as separate trees — and jobs on different backends run
together. With `backends` set, a start without `backend` is refused when
`defaultBackend` is missing or names an unknown backend. With no `backends`
block, jobs use the implicit `default` backend on `DEVMIND_ENDPOINT` and run one
at a time, as before.

**Effort defaults** live in `%APPDATA%\devmind\devmind.json`. A job that names no
`reasoning_effort` takes them in this order: a `reasoningEffortByModel` entry for **that
model**, then the global `reasoningEffort`, then nothing - so the model runs at its own
default. One global word cannot fit two templates (`medium` is what
`swift-1.5-iq3_xxs` wants and what `qwen4-35b-a3b-ultra` refuses), which is what the
per-model map is for - give the one server that wants a lighter effort its word without
changing every other model:

`{ "reasoningEffortByModel": { "swift-1.5-iq3_xxs": "medium" } }`

An explicit `reasoning_effort` on the call beats both. When an id was mapped through
`modelProfileAliases`, the entry is looked up under the id the server reported first and
then under the row it maps onto, so one entry keyed on a row covers every alias pointing
at it. Keys and values are trimmed and matched case-insensitively; a word outside
`low`/`medium`/`high`/`xhigh` is warned about on stderr and that entry ignored. A word the
model's profile refuses is refused at job start **naming the key it came from** - "omit
`reasoning_effort`" would not help while the file keeps supplying it - and the
transcript's `[MODEL]` line says the same: `; effort medium (devmind.json
reasoningEffortByModel)`.

### Following a task

- `devmind_task_status(job_id)` — `queued (position N)` / `running` / `done` /
  `failed` / `cancelled`, plus a tail of the live transcript. A job that hit
  its depth cap or failed build verification reports **`stopped_incomplete`**
  — meaning the work is not trustworthy as-is.
- `devmind_task_list()` — all jobs the server currently knows about.
- `devmind_task_cancel(job_id)` — cancel a queued or running job.

### Getting the result

`devmind_task_result(job_id)` returns the structured result: the agent's final
answer, the **action journal** (every file created/patched/deleted/renamed,
every shell command and exit code, build/test invocations and outcomes),
iteration/elapsed counts, and the `build_verification` /`test_verification`
blocks when enabled.

The result also reports how resilient the run was: `request_retries` counts
model requests that failed before any output arrived and were sent again
(no response at all, or a 502/503/504; at most twice, after 1 s and 3 s).
The client's own header timeout is not retried — a server that never sends
headers ends the job with "model request timed out". `replies_lost` counts replies cut
off mid-stream — the connection died, the stream ended with neither
`[DONE]` nor a `finish_reason`, or a chunk carried a non-null top-level
`error` (a server reporting a failure mid-stream, then `[DONE]`). A lost
reply is thrown away entirely and the job carries on; three in a row end
the turn with the error. Both sit next to `reply_length_cutoffs`.

**Review the action journal and diffs like a junior developer's PR** before
building on the changes. Trust the attached `build_verification` rather than
re-running builds yourself.

### Continuing a task

`devmind_task_continue(job_id, prompt?)` resumes a *finished* task's
conversation — the agent keeps its full context, so a bare "continue" picks up
exactly where it stopped. Use it when a task hit its iteration cap, or to send
follow-ups ("now also fix the failing test"). It returns a **new** `job_id`;
a conversation is a chain, so always continue its **newest** job_id.
Conversations expire after ~60 minutes idle — after that, start a fresh task
with a continuation brief.

### Ground rules while a task runs

- Don't edit files under the `working_dir` while a job is running.
- Treat DevMind-changed files as externally modified: re-read them after the
  job reports `done`.

---

## Restricting the exposed tools (`--tools`)

When another program starts its own copy of the DevMind MCP server, it can limit
which tools that copy exposes with a repeatable `--tools` option:

```
DevMind.McpServer --dir C:\work\myrepo --tools web_search,web_fetch,read_file
```

- Names are the MCP tool names exactly as declared (case-sensitive). Whitespace
  around a name is ignored and empty entries (`a,,b`) are dropped.
- The flag is repeatable: `--tools a,b --tools c` means `a`, `b`, `c`.
- With `--tools`, `tools/list` returns only the named tools, and a call to any
  other tool fails as an unknown tool — it never runs.
- Without `--tools` the server exposes every tool, exactly as before.
- An unknown name — or `--tools` given with no names at all — refuses to start:
  one line on stderr naming the unknown name(s) and listing the valid names,
  then a non-zero exit code. Example:

```
[McpServer] Error: --tools name(s) not declared by this server: 'we_search'. Valid names: append_file, attach_image, clip_read, clip_write, create_file, ...
```

This is the supported way to hand a local chat server (or any other launcher) a
small, safe subset of the tool set — e.g. `--tools web_search,web_fetch,read_file`
for read-only web lookup plus file reading, with no shell, write, or task tools.

---

## Granular tools

These operate directly and return immediately. Highlights by category:

**Files** — `read_file` (large files return an outline first; also accepts
`git log` / `git diff` as the filename for git operations), `list_files`,
`create_file`, `write_file`, `append_file`, `patch_file` (batched find/replace
edits), `delete_file`, `rename_file`, `diff_file`, `open_file`.

**Search** — `grep_file` (one file), `find_in_files` (across files by glob;
case-insensitive substring with `|` alternatives — not full regex).

**Code navigation (LSP)** — `find_symbol`, `go_to_definition`,
`find_references`, `hover`, `get_diagnostics`.

**Shell & build** — `run_shell` (PowerShell; use `background=true` for anything
over ~45 s and poll `shell_job_status`), `elevated_shell`, `run_build`,
`run_tests`, `git_commit`.

**Memory** — `save_memory`, `recall_memory`, `search_memory`,
`list_memory_topics` — DevMind's persistent knowledge store for the codebase.

**Documents & data** — `library_add` / `library_list` / `library_query`
(vector-store RAG over ingested documents), `query_db`, `attach_image`.

**Microsoft Learn (built in — nothing to deploy)** — `learn_search`
(authoritative learn.microsoft.com docs search), `learn_fetch` (a specific
Learn page as clean markdown), `learn_code_search` (official code samples,
returned with language, source link, and fenced snippet). These call
Microsoft's hosted Learn MCP server directly (`https://learn.microsoft.com/api/mcp`,
override with `DEVMIND_LEARN_URL`) — no local service, no API key. The tool
descriptions steer the model to prefer them over `web_search` for .NET, C#,
Azure, and SQL Server API questions. The same three tools are in the agentic
tool catalog, so the TUI and delegated headless tasks use them too.

**Network & misc** — `web_search`, `web_fetch`, `http_request`, `ssh_exec`,
`clip_read` / `clip_write` (clipboard).

Notes that save you grief:

- File paths resolve against the session working directory, and writes are
  containment-checked — the tools won't reach outside it.
- Shell output is capped (~1000 lines / 50 KB); ask for less, or write output
  to a file and read it in slices.
- `run_shell` runs PowerShell: chain commands with `;`, not `&&`.

---

## Working headless from the Claude desktop app

Once registered with the desktop app (see the Installation Guide), the devmind
tools are available in your Claude sessions — including Cowork sessions running
in the cloud, which reach your machine through the app. A practical pattern:

1. You describe the change you want, from wherever you are.
2. Claude scopes it, then calls `devmind_task_start` with a junior-dev brief
   and an absolute `working_dir` under your repos.
3. Claude polls `devmind_task_status`, reviews the action journal in
   `devmind_task_result`, and reports back with the build verification.

Your GPU does the mechanical work; the API tokens go only to planning and
review. The desktop app must be running and online for the bridge to work.

---

*DevMind is a product of iOnline Consulting LLC.*
