// File: TuiConfig.cs  v1.5
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Global TUI config persisted to %APPDATA%\devmind\devmind.json.
// Atomic write-back (write to .tmp then rename).

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DevMind
{
    /// <summary>One named model backend in devmind.json "backends". <see cref="Endpoint"/>
    /// is the OpenAI-compatible /v1 base; <see cref="ApiKey"/> is optional and falls
    /// back to <c>DEVMIND_API_KEY</c> when blank.</summary>
    public sealed class BackendConfig
    {
        [JsonPropertyName("endpoint")]
        public string Endpoint { get; set; } = "";

        [JsonPropertyName("apiKey")]
        public string ApiKey { get; set; } = "";

        /// <summary>Concurrent job slots on this backend ("slots": N in devmind.json).
        /// Default 1; clamped to 1..16. A non-integer value parses as 1.</summary>
        [JsonPropertyName("slots")]
        public int Slots { get; set; } = 1;
    }

    public sealed class TuiConfig
    {
        private const string ConfigFileName = "devmind.json";

        [JsonPropertyName("behavioralRules")]
        public string BehavioralRules { get; set; } = "";

        /// <summary>
        /// Persisted approval mode ("auto" or "manual"), the value /mode writes. Text, not
        /// the enum's ordinal: a hand-edited devmind.json should read as "manual", and
        /// renumbering the enum later must not silently reinterpret an existing file.
        /// Anything unrecognised reads back as Auto — see <see cref="ApprovalMode"/>.
        /// </summary>
        [JsonPropertyName("approvalMode")]
        public string ApprovalModeText { get; set; } = "auto";

        /// <summary>
        /// The parsed form of <see cref="ApprovalModeText"/>. Setting it writes the
        /// canonical spelling back, so the two cannot drift apart.
        /// </summary>
        [JsonIgnore]
        public ApprovalMode ApprovalMode
        {
            get => DevMind.ApprovalModeText.TryParse(ApprovalModeText, out var m) ? m : ApprovalMode.Auto;
            set => ApprovalModeText = DevMind.ApprovalModeText.Format(value);
        }

        [JsonPropertyName("workingDirectory")]
        public string WorkingDirectory { get; set; } = null;

        /// <summary>Persisted agentic depth cap (1-300). 0 means "not set" — the
        /// startup default / CLI --max-depth applies instead.</summary>
        [JsonPropertyName("depthCap")]
        public int DepthCap { get; set; } = 0;

        /// <summary>Persisted context-window utilization limit (percent). -1 means "not set"
        /// (use the startup default); 0 means explicitly disabled; 1-99 sets the limit.</summary>
        [JsonPropertyName("contextLimitPercent")]
        public int ContextLimitPercent { get; set; } = -1;

        /// <summary>Persisted transcript line cap for tool output, the value /output-lines
        /// writes. -1 means "not set" (the built-in default applies); 0 means uncapped.</summary>
        [JsonPropertyName("outputLineCap")]
        public int OutputLineCap { get; set; } = -1;

        /// <summary>Maximum width in columns the model's prose wraps to. 0 (or negative)
        /// means no cap — prose uses the full view width. The tables, code and diffs
        /// that sit inside the prose are never capped.</summary>
        [JsonPropertyName("proseMaxWidth")]
        public int ProseMaxWidth { get; set; } = 110;

        /// <summary>When true, completed turns are captured as JSONL training data.</summary>
        [JsonPropertyName("trainingLogEnabled")]
        public bool TrainingLogEnabled { get; set; } = false;

       /// <summary>Folder for training-log JSONL files. Blank falls back to
        /// <c>training_logs</c> beside the executable.</summary>
        [JsonPropertyName("trainingLogFolder")]
        public string TrainingLogFolder { get; set; } = "";

        /// <summary>Named SQL connection strings. Keys are connection names, values are connection strings.
        /// Stored securely — never logged or echoed.</summary>
        [JsonPropertyName("sqlConnections")]
        public Dictionary<string, string> SqlConnections { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>SQL Server 2025+ connection string for the /library document store
        /// (requires the native VECTOR type). Blank disables /library.</summary>
        [JsonPropertyName("libraryConnectionString")]
        public string LibraryConnectionString { get; set; } =
            "Server=WIN-SQL002,14330;Database=DevMindRAG;Integrated Security=true;TrustServerCertificate=true";

        /// <summary>OpenAI-compatible /v1 endpoint of the EMBEDDING llama-server (a second
        /// instance running an embedding model with --embeddings; see
        /// llm-launchers\start-qwen3-embedding.bat).</summary>
        [JsonPropertyName("libraryEmbeddingEndpoint")]
        public string LibraryEmbeddingEndpoint { get; set; } = "http://127.0.0.1:8082/v1";

        /// <summary>OpenAI-compatible /v1 endpoint of a DEDICATED vision model for PDF ingest
        /// (e.g. Qwen3-VL on vLLM). When set and reachable, /library add|replace routes PDF
        /// page images here (one image per request, notes combined per chunk) instead of the
        /// main chat model; if unreachable the TUI warns and offers the main model. Blank
        /// (default) = always use the main chat endpoint (original behavior).</summary>
        [JsonPropertyName("libraryVisionEndpoint")]
        public string LibraryVisionEndpoint { get; set; } = "";

        /// <summary>Model id sent to the dedicated vision endpoint (vLLM requires an exact
        /// match, e.g. "Qwen3-VL-32B-Instruct-AWQ").</summary>
        [JsonPropertyName("libraryVisionModel")]
        public string LibraryVisionModel { get; set; } = "";

        /// <summary>Optional API key (Bearer) for the dedicated vision endpoint.</summary>
        [JsonPropertyName("libraryVisionApiKey")]
        public string LibraryVisionApiKey { get; set; } = "";

        /// <summary>When true (default), image file paths typed in a message are
        /// detected (extension + magic bytes) and auto-attached as multimodal content —
        /// no /image needed. PDFs always require /image (page-spec decision).</summary>
        [JsonPropertyName("autoAttachImages")]
        public bool AutoAttachImages { get; set; } = true;

        /// <summary>When true (default), images in history are replaced with text placeholders
        /// (naming each image's saved copy) after every completed TUI turn, so they are not
        /// resent on later requests. False keeps images in context for the whole session.</summary>
        [JsonPropertyName("releaseImagesAfterTurn")]
        public bool ReleaseImagesAfterTurn { get; set; } = true;

        /// <summary>Explicit default chat_template_kwargs.reasoning_effort when thinking is on
        /// (one of low|medium|high|xhigh; see <see cref="DevMind.ReasoningEffort"/>). Null
        /// (absent) = NO explicit effort: the request carries enable_thinking only and the
        /// model's or server's own default applies - H-84 removed the built-in "medium", which
        /// was a Qwen3.8 Flash-Next template rule, not a universal one. An unrecognised value is
        /// warned about and ignored, exactly as absent. A per-job reasoning_effort on
        /// devmind_task_start wins over it, and that model's <see cref="DevMind.ModelProfiles"/>
        /// row decides whether the word is accepted at all. Null is omitted on write.</summary>
        [JsonPropertyName("reasoningEffort")]
        public string ReasoningEffort { get; set; } = null;

        /// <summary>H-84: a server-reported model id mapped onto a known
        /// <see cref="DevMind.ModelProfiles"/> id, so a server whose /v1/models id is not a row
        /// in the table (a GGUF path, a renamed alias) can reuse one instead of the table growing
        /// a duplicate row. Exact and case-insensitive, one hop - never a substring match, which
        /// would apply the wrong model's rules to every request. Absent (the default) = no
        /// aliases; omitted on write.</summary>
        [JsonPropertyName("modelProfileAliases")]
        public Dictionary<string, string> ModelProfileAliases { get; set; } = null;

        /// <summary>H-84 follow-up: a PER-MODEL default effort, so one model can be given the
        /// word its own template wants without changing "reasoningEffort" for every other model.
        /// The case it exists for: swift-1.5-iq3_xxs runs at its template default xhigh when no
        /// effort is sent, and the operator wants "medium" there - but "medium" is REFUSED by
        /// qwen4-35b-a3b-ultra, so a single global "medium" cannot serve both (and a global
        /// "medium" used to produce a refusal whose advice, "omit reasoning_effort", could not
        /// help: the config kept supplying the word).
        ///
        /// Keys and values are trimmed and matched case-insensitively; a value outside
        /// <see cref="ReasoningEffort.Allowed"/> is warned about on stderr and that entry ignored,
        /// exactly as an unrecognised "reasoningEffort" is. Precedence when a job names NO effort:
        /// (a) an entry here for the model - the id the server reported, else the
        /// "modelProfileAliases" target it maps onto - (b) the global "reasoningEffort", (c) nothing,
        /// so the model's own default applies. An explicit per-job reasoning_effort beats all of
        /// them, and the chosen word is validated against the model's
        /// <see cref="ModelProfiles"/> row exactly like an explicit one. Absent (the default) = no
        /// per-model defaults; omitted on write.</summary>
        [JsonPropertyName("reasoningEffortByModel")]
        public Dictionary<string, string> ReasoningEffortByModel { get; set; } = null;

        /// <summary>H-71: text that marks reasoning cut off by the backend's thinking budget,
        /// matched case-insensitively in a delegated job's captured reasoning. Null (absent) =
        /// the built-in default (<see cref="DevMind.ReasoningCutoff.DefaultMarkers"/>); an
        /// explicit empty array turns detection off. Null is omitted on write.</summary>
        [JsonPropertyName("reasoningCutoffMarkers")]
        public List<string> ReasoningCutoffMarkers { get; set; } = null;

        /// <summary>H-85: cut a headless job's single model reply off once it has generated
        /// more than this many tokens (devmind.json "maxReplyTokens"). 0 or less = no
        /// limit. Missing or non-numeric = the default
        /// (<see cref="DevMind.ReplyLengthGuard.DefaultMaxReplyTokens"/>). Headless jobs
        /// only; written on every Save like its integer neighbours.</summary>
        [JsonPropertyName("maxReplyTokens")]
        public int MaxReplyTokens { get; set; } = ReplyLengthGuard.DefaultMaxReplyTokens;

        /// <summary>Additional directories the MCP server may write under, on top of the
        /// working directory and any --dir / DEVMIND_ALLOWED_WRITE_ROOTS startup roots.
        /// Absolute paths only. Re-read by the reload_write_roots MCP tool, so entries
        /// added here take effect without restarting the host application. Absent or
        /// empty grants nothing beyond the startup roots.</summary>
        [JsonPropertyName("allowedWriteRoots")]
        public List<string> AllowedWriteRoots { get; set; } = new List<string>();

        /// <summary>The external MCP servers DevMind may launch as a client, kept verbatim
        /// (shape mirrors claude_desktop_config.json; <see cref="McpServerConfig"/> parses it).
        /// Held raw so <see cref="Save"/> round-trips a hand-edited block unchanged — this
        /// class re-serializes only its own properties, so an unmodelled key would be
        /// deleted by the next /mode or /rules save. Null (absent) is omitted on write.</summary>
        [JsonPropertyName("mcpServers")]
        public JsonObject McpServers { get; set; } = null;

        /// <summary>Named model backends (devmind_task_start <c>backend</c>): a case-insensitive
        /// name mapped to a model-server endpoint (and an optional apiKey). Null (absent) or
        /// empty means today's single implicit backend — <c>DEVMIND_ENDPOINT</c> /
        /// <c>DEVMIND_API_KEY</c>, reported as "default". Read at job start, not process
        /// start, so edits take effect without restarting the MCP server. Parsed from
        /// <see cref="BackendsRaw"/>; entries without a usable endpoint are left out. Read-only
        /// view: <see cref="Save"/> writes <see cref="BackendsRaw"/>, never this.</summary>
        [JsonIgnore]
        public Dictionary<string, BackendConfig> Backends { get; set; } = null;

        /// <summary>The "backends" block kept verbatim, like <see cref="McpServers"/>, so
        /// <see cref="Save"/> round-trips entries this class drops when parsing (blank endpoint,
        /// odd shape) and unknown keys inside entries. Null (absent) is omitted on write. A raw
        /// block with entries but no usable <see cref="Backends"/> refuses job starts rather
        /// than falling back to the legacy endpoint.</summary>
        [JsonPropertyName("backends")]
        public JsonObject BackendsRaw { get; set; } = null;

        /// <summary>The backend used when devmind_task_start omits <c>backend</c> while
        /// <see cref="Backends"/> is present. Missing or naming an unknown backend refuses
        /// such starts (listing the configured names) rather than silently picking one.</summary>
        [JsonPropertyName("defaultBackend")]
        public string DefaultBackend { get; set; } = null;

        // Path derived from DevMindPaths (single source of truth for the
        // %APPDATA%\devmind state directory) so it cannot drift from the
        // machine-level memory layer's directory.
        private static string ConfigPath =>
            Path.Combine(DevMindPaths.GlobalDir, ConfigFileName);

        /// <summary>
        /// Loads the config from disk. Returns defaults if the file does not exist
        /// or if parsing fails silently.
        /// </summary>
        public static TuiConfig Load() => LoadFrom(ConfigPath);

        /// <summary>
        /// Loads the config from an explicit path. Exposed for tests; production code
        /// uses <see cref="Load()"/> which reads the global config path.
        /// </summary>
        public static TuiConfig LoadFrom(string path)
        {
            var config = new TuiConfig();

            if (!File.Exists(path))
                return config;

            try
            {
                string json = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("behavioralRules", out var rules) && rules.ValueKind == JsonValueKind.String)
                    config.BehavioralRules = rules.GetString() ?? "";

                if (root.TryGetProperty("workingDirectory", out var dir) && dir.ValueKind == JsonValueKind.String)
                    config.WorkingDirectory = dir.GetString();

                // Unrecognised text is left at the default rather than stored verbatim, so a
                // hand-edited typo reads back as Auto instead of round-tripping as nonsense.
                if (root.TryGetProperty("approvalMode", out var am) && am.ValueKind == JsonValueKind.String
                    && DevMind.ApprovalModeText.TryParse(am.GetString(), out ApprovalMode amVal))
                    config.ApprovalMode = amVal;

                if (root.TryGetProperty("depthCap", out var depth) && depth.ValueKind == JsonValueKind.Number
                    && depth.TryGetInt32(out int depthVal))
                    config.DepthCap = depthVal;

                if (root.TryGetProperty("contextLimitPercent", out var clp) && clp.ValueKind == JsonValueKind.Number
                    && clp.TryGetInt32(out int clpVal))
                    config.ContextLimitPercent = clpVal;

                if (root.TryGetProperty("outputLineCap", out var olc) && olc.ValueKind == JsonValueKind.Number
                    && olc.TryGetInt32(out int olcVal))
                    config.OutputLineCap = olcVal;

                if (root.TryGetProperty("proseMaxWidth", out var pmw) && pmw.ValueKind == JsonValueKind.Number
                    && pmw.TryGetInt32(out int pmwVal))
                    config.ProseMaxWidth = pmwVal;

                if (root.TryGetProperty("trainingLogEnabled", out var tle)
                    && (tle.ValueKind == JsonValueKind.True || tle.ValueKind == JsonValueKind.False))
                    config.TrainingLogEnabled = tle.GetBoolean();

              if (root.TryGetProperty("trainingLogFolder", out var tlf) && tlf.ValueKind == JsonValueKind.String)
                    config.TrainingLogFolder = tlf.GetString() ?? "";

                if (root.TryGetProperty("libraryConnectionString", out var lcs) && lcs.ValueKind == JsonValueKind.String)
                    config.LibraryConnectionString = lcs.GetString() ?? "";

                if (root.TryGetProperty("libraryEmbeddingEndpoint", out var lee) && lee.ValueKind == JsonValueKind.String)
                    config.LibraryEmbeddingEndpoint = lee.GetString() ?? "";

                if (root.TryGetProperty("libraryVisionEndpoint", out var lve) && lve.ValueKind == JsonValueKind.String)
                    config.LibraryVisionEndpoint = lve.GetString() ?? "";

                if (root.TryGetProperty("libraryVisionModel", out var lvm) && lvm.ValueKind == JsonValueKind.String)
                    config.LibraryVisionModel = lvm.GetString() ?? "";

                if (root.TryGetProperty("libraryVisionApiKey", out var lvk) && lvk.ValueKind == JsonValueKind.String)
                    config.LibraryVisionApiKey = lvk.GetString() ?? "";

                if (root.TryGetProperty("autoAttachImages", out var aai)
                    && (aai.ValueKind == JsonValueKind.True || aai.ValueKind == JsonValueKind.False))
                    config.AutoAttachImages = aai.GetBoolean();

                if (root.TryGetProperty("releaseImagesAfterTurn", out var riat)
                    && (riat.ValueKind == JsonValueKind.True || riat.ValueKind == JsonValueKind.False))
                    config.ReleaseImagesAfterTurn = riat.GetBoolean();

                if (root.TryGetProperty("reasoningEffort", out var re) && re.ValueKind == JsonValueKind.String)
                    config.ReasoningEffort = re.GetString();

                if (root.TryGetProperty("modelProfileAliases", out var mpa) && mpa.ValueKind == JsonValueKind.Object)
                {
                    config.ModelProfileAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in mpa.EnumerateObject())
                    {
                        // Trimmed HERE, not at lookup: the alias match is exact and case-insensitive,
                        // so a hand-edited " id " : " row " would otherwise never match a row.
                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            string alias = prop.Name.Trim();
                            string target = (prop.Value.GetString() ?? "").Trim();
                            if (alias.Length > 0 && target.Length > 0)
                                config.ModelProfileAliases[alias] = target;
                        }
                    }
                }

                if (root.TryGetProperty("reasoningEffortByModel", out var rem) && rem.ValueKind == JsonValueKind.Object)
                {
                    config.ReasoningEffortByModel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in rem.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.String) continue;
                        string modelId = prop.Name.Trim();
                        string word = (prop.Value.GetString() ?? "").Trim();
                        if (modelId.Length == 0 || word.Length == 0) continue;

                        // Stored normalized, exactly as an explicit reasoning_effort is: case and
                        // padding are the operator's typo, not a refusal. A word outside the
                        // vocabulary can never be sent to any model, so it is warned about and
                        // ignored - one bad line must not block every job on that model. A word
                        // that IS in the vocabulary but that this model's row refuses ("medium" on
                        // qwen4-35b-a3b-ultra) is kept and refused at job start, naming this key.
                        if (!DevMind.ReasoningEffort.TryNormalize(word, out string normalized))
                        {
                            Console.Error.WriteLine(
                                $"[devmind.json] Warning: reasoningEffortByModel[\"{modelId}\"] \"{word}\" is not one of " +
                                $"{DevMind.ReasoningEffort.AllowedList} - ignoring that entry.");
                            continue;
                        }
                        config.ReasoningEffortByModel[modelId] = normalized;
                    }
                }

                if (root.TryGetProperty("reasoningCutoffMarkers", out var rcm) && rcm.ValueKind == JsonValueKind.Array)
                {
                    config.ReasoningCutoffMarkers = new List<string>();
                    foreach (var el in rcm.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                            config.ReasoningCutoffMarkers.Add(el.GetString());
                    }
                }

                // H-85: missing or non-numeric keeps the default (ReplyLengthGuard); a
                // numeric value, including 0 or less (no limit), is taken as written.
                if (root.TryGetProperty("maxReplyTokens", out var mrt) && mrt.ValueKind == JsonValueKind.Number
                    && mrt.TryGetInt32(out int mrtVal))
                    config.MaxReplyTokens = mrtVal;

                if (root.TryGetProperty("allowedWriteRoots", out var awr) && awr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in awr.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String)
                        {
                            string entry = el.GetString();
                            if (!string.IsNullOrWhiteSpace(entry))
                                config.AllowedWriteRoots.Add(entry);
                        }
                    }
                }

                if (root.TryGetProperty("mcpServers", out var mcp) && mcp.ValueKind == JsonValueKind.Object)
                    config.McpServers = JsonNode.Parse(mcp.GetRawText()) as JsonObject;

                if (root.TryGetProperty("backends", out var backends) && backends.ValueKind == JsonValueKind.Object)
                {
                    config.BackendsRaw = JsonNode.Parse(backends.GetRawText()) as JsonObject;
                    var parsed = new Dictionary<string, BackendConfig>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in backends.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                        string name = prop.Name.Trim();
                        if (name.Length == 0) continue;
                        string endpoint = prop.Value.TryGetProperty("endpoint", out var ep)
                            && ep.ValueKind == JsonValueKind.String ? (ep.GetString() ?? "").Trim() : "";
                        if (string.IsNullOrWhiteSpace(endpoint)) continue;
                        string apiKey = prop.Value.TryGetProperty("apiKey", out var ak)
                            && ak.ValueKind == JsonValueKind.String ? ak.GetString() ?? "" : "";
                        int slots = 1;
                        if (prop.Value.TryGetProperty("slots", out var sl)
                            && sl.ValueKind == JsonValueKind.Number && sl.TryGetInt32(out int s))
                            slots = Math.Clamp(s, 1, 16);
                        parsed[name] = new BackendConfig { Endpoint = endpoint, ApiKey = apiKey, Slots = slots };
                    }
                    if (parsed.Count > 0)
                        config.Backends = parsed;
                }

                if (root.TryGetProperty("defaultBackend", out var db) && db.ValueKind == JsonValueKind.String)
                    config.DefaultBackend = db.GetString()?.Trim();

                if (root.TryGetProperty("sqlConnections", out var sc) && sc.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in sc.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                            config.SqlConnections[prop.Name] = prop.Value.GetString() ?? "";
                    }
                }
            }
            catch (Exception ex)
            {
                // Unreadable/invalid JSON behaves as "backends absent" (defaults), but
                // say so once on stderr rather than silently — the existing failure
                // policy for the other fields is defaults, not a refusal.
                Console.Error.WriteLine($"[devmind.json] Warning: could not parse {path}: {ex.Message} — using defaults.");
            }

            return config;
        }

        /// <summary>
        /// Persists the config to disk using atomic write (write to .tmp, then rename).
        /// </summary>
        public void Save()
        {
            string path = ConfigPath;
            string dir = Path.GetDirectoryName(path);

            try
            {
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string tmpPath = path + ".tmp";

                var options = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                };

                string json = JsonSerializer.Serialize(this, options);
                File.WriteAllText(tmpPath, json, Encoding.UTF8);
                // overwrite: true — File.Move(src, dest) throws if dest already exists,
                // which silently broke every save after the file was first created.
                File.Move(tmpPath, path, overwrite: true);
            }
            catch
            {
                // Silently ignore write errors — config is best-effort.
            }
        }
    }
}
