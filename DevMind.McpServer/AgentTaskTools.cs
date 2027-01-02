// File: AgentTaskTools.cs  v1.2
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The devmind_task_* MCP tools: delegate whole coding tasks to DevMind's headless
// agent on the local model (see DevMind_HeadlessAgent_MCP_DesignSpec.md). Job
// pattern (start/status/result/cancel) because an agentic turn runs minutes —
// far past MCP tool-call timeouts. These tools deliberately BYPASS McpServices'
// FIFO dispatcher: they only touch the AgentJobManager (own locking) and must
// stay responsive while a task runs.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Server;

namespace DevMind.McpServer
{
    [McpServerToolType]
    internal sealed class AgentTaskTools
    {
        private readonly AgentJobManager _jobs;

        /// <summary>Default stall window for timeout_minutes (H-37).</summary>
        internal const int DefaultStallMinutes = 10;

        /// <summary>timeout_minutes, shared by devmind_task_start and devmind_task_continue.
        /// The parameter name predates H-37: it is now a STALL window, not a wall-clock limit.</summary>
        /// <summary>carry_cutoff_reasoning on devmind_task_start (H-71).</summary>
        internal const string CarryCutoffReasoningDescription =
            "When the backend's thinking budget cuts the model's reasoning off mid-thought (detected by the " +
            "cut-off text in its reasoning; devmind.json reasoningCutoffMarkers), send the NEXT request a " +
            "one-shot harness note quoting the last ~600 characters of that reasoning and telling the agent to " +
            "decide it or settle it with a quick experiment, and to record the decision in its scratchpad " +
            "(default true). The note is never stored in the conversation; on the third cut-off in a row it " +
            "tells the agent to stop deliberating and run an experiment. Each note is journaled as kind " +
            "harness_note; devmind_task_result reports think_budget_cutoffs (counted even when this is false), " +
            "reasoning_carry_notes and reasoning_carry_escalations. No effect when thinking is off. " +
            "Continuations inherit this setting.";

        internal const string TimeoutMinutesDescription =
            "Stall timeout in minutes (default 10, range 1-240). The job is cancelled only when the agent has made " +
            "NO progress for this long - no streamed model output, no tool call starting or returning, no shell " +
            "output line, no completed iteration. A shell or test command that is still inside its own timeout " +
            "counts as progress. There is no wall-clock limit: a job that keeps progressing runs until it finishes " +
            "or hits max_depth, however long that takes. The harness's own test baseline before the agent and " +
            "build/test verification after it are not counted (they have their own timeouts). A stalled job reports error \"stalled: no progress for N min " +
            "(last progress: <what> at <time>)\".";

        private static readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            // JavaScriptEncoder.Default escapes the HTML-sensitive set (+ > < ' ` &) as \uXXXX.
            // These payloads carry unified diffs, code and shell output to an MCP client, never
            // HTML, and escaped '+' markers make diffs in transcript_tail unreadable. The relaxed
            // encoder still escapes everything JSON requires (quotes, backslash, control chars).
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public AgentTaskTools(AgentJobManager jobs) => _jobs = jobs;

        // Agentic depth cap accepted by the devmind_task_* tools. The ceiling is kept equal
        // to the TUI's /depth-cap ceiling (DevMind.TUI/SlashCommand.cs) because both paths set
        // the SAME engine option: a lower ceiling here silently gave a delegated job a smaller
        // budget than the operator could set interactively.
        internal const int MaxDepthFloor   = 1;
        internal const int MaxDepthCeiling = 300;
        internal const int MaxDepthDefault = 40;

        /// <summary>Resolved backend for one job start: name, endpoint, apiKey.</summary>
        internal sealed class ResolvedBackend
        {
            public string Name { get; init; } = "default";
            public string Endpoint { get; init; } = "";
            public string ApiKey { get; init; } = "";
        }

        /// <summary>
        /// Resolves devmind_task_start's <c>backend</c> against the config read at this
        /// start. No "backends" (or empty) = today's behaviour exactly: the implicit
        /// "default" backend on <c>DEVMIND_ENDPOINT</c> (or the http://127.0.0.1:8080/v1
        /// fallback), <c>DEVMIND_API_KEY</c> — and a <c>backend</c> argument is refused
        /// ("no backends configured"). With "backends" present: an argument must name
        /// one (case-insensitive); without one, <c>defaultBackend</c> must name one —
        /// missing/unknown refuses, listing the configured names. A "backends" block with
        /// entries but none usable (no endpoint) refuses too, listing the skipped names —
        /// never a silent fall back to the legacy endpoint. Pure, for tests.
        /// </summary>
        internal static ResolvedBackend? ResolveBackend(string? requested, DevMind.TuiConfig config, out string? error)
        {
            error = null;
            bool hasBackends = config?.Backends is { Count: > 0 };
            if (!hasBackends && config?.BackendsRaw is { Count: > 0 } raw)
            {
                // A declared block whose entries were all dropped is a broken config, not
                // "no backends": falling back to DEVMIND_ENDPOINT would hide the mistake.
                error = "devmind.json \"backends\" has no usable entries (each needs an \"endpoint\") — skipped: " +
                        string.Join(", ", raw.Select(p => p.Key.Trim())) + ".";
                return null;
            }
            if (!hasBackends)
            {
                if (!string.IsNullOrWhiteSpace(requested))
                {
                    error = $"backend '{requested}' — no backends configured in devmind.json.";
                    return null;
                }
                string? endpoint = Environment.GetEnvironmentVariable("DEVMIND_ENDPOINT")?.Trim();
                return new ResolvedBackend
                {
                    Name = "default",
                    Endpoint = string.IsNullOrEmpty(endpoint) ? "http://127.0.0.1:8080/v1" : endpoint,
                    ApiKey = Environment.GetEnvironmentVariable("DEVMIND_API_KEY") ?? "",
                };
            }

            string names = string.Join(", ", config!.Backends.Keys);
            if (!string.IsNullOrWhiteSpace(requested))
            {
                if (config.Backends.TryGetValue(requested.Trim(), out var cfg)
                    && !string.IsNullOrWhiteSpace(cfg.Endpoint))
                    return new ResolvedBackend
                    {
                        Name = cfgName(config.Backends, requested.Trim()),
                        Endpoint = cfg.Endpoint,
                        ApiKey = string.IsNullOrWhiteSpace(cfg.ApiKey)
                            ? Environment.GetEnvironmentVariable("DEVMIND_API_KEY") ?? "" : cfg.ApiKey,
                    };
                error = $"backend '{requested}' is not configured — configured backends: {names}.";
                return null;
            }
            if (!string.IsNullOrWhiteSpace(config.DefaultBackend)
                && config.Backends.TryGetValue(config.DefaultBackend.Trim(), out var def)
                && !string.IsNullOrWhiteSpace(def.Endpoint))
                return new ResolvedBackend
                {
                    Name = cfgName(config.Backends, config.DefaultBackend.Trim()),
                    Endpoint = def.Endpoint,
                    ApiKey = string.IsNullOrWhiteSpace(def.ApiKey)
                        ? Environment.GetEnvironmentVariable("DEVMIND_API_KEY") ?? "" : def.ApiKey,
                };
            error = string.IsNullOrWhiteSpace(config.DefaultBackend)
                ? $"no backend given and \"defaultBackend\" is not set in devmind.json — configured backends: {names}. Pass backend explicitly."
                : $"\"defaultBackend\" '{config.DefaultBackend}' is not a configured backend — configured backends: {names}.";
            return null;
        }

        /// <summary>The configured key's spelling (case-insensitive lookup, canonical case out).</summary>
        private static string cfgName(Dictionary<string, DevMind.BackendConfig> backends, string key)
        {
            foreach (string k in backends.Keys)
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return k;
            return key;
        }

        /// <summary>Name-presence check for devmind_task_continue against a FRESH config
        /// read. A continued job always runs on the endpoint + apiKey it STARTED on
        /// (parent.BackendEndpoint / parent.BackendApiKey) — the conversation belongs
        /// to that server and model — so this check never returns endpoint/apiKey and
        /// the continue's health probe targets the stored endpoint, not a fresh
        /// config value. Only the NAME is re-checked: when "backends" is present, a
        /// named backend that has been removed is refused, naming it. The implicit
        /// "default" backend (jobs started with no backends block) is exempt: it
        /// ALWAYS continues on its stored endpoint, even after a "backends" block
        /// is added — even if a backend literally named "default" is now defined,
        /// the stored endpoint still wins. A NAMED backend must still be a usable
        /// entry (one with an endpoint): an entry that was removed, blanked, or a
        /// "backends" block that was deleted or has no usable entries all refuse,
        /// naming the backend. Returns true when the continue may proceed; false
        /// with an error naming the backend.</summary>
        internal static bool ResolveInheritedBackend(string backend, DevMind.TuiConfig config, out string? error)
        {
            error = null;
            if (string.Equals(backend, "default", StringComparison.OrdinalIgnoreCase))
                return true;
            if (config?.Backends != null && config.Backends.TryGetValue(backend, out var cfg)
                && !string.IsNullOrWhiteSpace(cfg.Endpoint))
                return true;
            bool stillListed = config?.BackendsRaw != null
                && config.BackendsRaw.Any(kv => string.Equals(kv.Key.Trim(), backend, StringComparison.OrdinalIgnoreCase));
            string configured = config?.Backends is { Count: > 0 }
                ? string.Join(", ", config.Backends.Keys) : "(none)";
            error = (stillListed
                    ? $"backend '{backend}' is no longer usable in devmind.json \"backends\" (it needs an \"endpoint\")"
                    : $"backend '{backend}' was removed from devmind.json \"backends\"")
                + $" — configured backends: {configured}. Start a fresh task on a configured backend.";
            return false;
        }

