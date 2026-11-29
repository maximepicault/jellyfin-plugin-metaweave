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
    /// <summary>Progress of the background run; Kind is "analyse", "apply" or "search"</summary>
    public sealed record IntroStatus(bool Running, string IntroId, string Kind, int Done, int Total, int Queued, string LastError);

    /// <summary>A series where the automatic search heard an intro</summary>
    public sealed record IntroSearchMatch(string SeriesId, string Name, int Found, int Tried);

    /// <summary>The automatic search of one intro in the library's series (kept in memory)</summary>
    public sealed record IntroSearch(string IntroId, bool Running, int Done, int Total, List<IntroSearchMatch> Matches);

    /// <summary>
    /// Intros of episodes: which intros an episode uses, their detection with a cached result, the administrator's
    /// corrections, the automatic search of the series that use an intro, and the background run that gives the segments to
    /// Jellyfin. One ffmpeg detection at a time.
    /// </summary>
    public class IntroService
    {
        /// <summary>Shown in each library's settings, where the provider can be turned off</summary>
        public const string SegmentProviderName = "Custom Metadata - intro";

        public const long MaxClipBytes = 200L * 1024 * 1024;
        public const int MaxSearchMinutes = 600;
        public const int MaxNameLength = 100;

        /// <summary>Episodes tried in each series by the automatic search</summary>
        private const int SearchedPerSeries = 2;

        /// <summary>Intros this close are offered to the player as one passage to skip (a logo, then the opening)</summary>
        private const double JoinGapSeconds = 1.0;

        private sealed record Job(string IntroId, string Kind, List<Guid> Episodes, bool Force);

        private readonly IntroStore _store;
        private readonly IntroDetector _detector;
        private readonly ILibraryManager _library;

        // Resolved late: Jellyfin's segment manager itself depends on the segment providers, which depend on this service
        private readonly Func<IMediaSegmentManager> _segments;
        private readonly IHostApplicationLifetime _lifetime;
        private readonly ILogger _logger;

        private readonly SemaphoreSlim _detection = new SemaphoreSlim(1, 1);

        // Read clips, by file path; only touched while _detection is held
        private readonly Dictionary<string, IntroClip> _clips = new Dictionary<string, IntroClip>();
        private readonly object _queueLock = new object();
        private readonly Queue<Job> _queue = new Queue<Job>();
        private readonly Dictionary<string, IntroSearch> _searches = new Dictionary<string, IntroSearch>();
        private bool _working;
        private Job _current;
        private int _done;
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

        // ---------- Which intros, which episodes ----------

        private static string Key(Guid id) => id.ToString("N");

        public static bool Uses(IntroEntry intro, Episode episode) =>
            intro.AllSeries
            || intro.Targets.Contains(Key(episode.SeriesId), StringComparer.OrdinalIgnoreCase)
            || intro.Targets.Contains(Key(episode.SeasonId), StringComparer.OrdinalIgnoreCase);

        /// <summary>The intros searched in an episode: all those of its series, of its season, and of every series</summary>
        public List<IntroEntry> IntrosFor(Episode episode, IReadOnlyList<IntroEntry> all = null)
        {
            var intros = (all ?? _store.Intros()).Where(i => Uses(i, episode)).ToList();
            if (intros.Count > 0)
            {
                // A correction made before intros had names goes to the one the episode had then: its season's, else its series'
                var former = intros.FirstOrDefault(i => i.Targets.Contains(Key(episode.SeasonId), StringComparer.OrdinalIgnoreCase)) ?? intros[0];
                _store.Adopt(episode.Id, former.Id);
            }

            return intros;
        }

        /// <summary>Episodes with a file under a series or a season, in viewing order</summary>
        public List<Episode> EpisodesOf(BaseItem scope)
        {
            var seriesId = scope is Season season ? season.SeriesId : scope.Id;
            return Ordered(Query(new[] { seriesId }).Where(e => scope is not Season || e.SeasonId == scope.Id));
        }

        /// <summary>Every episode of the library that has a file</summary>
        public List<Episode> AllEpisodes() => Ordered(Query(Array.Empty<Guid>()));

        /// <summary>The episodes an intro is searched in; <paramref name="library"/> avoids reading every episode again</summary>
        public List<Episode> CoveredBy(IntroEntry intro, Func<List<Episode>> library = null)
        {
            if (intro.AllSeries)
            {
                return library == null ? AllEpisodes() : library();
            }

            return intro.Targets
                .Select(t => Guid.TryParse(t, out var id) ? _library.GetItemById(id) : null)
                .Where(item => item is Series || item is Season)
                .SelectMany(EpisodesOf)
                .DistinctBy(e => e.Id)
                .ToList();
        }

        private IEnumerable<Episode> Query(Guid[] ancestors) =>
            _library.GetItemList(new InternalItemsQuery
                {
                    AncestorIds = ancestors,
                    IncludeItemTypes = new[] { BaseItemKind.Episode },
                    IsVirtualItem = false,
                    Recursive = true
                })
                .OfType<Episode>()
                .Where(e => FileOf(e) != null);

        private static List<Episode> Ordered(IEnumerable<Episode> episodes) =>
            episodes.OrderBy(e => e.SeriesName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.ParentIndexNumber ?? int.MaxValue)
                .ThenBy(e => e.IndexNumber ?? int.MaxValue)
                .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

        // ---------- Detection ----------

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

        private static bool IsDetected(IntroResult result, IntroEntry intro, FileInfo file) =>
            SameFile(result, file) && result.Error == null && result.Method == IntroDetector.Method
            && result.ClipFile == intro.File && result.SearchMinutes == intro.SearchMinutes;

        private static bool Usable(IntroResult result, IntroEntry intro, FileInfo file) =>
            IsDetected(result, intro, file) || (result != null && result.HasUserChoice && SameFile(result, file));

        /// <summary>What is known of an intro in an episode without running anything: "pending", "found", "absent", "error", "manual" or "ignored"</summary>
        public (string State, IntroResult Result) State(Episode episode, IntroEntry intro)
        {
            var result = _store.Result(episode.Id, intro.Id);
            var file = FileOf(episode);
            if (result != null && result.Ignored)
            {
                return ("ignored", result);
            }

            if (result?.ManualStart != null && SameFile(result, file))
            {
                return ("manual", result);
            }

            if (IsDetected(result, intro, file))
            {
                return (result.Found ? "found" : "absent", result);
            }

            return (result?.Error != null && SameFile(result, file) ? "error" : "pending", result);
        }

        /// <summary>
        /// Results of the episode's intros, detecting those not known yet (and <paramref name="forceId"/> again). Throws when
        /// one of them cannot be detected, after having stored the others.
        /// </summary>
        public async Task<List<(IntroEntry Intro, IntroResult Result)>> ResultsAsync(Episode episode, string forceId, CancellationToken cancellationToken)
        {
            var file = FileOf(episode);
            var intros = file == null ? new List<IntroEntry>() : IntrosFor(episode);
            bool Needed(IntroEntry i) => i.Id == forceId || !Usable(_store.Result(episode.Id, i.Id), i, file);
            if (intros.Any(Needed))
            {
                await _detection.WaitAsync(cancellationToken);
                try
                {
                    // Another caller may have done them while this one waited
                    await DetectAsync(episode, file, intros.Where(Needed).ToList(), cancellationToken);
                }
                finally
                {
                    _detection.Release();
                }
            }

            return intros.Select(i => (i, _store.Result(episode.Id, i.Id))).ToList();
        }

        private async Task DetectAsync(Episode episode, FileInfo file, List<IntroEntry> pending, CancellationToken cancellationToken)
        {
            string failure = null;
            var ready = new List<(IntroEntry Intro, IntroClip Clip)>();
            foreach (var intro in pending)
            {
                try
                {
                    ready.Add((intro, await ClipAsync(intro, cancellationToken)));
                }
                catch (Exception ex) when (ex is IntroDetectionException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    failure = Record(episode, file, intro, ex);
                }
            }

            if (ready.Count > 0)
            {
                try
                {
                    var found = await _detector.DetectAsync(
                        ready.Select(r => (r.Clip, r.Intro.SearchMinutes * 60.0)).ToList(), file.FullName, cancellationToken);
                    for (var i = 0; i < ready.Count; i++)
                    {
                        var (intro, detection) = (ready[i].Intro, found[i]);
                        _logger.LogInformation(
                            "⏭️ [INTRO] {Episode} / '{Intro}': {Outcome} (likeness {Likeness})",
                            file.Name,
                            intro.Name,
                            detection.Found
                                ? string.Format(CultureInfo.InvariantCulture, "{0:0.00}s → {1:0.00}s ({2})", detection.Start, detection.End, detection.PlacedOnPicture ? "picture" : "audio")
                                : "absent",
                            detection.Likeness.ToString("0.000", CultureInfo.InvariantCulture));
                        _store.Update(episode.Id, intro.Id, r =>
                        {
                            Follow(r, file);
                            r.ClipFile = intro.File;
                            r.Method = IntroDetector.Method;
                            r.SearchMinutes = intro.SearchMinutes;
                            r.Found = detection.Found;
                            r.Start = detection.Start;
                            r.End = detection.End;
                            r.Likeness = detection.Likeness;
                            r.PlacedOnPicture = detection.PlacedOnPicture;
                            r.Error = null;
                        });
                    }
                }
                catch (Exception ex) when (ex is IntroDetectionException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    foreach (var (intro, _) in ready)
                    {
                        failure = Record(episode, file, intro, ex);
                    }
                }
            }

            if (failure != null)
            {
                throw new IntroDetectionException(failure);
            }
        }

        private string Record(Episode episode, FileInfo file, IntroEntry intro, Exception ex)
        {
            _logger.LogWarning("⏭️ [INTRO] ⚠️ {Episode} / '{Intro}': {Error}", file.Name, intro.Name, ex.Message);
            var message = ex is IntroDetectionException ? ex.Message : "Fichier illisible : " + ex.Message;
            _store.Update(episode.Id, intro.Id, r =>
            {
                Follow(r, file);
                r.ClipFile = null;
                r.Found = false;
                r.Error = message;
            });
            return message;
        }

        private async Task<IntroClip> ClipAsync(IntroEntry intro, CancellationToken cancellationToken)
        {
            var path = _store.ClipPath(intro);
            if (!_clips.TryGetValue(path, out var clip))
            {
                _clips[path] = clip = await _detector.ReadClipAsync(path, cancellationToken);
            }

            return clip;
        }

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

        /// <summary>The passages of an episode, in seconds, as they must be given to Jellyfin</summary>
        public async Task<List<(double Start, double End)>> SegmentsOfAsync(Guid episodeId, CancellationToken cancellationToken)
        {
            var passages = new List<(double Start, double End)>();
            if (_library.GetItemById(episodeId) is not Episode episode)
            {
                return passages;
            }

            var runtime = episode.RunTimeTicks > 0 ? TimeSpan.FromTicks(episode.RunTimeTicks.Value).TotalSeconds : double.MaxValue;
            foreach (var (_, result) in await ResultsAsync(episode, null, cancellationToken))
            {
                if (result == null || result.Ignored || (result.ManualStart == null && !result.Found))
                {
                    continue;
                }

                var start = Math.Max(0, result.ManualStart ?? result.Start);
                var end = Math.Min(runtime, result.ManualEnd ?? result.End);
                if (end > start)
                {
                    passages.Add((start, end));
                }
            }

            var joined = new List<(double Start, double End)>();
            foreach (var passage in passages.OrderBy(p => p.Start))
            {
                if (joined.Count > 0 && passage.Start <= joined[^1].End + JoinGapSeconds)
                {
                    joined[^1] = (joined[^1].Start, Math.Max(joined[^1].End, passage.End));
                }
                else
                {
                    joined.Add(passage);
                }
            }

            return joined;
        }

        /// <summary>False when the library's settings turn this segment provider off</summary>
        public bool ProviderEnabled(BaseItem item) =>
            !(_library.GetLibraryOptions(item)?.DisabledMediaSegmentProviders ?? Array.Empty<string>())
                .Contains(SegmentProviderName, StringComparer.OrdinalIgnoreCase);

        /// <summary>Has Jellyfin ask the providers again for this episode, which stores or removes its segments</summary>
        public Task ApplyAsync(Episode episode, CancellationToken cancellationToken) =>
            _segments().RunSegmentPluginProviders(episode, _library.GetLibraryOptions(episode), false, cancellationToken);

        // ---------- Intros ----------

        /// <summary>Series and seasons given by their ids; refuses anything else</summary>
        public List<string> CheckTargets(IEnumerable<string> targets)
        {
            var checkedIds = new List<string>();
            foreach (var target in targets ?? Enumerable.Empty<string>())
            {
                var item = Guid.TryParse(target, out var id) ? _library.GetItemById(id) : null;
                if (item is not Series && item is not Season)
                {
                    throw new IntroDetectionException("Série ou saison introuvable.");
                }

                if (!checkedIds.Contains(Key(item.Id)))
                {
                    checkedIds.Add(Key(item.Id));
                }
            }

            return checkedIds;
        }

        /// <summary>A new intro, still without its clip (given by <see cref="SaveUploadAsync"/> or <see cref="SaveCutAsync"/>)</summary>
        public IntroEntry NewIntro(string name, IEnumerable<string> targets, bool allSeries, int searchMinutes)
        {
            var checkedIds = CheckTargets(targets);
            var cleaned = CleanName(name);
            if (cleaned.Length == 0)
            {
                var first = checkedIds.Count > 0 && Guid.TryParse(checkedIds[0], out var id) ? _library.GetItemById(id) : null;
                cleaned = CleanName(first == null ? "Intro" : "Intro de " + ((first as Season)?.SeriesName ?? first.Name));
            }

            return new IntroEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = cleaned,
                Targets = checkedIds,
                AllSeries = allSeries,
                SearchMinutes = Math.Clamp(searchMinutes, 0, MaxSearchMinutes),
                AddedUtc = DateTime.UtcNow
            };
        }

        private static string CleanName(string name)
        {
            var cleaned = (name ?? string.Empty).Trim();
            return cleaned.Length > MaxNameLength ? cleaned.Substring(0, MaxNameLength) : cleaned;
        }

        /// <summary>Validates and stores an intro's clip, read from the request body</summary>
        public async Task<IntroEntry> SaveUploadAsync(IntroEntry intro, Stream body, CancellationToken cancellationToken)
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

                target = Path.Combine(_store.ClipsFolder, ClipName(intro, extension));
                File.Move(temp, target);
                await RegisterAsync(intro, target, cancellationToken);
                kept = true;
                return intro;
            }
            finally
            {
                foreach (var leftover in new[] { temp, kept ? null : target })
                {
                    try { if (leftover != null && File.Exists(leftover)) { File.Delete(leftover); } } catch (IOException) { /* harmless leftover */ }
                }
            }
        }

        /// <summary>Makes an intro's clip by cutting it out of an episode (any episode: a logo comes from where it is)</summary>
        public async Task<IntroEntry> SaveCutAsync(IntroEntry intro, Episode episode, double start, double end, CancellationToken cancellationToken)
        {
            var source = FileOf(episode) ?? throw new IntroDetectionException("Cet épisode n'a pas de fichier vidéo.");
            var length = end - start;
            if (!(start >= 0) || !(length >= IntroDetector.MinClipSeconds - 0.001 && length <= IntroDetector.MaxClipSeconds))
            {
                throw new IntroDetectionException(
                    $"L'extrait doit durer entre {IntroDetector.MinClipSeconds} et {IntroDetector.MaxClipSeconds} secondes, la fin après le début.");
            }

            if (episode.RunTimeTicks > 0 && end > TimeSpan.FromTicks(episode.RunTimeTicks.Value).TotalSeconds + 0.5)
            {
                throw new IntroDetectionException("La fin dépasse la durée de l'épisode.");
            }

            Directory.CreateDirectory(_store.ClipsFolder);
            var target = Path.Combine(_store.ClipsFolder, ClipName(intro, ".mp4"));
            var kept = false;
            try
            {
                await _detector.CutAsync(source.FullName, start, length, target, cancellationToken);
                await RegisterAsync(intro, target, cancellationToken);
                kept = true;
                return intro;
            }
            finally
            {
                try { if (!kept && File.Exists(target)) { File.Delete(target); } } catch (IOException) { /* harmless leftover */ }
            }
        }

        private static string ClipName(IntroEntry intro, string extension) =>
            $"{intro.Id}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}{extension}";

        /// <summary>Checks a clip already written in the clips folder and makes it the intro's</summary>
        private async Task RegisterAsync(IntroEntry intro, string path, CancellationToken cancellationToken)
        {
            var clip = await _detector.ReadClipAsync(path, cancellationToken);
            intro.File = Path.GetFileName(path);
            intro.DurationSeconds = clip.Duration;
            _store.Save(intro);
            _logger.LogInformation("⏭️ [INTRO] Clip saved for '{Name}' ({Seconds}s)", intro.Name, clip.Duration.ToString("0.0", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Renames an intro or changes the series that use it (null = unchanged). Episodes that stop using it lose what it
        /// found there; new ones are analysed when asked.
        /// </summary>
        public IntroEntry Change(string id, string name, IEnumerable<string> targets, bool? allSeries, int? searchMinutes)
        {
            var intro = _store.Intro(id);
            if (intro == null)
            {
                return null;
            }

            var before = CoveredBy(intro);
            if (CleanName(name).Length > 0)
            {
                intro.Name = CleanName(name);
            }

            if (targets != null)
            {
                intro.Targets = CheckTargets(targets);
            }

            intro.AllSeries = allSeries ?? intro.AllSeries;
            intro.SearchMinutes = searchMinutes == null ? intro.SearchMinutes : Math.Clamp(searchMinutes.Value, 0, MaxSearchMinutes);
            _store.Save(intro);

            var after = CoveredBy(intro).Select(e => e.Id).ToHashSet();
            var left = before.Where(e => !after.Contains(e.Id)).ToList();
            if (left.Count > 0)
            {
                _store.Clear(left.Select(e => e.Id), intro.Id);
                Enqueue(intro.Id, "apply", left, false);
            }

            return intro;
        }

        /// <summary>Removes an intro and has the segments it gave removed</summary>
        public bool Remove(string id)
        {
            var intro = _store.Intro(id);
            if (intro == null)
            {
                return false;
            }

            var known = CoveredBy(intro).Where(e => _store.Result(e.Id, intro.Id) != null).ToList();
            if (!_store.Remove(intro.Id))
            {
                return false;
            }

            lock (_queueLock)
            {
                _searches.Remove(intro.Id);
            }

            if (known.Count > 0)
            {
                Enqueue(intro.Id, "apply", known, false);
            }

            return true;
        }

        /// <summary>Records the administrator's times or refusal for an intro in an episode (all empty = back to the detection)</summary>
        public async Task SetChoiceAsync(
            Episode episode, IntroEntry intro, double? start, double? end, bool ignored, CancellationToken cancellationToken)
        {
            var file = FileOf(episode) ?? throw new IntroDetectionException("Cet épisode n'a pas de fichier vidéo.");
            if ((start == null) != (end == null) || (start != null && (start < 0 || end <= start)))
            {
                throw new IntroDetectionException("Indiquez un début et une fin, la fin après le début.");
            }

            if (!Uses(intro, episode))
            {
                throw new IntroDetectionException("Cette intro ne concerne pas cet épisode.");
            }

            IntrosFor(episode);
            _store.Update(episode.Id, intro.Id, r =>
            {
                Follow(r, file);
                r.ManualStart = start;
                r.ManualEnd = end;
                r.Ignored = ignored;
            });
            await ApplyAsync(episode, cancellationToken);
        }

        /// <summary>Jellyfin drops the segments of an item</summary>
        public void Forget(Guid episodeId) => _store.Forget(episodeId);

        // ---------- Background run ----------

        public IntroStatus Status()
        {
            lock (_queueLock)
            {
                var current = _working ? _current : null;
                return new IntroStatus(_working, current?.IntroId, current?.Kind, _done, current?.Episodes.Count ?? 0, _queue.Count, _lastError);
            }
        }

        /// <summary>
        /// In the background, after the runs already asked for: analyses episodes and gives Jellyfin their segments
        /// ("analyse"), only gives them ("apply"), or looks for an intro without storing anything ("search")
        /// </summary>
        public void Enqueue(string introId, string kind, IEnumerable<Episode> episodes, bool force)
        {
            var job = new Job(introId, kind, episodes.Select(e => e.Id).ToList(), force);
            lock (_queueLock)
            {
                _queue.Enqueue(job);
                if (!_working)
                {
                    _working = true;
                    _current = job;
                    _done = 0;
                    _ = Task.Run(WorkAsync);
                }
            }
        }

        /// <summary>Looks for an intro in the first episodes of every series, without applying anything</summary>
        public IntroSearch StartSearch(IntroEntry intro)
        {
            var episodes = AllEpisodes()
                .GroupBy(e => e.SeriesId)
                // Specials come after the seasons
                .SelectMany(series => series.OrderBy(e => e.ParentIndexNumber == 0 ? 1 : 0).Take(SearchedPerSeries))
                .ToList();
            IntroSearch search;
            lock (_queueLock)
            {
                if (_searches.TryGetValue(intro.Id, out var running) && running.Running)
                {
                    return Copy(running);
                }

                _searches[intro.Id] = search = new IntroSearch(intro.Id, episodes.Count > 0, 0, episodes.Count, new List<IntroSearchMatch>());
            }

            if (episodes.Count > 0)
            {
                Enqueue(intro.Id, "search", episodes, false);
            }

            return Copy(search);
        }

        public IntroSearch Search(string introId)
        {
            lock (_queueLock)
            {
                return _searches.TryGetValue(introId, out var search) ? Copy(search) : null;
            }
        }

        private static IntroSearch Copy(IntroSearch search) => search with { Matches = search.Matches.ToList() };

        private async Task WorkAsync()
        {
            var stopping = _lifetime.ApplicationStopping;
            while (true)
            {
                Job job;
                lock (_queueLock)
                {
                    if (_queue.Count == 0 || stopping.IsCancellationRequested)
                    {
                        _working = false;
                        return;
                    }

                    job = _queue.Dequeue();
                    _current = job;
                    _done = 0;
                    _lastError = null;
                }

                // Per series: episodes where the search heard the intro, episodes tried
                var tried = new Dictionary<Guid, (int Found, int Tried)>();
                foreach (var id in job.Episodes)
                {
                    // A background run must never throw: it could stop the server
                    try
                    {
                        if (_library.GetItemById(id) is Episode episode)
                        {
                            if (job.Kind == "search")
                            {
                                await SearchOneAsync(job.IntroId, episode, tried, stopping);
                            }
                            else
                            {
                                if (job.Kind == "analyse")
                                {
                                    await ResultsAsync(episode, job.Force ? job.IntroId : null, stopping);
                                }

                                await ApplyAsync(episode, stopping);
                            }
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
                            _logger.LogError(ex, "⏭️ [INTRO] ❌ Run on episode {Id} failed", id);
                        }

                        lock (_queueLock)
                        {
                            _lastError = ex.Message;
                        }
                    }

                    lock (_queueLock)
                    {
                        _done++;
                        if (job.Kind == "search" && _searches.TryGetValue(job.IntroId, out var search))
                        {
                            _searches[job.IntroId] = search with { Done = _done };
                        }
                    }
                }

                lock (_queueLock)
                {
                    if (job.Kind == "search" && _searches.TryGetValue(job.IntroId, out var search))
                    {
                        _searches[job.IntroId] = search with { Running = false };
                    }
                }
            }
        }

        private async Task SearchOneAsync(
            string introId, Episode episode, Dictionary<Guid, (int Found, int Tried)> tried, CancellationToken cancellationToken)
        {
            var intro = _store.Intro(introId);
            var file = FileOf(episode);
            if (intro == null || file == null)
            {
                return;
            }

            var found = false;
            await _detection.WaitAsync(cancellationToken);
            try
            {
                var clip = await ClipAsync(intro, cancellationToken);
                var detections = await _detector.DetectAsync(new[] { (clip, intro.SearchMinutes * 60.0) }, file.FullName, cancellationToken);
                found = detections[0].Found;
            }
            finally
            {
                _detection.Release();

                // An unreadable episode counts as tried
                var before = tried.GetValueOrDefault(episode.SeriesId);
                var now = (Found: before.Found + (found ? 1 : 0), Tried: before.Tried + 1);
                tried[episode.SeriesId] = now;
                lock (_queueLock)
                {
                    if (now.Found > 0 && _searches.TryGetValue(introId, out var search))
                    {
                        var key = Key(episode.SeriesId);
                        search.Matches.RemoveAll(m => m.SeriesId == key);
                        search.Matches.Add(new IntroSearchMatch(key, episode.SeriesName, now.Found, now.Tried));
                    }
                }
            }
        }
    }
}
