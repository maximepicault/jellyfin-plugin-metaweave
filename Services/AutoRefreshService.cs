using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>
    /// Refreshes by itself, every N days (SourceConfiguration.AutoRefreshDays), the library items of a source: corrected titles,
    /// late synopses and ratings arrive without a click. Same work as "Actualiser" on a source, metadata only: the images
    /// chosen by hand are never replaced. One prefix after the other; a source that is down is left for the next night.
    /// </summary>
    public class AutoRefreshService
    {
        private readonly SourceRefreshService _refresh;
        private readonly ILogger<AutoRefreshService> _logger;

        public AutoRefreshService(SourceRefreshService refresh, ILogger<AutoRefreshService> logger)
        {
            _refresh = refresh;
            _logger = logger;
        }

        private static string FilePath() => Path.Combine(Plugin.Instance.DataFolderPath, "auto-refresh.json");

        private Dictionary<string, DateTime> LoadRuns()
        {
            try
            {
                if (File.Exists(FilePath()))
                {
                    var runs = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(FilePath()));
                    return new Dictionary<string, DateTime>(runs, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is ArgumentNullException)
            {
                _logger.LogWarning("⏰ [AUTO REFRESH] auto-refresh.json cannot be read, every source is due: {Message}", ex.Message);
            }

            return new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>The most recent refresh this task made (null: none)</summary>
        public DateTime? LastRun()
        {
            var runs = LoadRuns();
            return runs.Count > 0 ? runs.Values.Max() : null;
        }

        private static void Save(Dictionary<string, DateTime> runs)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath()));
            File.WriteAllText(FilePath(), JsonSerializer.Serialize(runs));
        }

        public async Task RunAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            var sources = Plugin.Instance?.Configuration?.Sources ?? new List<Configuration.SourceConfiguration>();
            var runs = LoadRuns();
            // Sources that share a prefix are refreshed together: the shortest delay of the group counts
            var scheduled = sources.Where(s => s.Enabled && !s.IsPeople && s.AutoRefreshDays > 0 && !string.IsNullOrWhiteSpace(s.Prefix))
                .GroupBy(s => s.Prefix.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => (Prefix: g.Key, Days: g.Min(s => s.AutoRefreshDays), Sources: g.ToList()))
                .ToList();
            // A schedule switched off is forgotten: switched on again, the source is due at the next run
            foreach (var gone in runs.Keys.Where(k => !scheduled.Any(g => string.Equals(g.Prefix, k, StringComparison.OrdinalIgnoreCase))).ToList())
            {
                runs.Remove(gone);
                Save(runs);
            }

            var due = scheduled
                // Half a day of slack: the task never starts at the exact same second
                .Where(g => !runs.TryGetValue(g.Prefix, out var last) || DateTime.UtcNow - last > TimeSpan.FromDays(g.Days) - TimeSpan.FromHours(12))
                .ToList();
            if (due.Count == 0)
            {
                _logger.LogInformation("⏰ [AUTO REFRESH] No source is due");
            }

            for (var i = 0; i < due.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (prefix, days, group) = due[i];
                var down = SourceHealth.Snapshot(group, _logger).FirstOrDefault(h => h.ReportedDown);
                if (down != null)
                {
                    _logger.LogWarning("⏰ [AUTO REFRESH] ⚠️ '{Prefix}' left for the next night: '{Source}' does not answer ({Error})", prefix, down.Name, down.LastError);
                    continue;
                }

                while (_refresh.Status().Running)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                }

                var started = _refresh.Start(new SourceRefreshRequest { Prefix = prefix });
                if (started.Message != null)
                {
                    _logger.LogWarning("⏰ [AUTO REFRESH] ⚠️ '{Prefix}' not started, another refresh came first: next night", prefix);
                    continue;
                }

                _logger.LogInformation("⏰ [AUTO REFRESH] '{Prefix}' (every {Days} day(s))", prefix, days);
                SourceRefreshStatus status;
                while ((status = _refresh.Status()).Running)
                {
                    progress?.Report(100.0 * (i + (status.Total > 0 ? (double)status.Done / status.Total : 0)) / due.Count);
                    // Cancelling the task stops waiting: the source being refreshed is finished, the next ones are not started
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                }

                if (status.SourceDown)
                {
                    continue;   // tried again the next night, whatever its delay
                }

                runs[prefix] = DateTime.UtcNow;
                Save(runs);
            }

            progress?.Report(100);
        }
    }
}
