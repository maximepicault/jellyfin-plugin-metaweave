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

    /// <summary>A video of the library, as the repair sees it</summary>
    public sealed record RepairTarget(Guid Id, IReadOnlyList<string> Keys, Guid SeriesId, int? Season, int? Number);

    /// <summary>
    /// Gives back the watched states lost before <see cref="WatchMarksService"/> kept them. Jellyfin sets the states of a removed
    /// item aside, under its data keys (series id + season + episode number…), and looks at them once, when an item is added:
    /// often before it has its numbers. Here the same keys are compared again, now that the items are complete. The id of a
    /// series comes from its path: one whose folder was renamed is found by its former id, read in Jellyfin's log or computed
    /// from its likely former names (the id is right or it is not: no guess). Only adds, to items their user never touched; reads the database, writes through <see cref="IUserDataManager"/> (D005).
    /// Log tag <c>🩹 [WATCH REPAIR]</c>.
    /// </summary>
    public sealed class WatchRepairService
    {
        private static readonly Regex Removed = new(@"Removing item, Type: ""?Series""?, Name: .*, Path: ""?(.+?)""?, Id: ""?([0-9a-f\-]{36})", RegexOptions.Compiled);

        /// <summary>The item under which Jellyfin keeps the states of removed ones</summary>
        private static readonly Guid SetAside = new("00000000-0000-0000-0000-000000000001");

        private readonly IDbContextFactory<JellyfinDbContext> _database;
        private readonly ILibraryManager _library;
        private readonly IApplicationPaths _paths;
        private readonly IUserManager _users;
        private readonly IUserDataManager _userData;
        private readonly IActivityManager _activity;
        private readonly WatchMarksService _marks;
        private readonly ILogger<WatchRepairService> _logger;

        public WatchRepairService(IDbContextFactory<JellyfinDbContext> database, ILibraryManager library, IApplicationPaths paths, IUserManager users, IUserDataManager userData, IActivityManager activity, WatchMarksService marks, ILogger<WatchRepairService> logger)
        {
            _database = database;
            _library = library;
            _paths = paths;
            _users = users;
            _userData = userData;
            _activity = activity;
            _marks = marks;
            _logger = logger;
        }

        public async Task RunAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            var items = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Episode, BaseItemKind.Movie }, IsVirtualItem = false, Recursive = true })
                .Where(i => !string.IsNullOrEmpty(i.Path)).GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
            var users = _users.GetUsers().ToList();
            var orphans = OrphanSeries();
            var former = FormerIds(orphans);
            var targets = items.Values.Select(i =>
            {
                var series = (i as Episode)?.SeriesId ?? Guid.Empty;
                var keys = i.GetUserDataKeys().ToList();
                var own = series.ToString();
                keys.AddRange(keys.Where(k => k.Length > own.Length && k.StartsWith(own, StringComparison.OrdinalIgnoreCase)).ToList()
                    .SelectMany(k => former[series].Select(old => old + k[own.Length..])));
                return new RepairTarget(i.Id, keys, series, i.ParentIndexNumber, i.IndexNumber);
            }).ToList();
            var known = former.SelectMany(g => g).ToHashSet();
            _logger.LogInformation("🩹 [WATCH REPAIR] {Known} former series found again, {Unknown} not (deleted, or renamed long ago)", known.Count, orphans.Count(o => !known.Contains(o)));
            for (var n = 0; n < users.Count; n++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var user = users[n];
                var (lost, touched) = Read(user.Id);
                touched.UnionWith(_marks.Emptied(user.Id));
                var (found, uncertain) = Match(targets, lost, touched);
                var given = 0;
                foreach (var (id, state) in found)
                {
                    var item = items[id];
                    var data = _userData.GetUserData(user, item);
                    if (data == null || data.Played || data.PlaybackPositionTicks > 0 || data.IsFavorite)
                    {
                        continue;
                    }

                    data.Played = state.Played;
                    data.PlayCount = state.PlayCount;
                    data.LastPlayedDate = state.At;
                    data.PlaybackPositionTicks = state.Position;
                    data.IsFavorite = state.Favorite;
                    _userData.SaveUserData(user, item, data, UserDataSaveReason.Import, cancellationToken);
                    given++;
                    _logger.LogInformation("🩹 [WATCH REPAIR] {Path}: watched state of {At:u} given back to user {User}", item.Path, state.At, user.Id);
                }

                _logger.LogInformation("🩹 [WATCH REPAIR] ✅ User {User}: {Given} given back, {Uncertain} left alone (more than one possible episode)", user.Id, given, uncertain);
                if (given > 0 || uncertain > 0)
                {
                    // the administrator reads the result in Jellyfin's activity list
                    await _activity.CreateAsync(new ActivityLog($"« Vu » retrouvés pour {user.Username} : {given}", "CustomMetadataWatchRepair", user.Id)
                    {
                        ShortOverview = uncertain > 0 ? $"{uncertain} vidéo(s) laissée(s) de côté : l'ancien « vu » pouvait venir de plusieurs épisodes." : null
                    });
                }

                progress?.Report(100.0 * (n + 1) / users.Count);
            }
        }

        /// <summary>Series ids of the states set aside that no series of the library has any more</summary>
        private HashSet<Guid> OrphanSeries()
        {
            using var db = _database.CreateDbContext();
            var ids = db.UserData.AsNoTracking().Where(u => u.ItemId == SetAside && u.CustomDataKey.Length > 36).Select(u => u.CustomDataKey.Substring(0, 36)).Distinct().ToList()
                .Select(k => Guid.TryParseExact(k, "D", out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToHashSet();
            ids.RemoveWhere(id => _library.GetItemById(id) != null);
            return ids;
        }

        /// <summary>Series of the library → the ids it had under other folder names</summary>
        private ILookup<Guid, Guid> FormerIds(HashSet<Guid> orphans)
        {
            var found = new Dictionary<Guid, Guid>();
            if (orphans.Count > 0)
            {
                var series = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Series }, IsVirtualItem = false, Recursive = true }).Where(s => !string.IsNullOrEmpty(s.Path)).ToList();
                foreach (var one in series)
                {
                    foreach (var name in FormerNames(TagParser.GetOwnName(one.Path), one.Name, one.OriginalTitle, one.ProductionYear))
                    {
                        var id = _library.GetNewItemId(Path.Combine(Path.GetDirectoryName(one.Path) ?? string.Empty, name), typeof(Series));
                        if (orphans.Contains(id))
                        {
                            found[id] = one.Id;
                        }
                    }
                }

                // a former path with the same tag, the closest one when several folders have it
                var prefixes = WatchMarksService.Prefixes();
                var byKey = series.Select(s => (s.Id, s.Path, Key: WatchMarks.KeyOf(typeof(Series).FullName, s.Path, prefixes))).Where(s => s.Key != null).ToLookup(s => s.Key);
                foreach (var (path, id) in RemovedSeries().Where(r => orphans.Contains(r.Id) && !found.ContainsKey(r.Id)))
                {
                    var same = byKey[WatchMarks.KeyOf(typeof(Series).FullName, path, prefixes) ?? string.Empty].ToList();
                    if (same.Count > 0)
                    {
                        found[id] = same.MaxBy(s => WatchMarks.Likeness(s.Path, path)).Id;
                    }
                }
            }

            return found.ToLookup(f => f.Value, f => f.Key);
        }

        /// <summary>What the folder may have been called: without its tags, by its title, with the year. Pure.</summary>
        public static IEnumerable<string> FormerNames(string folder, string title, string original, int? year)
        {
            var bare = new[] { TagParser.Strip(folder), title, original }.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct().ToList();
            var tags = string.Concat(TagParser.ExtractAll(folder).Select(t => " {" + t + "}"));
            return bare.SelectMany(n => year.HasValue ? new[] { n, $"{n} ({year})" } : new[] { n })
                .SelectMany(n => new[] { n, n + tags }).Where(n => n != folder && n.IndexOfAny(new[] { '/', '\\' }) < 0).Distinct();
        }

        /// <summary>Series Jellyfin said it removed, in the logs it still has</summary>
        private IEnumerable<(string Path, Guid Id)> RemovedSeries()
        {
            foreach (var file in Directory.Exists(_paths.LogDirectoryPath) ? Directory.EnumerateFiles(_paths.LogDirectoryPath, "log_*.log") : Enumerable.Empty<string>())
            {
                using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                while (reader.ReadLine() is { } line)
                {
                    var match = line.Contains("Removing item, Type: ", StringComparison.Ordinal) ? Removed.Match(line) : System.Text.RegularExpressions.Match.Empty;
                    if (match.Success && Guid.TryParse(match.Groups[2].Value, out var id))
                    {
                        yield return (match.Groups[1].Value, id);
                    }
                }
            }
        }

        private (Dictionary<string, LostState> Lost, HashSet<Guid> Touched) Read(Guid userId)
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
            // any row counts, an empty one too: something marked unwatched stays so
            var touched = db.UserData.AsNoTracking().Where(u => u.UserId == userId && u.ItemId != SetAside).Select(u => u.ItemId).Distinct().ToHashSet();
            return (lost, touched);
        }

        /// <summary>
        /// Which item gets which state, and how many are left alone because the state may be another episode's. Pure. A key counts
        /// when a single item of the library has it. Without a season number Jellyfin's key says season 1: a season 1 key is
        /// trusted only if no other season of the series has an episode of that number. Of several states, those set aside before
        /// the video was marked unwatched do not count.
        /// </summary>
        public static (List<(Guid Id, WatchState State)> Found, int Uncertain) Match(IReadOnlyList<RepairTarget> targets, IReadOnlyDictionary<string, LostState> lost, IReadOnlySet<Guid> touched)
        {
            var owners = targets.SelectMany(t => t.Keys.Distinct().Select(k => (Key: k, t.Id))).ToLookup(x => x.Key, x => x.Id);
            var numbers = targets.Where(t => t.SeriesId != Guid.Empty && t.Number.HasValue).ToLookup(t => (t.SeriesId, t.Number.Value), t => t.Season);
            var found = new List<(Guid, WatchState)>();
            var uncertain = 0;
            foreach (var target in targets.Where(t => !touched.Contains(t.Id)))
            {
                var own = target.Id.ToString();
                var hits = target.Keys.Distinct().Where(lost.ContainsKey).ToList();
                if (hits.Count == 0)
                {
                    continue;
                }

                // its own id: the very same path, no doubt possible
                var maybeOther = (target.Season ?? 1) == 1 && target.Number.HasValue && target.SeriesId != Guid.Empty
                    && numbers[(target.SeriesId, target.Number.Value)].Any(s => s != target.Season);
                var sure = hits.Where(k => string.Equals(k, own, StringComparison.OrdinalIgnoreCase) || (!maybeOther && owners[k].Count() == 1)).ToList();
                if (sure.Count == 0)
                {
                    uncertain += hits.Exists(k => !lost[k].State.IsEmpty) ? 1 : 0;
                    continue;
                }

                var emptied = sure.Where(k => lost[k].State.IsEmpty).Select(k => lost[k].SetAsideAt).DefaultIfEmpty(DateTime.MinValue).Max();
                var states = sure.Select(k => lost[k]).Where(l => !l.State.IsEmpty && (emptied == DateTime.MinValue || l.SetAsideAt > emptied)).Select(l => l.State).ToList();
                if (states.Count > 0)
                {
                    found.Add((target.Id, states.Aggregate(WatchMarks.Combine)));
                }
            }

            return (found, uncertain);
        }
    }
}
