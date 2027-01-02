// File: ILlmClient.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DevMind
{
    /// <summary>
    /// Abstraction over <see cref="LlmClient"/> for testability (C.1b TestBed)
    /// and Phase D CLI REPL (which cannot depend on the WPF-coupled concrete class).
    /// Exposes the members consumed by <see cref="LoopDriver"/> and
    /// <see cref="LoopHelpers"/>, plus the send/clear surface callers need to drive the loop.
    /// </summary>
    public interface ILlmClient
    {
        /// <summary>Parsed tool calls from the last LLM response; null when no tool calls were made.</summary>
        List<ToolCallResult> LastToolCalls { get; }

        /// <summary>True only when a /props body listed "video" under basalt.capabilities.
        /// LlmClient is false until detection parses /props; doubles that never detect
        /// keep the default (supported) so existing executor tests are unaffected.</summary>
        bool SupportsVideo => true;

        /// <summary>Server-reported context window size (n_ctx). 0 until detected.</summary>
        int ServerContextSize { get; }

        /// <summary>Hard history limit (server context minus response headroom). 0 until detected.</summary>
        int MaxPromptTokens { get; }

        /// <summary>Server-reported tokens-in-use from the last response (n_past). 0 until first response.</summary>
        int LastContextUsed { get; }

        /// <summary>cache_n from the last response's server timings — the prompt tokens the KV
        /// cache already held. 0 when the backend reports no cache_n, or when the count was
        /// reset with LastContextUsed (/new, compaction), so consumers omit any cached-share
        /// display rather than showing a stale figure.</summary>
        int LastCachedPromptTokens { get; }

        /// <summary>Generated-token count from the last response's server timings (predicted_n). 0 until first response.</summary>
        int LastGeneratedTokens { get; }

        /// <summary>Live running output-token count for the IN-PROGRESS response, read from each
        /// SSE chunk's <c>usage.completion_tokens</c>. Increments across content, reasoning, and
        /// tool_call chunks alike (unlike a content-delta counter). Reset to 0 at the start of each
        /// send; finalized to predicted_n at completion. 0 when the server does not report usage.</summary>
        int LiveGeneratedTokens { get; }

        /// <summary>Live running input-token count for the in-progress response, read from each SSE
        /// chunk's <c>usage.prompt_tokens</c>. 0 when the server does not report usage.</summary>
        int LivePromptTokens { get; }

        /// <summary>Server-true live generation rate (tokens/second) for the in-progress response,
        /// read from llama-server's per-chunk <c>timings.predicted_per_second</c> (request must set
        /// <c>timings_per_token</c>). Spec-decode aware. 0 when the server reports no per-chunk
        /// timings (e.g. vLLM), so callers fall back to a client wall-clock rate.</summary>
        double LiveTokensPerSecond { get; }

        /// <summary>Generation wall time in milliseconds from the last response's server timings (predicted_ms). 0 until first response.</summary>
        double LastGeneratedMs { get; }

        /// <summary>Prompt-token count from the last response's server timings (prompt_n). 0 until first response.</summary>
        int LastPromptTokens { get; }

        /// <summary>Server-reported token usage for the LAST model request, or null when that
        /// request returned no usage (server sent no timings/usage, the request failed, or the
        /// send was cancelled). Reset to null at the start of every send, so a request without
        /// usage can never re-add the previous request's counts.</summary>
        RequestUsage LastRequestUsage { get; }

        /// <summary>1-based index of the current user turn (incremented by <see cref="LlmClient.IncrementTurn"/>).</summary>
        int CurrentTurn { get; }

        /// <summary>The active system prompt (first message in conversation history), or null when none.</summary>
        string SystemPromptContent { get; }

        /// <summary>The most recent micro-compaction summary, or null when none has occurred.</summary>
        string LastCompactionSummary { get; }

        /// <summary>The raw assistant text from the last LLM response (content only, no TUI decorations).
        /// Set during <see cref="SendMessageAsync"/>. Null until the first response completes.</summary>
        string LastAssistantText { get; }

        /// <summary>The model's reasoning text from the last response, captured upstream of any
        /// display filtering (ThinkFilter / show_thinking are DISPLAY switches and never gate
        /// this). Empty string when the turn generated no reasoning — that absence is itself
        /// information for the training corpus. Set during <see cref="SendMessageAsync"/>.</summary>
        string LastReasoning { get; }

        /// <summary>Estimates total history token usage from conversation message lengths.</summary>
        int EstimateHistoryTokens();

        /// <summary>Injects a tool result message into conversation history. <paramref name="toolName"/>
        /// lets the ingest-capping policy exempt tools whose results must arrive verbatim (recall_cache).</summary>
        void AddToolResultMessage(string toolCallId, string content, string toolName = null);

        /// <summary>Stages an image (data: URI or raw base64) for the next
        /// <see cref="SendMessageAsync"/> call. Staged images accumulate — call once per
        /// image (e.g. each page of a PDF range) and the next send attaches all of them
        /// to that one message, consumed exactly once. Null/whitespace clears all staged
        /// images. Used by the TUI /image command.</summary>
        void StagePendingImage(string imageDataUri);

        /// <summary>Stages a user-attached image together with the path of its saved copy on
        /// disk (<see cref="SessionImageStore"/>), so the history message records where the
        /// image lives. <paramref name="savedPath"/> may be null (save failed). The default
        /// ignores the path — implementations that keep history override it.</summary>
        void StagePendingImage(string imageDataUri, string savedPath) => StagePendingImage(imageDataUri);

        /// <summary>As <see cref="StagePendingImage(string, string)"/>; a <paramref name="transient"/>
        /// image (the view_image tool's) is sent in exactly one request — the next one — and replaced
        /// by its placeholder at the start of the send after. The default ignores the flag —
        /// implementations that keep history override it.</summary>
        void StagePendingImage(string imageDataUri, string savedPath, bool transient) => StagePendingImage(imageDataUri, savedPath);

        /// <summary>As <see cref="StagePendingImage(string, string, bool)"/>, for a view_image PDF
        /// page: <paramref name="savedPath"/> is the PDF and <paramref name="page"/> the 1-based page
        /// it was rendered from (null for an ordinary image), so its placeholder can say how to
        /// render it again. The default ignores the page — implementations that keep history
        /// override it.</summary>
        void StagePendingImage(string imageDataUri, string savedPath, bool transient, int? page) => StagePendingImage(imageDataUri, savedPath, transient);

        /// <summary>As <see cref="StagePendingImage(string, string, bool, int?)"/>, for a user-attached
        /// PDF page: <paramref name="savedPath"/> is its saved PNG, <paramref name="page"/> its
        /// 1-based page and <paramref name="sourcePdf"/> the PDF it was rendered from, so its
        /// placeholder can name both. The default ignores the source — implementations that keep
        /// history override it.</summary>
        void StagePendingImage(string imageDataUri, string savedPath, bool transient, int? page, string sourcePdf) => StagePendingImage(imageDataUri, savedPath, transient, page);

        /// <summary>Replaces every image part in history with a text placeholder naming its
        /// saved copy, so images are not resent on later requests. Returns the number of
        /// images removed (0 when none remain). The default does nothing and returns 0 —
        /// implementations that keep history override it.</summary>
        int DropImagesFromHistory() => 0;

        /// <summary>Estimated prompt tokens still free for a message about to be sent with
        /// <paramref name="pendingText"/> and <paramref name="pendingImageCount"/> not-yet-staged
        /// images, after already-staged images and a reply reserve. The default returns null
        /// (unknown) — implementations that track context override it.</summary>
        int? EstimateFreeContextTokens(string pendingText, int pendingImageCount) => null;

       /// <summary>Streams a message to the LLM endpoint, invoking callbacks as tokens arrive.</summary>
        /// <param name="imageBase64">Optional base64-encoded image data (data: URI format). When provided,
        /// the message is sent as multimodal content with both text and image parts.</param>
        /// <param name="onToolCallStart">Called at most once per request, on the first streamed
        /// tool_calls delta. Null by default.</param>
        Task SendMessageAsync(
            string userMessage,
            Action<string> onToken,
            Action onComplete,
            Action<Exception> onError,
            bool deferCompression = false,
            string combinedSystemPrompt = null,
            CancellationToken cancellationToken = default,
            bool forceToolChoiceRequired = false,
            string imageBase64 = null,
            int maxTokens = 0,
            string taskScratchpad = null,
            Action onToolCallStart = null);

       /// <summary>Resets conversation history to the system prompt only.</summary>
        void ClearHistory(bool preserveScratchpad = false);

        /// <summary>
        /// Prepends messages into the conversation history (after the system prompt).
        /// Used by /resume to load prior session messages into context.
        /// </summary>
        void PrependMessages(string[] roles, string[] contents);
    }
}
