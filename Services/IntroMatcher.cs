using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>Best position of an intro clip's audio fingerprint inside a video's</summary>
    public readonly record struct AudioMatch(int Position, double BitError, double? NextBitError);

    /// <summary>
    /// Pure comparisons behind the intro detection (no file, no process): Chromaprint fingerprints for the audio,
    /// small grayscale frames to place the start on the picture. Same method as tools/intro-detect/detect.py.
    /// </summary>
    public static class IntroMatcher
    {
        /// <summary>Time between two fingerprint values: 4096-sample frames moving by a third (1365 samples at 11025 Hz)</summary>
        public const double HopSeconds = (4096 / 3) / 11025.0;

        /// <summary>
        /// Share of differing bits above which the clip is considered absent. Unrelated audio sits near 0.5 (0.34 seen
        /// with a 6 s clip), the same audio re-encoded well below 0.15.
        /// </summary>
        public const double MaxBitError = 0.25;

        public const int FramesPerSecond = 25;
        public const int FrameWidth = 16;
        public const int FrameHeight = 9;
        public const int FrameSize = FrameWidth * FrameHeight;

        /// <summary>Seconds searched on each side of the audio position</summary>
        public const double RefineWindow = 1.0;

        /// <summary>Mean grey level difference (0-255) still counted as "same picture"</summary>
        private const double RefineMaxDifference = 18.0;

        /// <summary>The best shift must beat the median shift by this factor, otherwise the picture says nothing</summary>
        private const double RefineContrast = 0.8;

        /// <summary>Slides the clip along the video; null when the video is shorter than the clip</summary>
        public static AudioMatch? FindAudio(uint[] clip, uint[] video)
        {
            if (clip == null || video == null || clip.Length == 0 || video.Length < clip.Length)
            {
                return null;
            }

            var errors = new double[video.Length - clip.Length + 1];
            var best = 0;
            for (var start = 0; start < errors.Length; start++)
            {
                long bits = 0;
                for (var i = 0; i < clip.Length; i++)
                {
                    bits += BitOperations.PopCount(clip[i] ^ video[start + i]);
                }

                errors[start] = bits / (32.0 * clip.Length);
                if (errors[start] < errors[best])
                {
                    best = start;
                }
            }

            // Best score away from the match: the further from it, the surer the match
            var away = clip.Length / 2;
            double? next = null;
            for (var i = 0; i < errors.Length; i++)
            {
                if (Math.Abs(i - best) > away && (next == null || errors[i] < next))
                {
                    next = errors[i];
                }
            }

            return new AudioMatch(best, errors[best], next);
        }

        /// <summary>
        /// Splits raw gray frames and removes each frame's mean, so that a brightness change is ignored.
        /// </summary>
        public static List<short[]> ReadFrames(byte[] raw)
        {
            var frames = new List<short[]>();
            for (var offset = 0; raw != null && offset + FrameSize <= raw.Length; offset += FrameSize)
            {
                var sum = 0;
                for (var i = 0; i < FrameSize; i++)
                {
                    sum += raw[offset + i];
                }

                var mean = sum / FrameSize;
                var frame = new short[FrameSize];
                for (var i = 0; i < FrameSize; i++)
                {
                    frame[i] = (short)(raw[offset + i] - mean);
                }

                frames.Add(frame);
            }

            return frames;
        }

        /// <summary>
        /// Index of the video frame where the clip's frames fit best, searched from 0 to <paramref name="maxShift"/>;
        /// null when the pictures do not agree (other title card, still picture, other video).
        /// </summary>
        public static int? FindPicture(IReadOnlyList<short[]> clip, IReadOnlyList<short[]> video, int maxShift)
        {
            if (clip == null || video == null || clip.Count == 0)
            {
                return null;
            }

            var scores = new List<double>();
            for (var shift = 0; shift <= maxShift && shift < video.Count; shift++)
            {
                var count = Math.Min(clip.Count, video.Count - shift);
                if (count < clip.Count / 2)
                {
                    break;
                }

                long difference = 0;
                for (var f = 0; f < count; f++)
                {
                    var a = clip[f];
                    var b = video[shift + f];
                    for (var i = 0; i < FrameSize; i++)
                    {
                        difference += Math.Abs(a[i] - b[i]);
                    }
                }

                scores.Add(difference / (double)(count * FrameSize));
            }

            if (scores.Count < 3)
            {
                return null;
            }

            var best = 0;
            for (var i = 1; i < scores.Count; i++)
            {
                if (scores[i] < scores[best])
                {
                    best = i;
                }
            }

            var sorted = scores.OrderBy(s => s).ToList();
            var median = sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[(sorted.Count / 2) - 1] + sorted[sorted.Count / 2]) / 2;
            if (scores[best] > RefineMaxDifference || scores[best] > RefineContrast * median)
            {
                return null;
            }

            return best;
        }
    }
}
