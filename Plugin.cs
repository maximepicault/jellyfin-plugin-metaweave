using System;
using System.Collections.Generic;
using System.Globalization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.CustomMetadata
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        private readonly IServerConfigurationManager _server;

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, IServerConfigurationManager server)
            : base(applicationPaths, xmlSerializer)
        {
            _server = server;
            Instance = this;
        }

        /// <summary>
        /// Jellyfin's display language (Dashboard, General). NOT CultureInfo.CurrentCulture: that one follows the browser that sent
        /// the request, or the machine for a scheduled task, so the same text would be read in two ways.
        /// </summary>
        public CultureInfo DisplayCulture
        {
            get
            {
                try
                {
                    return CultureInfo.GetCultureInfo(_server.Configuration.UICulture ?? string.Empty);
                }
                catch (CultureNotFoundException)
                {
                    return CultureInfo.InvariantCulture;
                }
            }
        }

        public override string Name => "Custom Metadata Provider";

        public override Guid Id => Guid.Parse("12345678-1234-1234-1234-123456789abc");

        public override string Description => "Fetch metadata from your custom API with configurable JSON field mapping";

        public static Plugin Instance { get; private set; }

        public IEnumerable<PluginPageInfo> GetPages()
        {
            // The first three pages have a shortcut in the "Extensions" section of the left menu (EnableInMainMenu).
            // WATCH THE ORDER: jellyfin-web 10.11 (findBestConfigurationPage) opens, as the plugin's settings page, the FIRST
            // page flagged EnableInMainMenu in the order the server returns. The configuration page must therefore stay first,
            // otherwise clicking the plugin would open "Personnes" or "Épisodes manquants" instead.
            return new[]
            {
                new PluginPageInfo
                {
                    Name = Name,
                    DisplayName = "Custom Metadata",
                    EnableInMainMenu = true,
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.config.html"
                },
                new PluginPageInfo
                {
                    // "Missing episodes" screen (also linked from the top of the configuration page)
                    Name = "CustomMetadataMissingEpisodes",
                    DisplayName = "Épisodes manquants",
                    EnableInMainMenu = true,
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.missing.html"
                },
                new PluginPageInfo
                {
                    // "People" screen: the cast directory (also linked from the top of the configuration page)
                    Name = "CustomMetadataPeople",
                    DisplayName = "Personnes",
                    EnableInMainMenu = true,
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.people.html"
                },
                new PluginPageInfo
                {
                    // "Studios" screen: their logos, texts and codes. Reached from the tab bar, not from the left menu.
                    Name = "CustomMetadataStudios",
                    DisplayName = "Studios",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.studios.html"
                },
                new PluginPageInfo
                {
                    // "Intros" screen: intro clips of series and what was found in their episodes. Reached from the tab bar, not from the left menu.
                    Name = "CustomMetadataIntros",
                    DisplayName = "Intros",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.intros.html"
                },
                new PluginPageInfo
                {
                    // "Diagnostic" screen: why an element is not enriched. Reached from the tab bar of the other pages,
                    // not from the left menu (three shortcuts are enough there).
                    Name = "CustomMetadataDiagnostic",
                    DisplayName = "Diagnostic",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.diagnostic.html"
                },
                new PluginPageInfo
                {
                    // "Genres et tags" screen: rules on the terms given to Jellyfin. Reached from the tab bar, not from the left menu.
                    Name = "CustomMetadataTaxonomy",
                    DisplayName = "Genres et tags",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.taxonomy.html"
                },
                new PluginPageInfo
                {
                    // "Téléchargements" screen: follow-up of the automatic video downloads. Reached from the tab bar, not from the left menu.
                    Name = "CustomMetadataDownloads",
                    DisplayName = "Téléchargements",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.downloads.html"
                },
                new PluginPageInfo
                {
                    // "Relier les anciens « vu »" screen: opened from the Diagnostic page only, no tab of its own.
                    Name = "CustomMetadataWatchLinks",
                    DisplayName = "Relier les anciens « vu »",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.watch-links.html"
                },
                new PluginPageInfo
                {
                    // "À faire" screen: what waits for the administrator. First tab of the bar, but not the first page here (see above).
                    Name = "CustomMetadataTodo",
                    DisplayName = "À faire",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.todo.html"
                }
            };
        }
    }
}
