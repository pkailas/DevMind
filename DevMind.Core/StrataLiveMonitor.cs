// File: StrataLiveMonitor.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// Polls a Strata server's GET /metrics once per second and keeps the latest
// `live` block as an immutable snapshot for the TUI status bar.
//
// The status bar's model figures (phase, token counts, tok/s) were client-side
// estimates that never worked reliably on Strata: the backend sends no per-chunk
// usage, so LiveGeneratedTokens stayed 0 for the whole stream and the token
// count during thinking read nothing. Strata's /metrics `live` block is the
// server's own truth for the running request (state, phase, generated,
// prompt_tokens, tok_s, prefill rate, prompt-read progress), so this monitor
// reads that instead — but only while a turn runs (Start/Stop around the turn),
// so an idle TUI makes no requests.
//
// Design rules pinned by tests (DevMind.Core.Tests\StrataLiveMonitorTests.cs):
//   - Nullable fields stay null when the server sends null — never 0.
//   - Parsing is a pure static method over JSON strings (no HTTP needed).
//   - A sample older than ~3 s is stale: Latest returns null (clock injected).
//   - One poll in flight at a time; a slow response skips the next tick.
//   - Start() and Stop() clear the snapshot, so a /new or a cancelled turn can
//     never carry a stale sample into the next one, and a poll that completes
//     after Stop() does not repaint the bar.

#nullable enable