        /// <summary>
        /// Resolves a caller-supplied <c>max_depth</c> into the supported range. Out-of-range
        /// values are CLAMPED, never rejected — a caller that has always passed 500 must keep
        /// working — but the clamp is reported back through <paramref name="notice"/> so the
        /// caller is told it got a different iteration budget than it asked for instead of
        /// discovering it only when the job stops early.
        /// </summary>
        /// <param name="requested">The caller's value, or null for the default.</param>
        /// <param name="notice">A human-readable description of the clamp, or null when the
        /// requested value was already in range.</param>
        internal static int ClampMaxDepth(int? requested, out string? notice)
        {
            int asked   = requested ?? MaxDepthDefault;
            int clamped = Math.Clamp(asked, MaxDepthFloor, MaxDepthCeiling);
            notice = clamped == asked
                ? null
                : $"max_depth {asked} is outside the supported range {MaxDepthFloor}-{MaxDepthCeiling} — using {clamped}.";
            return clamped;
        }

        /// <summary>
        /// True when the directory looks like a folder that CONTAINS repositories rather
        /// than being one: it has no .git of its own, but at least one immediate child does.
        /// An agent rooted there has no project to build, no solution to search, and every
        /// relative path it writes resolves against a tree that holds none of its work.
        /// <para>
        /// .git is the marker because it is language-agnostic. Keying on *.sln would refuse
        /// a Python or TypeScript repository rooted the same way, which is worse than the
        /// mistake it prevents. Worktrees and submodules carry .git as a FILE, so both forms
        /// count.
        /// </para>
        /// <para>
        /// Unreadable directories return false. This is a convenience guard against a
        /// mistyped working_dir, not a security boundary — the write-root policy is that —
        /// so when it cannot tell, it lets the job proceed rather than blocking real work.
        /// </para>
        /// </summary>
        internal static bool LooksLikeRepositoryContainer(string dir)
            => WorkspaceRootResolver.LooksLikeRepositoryContainer(dir);

