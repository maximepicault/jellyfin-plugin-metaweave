using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Events.Users;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>One video watched by one user in one year, with all its year in review needs once the video is gone</summary>
    public class WatchRecord
    {
        public Guid Id { get; set; }

        public string Type { get; set; }

        public string Name { get; set; }

        public Guid? SeriesId { get; set; }

        public string SeriesName { get; set; }

        public int? Season { get; set; }

        public int? Number { get; set; }

        /// <summary>The last time it was played in that year, UTC</summary>
        public DateTime At { get; set; }

        public bool Played { get; set; }

        public int PlayCount { get; set; }

        /// <summary>The time watched: the whole length once finished</summary>
        public long Ticks { get; set; }

        public long Length { get; set; }

        public string[] Genres { get; set; } = Array.Empty<string>();

        public string[] Tags { get; set; } = Array.Empty<string>();

        public string[] People { get; set; } = Array.Empty<string>();

        public string[] Studios { get; set; } = Array.Empty<string>();
    }

    /// <summary>A user's year (watch-history/{user}/{year}.json)</summary>
    public class WatchYear
    {
        public List<WatchRecord> Items { get; set; } = new();

        /// <summary>Series whose every episode was watched, the last one that year</summary>
        public List<DiscoverShare> Finished { get; set; } = new();
    }

    /// <summary>
    /// Keeps what each user watched, year by year. Jellyfin has one date per item, the last one, and forgets deleted items:
    /// without this copy a past year would shrink each time something is watched again or deleted. Only reads Jellyfin
    /// (D005). Fed by <see cref="ScheduledTasks.WatchHistoryTask"/> and each time a year is opened. Log tag
    /// <c>📅 [WATCH HISTORY]</c>.
    /// </summary>
    public sealed class WatchHistoryService
    {
        public const string FolderName = "watch-history";

        private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

        private readonly LibraryIndexService _index;
        private readonly IUserManager _users;
        private readonly ILogger<WatchHistoryService> _logger;
        private readonly object _lock = new();

        public WatchHistoryService(LibraryIndexService index, IUserManager users, ILogger<WatchHistoryService> logger)
        {
            _index = index;
            _users = users;
            _logger = logger;
        }

        private static string FolderOf(Guid userId)
            => Path.Combine(Plugin.Instance?.DataFolderPath ?? throw new InvalidOperationException("The plugin has no data folder"), FolderName, userId.ToString("N"));

        public void UpdateAll(IProgress<double> progress, CancellationToken cancellationToken)
        {
            var users = _users.GetUsers().Select(u => u.Id).ToList();
            for (var i = 0; i < users.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Update(users[i], _index.Snapshot());
                progress?.Report(100.0 * (i + 1) / users.Count);
            }

            _logger.LogInformation("📅 [WATCH HISTORY] ✅ Up to date for {Count} user(s)", users.Count);
        }

        /// <summary>
        /// Brings a user's years up to date and returns them. When the files cannot be read or written, the answer is still
        /// what is known, and no file is replaced by less.
        /// </summary>
        public Dictionary<int, WatchYear> Update(Guid userId, IndexSnapshot snapshot)
        {
            var plays = _index.Plays(userId);
            lock (_lock)
            {
                var years = new Dictionary<int, WatchYear>();
                var before = new Dictionary<int, string>();
                try
                {
                    Load(userId, years, before);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(ex, "📅 [WATCH HISTORY] ❌ Cannot read the years of user {User}: nothing saved", userId);
                    WatchHistory.Merge(years, snapshot, plays, DateTime.Now.Year, TimeZoneInfo.Local);
                    return years;
                }

                WatchHistory.Merge(years, snapshot, plays, DateTime.Now.Year, TimeZoneInfo.Local);
                try
                {
                    Save(userId, years, before);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(ex, "📅 [WATCH HISTORY] ❌ Cannot save the years of user {User}", userId);
                }

                return years;
            }
        }

        private void Load(Guid userId, Dictionary<int, WatchYear> years, Dictionary<int, string> before)
        {
            var folder = FolderOf(userId);
            if (!Directory.Exists(folder))
            {
                return;
            }

            foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
            {
                if (!int.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out var year))
                {
                    continue;
                }

                var text = File.ReadAllText(path);
                try
                {
                    years[year] = JsonSerializer.Deserialize<WatchYear>(text) ?? new WatchYear();
                    before[year] = text;
                }
                catch (JsonException ex)
                {
                    // set aside, never overwritten: it may be repaired by hand
                    var aside = path + "." + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture) + ".bak";
                    File.Move(path, aside);
                    _logger.LogError(ex, "📅 [WATCH HISTORY] ❌ Unreadable year, set aside as {Path}", aside);
                }
            }
        }

        private static void Save(Guid userId, Dictionary<int, WatchYear> years, Dictionary<int, string> before)
        {
            var folder = FolderOf(userId);
            foreach (var (year, content) in years)
            {
                var known = before.TryGetValue(year, out var text);
                if (!known && content.Items.Count == 0)
                {
                    continue;
                }

                var now = JsonSerializer.Serialize(content, Options);
                if (now == text)
                {
                    continue;
                }

                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, year.ToString(CultureInfo.InvariantCulture) + ".json");
                File.WriteAllText(path + ".tmp", now);
                File.Move(path + ".tmp", path, true);
            }
        }

        /// <summary>A deleted account takes its history with it</summary>
        public void Forget(Guid userId)
        {
            lock (_lock)
            {
                var folder = FolderOf(userId);
                if (userId != Guid.Empty && Directory.Exists(folder))
                {
                    Directory.Delete(folder, true);
                    _logger.LogInformation("📅 [WATCH HISTORY] Years of the deleted user {User} removed", userId);
                }
            }
        }
    }

    /// <summary>Removes a deleted user's years and watched states</summary>
    public sealed class WatchHistoryUserDeleted : IEventConsumer<UserDeletedEventArgs>
    {
        private readonly WatchHistoryService _history;
        private readonly WatchMarksService _marks;
        private readonly WatchLinksService _links;
        private readonly ILogger<WatchHistoryUserDeleted> _logger;

        public WatchHistoryUserDeleted(WatchHistoryService history, WatchMarksService marks, WatchLinksService links, ILogger<WatchHistoryUserDeleted> logger)
        {
            _history = history;
            _marks = marks;
            _links = links;
            _logger = logger;
        }

        public Task OnEvent(UserDeletedEventArgs eventArgs)
        {
            try
            {
                _history.Forget(eventArgs.Argument.Id);
                _marks.Forget(eventArgs.Argument.Id);
                _links.Forget(eventArgs.Argument.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "📅 [WATCH HISTORY] ❌ Cannot remove the years of a deleted user");
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>How the kept years and what Jellyfin says now are put together. Pure.</summary>
    public static class WatchHistory
    {
        /// <summary>
        /// The current year follows Jellyfin (something marked unwatched goes away), except for videos that are gone. A past
        /// year only grows: with what was played after its last copy, or was never copied.
        /// </summary>
        public static void Merge(Dictionary<int, WatchYear> years, IndexSnapshot snapshot, IReadOnlyDictionary<Guid, PlayedItem> plays, int currentYear, TimeZoneInfo zone)
        {
            int YearOf(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).Year;
            WatchYear Open(int year) => years.TryGetValue(year, out var kept) ? kept : years[year] = new WatchYear();
            bool Gone(Guid id) => !snapshot.ById.TryGetValue(id, out var entry) || entry.IsVirtual;

            var live = snapshot.Entries.Where(e => !e.IsVirtual && LibraryDiscovery.IsPlayable(e))
                .Where(e => plays.TryGetValue(e.Id, out var play) && play.LastPlayedUtc.HasValue)
                .Select(e => Record(e, plays[e.Id], snapshot.ById)).ToList();

            foreach (var group in live.GroupBy(r => YearOf(r.At)))
            {
                var year = Open(group.Key);
                var known = year.Items.ToDictionary(r => r.Id);
                var gone = year.Items.Where(r => Gone(r.Id)).ToList();
                foreach (var now in group)
                {
                    if (!known.TryGetValue(now.Id, out var kept))
                    {
                        // a renamed or moved file is a new item with the same history: it replaces the one that is gone
                        kept = gone.Find(r => r.Type == now.Type && r.At == now.At)
                            ?? gone.Find(r => r.Type == now.Type && !string.IsNullOrEmpty(r.Name) && r.Name == now.Name && r.SeriesName == now.SeriesName && r.Season == now.Season && r.Number == now.Number);
                        gone.Remove(kept);
                    }

                    if (kept == null)
                    {
                        year.Items.Add(now);
                    }
                    else if (group.Key >= currentYear || now.At > kept.At)
                    {
                        // started again but not finished: it was still watched whole that year
                        if (kept.Played && !now.Played)
                        {
                            now.Played = true;
                            now.Ticks = Math.Max(kept.Ticks, now.Ticks);
                        }

                        year.Items[year.Items.IndexOf(kept)] = now;
                    }
                    else
                    {
                        kept.Id = now.Id;
                        kept.SeriesId = now.SeriesId;
                    }
                }
            }

            if (years.TryGetValue(currentYear, out var current))
            {
                var still = live.Where(r => YearOf(r.At) >= currentYear).Select(r => r.Id).ToHashSet();
                current.Items.RemoveAll(r => !Gone(r.Id) && !still.Contains(r.Id));
            }

            var last = live.Where(r => r.SeriesId.HasValue).GroupBy(r => r.SeriesId.Value).ToDictionary(g => g.Key, g => YearOf(g.Max(r => r.At)));
            var finished = snapshot.Entries.Where(e => e.Type == "Episode" && !e.IsVirtual && e.SeriesId.HasValue).GroupBy(e => e.SeriesId.Value)
                .Where(g => last.ContainsKey(g.Key) && g.Count() > 1 && g.All(e => plays.TryGetValue(e.Id, out var p) && p.Played))
                .Select(g => (Year: last[g.Key], Share: new DiscoverShare { Id = g.Key, Name = g.First().SeriesName, Count = g.Count(), Ticks = g.Sum(e => e.Ticks) }))
                // finished before, one episode seen again since: not finished a second time
                .Where(f => !years.Any(y => y.Key < f.Year && y.Value.Finished.Any(s => s.Id == f.Share.Id && s.Count >= f.Share.Count)))
                .ToLookup(f => f.Year, f => f.Share);
            foreach (var (number, year) in years)
            {
                var now = finished[number].ToList();
                year.Finished = now
                    .Concat(year.Finished.Where(s => !now.Any(n => n.Id == s.Id) && (Gone(s.Id ?? Guid.Empty) ? !now.Any(n => n.Name == s.Name) : number < currentYear)))
                    .OrderByDescending(s => s.Ticks).ThenBy(s => s.Name, StringComparer.Ordinal).ToList();
            }

            // the same content is always written the same way
            foreach (var year in years.Values)
            {
                year.Items = year.Items.OrderBy(r => r.At).ThenBy(r => r.Id).ToList();
            }
        }

        private static WatchRecord Record(IndexEntry e, PlayedItem play, IReadOnlyDictionary<Guid, IndexEntry> byId)
        {
            // an episode without genres, tags... counts under its series'
            var series = e.SeriesId.HasValue && byId.TryGetValue(e.SeriesId.Value, out var found) ? found : null;
            string[] Own(Func<IndexEntry, string[]> read) => (read(e).Length == 0 && series != null ? read(series) : read(e)) ?? Array.Empty<string>();
            return new WatchRecord
            {
                Id = e.Id,
                Type = e.Type,
                Name = e.Name,
                SeriesId = e.SeriesId,
                SeriesName = e.SeriesName,
                Season = e.SeasonNumber,
                Number = e.Number,
                At = DateTime.SpecifyKind(play.LastPlayedUtc.Value, DateTimeKind.Utc),
                Played = play.Played,
                PlayCount = play.PlayCount,
                Ticks = play.Played ? e.Ticks : Math.Min(play.PositionTicks, e.Ticks > 0 ? e.Ticks : long.MaxValue),
                Length = e.Ticks,
                Genres = Own(x => x.Genres),
                Tags = Own(x => x.Tags),
                People = Own(x => x.People),
                Studios = Own(x => x.Studios)
            };
        }
    }
}
