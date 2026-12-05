// File: ModelProfilesTests.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// H-84: the per-model reasoning table. One row per served model, holding ONLY what the
// server cannot report - the effort words it accepts, the word each sends, and three
// informational notes. These tests pin the two rows that exist today (qwen4-35b-a3b-ultra
// on Strata, swift-1.5-iq3_xxs / Qwen3.8 Flash-Next on Swift), the devmind.json
// "modelProfileAliases" map that lets an unlisted id reuse a row, the wire-word mapping
// (Swift sends "xhigh" for "high"; Qwen4 is the identity), and the exact refusal / warning
// / transcript wording devmind_task_start and the job transcript use.
//
// H-84 follow-up: devmind.json "reasoningEffortByModel", the per-model default effort - how it
// is parsed (trimmed keys and values, a word outside the vocabulary dropped with a warning), the
// order it is matched in (the id the server reported, then the row the id was aliased onto), and
// the source-aware refusal that names the key a refused word came from, because "omit
// reasoning_effort" cannot help when the file keeps supplying the word.
//
// The end-to-end halves - a refused start, the request JSON with and without
// reasoning_effort, the [MODEL] transcript line - live in
// DevMind.McpServer.Tests/ModelProfileJobStartTests.cs.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace DevMind.Core.Tests
{
    public class ModelProfilesTests
    {
        private const string Qwen4Id = "qwen4-35b-a3b-ultra";
        private const string SwiftId = "swift-1.5-iq3_xxs";

        private static IDictionary<string, string> Aliases(params (string from, string to)[] pairs)
            => pairs.ToDictionary(p => p.from, p => p.to, StringComparer.OrdinalIgnoreCase);

        // ── the rows themselves ──────────────────────────────────────────────

        [Theory]
        [InlineData(Qwen4Id)]
        [InlineData("QWEN4-35B-A3B-ULTRA")]   // case-insensitive: servers vary the spelling
        [InlineData("  " + Qwen4Id + "  ")]   // and pad
        [InlineData(SwiftId)]
        public void FindById_MatchesTheReportedId_CaseInsensitively(string id)
            => Assert.NotNull(ModelProfiles.FindById(id));

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("llama-3-8b-q4_k_m")]
        [InlineData("qwen4")]                       // no substring matching
        [InlineData("strata-q4-lite")]              // the launcher's alias, not the served id
        public void FindById_WithoutARow_ReturnsNull(string? id)
            => Assert.Null(ModelProfiles.FindById(id));

        [Fact]
        public void Qwen4_AcceptsLowHighXhigh_AndSendsTheSameWords()
        {
            ModelProfile p = ModelProfiles.Qwen4_35B_A3B;

            Assert.Equal(Qwen4Id, p.Id);
            Assert.Equal(new[] { "low", "high", "xhigh" }, p.Accepted);
            Assert.Equal("low, high, xhigh", p.AcceptedList);
            Assert.Equal("high", p.ModelDefault);

            Assert.True(p.Accepts("low"));
            Assert.True(p.Accepts("HIGH"));
            Assert.False(p.Accepts("medium"));   // the word that used to be sent to every model
            Assert.False(p.Accepts("off"));      // a template value, not a DevMind effort word
            Assert.False(p.Accepts("turbo"));

            Assert.Equal("low", p.WireWord("low"));
            Assert.Equal("high", p.WireWord("high"));
            Assert.Equal("xhigh", p.WireWord("xhigh"));
            Assert.Null(p.WireWord("medium"));   // refused by the caller, never substituted
        }

        [Fact]
        public void Swift_AcceptsLowMediumHighXhigh_AndSendsXhighForHigh()
        {
            ModelProfile p = ModelProfiles.Swift_Qwen38_FlashNext;

            Assert.Equal(SwiftId, p.Id);
            Assert.Equal(new[] { "low", "medium", "high", "xhigh" }, p.Accepted);
            Assert.Equal("xhigh", p.ModelDefault);

            Assert.Equal("low", p.WireWord("low"));
            Assert.Equal("medium", p.WireWord("medium"));
            Assert.Equal("xhigh", p.WireWord("high"));      // the template maps high to xhigh
            Assert.Equal("xhigh", p.WireWord("xhigh"));
            Assert.Null(p.WireWord("turbo"));
        }

        [Fact]
        public void EveryRow_CarriesTheThreeInformationalNotes()
        {
            foreach (ModelProfile p in ModelProfiles.All)
            {
                Assert.False(string.IsNullOrWhiteSpace(p.Name));
                Assert.False(string.IsNullOrWhiteSpace(p.ModelDefault));
                Assert.False(string.IsNullOrWhiteSpace(p.ReasoningSentBack));
                Assert.False(string.IsNullOrWhiteSpace(p.ReasoningBudget));
                Assert.Contains(p, ModelProfiles.All);
            }

            // The notes are what the table knows that a server cannot tell us.
            Assert.Contains("prompt reuse", ModelProfiles.Qwen4_35B_A3B.ReasoningSentBack);
            Assert.Equal("none configured", ModelProfiles.Qwen4_35B_A3B.ReasoningBudget);
            Assert.Equal("not needed", ModelProfiles.Swift_Qwen38_FlashNext.ReasoningSentBack);
            Assert.Contains("8000", ModelProfiles.Swift_Qwen38_FlashNext.ReasoningBudget);
        }

        [Fact]
        public void Ctor_RejectsARowWhoseWordsAndWireFormsDoNotPairUp()
            => Assert.Throws<ArgumentException>(() => new ModelProfile(
                "x", "X", new[] { "low", "high" }, new[] { "low" }, "low", "n", "n"));

        // ── WireWord: the one step between a DevMind word and the request ────

        [Theory]
        [InlineData(Qwen4Id, "high", "high")]
        [InlineData(Qwen4Id, "xhigh", "xhigh")]
        [InlineData(SwiftId, "high", "xhigh")]
        [InlineData(SwiftId, "medium", "medium")]
        [InlineData(SwiftId, " XHIGH ", "xhigh")]
        public void WireWord_MapsThroughTheModelsRow(string modelId, string effort, string expected)
            => Assert.Equal(expected, ModelProfiles.WireWord(modelId, effort));

        [Theory]
        [InlineData(Qwen4Id, null)]
        [InlineData(Qwen4Id, "")]
        [InlineData(Qwen4Id, "   ")]
        public void WireWord_WithoutAnExplicitEffort_IsNull(string modelId, string? effort)
            => Assert.Null(ModelProfiles.WireWord(modelId, effort));

        [Fact]
        public void WireWord_AProfileThatDoesNotAcceptTheWord_IsNull_NeverASubstitute()
            => Assert.Null(ModelProfiles.WireWord(Qwen4Id, "medium"));

        [Fact]
        public void WireWord_WithNoProfile_SendsTheWordUnchanged()
        {
            // There is no row to map through, so nothing is remapped. devmind_task_start refuses
            // a thinking job on an unlisted id before it gets here; this is the shape for a job
            // started inside the process (AgentJobManager.Start with no model id).
            Assert.Equal("high", ModelProfiles.WireWord("some-unlisted-model", " high "));
            Assert.Null(ModelProfiles.WireWord("some-unlisted-model", null));
        }

        // ── the devmind.json alias map ───────────────────────────────────────

        [Fact]
        public void Find_AliasMapsAnUnlistedIdOntoAKnownRow()
        {
            // A llama.cpp server reports the GGUF path as its id; the alias reuses the Qwen4 row.
            string gguf = @"G:\models\Qwen4-35B-A3B-Ultra-Q8_0.gguf";
            Assert.Null(ModelProfiles.FindById(gguf));
            Assert.Null(ModelProfiles.Find(gguf, Aliases()));

            Assert.Equal(ModelProfiles.Qwen4_35B_A3B.Id,
                ModelProfiles.Find(gguf, Aliases((gguf, Qwen4Id))).Id);
        }

        [Fact]
        public void Find_AliasIsExactAndCaseInsensitive_NeverASubstring()
        {
            var aliases = Aliases((Qwen4Id.ToUpperInvariant(), SwiftId));

            // The row's own id still wins over an alias, whatever case it is written in.
            Assert.Equal(Qwen4Id, ModelProfiles.Find(Qwen4Id, aliases).Id);
            // An id that merely CONTAINS a known id is not matched.
            Assert.Null(ModelProfiles.Find("prefix-" + Qwen4Id + "-suffix", Aliases()));
            // An alias pointing at an id with no row resolves to nothing, not to a guess.
            Assert.Null(ModelProfiles.Find("x.gguf", Aliases(("x.gguf", "not-a-model"))));
        }

        [Fact]
        public void Find_WithoutAliases_UsesTheTableAlone()
            => Assert.Equal(SwiftId, ModelProfiles.Find(SwiftId, null).Id);

        [Fact]
        public void Find_ThroughTheConfiguredAliases_ReadsDevmindJsonFromTheGlobalDir()
        {
            // The production path: no alias argument, the map comes from devmind.json under
            // DEVMIND_GLOBAL_DIR (DevMindPaths' documented seam), so the operator's real config
            // can never decide the outcome.
            string dir = Path.Combine(Path.GetTempPath(), $"devmind_aliases_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            string? prior = Environment.GetEnvironmentVariable("DEVMIND_GLOBAL_DIR");
            Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", dir);
            try
            {
                string gguf = @"G:\models\Qwen4-35B-A3B-Ultra-Q8_0.gguf";
                Assert.Null(ModelProfiles.Find(gguf));   // no config yet: nothing to map onto

                File.WriteAllText(Path.Combine(dir, "devmind.json"),
                    "{ \"modelProfileAliases\": { \"" + gguf.Replace("\\", "\\\\") + "\": \"" + Qwen4Id + "\" } }");

                Assert.Equal(Qwen4Id, ModelProfiles.ConfiguredAliases()[gguf]);
                Assert.Equal(Qwen4Id, ModelProfiles.Find(gguf).Id);
                Assert.Equal("high", ModelProfiles.WireWord(gguf, "high"));
                // The refusal text for an UNLISTED model is unchanged by an alias for another.
                Assert.Contains("no reasoning profile", ModelProfiles.UnknownProfileError("other.gguf"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("DEVMIND_GLOBAL_DIR", prior);
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        [Fact]
        public void TuiConfig_ReadsModelProfileAliases_AndReadsNoneWhenAbsent()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"devmind_profiles_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                string with = Path.Combine(dir, "with.json");
                File.WriteAllText(with,
                    "{ \"modelProfileAliases\": { \"G:\\\\models\\\\Q4.gguf\": \"qwen4-35b-a3b-ultra\", \"bad\": 7 } }");
                TuiConfig cfg = TuiConfig.LoadFrom(with);
                Assert.NotNull(cfg.ModelProfileAliases);
                Assert.Equal(Qwen4Id, cfg.ModelProfileAliases[@"G:\models\Q4.gguf"]);
                Assert.False(cfg.ModelProfileAliases.ContainsKey("bad"));   // non-string values are skipped
                Assert.Equal(Qwen4Id, ModelProfiles.Find(@"G:\models\Q4.gguf", cfg.ModelProfileAliases).Id);

                string without = Path.Combine(dir, "without.json");
                File.WriteAllText(without, "{ \"depthCap\": 30 }");
                Assert.Null(TuiConfig.LoadFrom(without).ModelProfileAliases);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        // ── devmind.json "reasoningEffortByModel": the per-model default ─────

        [Fact]
        public void TuiConfig_ReadsReasoningEffortByModel_Trimmed_Normalized_AndDropsWhatItCannotUse()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"devmind_by_model_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                string with = Path.Combine(dir, "with.json");
                File.WriteAllText(with,
                    "{ \"reasoningEffortByModel\": { \"  " + SwiftId + "  \": \"  MEDIUM \", " +
                    "\"alsoBad\": \"turbo\", \"nonstring\": 7, \"   \": \"low\" } }");
                TuiConfig cfg = TuiConfig.LoadFrom(with);

                Assert.NotNull(cfg.ReasoningEffortByModel);
                // Padded key, padded and mixed-case value: the operator's typo, not a refusal.
                Assert.Equal("medium", cfg.ReasoningEffortByModel[SwiftId]);

                // A word outside the vocabulary, a non-string and a blank key are all dropped, so
                // the entry that survives is exactly the one a job can be given.
                Assert.Single(cfg.ReasoningEffortByModel);
                Assert.False(cfg.ReasoningEffortByModel.ContainsKey("alsoBad"));
                Assert.False(cfg.ReasoningEffortByModel.ContainsKey("nonstring"));

                // And it feeds the same lookup the row's rules are applied to.
                Assert.True(ModelProfiles.TryConfiguredEffort(
                    SwiftId, ModelProfiles.Swift_Qwen38_FlashNext, cfg.ReasoningEffortByModel,
                    out string word));
                Assert.Equal("medium", word);
                Assert.True(ModelProfiles.Swift_Qwen38_FlashNext.Accepts(word));

                string without = Path.Combine(dir, "without.json");
                File.WriteAllText(without, "{ \"depthCap\": 30 }");
                Assert.Null(TuiConfig.LoadFrom(without).ReasoningEffortByModel);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        [Fact]
        public void TuiConfig_TrimsModelProfileAliasKeysAndValues()
        {
            // The alias match is exact and case-insensitive, so a hand-edited " id " : " row " would
            // otherwise never find its row. Trimming happens at parse, not at lookup.
            string dir = Path.Combine(Path.GetTempPath(), $"devmind_alias_trim_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "aliases.json");
                File.WriteAllText(path,
                    "{ \"modelProfileAliases\": { \"  x.gguf  \" : \"  " + Qwen4Id + "  \" } }");

                TuiConfig cfg = TuiConfig.LoadFrom(path);
                Assert.Equal(Qwen4Id, cfg.ModelProfileAliases["x.gguf"]);
                Assert.Equal(Qwen4Id, ModelProfiles.Find("x.gguf", cfg.ModelProfileAliases).Id);
                Assert.Equal(Qwen4Id, ModelProfiles.Find("  x.gguf  ", cfg.ModelProfileAliases).Id);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        [Fact]
        public void TryConfiguredEffort_MatchesTheServerIdFirst_ThenTheRowTheIdMapsOnto()
        {
            const string gguf = @"G:\models\swift-1.5.gguf";
            IDictionary<string, string> rowKeyed = Aliases((SwiftId, "medium"));

            // Nothing under the server's own id: the row it was aliased onto supplies the word.
            Assert.True(ModelProfiles.TryConfiguredEffort(
                gguf, ModelProfiles.Swift_Qwen38_FlashNext, rowKeyed, out string word));
            Assert.Equal("medium", word);

            // Both present: the id the server reported wins, whatever the aliases say.
            var both = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                { { gguf, "low" }, { SwiftId, "medium" } };
            Assert.True(ModelProfiles.TryConfiguredEffort(
                gguf, ModelProfiles.Swift_Qwen38_FlashNext, both, out word));
            Assert.Equal("low", word);

            // An id with no row cannot borrow a row's entry: there is no row to validate it against.
            Assert.False(ModelProfiles.TryConfiguredEffort("mystery-model", null, rowKeyed, out word));
            Assert.Null(word);
        }

        [Fact]
        public void TryConfiguredEffort_WithoutAnEntry_ForThisModel_IsFalse()
        {
            Assert.False(ModelProfiles.TryConfiguredEffort(
                Qwen4Id, ModelProfiles.Qwen4_35B_A3B, null, out string word));
            Assert.Null(word);

            Assert.False(ModelProfiles.TryConfiguredEffort(
                Qwen4Id, ModelProfiles.Qwen4_35B_A3B, Aliases(), out word));

            // A blank value is no entry.
            var blank = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { Qwen4Id, "   " } };
            Assert.False(ModelProfiles.TryConfiguredEffort(
                "  " + Qwen4Id + "  ", ModelProfiles.Qwen4_35B_A3B, blank, out word));

            // A padded key and a padded value still match: neither side trusts the file's spacing.
            var padded = new Dictionary<string, string> { { "  " + Qwen4Id + "  ", " high " } };
            Assert.True(ModelProfiles.TryConfiguredEffort(
                Qwen4Id, ModelProfiles.Qwen4_35B_A3B, padded, out word));
            Assert.Equal("high", word);
        }

        // ── the messages ─────────────────────────────────────────────────────

        [Fact]
        public void UnknownProfileError_NamesTheIdAndTheThreeWaysOutOfIt()
        {
            string error = ModelProfiles.UnknownProfileError(Qwen4Id);

            Assert.StartsWith($"no reasoning profile for model '{Qwen4Id}':", error);
            Assert.Contains("ModelProfiles", error);
            Assert.Contains("modelProfileAliases", error);
            Assert.Contains("think:false", error);
            Assert.Contains($"\"{Qwen4Id}\": \"<known id>\"", error);
        }

        [Fact]
        public void UnknownProfileError_WhenTheServerNamedNoModel_SaysSo()
        {
            string error = ModelProfiles.UnknownProfileError(null);

            Assert.Contains("no reasoning profile for model '(the server reported no model id)'", error);
            Assert.Contains("think:false", error);

            // The placeholder must not be pasted into the JSON example: there is no id to add a row
            // for, and no id to alias, so the only way out is to make the server report one.
            Assert.DoesNotContain("modelProfileAliases", error);
            Assert.DoesNotContain("\"(the server reported no model id)\"", error);
            Assert.Null(ModelProfiles.TranscriptLine(null, null, "high"));
        }

        [Fact]
        public void ConfiguredEffortError_NamesTheKeyAndGivesAdviceThatCanActuallyWork()
        {
            // The request-side refusal's "omit reasoning_effort" is useless for a word the file
            // supplied: the file keeps sending it, so the same start is refused again (the loop
            // review job-50 hit). Each branch names the keys that DO change the word.
            Assert.Equal(
                "qwen4-35b-a3b-ultra accepts low, high, xhigh; got 'medium' from devmind.json " +
                "\"reasoningEffort\". Nothing is remapped - set \"reasoningEffortByModel\": " +
                "{\"qwen4-35b-a3b-ultra\": \"<word>\"}, change \"reasoningEffort\", or pass " +
                "reasoning_effort explicitly.",
                ModelProfiles.ConfiguredEffortError(
                    Qwen4Id, ModelProfiles.Qwen4_35B_A3B, "medium", ModelProfiles.GlobalEffortKey));

            Assert.Equal(
                "qwen4-35b-a3b-ultra accepts low, high, xhigh; got 'medium' from devmind.json " +
                "\"reasoningEffortByModel\". Nothing is remapped - change the \"reasoningEffortByModel\" " +
                "entry for qwen4-35b-a3b-ultra, change \"reasoningEffort\", or pass reasoning_effort " +
                "explicitly.",
                ModelProfiles.ConfiguredEffortError(
                    Qwen4Id, ModelProfiles.Qwen4_35B_A3B, "medium", ModelProfiles.PerModelEffortKey));
        }

        [Fact]
        public void UnacceptedEffortError_NamesTheIdItsWordsAndTheWordItGot()
        {
            string error = ModelProfiles.UnacceptedEffortError(
                Qwen4Id, ModelProfiles.Qwen4_35B_A3B, "medium");

            Assert.Equal(
                "qwen4-35b-a3b-ultra accepts low, high, xhigh; got 'medium'. Nothing is remapped - " +
                "pass one of the accepted words, or omit reasoning_effort to use this model's own " +
                "default (high).",
                error);
        }

        [Fact]
        public void UnknownProfileWarning_IsOneTranscriptLineSayingThinkingIsOff()
        {
            string warning = ModelProfiles.UnknownProfileWarning("mystery-model");

            Assert.StartsWith("[MODEL] mystery-model -> no reasoning profile;", warning);
            Assert.Contains("thinking is off", warning);
            Assert.Contains("modelProfileAliases", warning);
            Assert.Contains("think:true", warning);
            Assert.DoesNotContain("\n", warning);
        }

        [Fact]
        public void UnknownProfileWarning_WhenTheServerNamedNoModel_SaysSoWithoutTheAliasExample()
        {
            // Same rule as UnknownProfileError's null branch: a JSON example with the placeholder
            // inside would tell the operator to alias "(the server reported no model id)". Thinking
            // is already off here, so the way out is to make the server report an id.
            string warning = ModelProfiles.UnknownProfileWarning(null);

            Assert.StartsWith("[MODEL] (the server reported no model id) -> no reasoning profile;", warning);
            Assert.Contains("thinking is off", warning);
            Assert.DoesNotContain("modelProfileAliases", warning);
            Assert.DoesNotContain("\"(the server reported no model id)\"", warning);
            Assert.DoesNotContain("\n", warning);

            // The id-present branch keeps the alias advice.
            string idWarning = ModelProfiles.UnknownProfileWarning("mystery-model");
            Assert.Contains("modelProfileAliases", idWarning);
            Assert.Contains("\"mystery-model\": \"<known id>\"", idWarning);
        }

        [Theory]
        [InlineData(true, "xhigh", "[MODEL] swift-1.5-iq3_xxs -> profile Qwen3.8-Flash-Next; effort xhigh")]
        [InlineData(true, null, "[MODEL] swift-1.5-iq3_xxs -> profile Qwen3.8-Flash-Next; effort server default")]
        [InlineData(false, null, "[MODEL] swift-1.5-iq3_xxs -> profile Qwen3.8-Flash-Next; thinking off, no effort sent")]
        public void TranscriptLine_IsTheOneJobStartLine(bool thinking, string? sent, string expected)
            => Assert.Equal(expected, ModelProfiles.TranscriptLine(
                SwiftId, ModelProfiles.Swift_Qwen38_FlashNext, sent, thinking));

        [Theory]
        [InlineData("medium", "reasoningEffortByModel",
            "[MODEL] swift-1.5-iq3_xxs -> profile Qwen3.8-Flash-Next; effort medium (devmind.json reasoningEffortByModel)")]
        [InlineData("xhigh", "reasoningEffort",
            "[MODEL] swift-1.5-iq3_xxs -> profile Qwen3.8-Flash-Next; effort xhigh (devmind.json reasoningEffort)")]
        [InlineData("medium", "request",
            "[MODEL] swift-1.5-iq3_xxs -> profile Qwen3.8-Flash-Next; effort medium")]
        [InlineData("medium", null,
            "[MODEL] swift-1.5-iq3_xxs -> profile Qwen3.8-Flash-Next; effort medium")]
        public void TranscriptLine_NamesTheKeyWhenTheWordDidNotComeFromTheRequest(
            string sent, string? key, string expected)
            => Assert.Equal(expected, ModelProfiles.TranscriptLine(
                SwiftId, ModelProfiles.Swift_Qwen38_FlashNext, sent, thinking: true, configKey: key));

        [Theory]
        [InlineData(null)]
        [InlineData("reasoningEffortByModel")]
        public void TranscriptLine_ThinkingOff_NamesNoSource_BecauseNoWordIsRead(string? key)
            => Assert.Equal(
                "[MODEL] swift-1.5-iq3_xxs -> profile Qwen3.8-Flash-Next; thinking off, no effort sent",
                ModelProfiles.TranscriptLine(
                    SwiftId, ModelProfiles.Swift_Qwen38_FlashNext, null, thinking: false, configKey: key));
    }
}
