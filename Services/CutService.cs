using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>What one way of cutting would do</summary>
    public sealed class CutChoice
    {
        public bool Possible { get; set; }

        /// <summary>Why it is not possible (French)</summary>
        public string Reason { get; set; }

        /// <summary>The passage it would really remove</summary>
        public double Start { get; set; }

        public double End { get; set; }
    }

    /// <summary>What a cut of an episode would do, shown before it is asked for</summary>
    public sealed class CutPlan
    {
        public string File { get; set; }

        public double Duration { get; set; }

        public long Size { get; set; }

        public string BackupName { get; set; }

        public CutChoice Fast { get; set; }

        public CutChoice Precise { get; set; }

        public List<string> Warnings { get; set; } = new List<string>();
    }

    /// <summary>
    /// A file a cut left on the disk that no waiting cut accounts for. Kind: "video" (an original beside its video),
    /// "subtitle" (a subtitle's original alone) or "work" (an unfinished file).
    /// </summary>
    public sealed class CutLeftover
    {
        /// <summary>Derived from the path: what the actions are asked with</summary>
        public string Id { get; set; }

        public string Kind { get; set; }

        public string File { get; set; }

        public string Folder { get; set; }

        public long Size { get; set; }

        public DateTime ModifiedUtc { get; set; }

        /// <summary>Whether the file the original came from is there</summary>
        public bool TargetExists { get; set; }

        public string EpisodeId { get; set; }

        public string Episode { get; set; }

        /// <summary>Lengths in seconds, to tell whether the video beside is shorter than the original (null: not read)</summary>
        public double? OriginalDuration { get; set; }

        public double? VideoDuration { get; set; }

        /// <summary>Subtitle originals that go with a video's</summary>
        public List<string> Subtitles { get; set; } = new List<string>();

        internal string Path { get; set; }

        internal List<string> SubtitlePaths { get; set; } = new List<string>();
    }

    /// <summary>The cut being made, or the last one; State is "running", "done", "failed" or "cancelled"</summary>
    public sealed record CutJob(string EpisodeId, string Label, string Mode, string State, double Progress, string Error);

    /// <summary>
    /// Cuts a passage out of an episode's file at the administrator's request: the cuts asked for are queued and made one at a
    /// time, written beside the video and checked, then swapped in under the same name. The original is kept (as
    /// "name.ext.intro-original") until validated, and can be put back. Nothing is cut that was not asked for.
    /// </summary>
    public class CutService : IHostedService
    {
        public const string BackupSuffix = ".intro-original";
        private const string WorkSuffix = ".intro-cut";
        private const double MinimumRemoved = 1.0;
        private const double MinimumLeft = 10.0;

        private static readonly string[] MovableSubtitles = { ".srt", ".ass", ".ssa", ".vtt" };
        private static readonly string[] OtherSubtitles = { ".sup", ".sub", ".idx", ".smi" };

        private readonly ILibraryManager _library;
        private readonly EpisodeCutter _cutter;
        private readonly CutStore _store;
        private readonly ISessionManager _sessions;
        private readonly ILibraryMonitor _monitor;
        private readonly IMediaSegmentManager _segments;
        private readonly ITrickplayManager _trickplay;
        private readonly IFileSystem _fileSystem;
        private readonly IHostApplicationLifetime _lifetime;
        private readonly ILogger _logger;

        private readonly object _lock = new object();

        // Held while files are being renamed or deleted: a cut, a restore and a validation never overlap
        private readonly SemaphoreSlim _files = new SemaphoreSlim(1, 1);
        private CutJob _job;

        // The queued cut being made; null when idle
        private string _current;
        private readonly Dictionary<string, CutJob> _failures = new Dictionary<string, CutJob>();
        private CancellationTokenSource _cancel;

        public CutService(
            ILibraryManager library,
            EpisodeCutter cutter,
            CutStore store,
            ISessionManager sessions,
            ILibraryMonitor monitor,
            IMediaSegmentManager segments,
            ITrickplayManager trickplay,
            IFileSystem fileSystem,
            IHostApplicationLifetime lifetime,
            ILogger logger)
        {
            _library = library;
            _cutter = cutter;
            _store = store;
            _sessions = sessions;
            _monitor = monitor;
            _segments = segments;
            _trickplay = trickplay;
            _fileSystem = fileSystem;
            _lifetime = lifetime;
            _logger = logger;
        }

        public CutJob Job
        {
            get
            {
                lock (_lock)
                {
                    return _job;
                }
            }
        }

        /// <summary>The last failed cut of each episode, until another one is started there or it is dismissed (kept in memory)</summary>
        public List<CutJob> Failures()
        {
            lock (_lock)
            {
                return _failures.Values.ToList();
            }
        }

        public bool Dismiss(string episodeId)
        {
            lock (_lock)
            {
                return _failures.Remove(episodeId);
            }
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                Recover();
                // Cuts still queued when the server stopped are taken up again once it is ready
                _lifetime.ApplicationStarted.Register(Kick);
            }
            catch (Exception ex)
            {
                // A hosted service that throws stops the server
                _logger.LogError(ex, "✂️ [CUT] ❌ Interrupted cuts could not be checked");
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>A server stopped while files were renamed: the original goes back unless the cut file is already in place</summary>
        private void Recover()
        {
            foreach (var record in _store.Records().Where(r => r.State == CutRecord.Swapping))
            {
                var backup = record.Path + BackupSuffix;
                if (File.Exists(record.Path) && File.Exists(backup) && new FileInfo(record.Path).Length == record.Size)
                {
                    // A subtitle moved aside but not written yet
                    foreach (var sidecar in record.Sidecars.Where(f => !File.Exists(f) && File.Exists(f + BackupSuffix)))
                    {
                        WriteShifted(sidecar, new Removal(record.Start, record.End));
                    }

                    record.State = CutRecord.Cut;
                    _store.Save(record);
                    _logger.LogWarning("✂️ [CUT] ⚠️ '{Path}': the cut was complete, waiting for validation", record.Path);
                    continue;
                }

                if (!File.Exists(record.Path) && File.Exists(backup))
                {
                    File.Move(backup, record.Path);
                    _logger.LogWarning("✂️ [CUT] ⚠️ '{Path}': interrupted cut, the original is back", record.Path);
                }

                RestoreSidecars(record);
                Forget(record);
            }
        }

        // ---------- Plan ----------

        private Episode Check(Episode episode)
        {
            var path = episode?.Path;
            if (string.IsNullOrEmpty(path) || !episode.IsFileProtocol || path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            {
                throw new CutException("Cet épisode n'a pas de fichier vidéo à couper.");
            }

            if (new FileInfo(path).LinkTarget != null)
            {
                throw new CutException("Le fichier est un lien symbolique : le plugin ne le coupe pas.");
            }

            if (Format(path) == null)
            {
                throw new CutException("Seuls les fichiers MKV, MP4, M4V, MOV et WebM peuvent être coupés.");
            }

            var record = _store.ForPath(path);
            if (record != null && record.State != CutRecord.Validated)
            {
                throw new CutException("Une coupe de cet épisode attend déjà : validez-la ou annulez-la d'abord (onglet « Fichiers coupés »).");
            }

            if (File.Exists(path + BackupSuffix))
            {
                throw new CutException($"Un fichier « {Path.GetFileName(path)}{BackupSuffix} » existe déjà à côté de la vidéo : remettez-le ou supprimez-le d'abord (onglet « Fichiers coupés »).");
            }

            if (_sessions.Sessions.Any(s => s.NowPlayingItem?.Id == episode.Id))
            {
                throw new CutException("L'épisode est en cours de lecture.");
            }

            try
            {
                var probe = path + ".intro-probe";
                File.WriteAllBytes(probe, Array.Empty<byte>());
                File.Delete(probe);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new CutException("Jellyfin n'a pas le droit d'écrire dans le dossier de cet épisode.");
            }

            return episode;
        }

        private static string Format(string path) => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mkv" => "matroska",
            ".mp4" or ".m4v" => "mp4",
            ".mov" => "mov",
            ".webm" => "webm",
            _ => null
        };

        private async Task<(CutPlan Plan, CutProbe Probe, KeyFrame? StartKey)> PrepareAsync(
            Episode episode, double start, double end, CancellationToken cancellationToken)
        {
            Check(episode);
            var path = episode.Path;
            var probe = await _cutter.ProbeAsync(path, cancellationToken);
            if (probe.Video == null)
            {
                throw new CutException("Ce fichier n'a pas de piste vidéo.");
            }

            if (!(start >= 0) || !(end > start) || end > probe.Duration + 1)
            {
                throw new CutException("Le passage à retirer doit être dans la vidéo, la fin après le début.");
            }

            // Half a second from an end of the video is that end
            start = start <= 0.5 ? 0 : start;
            end = end >= probe.Duration - 0.5 ? probe.Duration : end;
            if (end - start < MinimumRemoved || probe.Duration - (end - start) < MinimumLeft)
            {
                throw new CutException("Le passage doit durer au moins 1 seconde et laisser au moins 10 secondes de vidéo.");
            }

            var size = new FileInfo(path).Length;
            var plan = new CutPlan
            {
                File = Path.GetFileName(path),
                Duration = probe.Duration,
                Size = size,
                BackupName = Path.GetFileName(path) + BackupSuffix,
                Fast = new CutChoice(),
                Precise = new CutChoice { Start = start, End = end, Possible = true }
            };

            // Fast: between the first keyframe after the start and the last one before the end, so that nothing else is lost
            KeyFrame? first = null;
            var from = start;
            var to = end;
            if (start > 0)
            {
                var keys = await _cutter.KeyFramesAsync(path, probe, start, Math.Min(end, start + 120), cancellationToken);
                if (keys.Count > 0)
                {
                    first = keys[0];
                    from = first.Value.Time - probe.StartTime;
                }
                else
                {
                    from = end;
                }
            }

            if (end < probe.Duration)
            {
                var keys = await _cutter.KeyFramesAsync(path, probe, Math.Max(from, end - 120), end, cancellationToken);
                to = keys.Count > 0 ? keys[^1].Time - probe.StartTime : from;
            }

            if (to - from >= MinimumRemoved)
            {
                plan.Fast = new CutChoice { Possible = true, Start = from, End = to };
            }
            else
            {
                plan.Fast.Reason = "La vidéo n'a pas d'images clés qui permettent de couper dans ce passage : seule la coupe précise le peut.";
            }

            var video = probe.Video;
            if (video.DolbyVision || video.CodecTag is "dvh1" or "dvhe" || video.ColorTransfer is "smpte2084" or "arib-std-b67")
            {
                plan.Precise = new CutChoice { Reason = "Vidéo HDR ou Dolby Vision : un réencodage abîmerait ses couleurs. Seule la coupe rapide est proposée." };
            }
            else if (Format(path) == "webm")
            {
                plan.Precise = new CutChoice { Reason = "La coupe précise n'est pas proposée pour les fichiers WebM." };
            }

            // Room for the cut file beside the original (an encoding may weigh more than the source)
            var free = new DriveInfo(Path.GetDirectoryName(path)).AvailableFreeSpace;
            foreach (var (choice, factor) in new[] { (plan.Fast, 1.05), (plan.Precise, 1.6) })
            {
                if (choice.Possible && free < (size * factor) + (200L * 1024 * 1024))
                {
                    choice.Possible = false;
                    choice.Reason = "Pas assez de place libre sur le disque de la vidéo pour écrire le nouveau fichier à côté de l'original.";
                }
            }

            plan.Warnings.Add("Le fichier est renommé puis remplacé : un partage en cours (torrent) ou un lien vers ce fichier ne suivra pas.");
            var sidecars = Sidecars(path);
            var unmoved = sidecars.Where(f => OtherSubtitles.Contains(Path.GetExtension(f).ToLowerInvariant())).Select(Path.GetFileName).ToList();
            if (unmoved.Count > 0)
            {
                plan.Warnings.Add("Sous-titres externes que le plugin ne sait pas décaler : " + string.Join(", ", unmoved) + ".");
            }

            if (probe.Of("subtitle").Any(s => s.Codec is "hdmv_pgs_subtitle" or "dvd_subtitle" or "dvb_subtitle"))
            {
                plan.Warnings.Add("Les sous-titres en images (PGS, VobSub) sont déplacés par ffmpeg : vérifiez-les autour du raccord.");
            }

            if (probe.Streams.Any(s => s.Picture) && Format(path) != "matroska")
            {
                plan.Warnings.Add("La pochette intégrée au fichier ne sera pas conservée.");
            }

            return (plan, probe, first);
        }

        public async Task<CutPlan> PlanAsync(Episode episode, double start, double end, CancellationToken cancellationToken)
        {
            EnsureNotQueued(episode);
            return (await PrepareAsync(episode, start, end, cancellationToken)).Plan;
        }

        private void EnsureNotQueued(Episode episode)
        {
            if (_store.Queue().Any(q => string.Equals(q.Path, episode?.Path, StringComparison.Ordinal)))
            {
                throw new CutException("Une coupe de cet épisode est déjà en cours ou dans la file.");
            }
        }

        /// <summary>Subtitle files beside a video, named after it</summary>
        private static List<string> Sidecars(string path)
        {
            var prefix = Path.GetFileNameWithoutExtension(path) + ".";
            return Directory.EnumerateFiles(Path.GetDirectoryName(path))
                .Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.Ordinal))
                .Where(f =>
                {
                    var extension = Path.GetExtension(f).ToLowerInvariant();
                    return MovableSubtitles.Contains(extension) || OtherSubtitles.Contains(extension);
                })
                .ToList();
        }

        // ---------- Cut ----------

        /// <summary>Checks a cut and puts it at the end of the queue; it starts at once when nothing else is being cut</summary>
        public async Task EnqueueAsync(Episode episode, double start, double end, string mode, CancellationToken cancellationToken)
        {
            if (mode != "fast" && mode != "precise")
            {
                throw new CutException("Méthode de coupe inconnue.");
            }

            EnsureNotQueued(episode);
            var (plan, _, _) = await PrepareAsync(episode, start, end, cancellationToken);
            var choice = mode == "precise" ? plan.Precise : plan.Fast;
            if (!choice.Possible)
            {
                throw new CutException(choice.Reason);
            }

            var file = new FileInfo(episode.Path);
            var cut = new QueuedCut
            {
                Id = Guid.NewGuid().ToString("N"),
                EpisodeId = episode.Id.ToString("N"),
                Path = episode.Path,
                Label = string.Format(CultureInfo.InvariantCulture, "{0} S{1:00}E{2:00}", episode.SeriesName, episode.ParentIndexNumber ?? 0, episode.IndexNumber ?? 0),
                Mode = mode,
                Start = start,
                End = end,
                Size = file.Length,
                Ticks = file.LastWriteTimeUtc.Ticks,
                AddedUtc = DateTime.UtcNow
            };
            lock (_lock)
            {
                EnsureNotQueued(episode);
                _failures.Remove(cut.EpisodeId);
                _store.Add(cut);
            }

            Kick();
        }

        /// <summary>
        /// The cut being made (or the last one) and those waiting for their turn, in order. Read together: between two
        /// cuts the next one is never missing from both.
        /// </summary>
        public (CutJob Job, List<QueuedCut> Waiting) State()
        {
            lock (_lock)
            {
                return (_job, _store.Queue().Where(q => q.Id != _current).ToList());
            }
        }

        /// <summary>Stops the cut being made; the queue goes on</summary>
        public bool Cancel()
        {
            lock (_lock)
            {
                if (_current == null)
                {
                    return false;
                }

                _cancel.Cancel();
                return true;
            }
        }

        /// <summary>Takes a cut out of the queue (stops it when it is the one being made)</summary>
        public bool Unqueue(string id)
        {
            lock (_lock)
            {
                if (string.Equals(id, _current, StringComparison.OrdinalIgnoreCase))
                {
                    _cancel.Cancel();
                    return true;
                }

                return _store.Unqueue(id);
            }
        }

        /// <summary>Starts working through the queue unless it is already being done</summary>
        private void Kick()
        {
            lock (_lock)
            {
                if (_current == null && Take() is { } first)
                {
                    _ = Task.Run(() => WorkAsync(first));
                }
            }
        }

        /// <summary>The next queued cut, made the current one; null when there is none or the server stops. Called under the lock.</summary>
        private (QueuedCut Cut, CancellationToken Token)? Take()
        {
            var next = _lifetime.ApplicationStopping.IsCancellationRequested ? null : _store.Queue().FirstOrDefault();
            _current = next?.Id;
            if (next == null)
            {
                return null;
            }

            _cancel?.Dispose();
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
            _job = new CutJob(next.EpisodeId, next.Label, next.Mode, "running", 0, null);
            return (next, _cancel.Token);
        }

        private async Task WorkAsync((QueuedCut Cut, CancellationToken Token) turn)
        {
            while (true)
            {
                await RunAsync(turn.Cut, turn.Token);
                lock (_lock)
                {
                    // Interrupted by the server stopping: it stays queued for the next start
                    if (!_lifetime.ApplicationStopping.IsCancellationRequested)
                    {
                        _store.Unqueue(turn.Cut.Id);
                    }

                    if (Take() is not { } next)
                    {
                        return;
                    }

                    turn = next;
                }
            }
        }

        private void Report(Func<CutJob, CutJob> change)
        {
            lock (_lock)
            {
                _job = change(_job);
            }
        }

        private async Task RunAsync(QueuedCut cut, CancellationToken cancellationToken)
        {
            var path = cut.Path;
            var work = path + WorkSuffix;
            try
            {
                if (!Guid.TryParse(cut.EpisodeId, out var episodeId) || _library.GetItemById(episodeId) is not Episode episode || episode.Path != path)
                {
                    throw new CutException("L'épisode n'est plus dans la médiathèque : rien n'a été modifié.");
                }

                var before = new FileInfo(path);
                if (!before.Exists || before.Length != cut.Size || before.LastWriteTimeUtc.Ticks != cut.Ticks)
                {
                    throw new CutException("Le fichier a changé depuis la demande de coupe : rien n'a été modifié.");
                }

                // Checked again: the disk, the file or a playback may have changed while it waited
                var (plan, probe, first) = await PrepareAsync(episode, cut.Start, cut.End, cancellationToken);
                var precise = cut.Mode == "precise";
                var choice = precise ? plan.Precise : plan.Fast;
                if (!choice.Possible)
                {
                    throw new CutException(choice.Reason);
                }

                var removal = new Removal(choice.Start, choice.End);
                _logger.LogInformation(
                    "✂️ [CUT] '{Path}': removing {Start}s → {End}s ({Mode})", path, removal.Start.ToString("0.00", CultureInfo.InvariantCulture),
                    removal.End.ToString("0.00", CultureInfo.InvariantCulture), cut.Mode);
                await _cutter.WriteAsync(
                    path, work, Format(path), probe, removal, precise, precise || removal.Start <= 0 ? null : first,
                    done => Report(j => j with { Progress = done }), cancellationToken);
                await _cutter.VerifyAsync(work, probe, removal, precise, cancellationToken);

                await _files.WaitAsync(cancellationToken);
                try
                {
                    var now = new FileInfo(path);
                    if (!now.Exists || now.Length != cut.Size || now.LastWriteTimeUtc.Ticks != cut.Ticks)
                    {
                        throw new CutException("Le fichier a changé pendant la coupe : rien n'a été modifié.");
                    }

                    Swap(episodeId, path, work, cut.Mode, removal, cut.Size, cut.Ticks);
                    // Done: it must not be made again, even if the server stops during the refresh
                    _store.Unqueue(cut.Id);
                }
                finally
                {
                    _files.Release();
                }

                // The file is cut now: a late "cancel" must not stop the refresh nor claim nothing changed
                await RefreshAsync(episodeId, _lifetime.ApplicationStopping);
                Report(j => j with { State = "done", Progress = 1 });
                _logger.LogInformation("✂️ [CUT] ✅ '{Path}' cut; original kept as {Backup}", path, Path.GetFileName(path) + BackupSuffix);
            }
            catch (OperationCanceledException)
            {
                Report(j => j with { State = "cancelled" });
                _logger.LogInformation("✂️ [CUT] '{Path}': cancelled", path);
            }
            catch (Exception ex)
            {
                // A background run must never throw: it could stop the server
                _logger.LogError(ex, "✂️ [CUT] ❌ '{Path}': cut failed", path);
                Report(j => j with { State = "failed", Error = ex is CutException ? ex.Message : "La coupe a échoué : " + ex.Message });
                lock (_lock)
                {
                    _failures[_job.EpisodeId] = _job;
                }
            }
            finally
            {
                try { if (File.Exists(work)) { File.Delete(work); } } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { _logger.LogWarning("✂️ [CUT] ⚠️ {File} not removed: {Error}", work, ex.Message); }
            }
        }

        /// <summary>Puts the cut file at the video's name, the original (and the moved subtitles') beside it</summary>
        private void Swap(Guid episodeId, string path, string work, string mode, Removal removal, long originalSize, long originalTicks)
        {
            var former = _store.ForPath(path);
            var earlier = former != null && former.State == CutRecord.Validated && former.Size == originalSize
                ? former.Earlier
                : new List<Removal>();
            var written = new FileInfo(work);
            var record = new CutRecord
            {
                Id = former?.Id ?? Guid.NewGuid().ToString("N"),
                EpisodeId = episodeId.ToString("N"),
                Path = path,
                State = CutRecord.Swapping,
                Mode = mode,
                Start = removal.Start,
                End = removal.End,
                Earlier = earlier,
                CutUtc = DateTime.UtcNow,
                OriginalSize = originalSize,
                OriginalTicks = originalTicks,
                Size = written.Length,
                Ticks = written.LastWriteTimeUtc.Ticks
            };
            _store.Save(record);

            _monitor.ReportFileSystemChangeBeginning(path);
            var moved = false;
            try
            {
                File.Move(path, path + BackupSuffix);
                moved = true;
                File.Move(work, path);
                foreach (var sidecar in Sidecars(path).Where(f => MovableSubtitles.Contains(Path.GetExtension(f).ToLowerInvariant())))
                {
                    if (File.Exists(sidecar + BackupSuffix))
                    {
                        continue;
                    }

                    File.Move(sidecar, sidecar + BackupSuffix);
                    record.Sidecars.Add(sidecar);
                    _store.Save(record);
                    WriteShifted(sidecar, removal);
                }

                record.State = CutRecord.Cut;
                _store.Save(record);
            }
            catch (Exception)
            {
                // Everything back as it was
                if (moved)
                {
                    File.Move(path + BackupSuffix, path, true);
                }

                RestoreSidecars(record);
                if (former != null)
                {
                    _store.Save(former);
                }
                else
                {
                    _store.Remove(record.Id);
                }

                throw;
            }
            finally
            {
                _monitor.ReportFileSystemChangeComplete(path, false);
            }
        }

        private static void WriteShifted(string sidecar, Removal removal)
        {
            var bytes = File.ReadAllBytes(sidecar + BackupSuffix);
            // The file keeps its encoding: UTF-8 when it is valid, else byte for byte (Latin-1)
            var encoding = (Encoding)new UTF8Encoding(false, true);
            string text;
            try
            {
                text = encoding.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                encoding = Encoding.Latin1;
                text = encoding.GetString(bytes);
            }

            var extension = Path.GetExtension(sidecar).ToLowerInvariant();
            var shifted = extension is ".ass" or ".ssa"
                ? CutMath.ShiftAss(text, removal)
                : CutMath.ShiftTimedText(text, removal, extension == ".vtt");
            File.WriteAllBytes(sidecar, encoding.GetBytes(shifted));
        }

        private static void RestoreSidecars(CutRecord record)
        {
            foreach (var sidecar in record.Sidecars.Where(f => File.Exists(f + BackupSuffix)))
            {
                File.Move(sidecar + BackupSuffix, sidecar, true);
            }
        }

        /// <summary>Drops a cut's record, keeping what earlier validated cuts say about the file</summary>
        private void Forget(CutRecord record)
        {
            if (record.Earlier.Count == 0 || !File.Exists(record.Path))
            {
                _store.Remove(record.Id);
                return;
            }

            record.State = CutRecord.Validated;
            record.Size = new FileInfo(record.Path).Length;
            record.Sidecars.Clear();
            _store.Save(record);
        }

        // ---------- What is on the disk ----------

        private const string ProbeSuffix = ".intro-probe";

        /// <summary>
        /// Looks beside every episode (and every recorded cut) for originals and work files that no waiting cut accounts
        /// for: a cut from an earlier version, an interrupted one, a lost record. Nothing is changed.
        /// </summary>
        public async Task<List<CutLeftover>> LeftoversAsync(bool withDurations, CancellationToken cancellationToken)
        {
            var episodes = new Dictionary<string, Episode>(StringComparer.Ordinal);
            foreach (var episode in _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Episode }, IsVirtualItem = false, Recursive = true }).OfType<Episode>())
            {
                if (!string.IsNullOrEmpty(episode.Path) && episode.IsFileProtocol)
                {
                    episodes[episode.Path] = episode;
                }
            }

            var records = _store.Records();
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in records.Where(r => r.State != CutRecord.Validated))
            {
                known.Add(record.Path + BackupSuffix);
                known.UnionWith(record.Sidecars.Select(s => s + BackupSuffix));
            }

            var job = Job;
            var busy = job?.State == "running" ? episodes.Values.FirstOrDefault(e => e.Id.ToString("N") == job.EpisodeId)?.Path : null;
            var found = new List<CutLeftover>();
            var folders = episodes.Keys.Concat(records.Select(r => r.Path)).Select(Path.GetDirectoryName).Where(f => !string.IsNullOrEmpty(f)).Distinct(StringComparer.Ordinal);
            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                List<string> files;
                try
                {
                    files = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.intro-*").ToList() : new List<string>();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _logger.LogWarning("✂️ [CUT] ⚠️ '{Folder}' cannot be read: {Error}", folder, ex.Message);
                    continue;
                }

                var loose = new List<CutLeftover>();
                foreach (var file in files.Where(f => !known.Contains(f)))
                {
                    var suffix = new[] { BackupSuffix, WorkSuffix, ProbeSuffix }.FirstOrDefault(s => file.EndsWith(s, StringComparison.Ordinal));
                    if (suffix == null)
                    {
                        continue;
                    }

                    var target = file.Substring(0, file.Length - suffix.Length);
                    if (suffix != BackupSuffix && target == busy)
                    {
                        continue;
                    }

                    var info = new FileInfo(file);
                    episodes.TryGetValue(target, out var episode);
                    loose.Add(new CutLeftover
                    {
                        Id = Identify(file),
                        Kind = suffix != BackupSuffix ? "work" : (Format(target) != null ? "video" : "subtitle"),
                        File = Path.GetFileName(file),
                        Folder = folder,
                        Size = info.Length,
                        ModifiedUtc = info.LastWriteTimeUtc,
                        TargetExists = File.Exists(target),
                        EpisodeId = episode?.Id.ToString("N"),
                        Episode = episode == null ? null : string.Format(CultureInfo.InvariantCulture, "{0} S{1:00}E{2:00}", episode.SeriesName, episode.ParentIndexNumber ?? 0, episode.IndexNumber ?? 0),
                        Path = file
                    });
                }

                // A video's subtitles go with it
                foreach (var video in loose.Where(l => l.Kind == "video").ToList())
                {
                    var prefix = Path.Combine(folder, Path.GetFileNameWithoutExtension(video.Path.Substring(0, video.Path.Length - BackupSuffix.Length))) + ".";
                    foreach (var subtitle in loose.Where(l => l.Kind == "subtitle" && l.Path.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                    {
                        video.Subtitles.Add(subtitle.File);
                        video.SubtitlePaths.Add(subtitle.Path);
                        loose.Remove(subtitle);
                    }
                }

                found.AddRange(loose);
            }

            if (withDurations)
            {
                foreach (var video in found.Where(l => l.Kind == "video"))
                {
                    video.OriginalDuration = await DurationAsync(video.Path, cancellationToken);
                    video.VideoDuration = video.TargetExists ? await DurationAsync(video.Path.Substring(0, video.Path.Length - BackupSuffix.Length), cancellationToken) : null;
                }
            }

            return found.OrderBy(l => l.Folder, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.File, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string Identify(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))).Substring(0, 32).ToLowerInvariant();

        private async Task<double?> DurationAsync(string path, CancellationToken cancellationToken)
        {
            try
            {
                return (await _cutter.ProbeAsync(path, cancellationToken)).Duration;
            }
            catch (CutException)
            {
                return null;
            }
        }

        /// <summary>
        /// Acts on a file found on the disk: puts an original back in place of what is at its name, or deletes it. Only
        /// files the search itself finds can be named.
        /// </summary>
        public async Task ResolveLeftoverAsync(string id, bool restore, CancellationToken cancellationToken)
        {
            string refresh = null;
            await _files.WaitAsync(cancellationToken);
            try
            {
                var leftover = (await LeftoversAsync(false, cancellationToken)).FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase))
                    ?? throw new CutException("Ce fichier n'est plus là, ou une coupe en attente s'en occupe.");
                if (leftover.EpisodeId != null && _store.Queue().Any(q => q.EpisodeId == leftover.EpisodeId))
                {
                    throw new CutException("Une coupe de cet épisode est en cours ou dans la file : retirez-la d'abord.");
                }

                if (!restore)
                {
                    foreach (var file in leftover.SubtitlePaths.Prepend(leftover.Path).Where(File.Exists))
                    {
                        File.Delete(file);
                    }

                    _logger.LogInformation("✂️ [CUT] 🗑️ '{Path}' deleted at the administrator's request", leftover.Path);
                    return;
                }

                if (leftover.Kind == "work")
                {
                    throw new CutException("Un fichier de travail ne peut pas être remis : il est incomplet.");
                }

                var target = leftover.Path.Substring(0, leftover.Path.Length - BackupSuffix.Length);
                var playing = Guid.TryParse(leftover.EpisodeId, out var episodeId) && _sessions.Sessions.Any(s => s.NowPlayingItem?.Id == episodeId);
                if (playing)
                {
                    throw new CutException("L'épisode est en cours de lecture.");
                }

                _monitor.ReportFileSystemChangeBeginning(target);
                try
                {
                    File.Move(leftover.Path, target, true);
                    foreach (var subtitle in leftover.SubtitlePaths.Where(File.Exists))
                    {
                        File.Move(subtitle, subtitle.Substring(0, subtitle.Length - BackupSuffix.Length), true);
                    }

                    // What was recorded about the file no longer describes it
                    var record = _store.ForPath(target);
                    if (record != null)
                    {
                        _store.Remove(record.Id);
                    }
                }
                finally
                {
                    _monitor.ReportFileSystemChangeComplete(target, false);
                }

                _logger.LogInformation("✂️ [CUT] ↩️ '{Path}' restored from the file found beside it", target);
                refresh = leftover.EpisodeId;
            }
            finally
            {
                _files.Release();
            }

            if (Guid.TryParse(refresh, out var restored))
            {
                await RefreshAsync(restored, cancellationToken);
            }
        }

        // ---------- Restore, validate ----------

        /// <summary>Puts the original back in place of the cut file</summary>
        public async Task RestoreAsync(string id, CancellationToken cancellationToken)
        {
            CutRecord record;
            await _files.WaitAsync(cancellationToken);
            try
            {
                record = _store.Find(id);
                if (record == null || record.State != CutRecord.Cut)
                {
                    throw new CutException("Cette coupe n'est plus en attente.");
                }

                var backup = record.Path + BackupSuffix;
                if (!File.Exists(backup))
                {
                    throw new CutException("L'original est introuvable à côté de la vidéo.");
                }

                // A file the plugin did not write must not be overwritten
                if (File.Exists(record.Path) && new FileInfo(record.Path).Length != record.Size)
                {
                    throw new CutException("La vidéo a été remplacée depuis la coupe : l'original n'a pas été remis pour ne pas l'écraser.");
                }

                if (_sessions.Sessions.Any(s => s.NowPlayingItem?.Id == Guid.Parse(record.EpisodeId)))
                {
                    throw new CutException("L'épisode est en cours de lecture.");
                }

                _monitor.ReportFileSystemChangeBeginning(record.Path);
                try
                {
                    File.Move(backup, record.Path, true);
                    RestoreSidecars(record);
                    Forget(record);
                }
                finally
                {
                    _monitor.ReportFileSystemChangeComplete(record.Path, false);
                }

                _logger.LogInformation("✂️ [CUT] ↩️ '{Path}': original restored", record.Path);
            }
            finally
            {
                _files.Release();
            }

            await RefreshAsync(Guid.Parse(record.EpisodeId), cancellationToken);
        }

        /// <summary>Deletes the original kept for a cut: there is no way back afterwards</summary>
        public async Task ValidateAsync(string id, CancellationToken cancellationToken)
        {
            await _files.WaitAsync(cancellationToken);
            try
            {
                var record = _store.Find(id);
                if (record == null || record.State != CutRecord.Cut)
                {
                    throw new CutException("Cette coupe n'est plus en attente.");
                }

                // Without the cut file in place, the original may be the only copy left
                if (!File.Exists(record.Path))
                {
                    if (File.Exists(record.Path + BackupSuffix))
                    {
                        throw new CutException("La vidéo coupée est introuvable : l'original est conservé (« Annuler la coupe » le remet).");
                    }

                    // Neither file: an unplugged disk looks like that too. The entry goes once Jellyfin no longer has the episode
                    if (Guid.TryParse(record.EpisodeId, out var episodeId) && _library.GetItemById(episodeId) != null)
                    {
                        throw new CutException("La vidéo et son original sont introuvables (disque débranché ?). L'entrée pourra être fermée quand Jellyfin aura retiré l'épisode de la médiathèque.");
                    }
                }

                // File.Delete throws when the folder itself is gone
                foreach (var original in record.Sidecars.Prepend(record.Path).Select(f => f + BackupSuffix).Where(File.Exists))
                {
                    File.Delete(original);
                }

                record.Earlier = record.Removals().ToList();
                record.State = CutRecord.Validated;
                record.Sidecars.Clear();
                _store.Save(record);
                _logger.LogInformation("✂️ [CUT] '{Path}': cut validated, original deleted", record.Path);
            }
            finally
            {
                _files.Release();
            }
        }

        /// <summary>The file changed: Jellyfin reads it again, its segments are asked again, its seek pictures are dropped</summary>
        private async Task RefreshAsync(Guid episodeId, CancellationToken cancellationToken)
        {
            try
            {
                if (_library.GetItemById(episodeId) is not Episode episode)
                {
                    return;
                }

                await episode.RefreshMetadata(
                    new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                    {
                        MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                        ImageRefreshMode = MetadataRefreshMode.Default,
                        EnableRemoteContentProbe = true,
                        ForceSave = true
                    },
                    cancellationToken);
                await _trickplay.DeleteTrickplayDataAsync(episodeId, cancellationToken);
                if (_library.GetItemById(episodeId) is Episode fresh)
                {
                    // Every provider answers again: their segments referred to the former file
                    await _segments.RunSegmentPluginProviders(fresh, _library.GetLibraryOptions(fresh), true, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The files are in order: a library scan will finish the job
                _logger.LogWarning(ex, "✂️ [CUT] ⚠️ Jellyfin could not refresh episode {Id} yet; a library scan will", episodeId);
            }
        }
    }
}
