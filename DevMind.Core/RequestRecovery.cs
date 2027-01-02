// File: RequestRecovery.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-87 — a failed model request must not end a whole job. Two small pieces of
// policy, kept apart from LlmClient and HeadlessSession so each can be read
// (and tested) on its own:
//
//   * RequestRetryPolicy — the pre-output retry safety net. When a chat POST
//     fails before any output arrived (no response at all, or a 502/503/504),
//     the same request is sent again after a short wait, at most twice. The
//     client's own header timeout is NOT retried: a server that never sends
//     headers ends the job ("model request timed out") instead of hiding a
//     stuck server behind three 10-minute waits. This
//     sits under the overflow-recovery path, which has its own attempt
//     counter: one send can recover from an overflow AND use retries.
//
//   * ConnectionLostGuard — a reply cut off mid-stream is thrown away exactly
//     like an H-85 length cut: nothing stored, no tool call runs, the next
//     request carries a harness note. Three in a row end the turn. It touches
//     no H-85 counter.

namespace DevMind
{
    /// <summary>
    /// Raised by <see cref="LlmClient"/> when a reply was cut off mid-stream:
    /// the socket died while reading, the stream ended with neither
    /// <c>[DONE]</c> nor a <c>finish_reason</c>, or a chunk carried a
    /// non-null top-level <c>error</c> (Basalt reports every failure after
    /// the headers that way, then <c>[DONE]</c>). The partial reply is
    /// discarded — no assistant message is stored and no tool call from it
    /// runs — and the headless loop continues with a harness note instead of
    /// ending the job. A distinct type so the loop can tell a lost reply from
    /// any other send failure (and the TUI can show it as the error it is).
    /// </summary>
    public sealed class ReplyLostException : System.IO.IOException
    {
        /// <summary>
        /// The short cause of the loss ("stream died mid-reply: …",
        /// "stream ended without [DONE] or a finish_reason", or
        /// "server error: …"). The headless loop writes the transcript
        /// line and the journal entry from this, once, in its catch.
        /// </summary>
        public string Cause { get; }

        public ReplyLostException(string message, string cause)
            : base(message)
        {
            Cause = cause;
        }

        public ReplyLostException(string message, string cause, System.Exception innerException)
            : base(message, innerException)
        {
            Cause = cause;
        }
    }

    /// <summary>
    /// The pre-output retry policy (H-87): at most <see cref="MaxRetries"/>
    /// re-sends of the same request, after <see cref="Delays"/> waits. Only
    /// failures before any output arrived qualify — a transport failure with
    /// no response at all, or a 502/503/504. Any other status (4xx, 500), a
    /// context overflow (its own path), the client's own header timeout
    /// (a server that never sends headers ends the job, it is not retried)
    /// and a cancellation the caller asked for are never retried.
    /// </summary>
    public static class RequestRetryPolicy
    {
        /// <summary>Retries after the first attempt (so at most 3 posts).</summary>
        public const int MaxRetries = 2;

        /// <summary>Wait before retry 1, then before retry 2.</summary>
        public static readonly System.TimeSpan[] Delays =
        {
            System.TimeSpan.FromSeconds(1),
            System.TimeSpan.FromSeconds(3),
        };

        /// <summary>True for a server status that may be transient (bad gateway,
        /// unavailable, gateway timeout). 500 is deliberately excluded: a server
        /// that answered with its own error is not a connection fault.</summary>
        public static bool IsRetriableStatus(int statusCode)
            => statusCode is 502 or 503 or 504;

        /// <summary>True when a failure that produced no response should be
        /// retried: an <see cref="System.Net.Http.HttpRequestException"/>
        /// (socket died, connection refused, response ended prematurely) —
        /// but never a cancellation, and never the client's own
        /// <see cref="System.Net.Http.HttpClient"/> timeout, which arrives as
        /// a <see cref="System.Threading.Tasks.TaskCanceledException"/> with
        /// the send's token un-cancelled. A server that never sends headers
        /// ends the job ("model request timed out"); retrying it would hide
        /// a stuck server behind three 10-minute waits.</summary>
        public static bool IsRetriableException(System.Exception ex, System.Threading.CancellationToken ct)
            => ex is System.Net.Http.HttpRequestException && !ct.IsCancellationRequested;

        /// <summary>Wait before the <paramref name="retryIndex"/>-th retry (0-based).
        /// Callers only retry while <paramref name="retryIndex"/> is below
        /// <see cref="MaxRetries"/>, so the index is always inside <see cref="Delays"/>.</summary>
        public static System.TimeSpan DelayFor(int retryIndex)
            => Delays[retryIndex];
    }

    /// <summary>
    /// Per-turn state for H-87 lost replies. Mirrors
    /// <see cref="ReplyLengthGuard"/>: a completed reply resets the
    /// consecutive count; three lost replies in a row end the turn. A reply
    /// lost is not a runaway — it touches no H-85 counter.
    /// </summary>
    public sealed class ConnectionLostGuard
    {
        /// <summary>Consecutive lost replies at which the turn ends with the error.</summary>
        public const int StopAfterConsecutiveLosses = 3;

        /// <summary>Replies this turn lost mid-stream.</summary>
        public int Losses { get; private set; }

        /// <summary>Lost replies in a row (reset by any reply that completes).</summary>
        public int ConsecutiveLosses { get; private set; }

        /// <summary>
        /// Records a lost reply. Returns true when the turn must stop: this was
        /// the <see cref="StopAfterConsecutiveLosses"/>-th loss in a row.
        /// </summary>
        public bool ObserveLoss()
        {
            Losses++;
            ConsecutiveLosses++;
            return ConsecutiveLosses >= StopAfterConsecutiveLosses;
        }

        /// <summary>Records a reply that completed normally: the consecutive count resets.</summary>
        public void ObserveComplete() => ConsecutiveLosses = 0;

        /// <summary>
        /// The harness note sent as the next request's message after a lost
        /// reply. The lost reply is thrown away completely — no tool call from
        /// it ran — so the model must not assume any of it happened.
        /// </summary>
        public static string Note() =>
            "[harness] the connection was lost during your previous reply; " +
            "nothing from it was used and no tool call from it ran; continue";

        /// <summary>Journal detail for a lost reply (RecordHarnessNote).</summary>
        public static string Detail(string cause, int consecutive) =>
            "reply lost mid-stream (" + cause + ")"
            + (consecutive >= StopAfterConsecutiveLosses
                ? $" — {consecutive} in a row, turn stopping with the error"
                : $" — {consecutive} in a row");

        /// <summary>Transcript line for a lost reply.</summary>
        public static string TranscriptLine(string cause, int consecutive) =>
            "[LLM] connection lost during the reply (" + cause + ")"
            + $" — {consecutive} in a row; the partial reply was discarded.";
    }
}
