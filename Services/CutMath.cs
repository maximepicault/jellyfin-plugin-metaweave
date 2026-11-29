using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>A passage removed from a video, in seconds of the video before the removal</summary>
    public readonly record struct Removal(double Start, double End);

    /// <summary>
    /// What moves with a passage cut out of a video (no file, no process): positions, SubRip / WebVTT / ASS subtitles.
    /// </summary>
    public static class CutMath
    {
        private static readonly Regex TextTiming = new Regex(
            @"^(\s*)((?:\d+:)?\d{1,2}:\d{2}[,.]\d{1,3})(\s*-->\s*)((?:\d+:)?\d{1,2}:\d{2}[,.]\d{1,3})(.*)$", RegexOptions.Compiled);

        private static readonly Regex AssEvent = new Regex(
            @"^(Dialogue|Comment):(\s*[^,]*,)(\d+:\d{2}:\d{2}\.\d{2}),(\d+:\d{2}:\d{2}\.\d{2}),(.*)$", RegexOptions.Compiled);

        /// <summary>Where a moment of the former video is in the cut one (a moment inside the passage: where it was cut)</summary>
        public static double Map(double seconds, Removal removal) =>
            seconds <= removal.Start ? seconds : (seconds >= removal.End ? seconds - (removal.End - removal.Start) : removal.Start);

        /// <summary>The same through several cuts, made one after the other</summary>
        public static double Map(double seconds, IEnumerable<Removal> removals) => removals.Aggregate(seconds, Map);

        /// <summary>New times of something shown from start to end; null when nothing of it is left</summary>
        public static (double Start, double End)? Map(double start, double end, Removal removal)
        {
            var (from, to) = (Map(start, removal), Map(end, removal));
            return to - from < 0.05 ? null : (from, to);
        }

        /// <summary>SubRip or WebVTT text with its cues moved; cues wholly inside the passage are dropped</summary>
        public static string ShiftTimedText(string text, Removal removal, bool webVtt)
        {
            var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var blocks = Regex.Split(text.Replace("\r\n", "\n", StringComparison.Ordinal), "\n[ \t]*\n");
            var kept = new List<string>();
            var number = 0;
            foreach (var block in blocks)
            {
                var lines = block.Split('\n').ToList();
                var at = lines.FindIndex(l => TextTiming.IsMatch(l));
                if (at < 0)
                {
                    // The WebVTT header, notes, styles
                    if (block.Trim().Length > 0)
                    {
                        kept.Add(block.TrimEnd('\n'));
                    }

                    continue;
                }

                var match = TextTiming.Match(lines[at]);
                var moved = Map(Seconds(match.Groups[2].Value), Seconds(match.Groups[4].Value), removal);
                if (moved == null)
                {
                    continue;
                }

                lines[at] = match.Groups[1].Value + Stamp(moved.Value.Start, webVtt) + match.Groups[3].Value
                    + Stamp(moved.Value.End, webVtt) + match.Groups[5].Value;
                number++;
                // SubRip numbers its cues: they stay consecutive
                if (!webVtt && at > 0 && int.TryParse(lines[at - 1].Trim().TrimStart('﻿'), out _))
                {
                    lines[at - 1] = number.ToString(CultureInfo.InvariantCulture);
                }

                kept.Add(string.Join("\n", lines).TrimEnd('\n'));
            }

            return string.Join("\n\n", kept).Replace("\n", newline, StringComparison.Ordinal) + newline;
        }

        /// <summary>ASS / SSA text with its events moved; styles and the rest are untouched</summary>
        public static string ShiftAss(string text, Removal removal)
        {
            var result = new StringBuilder(text.Length);
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                var ending = lines[i].Length > line.Length ? "\r" : string.Empty;
                var match = AssEvent.Match(line);
                if (match.Success)
                {
                    var moved = Map(Seconds(match.Groups[3].Value), Seconds(match.Groups[4].Value), removal);
                    if (moved == null)
                    {
                        continue;
                    }

                    line = $"{match.Groups[1].Value}:{match.Groups[2].Value}{AssStamp(moved.Value.Start)},{AssStamp(moved.Value.End)},{match.Groups[5].Value}";
                }

                result.Append(line).Append(ending);
                if (i < lines.Length - 1)
                {
                    result.Append('\n');
                }
            }

            return result.ToString();
        }

        private static double Seconds(string stamp) =>
            stamp.Replace(',', '.').Split(':').Aggregate(0.0, (total, part) => (total * 60) + double.Parse(part, CultureInfo.InvariantCulture));

        private static string Stamp(double seconds, bool webVtt)
        {
            var time = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0:00}:{1:00}:{2:00}{3}{4:000}",
                (int)time.TotalHours,
                time.Minutes,
                time.Seconds,
                webVtt ? "." : ",",
                time.Milliseconds);
        }

        private static string AssStamp(double seconds)
        {
            var time = TimeSpan.FromMilliseconds(Math.Round(seconds * 100) * 10);
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}.{3:00}", (int)time.TotalHours, time.Minutes, time.Seconds, time.Milliseconds / 10);
        }
    }
}
