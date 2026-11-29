using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>The intro clip given to a series or a season</summary>
    public class IntroReference
    {
        /// <summary>Jellyfin id of the series or season ("N" format)</summary>
        public string ItemId { get; set; }

        /// <summary>File name inside the clips folder; a new one at each upload, so it also dates the results</summary>
        public string File { get; set; }

        public double DurationSeconds { get; set; }

        /// <summary>The intro is only searched in the first minutes of an episode; 0 = whole episode</summary>
        public int SearchMinutes { get; set; } = 10;

        public DateTime AddedUtc { get; set; }
    }

    /// <summary>What is known about the intro of one episode</summary>
    public class IntroResult
    {
        // Detection, valid for one clip, one search length and one version of the episode's file
        public string ClipFile { get; set; }

        /// <summary><see cref="IntroDetector.Method"/> of the detection</summary>
        public int Method { get; set; }

        public int SearchMinutes { get; set; }

        public string Path { get; set; }

        public long FileSize { get; set; }

        public long FileTicks { get; set; }

        public bool Found { get; set; }

        public double Start { get; set; }

        public double End { get; set; }

        /// <summary>How alike the sounds are (1 = identical)</summary>
        public double Likeness { get; set; }

        public bool PlacedOnPicture { get; set; }

        /// <summary>Message of the last failed detection (retried next time)</summary>
        public string Error { get; set; }

        // The administrator's choice, which wins over the detection
        public double? ManualStart { get; set; }

        public double? ManualEnd { get; set; }

        public bool Ignored { get; set; }

        public bool HasUserChoice => Ignored || (ManualStart != null && ManualEnd != null);

        public IntroResult Clone() => (IntroResult)MemberwiseClone();
    }

    /// <summary>
    /// intros.json (clips and results) and the intro-clips/ folder, under the plugin's data folder. Every value
    /// handed out is a copy.
    /// </summary>
    public class IntroStore
    {
        private sealed class Data
        {
            public List<IntroReference> References { get; set; } = new List<IntroReference>();

            public Dictionary<string, IntroResult> Episodes { get; set; } = new Dictionary<string, IntroResult>();
        }

        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions { WriteIndented = true };

        private readonly object _lock = new object();
        private readonly ILogger _logger;
        private Data _data;

        public IntroStore(ILogger logger)
        {
            _logger = logger;
        }

        private static string DataFolder => Plugin.Instance?.DataFolderPath
            ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "custom-metadata");

        private static string DataFile => System.IO.Path.Combine(DataFolder, "intros.json");

        public string ClipsFolder => System.IO.Path.Combine(DataFolder, "intro-clips");

        public string ClipPath(IntroReference reference) => System.IO.Path.Combine(ClipsFolder, System.IO.Path.GetFileName(reference.File));

        private static string Key(Guid id) => id.ToString("N");

        public List<IntroReference> References()
        {
            lock (_lock)
            {
                return Load().References.Select(Copy).ToList();
            }
        }

        public IntroReference Reference(Guid itemId)
        {
            lock (_lock)
            {
                var found = Load().References.FirstOrDefault(r => string.Equals(r.ItemId, Key(itemId), StringComparison.OrdinalIgnoreCase));
                return found == null ? null : Copy(found);
            }
        }

        /// <summary>Adds or replaces the clip of a series or season and removes the replaced file</summary>
        public void SetReference(IntroReference reference)
        {
            lock (_lock)
            {
                var data = Load();
                var old = data.References.Where(r => string.Equals(r.ItemId, reference.ItemId, StringComparison.OrdinalIgnoreCase)).ToList();
                data.References.RemoveAll(old.Contains);
                data.References.Add(Copy(reference));
                Save();
                foreach (var previous in old.Where(p => p.File != reference.File))
                {
                    DeleteClip(previous.File);
                }
            }
        }

        public bool RemoveReference(Guid itemId)
        {
            lock (_lock)
            {
                var data = Load();
                var old = data.References.Where(r => string.Equals(r.ItemId, Key(itemId), StringComparison.OrdinalIgnoreCase)).ToList();
                if (old.Count == 0)
                {
                    return false;
                }

                data.References.RemoveAll(old.Contains);
                Save();
                foreach (var previous in old)
                {
                    DeleteClip(previous.File);
                }

                return true;
            }
        }

        public IntroResult Result(Guid episodeId)
        {
            lock (_lock)
            {
                return Load().Episodes.TryGetValue(Key(episodeId), out var result) ? result.Clone() : null;
            }
        }

        /// <summary>Changes one episode's entry (created when missing); an entry left with nothing is removed</summary>
        public IntroResult Update(Guid episodeId, Action<IntroResult> change)
        {
            lock (_lock)
            {
                var data = Load();
                var key = Key(episodeId);
                var result = data.Episodes.TryGetValue(key, out var existing) ? existing.Clone() : new IntroResult();
                change(result);
                if (result.ClipFile == null && result.Error == null && !result.HasUserChoice)
                {
                    data.Episodes.Remove(key);
                }
                else
                {
                    data.Episodes[key] = result;
                }

                Save();
                return result.Clone();
            }
        }

        private static IntroReference Copy(IntroReference r) => new IntroReference
        {
            ItemId = r.ItemId,
            File = r.File,
            DurationSeconds = r.DurationSeconds,
            SearchMinutes = r.SearchMinutes,
            AddedUtc = r.AddedUtc
        };

        private void DeleteClip(string file)
        {
            try
            {
                System.IO.File.Delete(System.IO.Path.Combine(ClipsFolder, System.IO.Path.GetFileName(file)));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.LogWarning("⏭️ [INTRO] ⚠️ Old clip {File} not removed: {Error}", file, ex.Message);
            }
        }

        private Data Load()
        {
            if (_data != null)
            {
                return _data;
            }

            try
            {
                if (System.IO.File.Exists(DataFile))
                {
                    _data = JsonSerializer.Deserialize<Data>(System.IO.File.ReadAllText(DataFile), Options);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                _logger.LogError(ex, "⏭️ [INTRO] ❌ intros.json cannot be read: kept aside as intros.json.bak");
                try { System.IO.File.Copy(DataFile, DataFile + ".bak", true); } catch (IOException) { }
            }

            _data ??= new Data();
            _data.References ??= new List<IntroReference>();
            _data.Episodes ??= new Dictionary<string, IntroResult>();
            return _data;
        }

        private void Save()
        {
            Directory.CreateDirectory(DataFolder);
            var temp = DataFile + ".tmp";
            System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(_data, Options));
            System.IO.File.Move(temp, DataFile, true);
        }
    }
}
