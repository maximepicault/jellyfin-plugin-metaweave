using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata.Services
{
    /// <summary>The picture chosen for a genre or a tag: the backdrop of an item, the picture of an episode, or an uploaded image</summary>
    public class TermImage
    {
        /// <summary>"genre" or "tag"</summary>
        public string Kind { get; set; }

        public string Name { get; set; }

        /// <summary>Item whose backdrop (or episode picture, see <see cref="Thumb"/>) stands for the term</summary>
        public Guid? ItemId { get; set; }

        /// <summary>The item is an episode and its own picture is used, not a backdrop</summary>
        public bool Thumb { get; set; }

        /// <summary>File name of an uploaded image (served by CustomMetadata/Taxonomy/Image/{file})</summary>
        public string File { get; set; }
    }

    public class TermImageFile
    {
        public List<TermImage> Images { get; set; } = new List<TermImage>();
    }

    /// <summary>
    /// Pictures chosen by hand for genres and tags, stored in DataFolderPath/term-images.json. A term without one gets an
    /// automatic picture (see LibraryIndexQuery.Pictures). Names match as in TaxonomyStore.Key (case and accents ignored).
    /// </summary>
    public class TermImageStore
    {
        /// <summary>Data id of the uploaded images, stored like those of local sources</summary>
        public const string ImagesDataId = "term-images";

        private readonly ILogger _logger;
        private readonly LocalSourceStore _images;
        private readonly object _lock = new object();
        private Dictionary<string, TermImage> _cached;

        public TermImageStore(ILogger logger, LocalSourceStore images)
        {
            _logger = logger;
            _images = images;
        }

        private static string FilePath()
        {
            var root = Plugin.Instance?.DataFolderPath ?? Path.Combine(Path.GetTempPath(), "CustomMetadata");
            return Path.Combine(root, "term-images.json");
        }

        private static string KeyOf(string kind, string name) => kind + "|" + TaxonomyStore.Key(name);

        /// <summary>The chosen pictures by "kind|key". The dictionary is replaced, never changed, on a write.</summary>
        public IReadOnlyDictionary<string, TermImage> All()
        {
            lock (_lock)
            {
                return Load();
            }
        }

        public TermImage Find(IReadOnlyDictionary<string, TermImage> all, string kind, string name)
            => all.TryGetValue(KeyOf(kind, name), out var image) ? image : null;

        private Dictionary<string, TermImage> Load()
        {
            if (_cached != null)
            {
                return _cached;
            }

            var path = FilePath();
            var file = new TermImageFile();
            if (File.Exists(path))
            {
                try
                {
                    file = JsonSerializer.Deserialize<TermImageFile>(File.ReadAllText(path)) ?? new TermImageFile();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "🏷️ [TERM IMAGES] ❌ Cannot read {Path}", path);
                    // not cached: a later write must not replace a file that could not be read
                    return new Dictionary<string, TermImage>();
                }
            }

            var all = new Dictionary<string, TermImage>();
            foreach (var image in file.Images ?? new List<TermImage>())
            {
                all[KeyOf(image.Kind, image.Name)] = image;
            }

            return _cached = all;
        }

        /// <summary>Reads term-images.json again at the next call: a backup was restored over it</summary>
        public void Forget()
        {
            lock (_lock)
            {
                _cached = null;
            }
        }

        /// <summary>Chooses the picture of a term; null goes back to the automatic one</summary>
        public void Set(string kind, string name, TermImage image)
        {
            lock (_lock)
            {
                var all = new Dictionary<string, TermImage>(Load());
                if (_cached == null && File.Exists(FilePath()))
                {
                    throw new IOException("term-images.json cannot be read");
                }

                if (image == null)
                {
                    all.Remove(KeyOf(kind, name));
                }
                else
                {
                    image.Kind = kind;
                    image.Name = name.Trim();
                    all[KeyOf(kind, name)] = image;
                }

                var path = FilePath();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(new TermImageFile { Images = all.Values.ToList() }, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, path, true);
                _cached = all;
                // images replaced or removed are deleted after a day
                _images.PruneImages(ImagesDataId, all.Values.Where(i => i.File != null).Select(i => LocalSourceStore.ImageUrlPrefix + ImagesDataId + "/" + i.File));
            }

            _logger.LogInformation("🏷️ [TERM IMAGES] 🖼️ {Kind} « {Name} » : {Choice}", kind, name, image == null ? "automatic" : image.File ?? image.ItemId?.ToString());
        }
    }
}