        [McpServerTool(Name = "devmind_task_start")]
        [Description(
            "Delegate a whole coding task to DevMind's local agent (runs on a local GPU model at zero " +
            "API cost). The agent works autonomously inside working_dir: it reads files, edits, runs " +
            "shell/build/test commands, and iterates until done. Returns a job_id immediately — poll " +
            "devmind_task_status, then fetch devmind_task_result. Jobs on a named backend run up to the backend's " +
            "\"slots\" count at once (across every DevMind server process); the implicit \"default\" backend " +
            "runs one at a time machine-wide. Two jobs on the same working tree never run together. A job " +
            "waiting stays queued and devmind_task_status shows waiting_for. Write the " +
            "prompt like a task brief for a junior developer: include the goal, relevant file paths, " +
            "and how to verify success. Do not edit files under working_dir while the job runs. " +
            "Estimate max_depth to the task size (verify ~25, single-file feature ~40, cross-cutting " +
            "~60; default 40) — hitting the cap is cheap to recover: devmind_task_continue resumes " +
            "the conversation where it stopped, and the result reports state stopped_incomplete " +
            "when the cap or a failed build verification means the work is not trustworthy as-is. " +
            "timeout_minutes is a STALL timeout (default 10: cancelled only after that long with no " +
            "progress), not a wall-clock limit - a job that keeps progressing is never killed for taking long. " +
            "mcp_servers gives the agent tools from external MCP servers configured in devmind.json " +
            "(named mcp__<server>__<tool>); the result's \"mcp\" section says which started. " +
            "backend names a model server from devmind.json \"backends\" (e.g. \"007\" or \"strata\"); " +
            "omit it to use \"defaultBackend\" when backends are configured, or the implicit \"default\" " +
            "backend (DEVMIND_ENDPOINT) when they are not. The response echoes the resolved backend and endpoint.")]
        public async Task<string> TaskStart(
            [Description("The task brief: goal, relevant files, constraints, and how to verify success.")] string prompt,
            [Description("Absolute path of the directory the agent operates in (its sandbox).")] string working_dir,
            [Description("Max agentic iterations before the agent must stop (default 40, range 1-300). Out-of-range values are clamped into the range and the clamp is reported back as max_depth_notice.")] int? max_depth = null,
            [Description(TimeoutMinutesDescription)] int? timeout_minutes = null,
            [Description("Allow the agent to run git commit (default false — the caller owns version control).")] bool? allow_commit = null,
            [Description("After the agent finishes, the job runner builds the working_dir itself and attaches build_verification to the result (default true).")] bool? verify_build = null,
            [Description("After a successful build verification, also run `dotnet test` in working_dir and attach test_verification (default false — tests can be slow). test_verification reports the after-run's success, exit code and harness-measured total. The before->after delta (baseline_total, delta) exists ONLY when test_baseline is \"before-run\" (the default) — with test_baseline \"off\" there is no before-count, so delta and baseline_total are null by definition; they are also null when the suite's output has no parseable test summary line. failed_tests lists the after-run's failed tests by fully-qualified name (first 25; empty when it passed); baseline_failed_tests lists the before-run's (null when there was no before-run, empty when it passed), so a test that was already red, or flaky, is named.")] bool? verify_tests = null,
            [Description("How the harness obtains the baseline test count for the structural delta (default \"before-run\": it runs the suite ONCE before the agent starts, so the result reports a real before->after delta the agent cannot misreport. \"off\": skip the before-run — for slow suites — and report only the after total. Only takes effect when verify_tests is on.")] string? test_baseline = null,
            [Description("Enable model reasoning (think blocks) for this task (default false). Thinking costs the backend server's reasoning budget (whatever that server enforces - check its config, since a server without a budget is uncapped) and adds up to that many tokens per iteration. Leave it off for mechanical jobs; turn it on for jobs that rearrange existing behaviour or need consequence reasoning. With no `reasoning_effort` (and no devmind.json \"reasoningEffortByModel\" entry for this model, nor a global \"reasoningEffort\" either) the request carries enable_thinking only, so the model runs at its OWN default. Each model accepts a subset of low|medium|high|xhigh - a start whose effort the model does not accept is refused, naming the model id and the words it does accept. Muse-Glimmer-1.5 has no off switch: with think off its requests carry effort \"low\", the least it can do. The transcript opens with one \"[MODEL] <id> -> profile <name>; effort ...\" line saying which profile the job runs as and which word is going on the wire. Continuations inherit this setting.")] bool? think = null,
            [Description("Reasoning effort while thinking is on: \"low\", \"medium\", \"high\" or \"xhigh\" (case-insensitive). Omit it to send NO effort at all: the request carries enable_thinking only and the model runs at its own default, which is what a new model should get. devmind.json can still name one for you, in this order: a \"reasoningEffortByModel\" entry for this model, then the global \"reasoningEffort\", then nothing - an explicit reasoning_effort beats both, and a word that came from the file is refused NAMING THAT KEY (\"omit reasoning_effort\" cannot help when the file keeps supplying it). Which words a model accepts, and which word each sends on the wire, is a property of its chat template that no endpoint reports, and it lives in DevMind.Core's ModelProfiles table - \"high\" is xhigh on Swift (Qwen3.8 Flash-Next) and high on Qwen4-35B-A3B; Muse-Glimmer-1.5 accepts all four as they are (default xhigh). An effort the model's profile does not accept REFUSES the start, naming the model id and the words it accepts; nothing is remapped silently. Supplying it implies `think: true`. An unknown value rejects the start. The effective value is echoed as reasoning_effort in this response and in devmind_task_result (null when thinking is off, or when no effort is sent); the word actually sent is in the transcript's \"[MODEL]\" line. Continuations inherit it.")] string? reasoning_effort = null,
            [Description("Stream the model's think blocks into the job's transcript as it reasons. Omitted = the DEVMIND_TASK_SHOW_THINKING environment variable applies (legacy fallback: off unless it is set); explicit true or false takes precedence over the environment variable. DISPLAY only — think blocks are only streamed when `think` is also on, and showing them adds per-iteration overhead. When true it implies `think: true` — asking to see reasoning that is never generated would be a silent no-op, so this turns generation on instead. Continuations inherit this setting, including an inherited omission.")] bool? show_thinking = null,
            [Description("Restrict the agent to no execution (default false): it may still build (dotnet build / run_build) for compile verification, but running executables, `dotnet run`/`dotnet exec`, the test suite (run_tests / dotnet test), and debug launch/attach are blocked at the harness. This is NOT a sandbox — it blocks a named set of execution invocations, not every conceivable way to start a process; use it to stop an agent from launching (or re-launching) something that hangs or spawns runaway children, not as a security boundary. Continuations inherit this setting.")] bool? no_execute = null,
            [Description("External MCP servers to give this agent, by their names under \"mcpServers\" in %APPDATA%\\devmind\\devmind.json (e.g. [\"comfy\"]). Omit for none — the default, with no change in behaviour. An unknown name rejects the start with the list of configured names. Each server is started before the agent's first request (60 s limit per server); one that fails to start does not fail the job — the agent runs without it, and devmind_task_result's \"mcp\" section reports requested / started / failed (with reason) / calls. The server's tools appear as mcp__<server>__<tool>, subject to its \"tools\" allowlist; its \"autoStart\" setting is ignored here. Servers stop when the job ends. Continuations inherit this list and start the servers again.")] string[]? mcp_servers = null,
            [Description("Let the harness turn thinking on by itself when the same test(s) fail three runs in a row (default true). It sends no explicit effort, so the model runs at its own default, and goes off again when the tests pass or after 15 iterations; each switch is journaled as kind \"harness_note\", and devmind_task_result reports auto_think_escalations and auto_think_iterations. Has no effect when `think` is on. false = never. Continuations inherit this setting.")] bool? auto_think = null,
            [Description("When the job reaches max_depth while still converging (a failure resolved, or a green build/test after a change, at least 3 changes in the last 30 iterations, no repeating failure, context below the guard limit), raise its cap in place instead of stopping: same conversation, no context reset, no finish-up directive at the old cap (default true). Each extension adds max_depth/2 (at least 10) and may take the cap past 300. devmind_task_status shows effective_max_depth and depth_extensions_used; devmind_task_result lists depth_extensions. A caller override steer resets the convergence window (progress before the redirect no longer counts) but leaves extension on. false = a fixed cap. Continuations inherit this setting.")] bool? auto_extend = null,
            [Description("Most auto-extensions per job turn (default 2, range 0-10). Continuations inherit this setting.")] int? max_extensions = null,
            [Description(CarryCutoffReasoningDescription)] bool? carry_cutoff_reasoning = null,
            [Description("Named model backend from devmind.json \"backends\" (case-insensitive, e.g. \"007\" or \"strata\"). Omit to use \"defaultBackend\" when backends are configured; with no \"backends\" block the job uses the implicit \"default\" backend (DEVMIND_ENDPOINT). An unknown name refuses the start, listing the configured names; with no backends configured, any backend argument refuses. The chosen backend's model id drives the reasoning-profile resolution and its endpoint/apiKey drive the job's requests. The resolved backend and endpoint are echoed in this response and in devmind_task_status / devmind_task_result / devmind_task_list. Continuations inherit the parent job's backend (no override).")] string? backend = null,
            CancellationToken cancellationToken = default)
        {
            return await TracedAsync("devmind_task_start", null, async () =>
            {
                if (string.IsNullOrWhiteSpace(prompt))
                    return Err("prompt is required.");
                if (string.IsNullOrWhiteSpace(working_dir) || !Path.IsPathRooted(working_dir))
                    return Err("working_dir must be an absolute path.");
                if (!Directory.Exists(working_dir))
                    return Err($"working_dir does not exist: {working_dir}");
                if (LooksLikeRepositoryContainer(working_dir))
                    return Err(
                        $"working_dir looks like a folder that contains repositories, not a repository: {working_dir}. " +
                        "An agent rooted here has no project to build and no solution to search, and its relative paths " +
                        "resolve against a tree holding none of its work. Pass the specific repository instead.");
                string baseline = string.IsNullOrWhiteSpace(test_baseline) ? "before-run" : test_baseline;
                if (baseline != "before-run" && baseline != "off")
                    return Err($"test_baseline must be \"before-run\" or \"off\" (got \"{test_baseline}\").");

                // H-84: thinking is decided first - it decides whether the model's reasoning
                // profile has to exist at all. A think:false job sends enable_thinking only, so it
                // runs on an unknown model with a warning in the transcript instead of a refusal.
                bool thinking = (think ?? false) || show_thinking == true
                    || !string.IsNullOrWhiteSpace(reasoning_effort);

                // devmind.json is read ONCE per start and passed down: the effort default, the
                // profile aliases, the wire-word mapping and the backend all read it, and a
                // start used to load the file up to three times (review job-50).
                DevMind.TuiConfig config = DevMind.TuiConfig.Load();

                ResolvedBackend? resolvedBackend = ResolveBackend(backend, config, out string? backendError);
                if (resolvedBackend == null)
                    return Err(backendError!);

                string? effortError = ResolveReasoningEffort(
                    reasoning_effort, config, out string? effort, out string? effortSource);
                if (effortError != null)
                    return Err(effortError);

                // Resolved now, not when the job runs: a typo is the caller's to fix, while they are
                // still here. Reads devmind.json only — nothing starts until the job does.
                IReadOnlyList<McpServerConfig> mcpServers = Array.Empty<McpServerConfig>();
                if (mcp_servers is { Length: > 0 })
                {
                    var resolved = AgentJobManager.ResolveMcpServers(
                        mcp_servers, McpServerConfig.Load(msg => Console.Error.WriteLine($"[McpServer] Warning: {msg}")),
                        out string? mcpError);
                    if (resolved == null)
                        return Err(mcpError!);
                    mcpServers = resolved;
                }

                // Fail fast when the model server is down — better than a queued job that
                // dies minutes later. The same probe reads the model id (H-84) - the key the
                // reasoning-profile table is looked up by - so no second probe is added. It
                // probes the CHOSEN backend's endpoint, so the profile lookup runs against
                // that backend's model id.
                (string? health, string? modelId) = await ProbeModelServerAsync(
                    resolvedBackend.Endpoint, resolvedBackend.Name, resolvedBackend.ApiKey, cancellationToken).ConfigureAwait(false);
                if (health != null)
                    return Err(health);

                // H-84: the model's row decides whether this start is allowed, and which word goes
                // on the wire. An unaccepted effort, or thinking on a model with no row, is refused
                // here - while the caller is still waiting - and never remapped silently. The
                // per-model devmind.json default is finished here too: the model id is only known
                // after the probe, and an explicit reasoning_effort beats every config default.
                string? profileError = ResolveReasoningProfile(
                    modelId, effort, effortSource, thinking, config,
                    out string? modelLine, out string? jobEffort, backend: resolvedBackend.Name);
                if (profileError != null)
                    return Err(profileError);

                int maxDepth = ClampMaxDepth(max_depth, out string? depthNotice);

                var job = _jobs.Start(
                    prompt, working_dir,
                    maxDepth: maxDepth,
                    timeoutMinutes: Math.Clamp(timeout_minutes ?? DefaultStallMinutes, 1, 240),
                    allowCommit: allow_commit ?? false,
                    verifyBuild: verify_build ?? true,
                    // show_thinking and reasoning_effort each imply think (folded into `thinking`
                    // above): asking to see, or to tune, reasoning that is never generated would be
                    // a silent no-op.
                    think: thinking,
                    verifyTests: verify_tests ?? false,
                    noExecute: no_execute ?? false,
                    runTestBaseline: baseline != "off",
                    showThinking: show_thinking,
                    mcpServers: mcpServers,
                    reasoningEffort: jobEffort,
                    serverModelId: modelId,
                    modelLine: modelLine,
                    config: config,
                    autoThink: auto_think ?? true,
                    autoExtend: auto_extend ?? true,
                    maxExtensions: Math.Clamp(max_extensions ?? 2, 0, 10),
                    carryCutoffReasoning: carry_cutoff_reasoning ?? true,
                    backend: resolvedBackend.Name,
                    backendEndpoint: resolvedBackend.Endpoint,
                    backendApiKey: resolvedBackend.ApiKey,
                    backendSlots: AgentJobManager.SlotsForBackend(resolvedBackend.Name, config));

                const string startHint =
                    "Poll devmind_task_status with this job_id; fetch devmind_task_result when done.";

                return JsonSerializer.Serialize(depthNotice == null
                    ? (object)new
                    {
                job_id = job.Id,
                state = "queued",
                queue_position = _jobs.QueuePosition(job),
                backend = job.Backend,
                slot = job.SlotIndex,
                endpoint = job.BackendEndpoint,
                max_depth = maxDepth,
                reasoning_effort = job.ReasoningEffort,
                hint = startHint,
                    }
                    : new
                    {
                        job_id = job.Id,
                        state = "queued",
                        queue_position = _jobs.QueuePosition(job),
                        backend = job.Backend,
                        slot = job.SlotIndex,
                        endpoint = job.BackendEndpoint,
                        max_depth = maxDepth,
                        reasoning_effort = job.ReasoningEffort,
                        max_depth_notice = depthNotice,
                        hint = startHint,
                    }, JsonOpts);
            }).ConfigureAwait(false);
        }

