using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Plugin.CustomMetadata.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    public class QualityEntry
    {
        public Guid ItemId { get; set; }
        public string Name { get; set; }
        public string SeriesName { get; set; }
        public string Kind { get; set; }
        public string Tag { get; set; }

        /// <summary>A local source has this prefix: what is missing can be typed in the plugin</summary>
        public bool HasLocalSource { get; set; }

        /// <summary>"title", "overview", "image", "date", "cast"</summary>
        public List<string> Gaps { get; set; } = new List<string>();
    }

    public class QualityPage
    {
        public DateTime GeneratedAt { get; set; }

        /// <summary>Tagged elements looked at, and how many of them lack nothing</summary>
        public int Checked { get; set; }
        public int Complete { get; set; }
        public Dictionary<string, int> Counts { get; set; } = new Dictionary<string, int>();

        /// <summary>Entries of the asked gap (or of all), before paging</summary>
        public int Total { get; set; }
        public List<QualityEntry> Entries { get; set; } = new List<QualityEntry>();
    }

    /// <summary>
    /// "Qualité" list of the Diagnostic page: the series, seasons and episodes of a source that are in the library but lack a
    /// title, a synopsis, a picture, a date or a cast. Reads what Jellyfin stores; never calls a source, never changes anything.
    /// </summary>
    public class QualityService
    {
        private readonly ILibraryManager _library;
        private readonly IDbContextFactory<JellyfinDbContext> _database;
        private readonly ILogger<QualityService> _logger;
        private (DateTime At, int Checked, List<QualityEntry> Entries)? _last;

        public QualityService(ILibraryManager library, IDbContextFactory<JellyfinDbContext> database, ILogger<QualityService> logger)
        {
            _library = library;
            _database = database;
            _logger = logger;
        }

        /// <summary>The library was read at least once since the server started</summary>
        public bool Read => _last != null;

        public QualityPage Get(string gap, int start, int limit, bool refresh)
        {
            var last = _last;
            if (refresh || last == null)
            {
                _last = last = Scan();
            }

            var (at, count, entries) = last.Value;
            var asked = string.IsNullOrEmpty(gap) ? entries : entries.Where(e => e.Gaps.Contains(gap)).ToList();
            return new QualityPage
            {
                GeneratedAt = at,
                Checked = count,
                Complete = count - entries.Count,
                Counts = entries.SelectMany(e => e.Gaps).GroupBy(g => g).ToDictionary(g => g.Key, g => g.Count()),
                Total = asked.Count,
                Entries = asked.Skip(Math.Max(0, start)).Take(Math.Clamp(limit, 1, 500)).ToList()
            };
        }

        private (DateTime At, int Checked, List<QualityEntry> Entries) Scan()
        {
            var config = Plugin.Instance?.Configuration;
            var sources = (config?.Sources ?? new List<SourceConfiguration>()).Where(s => s.Enabled && !s.IsPeople && !string.IsNullOrWhiteSpace(s.Prefix)).ToList();
            var prefixes = sources.Select(s => s.Prefix.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var local = sources.Where(s => s.IsLocal).Select(s => s.Prefix.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var entries = new List<QualityEntry>();
            var count = 0;
            if (prefixes.Count == 0)
            {
                return (DateTime.UtcNow, 0, entries);
            }

            HashSet<Guid> withCast;
            using (var db = _database.CreateDbContext())
            {
                withCast = db.PeopleBaseItemMap.AsNoTracking().Select(m => m.ItemId).Distinct().ToHashSet();
            }

            var items = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode },
                Recursive = true,
                IsVirtualItem = false
            });
            foreach (var item in items.Where(i => !string.IsNullOrEmpty(i.Path)))
            {
                var tag = TagParser.Extract(Path.GetFileName(item.Path.TrimEnd('/', '\\')));
                var dash = tag?.IndexOf('-') ?? -1;
                if (dash <= 0 || !prefixes.Contains(tag.Substring(0, dash)))
                {
                    continue;
                }

                count++;
                var gaps = new List<string>();
                if (string.IsNullOrWhiteSpace(item.Name) || item.Name.Contains("{" + tag, StringComparison.OrdinalIgnoreCase)) { gaps.Add("title"); }
                if (string.IsNullOrWhiteSpace(item.Overview)) { gaps.Add("overview"); }
                if (!item.HasImage(ImageType.Primary)) { gaps.Add("image"); }

                // A season has no date or cast of its own in most sources: asking for them would list every season
                if (item is not Season)
                {
                    if (!item.PremiereDate.HasValue) { gaps.Add("date"); }
                    if (config.EnableCasting && !withCast.Contains(item.Id)) { gaps.Add("cast"); }
                }

                if (gaps.Count > 0)
                {
                    entries.Add(new QualityEntry
                    {
                        ItemId = item.Id, Name = item.Name, Tag = tag, Gaps = gaps, HasLocalSource = local.Contains(tag.Substring(0, dash)),
                        SeriesName = item is Episode e ? e.SeriesName : (item is Season s ? s.SeriesName : null),
                        Kind = item is Series ? "Série" : (item is Season ? "Saison" : "Épisode")
                    });
                }
            }

            // The emptiest first, a series before its episodes
            entries = entries.OrderByDescending(e => e.Gaps.Count).ThenBy(e => e.Kind == "Série" ? 0 : (e.Kind == "Saison" ? 1 : 2))
                .ThenBy(e => e.SeriesName ?? e.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            _logger.LogInformation("🩺 [QUALITY] {Checked} tagged item(s) checked, {Incomplete} incomplete", count, entries.Count);
            return (DateTime.UtcNow, count, entries);
        }
    }
}
