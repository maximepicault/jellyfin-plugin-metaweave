using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>One thing that waits for the administrator. The page « À faire » writes the sentence and the button from these figures.</summary>
    public class TodoLine
    {
        /// <summary>"sourceDown", "missing", "missingErrors", "downloads", "notEnriched", "quality", "studios" or "duplicates"</summary>
        public string Kind { get; set; }

        /// <summary>"alert" (something is broken or absent) or "warn" (worth a look)</summary>
        public string Level { get; set; }

        public int Count { get; set; }

        /// <summary>The source, the series or the people concerned (a few names at most)</summary>
        public List<string> Names { get; set; } = new List<string>();

        public string Prefix { get; set; }
        public string SourceType { get; set; }
        public string Error { get; set; }

        /// <summary>sourceDown: its last good answer (null: never)</summary>
        public DateTime? Since { get; set; }

        /// <summary>missing: number of series</summary>
        public int Series { get; set; }

        /// <summary>missing: length of the videos whose length is known</summary>
        public long RunTimeTicks { get; set; }

        /// <summary>notEnriched: by reason; quality: by gap</summary>
        public Dictionary<string, int> Counts { get; set; } = new Dictionary<string, int>();
    }

    public class TodoReport
    {
        /// <summary>The older of the two readings of the library (names, incomplete elements)</summary>
        public DateTime CheckedAt { get; set; }

        /// <summary>The most serious first</summary>
        public List<TodoLine> Lines { get; set; } = new List<TodoLine>();

        /// <summary>Last analysis of the missing episodes (null: never made)</summary>
        public DateTime? MissingAnalyzedAt { get; set; }
        public DateTime? RefreshedAt { get; set; }

        /// <summary>Last backup file downloaded (null: never, or before the plugin kept its date)</summary>
        public DateTime? BackupAt { get; set; }
    }

    /// <summary>
    /// What waits for the administrator, put together from what the other services already know. Never calls a source and never
    /// changes anything: the library is only read again when it is asked, or when it has not been since the server started.
    /// </summary>
    public class TodoService
    {
        private const int MaxNames = 3;

        private readonly MissingEpisodeService _missing;
        private readonly VideoDownloadService _downloads;
        private readonly DiagnosticService _diagnostic;
        private readonly QualityService _quality;
        private readonly PeopleStore _people;
        private readonly StudioService _studios;
        private readonly SourceRefreshService _refresh;
        private readonly AutoRefreshService _autoRefresh;
        private readonly ILogger<TodoService> _logger;
        private int _reading;

        public TodoService(MissingEpisodeService missing, VideoDownloadService downloads, DiagnosticService diagnostic, QualityService quality, PeopleStore people, StudioService studios,
            SourceRefreshService refresh, AutoRefreshService autoRefresh, ILogger<TodoService> logger)
        {
            _missing = missing;
            _downloads = downloads;
            _diagnostic = diagnostic;
            _quality = quality;
            _people = people;
            _studios = studios;
            _refresh = refresh;
            _autoRefresh = autoRefresh;
            _logger = logger;
        }

        /// <summary>{refresh} reads the library again: names (Diagnostic) and incomplete elements</summary>
        public TodoReport Get(bool refresh)
        {
            var names = refresh ? _diagnostic.Scan() : _diagnostic.GetLast() ?? _diagnostic.Scan();
            var quality = _quality.Get(null, 0, 1, refresh);
            var refreshes = new[] { _refresh.Status().FinishedAt, _autoRefresh.LastRun() };
            return new TodoReport
            {
                CheckedAt = names.GeneratedAt < quality.GeneratedAt ? names.GeneratedAt : quality.GeneratedAt,
                Lines = Lines(names, quality),
                MissingAnalyzedAt = _missing.GetLastReport()?.GeneratedAt,
                RefreshedAt = refreshes.Max(),
                BackupAt = BackupService.LastDownload()
            };
        }

        /// <summary>
        /// The lines, for the counter in the tab bar of every page. null while the library has not been read since the server started:
        /// it is then read aside, and the next page has the figure.
        /// </summary>
        public List<TodoLine> KnownLines()
        {
            if (_quality.Read && _diagnostic.GetLast() != null)
            {
                return Lines(_diagnostic.GetLast(), _quality.Get(null, 0, 1, false), true);
            }

            if (Interlocked.Exchange(ref _reading, 1) == 0)
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        Get(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "📝 [TODO] ⚠️ The library could not be read");
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _reading, 0);
                    }
                });
            }

            return null;
        }

        private List<TodoLine> Lines(DiagnosticList names, QualityPage quality, bool counter = false)
        {
            var lines = new List<TodoLine>();
            var sources = (Plugin.Instance?.Configuration?.Sources ?? new List<SourceConfiguration>()).Where(s => s.Enabled).ToList();
            var down = SourceHealth.Snapshot(sources, _logger).Where(h => h.FailuresInARow >= SourceHealth.FailuresBeforeAlert).ToList();
            lines.AddRange(down.Select(h => new TodoLine
            {
                Kind = "sourceDown", Level = "alert", Count = h.FailuresInARow, Names = { h.Name }, Prefix = h.Prefix, SourceType = h.SourceType, Error = h.LastError, Since = h.LastSuccess
            }));

            var failed = _downloads.Snapshot().Where(d => d.Status == VideoDownloadService.StatusFailed).ToList();
            if (failed.Count > 0)
            {
                lines.Add(new TodoLine { Kind = "downloads", Level = "alert", Count = failed.Count, Names = Few(failed.Select(d => d.Title)), Error = failed.Select(d => d.Message).FirstOrDefault(m => !string.IsNullOrEmpty(m)) });
            }

            var seasons = _missing.GetLastReport()?.Seasons ?? new List<SeasonMissingReport>();
            var incomplete = seasons.Where(s => s.Missing?.Count > 0).ToList();
            if (incomplete.Count > 0)
            {
                lines.Add(new TodoLine
                {
                    Kind = "missing", Level = "alert", Count = incomplete.Sum(s => s.Missing.Count), Series = incomplete.Select(s => s.SeriesId).Distinct().Count(),
                    Names = Few(incomplete.Select(s => s.SeriesName)), RunTimeTicks = incomplete.Sum(s => s.Missing.Sum(m => m.RunTimeTicks ?? 0))
                });
            }

            // A source that is down already says why its seasons could not be compared
            var unread = seasons.Where(s => !string.IsNullOrEmpty(s.Error)).ToList();
            if (unread.Count > 0 && down.Count == 0)
            {
                lines.Add(new TodoLine { Kind = "missingErrors", Level = "warn", Count = unread.Count, Names = Few(unread.Select(s => s.SeriesName)), Error = unread[0].Error });
            }

            if (names.Total > 0)
            {
                lines.Add(new TodoLine { Kind = "notEnriched", Level = "warn", Count = names.Total, Counts = names.Counts, Names = Few(names.Entries.Select(e => e.FileName)) });
            }

            var gaps = quality.Checked - quality.Complete;
            if (gaps > 0)
            {
                lines.Add(new TodoLine { Kind = "quality", Level = "warn", Count = gaps, Counts = quality.Counts });
            }

            var studios = _studios.Waiting(counter);
            if (studios.Count > 0)
            {
                lines.Add(new TodoLine { Kind = "studios", Level = "warn", Count = studios.Count, Names = Few(studios.Select(s => s.Value)) });
            }

            // Same rule as the mark « en double » of the people page
            var doubles = (_people.Load()?.People ?? new List<Person>()).GroupBy(p => PeopleStore.NormalizeName(p.Name)).Where(g => g.Key.Length > 0 && g.Count() > 1).ToList();
            if (doubles.Count > 0)
            {
                lines.Add(new TodoLine { Kind = "duplicates", Level = "warn", Count = doubles.Count, Names = Few(doubles.Select(g => g.First().Name)) });
            }

            return lines;
        }

        private static List<string> Few(IEnumerable<string> names) => names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Take(MaxNames).ToList();
    }
}
