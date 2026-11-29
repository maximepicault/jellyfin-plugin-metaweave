using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>A refusal or failure of a cut; its message is French because the page shows it</summary>
    public class CutException : Exception
    {
        public CutException(string message)
            : base(message)
        {
        }
    }

    /// <summary>One stream of a video, as ffprobe describes it</summary>
    public sealed class CutStream
    {
        public int Index { get; set; }

        public string Type { get; set; }

        public string Codec { get; set; }

        public string CodecTag { get; set; }

        public string PixelFormat { get; set; }

        public string ColorTransfer { get; set; }

        public string ColorPrimaries { get; set; }

        public string ColorSpace { get; set; }

        public int ReorderFrames { get; set; }

        public double FrameRate { get; set; }

        public int Channels { get; set; }

        public long BitRate { get; set; }

        public bool DolbyVision { get; set; }

        public bool Picture { get; set; }

        public string Language { get; set; }

        public string Title { get; set; }

        public List<string> Dispositions { get; set; } = new List<string>();
    }

    public sealed record CutChapter(double Start, double End, string Title);

    /// <summary>What a cut needs to know about a video; times are in seconds from its beginning</summary>
    public sealed record CutProbe(double Duration, double StartTime, List<CutStream> Streams, List<CutChapter> Chapters)
    {
        public CutStream Video => Streams.FirstOrDefault(s => s.Type == "video" && !s.Picture);

        public IEnumerable<CutStream> Of(string type) => Streams.Where(s => s.Type == type && !s.Picture);
    }

    /// <summary>A keyframe: where it is shown and where it is decoded, in the file's own timestamps</summary>
    public readonly record struct KeyFrame(double Time, double DecodeTime);

    /// <summary>
    /// Writes a copy of a video without one passage, with the server's ffmpeg; the source is only read.
    /// "fast" copies the streams and can only cut at keyframes; "precise" encodes picture and sound again and cuts where
    /// asked. Text subtitles are moved by the plugin, chapters too.
    /// </summary>
    public class EpisodeCutter
    {
        private static readonly TimeSpan CutTimeout = TimeSpan.FromHours(12);
        private static readonly HashSet<string> TextSubtitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "subrip", "srt", "ass", "ssa", "webvtt", "mov_text", "text"
        };

        private readonly IMediaEncoder _mediaEncoder;
        private readonly ILogger _logger;

        public EpisodeCutter(IMediaEncoder mediaEncoder, ILogger logger)
        {
            _mediaEncoder = mediaEncoder;
            _logger = logger;
        }

        private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

        public async Task<CutProbe> ProbeAsync(string path, CancellationToken cancellationToken)
        {
            var json = await OutputAsync(
                _mediaEncoder.ProbePath,
                new[] { "-v", "error", "-protocol_whitelist", "file,pipe", "-print_format", "json", "-show_format", "-show_streams", "-show_chapters", "file:" + path },
                "Lecture du fichier impossible",
                cancellationToken);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var format = root.GetProperty("format");
            var duration = Value(format, "duration");
            if (duration <= 0)
            {
                throw new CutException("La durée de la vidéo est inconnue.");
            }

            var startTime = Value(format, "start_time");
            var streams = root.GetProperty("streams").EnumerateArray().Select(s =>
            {
                var tags = s.TryGetProperty("tags", out var t) ? t : default;
                var disposition = s.TryGetProperty("disposition", out var d)
                    ? d.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Number && p.Value.GetInt32() == 1).Select(p => p.Name).ToList()
                    : new List<string>();
                var rate = Text(s, "avg_frame_rate")?.Split('/');
                return new CutStream
                {
                    Index = s.GetProperty("index").GetInt32(),
                    Type = Text(s, "codec_type"),
                    Codec = Text(s, "codec_name"),
                    CodecTag = Text(s, "codec_tag_string"),
                    PixelFormat = Text(s, "pix_fmt"),
                    ColorTransfer = Text(s, "color_transfer"),
                    ColorPrimaries = Text(s, "color_primaries"),
                    ColorSpace = Text(s, "color_space"),
                    ReorderFrames = (int)Value(s, "has_b_frames"),
                    FrameRate = rate?.Length == 2 && double.TryParse(rate[0], CultureInfo.InvariantCulture, out var n)
                        && double.TryParse(rate[1], CultureInfo.InvariantCulture, out var m) && m > 0 ? n / m : 0,
                    Channels = (int)Value(s, "channels"),
                    BitRate = (long)Value(s, "bit_rate"),
                    DolbyVision = s.TryGetProperty("side_data_list", out var side) && side.GetRawText().Contains("DOVI", StringComparison.OrdinalIgnoreCase),
                    Picture = disposition.Contains("attached_pic"),
                    Language = tags.ValueKind == JsonValueKind.Object ? Text(tags, "language") : null,
                    Title = tags.ValueKind == JsonValueKind.Object ? Text(tags, "title") : null,
                    Dispositions = disposition
                };
            }).ToList();
            var chapters = root.TryGetProperty("chapters", out var list)
                ? list.EnumerateArray().Select(c => new CutChapter(
                    Value(c, "start_time") - startTime,
                    Value(c, "end_time") - startTime,
                    c.TryGetProperty("tags", out var t) ? Text(t, "title") : null)).ToList()
                : new List<CutChapter>();
            return new CutProbe(duration, startTime, streams, chapters);
        }

        private static string Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static double Value(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                return 0;
            }

            if (value.ValueKind == JsonValueKind.Number)
            {
                return value.GetDouble();
            }

            return value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0;
        }

        /// <summary>The keyframes shown between two moments (seconds from the beginning of the video)</summary>
        public async Task<List<KeyFrame>> KeyFramesAsync(string path, CutProbe probe, double from, double to, CancellationToken cancellationToken)
        {
            var video = probe.Video;
            // Read from well before: the first packet read after a jump has no decoding time
            var interval = Number(Math.Max(0, from + probe.StartTime - 30)) + "%" + Number(to + probe.StartTime + 1);
            var text = await OutputAsync(
                _mediaEncoder.ProbePath,
                new[]
                {
                    "-v", "error", "-protocol_whitelist", "file,pipe", "-select_streams", video.Index.ToString(CultureInfo.InvariantCulture),
                    "-show_entries", "packet=pts_time,dts_time,flags", "-of", "compact=p=0", "-read_intervals", interval, "file:" + path
                },
                "Lecture des images clés impossible",
                cancellationToken);
            // Without a decoding time, assume the usual reordering delay of the stream
            var delay = (video.ReorderFrames + 0.5) / (video.FrameRate > 0 ? video.FrameRate : 25);
            var frames = new List<KeyFrame>();
            foreach (var line in text.Split('\n'))
            {
                var fields = line.Trim().Split('|').Select(f => f.Split('=', 2)).Where(f => f.Length == 2).ToDictionary(f => f[0], f => f[1]);
                if (!fields.TryGetValue("flags", out var flags) || !flags.StartsWith('K')
                    || !fields.TryGetValue("pts_time", out var raw) || !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var time))
                {
                    continue;
                }

                var decode = fields.TryGetValue("dts_time", out var d) && double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : time - delay;
                if (time - probe.StartTime >= from - 0.001 && time - probe.StartTime <= to + 0.001)
                {
                    frames.Add(new KeyFrame(time, decode));
                }
            }

            return frames.OrderBy(f => f.Time).ToList();
        }

        /// <summary>
        /// Writes <paramref name="target"/>: the video without <paramref name="removal"/>. For a fast cut the passage must
        /// start and end on keyframes (or at an end of the video), <paramref name="startKey"/> being the one it starts on.
        /// </summary>
        public async Task WriteAsync(
            string source, string target, string format, CutProbe probe, Removal removal, bool precise, KeyFrame? startKey,
            Action<double> progress, CancellationToken cancellationToken)
        {
            var work = Path.Combine(Path.GetTempPath(), "cm-cut-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                var head = removal.Start > 0;
                var tail = removal.End < probe.Duration;
                var video = probe.Video;
                var audios = probe.Of("audio").ToList();
                var subtitles = probe.Of("subtitle").ToList();
                var attachments = probe.Streams.Any(s => s.Type == "attachment");
                var inputs = new List<string>();
                var count = 0;
                int Add(params string[] arguments)
                {
                    inputs.AddRange(new[] { "-protocol_whitelist", "file,pipe" });
                    inputs.AddRange(arguments);
                    return count++;
                }

                // The video's own streams cut by ffmpeg: everything in a fast cut, bitmap subtitles in a precise one
                string ConcatList()
                {
                    var list = new StringBuilder("ffconcat version 1.0\n");
                    var quoted = "file '" + source.Replace("'", "'\\''", StringComparison.Ordinal) + "'\n";
                    if (head)
                    {
                        // The packets decoded before the passage's first keyframe; the next part begins where that frame was shown
                        var stop = startKey?.DecodeTime - 0.0005 ?? removal.Start + probe.StartTime;
                        list.Append(quoted).Append("outpoint ").Append(Number(stop)).Append('\n')
                            .Append("duration ").Append(Number(removal.Start)).Append('\n');
                    }

                    if (tail)
                    {
                        list.Append(quoted).Append("inpoint ").Append(Number(removal.End + probe.StartTime)).Append('\n');
                    }

                    var path = Path.Combine(work, "parts.ffconcat");
                    File.WriteAllText(path, list.ToString(), new UTF8Encoding(false));
                    return path;
                }

                var parts = new List<int>();
                int concat = -1, original;
                if (precise)
                {
                    if (head)
                    {
                        parts.Add(Add("-t", Number(removal.Start), "-i", "file:" + source));
                    }

                    if (tail)
                    {
                        parts.Add(Add("-ss", Number(removal.End), "-i", "file:" + source));
                    }

                    original = Add("-i", "file:" + source);
                    if (subtitles.Any(s => !TextSubtitles.Contains(s.Codec ?? string.Empty)))
                    {
                        concat = Add("-f", "concat", "-safe", "0", "-i", "file:" + ConcatList());
                    }
                }
                else
                {
                    concat = Add("-f", "concat", "-safe", "0", "-i", "file:" + ConcatList());
                    original = Add("-i", "file:" + source);
                }

                // Text subtitles: taken out, moved, given back
                var moved = new Dictionary<int, int>();
                foreach (var subtitle in subtitles.Where(s => TextSubtitles.Contains(s.Codec ?? string.Empty)))
                {
                    var kind = subtitle.Codec is "ass" or "ssa" ? "ass" : (subtitle.Codec == "webvtt" ? "webvtt" : "srt");
                    var file = Path.Combine(work, $"subtitle-{subtitle.Index}.{(kind == "webvtt" ? "vtt" : kind)}");
                    await OutputAsync(
                        _mediaEncoder.EncoderPath,
                        new[]
                        {
                            "-v", "error", "-nostdin", "-y", "-protocol_whitelist", "file,pipe", "-i", "file:" + source,
                            "-map", "0:" + subtitle.Index.ToString(CultureInfo.InvariantCulture), "-f", kind, "file:" + file
                        },
                        "Lecture des sous-titres impossible",
                        cancellationToken);
                    var text = await File.ReadAllTextAsync(file, cancellationToken);
                    await File.WriteAllTextAsync(
                        file,
                        kind == "ass" ? CutMath.ShiftAss(text, removal) : CutMath.ShiftTimedText(text, removal, kind == "webvtt"),
                        new UTF8Encoding(false),
                        cancellationToken);
                    // A subtitle with nothing left cannot be read as a stream: it disappears
                    if ((await File.ReadAllTextAsync(file, cancellationToken)).Contains(kind == "ass" ? "Dialogue:" : "-->", StringComparison.Ordinal))
                    {
                        moved[subtitle.Index] = Add("-f", kind, "-i", "file:" + file);
                    }
                }

                var chapters = probe.Chapters
                    .Select(c => (Moved: CutMath.Map(c.Start, c.End, removal), c.Title))
                    .Where(c => c.Moved != null && c.Moved.Value.End - c.Moved.Value.Start >= 0.5)
                    .ToList();
                var chapterInput = -1;
                if (chapters.Count > 0)
                {
                    var metadata = new StringBuilder(";FFMETADATA1\n");
                    foreach (var (times, title) in chapters)
                    {
                        metadata.Append("[CHAPTER]\nTIMEBASE=1/1000\nSTART=").Append((long)Math.Round(times.Value.Start * 1000))
                            .Append("\nEND=").Append((long)Math.Round(times.Value.End * 1000)).Append('\n');
                        if (!string.IsNullOrEmpty(title))
                        {
                            metadata.Append("title=").Append(Escape(title)).Append('\n');
                        }
                    }

                    var file = Path.Combine(work, "chapters.txt");
                    await File.WriteAllTextAsync(file, metadata.ToString(), new UTF8Encoding(false), cancellationToken);
                    chapterInput = Add("-f", "ffmetadata", "-i", "file:" + file);
                }

                var output = new List<string>();
                var from = (precise ? original : concat).ToString(CultureInfo.InvariantCulture);
                if (precise)
                {
                    if (parts.Count > 1)
                    {
                        var graph = new StringBuilder();
                        foreach (var part in parts)
                        {
                            graph.Append('[').Append(part).Append(':').Append(video.Index).Append(']');
                            foreach (var audio in audios)
                            {
                                graph.Append('[').Append(part).Append(':').Append(audio.Index).Append(']');
                            }
                        }

                        graph.Append("concat=n=").Append(parts.Count).Append(":v=1:a=").Append(audios.Count).Append("[v]");
                        for (var a = 0; a < audios.Count; a++)
                        {
                            graph.Append("[a").Append(a).Append(']');
                        }

                        output.AddRange(new[] { "-filter_complex", graph.ToString(), "-map", "[v]" });
                        for (var a = 0; a < audios.Count; a++)
                        {
                            output.AddRange(new[] { "-map", $"[a{a}]" });
                        }
                    }
                    else
                    {
                        output.AddRange(new[] { "-map", $"{parts[0]}:{video.Index}" });
                        foreach (var audio in audios)
                        {
                            output.AddRange(new[] { "-map", $"{parts[0]}:{audio.Index}" });
                        }
                    }
                }
                else
                {
                    output.AddRange(new[] { "-map", $"{from}:{video.Index}" });
                    foreach (var audio in audios)
                    {
                        output.AddRange(new[] { "-map", $"{from}:{audio.Index}" });
                    }
                }

                var written = new List<CutStream>();
                foreach (var subtitle in subtitles)
                {
                    if (moved.TryGetValue(subtitle.Index, out var input))
                    {
                        output.AddRange(new[] { "-map", $"{input}:0" });
                        written.Add(subtitle);
                    }
                    else if (!TextSubtitles.Contains(subtitle.Codec ?? string.Empty))
                    {
                        output.AddRange(new[] { "-map", $"{concat}:{subtitle.Index}" });
                        written.Add(subtitle);
                    }
                }

                if (attachments)
                {
                    output.AddRange(new[] { "-map", $"{original}:t?" });
                }

                output.AddRange(new[] { "-c", "copy" });
                if (precise)
                {
                    output.AddRange(VideoEncoding(video, format));
                    for (var a = 0; a < audios.Count; a++)
                    {
                        output.AddRange(AudioEncoding(audios[a], a, format));
                    }
                }

                for (var s = 0; s < written.Count; s++)
                {
                    if (moved.ContainsKey(written[s].Index))
                    {
                        var codec = format == "mp4" || format == "mov" ? "mov_text" : (format == "webm" ? "webvtt" : "copy");
                        output.AddRange(new[] { $"-c:s:{s}", codec });
                    }
                }

                output.AddRange(new[] { "-map_metadata", original.ToString(CultureInfo.InvariantCulture) });
                output.AddRange(new[] { "-map_chapters", chapterInput.ToString(CultureInfo.InvariantCulture) });
                Describe(output, "v", new List<CutStream> { video });
                Describe(output, "a", audios);
                Describe(output, "s", written);
                if (format == "mp4" || format == "mov")
                {
                    output.AddRange(new[] { "-movflags", "+faststart" });
                }

                var arguments = new List<string> { "-v", "error", "-nostdin", "-y", "-nostats", "-progress", "pipe:1" };
                arguments.AddRange(inputs);
                arguments.AddRange(output);
                arguments.AddRange(new[] { "-f", format, "file:" + target });
                _logger.LogInformation("✂️ [CUT] ffmpeg {Arguments}", string.Join(' ', arguments));
                var expected = probe.Duration - (removal.End - removal.Start);
                var (code, error) = await RunAsync(
                    _mediaEncoder.EncoderPath,
                    arguments,
                    line =>
                    {
                        if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                            && long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var microseconds) && expected > 0)
                        {
                            progress(Math.Clamp(microseconds / 1_000_000.0 / expected, 0, 1));
                        }
                    },
                    cancellationToken);
                if (code != 0)
                {
                    _logger.LogWarning("✂️ [CUT] ⚠️ ffmpeg failed ({Code}): {Error}", code, error);
                    throw new CutException("ffmpeg a échoué : " + (LastLine(error) ?? "code " + code.ToString(CultureInfo.InvariantCulture)));
                }
            }
            finally
            {
                try { Directory.Delete(work, true); } catch (IOException) { /* temporary files */ }
            }
        }

        /// <summary>The cut file must have the expected length and streams, and decode around the junction</summary>
        public async Task VerifyAsync(string target, CutProbe before, Removal removal, bool precise, CancellationToken cancellationToken)
        {
            var after = await ProbeAsync(target, cancellationToken);
            var expected = before.Duration - (removal.End - removal.Start);
            var tolerance = precise ? 1.0 : 2.0;
            if (after.Video == null || after.Of("audio").Count() != before.Of("audio").Count() || Math.Abs(after.Duration - expected) > tolerance)
            {
                throw new CutException(string.Format(
                    CultureInfo.InvariantCulture,
                    "La vérification a échoué (durée obtenue {0:0.0} s au lieu de {1:0.0} s, ou piste manquante).",
                    after.Duration,
                    expected));
            }

            var junction = Math.Max(0, removal.Start - 3);
            var (code, error) = await RunAsync(
                _mediaEncoder.EncoderPath,
                new[] { "-v", "error", "-nostdin", "-protocol_whitelist", "file,pipe", "-ss", Number(junction), "-t", "8", "-i", "file:" + target, "-map", "0:V:0", "-map", "0:a?", "-f", "null", "-" },
                null,
                cancellationToken);
            if (code != 0 || error.Contains("error while decoding", StringComparison.OrdinalIgnoreCase) || error.Contains("Invalid data", StringComparison.Ordinal))
            {
                _logger.LogWarning("✂️ [CUT] ⚠️ The junction does not decode: {Error}", error);
                throw new CutException("La vérification a échoué : la vidéo obtenue se lit mal au raccord.");
            }
        }

        private static string Escape(string text) =>
            new string(text.SelectMany(c => c is '=' or ';' or '#' or '\\' or '\n' ? new[] { '\\', c } : new[] { c }).ToArray());

        private static void Describe(List<string> output, string type, IReadOnlyList<CutStream> streams)
        {
            for (var i = 0; i < streams.Count; i++)
            {
                if (!string.IsNullOrEmpty(streams[i].Language))
                {
                    output.AddRange(new[] { $"-metadata:s:{type}:{i}", "language=" + streams[i].Language });
                }

                if (!string.IsNullOrEmpty(streams[i].Title))
                {
                    output.AddRange(new[] { $"-metadata:s:{type}:{i}", "title=" + streams[i].Title });
                }

                var flags = streams[i].Dispositions.Where(d => d is "default" or "forced" or "hearing_impaired" or "visual_impaired" or "comment" or "original" or "dub").ToList();
                output.AddRange(new[] { $"-disposition:{type}:{i}", flags.Count == 0 ? "0" : string.Join('+', flags) });
            }
        }

        private static IEnumerable<string> VideoEncoding(CutStream video, string format)
        {
            var arguments = new List<string>();
            switch (video.Codec)
            {
                case "hevc":
                    arguments.AddRange(new[] { "-c:v", "libx265", "-preset", "medium", "-crf", "19" });
                    if (format is "mp4" or "mov")
                    {
                        arguments.AddRange(new[] { "-tag:v", "hvc1" });
                    }

                    break;
                case "av1":
                    arguments.AddRange(new[] { "-c:v", "libsvtav1", "-preset", "6", "-crf", "24" });
                    break;
                default:
                    arguments.AddRange(new[] { "-c:v", "libx264", "-preset", "medium", "-crf", "17" });
                    break;
            }

            if (!string.IsNullOrEmpty(video.PixelFormat))
            {
                arguments.AddRange(new[] { "-pix_fmt", video.PixelFormat });
            }

            foreach (var (flag, value) in new[] { ("-color_primaries", video.ColorPrimaries), ("-color_trc", video.ColorTransfer), ("-colorspace", video.ColorSpace) })
            {
                if (!string.IsNullOrEmpty(value) && value != "unknown" && value != "reserved")
                {
                    arguments.AddRange(new[] { flag, value });
                }
            }

            return arguments;
        }

        /// <summary>The same kind of sound again; formats ffmpeg cannot encode well become lossless (FLAC)</summary>
        private static IEnumerable<string> AudioEncoding(CutStream audio, int index, string format)
        {
            var channels = Math.Max(1, audio.Channels);
            var (codec, fallback) = audio.Codec switch
            {
                "aac" => ("aac", channels > 2 ? 384000 : 192000),
                "ac3" => ("ac3", channels > 2 ? 640000 : 256000),
                "eac3" => ("eac3", channels > 2 ? 768000 : 256000),
                "mp3" => ("libmp3lame", 256000),
                "opus" => ("libopus", channels > 2 ? 320000 : 160000),
                "vorbis" => ("libvorbis", 192000),
                "flac" => ("flac", 0),
                _ => format == "matroska" ? ("flac", 0) : ("aac", channels > 2 ? 640000 : 256000)
            };
            yield return $"-c:a:{index}";
            yield return codec;
            if (fallback > 0)
            {
                yield return $"-b:a:{index}";
                yield return (audio.BitRate > 0 ? Math.Max(audio.BitRate, fallback / 2) : fallback).ToString(CultureInfo.InvariantCulture);
            }
        }

        private static string LastLine(string error) => error.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();

        private async Task<string> OutputAsync(string program, IReadOnlyList<string> arguments, string failure, CancellationToken cancellationToken)
        {
            var output = new StringBuilder();
            var (code, error) = await RunAsync(program, arguments, line => output.AppendLine(line), cancellationToken);
            if (code != 0)
            {
                throw new CutException($"{failure} : {LastLine(error) ?? "code " + code.ToString(CultureInfo.InvariantCulture)}");
            }

            return output.ToString();
        }

        private static async Task<(int Code, string Error)> RunAsync(
            string program, IReadOnlyList<string> arguments, Action<string> line, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(program) || !File.Exists(program))
            {
                throw new CutException("ffmpeg est introuvable (le chemin de Jellyfin est vide).");
            }

            var info = new ProcessStartInfo
            {
                FileName = program,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using var process = new Process { StartInfo = info };
            var error = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (e.Data != null && error.Length < 20000) { error.AppendLine(e.Data); } };
            process.Start();
            process.BeginErrorReadLine();

            using var timeout = new CancellationTokenSource(CutTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                string read;
                while ((read = await process.StandardOutput.ReadLineAsync(linked.Token)) != null)
                {
                    line?.Invoke(read);
                }

                await process.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(true);
                    process.WaitForExit(10000);
                }
                catch (InvalidOperationException)
                {
                }

                cancellationToken.ThrowIfCancellationRequested();
                throw new CutException("ffmpeg : délai dépassé.");
            }

            return (process.ExitCode, error.ToString());
        }
    }
}
