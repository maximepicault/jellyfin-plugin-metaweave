using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>A named intro (a studio logo, an opening): its clip and the series that use it</summary>
    public class IntroEntry
    {
        /// <summary>"N" format</summary>
        public string Id { get; set; }

        /// <summary>May be empty for an entry made before intros had names: the page then shows its series</summary>
        public string Name { get; set; }

        /// <summary>File name inside the clips folder; a new one at each upload or cut, so it also dates the results</summary>
        public string File { get; set; }

        public double DurationSeconds { get; set; }

        /// <summary>The intro is only searched in the first minutes of an episode; 0 = whole episode</summary>
        public int SearchMinutes { get; set; } = 10;

        /// <summary>Jellyfin ids ("N" format) of the series and seasons that use it</summary>
        public List<string> Targets { get; set; } = new List<string>();

        /// <summary>Searched in every series, those added later included</summary>
        public bool AllSeries { get; set; }

        public DateTime AddedUtc { get; set; }

        public IntroEntry Clone()
        {
            var copy = (IntroEntry)MemberwiseClone();
            copy.Targets = new List<string>(Targets ?? new List<string>());
            return copy;
        }
    }

    /// <summary>What is known of one intro in one episode</summary>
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

        [JsonIgnore]
        public bool HasUserChoice => Ignored || (ManualStart != null && ManualEnd != null);

        public IntroResult Clone() => (IntroResult)MemberwiseClone();
    }

    /// <summary>
    /// intros.json (intros and what was found, per episode and intro) and the intro-clips/ folder, under the plugin's data
    /// folder. Every value handed out is a copy.
    /// </summary>
    public class IntroStore
    {
        /// <summary>Key of a correction kept from the first format, waiting to be given to the episode's intro</summary>
        private const string Unassigned = "";

        /// <summary>First format: one unnamed clip per series or season</summary>
        private sealed class FirstReference
        {
            public string ItemId { get; set; }

            public string File { get; set; }

            public double DurationSeconds { get; set; }

            public int SearchMinutes { get; set; } = 10;

            public DateTime AddedUtc { get; set; }
        }

        private sealed class Data
        {
            public List<IntroEntry> Intros { get; set; } = new List<IntroEntry>();

            /// <summary>Episode id → intro id → result</summary>
            public Dictionary<string, Dictionary<string, IntroResult>> Results { get; set; } = new Dictionary<string, Dictionary<string, IntroResult>>();

            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public List<FirstReference> References { get; set; }

            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public Dictionary<string, IntroResult> Episodes { get; set; }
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

        public string ClipPath(IntroEntry intro) => System.IO.Path.Combine(ClipsFolder, System.IO.Path.GetFileName(intro.File));

        private static string Key(Guid id) => id.ToString("N");

        public List<IntroEntry> Intros()
        {
            lock (_lock)
            {
                return Load().Intros.Select(i => i.Clone()).ToList();
            }
        }

        public IntroEntry Intro(string id)
        {
            lock (_lock)
            {
                return Load().Intros.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase))?.Clone();
            }
        }

        /// <summary>Adds or replaces an intro (same id) and removes a clip file it no longer uses</summary>
        public void Save(IntroEntry intro)
        {
            lock (_lock)
            {
                var data = Load();
                var index = data.Intros.FindIndex(i => string.Equals(i.Id, intro.Id, StringComparison.OrdinalIgnoreCase));
                var replaced = index < 0 ? null : data.Intros[index].File;
                if (index < 0)
                {
                    data.Intros.Add(intro.Clone());
                }
                else
                {
                    data.Intros[index] = intro.Clone();
                }

                Write();
                if (replaced != null && replaced != intro.File)
                {
                    DeleteClip(replaced);
                }
            }
        }

        /// <summary>Removes an intro, its clip and everything known about it</summary>
        public bool Remove(string id)
        {
            lock (_lock)
            {
                var data = Load();
                var intro = data.Intros.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
                if (intro == null)
                {
                    return false;
                }

                data.Intros.Remove(intro);
                foreach (var episode in data.Results.Keys.ToList())
                {
                    Drop(data, episode, intro.Id);
                }

                Write();
                DeleteClip(intro.File);
                return true;
            }
        }

        public IntroResult Result(Guid episodeId, string introId)
        {
            lock (_lock)
            {
                return Load().Results.TryGetValue(Key(episodeId), out var results) && results.TryGetValue(introId, out var result)
                    ? result.Clone()
                    : null;
            }
        }

        /// <summary>Changes one entry (created when missing); an entry left with nothing is removed</summary>
        public IntroResult Update(Guid episodeId, string introId, Action<IntroResult> change)
        {
            lock (_lock)
            {
                var data = Load();
                var key = Key(episodeId);
                var existing = data.Results.TryGetValue(key, out var results) && results.TryGetValue(introId, out var found) ? found : null;
                var result = existing?.Clone() ?? new IntroResult();
                change(result);
                if (result.ClipFile == null && result.Error == null && !result.HasUserChoice)
                {
                    if (existing == null)
                    {
                        return result;
                    }

                    Drop(data, key, introId);
                }
                else
                {
                    if (results == null)
                    {
                        data.Results[key] = results = new Dictionary<string, IntroResult>();
                    }

                    results[introId] = result;
                }

                Write();
                return result.Clone();
            }
        }

        /// <summary>Forgets what was found for one intro in episodes that no longer use it (corrections included)</summary>
        public void Clear(IEnumerable<Guid> episodeIds, string introId)
        {
            lock (_lock)
            {
                var data = Load();
                var changed = false;
                foreach (var id in episodeIds)
                {
                    changed |= Drop(data, Key(id), introId);
                }

                if (changed)
                {
                    Write();
                }
            }
        }

        /// <summary>Jellyfin drops an episode's segments: forget its detections, keep what the administrator typed</summary>
        public void Forget(Guid episodeId)
        {
            lock (_lock)
            {
                var data = Load();
                var key = Key(episodeId);
                if (!data.Results.TryGetValue(key, out var results))
                {
                    return;
                }

                foreach (var introId in results.Keys.ToList())
                {
                    var result = results[introId];
                    result.ClipFile = null;
                    result.Error = null;
                    if (!result.HasUserChoice)
                    {
                        Drop(data, key, introId);
                    }
                }

                Write();
            }
        }

        /// <summary>Gives a correction kept from the first format to the intro that now covers the episode</summary>
        public void Adopt(Guid episodeId, string introId)
        {
            lock (_lock)
            {
                var data = Load();
                var key = Key(episodeId);
                if (data.Results.TryGetValue(key, out var results) && results.Remove(Unassigned, out var kept))
                {
                    results.TryAdd(introId, kept);
                    Write();
                }
            }
        }

        private static bool Drop(Data data, string episodeKey, string introId)
        {
            if (!data.Results.TryGetValue(episodeKey, out var results) || !results.Remove(introId))
            {
                return false;
            }

            if (results.Count == 0)
            {
                data.Results.Remove(episodeKey);
            }

            return true;
        }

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

        /// <summary>Reads intros.json again at the next call: a backup was restored over it</summary>
        public void Forget()
        {
            lock (_lock)
            {
                _data = null;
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
            _data.Intros ??= new List<IntroEntry>();
            _data.Results ??= new Dictionary<string, Dictionary<string, IntroResult>>();
            if (_data.References != null || _data.Episodes != null)
            {
                Convert(_data);
            }

            return _data;
        }

        /// <summary>First format → named intros: one per former clip, its series or season as target</summary>
        private void Convert(Data data)
        {
            System.IO.File.Copy(DataFile, DataFile + ".v1.bak", true);
            foreach (var old in data.References ?? new List<FirstReference>())
            {
                data.Intros.Add(new IntroEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    File = old.File,
                    DurationSeconds = old.DurationSeconds,
                    SearchMinutes = old.SearchMinutes,
                    Targets = new List<string> { old.ItemId },
                    AddedUtc = old.AddedUtc
                });
            }

            foreach (var (episode, result) in data.Episodes ?? new Dictionary<string, IntroResult>())
            {
                var intro = data.Intros.FirstOrDefault(i => i.File == result.ClipFile);
                if (intro != null || result.HasUserChoice)
                {
                    data.Results[episode] = new Dictionary<string, IntroResult> { [intro?.Id ?? Unassigned] = result };
                }
            }

            data.References = null;
            data.Episodes = null;
            Write();
            _logger.LogInformation("⏭️ [INTRO] intros.json converted ({Count} intros), the former one kept as intros.json.v1.bak", data.Intros.Count);
        }

        private void Write()
        {
            Directory.CreateDirectory(DataFolder);
            var temp = DataFile + ".tmp";
            System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(_data, Options));
            System.IO.File.Move(temp, DataFile, true);
        }
    }
}
