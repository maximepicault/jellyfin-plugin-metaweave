using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>A state Jellyfin set aside, and when it did; empty when the video had been marked unwatched</summary>
    public sealed record LostState(WatchState State, DateTime SetAsideAt);

    /// <summary>
    /// Gives back the watched states lost before <see cref="WatchMarksService"/> kept them. Jellyfin sets the states of a removed
    /// item aside under its id, a hash of its path: its name is not kept. So former paths and names are looked for: in what
    /// <see cref="WatchTraces"/> reads (backups, activity list…), in Jellyfin's logs, and
    /// among likely ones (the same tag or the same title, with any number, in any season folder of the series, under other folder
    /// names). The hash is there or it is not: a found one is a proof. Jellyfin's series + season + number keys are never used,
    /// numbers may have been given again. Only adds, to items their user has nothing on; reads the database, writes through
    /// <see cref="IUserDataManager"/> (D005).
    /// Log tag <c>🩹 [WATCH REPAIR]</c>.
    /// </summary>
    public sealed class WatchRepairService
    {
        /// <summary>The item under which Jellyfin keeps the states of removed ones</summary>
        private static readonly Guid SetAside = new("00000000-0000-0000-0000-000000000001");

        /// <summary>Letters a title needs to tell a video from another</summary>
        private const int ShortestTitle = 4;

        /// <summary>Letters it needs when the series is not known to be the same</summary>
        private const int TellingTitle = 12;

        /// <summary>Folders tried per series, so that a very large one does not take hours</summary>
        private const int MostFolders = 40;

        private static readonly Regex Video = new(@"\.(?:mkv|mp4|m4v|avi|mov|webm|ts|m2ts|wmv|mpg|mpeg|flv)(?=$|[^\w])", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RemovedSeries = new(@"Removing item, Type: ""?Series""?, Name: .*, Path: ""?(.+?)""?, Id: ", RegexOptions.Compiled);

        private readonly IDbContextFactory<JellyfinDbContext> _database;
        private readonly ILibraryManager _library;
        private readonly IApplicationPaths _paths;
        private readonly IUserManager _users;
        private readonly IUserDataManager _userData;
        private readonly IActivityManager _activity;
        private readonly WatchMarksService _marks;
        private readonly WatchTraces _traces;
        private readonly WatchLinksService _links;
        private readonly ILogger<WatchRepairService> _logger;

        public WatchRepairService(IDbContextFactory<JellyfinDbContext> database, ILibraryManager library, IApplicationPaths paths, IUserManager users, IUserDataManager userData, IActivityManager activity, WatchMarksService marks, WatchTraces traces, WatchLinksService links, ILogger<WatchRepairService> logger)
        {
            _database = database;
            _library = library;
            _paths = paths;
            _users = users;
            _userData = userData;
            _activity = activity;
            _marks = marks;
            _traces = traces;
            _links = links;
            _logger = logger;
        }

        public async Task RunAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            var items = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Episode, BaseItemKind.Movie }, IsVirtualItem = false, Recursive = true })
                .Where(i => !string.IsNullOrEmpty(i.Path)).GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
            var orphans = Orphans(items);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var traces = orphans.Count == 0 ? new List<WatchTrace>() : _traces.Read(orphans, cancellationToken);
            var traced = traces.ToLookup(t => t.Id);
            var former = orphans.Count == 0 ? Enumerable.Empty<Guid>().ToLookup(x => x) : FormerIds(items.Values, orphans, traces, progress, cancellationToken);
            var known = former.SelectMany(g => g).ToHashSet();
            _logger.LogInformation("🩹 [WATCH REPAIR] {Lost} removed video(s) with a state, {Known} recognised by a former path, in {Seconds} s", orphans.Count, known.Count, (int)watch.Elapsed.TotalSeconds);

            var ids = items.Keys.ToDictionary(id => id, id => (IReadOnlyList<string>)former[id].Append(id).Select(i => i.ToString()).ToList());
            foreach (var user in _users.GetUsers().ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (lost, touched, dates) = Read(user.Id);
                touched.UnionWith(_marks.Emptied(user.Id));
                var given = 0;
                foreach (var (id, state) in Match(ids, lost, touched))
                {
                    var item = items[id];
                    var data = _userData.GetUserData(user, item);
                    if (data == null || data.Played || data.PlaybackPositionTicks > 0 || data.IsFavorite)
                    {
                        continue;
                    }

                    data.Played = state.Played;
                    data.PlayCount = Math.Max(state.PlayCount, data.PlayCount);
                    data.LastPlayedDate = state.At ?? data.LastPlayedDate;
                    data.PlaybackPositionTicks = state.Position;
                    data.IsFavorite = state.Favorite;
                    _userData.SaveUserData(user, item, data, UserDataSaveReason.Import, cancellationToken);
                    given++;
                    _logger.LogInformation("🩹 [WATCH REPAIR] {Path}: watched state of {At:u} given back to user {User}", item.Path, state.At, user.Id);
                }

                // what is left: held by another video (Jellyfin hands a state to the one that takes the same number), known by name
                // but gone from the library, or without any trace
                var left = lost.Where(l => !l.Value.State.IsEmpty).Select(l => (Id: Guid.TryParseExact(l.Key, "D", out var id) ? id : Guid.Empty, l.Value.State)).Where(l => orphans.Contains(l.Id) && !known.Contains(l.Id)).ToList();
                var held = left.Where(l => l.State.At.HasValue && dates.Contains(l.State.At.Value)).ToList();
                var gone = left.Except(held).Where(l => traced[l.Id].Any()).ToList();
                var unknown = left.Count - held.Count - gone.Count;
                foreach (var (id, state) in gone)
                {
                    var trace = traced[id].First();
                    _logger.LogInformation("🩹 [WATCH REPAIR] Not in the library any more, or several could be it: {Name} ({At:u}, user {User})", trace.Path ?? $"{trace.Series} - {trace.Name}", state.At, user.Id);
                }

                // the administrator can still say which video each one is
                var toLink = _links.Keep(
                    user.Id,
                    gone.Select(l => (l.Id, l.State, Trace: traced[l.Id].OrderBy(t => t.Name == null).First())).Select(l => new LostVideo
                    {
                        Ids = { l.Id },
                        Series = l.Trace.Series ?? TagParser.Strip(Path.GetFileName(Path.GetDirectoryName(l.Trace.Path) ?? string.Empty)).Trim(),
                        Name = l.Trace.Name ?? Path.GetFileNameWithoutExtension(l.Trace.Path),
                        State = l.State
                    }),
                    known.Concat(held.Select(l => l.Id)).ToHashSet());
                _logger.LogInformation("🩹 [WATCH REPAIR] ✅ User {User}: {Given} given back; left: {Held} held by another video, {Gone} known but not found, {Unknown} without a trace", user.Id, given, held.Count, gone.Count, unknown);
                if (given > 0 || left.Count > 0)
                {
                    // the administrator reads the result in Jellyfin's activity list
                    await _activity.CreateAsync(new ActivityLog($"« Vu » retrouvés pour {user.Username} : {given}", "CustomMetadataWatchRepair", user.Id)
                    {
                        ShortOverview = left.Count > 0 ? $"{left.Count} ancien(s) « vu » non rattaché(s) : {held.Count} déjà porté(s) par une autre vidéo, {gone.Count} de vidéos connues mais introuvables, {unknown} sans trace de leur ancien nom." + (toLink > 0 ? $" {toLink} à relier à la main depuis la page Diagnostic du plugin." : string.Empty) : null
                    });
                }
            }

            progress?.Report(100);
        }

        /// <summary>Ids of the videos no longer there that left a state to any user</summary>
        private HashSet<Guid> Orphans(IReadOnlyDictionary<Guid, BaseItem> items)
        {
            using var db = _database.CreateDbContext();
            return db.UserData.AsNoTracking()
                .Where(u => u.ItemId == SetAside && u.CustomDataKey.Length == 36)
                .Select(u => u.CustomDataKey).Distinct().ToList()
                .Select(k => Guid.TryParseExact(k, "D", out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty && !items.ContainsKey(id)).ToHashSet();
        }

        /// <summary>Videos of the library → the ids they had under other paths</summary>
        private ILookup<Guid, Guid> FormerIds(IReadOnlyCollection<BaseItem> items, HashSet<Guid> orphans, List<WatchTrace> traces, IProgress<double> progress, CancellationToken cancellationToken)
        {
            var prefixes = WatchMarksService.Prefixes();
            string KeyOf(string path) => WatchMarks.KeyOf(typeof(Episode).FullName, path, prefixes);
            string SeriesKeyOf(string path) => WatchMarks.KeyOf(typeof(Series).FullName, path, prefixes) ?? string.Empty;
            // former id → the videos it can be; a title two videos share leaves both without it
            var hits = new Dictionary<Guid, (string Path, bool Tag, HashSet<BaseItem> Owners)>();
            // folder of today → the ones its videos came from
            var formerFolders = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            void Try(BaseItem item, string path) => Hit(_library.GetNewItemId(path, item is Movie ? typeof(Movie) : typeof(Episode)), item, path);
            void Hit(Guid id, BaseItem item, string path)
            {
                if (!orphans.Contains(id))
                {
                    return;
                }

                lock (hits)
                {
                    // the same tag wins over the same title
                    var tag = path != null && KeyOf(path) is { } key && key == KeyOf(item.Path);
                    if (!hits.TryGetValue(id, out var hit) || (tag && !hit.Tag))
                    {
                        hit = hits[id] = (path ?? string.Empty, tag, new HashSet<BaseItem>());
                    }

                    if (hit.Tag && !tag)
                    {
                        return;
                    }

                    hit.Owners.Add(item);
                    if (path == null)
                    {
                        return;
                    }

                    var now = Path.GetDirectoryName(item.Path) ?? string.Empty;
                    (formerFolders.TryGetValue(now, out var set) ? set : formerFolders[now] = new HashSet<string>(StringComparer.Ordinal)).Add(Path.GetDirectoryName(path) ?? string.Empty);
                }
            }

            // 1. every former path or name still written somewhere: the same tag, else the same title in the same series, else a
            // long title no other video has
            var byKey = items.Select(i => (Item: i, Key: KeyOf(i.Path))).Where(i => i.Key != null).ToLookup(i => i.Key, i => i.Item);
            var byTitle = items.SelectMany(i => new[] { TitleOf(i.Path), TitleOf(i.Name) }.Where(t => t.Length >= ShortestTitle).Distinct().Select(t => (Title: t, Item: i))).ToLookup(t => t.Title, t => t.Item);
            var seriesTitles = items.OfType<Episode>().Where(e => e.Series != null).Select(e => e.Series).DistinctBy(s => s.Id)
                .ToDictionary(s => s.Id, s => new[] { s.Name, s.OriginalTitle, TagParser.GetOwnName(s.Path) }.Select(TitleOf).Where(t => t.Length > 0).ToHashSet());
            bool SameSeries(BaseItem item, IEnumerable<string> names) => item is not Episode e || (seriesTitles.TryGetValue(e.SeriesId, out var own) && names.Any(own.Contains));
            List<BaseItem> Find(string path, IEnumerable<string> seriesNames, params string[] titles)
            {
                // a video named before its metadata came has its tag in its name
                if (titles.Prepend(path).Where(t => t != null).Select(KeyOf).FirstOrDefault(k => k != null && byKey[k].Any()) is { } key)
                {
                    return new List<BaseItem> { byKey[key].MaxBy(i => WatchMarks.Likeness(i.Path, path ?? string.Empty)) };
                }

                var names = seriesNames.Select(TitleOf).Where(n => n.Length > 0).ToHashSet();
                var all = titles.Select(TitleOf).Where(t => t.Length >= ShortestTitle && !names.Contains(t)).Distinct().SelectMany(t => byTitle[t].Select(i => (Item: i, Title: t))).ToList();
                var same = all.Where(i => SameSeries(i.Item, names)).Select(i => i.Item).Distinct().ToList();
                return same.Count > 0 ? same : all.Where(i => i.Title.Length >= TellingTitle).Select(i => i.Item).Distinct().ToList();
            }

            static IEnumerable<string> Folders(string path) => (Path.GetDirectoryName(path) ?? string.Empty).Split('/', '\\');
            var (videos, series) = LoggedPaths(cancellationToken);
            foreach (var path in videos)
            {
                Find(path, Folders(path), path).ForEach(i => Try(i, path));
            }

            foreach (var trace in traces)
            {
                Find(trace.Path, (trace.Path == null ? Enumerable.Empty<string>() : Folders(trace.Path)).Append(trace.Series), trace.Path, trace.Name)
                    .Where(i => i is Movie == trace.Movie).ToList().ForEach(i => Hit(trace.Id, i, trace.Path));
            }

            progress?.Report(20);

            // 2. the same file name in a folder that had another name
            var seriesByKey = series.ToLookup(SeriesKeyOf);
            IEnumerable<string> LoggedHomes(Series s) => SeriesKeyOf(s.Path) is { Length: > 0 } key ? seriesByKey[key] : Enumerable.Empty<string>();
            var episodes = items.OfType<Episode>().Where(e => e.Series != null && !string.IsNullOrEmpty(e.Series.Path) && e.Path.StartsWith(e.Series.Path + Path.DirectorySeparatorChar, StringComparison.Ordinal)).ToList();
            var homes = episodes.Select(e => e.Series).DistinctBy(s => s.Id).ToDictionary(s => s.Id, s =>
                FormerNames(TagParser.GetOwnName(s.Path), s.Name, s.OriginalTitle, s.ProductionYear).Select(n => Path.Combine(Path.GetDirectoryName(s.Path) ?? string.Empty, n))
                    .Concat(LoggedHomes(s)).Prepend(s.Path).Distinct().ToList());
            foreach (var episode in episodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = Path.GetFileName(episode.Path);
                foreach (var folder in homes[episode.SeriesId].SelectMany(home => Seasons(episode).Select(season => Path.Combine(home, season))))
                {
                    Try(episode, Path.Combine(folder, file));
                }
            }

            progress?.Report(35);

            // 3. the same tag or title with another number, in any season folder of the series and any folder known by now
            var done = 0;
            var groups = episodes.GroupBy(e => e.SeriesId).ToList();
            foreach (var group in groups)
            {
                var one = group.First().Series;
                var today = group.Select(e => Path.GetDirectoryName(e.Path) ?? string.Empty).Distinct().ToList();
                var folders = today.Concat(today.SelectMany(t => formerFolders.TryGetValue(t, out var set) ? set.ToList() : new List<string>()))
                    .Concat(LoggedHomes(one).SelectMany(home => today.Select(t => Path.Combine(home, Path.GetRelativePath(one.Path, t)))))
                    .Distinct().Take(MostFolders).ToList();
                var titles = group.GroupBy(e => TitleOf(e.Path)).ToDictionary(g => g.Key, g => g.Count());
                var names = group.GroupBy(e => TitleOf(e.Name)).ToDictionary(g => g.Key, g => g.Count());
                var seriesTitle = TitleOf(one.Name) + "|" + TitleOf(TagParser.GetOwnName(one.Path));
                bool Telling(string title, Dictionary<string, int> all) => title.Length >= ShortestTitle && all[title] == 1 && !seriesTitle.Contains(title, StringComparison.Ordinal);
                var most = Math.Min(2000, Math.Max(group.Count(), group.Max(e => e.IndexNumber is < 2000 ? e.IndexNumber.Value : 0)) + 100);
                Parallel.ForEach(group, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, episode =>
                {
                    var file = Path.GetFileName(episode.Path);
                    foreach (var name in FormerFiles(file, TitleOf(episode.Name) != TitleOf(file) && Telling(TitleOf(episode.Name), names) ? episode.Name : null, KeyOf(episode.Path) != null, Telling(TitleOf(file), titles), most))
                    {
                        folders.ForEach(folder => Try(episode, Path.Combine(folder, name)));
                    }
                });
                progress?.Report(35 + (60.0 * ++done / groups.Count));
            }

            // several copies with the same tags are one video: the state goes to the closest one
            return hits.Where(h => h.Value.Owners.Count == 1 || h.Value.Owners.Select(o => KeyOf(o.Path) ?? o.Path).Distinct().Count() == 1)
                .ToLookup(h => h.Value.Owners.MaxBy(o => WatchMarks.Likeness(o.Path, h.Value.Path)).Id, h => h.Key);
        }

        private static IEnumerable<string> Seasons(Episode episode)
        {
            var folder = Path.GetRelativePath(episode.Series.Path, Path.GetDirectoryName(episode.Path) ?? string.Empty);
            if (folder == ".")
            {
                return new[] { string.Empty };
            }

            var number = episode.ParentIndexNumber;
            var usual = number.HasValue ? new[] { $"Season {number}", $"Season {number:00}", $"Saison {number}", $"Saison {number:00}" } : Array.Empty<string>();
            var tags = string.Concat(TagParser.ExtractAll(folder).Select(t => " {" + t + "}"));
            return FormerNames(folder, episode.Season?.Name, null, null).Concat(usual).Concat(usual.Select(u => u + tags)).Prepend(folder).Distinct();
        }

        /// <summary>
        /// The words of a name, to compare titles: "S01E03 - Le Départ {dm-1}.mkv" → "ledépart". Without tags, numbers, the words
        /// that go with them, and punctuation. Pure.
        /// </summary>
        public static string TitleOf(string name)
        {
            var text = TagParser.Strip(name ?? string.Empty);
            var end = Video.Match(text);
            text = Path.GetFileName(end.Success ? text[..end.Index] : text);
            text = Regex.Replace(text, @"(?<![\p{L}\d])(?:S\d+\s*E\d+|(?:S|E|EP|Season|Saison|Episode|Épisode)?\s*\d+)(?![\p{L}\d])", " ", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"(?<!\p{L})(?:Season|Saison|Episode|Épisode)(?!\p{L})", " ", RegexOptions.IgnoreCase);
            return string.Concat(text.Where(char.IsLetter)).ToLowerInvariant();
        }

        /// <summary>What the folder may have been called: without its tags, by its title, with the year. Pure.</summary>
        public static IEnumerable<string> FormerNames(string folder, string title, string original, int? year)
        {
            var bare = new[] { TagParser.Strip(folder), title, original }.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct().ToList();
            var tags = string.Concat(TagParser.ExtractAll(folder).Select(t => " {" + t + "}"));
            return bare.SelectMany(n => year.HasValue ? new[] { n, $"{n} ({year})" } : new[] { n })
                .SelectMany(n => new[] { n, n + tags }).Where(n => n != folder && n.IndexOfAny(new[] { '/', '\\' }) < 0).Distinct();
        }

        /// <summary>
        /// The names a file may have had. With a tag (<paramref name="tagged"/>) or a title of its own (<paramref name="telling"/>):
        /// every number up to <paramref name="most"/> in place of each of its numbers, and no number; the latter also without the
        /// tag. With an episode title of its own (<paramref name="title"/>): the usual ways to write it. Pure.
        /// </summary>
        public static IEnumerable<string> FormerFiles(string file, string title, bool tagged, bool telling, int most)
        {
            var end = Path.GetExtension(file);
            var bases = new List<string>();
            if (tagged || telling)
            {
                bases.Add(file);
            }

            if (tagged && telling)
            {
                bases.Add(TagParser.Strip(Path.GetFileNameWithoutExtension(file)).Trim() + end);
            }

            var names = bases.SelectMany(b => Numbered(b, most)).Concat(bases);
            var tags = string.Concat(TagParser.ExtractAll(file).Select(t => " {" + t + "}"));
            if (title != null && title.IndexOfAny(new[] { '/', '\\' }) < 0)
            {
                var both = tags.Length > 0 ? new[] { end, tags + end } : new[] { end };
                names = names.Concat(both.SelectMany(b => Numbered("E01 " + title + b, most, first: true).Concat(Numbered("1 - " + title + b, most, first: true)).Append(title + b)));
            }

            return names.Distinct();
        }

        private static IEnumerable<string> Numbered(string file, int most, bool first = false)
        {
            var tags = Regex.Matches(file, TagParser.Pattern).Select(m => (m.Index, End: m.Index + m.Length)).ToList();
            var name = Path.GetFileNameWithoutExtension(file).Length;
            foreach (Match run in Regex.Matches(file, @"\d+"))
            {
                if (run.Length > 4 || run.Index >= name || tags.Any(t => run.Index >= t.Index && run.Index < t.End))
                {
                    continue;
                }

                string before = file[..run.Index], after = file[(run.Index + run.Length)..];
                for (var n = 0; n <= most; n++)
                {
                    foreach (var digits in new[] { n.ToString("D1"), n.ToString("D2"), n.ToString("D3"), n.ToString("D" + run.Length) }.Distinct())
                    {
                        yield return before + digits + after;
                    }
                }

                if (first)
                {
                    yield break;
                }
            }

            var bare = Regex.Replace(file, @"^(?:S\d+\s*)?(?:E|EP|Episode|Épisode)?\s*\d+\s*[-–.:_]?\s*", string.Empty, RegexOptions.IgnoreCase);
            if (bare != file && !bare.StartsWith('{') && !bare.StartsWith('.') && bare.Length > 0)
            {
                yield return bare;
            }
        }

        /// <summary>Videos and removed series named in Jellyfin's logs</summary>
        private (HashSet<string> Videos, HashSet<string> Series) LoggedPaths(CancellationToken cancellationToken)
        {
            var videos = new HashSet<string>(StringComparer.Ordinal);
            var series = new HashSet<string>(StringComparer.Ordinal);
            var roots = _library.GetVirtualFolders().SelectMany(f => f.Locations ?? Array.Empty<string>()).Select(l => l.TrimEnd('/', '\\') + Path.DirectorySeparatorChar).Distinct().ToList();
            foreach (var line in LogLines().Concat(_traces.Lists()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (RemovedSeries.Match(line) is { Success: true } removed)
                {
                    series.Add(removed.Groups[1].Value);
                }

                foreach (var root in roots)
                {
                    for (var at = line.IndexOf(root, StringComparison.Ordinal); at >= 0; at = line.IndexOf(root, at + root.Length, StringComparison.Ordinal))
                    {
                        if (Video.Match(line, at) is { Success: true } end)
                        {
                            videos.Add(line[at..(end.Index + end.Length)]);
                        }
                    }
                }
            }

            return (videos, series);
        }

        private IEnumerable<string> LogLines()
        {
            foreach (var file in Directory.Exists(_paths.LogDirectoryPath) ? Directory.EnumerateFiles(_paths.LogDirectoryPath, "*.log") : Enumerable.Empty<string>())
            {
                using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                while (reader.ReadLine() is { } line)
                {
                    yield return line;
                }
            }
        }

        private (Dictionary<string, LostState> Lost, HashSet<Guid> Touched, HashSet<DateTime> Dates) Read(Guid userId)
        {
            using var db = _database.CreateDbContext();
            var lost = db.UserData.AsNoTracking()
                .Where(u => u.UserId == userId && u.ItemId == SetAside)
                .Select(u => new { u.CustomDataKey, u.Played, u.PlayCount, u.LastPlayedDate, u.PlaybackPositionTicks, u.IsFavorite, u.RetentionDate })
                .ToList()
                .ToDictionary(u => u.CustomDataKey, u => new LostState(
                    new WatchState
                    {
                        Played = u.Played,
                        PlayCount = u.PlayCount,
                        At = u.LastPlayedDate.HasValue ? DateTime.SpecifyKind(u.LastPlayedDate.Value, DateTimeKind.Utc) : null,
                        Position = u.PlaybackPositionTicks,
                        Favorite = u.IsFavorite
                    },
                    u.RetentionDate ?? DateTime.MinValue));
            // an empty row without a date is something marked unwatched, which stays so; with one, a video only opened
            var touched = db.UserData.AsNoTracking()
                .Where(u => u.UserId == userId && u.ItemId != SetAside && (u.Played || u.PlaybackPositionTicks > 0 || u.IsFavorite || u.LastPlayedDate == null))
                .Select(u => u.ItemId).Distinct().ToHashSet();
            var dates = db.UserData.AsNoTracking()
                .Where(u => u.UserId == userId && u.ItemId != SetAside && u.LastPlayedDate != null)
                .Select(u => u.LastPlayedDate.Value).ToList().Select(d => DateTime.SpecifyKind(d, DateTimeKind.Utc)).ToHashSet();
            return (lost, touched, dates);
        }

        /// <summary>
        /// Which item gets which state, by the ids it has or had. Pure. Of several states, those set aside before the video was
        /// marked unwatched do not count.
        /// </summary>
        public static List<(Guid Id, WatchState State)> Match(IReadOnlyDictionary<Guid, IReadOnlyList<string>> ids, IReadOnlyDictionary<string, LostState> lost, IReadOnlySet<Guid> touched)
        {
            var found = new List<(Guid, WatchState)>();
            foreach (var (item, own) in ids.Where(i => !touched.Contains(i.Key)))
            {
                var sure = own.Where(lost.ContainsKey).Select(k => lost[k]).ToList();
                var emptied = sure.Where(l => l.State.IsEmpty && l.State.At == null).Select(l => l.SetAsideAt).DefaultIfEmpty(DateTime.MinValue).Max();
                var states = sure.Where(l => !l.State.IsEmpty && (emptied == DateTime.MinValue || l.SetAsideAt > emptied)).Select(l => l.State).ToList();
                if (states.Count > 0)
                {
                    found.Add((item, states.Aggregate(WatchMarks.Combine)));
                }
            }

            return found;
        }
    }
}
