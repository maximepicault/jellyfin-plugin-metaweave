using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>What is known of a video file, by its path</summary>
    public sealed class MediaPrint
    {
        /// <summary>When the path was first seen; null when it was there before the plugin looked</summary>
        public DateTime? Seen { get; set; }

        public long Size { get; set; }

        public DateTime Time { get; set; }

        /// <summary>Null until the file was read</summary>
        public string Print { get; set; }
    }

    /// <summary>
    /// A quick fingerprint of each video file: its size and three pieces of it. The same after a rename or a move, whatever the
    /// name, the tag or the folder became; another one once the video is encoded again or cut. Only reads the files. Stored in
    /// <c>media-prints.json</c>, which can be lost: it is made again. Used by <see cref="WatchMarksService"/>.
    /// Log tag <c>🫆 [MEDIA PRINTS]</c>.
    /// </summary>
    public sealed class MediaPrints
    {
        private const string FileName = "media-prints.json";

        private const int Piece = 64 * 1024;

        private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

        private readonly ILogger<MediaPrints> _logger;
        private readonly object _lock = new();
        private Store _store;

        public MediaPrints(ILogger<MediaPrints> logger)
        {
            _logger = logger;
        }

        private sealed class Store
        {
            public DateTime? LastPass { get; set; }

            public Dictionary<string, MediaPrint> Files { get; set; } = new(StringComparer.Ordinal);
        }

        private static string FileOf()
            => Path.Combine(Plugin.Instance?.DataFolderPath ?? throw new InvalidOperationException("The plugin has no data folder"), FileName);

        private Store Known()
        {
            if (_store == null)
            {
                try
                {
                    _store = File.Exists(FileOf()) ? JsonSerializer.Deserialize<Store>(File.ReadAllText(FileOf())) : null;
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "🫆 [MEDIA PRINTS] ⚠️ Unreadable file, made again");
                }

                _store ??= new Store();
            }

            return _store;
        }

        private void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FileOf()));
            File.WriteAllText(FileOf() + ".tmp", JsonSerializer.Serialize(_store, Options));
            File.Move(FileOf() + ".tmp", FileOf(), true);
        }

        public string Of(string path)
        {
            lock (_lock)
            {
                return path != null && Known().Files.TryGetValue(path, out var file) ? file.Print : null;
            }
        }

        /// <summary>True when the file is no longer the one that was read</summary>
        public bool Changed(string path)
        {
            lock (_lock)
            {
                if (!Known().Files.TryGetValue(path, out var file) || file.Print == null)
                {
                    return false;
                }

                var now = new FileInfo(path);
                return now.Exists && (now.Length != file.Size || now.LastWriteTimeUtc != file.Time);
            }
        }

        /// <summary>Reads one file again at once. Returns its new print.</summary>
        public string Reread(string path)
        {
            var info = new FileInfo(path);
            var print = PrintOf(path);
            lock (_lock)
            {
                if (Known().Files.TryGetValue(path, out var known))
                {
                    (known.Size, known.Time, known.Print) = (info.Length, info.LastWriteTimeUtc, print);
                    Save();
                }
            }

            return print;
        }

        /// <summary>
        /// Takes note of the paths of the library: the new ones are dated, those no longer there forgotten. Returns what is known of
        /// each, and when that was last done.
        /// </summary>
        public (Dictionary<string, (string Print, DateTime? Seen)> Files, DateTime? LastPass) See(IReadOnlyCollection<string> paths)
        {
            lock (_lock)
            {
                var store = Known();
                var last = store.LastPass;
                var now = DateTime.UtcNow;
                var there = paths.ToHashSet(StringComparer.Ordinal);
                foreach (var path in store.Files.Keys.Where(p => !there.Contains(p)).ToList())
                {
                    store.Files.Remove(path);
                }

                foreach (var path in there.Where(p => !store.Files.ContainsKey(p)))
                {
                    store.Files[path] = new MediaPrint { Seen = last.HasValue ? now : null };
                }

                store.LastPass = now;
                Save();
                return (store.Files.ToDictionary(f => f.Key, f => (f.Value.Print, f.Value.Seen), StringComparer.Ordinal), last);
            }
        }

        /// <summary>Reads the files never read or changed since. Returns how many got a new print.</summary>
        public int Read(CancellationToken cancellationToken)
        {
            List<string> paths;
            lock (_lock)
            {
                paths = Known().Files.Keys.ToList();
            }

            int read = 0, failed = 0;
            foreach (var path in paths)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    var info = new FileInfo(path);
                    MediaPrint known;
                    lock (_lock)
                    {
                        known = Known().Files.GetValueOrDefault(path);
                    }

                    // a folder (disc image) has no print
                    if (known == null || !info.Exists || info.Length == 0 || (known.Print != null && known.Size == info.Length && known.Time == info.LastWriteTimeUtc))
                    {
                        continue;
                    }

                    // the file is not held: the lock is for the list only
                    var print = PrintOf(path);
                    lock (_lock)
                    {
                        (known.Size, known.Time, known.Print) = (info.Length, info.LastWriteTimeUtc, print);
                        if (++read % 500 == 0)
                        {
                            Save();
                            _logger.LogInformation("🫆 [MEDIA PRINTS] {Count} file(s) read so far", read);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    _logger.LogDebug(ex, "🫆 [MEDIA PRINTS] {Path} cannot be read, next time", path);
                }
            }

            if (read > 0)
            {
                lock (_lock)
                {
                    Save();
                }
            }

            if (read > 0 || failed > 0)
            {
                _logger.LogInformation("🫆 [MEDIA PRINTS] ✅ {Read} file(s) read, {Failed} could not be", read, failed);
            }

            return read;
        }

        /// <summary>The size, the start, the middle and the end: a few milliseconds, whatever the length of the video</summary>
        public static string PrintOf(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var size = stream.Length;
            hash.AppendData(BitConverter.GetBytes(size));
            var piece = new byte[Piece];
            foreach (var at in new[] { 0, Math.Max(0, (size - Piece) / 2), Math.Max(0, size - Piece) }.Distinct())
            {
                stream.Position = at;
                hash.AppendData(piece, 0, stream.ReadAtLeast(piece, Piece, false));
            }

            return Convert.ToHexString(hash.GetHashAndReset(), 0, 16).ToLowerInvariant();
        }
    }
}
