using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>What is still known of a removed video: its former path, or only the names it was shown under</summary>
    public sealed record WatchTrace(Guid Id, string Path, string Series, string Name, bool Movie);

    /// <summary>
    /// Where the former path or name of a removed video may still be read, for <see cref="WatchRepairService"/>: Jellyfin's
    /// backups (zip) and the copies of its database left by upgrades, its activity list, the Playback Reporting plugin's
    /// database, the years kept by <see cref="WatchHistoryService"/>. Only reads; a source that cannot be read is skipped.
    /// Log tag <c>🩹 [WATCH REPAIR]</c>.
    /// </summary>
    public sealed class WatchTraces
    {
        private static readonly byte[] SqliteHeader = Encoding.ASCII.GetBytes("SQLite format 3\0");

        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

        private readonly IDbContextFactory<JellyfinDbContext> _database;
        private readonly IApplicationPaths _paths;
        private readonly ILogger<WatchTraces> _logger;
        private readonly List<Regex> _sentences;

        public WatchTraces(IDbContextFactory<JellyfinDbContext> database, IApplicationPaths paths, ILocalizationManager localization, ILogger<WatchTraces> logger)
        {
            _database = database;
            _paths = paths;
            _logger = logger;
            // the activity list keeps sentences, in the language the server had then
            _sentences = new[] { "UserStartedPlayingItemWithValues", "UserStoppedPlayingItemWithValues" }
                .SelectMany(k => new[] { localization.GetLocalizedString(k), localization.GetLocalizedString(k, "fr"), localization.GetLocalizedString(k, "en-US") })
                .Where(s => s != null && s.Contains("{1}", StringComparison.Ordinal)).Distinct().Select(Sentence).ToList();
        }

        /// <summary>"{0} is playing {1} on {2}" → what finds {1} in such a sentence. Pure.</summary>
        public static Regex Sentence(string template)
            => new("^" + Regex.Replace(Regex.Escape(template), @"\\\{(\d)}", m => m.Groups[1].Value == "1" ? "(?<item>.+)" : ".+?") + "$", RegexOptions.CultureInvariant);

        /// <summary>"Series - Episode", either of which may hold " - " → every way to cut it. Pure.</summary>
        public static IEnumerable<(string Series, string Name)> Cuts(string text)
        {
            for (var at = text.IndexOf(" - ", StringComparison.Ordinal); at > 0; at = text.IndexOf(" - ", at + 3, StringComparison.Ordinal))
            {
                yield return (text[..at], text[(at + 3)..]);
            }
        }

        public List<WatchTrace> Read(IReadOnlySet<Guid> wanted, CancellationToken cancellationToken)
        {
            var found = new HashSet<WatchTrace>();
            void From(string source, Func<IEnumerable<WatchTrace>> read)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var traces = read().Where(t => wanted.Contains(t.Id)).ToList();
                    found.UnionWith(traces);
                    _logger.LogInformation("🩹 [WATCH REPAIR] {Source}: {Count} removed video(s) named", source, traces.Select(t => t.Id).Distinct().Count());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or DbException or FormatException or InvalidOperationException)
                {
                    _logger.LogWarning(ex, "🩹 [WATCH REPAIR] ⚠️ {Source} cannot be read, skipped", source);
                }
            }

            From("Activity list", () =>
            {
                using var db = _database.CreateDbContext();
                return db.ActivityLogs.AsNoTracking().Where(a => a.ItemId != null).Select(a => new { a.ItemId, a.Name }).ToList().SelectMany(a => Said(a.ItemId, a.Name)).ToList();
            });
            if (Plugin.Instance?.DataFolderPath is { } own && Directory.Exists(Path.Combine(own, WatchHistoryService.FolderName)))
            {
                From("Years kept by the plugin", () => Directory.EnumerateFiles(Path.Combine(own, WatchHistoryService.FolderName), "*.json", SearchOption.AllDirectories)
                    .SelectMany(f => (JsonSerializer.Deserialize<WatchYear>(File.ReadAllText(f)) ?? new WatchYear()).Items)
                    .Select(i => new WatchTrace(i.Id, null, i.SeriesName, i.Name, i.Type == "Movie")));
            }

            var folders = new[] { _paths.DataPath, Path.Combine(_paths.DataPath, "SQLiteBackups"), Path.Combine(_paths.DataPath, "backups") };
            foreach (var file in folders.Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f)).Where(f => Path.GetFileName(f) != "jellyfin.db"))
            {
                if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    From(Path.GetFileName(file), () => Backup(file));
                }
                else if (IsSqlite(file))
                {
                    From(Path.GetFileName(file), () => Copy(file));
                }
            }

            return found.ToList();
        }

        private IEnumerable<WatchTrace> Said(string itemId, string sentence)
        {
            if (!Guid.TryParse(itemId, out var id) || sentence == null)
            {
                return Enumerable.Empty<WatchTrace>();
            }

            return _sentences.Select(s => s.Match(sentence)).Where(m => m.Success).SelectMany(m => Cuts(m.Groups["item"].Value)).Select(c => new WatchTrace(id, null, c.Series, c.Name, false));
        }

        private static WatchTrace Of(Guid id, string type, string path, string series, string name)
            => type != null && (type.EndsWith(".Episode", StringComparison.Ordinal) || type.EndsWith(".Movie", StringComparison.Ordinal))
                ? new WatchTrace(id, string.IsNullOrEmpty(path) ? null : path, series, name, type.EndsWith(".Movie", StringComparison.Ordinal))
                : null;

        private sealed record SavedItem(Guid Id, string Type, string Path, string SeriesName, string Name);

        private sealed record SavedActivity(string ItemId, string Name);

        /// <summary>A backup made by Jellyfin 10.11 or later</summary>
        private List<WatchTrace> Backup(string file)
        {
            using var zip = ZipFile.OpenRead(file);
            var traces = new List<WatchTrace>();
            void Each<T>(string table, Func<T, IEnumerable<WatchTrace>> read)
            {
                if (zip.GetEntry($"Database/{table}.json") is { } entry)
                {
                    using var stream = entry.Open();
                    foreach (var row in JsonSerializer.DeserializeAsyncEnumerable<T>(stream, Json).ToBlockingEnumerable())
                    {
                        traces.AddRange(read(row).Where(t => t != null));
                    }
                }
            }

            Each<SavedItem>("BaseItems", i => new[] { Of(i.Id, i.Type, i.Path, i.SeriesName, i.Name) });
            Each<SavedActivity>("ActivityLogs", a => Said(a.ItemId, a.Name));
            return traces;
        }

        private static bool IsSqlite(string file)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var start = new byte[SqliteHeader.Length];
                return stream.ReadAtLeast(start, start.Length, false) == start.Length && start.SequenceEqual(SqliteHeader);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>A copy of Jellyfin's database (since 10.11, or library.db before), or Playback Reporting's</summary>
        private List<WatchTrace> Copy(string file)
        {
            var traces = new List<WatchTrace>();
            using var db = _database.CreateDbContext();
            // the server's own SQLite, without a package of ours; immutable: nothing is written next to the file
            using var connection = (DbConnection)Activator.CreateInstance(db.Database.GetDbConnection().GetType());
            var live = Path.GetFileName(file).StartsWith("playback_reporting", StringComparison.OrdinalIgnoreCase);
            connection.ConnectionString = $"Data Source=\"file:{string.Join('/', file.Split('/').Select(Uri.EscapeDataString))}{(live ? string.Empty : "?immutable=1")}\";Mode=ReadOnly;Pooling=False";
            connection.Open();
            void Each(string table, string columns, Func<IDataRecord, IEnumerable<WatchTrace>> read)
            {
                using var exists = connection.CreateCommand();
                exists.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{table}'";
                if (Convert.ToInt64(exists.ExecuteScalar()) == 0)
                {
                    return;
                }

                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT {columns} FROM {table}";
                using var rows = command.ExecuteReader();
                while (rows.Read())
                {
                    traces.AddRange(read(rows).Where(t => t != null));
                }
            }

            static string Text(IDataRecord row, int n) => row.IsDBNull(n) ? null : row.GetValue(n).ToString();
            static Guid Id(IDataRecord row) => row.GetValue(0) is byte[] { Length: 16 } bytes ? new Guid(bytes) : Guid.TryParse(Text(row, 0), out var id) ? id : Guid.Empty;
            Each("BaseItems", "Id, Type, Path, SeriesName, Name", r => new[] { Of(Id(r), Text(r, 1), Text(r, 2), Text(r, 3), Text(r, 4)) });
            Each("TypedBaseItems", "guid, type, Path, SeriesName, Name", r => new[] { Of(Id(r), Text(r, 1), Text(r, 2), Text(r, 3), Text(r, 4)) });
            Each("ActivityLogs", "ItemId, Name", r => Said(Text(r, 0), Text(r, 1)));
            Each("PlaybackActivity", "ItemId, ItemName", r => Cuts(Text(r, 1) ?? string.Empty).Select(c => new WatchTrace(Id(r), null, c.Series, c.Name, false)));
            return traces;
        }

        /// <summary>The text of the playlists and collections, which name their videos by path</summary>
        public IEnumerable<string> Lists()
            => new[] { "playlists", "collections" }.Select(f => Path.Combine(_paths.DataPath, f)).Where(Directory.Exists)
                .SelectMany(f => Directory.EnumerateFiles(f, "*.xml", SearchOption.AllDirectories)).SelectMany(File.ReadLines).Select(WebUtility.HtmlDecode);
    }
}
