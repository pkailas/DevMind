// File: PatchEngine.cs  v1.3
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// v1.3: H-77 (job-2781) — fuzzy matching refuses a FIND over 60 lines / 2,500 chars (TooLarge);
// Levenshtein uses two rows, and windows are scored with a banded, early-exit bounded distance.
//
// v1.2: H-04 — ApplyPatch refuses a .cs patch that adds a syntax error (CSharpSyntaxGate), before
// anything is written. H-67 — a fuzzy apply that would duplicate a line is refused with the
// candidate shown (FuzzyDuplication), and a structured file's no-fuzzy refusal names the closest
// candidate and its similarity.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DevMind
{
    /// <summary>
    /// Pure static patch logic — no VS SDK, no WPF, no DTE.
    /// All methods operate on strings and System.IO only.
    /// </summary>
    public static class PatchEngine
    {
        // ── Text stripping helpers ────────────────────────────────────────────

        /// <summary>
        /// Removes lines that are solely markdown code fence markers (``` with optional language tag).
        /// </summary>
        public static string StripMarkdownFenceLines(string text)
        {
            var lines = text.Split('\n');
            var kept = lines.Where(l => !Regex.IsMatch(l, @"^\s*```[a-zA-Z]*\s*$"));
            return string.Join("\n", kept);
        }

        /// <summary>
        /// Strips a leading opening code fence line (e.g. ```csharp) and/or a trailing
        /// closing code fence line (```) from extracted FIND/REPLACE text. Only the first
        /// and last lines are examined so interior fence-like lines in the actual source are
        /// left untouched.
        /// </summary>
        public static string StripOuterCodeFence(string text)
        {
            var lines = text.Split('\n').ToList();
            if (lines.Count == 0) return text;

            // Find and strip leading opening fence — matches ```  or ```csharp etc.
            // Skips leading blank lines to find the fence.
            int openIdx = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                    continue;
                if (Regex.IsMatch(lines[i], @"^\s*```[\w#+]*\s*$"))
                    openIdx = i;
                break; // only inspect the first non-blank line
            }
            bool hadOpeningFence = openIdx >= 0;
            if (hadOpeningFence)
                lines.RemoveAt(openIdx);

            if (lines.Count == 0) return string.Empty;

            // Strip closing fence (and everything after it when an opening fence was found).
            // Search from the end for the closing ```.
            if (hadOpeningFence)
            {
                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    if (Regex.IsMatch(lines[i], @"^\s*```\s*$"))
                    {
                        // Remove the fence and everything after it.
                        lines.RemoveRange(i, lines.Count - i);
                        break;
                    }
                }
            }
            else
            {
                // No opening fence — only strip a trailing bare ```.
                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    if (string.IsNullOrWhiteSpace(lines[i]))
                        continue;
                    if (Regex.IsMatch(lines[i], @"^\s*```\s*$"))
                        lines.RemoveAt(i);
                    break;
                }
            }

            return string.Join("\n", lines);
        }

        private static readonly string[] _hallucinatedTerminators =
        {
            "END_PATCH", "END_FILE", "END_REPLACE", "END_FIND", "END"
        };

        /// <summary>
        /// Removes lines that are known LLM-hallucinated block terminators:
        /// END_PATCH, END_FILE, END_REPLACE, END_FIND, END, or a line of three or more dashes.
        /// </summary>
        public static string StripHallucinatedTerminators(string text)
        {
            var lines = text.Split('\n');
            var kept = lines.Where(l =>
            {
                string t = l.Trim();
                foreach (var term in _hallucinatedTerminators)
                    if (t.Equals(term, StringComparison.OrdinalIgnoreCase))
                        return false;
                if (Regex.IsMatch(t, @"^-{3,}$"))
                    return false;
                return true;
            });
            return string.Join("\n", kept);
        }

        // ── Parsing ───────────────────────────────────────────────────────────

        /// <summary>
        /// Parses all FIND:/REPLACE: pairs from a PATCH block.
        /// The first line (PATCH filename) is skipped.
        /// </summary>
        public static List<(string findText, string replaceText)> ParsePatchBlocks(
            string input, bool fromToolCall = false, Action<string, OutputColor> reporter = null)
        {
            var results = new List<(string, string)>();
            // Skip first line (PATCH <filename>)
            int cursor = input.IndexOf('\n');
            if (cursor < 0) return results;
            cursor++;

            while (cursor < input.Length)
            {
                int findIdx = input.IndexOf("FIND:", cursor, StringComparison.OrdinalIgnoreCase);
                if (findIdx < 0) break;

                int replaceIdx = input.IndexOf("REPLACE:", findIdx, StringComparison.OrdinalIgnoreCase);
                if (replaceIdx < 0) break;

                // The FIND: marker must be alone on its line; the text to find starts on the
                // next line. If no newline follows the marker, the block is malformed.
                int findNl = input.IndexOf('\n', findIdx);
                if (findNl < 0)
                {
                    if (reporter != null)
                        reporter(
                            "[PATCH] Malformed block: no newline after the FIND: marker. Each " +
                            "FIND:/REPLACE: marker must sit on its own line - the marker, then the " +
                            "text to find on following lines. Rewrite the block so each marker is " +
                            "on a line by itself.\n",
                            OutputColor.Error);
                    return results;
                }
                int findContentStart = findNl + 1;
                // Skip an opening markdown fence line (e.g. ```csharp) immediately after FIND:
                // In tool_use mode, backticks are legitimate content — skip this stripping.
                if (!fromToolCall)
                {
                    int peekEnd = input.IndexOf('\n', findContentStart);
                    if (peekEnd > findContentStart)
                    {
                        string peekLine = input.Substring(findContentStart, peekEnd - findContentStart);
                        if (Regex.IsMatch(peekLine, @"^\s*```[a-zA-Z]*\s*$"))
                            findContentStart = peekEnd + 1;
                    }
                }
                // REPLACE: must come at or after the first line of the FIND content. If it was
                // located before findContentStart (e.g. both markers on one line), the Substring
                // length below would go negative and throw ArgumentOutOfRangeException.
                if (replaceIdx < findContentStart)
                {
                    if (reporter != null)
                        reporter(
                            "[PATCH] Malformed block: REPLACE: appears on the same line as the " +
                            "preceding FIND: marker (the FIND: content must occupy its own line(s) " +
                            "first). In a PATCH block each marker sits on its own line: FIND: alone, " +
                            "then the text to find, then REPLACE: alone, then the replacement. " +
                            "Rewrite the block so FIND: and REPLACE: are on separate lines.\n",
                            OutputColor.Error);
                    return results;
                }
                string findText = input.Substring(findContentStart, replaceIdx - findContentStart);
                if (findText.EndsWith("\r\n", StringComparison.Ordinal)) findText = findText.Substring(0, findText.Length - 2);
                else if (findText.EndsWith("\n", StringComparison.Ordinal)) findText = findText.Substring(0, findText.Length - 1);

                int replaceContentStart = input.IndexOf('\n', replaceIdx) + 1;

                // Next FIND: or end of string marks the end of this REPLACE block
                int nextFindIdx = input.IndexOf("FIND:", replaceContentStart, StringComparison.OrdinalIgnoreCase);
                string rawReplace = nextFindIdx >= 0
                    ? input.Substring(replaceContentStart, nextFindIdx - replaceContentStart)
                    : input.Substring(replaceContentStart);

                if (rawReplace.EndsWith("\r\n", StringComparison.Ordinal)) rawReplace = rawReplace.Substring(0, rawReplace.Length - 2);
                else if (rawReplace.EndsWith("\n", StringComparison.Ordinal)) rawReplace = rawReplace.Substring(0, rawReplace.Length - 1);

                // Collect REPLACE lines, stopping at:
                //   • a bare closing fence (```)
                //   • a SHELL: directive
                //   • a "---" line followed only by directive lines (block separator, not YAML content)
                var splitReplaceLines = rawReplace.Split('\n');
                var replaceLines = new List<string>();
                for (int ri = 0; ri < splitReplaceLines.Length; ri++)
                {
                    var rl = splitReplaceLines[ri];
                    if (!fromToolCall && Regex.IsMatch(rl, @"^\s*```\s*$")) break;
                    if (rl.TrimStart().StartsWith("SHELL:", StringComparison.OrdinalIgnoreCase)) break;
                    if (rl.Trim() == "---")
                    {
                        bool isTerminator = true;
                        for (int rj = ri + 1; rj < splitReplaceLines.Length; rj++)
                        {
                            string rest = splitReplaceLines[rj].Trim();
                            if (rest.Length == 0) continue;
                            if (rest.StartsWith("SHELL:", StringComparison.Ordinal)      ||
                                rest.StartsWith("PATCH ", StringComparison.Ordinal)      ||
                                rest.StartsWith("FILE:", StringComparison.Ordinal)       ||
                                rest.StartsWith("READ! ", StringComparison.Ordinal)      ||
                                rest.StartsWith("READ ", StringComparison.Ordinal)       ||
                                rest.StartsWith("SCRATCHPAD:", StringComparison.Ordinal))
                                continue;
                            isTerminator = false;
                            break;
                        }
                        if (isTerminator) break;
                    }
                    replaceLines.Add(rl);
                }
                string replaceText = string.Join("\n", replaceLines);
                if (replaceText.EndsWith("\r\n", StringComparison.Ordinal)) replaceText = replaceText.Substring(0, replaceText.Length - 2);
                else if (replaceText.EndsWith("\n", StringComparison.Ordinal)) replaceText = replaceText.Substring(0, replaceText.Length - 1);

                findText    = StripHallucinatedTerminators(findText);
                replaceText = StripHallucinatedTerminators(replaceText);

                if (!fromToolCall)
                {
                    findText    = StripOuterCodeFence(StripMarkdownFenceLines(findText));
                    replaceText = StripOuterCodeFence(StripMarkdownFenceLines(replaceText));
                }

                results.Add((findText, replaceText));
                cursor = nextFindIdx >= 0 ? nextFindIdx : input.Length;
            }
            return results;
        }

        // ── Normalization ─────────────────────────────────────────────────────

        /// <summary>
        /// Collapses all whitespace runs to a single space character and returns
        /// a mapping array where normToOrig[i] is the position in the original
        /// string that corresponds to position i in the normalized string.
        /// </summary>
        public static (string normalized, int[] normToOrig) NormalizeWithMap(string text)
        {
            var sb = new StringBuilder(text.Length);
            var map = new List<int>(text.Length);
            bool inWhitespace = false;
            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsWhiteSpace(text[i]))
                {
                    if (!inWhitespace)
                    {
                        sb.Append(' ');
                        map.Add(i);
                        inWhitespace = true;
                    }
                }
                else
                {
                    sb.Append(text[i]);
                    map.Add(i);
                    inWhitespace = false;
                }
            }
            return (sb.ToString(), map.ToArray());
        }

        // ── File I/O ──────────────────────────────────────────────────────────

        /// <summary>
        /// Reads a file detecting and preserving its BOM/encoding.
        /// Returns the text content and the encoding to use when writing back.
        /// </summary>
       public static (string content, Encoding encoding) ReadFilePreservingEncoding(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);

            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                // UTF-8 with BOM: written back WITH it, whatever the extension. This used to
                // strip it from .ps1/.cmd/.bat/.sh, which broke Windows PowerShell 5.1 scripts
                // that need it to read non-ASCII text as UTF-8 (job-1676). A BOM already in
                // the file is the author's choice; an edit is not the place to change it.
                return (new UTF8Encoding(true).GetString(bytes, 3, bytes.Length - 3),
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return (Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), Encoding.Unicode);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return (Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2),
                        Encoding.BigEndianUnicode);

            return (Encoding.UTF8.GetString(bytes), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        /// <summary>
        /// File extensions where fuzzy (Levenshtein) matching is forbidden. These are
        /// structured formats — a near-match can silently re-emit a GUID, project item,
        /// or element with subtly different whitespace and the file still loads, so the
        /// damage is invisible. For these, only a whitespace-normalized exact match is
        /// allowed; a miss is a hard failure.
        /// </summary>
        private static readonly HashSet<string> StructuredFormatExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".slnx", ".sln", ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".props", ".targets",
            ".xaml", ".axaml",
            ".json", ".yml", ".yaml", ".xml", ".resx", ".config",
        };

        private static bool IsStructuredFormat(string path)
            => StructuredFormatExtensions.Contains(Path.GetExtension(path) ?? "");

        // ── Matching algorithms ───────────────────────────────────────────────

        /// <summary>
        /// Standard dynamic-programming Levenshtein edit distance, two rows of
        /// O(min(a, b)) memory (the full matrix was ~576 MB per window for a
        /// 12k-char FIND — job-2781).
        /// </summary>
        public static int LevenshteinDistance(string a, string b)
        {
            if (a.Length < b.Length) (a, b) = (b, a);   // b is the shorter: the row
            if (b.Length == 0) return a.Length;
            var prev = new int[b.Length + 1];
            var cur  = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    cur[j] = a[i - 1] == b[j - 1]
                        ? prev[j - 1]
                        : 1 + Math.Min(prev[j - 1], Math.Min(prev[j], cur[j - 1]));
                (prev, cur) = (cur, prev);
            }
            return prev[b.Length];
        }

        /// <summary>
        /// Levenshtein distance that gives up once it is known to exceed
        /// <paramref name="maxDistance"/>. Returns the exact distance when it is
        /// &lt;= maxDistance; otherwise a value &gt; maxDistance that is a lower bound
        /// on the true distance. Only cells within maxDistance of the diagonal are
        /// computed (any path outside that band already costs more), and it stops
        /// as soon as a whole row's minimum exceeds the bound.
        /// </summary>
        public static int BoundedLevenshteinDistance(string a, string b, int maxDistance)
        {
            if (maxDistance < 0) maxDistance = 0;
            if (a.Length < b.Length) (a, b) = (b, a);
            int diff = a.Length - b.Length;
            if (diff > maxDistance) return diff;
            if (b.Length == 0) return a.Length;

            int over = maxDistance + 1;   // "more than the bound" — stands in for infinity
            var prev = new int[b.Length + 1];
            var cur  = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = Math.Min(j, over);
            for (int i = 1; i <= a.Length; i++)
            {
                int lo = Math.Max(1, i - maxDistance), hi = Math.Min(b.Length, i + maxDistance);
                cur[0] = Math.Min(i, over);
                if (lo > 1) cur[lo - 1] = over;
                int rowMin = lo == 1 ? cur[0] : over;
                for (int j = lo; j <= hi; j++)
                {
                    int v = a[i - 1] == b[j - 1]
                        ? prev[j - 1]
                        : 1 + Math.Min(prev[j - 1], Math.Min(prev[j], cur[j - 1]));
                    if (v > over) v = over;
                    cur[j] = v;
                    if (v < rowMin) rowMin = v;
                }
                if (hi < b.Length) cur[hi + 1] = over;
                if (rowMin > maxDistance) return Math.Max(rowMin, diff);
                (prev, cur) = (cur, prev);
            }
            return prev[b.Length];
        }

        /// <summary>
        /// Fuzzy matching is skipped for a FIND larger than this — every window costs
        /// O(FIND²) and the model's FIND that large is usually the wrong file anyway
        /// (job-2781: a 310-line FIND against a 3,500-line file hung a core indefinitely).
        /// </summary>
        public const int FuzzyMaxFindLines = 60;
        public const int FuzzyMaxFindChars = 2500;

        /// <summary>Minimum similarity gap between the best and runner-up candidate.</summary>
        private const double FuzzyAmbiguityGap = 0.05;

        /// <summary>
        /// Why FindFuzzyMatch refused to return a match. Carried out so the caller's
        /// error message can tell the agent WHICH check fired — "closest match below
        /// the similarity threshold" and "two near-equal candidates" need opposite
        /// responses (re-read the file vs. extend the FIND with surrounding context).
        /// </summary>
        public enum FuzzyRejectReason
        {
            /// <summary>Best candidate's similarity is below the threshold.</summary>
            BelowThreshold,
            /// <summary>Best candidate is within 0.05 of the runner-up — ambiguous.</summary>
            AmbiguousMatch,
            /// <summary>FIND exceeds FuzzyMaxFindLines/FuzzyMaxFindChars; nothing was scored
            /// (origStart is -1).</summary>
            TooLarge,
        }

        /// <summary>
        /// Slides an N-line window over content (N = line count of findText) and scores
        /// each window against normFind using Levenshtein similarity.
        /// On success: reason is null, (origStart, origEnd, similarity) locate the best
        /// window, secondStart/secondSimilarity score the runner-up (useful diagnostics).
        /// On rejection: reason names WHY, and (origStart, origEnd, similarity) point at
        /// the NEAREST candidate (the best window, even though it was rejected) so the
        /// caller can show the agent what was actually closest — secondStart/second
        /// Similarity carry the runner-up for the ambiguity message.
        /// </summary>
        public static (int origStart, int origEnd, double similarity,
            int secondStart, double secondSimilarity, FuzzyRejectReason? reason)? FindFuzzyMatch(
            string content, string findText, string normFind, double threshold = 0.85)
        {
            int windowSize = findText.Split('\n').Length;
            if (windowSize > FuzzyMaxFindLines || normFind.Length > FuzzyMaxFindChars)
                return (-1, -1, 0, -1, 0, FuzzyRejectReason.TooLarge);

            // A window can only change the outcome if it could be the best (sim >= threshold)
            // or close enough to the best to make it ambiguous (sim > best - gap). Anything
            // below threshold - gap is scored with the bounded distance and given up on early;
            // its similarity is then only an upper estimate, which still ranks it below every
            // window that matters. The +1 is slack against floating-point rounding.
            double cutoffDistFraction = 1.0 - threshold + FuzzyAmbiguityGap;

            var lines = new List<(int start, int end)>();
            int pos = 0;
            while (pos < content.Length)
            {
                int nl = content.IndexOf('\n', pos);
                int end = nl >= 0 ? nl + 1 : content.Length;
                lines.Add((pos, end));
                pos = end;
                if (nl < 0) break;
            }

            double bestSim = -1, secondSim = -1;
            int bestStart = -1, bestEnd = -1, secondStart = -1;

            for (int i = 0; i <= lines.Count - windowSize; i++)
            {
                int wStart = lines[i].start;
                int wEnd   = lines[i + windowSize - 1].end;
                string window     = content.Substring(wStart, wEnd - wStart);
                string normWindow = Regex.Replace(window, @"\s+", " ").Trim();

                int maxLen = Math.Max(normFind.Length, normWindow.Length);
                if (maxLen == 0) continue;
                int bound = (int)Math.Floor(cutoffDistFraction * maxLen) + 1;
                double sim = 1.0 - (double)Math.Min(maxLen,
                    BoundedLevenshteinDistance(normFind, normWindow, bound)) / maxLen;

                if (sim > bestSim)
                {
                    secondSim = bestSim;
                    secondStart = bestStart;
                    bestSim   = sim;
                    bestStart = wStart;
                    bestEnd   = wEnd;
                }
                else if (sim > secondSim)
                {
                    secondSim = sim;
                    secondStart = wStart;
                }
            }

            if (bestSim < threshold)
            {
                // The best window is the closest thing in the file — return it flagged
                // so the caller can point the agent at it.
                return (bestStart, bestEnd, bestSim, secondStart, secondSim,
                    FuzzyRejectReason.BelowThreshold);
            }
            // Require a meaningful gap over the runner-up to avoid ambiguous fuzzy matches.
            if (bestSim - secondSim < FuzzyAmbiguityGap)
            {
                return (bestStart, bestEnd, bestSim, secondStart, secondSim,
                    FuzzyRejectReason.AmbiguousMatch);
            }

            return (bestStart, bestEnd, bestSim, secondStart, secondSim, null);
        }

        /// <summary>
        /// H-67: why applying <paramref name="replace"/> over the fuzzy span
        /// [<paramref name="spanStart"/>, <paramref name="spanEnd"/>) of <paramref name="original"/>
        /// would duplicate a line, or null when it would not. Lines are compared with ALL whitespace
        /// removed, so a whitespace-drift fuzzy apply is never refused here, and only lines with a
        /// letter or digit count ("}" or "]" legitimately repeat).
        /// <list type="bullet">
        /// <item>A line ends up more often than the edit means: the edit means
        /// (in the file − in FIND + in REPLACE); the fuzzy span removes what IT holds instead. When
        /// the span is the wrong neighbour, a FIND line the edit meant to replace survives and its
        /// REPLACE copy is added — and a FIND line that does not match the file exactly, echoed in
        /// REPLACE, is written in the model's (wrong) version.</item>
        /// <item>A line ends up twice in a row where the file has no such pair (job-2146's newest
        /// "// vX.Y.Z" header added a second time above itself).</item>
        /// </list>
        /// </summary>
        public static string FuzzyDuplication(string original, int spanStart, int spanEnd, string find, string replace)
        {
            string result = original.Substring(0, spanStart) + replace + original.Substring(spanEnd);
            string span = original.Substring(spanStart, spanEnd - spanStart);

            List<string> origLines = LineKeys(original), resultLines = LineKeys(result);
            List<string> findLines = LineKeys(find), replaceLines = LineKeys(replace);

            // Checked first: it names the damage exactly as it would look (job-2146).
            var adjacentBefore = new HashSet<string>(StringComparer.Ordinal);
            for (int k = 0; k + 1 < origLines.Count; k++)
                if (origLines[k] == origLines[k + 1]) adjacentBefore.Add(origLines[k]);
            for (int k = 0; k + 1 < resultLines.Count; k++)
                if (resultLines[k] == resultLines[k + 1] && MeaningfulLine(resultLines[k]) && !adjacentBefore.Contains(resultLines[k]))
                    return $"the line \"{ShowLine(result, resultLines[k])}\" would appear twice in a row, which the file does not have now";

            var keys = new HashSet<string>(findLines.Concat(replaceLines).Concat(LineKeys(span)).Where(MeaningfulLine),
                StringComparer.Ordinal);
            foreach (string key in keys)
            {
                int inOriginal = origLines.Count(k => k == key);
                int inFind = findLines.Count(k => k == key);
                int meant = inOriginal - inFind + replaceLines.Count(k => k == key);
                int actual = resultLines.Count(k => k == key);
                if (actual <= Math.Max(meant, inOriginal)) continue;

                // A FIND line that is not in the file as written, echoed in the REPLACE: the edit
                // would write the FIND's version of a line the file has differently.
                if (inFind > inOriginal)
                    return $"the FIND line \"{ShowLine(find, key)}\" is not in the file as written, and the REPLACE " +
                           "would write that version of it";
                return $"the line \"{ShowLine(result, key)}\" would appear {actual} time(s); the file has it {inOriginal} " +
                       $"time(s) and this edit means {Math.Max(meant, 0)}";
            }

            return null;
        }

        private static List<string> LineKeys(string text)
            => (text ?? "").Replace("\r\n", "\n").Split('\n').Select(l => Regex.Replace(l, @"\s+", "")).ToList();

        private static bool MeaningfulLine(string key)
            => key.Length >= 4 && key.Any(char.IsLetterOrDigit);

        // The original form (trimmed) of the first line of text whose key is `key`.
        private static string ShowLine(string text, string key)
        {
            foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
                if (Regex.Replace(line, @"\s+", "") == key)
                {
                    string t = line.Trim();
                    return t.Length <= 100 ? t : t.Substring(0, 99) + "…";
                }
            return key;
        }

        // ── Core operations ───────────────────────────────────────────────────

        /// <summary>
        /// Resolves a PATCH block against pre-loaded file content.
        /// Does not perform any file lookup or VS/UI operations — all I/O and
        /// error reporting is handled by the caller.
        /// </summary>
        /// <param name="patchInput">Full PATCH block text including the "PATCH filename" header line.</param>
        /// <param name="fullPath">Resolved absolute path of the target file (for PatchResolveResult).</param>
        /// <param name="fileName">Display name used in reporter messages.</param>
        /// <param name="fileContent">Current content of the target file.</param>
        /// <param name="fileEncoding">Encoding detected from the target file.</param>
        /// <param name="fromToolCall">True when patchInput comes from structured JSON tool_use (skip fence stripping).</param>
        /// <param name="reporter">Receives status/error messages in place of AppendOutput.</param>
        /// <returns>Resolved patch result, or null if parsing or matching failed.</returns>
        public static PatchResolveResult ResolvePatch(
            string patchInput,
            string fullPath,
            string fileName,
            string fileContent,
            Encoding fileEncoding,
            bool fromToolCall,
            Action<string, OutputColor> reporter)
        {
            // Strip markdown fences from body when not in tool_use mode
            if (!fromToolCall)
            {
                int firstNl = patchInput.IndexOf('\n');
                if (firstNl >= 0)
                {
                    string header = patchInput.Substring(0, firstNl + 1);
                    string body   = StripMarkdownFenceLines(patchInput.Substring(firstNl + 1));
                    patchInput = header + body;
                }
            }

            var rawBlocks = ParsePatchBlocks(patchInput, fromToolCall, reporter);
            if (rawBlocks.Count == 0)
            {
                reporter("[PATCH] Invalid syntax — must contain at least one FIND: and REPLACE: pair.\n",
                    OutputColor.Error);
                return null;
            }

            return ResolvePairs(rawBlocks, fullPath, fileName, fileContent, fileEncoding, reporter);
        }

        /// <summary>
        /// Resolves already-parsed find/replace pairs against pre-loaded file content.
        /// Structured (tool-call) patches enter HERE directly with their verbatim
        /// strings — they must never round-trip through the text PATCH format, whose
        /// FIND:/REPLACE:/SHELL: markers collide with literal content (field lesson:
        /// a replace string containing the word "find:" was silently truncated at it).
        /// </summary>
        public static PatchResolveResult ResolvePairs(
            List<(string findText, string replaceText)> rawBlocks,
            string fullPath,
            string fileName,
            string fileContent,
            Encoding fileEncoding,
            Action<string, OutputColor> reporter)
        {
            bool fileUsesCrlf = fileContent.Contains("\r\n");
            var (normContent, normToOrig) = NormalizeWithMap(fileContent);
            var resolvedBlocks = new List<(int origStart, int origEnd, string replaceText)>();
            var confidence = PatchConfidence.Exact;

            for (int i = 0; i < rawBlocks.Count; i++)
            {
                var (findText, replaceText) = rawBlocks[i];
                string normFind = Regex.Replace(findText, @"\s+", " ").Trim();
                if (string.IsNullOrEmpty(normFind))
                {
                    reporter($"[PATCH] Block {i + 1}: FIND is empty after fence stripping — skipping.\n",
                        OutputColor.Error);
                    continue;
                }

                int normIdx = normContent.IndexOf(normFind, StringComparison.Ordinal);
                int origStart = 0, origEnd = 0;

                if (normIdx < 0)
                {
                    // Structured formats (solutions, projects, XML/JSON/AML) are not
                    // eligible for fuzzy matching. A Levenshtein near-match on a .slnx or
                    // .csproj can silently re-emit a GUID or item with subtly different
                    // whitespace — the file still loads, so the damage is invisible. Only
                    // the whitespace-normalized exact match (above) is allowed; a miss is
                    // a hard failure telling the agent to copy the FIND verbatim.
                    if (IsStructuredFormat(fileName))
                    {
                        // H-67: name the nearest candidate and how close it is — for diagnosis
                        // only; nothing is applied.
                        string candidate = "";
                        var near = FindFuzzyMatch(fileContent, findText, normFind);
                        if (near != null && near.Value.origStart >= 0)
                        {
                            int nearLine = fileContent.Substring(0, near.Value.origStart).Count(c => c == '\n') + 1;
                            candidate =
                                $"  Closest candidate: line {nearLine} ({near.Value.similarity:P0} similarity) (spaces shown as '·', tabs as '→'):\n" +
                                GetLineContext(fileContent, nearLine, 0, Math.Max(0, findText.Split('\n').Length - 1));
                        }
                        reporter(
                            $"[PATCH] Block {i + 1}: FIND text not found exactly in {fileName}.\n" +
                            "  Fuzzy matching is disabled for this file type (.slnx/.sln/.csproj/.props/.targets/.xaml/.axaml/.json/.yml/.yaml/.xml/.resx/.config).\n" +
                            candidate +
                            "  → re-read the file and copy the FIND text verbatim (an exact FIND). Nothing was written.\n",
                            OutputColor.Error);
                        return null;
                    }

                    var fuzzy = FindFuzzyMatch(fileContent, findText, normFind);
                    if (fuzzy?.reason == FuzzyRejectReason.TooLarge)
                    {
                        // job-2781: scoring a FIND this size against every window hung a core.
                        reporter(
                            $"[PATCH] Block {i + 1}: FIND text not found in {fileName} — no changes made.\n" +
                            $"  Reason: FIND is too large for fuzzy matching ({findText.Split('\n').Length} lines, " +
                            $"{normFind.Length} chars; limit {FuzzyMaxFindLines} lines / {FuzzyMaxFindChars} chars).\n" +
                            "  Copy it verbatim from a fresh read_file, or split the edit into smaller patches.\n",
                            OutputColor.Error);
                        return null;
                    }
                    if (fuzzy == null || fuzzy.Value.reason != null)
                    {
                        // Distinguish WHY the match was refused — the two cases need
                        // opposite responses: below-threshold says "your FIND differs
                        // from what's really there" (re-read the file), ambiguity says
                        // "extend the FIND with surrounding lines". Naming the reason
                        // plus the nearest candidate's line and content stops agents
                        // from thrashing on a vague "not found" (field: 5 retries).
                        string why, context;
                        if (fuzzy == null)
                        {
                            why = "no candidate in the file at all";
                            context = "";
                        }
                        else
                        {
                            int bestLine = fileContent.Substring(0, fuzzy.Value.origStart).Count(c => c == '\n') + 1;
                            int secondLine = fuzzy.Value.secondStart >= 0
                                ? fileContent.Substring(0, fuzzy.Value.secondStart).Count(c => c == '\n') + 1
                                : 0;
                            if (fuzzy.Value.reason == FuzzyRejectReason.AmbiguousMatch)
                            {
                                why = secondLine > 0
                                    ? $"ambiguous — best {fuzzy.Value.similarity:P0} at line {bestLine}, " +
                                      $"runner-up {fuzzy.Value.secondSimilarity:P0} at line {secondLine} (need a 5% gap)"
                                    : $"ambiguous — best {fuzzy.Value.similarity:P0} at line {bestLine} " +
                                      "(runner-up too close to score separately, need a 5% gap)";
                            }
                            else // BelowThreshold
                            {
                                why = $"closest match {fuzzy.Value.similarity:P0} at line {bestLine} " +
                                      "(below the 85% threshold)";
                            }
                            // Reuse the ambiguous-FIND context renderer: nearest candidate
                            // with visible whitespace, '>>' marking the candidate line.
                            context =
                                $"  Context around line {bestLine} (spaces shown as '·', tabs as '→'):\n" +
                                GetLineContext(fileContent, bestLine, 2, 2);
                        }
                        string remedy = fuzzy.Value.reason == FuzzyRejectReason.AmbiguousMatch
                            ? "  To disambiguate, extend the FIND to include lines ABOVE or BELOW the block\n"
                              + "  whose text is genuinely different at the two sites.\n"
                            : "  READ the file and copy the actual text verbatim into the FIND.\n";
                        reporter(
                            $"[PATCH] Block {i + 1}: FIND text not found in {fileName} — no changes made.\n" +
                            $"  Reason: {why}\n{context}{remedy}",
                            OutputColor.Error);
                        return null;
                    }
                    confidence = PatchConfidence.Fuzzy;
                    string fuzzyNormReplace = replaceText.Replace("\r\n", "\n");
                    string fuzzyFinalReplace = fileUsesCrlf
                        ? fuzzyNormReplace.Replace("\n", "\r\n")
                        : fuzzyNormReplace;
                    // The fuzzy window always starts at a line boundary, so its span
                    // includes the line's leading indentation. When the replacement's
                    // first line arrives with none (models frequently omit it, and
                    // whitespace-normalized scoring cannot notice), restore the
                    // original indentation instead of silently deleting it
                    // (field lesson 2026-08-01: five patched lines landed at column 0
                    // while the engine reported clean success).
                    int fuzzyIndentEnd = fuzzy.Value.origStart;
                    while (fuzzyIndentEnd < fileContent.Length &&
                           (fileContent[fuzzyIndentEnd] == ' ' || fileContent[fuzzyIndentEnd] == '\t'))
                        fuzzyIndentEnd++;
                    if (fuzzyIndentEnd > fuzzy.Value.origStart && fuzzyFinalReplace.Length > 0 &&
                        fuzzyFinalReplace[0] != ' ' && fuzzyFinalReplace[0] != '\t' &&
                        fuzzyFinalReplace[0] != '\r' && fuzzyFinalReplace[0] != '\n')
                        fuzzyFinalReplace = fileContent.Substring(
                            fuzzy.Value.origStart, fuzzyIndentEnd - fuzzy.Value.origStart) + fuzzyFinalReplace;

                    // The parser strips the trailing newline off the REPLACE text, but the
                    // fuzzy span is line-aligned and includes the last matched line's
                    // newline (FindFuzzyMatch builds spans as end = nl + 1). So an N-line
                    // replacement for an N-line span would otherwise drop that final newline
                    // and glue the last replaced line onto the one below it (the "two
                    // declarations merged onto one line" damage).
                    //
                    // The predicate is what the SPAN ends with, NOT whether the span reaches
                    // EOF. Those differ for the common case of a newline-terminated file: a
                    // match on its last line has origEnd == fileContent.Length while the span
                    // still owns a trailing newline, so testing for EOF drops the file's
                    // terminal newline instead of preserving it. Replace exactly what the
                    // span consumed and the boundary survives at both ends of the file.
                    if (fuzzyFinalReplace.Length > 0)
                    {
                        bool spanEndsNewline = fuzzy.Value.origEnd > 0
                            && fileContent[fuzzy.Value.origEnd - 1] == '\n';
                        bool replEndsNewline = fileUsesCrlf
                            ? fuzzyFinalReplace.EndsWith("\r\n", StringComparison.Ordinal)
                            : fuzzyFinalReplace.EndsWith("\n", StringComparison.Ordinal);
                        if (spanEndsNewline && !replEndsNewline)
                            fuzzyFinalReplace += fileUsesCrlf ? "\r\n" : "\n";
                        else if (!spanEndsNewline && replEndsNewline)
                            fuzzyFinalReplace = fileUsesCrlf
                                ? fuzzyFinalReplace.Substring(0, fuzzyFinalReplace.Length - 2)
                                : fuzzyFinalReplace.Substring(0, fuzzyFinalReplace.Length - 1);
                    }

                    int fuzzyLine = fileContent.Substring(0, fuzzy.Value.origStart).Count(c => c == '\n') + 1;

                    // H-67: a fuzzy window on near-identical neighbouring lines (stacked attributes,
                    // stacked version-history comments) can land one line off, and the edit then
                    // duplicates a line instead of replacing it (job-2146). Refuse that before
                    // anything is written, and show the candidate.
                    string duplication = FuzzyDuplication(fileContent, fuzzy.Value.origStart, fuzzy.Value.origEnd,
                        findText, fuzzyFinalReplace);
                    if (duplication != null)
                    {
                        int spanLines = fileContent.Substring(fuzzy.Value.origStart,
                            fuzzy.Value.origEnd - fuzzy.Value.origStart).TrimEnd('\n').Count(c => c == '\n');
                        reporter(
                            $"[PATCH] Block {i + 1}: fuzzy match at line {fuzzyLine} ({fuzzy.Value.similarity:P0} similarity) refused — {duplication}.\n" +
                            $"  Fuzzy candidate (spaces shown as '·', tabs as '→'):\n" +
                            GetLineContext(fileContent, fuzzyLine, 1, spanLines + 1) +
                            "  The FIND does not match the file exactly, and applying it to this near-match would duplicate a line.\n" +
                            "  READ the file and copy the FIND text verbatim (an exact FIND). Nothing was written.\n",
                            OutputColor.Error);
                        return null;
                    }

                    resolvedBlocks.Add((fuzzy.Value.origStart, fuzzy.Value.origEnd, fuzzyFinalReplace));
                    reporter(
                        $"[PATCH] Block {i + 1}: Fuzzy match at line {fuzzyLine} ({fuzzy.Value.similarity:P0} similarity).\n",
                        OutputColor.Dim);
                    continue;
                }

                // Ambiguity check on exact match
                int secondNormIdx = normContent.IndexOf(normFind, normIdx + 1, StringComparison.Ordinal);
                if (secondNormIdx >= 0)
                {
                    int line1 = fileContent.Substring(0, normToOrig[normIdx]).Count(c => c == '\n') + 1;
                    int line2 = fileContent.Substring(0, normToOrig[secondNormIdx]).Count(c => c == '\n') + 1;

                    // Show context around BOTH match sites with whitespace made visible
                    // (spaces → '·', tabs → '→') so a whitespace-only difference is not
                    // invisible. Then state the consequence the old message hid: because
                    // normalization collapses every whitespace run (including leading
                    // indentation) to a single space, an EXACT ambiguous match means the
                    // two regions differ ONLY in whitespace, so context added WITHIN the
                    // block normalizes identically at both sites and can never
                    // disambiguate. Only lines ABOVE or BELOW the block that are genuinely
                    // different in non-whitespace text can make the match unique.
                    string ctx1 = GetLineContext(fileContent, line1, 3, 3);
                    string ctx2 = GetLineContext(fileContent, line2, 3, 3);

                    reporter(
                        $"[PATCH] Block {i + 1}: Ambiguous FIND — matched at line {line1} and line {line2} in {fileName}.\n" +
                        $"  Context around line {line1} (spaces shown as '·', tabs as '→'):\n{ctx1}" +
                        $"  Context around line {line2} (spaces shown as '·', tabs as '→'):\n{ctx2}" +
                        $"  The matcher normalizes ALL whitespace (including leading indentation) to a single space,\n" +
                        $"  so these two regions differ only in whitespace — the '·' columns above are the ONLY difference.\n" +
                        $"  Adding context WITHIN the block will not help: it too normalizes away and matches both.\n" +
                        $"  To disambiguate, extend the FIND to include one or more lines ABOVE or BELOW the block\n" +
                        $"  whose text is genuinely different at the two sites (a surrounding method, field, or\n" +
                        $"  brace that appears on one side but not the other).\n",
                        OutputColor.Error);
                    return null;
                }

                int matchStart = normToOrig[normIdx];
                origStart = matchStart;
                // Include the line's leading indentation in the replaced span ONLY
                // when everything before the match on its line is whitespace (the
                // classic full-line match, where the replacement carries its own
                // indentation). A match that starts mid-line keeps origStart exactly
                // at the match: the old unconditional walk-back to line start
                // silently deleted the text before a mid-line match (field lesson:
                // a suffix match on a one-line enum erased the line's prefix).
                int lineStart = origStart;
                while (lineStart > 0 && fileContent[lineStart - 1] != '\n')
                    lineStart--;
                bool onlyIndentationBefore = true;
                for (int k = lineStart; k < origStart; k++)
                {
                    if (fileContent[k] != ' ' && fileContent[k] != '\t')
                    {
                        onlyIndentationBefore = false;
                        break;
                    }
                }
                if (onlyIndentationBefore)
                    origStart = lineStart;
                origEnd = (normIdx + normFind.Length < normToOrig.Length)
                    ? normToOrig[normIdx + normFind.Length]
                    : fileContent.Length;

                string normalizedReplace = replaceText.Replace("\r\n", "\n");
                string finalReplace = fileUsesCrlf
                    ? normalizedReplace.Replace("\n", "\r\n")
                    : normalizedReplace;
                // The walk-back above swallowed the line's real indentation into the
                // replaced span on the assumption the replacement carries its own.
                // When it does not (models frequently send unindented find/replace,
                // which whitespace-normalized matching happily accepts), restore the
                // original indentation instead of silently deleting it (field lesson
                // 2026-08-01: five patched lines landed at column 0, reported as
                // success, and the model's own read-back verification missed it).
                if (onlyIndentationBefore && lineStart < matchStart &&
                    finalReplace.Length > 0 &&
                    finalReplace[0] != ' ' && finalReplace[0] != '\t' &&
                    finalReplace[0] != '\r' && finalReplace[0] != '\n')
                    finalReplace = fileContent.Substring(lineStart, matchStart - lineStart) + finalReplace;
                resolvedBlocks.Add((origStart, origEnd, finalReplace));
            }

            if (resolvedBlocks.Count == 0)
            {
                reporter("[PATCH] No changes resolved — file not modified.\n", OutputColor.Error);
                return null;
            }

            return new PatchResolveResult
            {
                FullPath        = fullPath,
                FileName        = fileName,
                OriginalContent = fileContent,
                FileEncoding    = fileEncoding,
                Confidence      = confidence,
                ResolvedBlocks  = resolvedBlocks,
                ParsedPairs     = rawBlocks
            };
        }

        /// <summary>
        /// The content a resolved patch would produce, computed in memory without touching disk.
        /// Used by diff previews (the agent hosts' patch card, the MCP server's dry_run) so the
        /// preview is built from the same resolved blocks that <see cref="ApplyPatch"/> writes.
        /// </summary>
        public static string ComputePatchedContent(PatchResolveResult resolved)
        {
            var blocks = resolved.ResolvedBlocks
                .OrderByDescending(b => b.origStart)
                .ToList();
            string updated = resolved.OriginalContent;
            foreach (var (origStart, origEnd, finalReplace) in blocks)
                updated = updated.Substring(0, origStart) + finalReplace + updated.Substring(origEnd);
            return updated;
        }

        /// <summary>
        /// Applies a resolved patch: computes the updated content, creates a timestamped
        /// backup, and writes the file. Does not touch the backup stack, file cache, or
        /// VS document reload — those are the extension wrapper's responsibility.
        /// </summary>
        /// <param name="resolved">The resolve result from <see cref="ResolvePatch"/>.</param>
        /// <param name="backupDir">Directory where the backup file is written.</param>
        public static PatchApplyResult ApplyPatch(PatchResolveResult resolved, string backupDir)
        {
            try
            {
                // H-34 root cause: the edits were resolved (positions computed) against the file
                // as it was at RESOLVE time. AgenticExecutor resolves a whole iteration's patches
                // before applying any, so a second patch to the same file used to be spliced into
                // that stale snapshot and written over the first patch's edit — both reported
                // "Applied". Re-resolve against the file as it is now when it has changed.
                var (before, _) = ReadFilePreservingEncoding(resolved.FullPath);
                if (!string.Equals(before, resolved.OriginalContent, StringComparison.Ordinal))
                {
                    string rebaseError = RebaseOnto(resolved, before);
                    if (rebaseError != null)
                        return new PatchApplyResult { Success = false, NotLanded = true, Error = rebaseError };
                }

                // Edit order as resolved (edit N = N-th resolved block), kept for reporting and for
                // the post-write check; the splice below needs them in reverse position order.
                var edits = resolved.ResolvedBlocks.OrderBy(b => b.origStart).ToList();
                var editNumber = edits.Select(b => resolved.ResolvedBlocks.IndexOf(b) + 1).ToList();

                // Apply in reverse order so earlier positions aren't shifted by later edits
                resolved.ResolvedBlocks.Sort((a, b) => b.origStart.CompareTo(a.origStart));
                var updated = resolved.OriginalContent;
                foreach (var (origStart, origEnd, finalReplace) in resolved.ResolvedBlocks)
                    updated = updated.Substring(0, origStart) + finalReplace + updated.Substring(origEnd);

                // H-04: a .cs patch that adds a syntax error is refused before anything is written.
                string syntaxRefusal = CSharpSyntaxGate.Check(resolved.FullPath, resolved.OriginalContent, updated);
                if (syntaxRefusal != null)
                    return new PatchApplyResult { Success = false, Rejected = true, Error = syntaxRefusal };

                // Create backup before writing — non-fatal if it fails
                string backupPath = null;
                try
                {
                    Directory.CreateDirectory(backupDir);
                    string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                    backupPath = Path.Combine(backupDir,
                        $"{Path.GetFileName(resolved.FullPath)}.{timestamp}.{Guid.NewGuid():N}.bak");
                    File.Copy(resolved.FullPath, backupPath, overwrite: true);
                }
                catch { backupPath = null; }

                string toWrite = WriteHookForTest?.Invoke(resolved.FullPath, updated) ?? updated;
                File.WriteAllText(resolved.FullPath, toWrite, resolved.FileEncoding);

                // H-34 guard: never report an edit as applied without seeing it in the file.
                string landingError = VerifyLanded(resolved.FullPath, before, edits, editNumber, resolved.FileEncoding);
                if (landingError != null)
                    return new PatchApplyResult { Success = false, NotLanded = true, Error = landingError };

                return new PatchApplyResult
                {
                    Success       = true,
                    UpdatedContent = updated,
                    BackupPath    = backupPath
                };
            }
            catch (Exception ex)
            {
                return new PatchApplyResult { Success = false, Error = ex.Message };
            }
        }

        /// <summary>
        /// Test seam (H-34): when set, called with (path, content about to be written) and returns
        /// the content actually written — lets tests force an edit that does not land. Tests key it
        /// on their own temp path and return the content unchanged for any other path. Null in
        /// production.
        /// </summary>
        internal static Func<string, string, string> WriteHookForTest;

        // Re-resolves the patch's FIND/REPLACE pairs against the file's CURRENT content and
        // updates `resolved` in place. Exact matches only: the pairs were approved (or
        // auto-applied) as an exact edit, and a fuzzy re-match against changed content would be a
        // different edit than the one reported. Returns null on success, else the failure.
        private static string RebaseOnto(PatchResolveResult resolved, string current)
        {
            var diagnostics = new StringBuilder();
            PatchResolveResult rebased = null;
            if (resolved.ParsedPairs != null && resolved.ParsedPairs.Count > 0)
                rebased = ResolvePairs(resolved.ParsedPairs, resolved.FullPath, resolved.FileName,
                    current, resolved.FileEncoding, (text, _) => diagnostics.Append(text));

            if (rebased == null || rebased.Confidence != PatchConfidence.Exact)
            {
                string why = diagnostics.Length > 0
                    ? " " + Regex.Replace(diagnostics.ToString(), @"\s+", " ").Trim()
                    : "";
                return $"{Path.GetFileName(resolved.FullPath)} changed after this patch was resolved (an earlier patch in the " +
                       "same batch, or an outside write), and its FIND text no longer matches the current " +
                       $"file exactly.{why} Nothing was written — re-read the file and re-issue the edit.";
            }

            resolved.OriginalContent = rebased.OriginalContent;
            resolved.ResolvedBlocks = rebased.ResolvedBlocks;
            resolved.Confidence = rebased.Confidence;
            return null;
        }

        // Reads the file back and checks each edit at the position it targeted: a non-empty REPLACE
        // must be there verbatim (so REPLACE text that already existed elsewhere in the file proves
        // nothing on its own); a pure deletion must have lowered the count of the deleted text. On a
        // miss the whole write is undone — patch batches are documented as atomic — and the error
        // names every edit that did and did not land. Returns null when every edit landed.
        private static string VerifyLanded(
            string path, string before,
            List<(int origStart, int origEnd, string replaceText)> edits, List<int> editNumber,
            Encoding encoding)
        {
            var (after, _) = ReadFilePreservingEncoding(path);
            var landed = new List<int>();
            var missed = new List<(int n, string why)>();
            int shift = 0;
            for (int k = 0; k < edits.Count; k++)
            {
                var (start, end, replace) = edits[k];
                int at = start + shift;
                shift += replace.Length - (end - start);

                string why = null;
                if (replace.Length > 0)
                {
                    if (at < 0 || at + replace.Length > after.Length
                        || !string.Equals(after.Substring(at, replace.Length), replace, StringComparison.Ordinal))
                        why = "its REPLACE text is not at the edited position after the write";
                }
                else
                {
                    string deleted = before.Substring(start, end - start);
                    if (deleted.Length > 0 && CountOccurrences(after, deleted) >= CountOccurrences(before, deleted))
                        why = "the text it deletes is still in the file";
                }

                if (why == null) landed.Add(editNumber[k]);
                else missed.Add((editNumber[k], why));
            }

            if (missed.Count == 0) return null;

            string rollback;
            try
            {
                File.WriteAllText(path, before, encoding);
                rollback = "The batch is atomic, so the file was restored to its content before this patch";
                rollback += landed.Count > 0
                    ? $" (edit{(landed.Count > 1 ? "s" : "")} {string.Join(", ", landed.OrderBy(n => n))} had landed and {(landed.Count > 1 ? "were" : "was")} rolled back)."
                    : ".";
            }
            catch (Exception ex)
            {
                rollback = $"ROLLBACK FAILED ({ex.Message}) — the file may be partly modified; re-read it before anything else.";
            }

            var first = missed.OrderBy(m => m.n).First();
            string others = missed.Count > 1
                ? $" Also not landed: edit{(missed.Count > 2 ? "s" : "")} {string.Join(", ", missed.Skip(1).Select(m => m.n).OrderBy(n => n))}."
                : "";
            return $"edit {first.n} did not land — {first.why}.{others} {rollback}";
        }

        private static int CountOccurrences(string text, string value)
        {
            int count = 0;
            for (int i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
                count++;
            return count;
        }

        // ── Ambiguity diagnostics ─────────────────────────────────────────────

        /// <summary>
        /// Extracts up to <paramref name="linesBefore"/> lines above and
        /// <paramref name="linesAfter"/> lines below <paramref name="lineNumber"/>
        /// (1-based), with visible line numbers and whitespace made visible
        /// (spaces → '·', tabs → '→'). Used in the ambiguous-FIND diagnostic so
        /// a whitespace-only difference between two match sites is not invisible.
        /// </summary>
        private static string GetLineContext(string fileContent, int lineNumber, int linesBefore, int linesAfter)
        {
            var lines = fileContent.Split('\n');
            int first = Math.Max(1, lineNumber - linesBefore);
            int last = Math.Min(lines.Length, lineNumber + linesAfter);
            var sb = new StringBuilder();
            for (int ln = first; ln <= last; ln++)
            {
                string raw = lines[ln - 1].TrimEnd('\r');
                string visible = MakeWhitespaceVisible(raw);
                // '>>' marks the match's own line so it stands out in the block.
                string marker = ln == lineNumber ? " >>" : "   ";
                sb.Append(marker).Append(ln.ToString().PadLeft(5)).Append(':').Append(visible).Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>
        /// Renders whitespace visibly: spaces become '·' (U+00B7) and tabs become
        /// '→' (U+2192). All other characters pass through unchanged.
        /// </summary>
        private static string MakeWhitespaceVisible(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (c == ' ') sb.Append('\u00B7');
                else if (c == '\t') sb.Append('\u2192');
                else sb.Append(c);
            }
            return sb.ToString();
        }

    }
}
