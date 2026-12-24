using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.CustomMetadata.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>The people linked to one album, photo or video</summary>
    public class AlbumCastRecord
    {
        public List<CastMember> Members { get; set; } = new List<CastMember>();

        /// <summary>Videos only: the "name|type" keys written into Jellyfin's own cast, to take back only those</summary>
        public List<string> Written { get; set; } = new List<string>();

        /// <summary>The "name|type" keys of the members a source links (the People screen shows them read-only)</summary>
        public List<string> FromSource { get; set; } = new List<string>();

        /// <summary>People a source gives that the People screen takes off this element (not members of it)</summary>
        public List<CastMember> TakenOff { get; set; } = new List<CastMember>();
    }

    /// <summary>
    /// People of albums, photos and videos, by Jellyfin item id (DataFolderPath/album-cast.json). Jellyfin keeps no cast on a
    /// photo or an album (SupportsPeople is false and a direct write stores nothing), so the plugin keeps the links itself; the
    /// theme shows them. Rebuilt by the providers when an item is enriched.
    /// </summary>
    public class AlbumCastStore
    {
        private readonly ILogger _logger;
        private readonly object _lock = new object();
        private Dictionary<string, AlbumCastRecord> _records;
        private DateTime? _stamp;   // of the file _records comes from (null: there was none)
        private bool _unreadable;

        public AlbumCastStore(ILogger logger)
        {
            _logger = logger;
        }

        private static string FilePath()
            => Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.Combine(Path.GetTempPath(), "CustomMetadata"), "album-cast.json");

        /// <summary>
        /// album-cast.json is there but cannot be read: see PeopleStore.IsUnreadable. Get and All then answer nothing, so that
        /// Jellyfin goes on, and Set writes nothing over it.
        /// </summary>
        public bool IsUnreadable
        {
            get
            {
                lock (_lock)
                {
                    Records();
                    return _unreadable;
                }
            }
        }

        // Read again as soon as the file is another one: a restore, or a repair by hand, puts one in its place
        private Dictionary<string, AlbumCastRecord> Records()
        {
            var path = FilePath();
            DateTime? stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
            if (_records != null && _stamp == stamp)
            {
                return _records;
            }

            _unreadable = false;
            _stamp = stamp;
            try
            {
                _records = stamp == null ? null : JsonSerializer.Deserialize<Dictionary<string, AlbumCastRecord>>(File.ReadAllText(path));
                return _records ??= new Dictionary<string, AlbumCastRecord>();
            }
            catch (Exception ex)
            {
                _unreadable = true;
                _logger.LogError(ex, "👥 [ALBUM CAST] ❌ Cannot read {Path}: the people of albums and photos are neither shown nor changed", path);
                // A damaged file stays so until it is replaced; anything else (rights, disk) may pass: tried again next time
                _records = ex is JsonException ? new Dictionary<string, AlbumCastRecord>() : null;
                return _records ?? new Dictionary<string, AlbumCastRecord>();
            }
        }

        public AlbumCastRecord Get(Guid itemId)
        {
            lock (_lock)
            {
                return Records().TryGetValue(itemId.ToString("N"), out var record) ? record : null;
            }
        }

        public List<(Guid ItemId, AlbumCastRecord Record)> All()
        {
            lock (_lock)
            {
                return Records().Select(p => (Guid.Parse(p.Key), p.Value)).ToList();
            }
        }

        /// <summary>
        /// Replaces the links of an item; an empty record removes it. Writes the file only when something changed, and never over
        /// one that cannot be read.
        /// </summary>
        public void Set(Guid itemId, AlbumCastRecord record)
        {
            var key = itemId.ToString("N");
            lock (_lock)
            {
                var records = Records();
                if (_unreadable)
                {
                    return;
                }

                var empty = record == null || (record.Members.Count == 0 && record.Written.Count == 0 && (record.TakenOff?.Count ?? 0) == 0);
                if (records.TryGetValue(key, out var known) ? !empty && JsonSerializer.Serialize(known) == JsonSerializer.Serialize(record) : empty)
                {
                    return;
                }

                if (empty)
                {
                    records.Remove(key);
                }
                else
                {
                    records[key] = record;
                }

                Save(records);
            }
        }

        /// <summary>By item, the people the plugin wrote into Jellyfin's own cast: see KeepWritten</summary>
        public Dictionary<string, List<string>> Written()
        {
            lock (_lock)
            {
                return Records().ToDictionary(p => p.Key, p => p.Value.Written ?? new List<string>());
            }
        }

        /// <summary>
        /// After a restore: what was written into Jellyfin's cast is a fact of this server, that the backup does not know. Without
        /// it, the people linked since the backup would pass for typed by hand, and stay on their video for good.
        /// </summary>
        public void KeepWritten(Dictionary<string, List<string>> written)
        {
            lock (_lock)
            {
                var records = Records();
                if (_unreadable)
                {
                    return;
                }

                var changed = false;
                foreach (var (key, names) in written)
                {
                    if (!records.TryGetValue(key, out var record))
                    {
                        if (names.Count == 0)
                        {
                            continue;
                        }

                        records[key] = record = new AlbumCastRecord();
                    }

                    if (!names.SequenceEqual(record.Written ?? new List<string>()))
                    {
                        record.Written = names;
                        changed = true;
                    }
                }

                if (changed)
                {
                    Save(records);
                }
            }
        }

        private void Save(Dictionary<string, AlbumCastRecord> records)
        {
            var path = FilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(records));
            File.Move(tmp, path, true);
            _stamp = File.GetLastWriteTimeUtc(path);
        }
    }
}
