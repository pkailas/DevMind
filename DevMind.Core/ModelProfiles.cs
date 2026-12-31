// File: ModelProfiles.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-84: the reasoning facts a model server cannot report, one row per model.
//
// DevMind used to send one chat_template_kwargs shape to every backend -
// { enable_thinking, reasoning_effort } with "medium" as the default - and "medium"
// is a Qwen3.8 Flash-Next rule, not a universal one: that template maps high to
// xhigh, injects a think-carefully line at xhigh, and injects NOTHING at medium.
// The models served now do not share it:
//
//   qwen4-35b-a3b-ultra (Strata)   accepts ONLY low | high | xhigh | off and RAISES
//                                  on anything else; defaults to high; no
//                                  think-carefully text. Strata would silently map
//                                  DevMind's "medium" to "high" - the refusal below
//                                  is what stops that happening quietly. ("off" is
//                                  enable_thinking:false in DevMind's vocabulary, so
//                                  it is not an effort word here.)
//   swift-1.5-iq3_xxs (Qwen3.8)    accepts low | medium | xhigh, maps high to xhigh,
//                                  defaults to xhigh when the kwarg is absent, and
//                                  its server enforces an 8000-token reasoning
//                                  budget (ceiling 12000).
//   muse-glimmer-1.5 (llama.cpp)   accepts EXACTLY low | medium | high | xhigh and
//                                  RAISES (HTTP 500) on anything else; defaults to
//                                  xhigh when the kwarg is absent; and IGNORES
//                                  enable_thinking - there is no off switch, so
//                                  enable_thinking:false alone would run at xhigh.
//                                  The row's ThinkingOffEffort ("low") is sent with it.
//                                  Its servers report their own --alias ("007", ...),
//                                  which reaches this row through modelProfileAliases.
//
// Neither /props nor /v1/models reports the accepted levels or the default, so the
// facts a server cannot tell us live here, keyed by the id the server reports (the
// /v1/models id, falling back to /props model_alias). Everything the server DOES
// report stays out of the table - the context window is read from /props
// (LlmClient.DetectContextSizeAsync), not guessed here.
//
// The rules this table drives (enforced at devmind_task_start, see
// AgentTaskTools.ResolveReasoningProfile):
//   * no effort given -> send NO reasoning_effort (enable_thinking only), so the
//     model's own default applies;
//   * thinking off -> enable_thinking:false and no effort, EXCEPT on a row with a
//     ThinkingOffEffort (a template with no off switch): that word goes with it on every
//     request (LlmClient.BuildTemplateKwargs), and the [MODEL] line says so;
//   * an effort the row does not accept -> the job start is REFUSED, naming the id
//     and the accepted words. Never remapped silently;
//   * an id with no row -> refused when thinking is on, and devmind.json
//     "modelProfileAliases" maps an unknown id (a GGUF path, say) onto a known one.
//
// H-84 follow-up: a job that names NO effort can still be given one by devmind.json -
// "reasoningEffortByModel" for that model, else the global "reasoningEffort", else nothing
// (the model's own default). A per-model entry exists because one global word cannot fit two
// templates: "medium" is what swift-1.5-iq3_xxs wants and what qwen4-35b-a3b-ultra refuses.
// A word that came from the file is refused NAMING THE FILE KEY ("omit reasoning_effort" is not
// advice when the file keeps supplying the word), and the [MODEL] line says where the word came
// from; a word the request named keeps the original refusal text.

using System;
using System.Collections.Generic;

namespace DevMind
{
    /// <summary>
    /// One row of <see cref="ModelProfiles"/>: the model id as the server reports it,
    /// the effort words it accepts and the word each one sends, plus three
    /// informational notes (its own default, whether the backend sends
    /// reasoning_sent_back, and its reasoning budget). Nothing reads the notes to
    /// build a request - they exist so the operator, and the refusal text, can see
    /// what the table knows about the model without re-reading the server's logs.
    /// </summary>
    public sealed class ModelProfile
    {
        private readonly Dictionary<string, string> _wire;

