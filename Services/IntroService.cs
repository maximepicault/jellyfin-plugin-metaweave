using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>Progress of the background analysis</summary>
    public sealed record IntroStatus(bool Running, string ItemId, int Done, int Total, int Queued, string LastError);

    /// <summary>
    /// Intros of episodes: which clip applies to an episode (its season's, else its series'), detection with a cached
    /// result, the administrator's corrections, and the background run that gives the segments to Jellyfin.
    /// One ffmpeg detection at a time.
    /// </summary>
    public class IntroService
    {
        /// <summary>Shown in each library's settings, where the provider can be turned off</summary>
        public const string SegmentProviderName = "Custom Metadata - intro";

        public const long MaxClipBytes = 200L * 1024 * 1024;
        public const int MaxSearchMinutes = 600;

        private readonly IntroStore _store;
        private readonly IntroDetector _detector;
        private readonly ILibraryManager _library;

        // Resolved late: Jellyfin's segment manager itself depends on the segment providers, which depend on this service
        private readonly Func<IMediaSegmentManager> _segments;
        private readonly IHostApplicationLifetime _lifetime;
        private readonly ILogger _logger;

        private readonly SemaphoreSlim _detection = new SemaphoreSlim(1, 1);
        private readonly object _queueLock = new object();
        private readonly Queue<(Guid ItemId, List<Guid> Episodes, bool Force)> _queue = new Queue<(Guid, List<Guid>, bool)>();
        private IntroClip _clip;
        private bool _working;
        private Guid _current;
        private int _done;
        private int _total;
        private string _lastError;

        public IntroService(
            IntroStore store,
            IntroDetector detector,
            ILibraryManager library,
            Func<IMediaSegmentManager> segments,
            IHostApplicationLifetime lifetime,
            ILogger logger)
        {
            _store = store;
            _detector = detector;
            _library = library;
            _segments = segments;
            _lifetime = lifetime;
            _logger = logger;
        }

        /// <summary>The clip used for an episode: its season's own, else its series'</summary>
        public IntroReference ReferenceFor(Episode episode)
        {
            return (episode.SeasonId == Guid.Empty ? null : _store.Reference(episode.SeasonId))
                ?? (episode.SeriesId == Guid.Empty ? null : _store.Reference(episode.SeriesId));
        }

        /// <summary>Episodes with a file under a series or a season, in viewing order</summary>
        public List<Episode> EpisodesOf(BaseItem scope)
        {
            var seriesId = scope is Season season ? season.SeriesId : scope.Id;
            return _library.GetItemList(new InternalItemsQuery
                {
                    AncestorIds = new[] { seriesId },
                    IncludeItemTypes = new[] { BaseItemKind.Episode },
                    IsVirtualItem = false,
                    Recursive = true
                })
                .OfType<Episode>()
                .Where(e => scope is not Season || e.SeasonId == scope.Id)
                .Where(e => FileOf(e) != null)
                .OrderBy(e => e.ParentIndexNumber ?? int.MaxValue)
                .ThenBy(e => e.IndexNumber ?? int.MaxValue)
                .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>The episode's local video file; null for a virtual episode, a .strm or a disc folder</summary>
        private static FileInfo FileOf(Episode episode)
        {
            if (string.IsNullOrEmpty(episode.Path) || !episode.IsFileProtocol
                || episode.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var info = new FileInfo(episode.Path);
            return info.Exists ? info : null;
        }

        private static bool SameFile(IntroResult result, FileInfo file) =>
            result != null && file != null && result.Path == file.FullName
            && result.FileSize == file.Length && result.FileTicks == file.LastWriteTimeUtc.Ticks;

        private static bool IsDetected(IntroResult result, IntroReference reference, FileInfo file) =>
            SameFile(result, file) && result.Error == null && reference != null
            && result.Method == IntroDetector.Method && result.ClipFile == reference.File && result.SearchMinutes == reference.SearchMinutes;

        /// <summary>What is known of an episode without running anything: "pending", "found", "absent", "error", "manual" or "ignored"</summary>
        public (string State, IntroResult Result) State(Episode episode, IntroReference reference)
        {
            var result = _store.Result(episode.Id);
            var file = FileOf(episode);
            if (result != null && result.Ignored)
            {
                return ("ignored", result);
            }

            if (result?.ManualStart != null && SameFile(result, file))
            {
                return ("manual", result);
            }

            if (IsDetected(result, reference, file))
            {
                return (result.Found ? "found" : "absent", result);
            }

            return (result?.Error != null && SameFile(result, file) ? "error" : "pending", result);
        }

        /// <summary>The cached result, or a new detection; null when no clip or no file applies</summary>
        public async Task<IntroResult> GetOrDetectAsync(Episode episode, bool force, CancellationToken cancellationToken)
        {
            var file = FileOf(episode);
            var reference = ReferenceFor(episode);
            if (file == null || reference == null)
            {
                return null;
            }

            var cached = _store.Result(episode.Id);
            if (!force && Usable(cached, reference, file))
            {
                return cached;
            }

            await _detection.WaitAsync(cancellationToken);
            try
            {
                // Another caller may have done it while this one waited
                cached = _store.Result(episode.Id);
                if (!force && Usable(cached, reference, file))
                {
                    return cached;
                }

                try
                {
                    if (_clip == null || _clip.Path != _store.ClipPath(reference))
                    {
                        _clip = await _detector.ReadClipAsync(_store.ClipPath(reference), cancellationToken);
                    }

                    var found = await _detector.DetectAsync(_clip, file.FullName, reference.SearchMinutes * 60.0, cancellationToken);
                    _logger.LogInformation(
                        "⏭️ [INTRO] {Episode}: {Outcome} (likeness {Likeness})",
                        file.Name,
                        found.Found
                            ? string.Format(CultureInfo.InvariantCulture, "intro {0:0.00}s → {1:0.00}s ({2})", found.Start, found.End, found.PlacedOnPicture ? "picture" : "audio")
                            : "no intro",
                        found.Likeness.ToString("0.000", CultureInfo.InvariantCulture));
                    return _store.Update(episode.Id, r =>
                    {
                        Follow(r, file);
                        r.ClipFile = reference.File;
                        r.Method = IntroDetector.Method;
                        r.SearchMinutes = reference.SearchMinutes;
                        r.Found = found.Found;
                        r.Start = found.Start;
                        r.End = found.End;
                        r.Likeness = found.Likeness;
                        r.PlacedOnPicture = found.PlacedOnPicture;
                        r.Error = null;
                    });
                }
                catch (Exception ex) when (ex is IntroDetectionException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    _logger.LogWarning("⏭️ [INTRO] ⚠️ {Episode}: {Error}", file.Name, ex.Message);
                    var message = ex is IntroDetectionException ? ex.Message : "Fichier illisible : " + ex.Message;
                    _store.Update(episode.Id, r =>
                    {
                        Follow(r, file);
                        r.ClipFile = null;
                        r.Found = false;
                        r.Error = message;
                    });
                    throw new IntroDetectionException(message);
                }
            }
            finally
            {
                _detection.Release();
            }
        }

        private static bool Usable(IntroResult result, IntroReference reference, FileInfo file) =>
            IsDetected(result, reference, file) || (result != null && result.HasUserChoice && SameFile(result, file));

        /// <summary>Ties an entry to the current file; times typed for another version of the file are dropped</summary>
        private static void Follow(IntroResult result, FileInfo file)
        {
            if (!SameFile(result, file))
            {
                result.ManualStart = null;
                result.ManualEnd = null;
            }

            result.Path = file.FullName;
            result.FileSize = file.Length;
            result.FileTicks = file.LastWriteTimeUtc.Ticks;
        }

        /// <summary>The intro of an episode in seconds, as it must be given to Jellyfin; null when there is none</summary>
        public async Task<(double Start, double End)?> IntroOfAsync(Guid episodeId, CancellationToken cancellationToken)
        {
            if (_library.GetItemById(episodeId) is not Episode episode || ReferenceFor(episode) == null)
            {
                return null;
            }

            var result = await GetOrDetectAsync(episode, false, cancellationToken);
            if (result == null || result.Ignored)
            {
                return null;
            }

            double start, end;
            if (result.ManualStart != null && result.ManualEnd != null)
            {
                (start, end) = (result.ManualStart.Value, result.ManualEnd.Value);
            }
            else if (result.Found)
            {
                (start, end) = (result.Start, result.End);
            }
            else
            {
                return null;
            }

            if (episode.RunTimeTicks > 0)
            {
                end = Math.Min(end, TimeSpan.FromTicks(episode.RunTimeTicks.Value).TotalSeconds);
            }

            return end > start ? (Math.Max(0, start), end) : null;
        }

        /// <summary>False when the library's settings turn this segment provider off</summary>
        public bool ProviderEnabled(BaseItem item) =>
            !(_library.GetLibraryOptions(item)?.DisabledMediaSegmentProviders ?? Array.Empty<string>())
                .Contains(SegmentProviderName, StringComparer.OrdinalIgnoreCase);

        /// <summary>Has Jellyfin ask the providers again for this episode, which stores or removes its segment</summary>
        public Task ApplyAsync(Episode episode, CancellationToken cancellationToken) =>
            _segments().RunSegmentPluginProviders(episode, _library.GetLibraryOptions(episode), false, cancellationToken);

        /// <summary>Validates and stores the clip of a series or season, read from the request body</summary>
        public async Task<IntroReference> SaveClipAsync(BaseItem scope, Stream body, int searchMinutes, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(_store.ClipsFolder);
            var temp = Path.Combine(_store.ClipsFolder, Guid.NewGuid().ToString("N") + ".part");
            string target = null;
            var kept = false;
            try
            {
                string extension = null;
                long total = 0;
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    // The type is read from the first 64 bytes: a wrong file is refused before anything is written
                    var read = await body.ReadAtLeastAsync(buffer, 64, throwOnEndOfStream: false, cancellationToken);
                    if (read > 0)
                    {
                        extension = LocalSourceStore.DetectVideo(buffer)?.Extension
                            ?? throw new IntroDetectionException("Format non reconnu (MP4, WebM ou MKV attendu).");
                    }

                    while (read > 0)
                    {
                        total += read;
                        if (total > MaxClipBytes)
                        {
                            throw new IntroDetectionException($"Extrait trop lourd (maximum {MaxClipBytes / 1024 / 1024} Mo).");
                        }

                        await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        read = await body.ReadAsync(buffer, cancellationToken);
                    }
                }

                if (extension == null)
                {
                    throw new IntroDetectionException("Fichier vide.");
                }

                var name = ClipName(scope, extension);
                target = Path.Combine(_store.ClipsFolder, name);
                File.Move(temp, target);
                var reference = await RegisterAsync(scope, target, searchMinutes, cancellationToken);
                kept = true;
                return reference;
            }
            finally
            {
                foreach (var leftover in new[] { temp, kept ? null : target })
                {
                    try { if (leftover != null && File.Exists(leftover)) { File.Delete(leftover); } } catch (IOException) { /* harmless leftover */ }
                }
            }
        }

        /// <summary>Makes the clip of a series or season by cutting it out of one of the series' episodes</summary>
        public async Task<IntroReference> CutClipAsync(
            BaseItem scope, Episode episode, double start, double end, int searchMinutes, CancellationToken cancellationToken)
        {
            if (episode.SeriesId != (scope is Season season ? season.SeriesId : scope.Id))
            {
                throw new IntroDetectionException("Cet épisode n'appartient pas à la série.");
            }

            var source = FileOf(episode) ?? throw new IntroDetectionException("Cet épisode n'a pas de fichier vidéo.");
            var length = end - start;
            if (!(start >= 0) || !(length >= IntroDetector.MinClipSeconds && length <= IntroDetector.MaxClipSeconds))
            {
                throw new IntroDetectionException(
                    $"L'extrait doit durer entre {IntroDetector.MinClipSeconds} et {IntroDetector.MaxClipSeconds} secondes, la fin après le début.");
            }

            if (episode.RunTimeTicks > 0 && end > TimeSpan.FromTicks(episode.RunTimeTicks.Value).TotalSeconds + 0.5)
            {
                throw new IntroDetectionException("La fin dépasse la durée de l'épisode.");
            }

            Directory.CreateDirectory(_store.ClipsFolder);
            var target = Path.Combine(_store.ClipsFolder, ClipName(scope, ".mp4"));
            var kept = false;
            try
            {
                await _detector.CutAsync(source.FullName, start, length, target, cancellationToken);
                var reference = await RegisterAsync(scope, target, searchMinutes, cancellationToken);
                kept = true;
                return reference;
            }
            finally
            {
                try { if (!kept && File.Exists(target)) { File.Delete(target); } } catch (IOException) { /* harmless leftover */ }
            }
        }

        private static string ClipName(BaseItem scope, string extension) =>
            $"{scope.Id:N}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}{extension}";

        /// <summary>Checks a clip already written in the clips folder and makes it the one of the series or season</summary>
        private async Task<IntroReference> RegisterAsync(BaseItem scope, string path, int searchMinutes, CancellationToken cancellationToken)
        {
            var clip = await _detector.ReadClipAsync(path, cancellationToken);
            var reference = new IntroReference
            {
                ItemId = scope.Id.ToString("N"),
                File = Path.GetFileName(path),
                DurationSeconds = clip.Duration,
                SearchMinutes = Math.Clamp(searchMinutes, 0, MaxSearchMinutes),
                AddedUtc = DateTime.UtcNow
            };
            _store.SetReference(reference);
            _logger.LogInformation("⏭️ [INTRO] Clip saved for '{Name}' ({Seconds}s)", scope.Name, (int)clip.Duration);
            return reference;
        }

        /// <summary>Removes a clip, forgets the episodes no other clip covers, and has their segments removed</summary>
        public bool RemoveClip(Guid itemId)
        {
            var scope = _library.GetItemById(itemId);
            var episodes = scope == null ? new List<Episode>() : EpisodesOf(scope);
            if (!_store.RemoveReference(itemId))
            {
                return false;
            }

            foreach (var episode in episodes.Where(e => ReferenceFor(e) == null && _store.Result(e.Id) != null))
            {
                _store.Update(episode.Id, r =>
                {
                    r.ClipFile = null;
                    r.Error = null;
                    r.ManualStart = null;
                    r.ManualEnd = null;
                    r.Ignored = false;
                });
            }

            Enqueue(itemId, episodes, false);
            return true;
        }

        /// <summary>Records the administrator's times or refusal for an episode (all empty = back to the detection)</summary>
        public async Task SetChoiceAsync(Episode episode, double? start, double? end, bool ignored, CancellationToken cancellationToken)
        {
            var file = FileOf(episode) ?? throw new IntroDetectionException("Cet épisode n'a pas de fichier vidéo.");
            if ((start == null) != (end == null) || (start != null && (start < 0 || end <= start)))
            {
                throw new IntroDetectionException("Indiquez un début et une fin, la fin après le début.");
            }

            if (ReferenceFor(episode) == null)
            {
                throw new IntroDetectionException("Aucun extrait d'intro ne couvre cet épisode.");
            }

            _store.Update(episode.Id, r =>
            {
                Follow(r, file);
                r.ManualStart = start;
                r.ManualEnd = end;
                r.Ignored = ignored;
            });
            await ApplyAsync(episode, cancellationToken);
        }

        /// <summary>Jellyfin drops the segments of an item: forget its detection (and its entry if nothing was typed)</summary>
        public void Forget(Guid episodeId)
        {
            if (_store.Result(episodeId) != null)
            {
                _store.Update(episodeId, r =>
                {
                    r.ClipFile = null;
                    r.Error = null;
                });
            }
        }

        public IntroStatus Status()
        {
            lock (_queueLock)
            {
                return new IntroStatus(_working, _working ? _current.ToString("N") : null, _done, _total, _queue.Count, _lastError);
            }
        }

        /// <summary>Analyses and applies a list of episodes in the background, after the runs already asked for</summary>
        public void Enqueue(Guid itemId, IEnumerable<Episode> episodes, bool force)
        {
            lock (_queueLock)
            {
                _queue.Enqueue((itemId, episodes.Select(e => e.Id).ToList(), force));
                if (!_working)
                {
                    _working = true;
                    _current = itemId;
                    _done = 0;
                    _total = 0;
                    _ = Task.Run(WorkAsync);
                }
            }
        }

        private async Task WorkAsync()
        {
            var stopping = _lifetime.ApplicationStopping;
            while (true)
            {
                (Guid ItemId, List<Guid> Episodes, bool Force) job;
                lock (_queueLock)
                {
                    if (_queue.Count == 0 || stopping.IsCancellationRequested)
                    {
                        _working = false;
                        return;
                    }

                    job = _queue.Dequeue();
                    _current = job.ItemId;
                    _done = 0;
                    _total = job.Episodes.Count;
                    _lastError = null;
                }

                foreach (var id in job.Episodes)
                {
                    // A background run must never throw: it could stop the server
                    try
                    {
                        if (_library.GetItemById(id) is Episode episode)
                        {
                            await GetOrDetectAsync(episode, job.Force, stopping);
                            await ApplyAsync(episode, stopping);
                        }
                    }
                    catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (ex is not IntroDetectionException)
                        {
                            _logger.LogError(ex, "⏭️ [INTRO] ❌ Analysis of episode {Id} failed", id);
                        }

                        lock (_queueLock)
                        {
                            _lastError = ex.Message;
                        }
                    }

                    lock (_queueLock)
                    {
                        _done++;
                    }
                }
            }
        }
    }
}
