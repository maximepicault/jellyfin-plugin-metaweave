using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.CustomMetadata.Api;
using Jellyfin.Plugin.CustomMetadata.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>What the last calls to a source said</summary>
    public class SourceHealthEntry
    {
        public string Name { get; set; }
        public string Prefix { get; set; }
        public string SourceType { get; set; }
        public string BaseUrl { get; set; }
        public DateTime? LastSuccess { get; set; }

        /// <summary>Duration of the last successful call, retries included</summary>
        public long LastDurationMs { get; set; }
        public DateTime? LastFailure { get; set; }
        public string LastError { get; set; }

        /// <summary>Failed calls since the last successful one: 0 = the source answers</summary>
        public int FailuresInARow { get; set; }

        /// <summary>A "does not answer" notification was sent and not followed by "answers again" yet</summary>
        public bool ReportedDown { get; set; }

        internal SourceHealthEntry Copy() => (SourceHealthEntry)MemberwiseClone();
    }

    /// <summary>
    /// Health of the sources, noted by ResilientHttp after each real call (never a call of its own). A 404 is an answer: the
    /// element does not exist, the source works. Kept in source-health.json, written at most every 30 seconds.
    /// </summary>
    public static class SourceHealth
    {
        /// <summary>Failures in a row before a source is reported as down: one bad element or a short cut is not a breakdown</summary>
        public const int FailuresBeforeAlert = 5;

        private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(30);
        private static readonly object Lock = new object();
        private static Dictionary<string, SourceHealthEntry> _entries;
        private static DateTime _savedAt;

        /// <summary>Raised when a source goes down (true) or answers again (false)</summary>
        public static event Action<SourceHealthEntry, bool> Changed;

        private static string FilePath() => Plugin.Instance?.DataFolderPath is { Length: > 0 } folder ? Path.Combine(folder, "source-health.json") : null;

        private static string KeyOf(SourceConfiguration source)
            => string.Join("|", source.SourceType ?? "Api", (source.Prefix ?? string.Empty).Trim(), (source.BaseUrl ?? string.Empty).Trim().TrimEnd('/')).ToLowerInvariant();

        public static void Record(SourceConfiguration source, HttpFetchResult result, bool isTest, ILogger logger)
        {
            if (source == null || result == null || source.IsLocal)
            {
                return;
            }

            var answered = result.IsSuccess || result.StatusCode == 404 || result.StatusCode == 410;
            if (isTest && !answered)
            {
                return;   // a test runs with the settings being typed, not the saved ones
            }

            SourceHealthEntry changed = null;
            lock (Lock)
            {
                var entries = Load(logger);
                var key = KeyOf(source);
                if (!entries.TryGetValue(key, out var entry))
                {
                    entries[key] = entry = new SourceHealthEntry { Prefix = source.Prefix, SourceType = source.SourceType, BaseUrl = source.BaseUrl };
                }

                entry.Name = source.Name;
                if (answered)
                {
                    entry.LastSuccess = DateTime.UtcNow;
                    entry.LastDurationMs = result.DurationMs;
                    entry.FailuresInARow = 0;
                    if (entry.ReportedDown)
                    {
                        entry.ReportedDown = false;
                        changed = entry.Copy();
                    }
                }
                else
                {
                    entry.LastFailure = DateTime.UtcNow;
                    entry.LastError = result.Error;
                    entry.FailuresInARow++;
                    if (!entry.ReportedDown && entry.FailuresInARow >= FailuresBeforeAlert)
                    {
                        entry.ReportedDown = true;
                        changed = entry.Copy();
                    }
                }

                if (changed != null || DateTime.UtcNow - _savedAt > SaveInterval)
                {
                    Save(entries, logger);
                }
            }

            if (changed != null)
            {
                if (changed.ReportedDown)
                {
                    logger.LogWarning("📶 [SOURCE HEALTH] ⚠️ '{Source}' failed {Count} times in a row: {Error}", changed.Name, changed.FailuresInARow, changed.LastError);
                }
                else
                {
                    logger.LogInformation("📶 [SOURCE HEALTH] ✅ '{Source}' answers again", changed.Name);
                }

                Changed?.Invoke(changed, changed.ReportedDown);
            }
        }

        /// <summary>
        /// Health of the configured sources that were called at least once, under their present settings: the pages find an entry
        /// by its prefix, type and address, and a "/" added at the end of the address is still the same source (KeyOf)
        /// </summary>
        public static List<SourceHealthEntry> Snapshot(IEnumerable<SourceConfiguration> sources, ILogger logger)
        {
            lock (Lock)
            {
                var entries = Load(logger);
                return (sources ?? Enumerable.Empty<SourceConfiguration>())
                    .Where(s => entries.ContainsKey(KeyOf(s)))
                    .Select(s =>
                    {
                        var entry = entries[KeyOf(s)].Copy();
                        entry.Name = s.Name;
                        entry.Prefix = s.Prefix;
                        entry.SourceType = s.SourceType;
                        entry.BaseUrl = s.BaseUrl;
                        return entry;
                    })
                    .ToList();
            }
        }

        private static Dictionary<string, SourceHealthEntry> Load(ILogger logger)
        {
            if (_entries != null)
            {
                return _entries;
            }

            try
            {
                var path = FilePath();
                if (path != null && File.Exists(path))
                {
                    _entries = JsonSerializer.Deserialize<Dictionary<string, SourceHealthEntry>>(File.ReadAllText(path));
                }
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "📶 [SOURCE HEALTH] source-health.json cannot be read: starting again from nothing");
            }

            return _entries ??= new Dictionary<string, SourceHealthEntry>();
        }

        private static void Save(Dictionary<string, SourceHealthEntry> entries, ILogger logger)
        {
            _savedAt = DateTime.UtcNow;
            var path = FilePath();
            if (path == null)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(entries));
                File.Move(path + ".tmp", path, true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                logger.LogWarning("📶 [SOURCE HEALTH] source-health.json not written: {Message}", ex.Message);
            }
        }
    }
}
