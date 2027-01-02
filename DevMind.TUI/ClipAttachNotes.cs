// File: ClipAttachNotes.cs  v1.0
// Copyright (c) iOnline Consulting LLC. All rights reserved.
//
// The text appended to a typed message when auto-attach stages clips: the clip
// rides THIS request, so the model must not re-open it with view_image and pay
// for it twice. Pure over the detections that were actually staged (never the
// ones refused or dropped), so it is testable without a TUI or an LLM client.

using System.Collections.Generic;
using System.IO;

namespace DevMind
{
    internal static class ClipAttachNotes
    {
        /// <summary>The message as sent: the typed text, then one
        /// <c>[attached to this message: …]</c> line per staged clip. Images
        /// stay exactly as typed — they carry no such note.</summary>
        internal static string AppendAttachedClipNotes(string message, IReadOnlyList<DetectedImage> stagedClips)
        {
            if (stagedClips.Count == 0)
                return message;
            var lines = new List<string>(stagedClips.Count);
            foreach (var clip in stagedClips)
                lines.Add($"[attached to this message: {Path.GetFileName(clip.FullPath)} - no need to open it with view_image]");
            return message + "\n" + string.Join("\n", lines);
        }
    }
}
