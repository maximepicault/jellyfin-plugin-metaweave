using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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

    /// <summary>The cut being made, or the last one; State is "running", "done", "failed" or "cancelled"</summary>
    public sealed record CutJob(string EpisodeId, string Label, string Mode, string State, double Progress, string Error);

    /// <summary>
    /// Cuts a passage out of an episode's file at the administrator's request: one cut at a time, written beside the video and
    /// checked, then swapped in under the same name. The original is kept (as "name.ext.intro-original") until validated, and
    /// can be put back. Nothing here ever runs on its own.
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
                throw new CutException($"Un fichier « {Path.GetFileName(path)}{BackupSuffix} » existe déjà à côté de la vidéo : déplacez-le d'abord.");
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

        public async Task<CutPlan> PlanAsync(Episode episode, double start, double end, CancellationToken cancellationToken) =>
            (await PrepareAsync(episode, start, end, cancellationToken)).Plan;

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

        /// <summary>Starts a cut in the background after checking it; refuses while another one runs</summary>
        public async Task<CutJob> StartCutAsync(Episode episode, double start, double end, string mode, CancellationToken cancellationToken)
        {
            if (mode != "fast" && mode != "precise")
            {
                throw new CutException("Méthode de coupe inconnue.");
            }

            var (plan, probe, first) = await PrepareAsync(episode, start, end, cancellationToken);
            var precise = mode == "precise";
            var choice = precise ? plan.Precise : plan.Fast;
            if (!choice.Possible)
            {
                throw new CutException(choice.Reason);
            }

            var label = string.Format(
                CultureInfo.InvariantCulture,
                "{0} S{1:00}E{2:00}",
                episode.SeriesName,
                episode.ParentIndexNumber ?? 0,
                episode.IndexNumber ?? 0);
            lock (_lock)
            {
                if (_job?.State == "running")
                {
                    throw new CutException("Une coupe est déjà en cours.");
                }

                _cancel?.Dispose();
                _cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
                _job = new CutJob(episode.Id.ToString("N"), label, mode, "running", 0, null);
                _failures.Remove(_job.EpisodeId);
            }

            var token = _cancel.Token;
            var removal = new Removal(choice.Start, choice.End);
            _ = Task.Run(() => RunAsync(episode.Id, episode.Path, probe, removal, precise, precise || removal.Start <= 0 ? null : first, token));
            return Job;
        }

        public bool Cancel()
        {
            lock (_lock)
            {
                if (_job?.State != "running")
                {
                    return false;
                }

                _cancel.Cancel();
                return true;
            }
        }

        private void Report(Func<CutJob, CutJob> change)
        {
            lock (_lock)
            {
                _job = change(_job);
            }
        }

        private async Task RunAsync(
            Guid episodeId, string path, CutProbe probe, Removal removal, bool precise, KeyFrame? startKey, CancellationToken cancellationToken)
        {
            var work = path + WorkSuffix;
            try
            {
                var before = new FileInfo(path);
                var (size, ticks) = (before.Length, before.LastWriteTimeUtc.Ticks);
                _logger.LogInformation(
                    "✂️ [CUT] '{Path}': removing {Start}s → {End}s ({Mode})", path, removal.Start.ToString("0.00", CultureInfo.InvariantCulture),
                    removal.End.ToString("0.00", CultureInfo.InvariantCulture), precise ? "precise" : "fast");
                await _cutter.WriteAsync(
                    path, work, Format(path), probe, removal, precise, startKey,
                    done => Report(j => j with { Progress = done }), cancellationToken);
                await _cutter.VerifyAsync(work, probe, removal, precise, cancellationToken);

                await _files.WaitAsync(cancellationToken);
                try
                {
                    var now = new FileInfo(path);
                    if (!now.Exists || now.Length != size || now.LastWriteTimeUtc.Ticks != ticks)
                    {
                        throw new CutException("Le fichier a changé pendant la coupe : rien n'a été modifié.");
                    }

                    Swap(episodeId, path, work, precise ? "precise" : "fast", removal, size, ticks);
                }
                finally
                {
                    _files.Release();
                }

                await RefreshAsync(episodeId, cancellationToken);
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
