using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>Why an item is in an answer: the kind of match (name, series, tags, genres, people, studios, overview) and its words</summary>
    public class DiscoverReason
    {
        public string Kind { get; set; }

        public string Text { get; set; }
    }

    public class DiscoverRow
    {
        public Guid Id { get; set; }

        public List<DiscoverReason> Reasons { get; set; } = new();

        /// <summary>Time left to watch, for the « how long do you have » row</summary>
        public long LeftTicks { get; set; }
    }

    public class DiscoverGroup
    {
        public int Total { get; set; }

        public List<DiscoverRow> Rows { get; set; } = new();
    }

    /// <summary>A name with what it adds up to</summary>
    public class DiscoverShare
    {
        public string Name { get; set; }

        /// <summary>A genre of the year: the series or film watched the longest in it, for a picture</summary>
        public Guid? From { get; set; }

        /// <summary>The genre's or the series' item, when it has one</summary>
        public Guid? Id { get; set; }

        public int Count { get; set; }

        public long Ticks { get; set; }
    }

    public class DiscoverYear
    {
        public int Year { get; set; }

        /// <summary>The years something was played in, newest first</summary>
        public List<int> Years { get; set; } = new();

        public long Ticks { get; set; }

        public int Items { get; set; }

        public int Episodes { get; set; }

        public int Movies { get; set; }

        public int Series { get; set; }

        /// <summary>Series whose every episode is watched, the last one this year</summary>
        public List<DiscoverShare> Finished { get; set; } = new();

        public long PreviousTicks { get; set; }

        public int ActiveDays { get; set; }

        public int LongestStreak { get; set; }

        public string BestDay { get; set; }

        public long BestDayTicks { get; set; }

        public int BestDayItems { get; set; }

        public long[] MonthTicks { get; set; } = new long[12];

        public int[] MonthItems { get; set; } = new int[12];

        /// <summary>The series or film watched the longest each month, null for an empty month</summary>
        public DiscoverShare[] MonthTop { get; set; } = new DiscoverShare[12];

        /// <summary>What to show pictures of: the series and films, then episodes when they are few. Only what still exists.</summary>
        public List<Guid> Wall { get; set; } = new();

        /// <summary>Items per weekday (Monday first) and hour of the day: 7 × 24</summary>
        public int[] Hours { get; set; } = new int[7 * 24];

        public List<DiscoverShare> Genres { get; set; }

        public List<DiscoverShare> Tags { get; set; }

        public List<DiscoverShare> People { get; set; }

        public List<DiscoverShare> Studios { get; set; }

        public List<DiscoverShare> TopSeries { get; set; }

        public List<DiscoverShare> Replayed { get; set; }

        public DiscoverShare First { get; set; }

        public DiscoverShare Last { get; set; }

        public DiscoverShare Longest { get; set; }
    }

    /// <summary>
    /// The answers behind the theme's home, search, « Dans le même esprit » and year screens, over the items a user may see
    /// (<see cref="LibraryIndexService"/>'s snapshot). Pure: reads nothing by itself.
    /// </summary>
    public sealed class LibraryDiscovery
    {
        public const int MaxRows = 120;

        /// <summary>Pictures behind the year's hours: three rows of nine</summary>
        private const int WallSize = 27;

        // lower case, without accents, one character for one: places in the text stay the same
        private static readonly char[] Folded = Enumerable.Range(0, char.MaxValue + 1).Select(i => Fold((char)i)).ToArray();

        private readonly List<IndexEntry> _entries;
        private readonly IReadOnlyDictionary<Guid, IndexEntry> _byId;

        public LibraryDiscovery(IEnumerable<IndexEntry> visible, IReadOnlyDictionary<Guid, IndexEntry> byId)
        {
            _entries = visible.Where(e => !e.IsVirtual).ToList();
            _byId = byId;
        }

        private static char Fold(char c)
        {
            // a typed ' finds the typographic one
            if (c == '’')
            {
                return '\'';
            }

            // Normalize refuses what is not a character by itself
            if (c < 128 || char.IsSurrogate(c) || char.GetUnicodeCategory(c) == UnicodeCategory.OtherNotAssigned)
            {
                return char.ToLowerInvariant(c);
            }

            return char.ToLowerInvariant(c).ToString().Normalize(NormalizationForm.FormD)[0];
        }

        public static string Plain(string value) => value == null ? string.Empty : string.Create(value.Length, value, (span, text) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = Folded[text[i]];
            }
        });

        /// <summary>Where an already folded word starts in a text, or -1</summary>
        private static int Find(string text, string word)
        {
            if (string.IsNullOrEmpty(text) || word.Length > text.Length)
            {
                return -1;
            }

            var first = word[0];
            for (var i = 0; i <= text.Length - word.Length; i++)
            {
                if (Folded[text[i]] != first)
                {
                    continue;
                }

                var k = 1;
                while (k < word.Length && Folded[text[i + k]] == word[k])
                {
                    k++;
                }

                if (k == word.Length)
                {
                    return i;
                }
            }

            return -1;
        }

        private static bool StartsWord(string text, int at) => at == 0 || (at > 0 && !char.IsLetterOrDigit(text[at - 1]));

        public static string[] Words(string query) => Plain(query).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(8).ToArray();

        internal static bool IsPlayable(IndexEntry e) => e.Type is "Episode" or "Movie" or "Video";

        // ---------- search ----------

        /// <summary>
        /// The items where every word is found somewhere (title, series, genres, tags, cast, studios, synopsis), by type, the
        /// best first, each with the reason it is there.
        /// </summary>
        public Dictionary<string, DiscoverGroup> Search(string[] words, string type, int limit)
        {
            var found = new List<(IndexEntry Entry, double Score, List<DiscoverReason> Reasons)>();
            foreach (var e in _entries)
            {
                double score = 0;
                var reasons = new List<DiscoverReason>();
                foreach (var word in words)
                {
                    var (points, reason) = Match(e, word);
                    if (points <= 0)
                    {
                        score = 0;
                        break;
                    }

                    score += points;
                    if (!reasons.Any(r => r.Kind == reason.Kind && r.Text == reason.Text))
                    {
                        reasons.Add(reason);
                    }
                }

                if (score > 0)
                {
                    found.Add((e, score, reasons));
                }
            }

            return found.GroupBy(f => f.Entry.Type).ToDictionary(g => g.Key, g => new DiscoverGroup
            {
                Total = g.Count(),
                Rows = type.Length > 0 && g.Key != type
                    ? new List<DiscoverRow>()
                    : g.OrderByDescending(f => f.Score).ThenByDescending(f => f.Entry.Premiere ?? DateTime.MinValue).ThenBy(f => f.Entry.SortName, StringComparer.OrdinalIgnoreCase)
                        .Take(limit).Select(f => new DiscoverRow { Id = f.Entry.Id, Reasons = f.Reasons }).ToList()
            });
        }

        private static (double Points, DiscoverReason Reason) Match(IndexEntry e, string word)
        {
            var at = Find(e.Name, word);
            if (at >= 0)
            {
                return (at == 0 ? 100 : StartsWord(e.Name, at) ? 80 : 40, new DiscoverReason { Kind = "name" });
            }

            foreach (var (kind, points, values) in new[] { ("people", 60.0, e.People), ("tags", 50.0, e.Tags), ("genres", 45.0, e.Genres), ("studios", 30.0, e.Studios) })
            {
                foreach (var value in values)
                {
                    at = Find(value, word);
                    if (at >= 0 && StartsWord(value, at))
                    {
                        return (points, new DiscoverReason { Kind = kind, Text = value });
                    }
                }
            }

            // the series is shown under each episode already: a match there comes after the episode's own
            if (Find(e.SeriesName, word) >= 0)
            {
                return (25, new DiscoverReason { Kind = "series", Text = e.SeriesName });
            }

            if (Find(e.SeasonName, word) >= 0)
            {
                return (22, new DiscoverReason { Kind = "season", Text = e.SeasonName });
            }

            at = Find(e.Overview, word);
            // in a long text, only from the start of a word: « art » is not in « partir »
            while (at > 0 && !StartsWord(e.Overview, at))
            {
                var next = Find(e.Overview.Substring(at + 1), word);
                at = next < 0 ? -1 : at + 1 + next;
            }

            return at < 0 ? (0, null) : (15, new DiscoverReason { Kind = "overview", Text = Excerpt(e.Overview, at, word.Length) });
        }

        private static string Excerpt(string text, int at, int length)
        {
            var from = Math.Max(0, at - 38);
            while (from > 0 && from < at && !char.IsWhiteSpace(text[from - 1]))
            {
                from++;
            }

            var to = Math.Min(text.Length, at + length + 38);
            while (to < text.Length && to > at + length && !char.IsWhiteSpace(text[to]))
            {
                to--;
            }

            return (from > 0 ? "… " : string.Empty) + text.Substring(from, to - from).ReplaceLineEndings(" ").Trim() + (to < text.Length ? " …" : string.Empty);
        }

        /// <summary>The genres, tags or people whose name holds every word, the most used first</summary>
        public (int Total, List<DiscoverShare> Values) Names(Func<IndexEntry, string[]> read, string[] words, int limit)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in _entries.Where(e => e.Type != "Season").SelectMany(read))
            {
                counts[value] = counts.GetValueOrDefault(value) + 1;
            }

            var all = counts.Where(c => words.All(w => { var at = Find(c.Key, w); return at >= 0 && StartsWord(c.Key, at); }))
                .OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.OrdinalIgnoreCase).ToList();
            return (all.Count, all.Take(limit).Select(c => new DiscoverShare { Name = c.Key, Count = c.Value }).ToList());
        }

        // ---------- how long do you have ----------

        /// <summary>
        /// What can be finished in this time: first what is under way, then the next episode of each series, then the rest.
        /// The longest first within each, to use the time well.
        /// </summary>
        public DiscoverGroup Fitting(long ticks, IReadOnlyDictionary<Guid, PlayedItem> plays, int limit)
        {
            var next = _entries.Where(e => e.Type == "Episode" && e.SeriesId.HasValue && !(plays.TryGetValue(e.Id, out var p) && p.Played))
                .GroupBy(e => e.SeriesId.Value)
                .Select(g => g.OrderBy(e => e.SeasonOrder).ThenBy(e => e.Number ?? int.MaxValue).ThenBy(e => e.Premiere ?? DateTime.MaxValue).First().Id)
                .ToHashSet();
            var fitting = new List<(IndexEntry Entry, int Rank, long Left)>();
            foreach (var e in _entries.Where(e => IsPlayable(e) && e.Ticks > 0))
            {
                plays.TryGetValue(e.Id, out var play);
                var under = play != null && play.PositionTicks > 0 && play.PositionTicks < e.Ticks;
                if (play != null && play.Played && !under)
                {
                    continue;
                }

                var left = under ? e.Ticks - play.PositionTicks : e.Ticks;
                if (left <= ticks)
                {
                    fitting.Add((e, under ? 0 : next.Contains(e.Id) ? 1 : 2, left));
                }
            }

            return new DiscoverGroup
            {
                Total = fitting.Count,
                Rows = fitting.OrderBy(f => f.Rank).ThenByDescending(f => f.Left).ThenBy(f => f.Entry.SortName, StringComparer.OrdinalIgnoreCase)
                    .Take(limit).Select(f => new DiscoverRow { Id = f.Entry.Id, LeftTicks = f.Left }).ToList()
            };
        }

        // ---------- in the same spirit ----------

        /// <summary>
        /// Items of the same type sharing the most telling tags, people and genres: a word few items carry counts more than a
        /// common one. Each comes with what it shares; nothing in common, no suggestion.
        /// </summary>
        public DiscoverGroup Similar(IndexEntry item, IReadOnlyDictionary<Guid, PlayedItem> plays, int limit)
        {
            var pool = _entries.Where(e => e.Type == item.Type).ToList();
            var uses = new Dictionary<(string Kind, string Name), int>();
            foreach (var term in pool.SelectMany(e => Terms(e).Select(t => t.Key)))
            {
                uses[term] = uses.GetValueOrDefault(term) + 1;
            }

            double Weight((string Kind, string Name) term) =>
                Math.Log((pool.Count + 1.0) / uses.GetValueOrDefault(term, 1)) * (term.Kind == "genres" ? .5 : term.Kind == "people" ? .8 : 1);

            // a word most items carry says nothing (kept in a very small library, where every word is common)
            var mine = Terms(item).Select(t => t.Key).Where(t => uses.GetValueOrDefault(t) > 0 && (pool.Count < 20 || uses[t] < pool.Count * .4)).ToDictionary(t => t, Weight);
            if (mine.Count == 0)
            {
                return new DiscoverGroup();
            }

            var scored = new List<(IndexEntry Entry, double Score, List<DiscoverReason> Reasons)>();
            foreach (var e in pool)
            {
                // the episode before and the one after are already on the page
                if (e.Id == item.Id || (e.SeasonId.HasValue && e.SeasonId == item.SeasonId && e.Number.HasValue && item.Number.HasValue && Math.Abs(e.Number.Value - item.Number.Value) <= 1))
                {
                    continue;
                }

                var shared = Terms(e).Where(t => mine.ContainsKey(t.Key)).OrderByDescending(t => mine[t.Key]).ToList();
                if (shared.Count == 0 || shared.All(t => t.Key.Kind == "genres" && pool.Count >= 20))
                {
                    continue;
                }

                var score = shared.Sum(t => mine[t.Key]);
                score *= e.SeriesId.HasValue && e.SeriesId == item.SeriesId ? .7 : 1;
                score *= plays.TryGetValue(e.Id, out var play) && play.Played ? .6 : 1;
                scored.Add((e, score, shared.Take(3).Select(t => new DiscoverReason { Kind = t.Key.Kind, Text = t.Text }).ToList()));
            }

            var perSeries = new Dictionary<Guid, int>();
            var rows = new List<DiscoverRow>();
            foreach (var (entry, _, reasons) in scored.OrderByDescending(s => s.Score).ThenByDescending(s => s.Entry.Premiere ?? DateTime.MinValue))
            {
                if (entry.SeriesId.HasValue)
                {
                    var had = perSeries.GetValueOrDefault(entry.SeriesId.Value);
                    if (had >= 4)
                    {
                        continue;
                    }

                    perSeries[entry.SeriesId.Value] = had + 1;
                }

                rows.Add(new DiscoverRow { Id = entry.Id, Reasons = reasons });
                if (rows.Count == limit)
                {
                    break;
                }
            }

            return new DiscoverGroup { Total = scored.Count, Rows = rows };
        }

        // an episode without tags of its own is described by its series
        private IEnumerable<((string Kind, string Name) Key, string Text)> Terms(IndexEntry e)
        {
            var tags = e.Tags;
            var genres = e.Genres;
            if (e.SeriesId.HasValue && _byId.TryGetValue(e.SeriesId.Value, out var series))
            {
                tags = tags.Length > 0 ? tags : series.Tags;
                genres = genres.Length > 0 ? genres : series.Genres;
            }

            var named = genres.Select(Plain).ToHashSet();
            return genres.Select(g => (Key: ("genres", Plain(g)), g))
                .Concat(tags.Where(t => !named.Contains(Plain(t))).Select(t => (Key: ("tags", Plain(t)), t)))
                .Concat(e.People.Select(p => (Key: ("people", Plain(p)), p)))
                .DistinctBy(t => t.Key);
        }

        // ---------- the year ----------

        /// <summary>
        /// What was watched in a year, from the copies <see cref="WatchHistoryService"/> keeps. A video counts once in a year,
        /// whatever its number of plays. What still exists but may not be seen any more is left out; what is gone stays.
        /// </summary>
        public DiscoverYear Year(int year, TimeZoneInfo zone, IReadOnlyDictionary<int, WatchYear> kept)
        {
            // Jellyfin lists a series spread over several folders once: the other ones are seen through their episodes
            var visible = _entries.Select(e => e.Id).Concat(_entries.Where(e => e.SeriesId.HasValue).Select(e => e.SeriesId.Value)).ToHashSet();
            bool Shown(Guid? id) => id.HasValue && (visible.Contains(id.Value) || !_byId.TryGetValue(id.Value, out var entry) || entry.IsVirtual);

            // the copies are cut at the server's midnight, the answer at the browser's: an item may be twice in a year around it
            var seen = kept.Values.SelectMany(y => y.Items).Where(r => _byId.ContainsKey(r.Id) ? Shown(r.Id) : r.SeriesId == null || Shown(r.SeriesId))
                .Select(r => (Entry: r, At: TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r.At, DateTimeKind.Utc), zone), r.Ticks))
                .GroupBy(s => (s.Entry.Id, s.At.Year)).Select(g => g.MaxBy(s => s.At)).ToList();

            var result = new DiscoverYear
            {
                Year = year,
                Years = seen.Select(s => s.At.Year).Append(year).Distinct().OrderByDescending(y => y).ToList(),
                PreviousTicks = seen.Where(s => s.At.Year == year - 1).Sum(s => s.Ticks)
            };
            var mine = seen.Where(s => s.At.Year == year).OrderBy(s => s.At).ToList();
            result.Ticks = mine.Sum(s => s.Ticks);
            result.Items = mine.Count;
            result.Episodes = mine.Count(s => s.Entry.Type == "Episode");
            result.Movies = mine.Count(s => s.Entry.Type == "Movie");
            result.Series = mine.Where(s => s.Entry.SeriesId.HasValue).Select(s => s.Entry.SeriesId.Value).Distinct().Count();

            foreach (var s in mine)
            {
                result.MonthTicks[s.At.Month - 1] += s.Ticks;
                result.MonthItems[s.At.Month - 1]++;
                result.Hours[((((int)s.At.DayOfWeek + 6) % 7) * 24) + s.At.Hour]++;
            }

            var days = mine.GroupBy(s => s.At.Date).OrderBy(d => d.Key).ToList();
            result.ActiveDays = days.Count;
            var run = 0;
            for (var i = 0; i < days.Count; i++)
            {
                run = i > 0 && days[i].Key == days[i - 1].Key.AddDays(1) ? run + 1 : 1;
                result.LongestStreak = Math.Max(result.LongestStreak, run);
            }

            var best = days.OrderByDescending(d => d.Sum(s => s.Ticks)).FirstOrDefault();
            if (best != null)
            {
                result.BestDay = best.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                result.BestDayTicks = best.Sum(s => s.Ticks);
                result.BestDayItems = best.Count();
            }

            List<DiscoverShare> Shares(Func<WatchRecord, string[]> read, int limit, HashSet<string> without = null) => mine
                .SelectMany(s => read(s.Entry).Select(v => (Name: v, s.Ticks)))
                .Where(v => without == null || !without.Contains(Plain(v.Name)))
                .GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => new DiscoverShare { Name = g.Key, Count = g.Count(), Ticks = g.Sum(v => v.Ticks) })
                .OrderByDescending(v => v.Ticks).ThenByDescending(v => v.Count).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .Take(limit).ToList();

            // a series, or a video on its own
            static Guid Work(WatchRecord r) => r.SeriesId ?? r.Id;
            List<DiscoverShare> Works(IEnumerable<WatchRecord> of) => of.GroupBy(Work)
                .Select(g => new DiscoverShare { Id = g.Key, Name = g.First().SeriesId.HasValue ? g.First().SeriesName : g.First().Name, Count = g.Count(), Ticks = g.Sum(r => r.Ticks) })
                .OrderByDescending(w => w.Ticks).ThenByDescending(w => w.Count).ThenBy(w => w.Id).ToList();

            result.Genres = Shares(e => e.Genres, 8);
            foreach (var genre in result.Genres)
            {
                genre.From = Works(mine.Select(s => s.Entry).Where(r => r.Genres.Contains(genre.Name, StringComparer.OrdinalIgnoreCase))).Select(w => w.Id).FirstOrDefault(id => _byId.ContainsKey(id.Value));
            }

            foreach (var month in mine.GroupBy(s => s.At.Month))
            {
                result.MonthTop[month.Key - 1] = Works(month.Select(s => s.Entry))[0];
            }

            result.Wall = Works(mine.Select(s => s.Entry)).Select(w => w.Id.Value).Where(_byId.ContainsKey).Take(WallSize).ToList();
            // too few series: their episodes complete the wall, one of each series in turn
            result.Wall.AddRange(mine.Select(s => s.Entry).Where(r => r.SeriesId.HasValue && _byId.TryGetValue(r.Id, out var e) && e.HasThumb)
                .GroupBy(Work).SelectMany(g => g.OrderByDescending(r => r.Ticks).ThenBy(r => r.Id).Select((r, rank) => (r.Id, rank)))
                .OrderBy(r => r.rank).Select(r => r.Id).Take(WallSize - result.Wall.Count));
            result.Tags = Shares(e => e.Tags, 12, _entries.SelectMany(e => e.Genres).Concat(mine.SelectMany(s => s.Entry.Genres)).Select(Plain).ToHashSet());
            result.People = Shares(e => e.People, 8);
            result.Studios = Shares(e => e.Studios, 6);
            result.TopSeries = mine.Where(s => s.Entry.SeriesId.HasValue).GroupBy(s => s.Entry.SeriesId.Value)
                .Select(g => new DiscoverShare { Id = g.Key, Name = g.First().Entry.SeriesName, Count = g.Count(), Ticks = g.Sum(s => s.Ticks) })
                .OrderByDescending(s => s.Ticks).ThenByDescending(s => s.Count).Take(6).ToList();
            DiscoverShare Share(WatchRecord r) => r == null ? null : new DiscoverShare { Id = r.Id, Name = r.Name, Count = r.PlayCount, Ticks = r.Length };
            result.Replayed = mine.Where(s => s.Entry.PlayCount > 1).OrderByDescending(s => s.Entry.PlayCount).ThenByDescending(s => s.At).Take(4).Select(s => Share(s.Entry)).ToList();
            result.First = Share(mine.Select(s => s.Entry).FirstOrDefault());
            result.Last = mine.Count > 1 ? Share(mine[^1].Entry) : null;
            result.Longest = Share(mine.Select(s => s.Entry).Where(r => r.Played).OrderByDescending(r => r.Length).FirstOrDefault());
            result.Finished = kept.TryGetValue(year, out var own) ? own.Finished.Where(f => Shown(f.Id)).ToList() : new List<DiscoverShare>();
            return result;
        }
    }
}