        /// <param name="id">The model id the server reports (/v1/models id, else
        /// /props model_alias). The key the table is looked up by.</param>
        /// <param name="name">Short display name for the job-start transcript line.</param>
        /// <param name="accepted">DevMind effort words this model accepts, in increasing
        /// effort. Anything else is refused at job start.</param>
        /// <param name="sent">The word put on the wire for each accepted word, position
        /// for position (Swift sends "xhigh" for "high"; Qwen4 is the identity).</param>
        /// <param name="modelDefault">What the model/template runs at when no effort is
        /// sent. Informational.</param>
        /// <param name="reasoningSentBack">Whether the backend echoes reasoning back
        /// (prompt reuse). Informational.</param>
        /// <param name="reasoningBudget">The reasoning budget in force. Informational.</param>
        /// <param name="thinkingOffEffort">The accepted word to send while thinking is off, for a
        /// template with no off switch. Null (every other model) sends none.</param>
        public ModelProfile(string id, string name, string[] accepted, string[] sent,
            string modelDefault, string reasoningSentBack, string reasoningBudget,
            string thinkingOffEffort = null)
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("A profile needs the model id the server reports.", nameof(id));
            if (accepted == null || accepted.Length == 0)
                throw new ArgumentException("A profile needs at least one accepted effort word.", nameof(accepted));
            if (sent == null || sent.Length != accepted.Length)
                throw new ArgumentException("accepted and sent must pair up one-for-one.", nameof(sent));