        [McpServerTool(Name = "devmind_task_continue")]
        [Description(
            "Resume a FINISHED DevMind task's conversation — the agent keeps its full context " +
            "(everything it read, did, and concluded), so a bare 'continue' picks up exactly " +
            "where it left off. Use this when a task hit its iteration cap, or to send follow-up " +
            "instructions ('now also fix the failing test'). Returns a NEW job_id to poll. " +
            "A conversation is a chain: always continue its NEWEST job_id. Conversations expire " +
            "after ~60 minutes idle — after that, start a fresh task with a continuation brief. " +
            "timeout_minutes is a STALL timeout (default 10: cancelled only after that long with no " +
            "progress), not a wall-clock limit - a continuation that keeps progressing is never killed for taking long. " +
            "The continuation inherits the parent job's backend (no override in this version); if that backend has " +
            "been removed from devmind.json \"backends\", the continue is refused, naming the missing backend.")]
        public async Task<string> TaskContinue(
            [Description("The job_id of the finished task to resume (the newest in its chain).")] string job_id,
            [Description("Instruction for the resumed agent. Default: 'Continue the task from where you left off.'")] string? prompt = null,
            [Description("Max agentic iterations for this continuation (default 40, range 1-300). Out-of-range values are clamped into the range and the clamp is reported back as max_depth_notice.")] int? max_depth = null,
            [Description(TimeoutMinutesDescription)] int? timeout_minutes = null,
            [Description("Run build verification after this turn (default true). Note: post-turn build verification by the job runner is independent of no_execute and unaffected by it.")] bool? verify_build = null,
            [Description("After a successful build verification, also run `dotnet test` and attach test_verification (default false). Reports the after-run's success, exit code and harness-measured total; baseline_total and delta exist ONLY when test_baseline is \"before-run\" — with \"off\" there is no before-count and both are null by definition.")]
            bool? verify_tests = null,
            [Description("Baseline mode for the structural test delta (default \"before-run\": the harness runs the suite ONCE before this continuation's agent starts. \"off\": skip the before-run and report only the after total. Only takes effect when verify_tests is on.")] string? test_baseline = null,
            [Description("Restrict this continuation to no execution (default: inherit the parent task's setting). When inherited or set, running executables, the test suite, and debug launch/attach are blocked at the harness; builds stay allowed. Cannot be used to relax a parent's restriction — start a fresh task for that.")] bool? no_execute = null,
            [Description("Stream the model's think blocks into the job's transcript as it reasons. Omitted = inherit the parent task's setting, including an inherited omission (the DEVMIND_TASK_SHOW_THINKING environment variable then applies, as for the parent). Explicit true or false takes precedence over the environment variable for this continuation. DISPLAY only — requires the parent's `think` (which the continuation also inherits) to have any effect. To turn reasoning on for the continuation, start a fresh task with `think` and `show_thinking` set.")] bool? show_thinking = null,
            [Description("Carry reasoning cut off by the thinking budget into the next request (see devmind_task_start carry_cutoff_reasoning). Omitted = inherit the parent task's setting.")] bool? carry_cutoff_reasoning = null,
            CancellationToken cancellationToken = default)
        {
            return await TracedAsync("devmind_task_continue", job_id, async () =>
            {
                string baseline = string.IsNullOrWhiteSpace(test_baseline) ? "before-run" : test_baseline;
                if (baseline != "before-run" && baseline != "off")
                    return Err($"test_baseline must be \"before-run\" or \"off\" (got \"{test_baseline}\").");

                // The parent's backend NAME is re-checked against a FRESH config read
                // (edits take effect without restarting the server): if it was removed
                // from "backends", the continue is refused naming the missing backend.
                // The endpoint + apiKey are NOT re-resolved — the continuation stays
                // on the endpoint + apiKey it STARTED on (parent.BackendEndpoint /
                // parent.BackendApiKey), so the health probe targets that stored
                // endpoint, and _jobs.Continue copies those stored values onto the
                // new job and the reused session. Legacy "default" jobs are exempt
                // from the name check (see ResolveInheritedBackend).
                var parent = _jobs.Get(job_id);
                if (parent == null)
                    return Err($"Unknown job_id: {job_id}.");
                if (!ResolveInheritedBackend(parent.Backend, DevMind.TuiConfig.Load(), out string? inheritedError))
                    return Err(inheritedError!);

                // H-84: reachability only. The continuation inherits the parent's model id, its
                // resolved effort and its [MODEL] line - the profile was validated when the task
                // started, and the conversation runs on the same server and the same model.
                // The probe targets the parent's STORED endpoint.
                (string? health, _) = await ProbeModelServerAsync(
                    parent.BackendEndpoint, parent.Backend, parent.BackendApiKey, cancellationToken, resolveModelId: false).ConfigureAwait(false);
                if (health != null)
                    return Err(health);

                int maxDepth = ClampMaxDepth(max_depth, out string? depthNotice);

                var job = _jobs.Continue(
                    job_id,
                    string.IsNullOrWhiteSpace(prompt) ? "Continue the task from where you left off." : prompt,
                    maxDepth: maxDepth,
                    timeoutMinutes: Math.Clamp(timeout_minutes ?? DefaultStallMinutes, 1, 240),
                    verifyBuild: verify_build ?? true,
                    out string error,
                    verifyTests: verify_tests ?? false,
                    noExecute: no_execute,
                    runTestBaseline: baseline != "off",
                    showThinking: show_thinking,
                    carryCutoffReasoning: carry_cutoff_reasoning);

                if (job == null)
                    return Err(error);

                const string continueHint =
                    "Poll devmind_task_status with the NEW job_id; the conversation context carried over.";

                return JsonSerializer.Serialize(depthNotice == null
                    ? (object)new
                    {
                        job_id = job.Id,
                        parent_job_id = job_id,
                        state = "queued",
                        queue_position = _jobs.QueuePosition(job),
                        backend = job.Backend,
                        slot = job.SlotIndex,
                        endpoint = job.BackendEndpoint,
                        max_depth = maxDepth,
                        hint = continueHint,
                    }
                    : new
                    {
                        job_id = job.Id,
                        parent_job_id = job_id,
                        state = "queued",
                        queue_position = _jobs.QueuePosition(job),
                        backend = job.Backend,
                        slot = job.SlotIndex,
                        endpoint = job.BackendEndpoint,
                        max_depth = maxDepth,
                        max_depth_notice = depthNotice,
                        hint = continueHint,
                    }, JsonOpts);
            }).ConfigureAwait(false);
        }

        [McpServerTool(Name = "devmind_task_status")]
        [Description(
            "Check a delegated DevMind task: state (queued/running/done/needs_input/stopped_incomplete/" +
            "failed/cancelled), backend and endpoint, elapsed time, queue position, and the live tail of the agent's transcript. " +
            "stopped_incomplete means the job finished but its work is NOT trustworthy as-is (hit " +
            "the iteration cap mid-task, thrashed on a repeating failure, ended on a narration-only reply " +
            "without calling task_done — ended_without_task_done, build/test verification " +
            "failed, or the harness's full rebuild reported warnings — build_warnings, with the count " +
            "and the first few warning lines, or three replies in a row were cut off for exceeding " +
            "the per-reply token limit — runaway_reply) — check incomplete_reasons and usually devmind_task_continue it. self_report_note " +
            "(null unless set) quotes the agent's INCOMPLETE: line when it did not stop the job because " +
            "the harness's own test run (verify_tests) passed — read it. " +
            "needs_input means " +
            "the agent paused with specific questions (in the result answer) — answer them via " +
            "devmind_task_continue. effective_max_depth is the cap in force (max_depth plus any " +
            "auto_extend extensions; depth_extensions_used counts them). A queued job that is waiting for the " +
            "job slot shows waiting_for: {reason (machine_slot_held | earlier_job_waiting | working_dir_busy), job_id, pid, " +
            "since, other_process, ahead}; the stall timeout does not run while it waits. A job id owned by ANOTHER " +
            "DevMind server process (another conversation) is answered read-only from its state file, with " +
            "other_process true and owner_pid; \"orphaned\" means its server exited before it finished. " +
            "Optional wait_seconds: when > 0, blocks until the job's state " +
            "CHANGES (e.g. running -> done/needs_input/failed) or that many seconds elapse, then " +
            "returns the same payload — a waiter gets the fresh state in one call instead of " +
            "re-polling. Omitted or 0 returns immediately (the default, unchanged); values above " +
            "55 are clamped to 55, not rejected. Use it in place of your own sleep-and-retry loop.")]
        public async Task<string> TaskStatus(
            [Description("The job_id returned by devmind_task_start.")] string job_id,
            [Description("Optional: seconds to wait for the job's state to change before returning " +
                        "(returns the moment it does; clamped to 55 (leaves headroom under a 60 s " +
                        "transport timeout)). Omitted or 0 = return " +
                        "immediately, as before.")] int? wait_seconds = null,
            CancellationToken cancellationToken = default)
        {
            var job = _jobs.Get(job_id);
            if (job != null)
            {
                // Optional blocking wait: poll ~1s (never busy-wait) and return the
                // moment the DISPLAY state changes — queued -> running is worth
                // waking on, as is done-with-questions -> needs_input. The payload
                // below recomputes DisplayState(job), so it reflects the fresh state.
                _ = await AgentJobManager.WaitForStateChangeAsync(
                    () => DisplayState(job), wait_seconds ?? 0, cancellationToken).ConfigureAwait(false);
            }
            if (job == null)
            {
                // H-74: another server process's job — answer from its state file. A running job
                // whose server died falls through to the H-03 server_restart path below.
                JobStateRecord? other = JobStateFiles.Read(job_id);
                if (other != null && other.IsOtherProcess && !(other.EffectiveState == "orphaned" && other.State == "running"))
                {
                    _ = await AgentJobManager.WaitForStateChangeAsync(
                        () => JobStateFiles.Read(job_id)?.EffectiveState ?? other.EffectiveState,
                        wait_seconds ?? 0, cancellationToken).ConfigureAwait(false);
                    return OtherProcessStatus(JobStateFiles.Read(job_id) ?? other);
                }

                var (diedMidRun, startedAt) = CheckStaleActiveMarker(job_id);
                // H-03: the sweep above turned a dead server's marker into a server_restart
                // sidecar — report the job from it, with the note that it died with the server.
                if (SidecarSaysServerRestart(job_id))
                    return TranscriptFallback(job_id);
                if (diedMidRun)
                    return Err(
                        $"Job {job_id} was RUNNING when its server process died or was killed" +
                        $"{(startedAt != null ? $" (started {startedAt} UTC)" : "")}. Its conversation and " +
                        "result are gone; at most a partial transcript survives — devmind_task_result " +
                        "will serve it. Re-delegate with a fresh brief.");
                return Err(
                    $"Unknown job_id: {job_id} — not in this server process. Finished jobs persist a " +
                    "result sidecar + transcript on disk: try devmind_task_result, or devmind_task_list.");
            }

            double? elapsed = job.StartedAtUtc.HasValue
                ? Math.Round(((job.EndedAtUtc ?? DateTime.UtcNow) - job.StartedAtUtc.Value).TotalSeconds, 0)
                : null;

            return JsonSerializer.Serialize(new
            {
                job_id = job.Id,
                state = DisplayState(job),
                backend = job.Backend,
                slot = job.SlotIndex,
                endpoint = job.BackendEndpoint,
                incomplete_reasons = job.IsIncomplete ? job.IncompleteReasons() : null,
                self_report_note = job.SelfReportNote,
                max_depth = job.MaxDepth,
                effective_max_depth = job.EffectiveMaxDepth,
                depth_extensions_used = job.DepthExtensionsUsed,
                queue_position = job.State == AgentJobState.Queued ? _jobs.QueuePosition(job) : (int?)null,
                waiting_for = job.State == AgentJobState.Queued ? job.WaitingFor?.Payload() : null,
                elapsed_seconds = elapsed,
                working_dir = job.WorkingDirectory,
                error = job.Error,
                transcript_tail = job.GetTail(),
            }, JsonOpts);
        }

