// File: TextFileFormat.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The on-disk format of an EXISTING text file — its encoding/BOM and its dominant line ending —
// so an edit writes the file back the way it found it.
//
// Field evidence: job-1676's edits (and a driver-side patch on 2026-09-24) stripped the UTF-8
// BOM from installer .ps1 files that must keep it — Windows PowerShell 5.1 reads a BOM-less
// script as ANSI and mangles every non-ASCII character. patch_file dropped it on purpose for
// "script" extensions; create_file-overwrite and append_file wrote File.WriteAllText's default
// (UTF-8, no BOM) whatever the file had, and the MCP tools forced BOM-less for scripts and a BOM
// for everything else.
//
// The rule now: an existing file keeps its BOM (or lack of one) and its dominant line ending.
// New files: WriteNew — UTF-8 without BOM (H-22), EXCEPT a new PowerShell script (.ps1/.psm1/
// .psd1), which gets a BOM (H-79), because Windows PowerShell 5.1 reads a BOM-less script as
// ANSI and a single em dash in a string then breaks the parse. Line ending is chosen by
// NewFileLineEnding (H-30) and is unaffected by any of this.
//
// Encoding detection is PatchEngine.ReadFilePreservingEncoding — one BOM detector, shared.

using System;
using System.IO;
using System.Text;

namespace DevMind
{
    public sealed class TextFileFormat
    {
        /// <summary>The file's encoding, carrying its BOM (or not) as found.</summary>
        public Encoding Encoding { get; }

        /// <summary>"\r\n" or "\n" — the file's dominant line ending; null when it has no
        /// line breaks (then new text is written as given).</summary>
        public string NewLine { get; }

        private TextFileFormat(Encoding encoding, string newLine)
        {
            Encoding = encoding;
            NewLine = newLine;
        }

        /// <summary>Reads an existing file's format. The file must exist.</summary>
        public static TextFileFormat Detect(string path)
        {
            var (content, encoding) = PatchEngine.ReadFilePreservingEncoding(path);
            return new TextFileFormat(encoding, DominantNewLine(content));
        }

        /// <summary>"\r\n" when CRLF breaks outnumber bare LF breaks, "\n" when there are
        /// any breaks otherwise, null for a single-line file.</summary>
        public static string DominantNewLine(string content)
        {
            if (string.IsNullOrEmpty(content)) return null;
            int crlf = 0, lf = 0;
            for (int i = 0; i < content.Length; i++)
            {
                if (content[i] != '\n') continue;
                if (i > 0 && content[i - 1] == '\r') crlf++;
                else lf++;
            }
            if (crlf + lf == 0) return null;
            return crlf > lf ? "\r\n" : "\n";
        }

        /// <summary><paramref name="text"/> with every line break converted to the file's
        /// dominant line ending (unchanged when the file has none).</summary>
        public string NormalizeLineEndings(string text)
        {
            if (string.IsNullOrEmpty(text) || NewLine == null) return text;
            string lf = text.Replace("\r\n", "\n");
            return NewLine == "\n" ? lf : lf.Replace("\n", "\r\n");
        }

        /// <summary>Writes <paramref name="text"/> exactly as given, in the file's encoding.</summary>
        public void Write(string path, string text) => File.WriteAllText(path, text, Encoding);

        /// <summary>UTF-8 with a BOM — what a new PowerShell script needs (H-79).</summary>
        private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

        /// <summary>UTF-8 without a BOM — every other new file (H-22).</summary>
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        /// <summary>
        /// The encoding a NEW file at <paramref name="path"/> is written with (H-79).
        /// A PowerShell script — .ps1 / .psm1 / .psd1, case-insensitive — gets UTF-8 WITH a BOM:
        /// Windows PowerShell 5.1 reads a BOM-less script as ANSI, so an em dash inside a "..."
        /// string decodes as "â€"" and the curly quote closes the string — "The string is missing
        /// the terminator", and the script never runs (2026-12-04, an agent-written helper script).
        /// EVERY other extension stays UTF-8 without BOM (H-22: a BOM'd commit-message file put
        /// U+FEFF at the start of the git subject). This decides NEW files only — an existing file
        /// keeps whatever it had (<see cref="Detect"/>), so an existing BOM-less .ps1 stays BOM-less.
        /// </summary>
        public static Encoding NewFileEncoding(string path)
        {
            string ext = Path.GetExtension(path);
            return ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".psm1", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".psd1", StringComparison.OrdinalIgnoreCase)
                ? Utf8WithBom
                : Utf8NoBom;
        }

        /// <summary>
        /// Creates a NEW text file: <paramref name="text"/> normalised to the line ending
        /// <see cref="NewFileLineEnding.Choose"/> picks for the path (H-30), written with
        /// <paramref name="newFileEncoding"/> (default: <see cref="NewFileEncoding"/> — UTF-8 with a
        /// BOM for a new PowerShell script (H-79), UTF-8 without BOM for everything else (H-22)).
        /// Every tool path that creates a file goes through here. Returns the text actually written,
        /// for callers that cache it.
        /// </summary>
        public static string WriteNew(string path, string text, Encoding newFileEncoding = null)
        {
            string written = NewFileLineEnding.Apply(path, text ?? string.Empty);
            File.WriteAllText(path, written, newFileEncoding ?? NewFileEncoding(path));
            return written;
        }

        /// <summary>
        /// Replaces the whole content of <paramref name="path"/>. An existing file keeps its
        /// BOM/encoding and dominant line ending; a new file goes through <see cref="WriteNew"/>.
        /// Returns the text actually written, for callers that cache it.
        /// </summary>
        public static string WritePreserving(string path, string text, Encoding newFileEncoding = null)
        {
            text ??= string.Empty;
            if (!File.Exists(path))
                return WriteNew(path, text, newFileEncoding);
            var format = Detect(path);
            string written = format.NormalizeLineEndings(text);
            format.Write(path, written);
            return written;
        }
    }
}
