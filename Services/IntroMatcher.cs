using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// Best position (frame) of an intro clip's sound inside a video's, with its likeness (1 = identical) and the best
    /// likeness found elsewhere
    /// </summary>
    public readonly record struct AudioMatch(int Position, double Likeness, double? NextLikeness);

    /// <summary>
    /// Pure comparisons behind the intro detection (no file, no process): sound fingerprints (<see cref="IntroFingerprint"/>)
    /// to find the clip, small grayscale frames to place the start on the picture.
    /// </summary>
    public static class IntroMatcher
    {
        /// <summary>
        /// Likeness from which the sound alone is enough. With 3 to 10 s clips, measured at 0.92 or more when present and
        /// re-encoded, 0.62 at most on unrelated sound (generated music, synthetic speech, system sounds).
        /// </summary>
        public const double MinLikeness = 0.65;

        /// <summary>Under <see cref="MinLikeness"/> (a voice over the intro, say) the picture must clearly agree too</summary>
        public const double MinLikenessWithPicture = 0.45;

        /// <summary>Fewer audible frames than this (about 1.5 s of sound) cannot identify anything</summary>
        public const int MinAudibleFrames = 64;

        /// <summary>A long clip is compared on this many of its frames, spread over its length: enough, and fast</summary>
        private const int MaxComparedFrames = 256;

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

        // To confirm a doubtful sound, the picture must have something to show and agree much better than for placing a start
        private const double ConfirmMinTexture = 10.0;
        private const double ConfirmMaxDifference = 12.0;
        private const double ConfirmContrast = 0.6;

        /// <summary>
        /// Whether a clip's sound can identify anything: enough audible time, and a sound that changes (a held tone or a
        /// hiss, whose bands stay level, cannot)
        /// </summary>
        public static bool IsUsable(IntroFingerprint clip)
        {
            var heard = Enumerable.Range(0, clip.Frames).Where(i => clip.Audible[i]).ToArray();
            if (heard.Length < MinAudibleFrames)
            {
                return false;
            }

            double variance = 0;
            for (var band = 0; band < IntroFingerprint.Bands; band++)
            {
                var mean = heard.Average(f => (double)clip.Levels[(f * IntroFingerprint.Bands) + band]);
                variance += heard.Average(f => Math.Pow(clip.Levels[(f * IntroFingerprint.Bands) + band] - mean, 2));
            }

            return variance / IntroFingerprint.Bands >= 4.0;
        }

        /// <summary>
        /// Slides the clip along the video and keeps the most alike position: the correlation of the band levels, each band
        /// taken around its own average so that volume and equalisation do not count; the clip's silent moments are left
        /// out. Null when the video is shorter than the clip or the clip has (almost) no sound. No position after
        /// <paramref name="maxStart"/> is looked at.
        /// </summary>
        public static AudioMatch? FindAudio(IntroFingerprint clip, IntroFingerprint video, int maxStart = int.MaxValue)
        {
            if (clip == null || video == null || video.Frames < clip.Frames)
            {
                return null;
            }

            var heard = Enumerable.Range(0, clip.Frames).Where(i => clip.Audible[i]).ToArray();
            if (heard.Length < MinAudibleFrames)
            {
                return null;
            }

            const int bands = IntroFingerprint.Bands;
            var count = Math.Min(heard.Length, MaxComparedFrames);
            var used = Enumerable.Range(0, count).Select(i => heard[(int)((long)i * heard.Length / count)]).ToArray();

            // The clip, each band centred on its average
            var reference = new float[count * bands];
            double referenceNorm = 0;
            for (var band = 0; band < bands; band++)
            {
                var mean = used.Average(f => (double)clip.Levels[(f * bands) + band]);
                for (var k = 0; k < count; k++)
                {
                    var value = (float)(clip.Levels[(used[k] * bands) + band] - mean);
                    reference[(k * bands) + band] = value;
                    referenceNorm += value * value;
                }
            }

            if (referenceNorm <= 0)
            {
                return null;
            }

            var likeness = new double[Math.Min(video.Frames - clip.Frames, Math.Max(0, maxStart)) + 1];
            var best = 0;
            var sums = new double[bands];
            var squares = new double[bands];
            for (var start = 0; start < likeness.Length; start++)
            {
                Array.Clear(sums);
                Array.Clear(squares);
                double product = 0;
                for (var k = 0; k < count; k++)
                {
                    var offset = (start + used[k]) * bands;
                    for (var band = 0; band < bands; band++)
                    {
                        var value = video.Levels[offset + band];
                        sums[band] += value;
                        squares[band] += value * value;
                        product += reference[(k * bands) + band] * value;
                    }
                }

                double videoNorm = 0;
                for (var band = 0; band < bands; band++)
                {
                    videoNorm += squares[band] - (sums[band] * sums[band] / count);
                }

                // A constant sound (silence, a held tone) has nothing to compare
                likeness[start] = videoNorm > count ? product / Math.Sqrt(referenceNorm * videoNorm) : 0;
                if (likeness[start] > likeness[best])
                {
                    best = start;
                }
            }

            // Best score away from the match: the further from it, the surer the match
            var away = clip.Frames / 2;
            double? next = null;
            for (var i = 0; i < likeness.Length; i++)
            {
                if (Math.Abs(i - best) > away && (next == null || likeness[i] > next))
                {
                    next = likeness[i];
                }
            }

            return new AudioMatch(best, likeness[best], next);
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
        /// null when the pictures do not agree (other title card, still picture, other video). With <paramref name="confirm"/>,
        /// the answer must be sure enough to accept an intro whose sound is doubtful.
        /// </summary>
        public static int? FindPicture(IReadOnlyList<short[]> clip, IReadOnlyList<short[]> video, int maxShift, bool confirm = false)
        {
            if (clip == null || video == null || clip.Count == 0
                || (confirm && clip.Average(f => f.Average(p => (double)Math.Abs(p))) < ConfirmMinTexture))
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
            if (scores[best] > (confirm ? ConfirmMaxDifference : RefineMaxDifference)
                || scores[best] > (confirm ? ConfirmContrast : RefineContrast) * median)
            {
                return null;
            }

            return best;
        }
    }
}