        /// <summary>See <see cref="AgentJob.DisplayState"/>.</summary>
        private static string DisplayState(AgentJob job) => job.DisplayState;

        [McpServerTool(Name = "devmind_task_list")]
        [Description(
            "List DevMind delegated tasks: every job known to the running server (id, state, backend, " +
            "endpoint, prompt snippet, timings, whether its conversation can still be continued), the queued, running and " +
            "retained jobs of every OTHER DevMind server process on this machine (other_process true, " +
            "owner_pid; \"orphaned\" = its server exited before it finished), plus recent transcript " +
            "files on disk, which survive server restarts. Call this FIRST in a new conversation to " +
            "rediscover job ids from earlier work.")]
        public Task<string> TaskList(CancellationToken cancellationToken = default)
        {
            List<AgentJob> own = _jobs.List();
            var jobs = own.Select(j => (object)new
            {
                job_id = j.Id,
                state = DisplayState(j),
                backend = j.Backend,
                slot = j.SlotIndex,
                endpoint = j.BackendEndpoint,
                prompt_snippet = Snippet(j.Prompt, 120),
                working_dir = j.WorkingDirectory,
                queued_at_utc = j.QueuedAtUtc.ToString("yyyy-MM-dd HH:mm:ss"),
                ended_at_utc = j.EndedAtUtc?.ToString("yyyy-MM-dd HH:mm:ss"),
                parent_job_id = j.ParentJobId,
                continued_by = j.ContinuedByJobId,
                can_continue = j.Session != null && j.ContinuedByJobId == null
                    && j.State is AgentJobState.Done or AgentJobState.Failed or AgentJobState.Cancelled,
                waiting_for = j.State == AgentJobState.Queued ? j.WaitingFor?.Payload() : null,
            }).ToList();

            // H-74: jobs other server processes own, from their state files.
            List<JobStateRecord> others;
            try
            {
                var ownIds = new HashSet<string>(own.Select(j => j.Id), StringComparer.OrdinalIgnoreCase);
                others = JobStateFiles.OtherProcessJobs(ownIds);
            }
            catch { others = new List<JobStateRecord>(); }
            jobs.AddRange(others.Select(r => (object)new
            {
                job_id = r.JobId,
                state = r.EffectiveState,
                backend = r.Backend,
                slot = r.Slot,
                endpoint = r.Endpoint,
                prompt_snippet = r.PromptSnippet,
                working_dir = r.WorkingDir,
                queued_at_utc = r.QueuedUtc,
                started_at_utc = r.StartedUtc,
                ended_at_utc = r.EndedUtc,
                parent_job_id = r.ParentJobId,
                other_process = true,
                owner_pid = r.Pid,
                can_continue = false,
                waiting_for = r.State == "queued" && r.EffectiveState != "orphaned" ? r.WaitingFor : null,
            }));

            object[] transcripts;
            try
            {
                transcripts = new DirectoryInfo(AgentJobManager.TranscriptDir)
                    .GetFiles("job-*.log")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(15)
                    .Select(f => (object)new
                    {
                        file = f.FullName,
                        written_utc = f.LastWriteTimeUtc.ToString("yyyy-MM-dd HH:mm:ss"),
                        size_bytes = f.Length,
                    })
                    .ToArray();
            }
            catch { transcripts = Array.Empty<object>(); }

            return Task.FromResult(JsonSerializer.Serialize(new
            {
                jobs,
                note = (others.Count > 0
                    ? "Entries with other_process true belong to another DevMind server process (another " +
                      "conversation): read-only here — status and result work, steer/cancel/continue only from " +
                      "the conversation that started them. "
                    : "") + (own.Count == 0
                    ? "No jobs in this server process (it may have restarted — live job state is in-memory). " +
                      "Job ids are unique across restarts; pass an old id to devmind_task_result to recover " +
                      "its persisted result sidecar, or read a transcript file below with read_file."
                    : "Job ids are unique across restarts. Finished jobs persist a result sidecar + transcript " +
                      "on disk; live conversations still die with the process."),
                recent_transcripts = transcripts,
            }, JsonOpts));
        }

