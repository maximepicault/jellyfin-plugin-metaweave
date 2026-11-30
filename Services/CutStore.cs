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

    /// <summary>A cut asked for and not finished: they are made one after the other, in this order</summary>
    public class QueuedCut
    {
        public string Id { get; set; }

        public string EpisodeId { get; set; }

        public string Path { get; set; }

        /// <summary>"Series S01E02"</summary>
        public string Label { get; set; }

        public string Mode { get; set; }

        /// <summary>The passage as asked (a fast cut is bound to keyframes when it is made)</summary>
        public double Start { get; set; }

        public double End { get; set; }

        /// <summary>The file as it was when the cut was asked: another one is left alone</summary>
        public long Size { get; set; }

        public long Ticks { get; set; }

        public DateTime AddedUtc { get; set; }
    }

    /// <summary>cuts.json and cut-queue.json in the plugin's data folder. Every value handed out is a copy.</summary>
    public class CutStore
    {
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions { WriteIndented = true };

        private readonly object _lock = new object();
        private readonly ILogger _logger;
        private List<CutRecord> _records;
        private List<QueuedCut> _queue;

        public CutStore(ILogger logger)
        {
            _logger = logger;
        }

        private static string DataFolder => Plugin.Instance?.DataFolderPath
            ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "custom-metadata");

        private static string DataFile => System.IO.Path.Combine(DataFolder, "cuts.json");

        private static string QueueFile => System.IO.Path.Combine(DataFolder, "cut-queue.json");

        public List<QueuedCut> Queue()
        {
            lock (_lock)
            {
                return LoadQueue().ToList();
            }
        }

        public void Add(QueuedCut cut)
        {
            lock (_lock)
            {
                LoadQueue().Add(cut);
                WriteQueue();
            }
        }

        public bool Unqueue(string id)
        {
            lock (_lock)
            {
                if (LoadQueue().RemoveAll(q => string.Equals(q.Id, id, StringComparison.OrdinalIgnoreCase)) == 0)
                {
                    return false;
                }

                WriteQueue();
                return true;
            }
        }

        private List<QueuedCut> LoadQueue()
        {
            if (_queue != null)
            {
                return _queue;
            }

            try
            {
                if (File.Exists(QueueFile))
                {
                    _queue = JsonSerializer.Deserialize<List<QueuedCut>>(File.ReadAllText(QueueFile), Options);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                _logger.LogError(ex, "✂️ [CUT] ❌ cut-queue.json cannot be read: kept aside as cut-queue.json.bak");
                try { File.Copy(QueueFile, QueueFile + ".bak", true); } catch (IOException) { }
            }

            return _queue ??= new List<QueuedCut>();
        }

        private void WriteQueue()
        {
            Directory.CreateDirectory(DataFolder);
            var temp = QueueFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_queue, Options));
            File.Move(temp, QueueFile, true);
        }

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