using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DevMind
{
    /// <summary>
    /// One immutable reading of a Strata server's /metrics <c>live</c> block.
    /// Nulls mean "the server did not report this" (e.g. every busy-only field
    /// is null while the server is idle) — they are never substituted with 0.
    /// </summary>
    public sealed record StrataLiveSnapshot
    {
        /// <summary>The server's own state: reading | generating | idle | unloaded.</summary>
        public required string State { get; init; }

        /// <summary>Sub-phase while generating: thinking | answering (null otherwise).</summary>
        public string? Phase { get; init; }

        /// <summary>Tokens generated so far for the running request (null when idle).</summary>
        public int? Generated { get; init; }

        /// <summary>
        /// Full prompt size in tokens for the running request. Verified against the
        /// server source: it is set from <c>len(prompt)</c> at request start
        /// (terminal/serve/server.py), so it is the WHOLE prompt, not just the
        /// non-reused part. Null when idle.
        /// </summary>
        public int? PromptTokens { get; init; }

        /// <summary>Prompt tokens read so far while the server is reading (null otherwise).</summary>
        public int? PromptRead { get; init; }

        /// <summary>Prompt tokens to read while the server is reading (null otherwise).</summary>
        public int? PromptTotal { get; init; }

        /// <summary>Prompt tokens the prefix cache already held (RESUME reuse).</summary>
        public int? Reused { get; init; }

        /// <summary>Instantaneous generation rate, tok/s (null unless generating).</summary>
        public double? TokPerSec { get; init; }

        /// <summary>Mean prompt-prefill rate, tok/s (null unless busy).</summary>
        public double? PrefillTokPerSec { get; init; }

        /// <summary>When this snapshot was taken (monitor clock, UTC).</summary>
        public DateTimeOffset SampledAtUtc { get; init; }
    }

    /// <summary>
    /// Polls <c>{serverRoot}/metrics</c> once per second and exposes the newest
    /// fresh <see cref="StrataLiveSnapshot"/> via <see cref="Latest"/>. Only ever
    /// created for <see cref="LlmServerType.Strata"/>; started at BeginTurn and
    /// stopped at EndTurn so an idle TUI makes no requests.
    /// </summary>
    public sealed class StrataLiveMonitor : IDisposable
    {
        /// <summary>A sample older than this counts as stale and is not published.</summary>
        public static readonly TimeSpan DefaultStaleAfter = TimeSpan.FromSeconds(3);

        /// <summary>Poll period while a turn runs.</summary>
        public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(1);

        private readonly string _metricsUrl;
        private readonly Func<CancellationToken, Task<string>> _fetch;
        private readonly TimeProvider _time;
        private readonly TimeSpan _pollInterval;
        private readonly TimeSpan _staleAfter;

        private Timer? _timer;
        private int _running;                       // 0/1 via Interlocked
        private int _generation;                    // bumped on every Start()/Stop() — see PollOnce
        private int _seenBusy;                      // 0/1 via Interlocked — a busy snapshot was published this Start cycle
        private int _pollInFlight;                  // 0/1 via Interlocked — skip a tick when busy
        private int _failureLogged;                 // 0/1 via Interlocked — one log line per Start cycle
        private StrataLiveSnapshot? _snapshot;      // published via Volatile.Write
        private HttpClient? _ownedHttpClient;       // non-null only when this instance created the fetcher

        public StrataLiveMonitor(
            string metricsUrl,
            Func<CancellationToken, Task<string>>? fetch = null,
            TimeProvider? timeProvider = null,
            TimeSpan? pollInterval = null,
            TimeSpan? staleAfter = null)
        {
            _metricsUrl   = metricsUrl ?? throw new ArgumentNullException(nameof(metricsUrl));
            _fetch        = fetch ?? CreateDefaultFetcher(_metricsUrl);
            _time         = timeProvider ?? TimeProvider.System;
            _pollInterval = pollInterval ?? DefaultPollInterval;
            _staleAfter   = staleAfter ?? DefaultStaleAfter;
        }

        /// <summary>
        /// The newest snapshot, or null when there is none yet, it has gone stale
        /// (older than the configured stale-after threshold — <see cref="DefaultStaleAfter"/>
        /// unless one is injected), or the monitor is stopped.
        /// </summary>
        public StrataLiveSnapshot? Latest
        {
            get
            {
                StrataLiveSnapshot? s = Volatile.Read(ref _snapshot);
                if (s == null) return null;
                return _time.GetUtcNow() - s.SampledAtUtc <= _staleAfter ? s : null;
            }
        }

        /// <summary>True once Start() has been called and Stop() has not.</summary>
        public bool IsRunning => Volatile.Read(ref _running) == 1;

        /// <summary>
        /// True once a BUSY snapshot (state reading or generating) has been published
        /// during the current Start cycle. At BeginTurn the server is still idle until
        /// DevMind's first request reaches it, so an idle snapshot must not render as
        /// "Running tools" before the model has ever been seen working — the caller
        /// gates <c>ModelStateLine.IsRenderable</c> on this and falls back to its normal
        /// rendering instead. Reset by Start() (and Stop()).
        /// </summary>
        public bool SeenBusyThisTurn => Volatile.Read(ref _seenBusy) == 1;

        /// <summary>
        /// Begin polling: clear any previous snapshot (a /new or a cancelled turn
        /// must not carry one forward), then fetch immediately and every second.
        /// Idempotent while already running.
        /// </summary>
        public void Start()
        {
            // Bumped even when already running: a redundant Start still invalidates any
            // poll in flight, so a sample can never be published into the wrong cycle.
            Interlocked.Increment(ref _generation);
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
            Volatile.Write(ref _snapshot, null);
            Volatile.Write(ref _seenBusy, 0);
            Volatile.Write(ref _failureLogged, 0);

            var timer = new Timer(_ => PollOnce(), null, TimeSpan.Zero, _pollInterval);
            lock (this) _timer = timer;   // Stop may race; it disposes under the same lock
        }

        /// <summary>
        /// Stop polling and clear the snapshot. A poll already in flight completes
        /// but its result is dropped (the running flag is re-checked before the
        /// publish), so a late response can never repaint the bar.
        /// </summary>
        public void Stop()
        {
            Interlocked.Increment(ref _generation);
            Interlocked.Exchange(ref _running, 0);
            Volatile.Write(ref _snapshot, null);
            Volatile.Write(ref _seenBusy, 0);
            Timer? timer;
            lock (this) { timer = _timer; _timer = null; }
            timer?.Dispose();
        }

        public void Dispose()
        {
            Stop();
            _ownedHttpClient?.Dispose();
        }

        private async void PollOnce()
        {
            // One poll at a time: a slow response skips the next tick instead of
            // stacking requests against a server that is already busy generating.
            if (Interlocked.CompareExchange(ref _pollInFlight, 1, 0) != 0) return;
            // Capture the cycle this poll belongs to. Stop() → Start() while the fetch is
            // in flight bumps the generation, so the old turn's sample is dropped instead
            // of being published into the new turn (the _running check alone cannot see
            // that: running is 1 again by the time the response lands).
            int generation = Volatile.Read(ref _generation);
            try
            {
                string json = await _fetch(CancellationToken.None).ConfigureAwait(false);
                StrataLiveSnapshot? parsed = ParseLive(json);
                if (parsed == null)
                {
                    LogFailureOnce("no usable `live` block in the /metrics response");
                    return;
                }

                // Stamp and publish only if this poll's cycle is still current and the
                // monitor is running — a poll that outlived Stop() (even a Stop → Start
                // restart) is dropped, not rendered.
                if (Volatile.Read(ref _running) != 1) return;
                if (Volatile.Read(ref _generation) != generation) return;
                StrataLiveSnapshot stamped = parsed with { SampledAtUtc = _time.GetUtcNow() };
                Volatile.Write(ref _snapshot, stamped);
                if (stamped.State is "reading" or "generating")
                    Volatile.Write(ref _seenBusy, 1);
            }
            catch (Exception ex)
            {
                // Never surface in the status bar; one log line per turn is enough.
                LogFailureOnce(ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _pollInFlight, 0);
            }
        }

        private void LogFailureOnce(string reason)
        {
            // Written from Start() (UI thread) and PollOnce (thread pool) — flip atomically.
            if (Interlocked.Exchange(ref _failureLogged, 1) != 0) return;
            DevMindLog.Write($"[DevMind] Strata /metrics poll failed ({_metricsUrl}): {reason}");
        }

        private Func<CancellationToken, Task<string>> CreateDefaultFetcher(string metricsUrl)
        {
            // One shared client for the monitor's lifetime (disposed with it) — a
            // per-call client would open a fresh TCP connection to a server that is
            // busy generating every second.
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            _ownedHttpClient = client;
            return async (ct) =>
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(2));
                using HttpResponseMessage resp = await client.GetAsync(metricsUrl, cts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            };
        }

        /// <summary>
        /// Parse the <c>live</c> block out of a /metrics response body. Pure: no
        /// HTTP, no clock (SampledAtUtc is stamped by the caller). Returns null for
        /// malformed JSON, a missing or non-object <c>live</c>, or a missing state —
        /// the caller then falls back to its normal rendering.
        /// </summary>
        public static StrataLiveSnapshot? ParseLive(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
                if (!doc.RootElement.TryGetProperty("live", out JsonElement live)
                    || live.ValueKind != JsonValueKind.Object) return null;

                string? state = GetString(live, "state");
                if (string.IsNullOrEmpty(state)) return null;

                return new StrataLiveSnapshot
                {
                    State            = state,
                    Phase            = GetString(live, "phase"),
                    Generated        = GetInt(live, "generated"),
                    PromptTokens     = GetInt(live, "prompt_tokens"),
                    PromptRead       = GetInt(live, "prompt_read"),
                    PromptTotal      = GetInt(live, "prompt_total"),
                    Reused           = GetInt(live, "reused"),
                    TokPerSec        = GetDouble(live, "tok_s"),
                    PrefillTokPerSec = GetDouble(live, "prefill_tok_s_mean"),
                    SampledAtUtc     = default,
                };
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? GetString(JsonElement obj, string name)
            => obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        private static int? GetInt(JsonElement obj, string name)
            => obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number
                && v.TryGetInt32(out int i) ? i : null;

        private static double? GetDouble(JsonElement obj, string name)
            => obj.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number
                ? v.GetDouble()
                : null;
    }
}