            Id = id.Trim();
            Name = string.IsNullOrWhiteSpace(name) ? Id : name.Trim();
            Accepted = (string[])accepted.Clone();
            _wire = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < accepted.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(accepted[i]) || string.IsNullOrWhiteSpace(sent[i]))
                    throw new ArgumentException("Every effort word and its wire form must be non-blank.");
                _wire[accepted[i].Trim()] = sent[i].Trim();
            }
            ModelDefault = modelDefault;
            ReasoningSentBack = reasoningSentBack;
            ReasoningBudget = reasoningBudget;
            if (thinkingOffEffort != null && !Accepts(thinkingOffEffort))
                throw new ArgumentException("The thinking-off effort must be an accepted word.", nameof(thinkingOffEffort));
            ThinkingOffEffort = WireWord(thinkingOffEffort);
        }

        /// <summary>The model id this row is keyed by.</summary>
        public string Id { get; }

        /// <summary>Short display name (the job-start transcript line).</summary>
        public string Name { get; }

        /// <summary>The DevMind effort words this model accepts, in increasing effort.</summary>
        public IReadOnlyList<string> Accepted { get; }

        /// <summary>What the model runs at when no effort is sent. Informational.</summary>
        public string ModelDefault { get; }

        /// <summary>Whether the backend sends reasoning back for prompt reuse. Informational.</summary>
        public string ReasoningSentBack { get; }

        /// <summary>The reasoning budget in force on this model's server. Informational.</summary>
        public string ReasoningBudget { get; }

        /// <summary>The wire word sent as reasoning_effort while thinking is OFF, for a model whose
        /// template ignores enable_thinking:false and would otherwise run at its default. Null =
        /// the model has a real off switch, so no effort is sent.</summary>
        public string ThinkingOffEffort { get; }

        /// <summary>"low, high, xhigh" - for refusal messages and tool descriptions.</summary>
        public string AcceptedList => string.Join(", ", Accepted);

        /// <summary>True when <paramref name="word"/> (case-insensitive, trimmed) is one of
        /// <see cref="Accepted"/>.</summary>
        public bool Accepts(string word)
            => !string.IsNullOrWhiteSpace(word) && _wire.ContainsKey(word.Trim());

        /// <summary>The word to send for <paramref name="word"/>, or null when this profile
        /// does not accept it - callers refuse, they never substitute.</summary>
        public string WireWord(string word)
            => Accepts(word) ? _wire[word.Trim()] : null;
    }

    /// <summary>
    /// The per-model reasoning table. One row per served model, keyed by the id the
    /// server reports; <see cref="Find"/> applies devmind.json "modelProfileAliases"
    /// so a server whose id is not a row (a GGUF path, a renamed alias) can reuse one.
    /// Adding a model means adding a row here - there is no inference from a model
    /// name, because the accepted levels are a property of the chat template and no
    /// endpoint reports them.
    /// </summary>
    public static class ModelProfiles
    {
        /// <summary>Strata's Qwen4-35B-A3B. Template accepts low | high | xhigh | off and
        /// raises on anything else; defaults to high; no think-carefully text.</summary>
        public static readonly ModelProfile Qwen4_35B_A3B = new ModelProfile(
            "qwen4-35b-a3b-ultra",
            "Qwen4-35B-A3B",
            new[] { "low", "high", "xhigh" },
            new[] { "low", "high", "xhigh" },
            "high",
            "needed for prompt reuse; DevMind drops it, the Strata local patch puts it back",
            "none configured");

        /// <summary>Swift's Qwen3.8 Flash-Next. Template accepts low | medium | xhigh, maps
        /// high to xhigh, defaults to xhigh when the kwarg is absent; the server enforces
        /// an 8000-token reasoning budget (ceiling 12000).</summary>
        public static readonly ModelProfile Swift_Qwen38_FlashNext = new ModelProfile(
            "swift-1.5-iq3_xxs",
            "Qwen3.8-Flash-Next",
            new[] { "low", "medium", "high", "xhigh" },
            new[] { "low", "medium", "xhigh", "xhigh" },
            "xhigh",
            "not needed",
            "8000 tokens enforced by the server (ceiling 12000)");

        /// <summary>Meta's Muse Glimmer 1.5. Template accepts exactly low | medium | high | xhigh
        /// ("Reasoning strength" 8 / 32 / 256 / 512) and raises on anything else, defaults to
        /// xhigh, and ignores enable_thinking: "low" is the closest thing to off.</summary>
        public static readonly ModelProfile MuseGlimmer15 = new ModelProfile(
            "muse-glimmer-1.5",
            "Muse-Glimmer-1.5",
            new[] { "low", "medium", "high", "xhigh" },
            new[] { "low", "medium", "high", "xhigh" },
            "xhigh",
            "not verified",
            "not verified",
            thinkingOffEffort: "low");

        /// <summary>Every row, in the order they were added.</summary>
        public static readonly IReadOnlyList<ModelProfile> All =
            new ModelProfile[] { Qwen4_35B_A3B, Swift_Qwen38_FlashNext, MuseGlimmer15 };

        /// <summary>The row whose <see cref="ModelProfile.Id"/> matches
        /// <paramref name="modelId"/> (case-insensitive, trimmed), or null. Aliases are NOT
        /// applied - see <see cref="Find(string, IDictionary{string,string})"/>.</summary>
        public static ModelProfile FindById(string modelId)
        {
            if (string.IsNullOrWhiteSpace(modelId)) return null;
            string id = modelId.Trim();
            foreach (ModelProfile profile in All)
                if (string.Equals(profile.Id, id, StringComparison.OrdinalIgnoreCase))
                    return profile;
            return null;
        }

        /// <summary>devmind.json "modelProfileAliases": a server-reported id mapped onto a
        /// known row's id. Empty when the key is absent, the file is unreadable, or a value
        /// is blank.</summary>
        public static IDictionary<string, string> ConfiguredAliases()
        {
            try
            {
                return TuiConfig.Load().ModelProfileAliases ?? EmptyAliases();
            }
            catch
            {
                return EmptyAliases();
            }
        }

        private static IDictionary<string, string> EmptyAliases()
            => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The devmind.json key names, so the refusal text and the [MODEL] line name the
        /// same key the operator has to edit.</summary>
        public const string GlobalEffortKey = "reasoningEffort";
        public const string PerModelEffortKey = "reasoningEffortByModel";

        /// <summary>The effort source used when the REQUEST named the word - the only source that
        /// is not a devmind.json key (see <see cref="GlobalEffortKey"/> /
        /// <see cref="PerModelEffortKey"/>).</summary>
        public const string RequestSource = "request";

        /// <summary>devmind.json "reasoningEffortByModel": the operator's per-model default effort
        /// for this model, if the file names one.
        ///
        /// Lookup order, documented because both keys can be present: the id the SERVER reported
        /// first, then - when that id was mapped through "modelProfileAliases" - the ROW's own id,
        /// so a single entry keyed on a row covers every alias that points at it. Exact and
        /// case-insensitive, one hop, no substring matching (the same rule as the alias map itself):
        /// a guess here would put one model's effort on another.
        ///
        /// The word comes back as the file spells it (TuiConfig trims and normalizes it at parse and
        /// drops a word outside the DevMind vocabulary); whether this model's row ACCEPTS it is the
        /// caller's decision. The source a refusal or a [MODEL] line names is the KEY
        /// (<see cref="PerModelEffortKey"/>), never the file's own entry key: the operator edits the
        /// key, and "from devmind.json &quot;swift-1.5-iq3_xxs&quot;" would name a model, not a setting.</summary>
        public static bool TryConfiguredEffort(string modelId, ModelProfile profile,
            IDictionary<string, string> byModel, out string word)
        {
            word = null;
            if (byModel == null || byModel.Count == 0) return false;
            if (TryEntry(byModel, modelId, out word)) return true;
            if (profile != null && TryEntry(byModel, profile.Id, out word)) return true;
            return false;
        }

        /// <summary>One entry of the per-model map. Scanned rather than indexed so the match does
        /// not depend on the caller's comparer or on keys the file left padded.</summary>
        private static bool TryEntry(IDictionary<string, string> byModel, string key, out string word)
        {
            word = null;
            if (string.IsNullOrWhiteSpace(key)) return false;
            string k = key.Trim();
            foreach (KeyValuePair<string, string> e in byModel)
            {
                if (e.Key == null || e.Value == null) continue;
                if (!string.Equals(e.Key.Trim(), k, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(e.Value)) continue;
                word = e.Value.Trim();
                return true;
            }
            return false;
        }

        /// <summary>The row for <paramref name="modelId"/>, through the configured aliases
        /// when the id itself has no row. One alias hop and no substring matching: a
        /// guess here would apply the wrong model's rules to every request.</summary>
        public static ModelProfile Find(string modelId) => Find(modelId, ConfiguredAliases());

        /// <summary>The row for <paramref name="modelId"/> against an explicit alias map
        /// (the test seam; production uses <see cref="Find(string)"/>).</summary>
        public static ModelProfile Find(string modelId, IDictionary<string, string> aliases)
        {
            ModelProfile direct = FindById(modelId);
            if (direct != null) return direct;
            if (aliases != null && !string.IsNullOrWhiteSpace(modelId)
                && aliases.TryGetValue(modelId.Trim(), out string aliased)
                && !string.IsNullOrWhiteSpace(aliased))
                return FindById(aliased);
            return null;
        }

        /// <summary>The word to put on the wire for <paramref name="effort"/>, or null when
        /// no explicit effort was asked for (the model's/server's default then applies).
        /// A model with no row sends its word unchanged - there is nothing to map through -
        /// and the job-start refusal is what keeps an unaccepted word out of that branch.</summary>
        public static string WireWord(string modelId, string effort) => WireWord(Find(modelId), effort);

        /// <summary>Same, for a caller that already resolved the row (no second config read).</summary>
        public static string WireWord(ModelProfile profile, string effort)
        {
            if (string.IsNullOrWhiteSpace(effort)) return null;
            return profile == null ? effort.Trim() : profile.WireWord(effort);
        }

        /// <summary>The id as a message should show it: what the server reported, or a
        /// placeholder when it reported nothing at all.</summary>
        internal static string Display(string modelId)
            => string.IsNullOrWhiteSpace(modelId) ? "(the server reported no model id)" : modelId.Trim();

        /// <summary>Refusal: the row exists but does not accept the word the REQUEST named.</summary>
        public static string UnacceptedEffortError(string modelId, ModelProfile profile, string word)
            => $"{Display(modelId)} accepts {profile.AcceptedList}; got '{word}'. Nothing is remapped - " +
               $"pass one of the accepted words, or omit reasoning_effort to use this model's own " +
               $"default ({profile.ModelDefault}).";

        /// <summary>Refusal: the row does not accept a word that came from devmind.json rather than
        /// from the request. It has to say where the word came from, because the request-side advice
        /// cannot work here: "omit reasoning_effort" leaves the file's word in place, so the same
        /// start is refused again (review job-50 hit exactly that loop). The advice is therefore the
        /// three things that DO change the word: a per-model entry, the global key, or an explicit
        /// reasoning_effort on the call.</summary>
        public static string ConfiguredEffortError(string modelId, ModelProfile profile, string word, string configKey)
        {
            string id = Display(modelId);
            string fix = string.Equals(configKey, PerModelEffortKey, StringComparison.OrdinalIgnoreCase)
                ? $"change the \"{PerModelEffortKey}\" entry for {id}, change \"{GlobalEffortKey}\", " +
                  "or pass reasoning_effort explicitly."
                : $"set \"{PerModelEffortKey}\": {{\"{id}\": \"<word>\"}}, change \"{GlobalEffortKey}\", " +
                  "or pass reasoning_effort explicitly.";
            return $"{id} accepts {profile.AcceptedList}; got '{word}' from devmind.json \"{configKey}\". " +
                   $"Nothing is remapped - {fix}";
        }

        /// <summary>Refusal: thinking was asked for on a model with no row. <paramref name="backend"/>
        /// names the chosen backend so the refusal says which server's model has no row;
        /// null (legacy / in-process) keeps the original wording.</summary>
        public static string UnknownProfileError(string modelId, string backend = null)
        {
            string prefix = !string.IsNullOrWhiteSpace(backend)
                && !string.Equals(backend, "default", StringComparison.OrdinalIgnoreCase)
                ? $"backend '{backend}': " : "";
            if (string.IsNullOrWhiteSpace(modelId))
                return prefix + "no reasoning profile for model '(the server reported no model id)': there is no " +
                       "id to add a row for or to alias, so check what the server reports (/v1/models " +
                       "id, else /props model_alias), or start with think:false";
            string id = Display(modelId);
            return prefix + $"no reasoning profile for model '{id}': add one to ModelProfiles, map it with " +
                   $"devmind.json \"modelProfileAliases\": {{\"{id}\": \"<known id>\"}}, or start with think:false";
        }



        /// <summary>The one job-start transcript line when thinking is OFF on a model with no
        /// row: allowed (enable_thinking:false only), but said out loud.</summary>
        public static string UnknownProfileWarning(string modelId)
        {
            if (string.IsNullOrWhiteSpace(modelId))
            {
                // Same rule as UnknownProfileError: the placeholder must not be pasted into the JSON
                // example - there is no id to add a row for, and no id to alias. Thinking is already
                // off here, so the advice is to make the server report an id; a profile can only be
                // chosen once there is one to choose with.
                return "[MODEL] (the server reported no model id) -> no reasoning profile; thinking is " +
                       "off, so no reasoning_effort is sent. No profile can be chosen while the server " +
                       "reports no id, so thinking stays off until it reports one (/v1/models id, else " +
                       "/props model_alias).";
            }

            string id = Display(modelId);
            return $"[MODEL] {id} -> no reasoning profile; thinking is off, so no reasoning_effort " +
                   $"is sent. Add a row to ModelProfiles, or map this id with devmind.json " +
                   $"\"modelProfileAliases\": {{\"{id}\": \"<known id>\"}}, before starting a job with think:true.";
        }

        /// <summary>The one job-start transcript line:
        /// "[MODEL] &lt;id&gt; -&gt; profile &lt;name&gt;; effort &lt;word sent&gt;" while thinking is on,
        /// "... ; server default" when it is on with no explicit effort, and
        /// "... ; thinking off, no effort sent" when it is off (naming no word that is never
        /// read would be worse than saying so) - or, on a row with a
        /// <see cref="ModelProfile.ThinkingOffEffort"/>, "... ; thinking cannot be turned off on
        /// this model, effort &lt;word&gt; sent".
        ///
        /// <paramref name="configKey"/> names the devmind.json key the word came from, when it did
        /// NOT come from the request - "effort medium (devmind.json reasoningEffortByModel)" - so
        /// the operator can see which line of the file decided it and edit that one. Null (or the
        /// <see cref="RequestSource"/>) leaves the line as it was. Null when the server reported no
        /// model id, so there is nothing to key a row on.</summary>
        public static string TranscriptLine(string modelId, ModelProfile profile, string sentWord,
            bool thinking = true, string configKey = null, string backend = null)
        {
            if (string.IsNullOrWhiteSpace(modelId)) return null;
            string effort;
            if (!thinking)
                effort = profile?.ThinkingOffEffort == null
                    ? "thinking off, no effort sent"
                    : $"thinking cannot be turned off on this model, effort {profile.ThinkingOffEffort} sent";
            else if (string.IsNullOrWhiteSpace(sentWord))
                effort = "effort server default";   // no word to name; the model's own default applies
            else
                effort = "effort " + sentWord.Trim()
                    + (string.IsNullOrWhiteSpace(configKey) || configKey == RequestSource
                        ? ""
                        : $" (devmind.json {configKey.Trim()})");
            string line = $"[MODEL] {modelId.Trim()} -> profile {(profile == null ? "<none>" : profile.Name)}; {effort}";
            // Named backends name themselves; the legacy implicit backend keeps the old line.
            if (!string.IsNullOrWhiteSpace(backend)
                && !string.Equals(backend, "default", StringComparison.OrdinalIgnoreCase))
                line += $" (backend: {backend.Trim()})";
            return line;
        }

        /// <summary>Backend-aware variant of <see cref="UnknownProfileWarning"/>: prefixes the
        /// backend name when it is a named (non-default) backend; otherwise identical.</summary>
        public static string UnknownProfileWarning(string modelId, string backend = null)
        {
            string warning = UnknownProfileWarning(modelId);
            if (!string.IsNullOrWhiteSpace(backend)
                && !string.Equals(backend, "default", StringComparison.OrdinalIgnoreCase)
                && warning != null)
                return warning + $" (backend: {backend.Trim()})";
            return warning;
        }
    }
}
