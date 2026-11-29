using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>A refusal or failure of the detection; its message is French because the page shows it</summary>
    public class IntroDetectionException : Exception
    {
        public IntroDetectionException(string message)
            : base(message)
        {
        }
    }

    /// <summary>What is read once from an intro clip</summary>
    public sealed record IntroClip(string Path, double Duration, IntroFingerprint Fingerprint, List<short[]> Frames);

    /// <summary>Position of the intro in one video; Start/End are in seconds and only meaningful when Found</summary>
    public sealed record IntroDetection(bool Found, double Start, double End, double Likeness, double? NextLikeness, bool PlacedOnPicture);

    /// <summary>
    /// Finds an intro clip inside a video with the server's ffmpeg: the sound's spectrum (<see cref="IntroFingerprint"/>),
    /// then small grayscale frames to place the start on the nearest frame. Reads the files only.
    /// </summary>
    public class IntroDetector
    {
        public const double MinClipSeconds = 3;
        public const double MaxClipSeconds = 180;

        /// <summary>Version of the detection: results of another one are computed again</summary>
        public const int Method = 2;

        /// <summary>An encoded clip of exactly the minimum length may be a few frames short</summary>
        private const double LengthTolerance = 0.1;

        /// <summary>Only the first seconds of a long clip are compared on the picture</summary>
        private const int MaxPictureSeconds = 20;

        private static readonly TimeSpan FfmpegTimeout = TimeSpan.FromMinutes(10);
        private static readonly Regex DurationLine = new Regex(@"Duration:\s*(\d+):(\d\d):(\d\d(?:\.\d+)?)", RegexOptions.Compiled);

        private readonly IMediaEncoder _mediaEncoder;
        private readonly ILogger _logger;

        public IntroDetector(IMediaEncoder mediaEncoder, ILogger logger)
        {
            _mediaEncoder = mediaEncoder;
            _logger = logger;
        }

        /// <summary>Reads and validates an intro clip</summary>
        public async Task<IntroClip> ReadClipAsync(string path, CancellationToken cancellationToken)
        {
            var duration = await ReadDurationAsync(path, cancellationToken);
            if (duration == null)
            {
                throw new IntroDetectionException("Impossible de lire la durée de l'extrait.");
            }

            if (duration < MinClipSeconds - LengthTolerance || duration > MaxClipSeconds + LengthTolerance)
            {
                throw new IntroDetectionException(string.Format(
                    CultureInfo.InvariantCulture,
                    "L'extrait doit durer entre {0} et {1} secondes (ici {2:0} s).",
                    MinClipSeconds,
                    MaxClipSeconds,
                    duration));
            }

            var fingerprint = await FingerprintAsync(path, null, cancellationToken);
            if (!IntroMatcher.IsUsable(fingerprint))
            {
                throw new IntroDetectionException("Le son de l'extrait est silencieux ou constant : il ne permet pas de reconnaître l'intro.");
            }

            List<short[]> frames;
            try
            {
                frames = await FramesAsync(path, 0, Math.Min(duration.Value, MaxPictureSeconds), cancellationToken);
            }
            catch (IntroDetectionException ex)
            {
                // No usable picture: the audio position is used as it is
                _logger.LogDebug("⏭️ [INTRO] No picture read from the clip: {Error}", ex.Message);
                frames = new List<short[]>();
            }

            return new IntroClip(path, duration.Value, fingerprint, frames);
        }

        /// <summary>
        /// Searches clips in a video, whose sound is read once. SearchSeconds limits where each intro may start (0 = anywhere).
        /// </summary>
        public async Task<List<IntroDetection>> DetectAsync(
            IReadOnlyList<(IntroClip Clip, double SearchSeconds)> clips, string videoPath, CancellationToken cancellationToken)
        {
            double? limit = clips.Any(c => c.SearchSeconds <= 0) ? null : clips.Max(c => c.SearchSeconds + c.Clip.Duration);
            var video = await FingerprintAsync(videoPath, limit, cancellationToken);
            var found = new List<IntroDetection>(clips.Count);
            foreach (var (clip, searchSeconds) in clips)
            {
                found.Add(await PlaceAsync(clip, searchSeconds, video, videoPath, cancellationToken));
            }

            return found;
        }

        private async Task<IntroDetection> PlaceAsync(
            IntroClip clip, double searchSeconds, IntroFingerprint video, string videoPath, CancellationToken cancellationToken)
        {
            var maxStart = searchSeconds > 0 ? (int)(searchSeconds / IntroFingerprint.HopSeconds) : int.MaxValue;
            var match = IntroMatcher.FindAudio(clip.Fingerprint, video, maxStart);
            if (match == null)
            {
                // Shorter than the clip: the intro cannot be inside
                return new IntroDetection(false, 0, 0, 0, null, false);
            }

            var (position, likeness, next) = match.Value;
            if (likeness < IntroMatcher.MinLikenessWithPicture)
            {
                return new IntroDetection(false, 0, 0, likeness, next, false);
            }

            var doubtful = likeness < IntroMatcher.MinLikeness;
            var start = position * IntroFingerprint.HopSeconds;
            var onPicture = false;
            if (clip.Frames.Count > 0)
            {
                try
                {
                    var windowStart = Math.Max(0, start - IntroMatcher.RefineWindow);
                    var before = start - windowStart;
                    var seconds = before + IntroMatcher.RefineWindow + (clip.Frames.Count / (double)IntroMatcher.FramesPerSecond);
                    var frames = await FramesAsync(videoPath, windowStart, seconds, cancellationToken);
                    var shift = IntroMatcher.FindPicture(
                        clip.Frames, frames, (int)((before + IntroMatcher.RefineWindow) * IntroMatcher.FramesPerSecond), doubtful);
                    if (shift != null)
                    {
                        start = windowStart + (shift.Value / (double)IntroMatcher.FramesPerSecond);
                        onPicture = true;
                    }
                }
                catch (IntroDetectionException ex)
                {
                    _logger.LogDebug("⏭️ [INTRO] Picture not compared for {Path}: {Error}", videoPath, ex.Message);
                }
            }

            return doubtful && !onPicture
                ? new IntroDetection(false, 0, 0, likeness, next, false)
                : new IntroDetection(true, start, start + clip.Duration, likeness, next, onPicture);
        }

        /// <summary>
        /// Writes a clip cut out of a video, re-encoded so that it starts and ends exactly where asked and plays in a
        /// browser (H.264 up to 480 lines + AAC). The source is only read.
        /// </summary>
        public async Task CutAsync(string videoPath, double start, double seconds, string target, CancellationToken cancellationToken)
        {
            await OutputAsync(
                new List<string>
                {
                    "-v", "error", "-nostdin", "-y", "-protocol_whitelist", "file,pipe", "-ss", Number(start), "-t", Number(seconds),
                    "-i", "file:" + videoPath, "-map", "0:v:0?", "-map", "0:a:0", "-sn", "-dn",
                    "-vf", "scale=-2:'trunc(min(480,ih)/2)*2'", "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p",
                    "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", "-f", "mp4", "file:" + target
                },
                "Découpe impossible",
                cancellationToken);
        }

        private async Task<double?> ReadDurationAsync(string path, CancellationToken cancellationToken)
        {
            // "ffmpeg -i" with no output exits with an error after printing the file's description
            var (_, _, error) = await RunAsync(new[] { "-hide_banner", "-nostdin", "-protocol_whitelist", "file,pipe", "-i", "file:" + path }, cancellationToken);
            var match = DurationLine.Match(error);
            return match.Success
                ? (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 3600)
                  + (int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) * 60)
                  + double.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture)
                : null;
        }

        private async Task<IntroFingerprint> FingerprintAsync(string path, double? seconds, CancellationToken cancellationToken)
        {
            var args = new List<string> { "-v", "error", "-nostdin", "-protocol_whitelist", "file,pipe" };
            if (seconds != null)
            {
                args.AddRange(new[] { "-t", Number(seconds.Value) });
            }

            args.AddRange(new[]
            {
                "-i", "file:" + path, "-map", "0:a:0", "-vn", "-sn",
                // first_pts=0 pads a late audio track, so that positions stay video positions
                "-af", "aresample=async=1:first_pts=0",
                "-ac", "1", "-ar", IntroFingerprint.SampleRate.ToString(CultureInfo.InvariantCulture), "-f", "s16le", "pipe:1"
            });
            var data = await OutputAsync(args, "Lecture du son impossible", cancellationToken);
            var samples = new short[data.Length / 2];
            Buffer.BlockCopy(data, 0, samples, 0, samples.Length * 2);
            return IntroFingerprint.Compute(samples);
        }

        private async Task<List<short[]>> FramesAsync(string path, double start, double seconds, CancellationToken cancellationToken)
        {
            var filter = $"fps={IntroMatcher.FramesPerSecond},scale={IntroMatcher.FrameWidth}:{IntroMatcher.FrameHeight}:flags=area,format=gray";
            var data = await OutputAsync(
                new List<string>
                {
                    "-v", "error", "-nostdin", "-protocol_whitelist", "file,pipe", "-ss", Number(start), "-t", Number(seconds),
                    "-i", "file:" + path, "-map", "0:v:0", "-an", "-sn", "-vf", filter, "-f", "rawvideo", "pipe:1"
                },
                "Lecture de l'image impossible",
                cancellationToken);
            return IntroMatcher.ReadFrames(data);
        }

        private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

        private async Task<byte[]> OutputAsync(IReadOnlyList<string> args, string failure, CancellationToken cancellationToken)
        {
            var (code, output, error) = await RunAsync(args, cancellationToken);
            if (code != 0)
            {
                var last = error.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
                throw new IntroDetectionException($"{failure} : {last ?? "ffmpeg code " + code.ToString(CultureInfo.InvariantCulture)}");
            }

            return output;
        }

        private async Task<(int Code, byte[] Output, string Error)> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
        {
            var ffmpeg = _mediaEncoder.EncoderPath;
            if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg))
            {
                throw new IntroDetectionException("ffmpeg est introuvable (le chemin de Jellyfin est vide).");
            }

            var info = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var a in args)
            {
                info.ArgumentList.Add(a);
            }

            using var process = new Process { StartInfo = info };
            var error = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (e.Data != null && error.Length < 20000) { error.AppendLine(e.Data); } };
            process.Start();
            process.BeginErrorReadLine();

            using var timeout = new CancellationTokenSource(FfmpegTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            using var output = new MemoryStream();
            try
            {
                await process.StandardOutput.BaseStream.CopyToAsync(output, linked.Token);
                await process.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                cancellationToken.ThrowIfCancellationRequested();
                throw new IntroDetectionException("ffmpeg : délai dépassé.");
            }

            return (process.ExitCode, output.ToArray(), error.ToString());
        }
    }
}
