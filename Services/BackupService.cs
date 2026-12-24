using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>First entry of a backup file, and what the restore screen shows before anything is changed</summary>
    public class BackupManifest
    {
        public int Format { get; set; } = 1;
        public string PluginVersion { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool HasVideos { get; set; }
        public int Sources { get; set; }
        public int LocalSources { get; set; }
        public int People { get; set; }
        public int Intros { get; set; }
        public int Pictures { get; set; }
    }

    /// <summary>
    /// One file with everything typed in the plugin: its configuration, the local sources and their pictures, the people, the
    /// casts, the genre and tag rules, the intros, the ignored episodes, the years in review. Left out: caches, built clips, and what only describes
    /// this server's library or files (reports, cut history, images already given to Jellyfin's people).
    /// A restore puts back that whole set: the state it replaces is saved first in "backups", and can be restored in turn.
    /// </summary>
    public class BackupService
    {
        private const string ManifestName = "backup.json";
        private const string ConfigurationName = "configuration.xml";
        private const string DataPrefix = "data/";
        private const int SafetyCopiesKept = 5;

        private static readonly string[] Files =
        {
            "people.json", "person-networks.json", "episode-cast.json", "album-cast.json",
            "intros.json", "taxonomy.json", "term-images.json", "missing-ignored.json", "studios.json"
        };

        private static readonly string[] Folders = { "local-sources", "network-icons", "intro-clips", WatchHistoryService.FolderName, WatchMarksService.FolderName, WatchLinksService.FolderName };
        private static readonly Regex IdPattern = new Regex(@"^(pending|before-restore)-[0-9a-z\-]{8,60}$", RegexOptions.Compiled);
        private static readonly SemaphoreSlim RunLock = new SemaphoreSlim(1, 1);

        private readonly PeopleStore _people;
        private readonly IntroStore _intros;
        private readonly TermImageStore _termImages;
        private readonly AlbumCastStore _albumCast;
        private readonly MetadataCacheService _cache;
        private readonly SourceRefreshService _refresh;
        private readonly ILogger<BackupService> _logger;

        public BackupService(PeopleStore people, IntroStore intros, TermImageStore termImages, AlbumCastStore albumCast, MetadataCacheService cache, SourceRefreshService refresh, ILogger<BackupService> logger)
        {
            _people = people;
            _intros = intros;
            _termImages = termImages;
            _albumCast = albumCast;
            _cache = cache;
            _refresh = refresh;
            _logger = logger;
        }

        private static string Root() => Plugin.Instance?.DataFolderPath ?? throw new InvalidOperationException("The plugin has no data folder");

        private static string BackupsFolder() => Path.Combine(Root(), "backups");

        private static string LastDownloadPath() => Path.Combine(Root(), "last-backup.txt");

        /// <summary>When a backup file was last handed to the administrator (null: never)</summary>
        public static DateTime? LastDownload()
        {
            try
            {
                return File.Exists(LastDownloadPath()) && DateTime.TryParse(File.ReadAllText(LastDownloadPath()), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
            }
            catch (IOException)
            {
                return null;
            }
        }

        /// <summary>The page « À faire » tells the age of the last backup: only a date, a failure to write it must not lose the backup</summary>
        public void NoteDownload()
        {
            try
            {
                File.WriteAllText(LastDownloadPath(), DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.LogWarning("🗄️ [BACKUP] ⚠️ The date of the backup could not be kept: {Message}", ex.Message);
            }
        }

        /// <summary>Leftovers of the stores (temporary, set aside or deleted content) are not part of the data</summary>
        private static bool IsLeftover(string relative)
            => relative.Split('/').Any(part => part.EndsWith(".tmp", StringComparison.Ordinal) || part.EndsWith(".bak", StringComparison.Ordinal) || part.EndsWith(".deleted", StringComparison.Ordinal));

        private static bool IsVideo(string relative) => relative.StartsWith("local-sources/", StringComparison.Ordinal) && relative.Split('/')[1].EndsWith("-videos", StringComparison.Ordinal);

        /// <summary>The data files present, as paths relative to the data folder with "/" separators</summary>
        private static List<string> DataFiles()
        {
            var root = Root();
            var found = Files.Where(f => File.Exists(Path.Combine(root, f))).ToList();
            foreach (var folder in Folders.Select(f => Path.Combine(root, f)).Where(Directory.Exists))
            {
                found.AddRange(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')));
            }

            return found.Where(f => !IsLeftover(f)).ToList();
        }

        /// <summary>Writes a backup to a file of the "backups" folder; the caller deletes it once sent</summary>
        public async Task<string> CreateAsync(bool videos, string id, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(BackupsFolder());
            var path = Path.Combine(BackupsFolder(), id + ".zip");
            var files = DataFiles().Where(f => videos || !IsVideo(f)).ToList();
            var config = Plugin.Instance.Configuration;
            var manifest = new BackupManifest
            {
                PluginVersion = Plugin.Instance.Version?.ToString(),
                CreatedAt = DateTime.UtcNow,
                HasVideos = files.Any(IsVideo),
                Sources = config.Sources?.Count ?? 0,
                LocalSources = config.Sources?.Count(s => s.IsLocal) ?? 0,
                People = _people.Load()?.People?.Count ?? 0,
                Intros = _intros.Intros().Count,
                Pictures = files.Count(f => f.Contains("-images/", StringComparison.Ordinal))
            };

            try
            {
                await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
                await using (var entry = zip.CreateEntry(ManifestName).Open())
                {
                    await JsonSerializer.SerializeAsync(entry, manifest, cancellationToken: cancellationToken);
                }

                await using (var entry = zip.CreateEntry(ConfigurationName).Open())
                {
                    new XmlSerializer(typeof(PluginConfiguration)).Serialize(entry, config);
                }

                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Pictures and clips are already compressed
                    var level = file.EndsWith(".json", StringComparison.Ordinal) ? CompressionLevel.Optimal : CompressionLevel.NoCompression;
                    await using var entry = zip.CreateEntry(DataPrefix + file, level).Open();
                    await using var source = new FileStream(Path.Combine(Root(), file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    await source.CopyToAsync(entry, cancellationToken);
                }
            }
            catch
            {
                TryDelete(path);
                throw;
            }

            _logger.LogInformation("🗄️ [BACKUP] Backup made: {Files} file(s), {Size} KB, preview videos {Videos}", files.Count, new FileInfo(path).Length / 1024, manifest.HasVideos ? "included" : "left out");
            return path;
        }

        /// <summary>Keeps an uploaded file aside and describes it. Nothing is changed until RestoreAsync is called with the id.</summary>
        public async Task<(string Id, BackupManifest Manifest, string Error)> ReceiveAsync(Stream body, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(BackupsFolder());
            foreach (var old in Directory.EnumerateFiles(BackupsFolder(), "pending-*.zip"))
            {
                TryDelete(old);
            }

            var id = "pending-" + Guid.NewGuid().ToString("N");
            var path = Path.Combine(BackupsFolder(), id + ".zip");
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await body.CopyToAsync(file, cancellationToken);
            }

            try
            {
                using var zip = ZipFile.OpenRead(path);
                var content = Read(zip);
                return (id, content.Manifest, null);
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is JsonException || ex is InvalidOperationException || ex is XmlException)
            {
                TryDelete(path);
                _logger.LogWarning("🗄️ [BACKUP] ⚠️ File refused: {Message}", ex.Message);
                return (null, null, "Ce fichier n'est pas une sauvegarde du plugin, ou il est abîmé.");
            }
        }

        /// <summary>Checks the whole file: every entry is expected, inside the data folder, and every JSON can be read</summary>
        private static (BackupManifest Manifest, PluginConfiguration Configuration, List<(string File, ZipArchiveEntry Entry)> Data) Read(ZipArchive zip)
        {
            var manifestEntry = zip.GetEntry(ManifestName) ?? throw new InvalidDataException("no " + ManifestName);
            BackupManifest manifest;
            using (var stream = manifestEntry.Open())
            {
                manifest = JsonSerializer.Deserialize<BackupManifest>(stream);
            }

            if (manifest == null || manifest.Format != 1)
            {
                throw new InvalidDataException("unknown backup format");
            }

            var configEntry = zip.GetEntry(ConfigurationName) ?? throw new InvalidDataException("no " + ConfigurationName);
            PluginConfiguration configuration;
            using (var stream = configEntry.Open())
            using (var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            {
                configuration = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader);
            }

            var data = new List<(string, ZipArchiveEntry)>();
            foreach (var entry in zip.Entries.Where(e => e.FullName != ManifestName && e.FullName != ConfigurationName && !e.FullName.EndsWith('/')))
            {
                var file = entry.FullName.StartsWith(DataPrefix, StringComparison.Ordinal) ? entry.FullName.Substring(DataPrefix.Length) : null;
                var parts = file?.Split('/');
                var known = parts != null && (parts.Length == 1 ? Files.Contains(file) : Folders.Contains(parts[0]));
                if (!known || file.Contains('\\') || parts.Any(p => p.Length == 0 || p == "." || p == "..") || IsLeftover(file))
                {
                    throw new InvalidDataException("unexpected entry " + entry.FullName);
                }

                if (file.EndsWith(".json", StringComparison.Ordinal))
                {
                    using var stream = entry.Open();
                    using var _ = JsonDocument.Parse(stream);
                }

                data.Add((file, entry));
            }

            return (manifest, configuration, data);
        }

        /// <summary>
        /// Puts back an uploaded file, or the copy made before an earlier restore. Returns the id of the copy of the state just
        /// replaced, or an error (nothing changed then).
        /// </summary>
        public async Task<(string SafetyId, string Error)> RestoreAsync(string id, CancellationToken cancellationToken)
        {
            var path = IdPattern.IsMatch(id ?? string.Empty) ? Path.Combine(BackupsFolder(), id + ".zip") : null;
            if (path == null || !File.Exists(path))
            {
                return (null, "Cette sauvegarde n'est plus sur le serveur : choisissez de nouveau le fichier.");
            }

            if (MissingEpisodeService.IsRunning || _refresh.Status().Running)
            {
                return (null, "Une analyse ou une actualisation est en cours : attendez sa fin avant de restaurer.");
            }

            if (!RunLock.Wait(0, CancellationToken.None))
            {
                return (null, "Une restauration est déjà en cours.");
            }

            try
            {
                var safetyId = "before-restore-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 4);
                using (var zip = ZipFile.OpenRead(path))
                {
                    var content = Read(zip);
                    await CreateAsync(true, safetyId, cancellationToken);

                    // From here on, no cancellation: a half-restored state is worse than a late answer
                    var written = _albumCast.Written();
                    var restored = content.Data.Select(d => d.File).ToHashSet(StringComparer.Ordinal);
                    foreach (var (file, entry) in content.Data)
                    {
                        var target = Path.Combine(Root(), file);
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        await using (var output = new FileStream(target + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
                        await using (var input = entry.Open())
                        {
                            await input.CopyToAsync(output, CancellationToken.None);
                        }

                        File.Move(target + ".tmp", target, true);
                    }

                    // What did not exist at the time of the backup goes away (it is in the copy). A backup without the preview
                    // videos says nothing about them: they stay. So do the years in review and the watched states it does not hold.
                    foreach (var extra in DataFiles().Where(f => !restored.Contains(f) && !f.StartsWith(WatchHistoryService.FolderName + "/", StringComparison.Ordinal) && !f.StartsWith(WatchMarksService.FolderName + "/", StringComparison.Ordinal) && !f.StartsWith(WatchLinksService.FolderName + "/", StringComparison.Ordinal) && (content.Manifest.HasVideos || !IsVideo(f))))
                    {
                        TryDelete(Path.Combine(Root(), extra));
                    }

                    _albumCast.KeepWritten(written);
                    Plugin.Instance.UpdateConfiguration(content.Configuration);
                    _logger.LogInformation("🗄️ [BACKUP] ✅ Restored the backup of {Date:u}: {Files} file(s), {Sources} source(s). Previous state kept as {Safety}",
                        content.Manifest.CreatedAt, content.Data.Count, content.Manifest.Sources, safetyId);
                }

                _intros.Forget();
                _termImages.Forget();
                await _cache.ClearAllAsync();
                if (id.StartsWith("pending-", StringComparison.Ordinal))
                {
                    TryDelete(path);
                }

                foreach (var old in Directory.EnumerateFiles(BackupsFolder(), "before-restore-*.zip").OrderByDescending(f => f, StringComparer.Ordinal).Skip(SafetyCopiesKept))
                {
                    TryDelete(old);
                }

                return (safetyId, null);
            }
            finally
            {
                RunLock.Release();
            }
        }

        private void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.LogWarning("🗄️ [BACKUP] {File} not removed: {Message}", Path.GetFileName(path), ex.Message);
            }
        }
    }
}
