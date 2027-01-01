// File: ReplyLengthGuard.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-85 — cut off a runaway model reply inside a single iteration. Every other loop
// guard works BETWEEN iterations; nothing stopped one reply that streamed for ten
// minutes and 103,000 tokens (job-153). This is deliberately a plain length limit,
// not a repetition detector: when LlmClient.LiveGeneratedTokens for the current reply
// passes the configured cap, only that reply is cancelled (through a per-reply token
// source linked to the turn's), the turn goes on, and the next request carries a
// harness note telling the model to take one small step instead. Three consecutive
// cut-offs end the turn as incomplete.
//
// LiveGeneratedTokens is the only counter that advances on reasoning, content AND
// streamed tool-call arguments (the last never passes through onToken). On backends
// that send live usage it is the server's own count; Basalt sends no live usage, so
// there it is a count of token-bearing chunks — somewhat below the real token count.
// That is accurate enough for a runaway ceiling: the cap is a tripwire, not a meter.

using System.Globalization;

namespace DevMind
{
    /// <summary>
    /// Per-turn state for H-85. HeadlessSession observes a completed reply
    /// (<see cref="ObserveComplete"/>, resets the consecutive count) and a limit cut
    /// (<see cref="ObserveCutoff"/>, counts it and reports whether the turn must stop).
    /// A reply cut by an override steer is neither: it is not a runaway, so it touches
    /// neither counter.
    /// </summary>
    public sealed class ReplyLengthGuard
    {
        /// <summary>The devmind.json "maxReplyTokens" default.</summary>
        public const int DefaultMaxReplyTokens = 30_000;

        /// <summary>Consecutive cut-offs at which the turn ends as incomplete.</summary>
        public const int StopAfterConsecutiveCutoffs = 3;

        /// <summary>Incomplete reason (AgentJob.IncompleteReasons) when the turn stops here.</summary>
        public const string EndReason = "runaway_reply";

        /// <summary>The cap in force; &lt;= 0 means no limit.</summary>
        public int Limit { get; }

        /// <summary>Replies this turn cut off by the length limit.</summary>
        public int Cutoffs { get; private set; }

        /// <summary>Cut-offs in a row (reset by any reply that completes).</summary>
        public int ConsecutiveCutoffs { get; private set; }

        public ReplyLengthGuard(int limit)
        {
            Limit = limit;
        }

        /// <summary>True when the reply that just generated <paramref name="liveTokens"/>
        /// tokens passes the limit. A prompt-processing phase with no tokens yet never
        /// reaches this (0 is not over any positive limit).</summary>
        public bool ExceedsLimit(int liveTokens) => Limit > 0 && liveTokens > Limit;

        /// <summary>
        /// Records a limit cut. Returns true when the turn must stop: this was the
        /// <see cref="StopAfterConsecutiveCutoffs"/>-th cut-off in a row.
        /// </summary>
        public bool ObserveCutoff()
        {
            Cutoffs++;
            ConsecutiveCutoffs++;
            return ConsecutiveCutoffs >= StopAfterConsecutiveCutoffs;
        }

        /// <summary>Records a reply that completed normally: the consecutive count resets.</summary>
        public void ObserveComplete() => ConsecutiveCutoffs = 0;

        /// <summary>
        /// The harness note sent as the next request's message after a cut reply. The
        /// cut reply is thrown away completely — no tool call from it ran — so the
        /// model must not assume any of it happened.
        /// </summary>
        public static string Note(int tokensCutAfter, int limit)
        {
            var culture = CultureInfo.InvariantCulture;
            return "[harness] Your previous reply was cut off after about "
                + tokensCutAfter.ToString("N0", culture)
                + " tokens (limit " + limit.ToString("N0", culture)
                + "); nothing from it was used and no tool call from it ran. "
                + "Take one small next step now. To write a large file, write it in several parts "
                + "with create_file first, then append_file for the rest.";
        }

        /// <summary>Journal detail for a cut reply (RecordHarnessNote).</summary>
        public static string Detail(int tokensCutAfter, int limit, int consecutive)
        {
            var culture = CultureInfo.InvariantCulture;
            return "reply cut off after about " + tokensCutAfter.ToString("N0", culture)
                + " tokens (limit " + limit.ToString("N0", culture) + ")"
                + (consecutive >= StopAfterConsecutiveCutoffs
                    ? $" — {consecutive} in a row, turn stopping as {EndReason}"
                    : $" — {consecutive} in a row");
        }

        /// <summary>Transcript line for a cut reply.</summary>
        public static string TranscriptLine(int tokensCutAfter, int limit, int consecutive)
        {
            var culture = CultureInfo.InvariantCulture;
            return "[GUARD] reply cut off after about " + tokensCutAfter.ToString("N0", culture)
                + " tokens (limit " + limit.ToString("N0", culture) + ")"
                + $" — {consecutive} in a row; the reply was discarded.";
        }
    }
}
