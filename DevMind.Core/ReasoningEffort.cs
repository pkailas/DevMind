// File: ReasoningEffort.cs  v1.1
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The reasoning_effort chat-template kwarg sent alongside enable_thinking=true, and
// the DevMind vocabulary that value is written in: low | medium | high | xhigh.
//
// Those four words are DevMind's, not a promise about any one model. Which of them a
// model accepts, which word goes on the wire for each, and what the model runs at when
// no effort is sent are properties of its chat template - no endpoint reports them -
// and they live in the table in ModelProfiles.cs. qwen4-35b-a3b-ultra (Strata) takes
// only low | high | xhigh and RAISES on medium; swift-1.5-iq3_xxs (Qwen3.8
// Flash-Next) takes low | medium | high | xhigh and sends xhigh for high;
// muse-glimmer-1.5 takes all four as they are and has no off switch. Read the table,
// never a model's name, before reasoning about an effort value (H-84).
//
// There is deliberately no default here. "No effort given" means send no
// reasoning_effort at all - enable_thinking only - so the model's or server's own
// default applies; devmind.json "reasoningEffort" is an explicit default when the
// operator sets one. devmind_task_start refuses an effort the model's row does not
// accept instead of remapping it.

using System;

namespace DevMind
{
    public static class ReasoningEffort
    {
        /// <summary>The DevMind vocabulary, lower case, in increasing effort. Which of these a
        /// given model accepts is that model's row in <see cref="ModelProfiles"/> - the list is
        /// the union over models, not any one template's.</summary>
        public static readonly string[] Allowed = { "low", "medium", "high", "xhigh" };

        /// <summary>"low, medium, high, xhigh" — for error messages and descriptions.</summary>
        public static string AllowedList => string.Join(", ", Allowed);

        /// <summary>
        /// Normalizes <paramref name="value"/> (trimmed, case-insensitive) to its lower-case
        /// form. Returns false for null/blank or anything outside <see cref="Allowed"/>.
        /// </summary>
        public static bool TryNormalize(string value, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrWhiteSpace(value)) return false;
            string v = value.Trim().ToLowerInvariant();
            if (Array.IndexOf(Allowed, v) < 0) return false;
            normalized = v;
            return true;
        }

        /// <summary>The normalized value, or null when it is absent or is not one of
        /// <see cref="Allowed"/>. Null means "no explicit effort": the request then carries
        /// enable_thinking only and the model's own default applies. There is no built-in
        /// default word (H-84) - a model that does not accept one is refused at job start
        /// rather than given a substitute.</summary>
        public static string NormalizeOrNull(string value)
            => TryNormalize(value, out string n) ? n : null;
    }
}
