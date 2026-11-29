using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.CustomMetadata.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>A video the plugin cut</summary>
    public class CutRecord
    {
        /// <summary>Renaming the files: if the server stops here, the next start puts the original back</summary>
        public const string Swapping = "swapping";

        /// <summary>Cut, the original kept until the administrator validates or restores</summary>
        public const string Cut = "cut";

        /// <summary>Original deleted; kept because the source's chapters still refer to the former video</summary>
        public const string Validated = "validated";

        public string Id { get; set; }

        public string EpisodeId { get; set; }

        public string Path { get; set; }

        public string State { get; set; }

        /// <summary>"fast" or "precise" (the cut waiting for validation)</summary>
        public string Mode { get; set; }

        /// <summary>The passage removed by the cut waiting for validation</summary>
        public double Start { get; set; }

        public double End { get; set; }

        /// <summary>Passages removed by earlier, validated cuts, in the order they were made</summary>
        public List<Removal> Earlier { get; set; } = new List<Removal>();

        public DateTime CutUtc { get; set; }

        public long OriginalSize { get; set; }

        public long OriginalTicks { get; set; }

        /// <summary>The cut file as written: anything else at its path is not the plugin's work</summary>
        public long Size { get; set; }

        public long Ticks { get; set; }

        /// <summary>Subtitle files beside the video that were moved (their originals are kept with the same suffix)</summary>
        public List<string> Sidecars { get; set; } = new List<string>();

        /// <summary>Every passage removed from the first original to the current file</summary>
        public IEnumerable<Removal> Removals() => State == Validated ? Earlier : Earlier.Append(new Removal(Start, End));

        public CutRecord Clone()
        {
            var copy = (CutRecord)MemberwiseClone();
            copy.Earlier = new List<Removal>(Earlier ?? new List<Removal>());
            copy.Sidecars = new List<string>(Sidecars ?? new List<string>());
            return copy;
        }
    }

    /// <summary>cuts.json in the plugin's data folder. Every value handed out is a copy.</summary>
    public class CutStore
    {
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions { WriteIndented = true };

        private readonly object _lock = new object();
        private readonly ILogger _logger;
        private List<CutRecord> _records;

        public CutStore(ILogger logger)
        {
            _logger = logger;
        }

        private static string DataFolder => Plugin.Instance?.DataFolderPath
            ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "custom-metadata");

        private static string DataFile => System.IO.Path.Combine(DataFolder, "cuts.json");

        public List<CutRecord> Records()
        {
            lock (_lock)
            {
                return Load().Select(r => r.Clone()).ToList();
            }
        }

        public CutRecord Find(string id)
        {
            lock (_lock)
            {
                return Load().FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase))?.Clone();
            }
        }

        public CutRecord ForPath(string path)
        {
            lock (_lock)
            {
                return Load().FirstOrDefault(r => string.Equals(r.Path, path, StringComparison.Ordinal))?.Clone();
            }
        }

        public void Save(CutRecord record)
        {
            lock (_lock)
            {
                var records = Load();
                records.RemoveAll(r => string.Equals(r.Id, record.Id, StringComparison.OrdinalIgnoreCase));
                records.Add(record.Clone());
                Write();
            }
        }

        public void Remove(string id)
        {
            lock (_lock)
            {
                if (Load().RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) > 0)
                {
                    Write();
                }
            }
        }

        /// <summary>
        /// Time codes given for the former video, moved to the current one; unchanged when the plugin did not cut this file
        /// (or when another file took its place)
        /// </summary>
        public List<ChapterMark> Move(string path, List<ChapterMark> marks)
        {
            var record = ForPath(path);
            if (record == null || record.State == CutRecord.Swapping || !File.Exists(path) || new FileInfo(path).Length != record.Size)
            {
                return marks;
            }

            var removals = record.Removals().ToList();
            return marks.Select(m => new ChapterMark
                {
                    Title = m.Title,
                    Seconds = CutMath.Map(m.Seconds, removals),
                    EndSeconds = m.EndSeconds == null ? null : CutMath.Map(m.EndSeconds.Value, removals)
                })
                // Chapters that were wholly inside the passage now share their start with the next one: the last wins
                .GroupBy(m => Math.Round(m.Seconds, 1))
                .Select(g => g.Last())
                .ToList();
        }

        private List<CutRecord> Load()
        {
            if (_records != null)
            {
                return _records;
            }

            try
            {
                if (File.Exists(DataFile))
                {
                    _records = JsonSerializer.Deserialize<List<CutRecord>>(File.ReadAllText(DataFile), Options);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                _logger.LogError(ex, "✂️ [CUT] ❌ cuts.json cannot be read: kept aside as cuts.json.bak");
                try { File.Copy(DataFile, DataFile + ".bak", true); } catch (IOException) { }
            }

            return _records ??= new List<CutRecord>();
        }

        private void Write()
        {
            Directory.CreateDirectory(DataFolder);
            var temp = DataFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_records, Options));
            File.Move(temp, DataFile, true);
        }
    }
}
