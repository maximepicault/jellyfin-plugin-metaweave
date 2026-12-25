using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>What the browser asks the library index for: filters, then one page of results and/or the filters on offer.</summary>
    public class IndexRequest
    {
        /// <summary>A library to stay in; empty for everything the user sees</summary>
        public Guid? ParentId { get; set; }

        /// <summary>
        /// Chosen values by facet: genres, tags, studios, people, years, months ("2023-04"), state, fav ("favorite"),
        /// status (Continuing, Ended, Unreleased), ratings (parental ratings), letter
        /// </summary>
        public Dictionary<string, string[]> Filters { get; set; }

        /// <summary>Series, Movie, Season, Episode, Video; empty for all</summary>
        public string Type { get; set; }

        /// <summary>Also show the missing (virtual) items: they are left out otherwise, unless the playback state "miss" is chosen</summary>
        public bool Missing { get; set; }

        /// <summary>serie (default), name, date, oldest, added, rating, long, short, random</summary>
        public string Sort { get; set; }

        /// <summary>Keeps a random order the same from one page to the next</summary>
        public int Seed { get; set; }

        public int StartIndex { get; set; }

        /// <summary>Size of the page of results; 0 for none</summary>
        public int Limit { get; set; }

        /// <summary>Also the counts per type, the useful refinements and the letters</summary>
        public bool Summary { get; set; }

        /// <summary>The birth date of a person, for the "ages" facet: how old they were at each release</summary>
        public DateTime? BirthDate { get; set; }

        /// <summary>Facets to list with their counts</summary>
        public string[] Facets { get; set; }

        /// <summary>Only the facet values containing this text (accents and case ignored)</summary>
        public string FacetQuery { get; set; }

        /// <summary>At most this many values per facet; 0 for all</summary>
        public int FacetLimit { get; set; }

        /// <summary>"all" or "shuffle": the ids to play</summary>
        public string Play { get; set; }

        /// <summary>Also the page's items themselves, as Jellyfin's own API would answer them: one request less for the screen</summary>
        public bool Details { get; set; }
    }

    public class IndexResponse
    {
        public int Total { get; set; }

        /// <summary>Number of series the results belong to</summary>
        public int SeriesCount { get; set; }

        /// <summary>There is something to play under these filters</summary>
        public bool Playable { get; set; }

        /// <summary>Missing items of this type under these filters, shown or not (with <see cref="IndexRequest.Summary"/>)</summary>
        public int Missing { get; set; }

        public List<IndexRow> Items { get; set; }

        /// <summary>The items of the page the user may read now (asked for with <see cref="IndexRequest.Details"/>)</summary>
        public IReadOnlyList<BaseItemDto> Details { get; set; }

        /// <summary>The sections of the rows of this page, by key</summary>
        public Dictionary<string, IndexGroup> Groups { get; set; }

        /// <summary>Results per type under these filters ("" for all of them)</summary>
        public Dictionary<string, int> Types { get; set; }

        public List<IndexValue> Suggestions { get; set; }

        public Dictionary<string, int> Letters { get; set; }

        public Dictionary<string, IndexFacet> Facets { get; set; }

        /// <summary>The person items of the cast names in this answer</summary>
        public Dictionary<string, IndexPerson> People { get; set; }

        public List<Guid> PlayIds { get; set; }
    }

    public class IndexRow
    {
        public Guid Id { get; set; }

        public string Group { get; set; }
    }

    public class IndexGroup
    {
        public string Type { get; set; }

        /// <summary>Set for the episodes of one series</summary>
        public Guid? SeriesId { get; set; }

        public string SeriesName { get; set; }

        public int Count { get; set; }
    }

    public class IndexFacet
    {
        /// <summary>Number of distinct values, before the limit</summary>
        public int Total { get; set; }

        public List<IndexValue> Values { get; set; }

        /// <summary>Results that have no value at all for this facet (no genre, no release date...)</summary>
        public int Without { get; set; }
    }

    public class IndexValue
    {
        public string Facet { get; set; }

        public string Value { get; set; }

        /// <summary>The results one gets by choosing it</summary>
        public int Count { get; set; }

        /// <summary>An item whose backdrop (or episode picture, see <see cref="Thumb"/>) stands for a genre or tag</summary>
        public Guid? Picture { get; set; }

        /// <summary>Use the primary image of <see cref="Picture"/>, an episode, instead of its backdrop</summary>
        public bool Thumb { get; set; }

        /// <summary>Uploaded image chosen for a genre or tag (file name), instead of an item's backdrop</summary>
        public string Image { get; set; }
    }

    public class IndexPerson
    {
        public Guid Id { get; set; }

        public bool HasImage { get; set; }
    }

    /// <summary>
    /// The filtering, counting, ordering and paging of the theme's lists, over what one user sees. Genres, tags, studios
    /// and people narrow each other (an item holds all the chosen ones); years, months, playback states, series' statuses,
    /// parental ratings and the letter widen within their own kind. Missing items are left out until asked for.
    /// </summary>
    public sealed class LibraryIndexQuery
    {
        public const int MaxPage = 600;
        public const int PlayLimit = 200;

        private static readonly string[] Narrowing = { "genres", "tags", "studios", "people" };
        private static readonly string[] Widening = { "years", "months", "state", "fav", "status", "ratings", "letter" };

        // a histogram or a set of buttons, never a long list: always whole, whatever the limit
        private static readonly string[] Whole = { "years", "months", "ages", "state", "fav", "status", "ratings" };
        private static readonly string[] Favorite = { "favorite" };
        private static readonly string[] TypeOrder = { "Series", "Movie", "Season", "Episode", "Video" };
        private static readonly StringComparer Text = StringComparer.Create(CultureInfo.GetCultureInfo("fr-FR"), CompareOptions.IgnoreCase);

        private readonly IReadOnlyList<IndexEntry> _entries;
        private readonly IReadOnlyDictionary<Guid, IndexEntry> _byId;
        private readonly Dictionary<Guid, string> _states = new();
        private readonly IReadOnlySet<Guid> _favorites;
        private readonly Dictionary<string, HashSet<string>> _chosen = new();
        private readonly string _type;
        private readonly bool _showMissing;
        private readonly DateTime? _born;

        public LibraryIndexQuery(IReadOnlyList<IndexEntry> visible, IReadOnlyDictionary<Guid, IndexEntry> byId, Dictionary<Guid, bool> watched, IndexRequest request, IReadOnlySet<Guid> favorites = null)
        {
            _entries = visible;
            _favorites = favorites ?? new HashSet<Guid>();
            _byId = byId;
            _type = request.Type ?? string.Empty;
            _showMissing = request.Missing;
            _born = request.BirthDate;
            foreach (var pair in request.Filters ?? new Dictionary<string, string[]>())
            {
                var values = pair.Value?.Where(v => !string.IsNullOrEmpty(v)).ToList();
                if (values?.Count > 0 && (Narrowing.Contains(pair.Key) || Widening.Contains(pair.Key)))
                {
                    _chosen[pair.Key] = new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
                }
            }

            ReadStates(watched);
        }

        // an episode or a film: virtual = missing, else finished / started / untouched. A series or a season is judged
        // by the episodes it has a file for
        private void ReadStates(Dictionary<Guid, bool> watched)
        {
            var folders = new Dictionary<Guid, (int Files, int Played, bool Started)>();
            foreach (var e in _entries)
            {
                if (e.Type == "Series" || e.Type == "Season")
                {
                    continue;
                }

                var known = watched.TryGetValue(e.Id, out var played);
                _states[e.Id] = e.IsVirtual ? "miss" : known ? (played ? "seen" : "resume") : "unseen";
                if (e.Type != "Episode" || e.IsVirtual)
                {
                    continue;
                }

                foreach (var folder in new[] { e.SeriesId, e.SeasonId })
                {
                    if (folder.HasValue)
                    {
                        folders.TryGetValue(folder.Value, out var f);
                        folders[folder.Value] = (f.Files + 1, f.Played + (known && played ? 1 : 0), f.Started || known);
                    }
                }
            }

            foreach (var e in _entries.Where(e => e.Type == "Series" || e.Type == "Season"))
            {
                folders.TryGetValue(e.Id, out var f);
                _states[e.Id] = f.Files == 0 ? (e.IsVirtual ? "miss" : "unseen") : f.Played == f.Files ? "seen" : f.Started ? "resume" : "unseen";
            }
        }

        private IEnumerable<string> ValuesOf(IndexEntry e, string facet) => facet switch
        {
            "genres" => e.Genres,
            "tags" => e.Tags,
            "studios" => e.Studios,
            "people" => e.People,
            "years" => e.Year.HasValue ? new[] { e.Year.Value.ToString(CultureInfo.InvariantCulture) } : Array.Empty<string>(),
            "months" => e.Premiere is DateTime date ? new[] { date.ToString("yyyy-MM", CultureInfo.InvariantCulture) } : Array.Empty<string>(),
            "state" => new[] { _states[e.Id] },
            "fav" => _favorites.Contains(e.Id) ? Favorite : Array.Empty<string>(),
            "status" => Own(e, i => i.Status),
            "ratings" => Own(e, i => i.Classification),
            "ages" => Age(e) is int age ? new[] { age.ToString(CultureInfo.InvariantCulture) } : Array.Empty<string>(),
            "letter" => new[] { Letter(e) },
            _ => Array.Empty<string>()
        };

        // the value of the item, else the one of its series: an episode or a season has no status, and rarely a rating of its own
        private string[] Own(IndexEntry e, Func<IndexEntry, string> value)
        {
            var own = value(e);
            if (string.IsNullOrEmpty(own) && e.SeriesId.HasValue && _byId.TryGetValue(e.SeriesId.Value, out var series))
            {
                own = value(series);
            }

            return string.IsNullOrEmpty(own) ? Array.Empty<string>() : new[] { own };
        }

        // full years between the birth and the release; unknown without both, or for a release before the birth
        private int? Age(IndexEntry e)
        {
            if (_born is not DateTime born || e.Premiere is not DateTime released || released < born)
            {
                return null;
            }

            var age = released.Year - born.Year;
            return released.Month < born.Month || (released.Month == born.Month && released.Day < born.Day) ? age - 1 : age;
        }

        private static string Letter(IndexEntry e)
        {
            var plain = Plain(e.SortName);
            var first = plain.Length > 0 ? char.ToUpperInvariant(plain[0]) : '#';
            return first is >= 'A' and <= 'Z' ? first.ToString() : "#";
        }

        private bool Passes(IndexEntry e, string skip = null)
        {
            // the playback states are counted with the missing ones, so that "miss" can always be chosen
            if (!_showMissing && skip != "state" && _states[e.Id] == "miss" && !IsChosen("state", "miss"))
            {
                return false;
            }

            foreach (var (facet, wanted) in _chosen)
            {
                if (facet == skip)
                {
                    continue;
                }

                if (Narrowing.Contains(facet))
                {
                    var held = (string[])ValuesOf(e, facet);
                    foreach (var value in wanted)
                    {
                        if (!held.Contains(value, StringComparer.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }
                }
                else if (!ValuesOf(e, facet).Any(wanted.Contains))
                {
                    return false;
                }
            }

            return true;
        }

        private bool OfType(IndexEntry e) => _type.Length == 0 || e.Type == _type;

        public List<IndexEntry> Results() => _entries.Where(e => OfType(e) && Passes(e)).ToList();

        public Dictionary<string, int> Types()
        {
            var types = new Dictionary<string, int>();
            foreach (var e in _entries.Where(e => Passes(e)))
            {
                types[e.Type] = types.GetValueOrDefault(e.Type) + 1;
                types[string.Empty] = types.GetValueOrDefault(string.Empty) + 1;
            }

            return types;
        }

        /// <summary>The missing items the other filters hold, whether they are shown or not.</summary>
        public int Missing() => _entries.Count(e => OfType(e) && _states[e.Id] == "miss" && Passes(e, "state"));

        /// <summary>Value → the number of results one gets by choosing it; the chosen values are always listed.</summary>
        public Dictionary<string, int> Counts(string facet)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var skip = Narrowing.Contains(facet) ? null : facet;
            foreach (var e in _entries)
            {
                if (!OfType(e) || !Passes(e, skip))
                {
                    continue;
                }

                foreach (var value in ValuesOf(e, facet))
                {
                    counts[value] = counts.GetValueOrDefault(value) + 1;
                }
            }

            if (_chosen.TryGetValue(facet, out var chosen))
            {
                foreach (var value in chosen)
                {
                    counts.TryAdd(value, 0);
                }
            }

            return counts;
        }

        private bool IsChosen(string facet, string value) => _chosen.TryGetValue(facet, out var set) && set.Contains(value);

        public IndexFacet Facet(string facet, string query, int limit)
        {
            IEnumerable<KeyValuePair<string, int>> values = Counts(facet);
            if (!string.IsNullOrWhiteSpace(query))
            {
                var wanted = Plain(query.Trim());
                values = values.Where(v => Plain(v.Key).Contains(wanted, StringComparison.Ordinal));
            }

            var ordered = facet == "years" || facet == "months" || facet == "ages"
                ? values.OrderBy(v => v.Key, StringComparer.Ordinal).ToList()
                : facet == "ratings"
                ? values.OrderBy(v => AgeIn(v.Key)).ThenBy(v => v.Key, Text).ToList()
                : values.OrderByDescending(v => IsChosen(facet, v.Key)).ThenByDescending(v => v.Value).ThenBy(v => v.Key, Text).ToList();
            if (Whole.Contains(facet))
            {
                limit = 0;
            }

            return new IndexFacet
            {
                Total = ordered.Count,
                Without = _entries.Count(e => OfType(e) && Passes(e) && !ValuesOf(e, facet).Any()),
                Values = (limit > 0 ? ordered.Take(limit) : ordered).Select(v => new IndexValue { Facet = facet, Value = v.Key, Count = v.Value }).ToList()
            };
        }

        // the age a parental rating speaks of (« 12 », « FR-16 », « TV-14 »); one without a number (« Tous publics ») comes first
        private static int AgeIn(string rating)
        {
            var digits = new string(rating.SkipWhile(c => !char.IsAsciiDigit(c)).TakeWhile(char.IsAsciiDigit).ToArray());
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var age) ? age : 0;
        }

        /// <summary>The refinements worth proposing: frequent values that would leave some results out.</summary>
        public List<IndexValue> Suggestions(int total)
        {
            return new[] { ("tags", 4), ("genres", 3), ("people", 3) }
                .SelectMany(f => Counts(f.Item1)
                    .Where(v => !IsChosen(f.Item1, v.Key) && v.Value > 0 && v.Value < total)
                    .OrderByDescending(v => v.Value).ThenBy(v => v.Key, Text)
                    .Take(f.Item2)
                    .Select(v => new IndexValue { Facet = f.Item1, Value = v.Key, Count = v.Value }))
                .OrderByDescending(v => v.Count)
                .ToList();
        }

        // candidates kept per genre or tag for its automatic picture
        private const int PictureCandidates = 8;

        /// <summary>
        /// Gives each genre or tag a picture: the one chosen by hand when this user may see it, else the backdrop of one of
        /// its items (a series or a film first), taking the least used so that neighbouring tiles differ.
        /// </summary>
        public void Pictures(List<IndexValue> values, string kind, Func<string, TermImage> chosen, Func<TermImage, bool> mayShow)
        {
            var wanted = new Dictionary<string, List<(Guid Id, int Rank)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in values)
            {
                var own = chosen(value.Value);
                if (own?.File != null)
                {
                    value.Image = own.File;
                }
                else if (own?.ItemId is Guid item && mayShow(own))
                {
                    value.Picture = item;
                    value.Thumb = own.Thumb;
                }
                else
                {
                    wanted[value.Value] = new List<(Guid, int)>();
                }
            }

            foreach (var e in _entries)
            {
                var terms = kind == TaxonomyStore.GenreKind ? e.Genres : e.Tags;
                var own = e.HasBackdrop ? e.Id : (Guid?)null;
                var series = own == null && e.SeriesId.HasValue && _byId.TryGetValue(e.SeriesId.Value, out var s) && s.HasBackdrop ? e.SeriesId : null;
                if (own == null && series == null)
                {
                    continue;
                }

                var id = own ?? series.Value;
                var rank = own == null ? 2 : e.Type == "Series" || e.Type == "Movie" ? 0 : 1;
                foreach (var term in terms)
                {
                    if (!wanted.TryGetValue(term, out var candidates) || candidates.Any(c => c.Id == id))
                    {
                        continue;
                    }

                    candidates.Add((id, rank));
                    if (candidates.Count > PictureCandidates)
                    {
                        candidates.Remove(candidates.MaxBy(c => c.Rank));
                    }
                }
            }

            var used = values.Where(v => v.Picture.HasValue).GroupBy(v => v.Picture.Value).ToDictionary(g => g.Key, g => g.Count());
            foreach (var value in values)
            {
                if (wanted.TryGetValue(value.Value, out var candidates) && candidates.Count > 0)
                {
                    var best = candidates.OrderBy(c => used.GetValueOrDefault(c.Id)).ThenBy(c => c.Rank).ThenBy(c => c.Id).First().Id;
                    used[best] = used.GetValueOrDefault(best) + 1;
                    value.Picture = best;
                }
            }
        }

        public List<IndexEntry> Ordered(IEnumerable<IndexEntry> results, string sort, int seed)
        {
            var typed = results.OrderBy(e => Array.IndexOf(TypeOrder, e.Type));
            IOrderedEnumerable<IndexEntry> ordered = sort switch
            {
                "name" => typed.ThenBy(e => e.SortName, Text),
                "date" => typed.ThenByDescending(Released),
                "oldest" => typed.ThenBy(e => Released(e) == DateTime.MinValue ? DateTime.MaxValue : Released(e)),
                "added" => typed.ThenByDescending(e => e.Created ?? DateTime.MinValue),
                "rating" => typed.ThenByDescending(e => e.Rating ?? -1),
                "long" => typed.ThenByDescending(e => e.Ticks),
                // an unknown length comes last both ways
                "short" => typed.ThenBy(e => e.Ticks > 0 ? e.Ticks : long.MaxValue),
                "random" => typed.ThenBy(e => Shuffle(e.Id, seed)),
                // by series: its episodes together, season by season
                _ => typed.ThenBy(SeriesSortName, Text).ThenBy(e => e.SeriesId ?? e.Id).ThenBy(e => e.SeasonOrder)
                    .ThenBy(e => e.Number is >= 0 ? e.Number.Value : int.MaxValue).ThenBy(Released)
            };
            return ordered.ThenBy(e => e.SortName, Text).ThenBy(e => e.Id).ToList();
        }

        private string SeriesSortName(IndexEntry e)
            => e.Type == "Episode" || e.Type == "Season"
                ? (e.SeriesId.HasValue && _byId.TryGetValue(e.SeriesId.Value, out var series) ? series.SortName : e.SeriesName) ?? string.Empty
                : e.SortName;

        private static DateTime Released(IndexEntry e)
            => e.Premiere ?? (e.Year is > 0 and < 10000 ? new DateTime(e.Year.Value, 1, 1) : DateTime.MinValue);

        private static int Shuffle(Guid id, int seed)
        {
            var bytes = id.ToByteArray();
            unchecked
            {
                var hash = (int)2166136261 ^ seed;
                foreach (var b in bytes)
                {
                    hash = (hash ^ b) * 16777619;
                }

                return hash;
            }
        }

        // the section a result is shown in: one per type, and one per series for episodes sorted by series
        private static string GroupKey(IndexEntry e, string sort)
            => e.Type == "Episode" && IsBySeries(sort) ? "s:" + (e.SeriesId?.ToString("N") ?? e.SeriesName) : e.Type;

        private static bool IsBySeries(string sort) => string.IsNullOrEmpty(sort) || sort == "serie";

        public static (List<IndexRow> Rows, Dictionary<string, IndexGroup> Groups) Page(List<IndexEntry> ordered, string sort, int start, int limit)
        {
            var page = ordered.Skip(Math.Max(0, start)).Take(Math.Clamp(limit, 0, MaxPage)).ToList();
            var keys = page.Select(e => GroupKey(e, sort)).ToHashSet();
            var groups = new Dictionary<string, IndexGroup>();
            foreach (var e in ordered)
            {
                var key = GroupKey(e, sort);
                if (!keys.Contains(key))
                {
                    continue;
                }

                if (!groups.TryGetValue(key, out var group))
                {
                    var bySeries = key.StartsWith("s:", StringComparison.Ordinal);
                    groups[key] = group = new IndexGroup { Type = e.Type, SeriesId = bySeries ? e.SeriesId : null, SeriesName = bySeries ? e.SeriesName : null };
                }

                group.Count++;
            }

            return (page.Select(e => new IndexRow { Id = e.Id, Group = GroupKey(e, sort) }).ToList(), groups);
        }

        private bool CanPlay(IndexEntry e) => (e.Type == "Episode" || e.Type == "Movie" || e.Type == "Video") && !e.IsVirtual;

        /// <summary>What can be played: the results themselves, else (series or seasons shown) what passes the filters.</summary>
        public List<IndexEntry> Playable(List<IndexEntry> results)
        {
            var shown = results.Where(CanPlay).ToList();
            return shown.Count > 0 ? shown : _entries.Where(e => CanPlay(e) && Passes(e)).ToList();
        }

        public IEnumerable<string> Chosen(string facet) => _chosen.TryGetValue(facet, out var set) ? set : Enumerable.Empty<string>();

        private static string Plain(string value)
        {
            var decomposed = (value ?? string.Empty).Normalize(NormalizationForm.FormD);
            var plain = new StringBuilder(decomposed.Length);
            foreach (var c in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                {
                    plain.Append(char.ToLowerInvariant(c));
                }
            }

            return plain.ToString();
        }
    }
}
