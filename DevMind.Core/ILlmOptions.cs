// File: ILlmOptions.cs  v1.3
// Copyright (c) iOnline Consulting LLC. All rights reserved.

namespace DevMind
{
    /// <summary>
    /// Runtime options contract for <see cref="LlmClient"/> and <see cref="AgenticExecutor"/>.
    /// Implementations must be long-lived shared instances (singleton or DI-scoped) — not copies.
    /// SystemPrompt in particular is written by the host layer during request processing to inject
    /// context; LlmClient reads it live. Passing a value-copy breaks that propagation contract.
    /// </summary>
    public interface ILlmOptions
    {
        string SystemPrompt { get; }
        string ModelName { get; }
        int RequestTimeoutMinutes { get; }
        int FirstTokenTimeoutMinutes { get; }
        bool ShowDebugOutput { get; }
        bool ShowContextBudget { get; }
        bool ShowLlmThinking { get; }

        /// <summary>The word sent as chat_template_kwargs.reasoning_effort when
        /// <see cref="ShowLlmThinking"/> is on. Null (the default) or blank sends NO
        /// reasoning_effort at all - enable_thinking only - so the model's or server's own
        /// default applies (H-84: there is no built-in default word, because "medium" was a
        /// Qwen3.8 template rule, not a universal one). A non-null value is sent as given;
        /// which words a model accepts, and the word each sends, is that model's row in
        /// <see cref="DevMind.ModelProfiles"/>, resolved by the caller (devmind_task_start
        /// refuses an effort the model does not accept). Ignored when thinking is off.
        /// Default-implemented so existing option types need not change.</summary>
        string ReasoningEffort => null;
        ContextEvictionMode ContextEviction { get; }
        int ManualContextSize { get; }
        LlmServerType ServerType { get; }
        string CustomContextEndpoint { get; }
        int MicroCompactThreshold { get; }

        /// <summary>Characters above which a tool result is nearline-capped at ingest (full text
        /// cached + spilled to the durable output dir, head+tail excerpt enters history). Non-positive
        /// falls back to the built-in default (8,000). Positive values below 6,000 are clamped up to
        /// 6,000 — the excerpt keeps a 4,000-char head and a 2,000-char tail, so a smaller threshold
        /// cannot produce a shorter excerpt than the original.</summary>
        int NearlineIngestThresholdChars { get; }
        bool MicroCompactSummarize { get; }
        bool MicroCompactBrainwash { get; }
        bool AlwaysConfirmPatch { get; }

        /// <summary>
        /// Whether the agent asks before mutating anything. Read ONCE per tool dispatch by
        /// AgenticExecutor, so a runtime flip lands at the next dispatch and never mid-batch.
        /// <c>Manual</c> implies <see cref="AlwaysConfirmPatch"/>.
        /// </summary>
        ApprovalMode ApprovalMode { get; }
        int AgenticLoopMaxDepth { get; }

        /// <summary>Context-window utilization limit (percent). When a round's context usage
        /// (n_past / n_ctx) reaches this, the loop pauses and asks before continuing.
        /// 0 disables the guard.</summary>
        int AgenticContextLimitPercent { get; }
    }
}