        [McpServerTool(Name = "devmind_task_result")]
        [Description(
            "Fetch the result of a finished DevMind task: the agent's final answer, the action " +
                "journal (every file changed, shell command run, build/test outcome — review it like a " +
             "junior developer's PR), the backend and endpoint it ran on, and the transcript file path. Token usage for the job's own " +
             "model requests: tokens_in_total (full prompt size, cached + new — what an API bill counts), " +
             "tokens_in_new (freshly processed only; null when the server gave no cached/new split, " +
             "partial sum with tokens_in_new_partial true when it did so for only some requests), " +
             "tokens_out (completion tokens). All null when the server reported no usage. " +
             "test_verification (when verify_tests ran) carries failed_tests — the after-run's failed tests " +
             "by fully-qualified name, first 25, empty when it passed — and baseline_failed_tests — the " +
             "harness's before-run's, null when there was no before-run, empty when it passed. " +
             "failed_tests_truncated / baseline_failed_tests_truncated count the names cut past the 25 " +
             "(0 when none; the baseline one is null when there was no before-run). " +
             "think_budget_cutoffs counts this turn's responses whose reasoning the backend's thinking budget " +
             "cut off; reasoning_carry_notes counts the harness notes (journal kind harness_note) that carried " +
             "such a thought into the next request, and reasoning_carry_escalations the ones sent on a third or " +
             "later consecutive cut-off. All 0 when thinking was off. " +
             "reply_length_cutoffs counts this turn's replies cut off because one reply " +
             "generated more than devmind.json maxReplyTokens tokens (default 30000; 0 or less = " +
             "no limit) — reasoning, content and tool-call arguments all count. A cut reply is " +
             "thrown away entirely; three in a row stop the turn as stopped_incomplete with " +
             "incomplete reason runaway_reply. " +
             "request_retries counts this turn's pre-output retries: a model request that " +
             "failed before any output arrived (no response at all, or a 502/503/504) was " +
             "sent again after a short wait, at most twice. replies_lost counts this turn's " +
             "replies cut off mid-stream - the connection died, the server sent an error, or the stream ended with " +
             "neither [DONE] nor a finish_reason; such a partial reply is thrown away " +
             "entirely and the turn continues with a harness note, unless three in a row " +
             "end the turn with the error.")]
        public Task<string> TaskResult(
            [Description("The job_id returned by devmind_task_start.")] string job_id,
            CancellationToken cancellationToken = default)
        {
            var job = _jobs.Get(job_id);
            if (job == null)
            {
                // H-74: another live server's job that has not finished has no result yet.
                JobStateRecord? other = JobStateFiles.Read(job_id);
                if (other != null && other.IsOtherProcess && !other.IsTerminal && other.OwnerAlive)
                    return Task.FromResult(Err(
                        $"Job {job_id} is still {other.State} in another DevMind server process (pid {other.Pid}) — " +
                        "poll devmind_task_status; its result is readable here once it finishes."));
                return Task.FromResult(TranscriptFallback(job_id));
            }

            if (job.State is AgentJobState.Queued or AgentJobState.Running)
                return Task.FromResult(Err($"Job {job_id} is still {job.State.ToString().ToLowerInvariant()} — poll devmind_task_status."));

            var r = job.Result;
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                job_id = job.Id,
                state = DisplayState(job),
                backend = job.Backend,
                slot = job.SlotIndex,
                endpoint = job.BackendEndpoint,
                incomplete_reasons = job.IsIncomplete ? job.IncompleteReasons() : null,
                self_report_note = job.SelfReportNote,
                answer = r?.Answer ?? "",
                actions = (r?.Actions ?? Array.Empty<HostAction>())
                    .Select(a => new { kind = a.Kind, detail = a.Detail, success = a.Success }),
                iterations = r?.Iterations ?? 0,
                elapsed_seconds = r?.ElapsedSeconds ?? 0,
                // Per-job token usage (this job's model requests only). Null when the
                // server reported no usage; tokens_in_new null when no cached/new split
                // was reported for any request (partial flag says so when it was for some).
                tokens_in_total = r?.TokensInTotal,
                tokens_in_new = r?.TokensInNew,
                tokens_in_new_partial = (bool?)(r?.TokensInNewPartial ?? false),
                tokens_out = r?.TokensOut,
                hit_depth_cap = r?.HitDepthCap ?? false,
                max_depth = job.MaxDepth,
                effective_max_depth = job.EffectiveMaxDepth,
                depth_extensions = job.DepthExtensionsPayload(),
                // Effective reasoning effort; null when thinking was off.
                reasoning_effort = job.ReasoningEffort,
                // H-58: harness-enabled thinking for repeated test failures (journal: harness_note).
                auto_think_escalations = r?.AutoThinkEscalations ?? 0,
                auto_think_iterations = r?.AutoThinkIterations ?? 0,
                // H-71: thinking-budget cut-offs and the notes that carried them forward.
                think_budget_cutoffs = r?.ThinkBudgetCutoffs ?? 0,
                reasoning_carry_notes = r?.ReasoningCarryNotes ?? 0,
                reasoning_carry_escalations = r?.ReasoningCarryEscalations ?? 0,
                // H-85: replies cut off by the maxReplyTokens length limit.
                reply_length_cutoffs = r?.ReplyLengthCutoffs ?? 0,
                // H-87: pre-output retries used, replies lost mid-stream.
                request_retries = r?.RequestRetries ?? 0,
                replies_lost = r?.RepliesLost ?? 0,
                error = job.Error,
                transcript_path = r?.TranscriptPath,
                parent_job_id = job.ParentJobId,
                continued_by = job.ContinuedByJobId,
                can_continue = job.Session != null && job.ContinuedByJobId == null,
                build_verification = job.Build == null ? null : new
                {
                    command = job.Build.Command,
                    succeeded = job.Build.Succeeded,
                    exit_code = job.Build.ExitCode,
                    // H-32: the harness verifies with a full rebuild when the build command is a
                    // plain `dotnet build` (VerificationBuild), and then warning_count is real.
                    // Otherwise (DEVMIND_BUILD_COMMAND, another build system, or
                    // DEVMIND_VERIFY_REBUILD=0) the build is incremental: up-to-date projects do
                    // not re-emit warnings, warning_count is null and warning_count_verified is
                    // false, so the tail cannot read as a warning check that happened.
                    warning_count_verified = job.Build.WarningCountVerified,
                    warning_count = job.Build.WarningCount,
                    // H-68: file locks (a debug session holding the output) are the environment:
                    // reported here, never counted as the code's warnings; a build that failed only on
                    // them reads build_verification_locked, not build_verification_failed.
                    locked = job.Build.FailedOnlyOnLocks,
                    locked_by = job.Build.LockedBy,
                    lock_warning_count = job.Build.LockWarningCount,
                    lock_error_count = job.Build.LockErrorCount,
                    output_tail = job.Build.OutputTail,
                },
                test_verification = TestVerificationPayload.Create(job),
                mcp = McpJobReport.Payload(job.Mcp),
            }, JsonOpts));
        }

        [McpServerTool(Name = "devmind_task_cancel")]
        [Description("Cancel a queued or running DevMind task.")]
        public Task<string> TaskCancel(
            [Description("The job_id returned by devmind_task_start.")] string job_id,
            CancellationToken cancellationToken = default)
        {
            var job = _jobs.Get(job_id);
            if (job == null)
            {
                JobStateRecord? other = JobStateFiles.Read(job_id);
                if (other != null && other.IsOtherProcess)
                    return Task.FromResult(Err(
                        $"Job {job_id} belongs to another DevMind server process (pid {other.Pid}, state " +
                        $"{other.EffectiveState}) — cancel it from the conversation that started it."));
                return Task.FromResult(Err($"Unknown job_id: {job_id}."));
            }

            bool cancelled = _jobs.Cancel(job_id);
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                job_id,
                cancelled,
                state = _jobs.Get(job_id)?.State.ToString().ToLowerInvariant(),
                note = cancelled ? "Cancellation requested." : "Job already finished.",
            }, JsonOpts));
        }

        [McpServerTool(Name = "devmind_task_steer")]
        [Description(
            "Send a message into a DevMind task that is CURRENTLY RUNNING. The agent folds it into " +
            "its prompt at the next iteration boundary and acts on it without waiting for the job to " +
            "finish — use it to redirect an in-flight task. mode: \"suggest\" (default) reads as an " +
            "addition that does not interrupt the current approach; \"override\" reads as a " +
            "stop-and-change-course instruction that also cuts off a model reply in progress " +
            "(the reply is discarded; the turn goes on). An override is refused on the task's last iteration " +
            "(no iterations left to act on it); the refusal is recorded in the action journal. For a " +
            "FINISHED or needs_input job use devmind_task_continue (it resumes the conversation); " +
            "steer only reaches a job that is still running. Returns whether this steer superseded an " +
            "earlier, still-un-consumed steer and that steer's mode.")]
        public Task<string> TaskSteer(
            [Description("The job_id of the RUNNING task to steer.")] string job_id,
            [Description("The instruction to fold into the running task at its next iteration boundary.")] string message,
            [Description("How to treat it: \"suggest\" (default — an addition that does not interrupt the current approach) or \"override\" (stop and change course). Not inferred from the message text.")] string? mode = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(message))
                return Task.FromResult(Err("message is required."));

            SteerMode? steerMode = ParseSteerMode(mode);
            if (steerMode is null)
                return Task.FromResult(Err($"mode must be \"suggest\" or \"override\" (got \"{mode ?? ""}\")."));

            var job = _jobs.Get(job_id);
            if (job == null)
                return Task.FromResult(Err(
                    $"Unknown job_id: {job_id} — not in this server process. For a finished job use " +
                    "devmind_task_result, or resume it with devmind_task_continue."));

            if (job.State != AgentJobState.Running)
            {
                string state = job.State.ToString().ToLowerInvariant();
                string rightTool = job.State == AgentJobState.Queued
                    ? "devmind_task_status (it has not started yet — steering works once it is running)"
                    : "devmind_task_continue (it is finished/failed/cancelled — resume it; it keeps full context)";
                return Task.FromResult(Err(
                    $"Job {job_id} is {state}, not running — devmind_task_steer only reaches a running job. Use {rightTool}."));
            }

            // Running, but the session is created by the worker just before the turn starts — a
            // Running job with no session yet is in the startup window, not yet steerable.
            if (job.Session is null)
                return Task.FromResult(JsonSerializer.Serialize(new
                {
                    job_id,
                    accepted = false,
                    mode = steerMode.Value.ToString().ToLowerInvariant(),
                    reason = "The job is starting up and has no turn yet. Poll devmind_task_status " +
                             "and retry once it is fully running.",
                }, JsonOpts));

            SteerEnqueueResult steerResult = job.Session.EnqueueSteer(message, steerMode.Value);

            // Refused — a session exists but no turn is in progress (its turn ended between the
            // State check above and this call, or it has not started one yet). Nothing was queued
            // and no journal entry was written. This is the enqueue-after-turn-end window closed:
            // accepted means a live turn will drain it, so a refusal is a real "no turn running
            // right now," read from the actual state, not a guess from a null check.
            if (!steerResult.Accepted)
                return Task.FromResult(JsonSerializer.Serialize(new
                {
                    job_id,
                    accepted = false,
                    mode = steerMode.Value.ToString().ToLowerInvariant(),
                    reason = "The job is running but not in a turn right now — its turn just ended, or it has " +
                             "not started one. Nothing was queued and no journal entry was written. Poll " +
                             "devmind_task_status; if it has finished, resume it with devmind_task_continue.",
                }, JsonOpts));

            return Task.FromResult(JsonSerializer.Serialize(new
            {
                job_id,
                accepted = true,
                mode = steerMode.Value.ToString().ToLowerInvariant(),
                superseded = steerResult.Superseded,
                superseded_mode = steerResult.SupersededMode?.ToString().ToLowerInvariant(),
                note = steerResult.Superseded
                    ? "Replaced an earlier, still-un-consumed steer (the earlier one was not yet folded in; its disposition is recorded in the action journal)."
                    : steerMode.Value == SteerMode.Override
                        ? "Queued; it will be folded into the task at the next iteration boundary, and if a model reply is in progress it is cut off now (the reply is discarded; the turn goes on). Its disposition (steer / steer_rejected / steer_unconsumed) is recorded in the action journal — check devmind_task_result if the job ends before the next boundary."
                        : "Queued; it will be folded into the task at the next iteration boundary. Its disposition (steer / steer_rejected / steer_unconsumed) is recorded in the action journal — check devmind_task_result if the job ends before the next boundary.",
            }, JsonOpts));
        }

        // ── Helpers ───────────────────────────────────────────────────────────────

        /// <summary>Parses the explicit steer mode; null when the value is not suggest/override.
        /// Blank/omitted defaults to suggest.</summary>
        private static SteerMode? ParseSteerMode(string? mode)
        {
            if (string.IsNullOrWhiteSpace(mode))
                return SteerMode.Suggest;
            return mode.Trim().ToLowerInvariant() switch
            {
                "suggest"  => SteerMode.Suggest,
                "override" => SteerMode.Override,
                _ => null,
            };
        }

        /// <summary>
        /// Null when the model server answers; otherwise a user-presentable error - reachability
        /// behaves exactly as it always did. The same probe also reads the MODEL ID (H-84): the
        /// /v1/models id when the body names one, else /props model_alias / model_path. That is
        /// the key the reasoning-profile table is looked up by, and it costs nothing on the call
        /// that already runs per job; the /props read happens only when /v1/models named nothing.
        /// </summary>
        /// <param name="ct">The tool call's cancellation token.</param>
        /// <param name="resolveModelId">False for a continuation, which inherits the parent's
        /// model id and must not pay for a second read.</param>
        /// <param name="apiKey">The backend's key, sent as <c>Authorization: Bearer</c> per request
        /// when non-empty (never on the shared client, never in an error message).</param>
        private async Task<(string? Error, string? ModelId)> ProbeModelServerAsync(
            string endpoint, string backend, string? apiKey, CancellationToken ct, bool resolveModelId = true)
        {
            string root = endpoint.TrimEnd('/');
            string url = root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? root + "/models"
                : root + "/v1/models";
            string? modelId = null;
            try
            {
                using var request = ProbeRequest(url, apiKey);
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return ($"Model server at {endpoint} answered {(int)response.StatusCode} — is the right model loaded? (backend '{backend}')", null);
                string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (resolveModelId) modelId = ReadModelId(body);
            }
            catch (Exception ex)
            {
                // Belt and braces: a malformed key can surface in a header exception's text.
                string reason = string.IsNullOrEmpty(apiKey) ? ex.Message : ex.Message.Replace(apiKey, "***");
                return ($"Model server unreachable at {endpoint} ({reason}). " +
                        $"Start it (e.g. llm-launchers\\start-qwen36-mtp-fast.bat) or fix the endpoint for backend '{backend}' " +
                        "in devmind.json \"backends\" (or set DEVMIND_ENDPOINT for the implicit default backend).", null);
            }

            if (resolveModelId && string.IsNullOrWhiteSpace(modelId))
                modelId = await ProbeModelAliasAsync(root, apiKey, ct).ConfigureAwait(false);
            return (null, modelId);
        }

        /// <summary>A probe GET carrying <c>Authorization: Bearer</c> when a key is set.</summary>
        private static HttpRequestMessage ProbeRequest(string url, string? apiKey)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(apiKey))
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
            return request;
        }

        /// <summary>
        /// The first model id a /v1/models body reports, or null when it names none. Best effort:
        /// an unparseable or empty body reads as "no id", which the caller turns into a refusal
        /// only when thinking was asked for (an unknown model is not a reason to refuse a job
        /// that does not reason).
        /// </summary>
        internal static string? ReadModelId(string jsonBody)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(jsonBody) ? "{}" : jsonBody);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
                if (!doc.RootElement.TryGetProperty("data", out JsonElement data)
                    || data.ValueKind != JsonValueKind.Array) return null;
                foreach (JsonElement model in data.EnumerateArray())
                {
                    if (model.ValueKind == JsonValueKind.Object
                        && model.TryGetProperty("id", out JsonElement id)
                        && id.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(id.GetString()))
                        return id.GetString();
                }
                return null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// /props model_alias (else model_path) - the id a llama-server-style backend reports when
        /// /v1/models does not name the model. Null on any failure: an unreadable /props is "no
        /// id", never an error of its own (the reachability probe already answered).
        /// </summary>
        private static async Task<string?> ProbeModelAliasAsync(string serverRoot, string? apiKey, CancellationToken ct)
        {
            try
            {
                using var request = ProbeRequest(serverRoot + "/props", apiKey);
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
                foreach (string key in new[] { "model_alias", "model_path" })
                {
                    if (doc.RootElement.TryGetProperty(key, out JsonElement value)
                        && value.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(value.GetString()))
                        return value.GetString();
                }
                return null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Resolves devmind_task_start's reasoning_effort into the DevMind word the job runs at,
        /// or null for "no explicit effort" (H-84): an explicit value must be one of
        /// low|medium|high|xhigh (case-insensitive) and wins; omitted/blank falls back to
        /// devmind.json "reasoningEffort" when it names one of those words; otherwise NOTHING is
        /// sent and the model's or server's own default applies. There is no built-in default any
        /// more - "medium" was a Qwen3.8 Flash-Next template rule, and qwen4-35b-a3b-ultra raises
        /// on it. An unrecognised explicit value rejects the start; an unrecognised devmind.json
        /// value is warned about on stderr and reads as none (the operator's typo must not block
        /// every job). Whether the MODEL accepts the resolved word is
        /// <see cref="ResolveReasoningProfile"/>'s decision, not this one's.
        /// </summary>
        /// This is only the FIRST half of the resolution: devmind.json "reasoningEffortByModel" is
        /// keyed by the model, and the model id is not known until the health probe has run, so
        /// <see cref="ResolveReasoningProfile"/> applies that entry (and validates the word against
        /// the model's row) once the id is in hand. <paramref name="source"/> reports which key -
        /// if either - supplied the word, or <see cref="DevMind.ModelProfiles.RequestSource"/> when
        /// the request did, so the refusal and the [MODEL] line can name it. <paramref name="config"/>
        /// is the caller's single load of devmind.json for this start (null reads none).
        /// </summary>
        /// <returns>An error message for an invalid explicit value, else null.</returns>
        internal static string? ResolveReasoningEffort(
            string? requested, DevMind.TuiConfig config, out string? effective, out string? source)
        {
            if (!string.IsNullOrWhiteSpace(requested))
            {
                source = DevMind.ModelProfiles.RequestSource;
                if (DevMind.ReasoningEffort.TryNormalize(requested, out effective))
                    return null;
                effective = null;
                return $"reasoning_effort must be one of: {DevMind.ReasoningEffort.AllowedList} (got \"{requested}\").";
            }

            string? configured = config?.ReasoningEffort;
            if (DevMind.ReasoningEffort.TryNormalize(configured, out effective))
            {
                source = DevMind.ModelProfiles.GlobalEffortKey;
                return null;
            }
            if (!string.IsNullOrWhiteSpace(configured))
                Console.Error.WriteLine($"[McpServer] Warning: devmind.json reasoningEffort \"{configured}\" is not one of " +
                    $"{DevMind.ReasoningEffort.AllowedList} — ignoring it, so jobs send no explicit effort " +
                    "and each model runs at its own default.");
            effective = null;
            source = null;
            return null;
        }

        /// <summary>
        /// H-84: decides whether this start may run thinking on the model the server just
        /// reported, and composes the job's one "[MODEL]" transcript line. Returns an error
        /// message to refuse the start, else null:
        /// <list type="bullet">
        /// <item><description>thinking on, no row for the id → refuse. The model's rules are
        /// unknown and guessing them is exactly how Qwen3.8's effort rules ended up applied to
        /// every model; devmind.json "modelProfileAliases" maps an id onto a known row.</description></item>
        /// <item><description>thinking on, row does not accept the word → refuse, naming the id
        /// and the words it does accept. Never remapped. A word the REQUEST named keeps the original
        /// wording; a word that came from devmind.json is refused NAMING THE KEY it came from,
        /// because "omit reasoning_effort" is not advice when the file keeps supplying the word
        /// (review job-50: a global "medium" on qwen4-35b-a3b-ultra looped on that advice).</description></item>
        /// <item><description>thinking off → always allowed: the request carries
        /// enable_thinking:false and no effort is read (a row with a ThinkingOffEffort sends that
        /// word instead, and the [MODEL] line says so). An unknown id is warned about in the
        /// transcript instead of refused.</description></item>
        /// </list>
        /// It also FINISHES the effort resolution, which
        /// <see cref="ResolveReasoningEffort"/> could not: when the request named no effort,
        /// devmind.json "reasoningEffortByModel" is tried for this model (the id the server
        /// reported, else the "modelProfileAliases" target it maps onto), then the global
        /// "reasoningEffort" that method already read, then nothing. The word is validated against
        /// the row exactly like an explicit one and <paramref name="effectiveEffort"/> carries the
        /// winner out; <paramref name="source"/> says where it came from, so the [MODEL] line can
        /// name the key. <paramref name="config"/> is the caller's single load of devmind.json for
        /// this start (null reads none).
        ///
        /// The wire word itself is recomputed by <c>AgentJobManager.Start</c> from the model id
        /// (the same table, the same aliases, the same config load passed down), so a job started
        /// inside the process maps the same way;
        /// <see cref="DevMind.ModelProfiles.WireWord(DevMind.ModelProfile, string)"/> is the
        /// unit-tested form of that step.
        /// </summary>
        internal static string? ResolveReasoningProfile(
            string? modelId, string? requestedOrConfigured, string? source, bool thinking,
            DevMind.TuiConfig config, out string? modelLine, out string? effectiveEffort, string? backend = null)
        {
            DevMind.ModelProfile profile = DevMind.ModelProfiles.Find(modelId, config?.ModelProfileAliases);
            modelLine = null;
            effectiveEffort = null;

            if (!thinking)
            {
                // No effort is sent while thinking is off, so an unknown model costs nothing here -
                // but say so once, in the transcript, rather than letting the job start thinking
                // later and discover it has no profile. A devmind.json default is not read either:
                // the word would never be sent, and refusing a think:false job over a word that is
                // not going anywhere would be noise.
                modelLine = profile == null
                    ? DevMind.ModelProfiles.UnknownProfileWarning(modelId, backend)
                    : DevMind.ModelProfiles.TranscriptLine(modelId, profile, null, thinking: false, backend: backend);
                return null;
            }

            if (profile == null)
                return DevMind.ModelProfiles.UnknownProfileError(modelId, backend);

            string? effort = requestedOrConfigured;
            string? effortSource = source;

            // The per-model default applies only when the REQUEST named no effort - an explicit
            // reasoning_effort beats every config default - and only when there is a row to
            // validate the word against and to map it through.
            if (source != DevMind.ModelProfiles.RequestSource
                && DevMind.ModelProfiles.TryConfiguredEffort(
                    modelId, profile, config?.ReasoningEffortByModel, out string entry))
            {
                if (!profile.Accepts(entry))
                    return DevMind.ModelProfiles.ConfiguredEffortError(
                        modelId, profile, entry, DevMind.ModelProfiles.PerModelEffortKey);
                effort = entry;
                effortSource = DevMind.ModelProfiles.PerModelEffortKey;
            }

            if (effort != null && !profile.Accepts(effort))
            {
                return effortSource == null || effortSource == DevMind.ModelProfiles.RequestSource
                    ? DevMind.ModelProfiles.UnacceptedEffortError(modelId, profile, effort)
                    : DevMind.ModelProfiles.ConfiguredEffortError(modelId, profile, effort, effortSource);
            }

            effectiveEffort = effort;
            modelLine = DevMind.ModelProfiles.TranscriptLine(
                modelId, profile, DevMind.ModelProfiles.WireWord(profile, effort), thinking: true,
                configKey: effortSource, backend: backend);
            return null;
        }

        private static string Err(string message)
            => JsonSerializer.Serialize(new { error = message }, JsonOpts);

        /// <summary>
        /// Detects a job that died mid-run. Each running job has its own marker
        /// (_active_&lt;id&gt;.json, cleared on every graceful finish), so a marker whose owning
        /// process is gone means the server was killed or crashed WHILE the job ran. The H-03
        /// sweep runs first: it records such a job as a server_restart result sidecar and
        /// removes the marker. A marker it could not remove still reports the death here.
        /// </summary>
        private static (bool DiedMidRun, string? StartedAtUtc) CheckStaleActiveMarker(string jobId)
        {
            try { ActiveJobMarkers.SweepDeadMarkers(); } catch { /* best-effort */ }
            try
            {
                var marker = ActiveJobMarkers.ReadAll().FirstOrDefault(
                    m => string.Equals(m.JobId, jobId, StringComparison.OrdinalIgnoreCase));
                if (marker == null || ActiveJobMarkers.IsOwnerAlive(marker))
                    return (false, null); // no marker, or another live server is running it now
                return (true, marker.StartedAtUtc);
            }
            catch
            {
                return (false, null);
            }
        }

        /// <summary>True when the job's result sidecar records that it died with its server (H-03).</summary>
        private static bool SidecarSaysServerRestart(string jobId)
        {
            try
            {
                string path = ActiveJobMarkers.SidecarPath(jobId);
                if (!File.Exists(path)) return false;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                return doc.RootElement.TryGetProperty("incomplete_reasons", out var reasons)
                    && reasons.ValueKind == JsonValueKind.Array
                    && reasons.EnumerateArray().Any(r => r.ValueKind == JsonValueKind.String
                        && r.GetString() == ActiveJobMarkers.ServerRestartReason);
            }
            catch { return false; }
        }

        // ── Tool-call tracing (H-02) ─────────────────────────────────────────
        // mcp.tool.begin / mcp.tool.end around devmind_task_start and _continue, through the
        // server's existing trace (DevMind.Trace; DEVMIND_TRACE_* env vars). A future hang
        // then shows whether the call reached this process at all. The sink is a seam so a
        // test can observe the events; tracing must never break a tool call.

        internal static Action<string, string, IDictionary<string, object?>> TraceSink =
            (level, name, data) => DevMind.Trace.Event(level, name, data!);

        private static void EmitTrace(string name, IDictionary<string, object?> data)
        {
            try { TraceSink("info", name, data); } catch { /* never break the tool */ }
        }

        private static async Task<string> TracedAsync(string tool, string? jobIdIn, Func<Task<string>> body)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            EmitTrace("mcp.tool.begin", new Dictionary<string, object?> { ["tool"] = tool, ["job_id"] = jobIdIn });

            string? result = null;
            string? thrown = null;
            try
            {
                result = await body().ConfigureAwait(false);
                return result;
            }
            catch (Exception ex)
            {
                thrown = $"{ex.GetType().Name}: {ex.Message}";
                throw;
            }
            finally
            {
                string? jobId = null, error = thrown;
                if (result != null)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(result);
                        if (doc.RootElement.TryGetProperty("job_id", out var id)) jobId = id.GetString();
                        if (doc.RootElement.TryGetProperty("error", out var err)) error = err.GetString();
                    }
                    catch { /* not JSON — leave both null */ }
                }
                EmitTrace("mcp.tool.end", new Dictionary<string, object?>
                {
                    ["tool"] = tool,
                    ["job_id"] = jobId,
                    ["parent_job_id"] = tool == "devmind_task_continue" ? jobIdIn : null,
                    ["error"] = error,
                    ["elapsed_ms"] = sw.ElapsedMilliseconds,
                });
            }
        }

        private static string Snippet(string text, int max) => AgentJob.Snippet(text, max);

        /// <summary>
        /// H-74: devmind_task_status for a job another server process owns, from its state
        /// file — read-only (steer, cancel and continue stay with the owning conversation).
        /// </summary>
        private static string OtherProcessStatus(JobStateRecord r)
        {
            const int TailChars = 4_000;
            string state = r.EffectiveState;

            DateTime? started = JobProcess.ParseUtc(r.StartedUtc);
            DateTime? ended = JobProcess.ParseUtc(r.EndedUtc);
            double? elapsed = started is DateTime s
                ? Math.Round(((ended ?? DateTime.UtcNow) - s).TotalSeconds, 0)
                : null;

            string? tail = null;
            if (!string.IsNullOrWhiteSpace(r.TranscriptPath))
            {
                try
                {
                    using var fs = new FileStream(r.TranscriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(fs);
                    string content = reader.ReadToEnd();
                    tail = content.Length <= TailChars ? content : content.Substring(content.Length - TailChars);
                }
                catch { /* not written yet, or gone */ }
            }

            string note = state switch
            {
                "orphaned" => $"Its server process (pid {r.Pid}) exited before the job started; it will never run. Re-delegate it.",
                "queued" or "running" => $"This job belongs to another DevMind server process (pid {r.Pid}, another conversation). " +
                    "Read-only here: steer, cancel or continue it from the conversation that started it.",
                _ => "This job belongs to another DevMind server process. Fetch its result with devmind_task_result " +
                    "(served from its result sidecar); continue it only from the conversation that started it.",
            };

            return JsonSerializer.Serialize(new
            {
                job_id = r.JobId,
                state,
                backend = r.Backend,
                slot = r.Slot,
                endpoint = r.Endpoint,
                other_process = true,
                owner_pid = r.Pid,
                queue_position = (int?)null,
                waiting_for = r.State == "queued" && state != "orphaned" ? r.WaitingFor : null,
                queued_at_utc = r.QueuedUtc,
                started_at_utc = r.StartedUtc,
                ended_at_utc = r.EndedUtc,
                elapsed_seconds = elapsed,
                working_dir = r.WorkingDir,
                prompt_snippet = r.PromptSnippet,
                error = r.Error,
                transcript_path = r.TranscriptPath,
                transcript_tail = tail,
                note,
            }, JsonOpts);
        }

        /// <summary>
        /// devmind_task_result fallback when the job is not in memory (server restarted
        /// or evicted past the retention cap). Preference order:
        /// 1. The {id}.result.json sidecar — the REAL persisted result (answer, actions,
        ///    verifications), written on every job finish; ids are unique across restarts.
        /// 2. The newest on-disk transcript's tail (legacy jobs that predate sidecars).
        /// </summary>
        private static string TranscriptFallback(string jobId)
        {
            const int TailChars = 4_000;

            // Sweep first (H-03): a job whose server died under it gets its server_restart
            // sidecar now, so the sidecar branch below can serve it.
            var (diedMidRun, startedAtUtc) = CheckStaleActiveMarker(jobId);

            // 1) Result sidecar — authoritative.
            try
            {
                string sidecarPath = Path.Combine(AgentJobManager.TranscriptDir, $"{jobId}.result.json");
                if (File.Exists(sidecarPath))
                {
                    bool diedWithServer = SidecarSaysServerRestart(jobId);
                    using var doc = JsonDocument.Parse(File.ReadAllText(sidecarPath));
                    return JsonSerializer.Serialize(new
                    {
                        recovered_from = diedWithServer
                            ? "result sidecar written when this job's dead server was detected (it never finished)"
                            : "result sidecar (server restarted or job evicted — this is the persisted final result)",
                        can_continue = false,
                        note = diedWithServer
                            ? "This job DIED WITH ITS SERVER: the server process exited while the job was running, so " +
                              "there is no final answer, action journal or verification. It is NOT continuable — start a " +
                              "fresh task with a continuation brief (the transcript_path below shows how far it got)."
                            : "The conversation is NOT continuable across restarts — start a fresh task with a continuation brief.",
                        result = doc.RootElement.Clone(),
                    }, JsonOpts);
                }
            }
            catch { /* fall through to transcript tail */ }
            FileInfo[] matches;
            try
            {
                matches = new DirectoryInfo(AgentJobManager.TranscriptDir)
                    .GetFiles($"{jobId}-*.log")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ToArray();
            }
            catch { matches = Array.Empty<FileInfo>(); }

            if (matches.Length == 0)
            {
                if (diedMidRun)
                    return Err($"Job {jobId} was RUNNING when its server process died or was killed" +
                               $"{(startedAtUtc != null ? $" (started {startedAtUtc} UTC)" : "")} — " +
                               "nothing was persisted (the result sidecar only writes on completion, and " +
                               "no transcript reached disk). Re-delegate with a fresh brief.");
                return Err($"Unknown job_id: {jobId} — not in this server process and no transcript " +
                           "found on disk. Use devmind_task_list to see what exists.");
            }

            string tail;
            try
            {
                string content = File.ReadAllText(matches[0].FullName);
                tail = content.Length <= TailChars ? content : content.Substring(content.Length - TailChars);
            }
            catch (Exception ex)
            {
                return Err($"Job {jobId} is not in this server process and its transcript could not be read: {ex.Message}");
            }

            return JsonSerializer.Serialize(new
            {
                job_id = jobId,
                state = diedMidRun
                    ? "died_mid_run (server process died or was killed while this job was running)"
                    : "unknown (not in this server process — recovered from disk transcript)",
                note = diedMidRun
                    ? "The transcript below is PARTIAL — no final answer, actions journal, or " +
                      "verification was persisted (the result sidecar only writes on completion). " +
                      "Re-delegate with a fresh brief."
                    : "No result sidecar exists for this id (job predates sidecar support); this is the " +
                      "NEWEST transcript matching the id. The tail below usually ends with the agent's " +
                      "final summary. The conversation is NOT continuable — start a fresh task with a " +
                      "continuation brief.",
                transcript_path = matches[0].FullName,
                transcript_written_utc = matches[0].LastWriteTimeUtc.ToString("yyyy-MM-dd HH:mm:ss"),
                transcript_tail = tail,
                other_matching_transcripts = matches.Skip(1).Select(f => f.FullName),
            }, JsonOpts);
        }
    }
}
