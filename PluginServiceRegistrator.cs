using System.Net.Http;
using Jellyfin.Plugin.CustomMetadata.Api;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.CustomMetadata
{
    /// <summary>
    /// Registers the plugin's services in Jellyfin's DI container (discovered automatically).
    /// One single cache / API client / resolver instance for the whole plugin: the providers,
    /// the scheduled task and the controller receive them by injection instead of each creating their own.
    /// The helpers take a non-generic ILogger: each gets the typed logger of its own class
    /// (log category = CustomApiClient, MetadataCacheService…); the emoji tags stay the same.
    /// </summary>
    public class PluginServiceRegistrator : IPluginServiceRegistrator
    {
        public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
        {
            serviceCollection.AddSingleton(sp => new MetadataCacheService(
                sp.GetRequiredService<IMemoryCache>(),
                sp.GetRequiredService<ILogger<MetadataCacheService>>()));

            serviceCollection.AddSingleton(sp => new LocalSourceStore(
                sp.GetRequiredService<ILogger<LocalSourceStore>>(),
                () => sp.GetRequiredService<PeopleStore>(),
                () => sp.GetRequiredService<IServerApplicationHost>().GetLocalApiUrl("127.0.0.1")));

            serviceCollection.AddSingleton(sp => new PeopleStore(
                sp.GetRequiredService<ILogger<PeopleStore>>(),
                sp.GetRequiredService<LocalSourceStore>(),
                () => sp.GetRequiredService<IServerApplicationHost>().GetLocalApiUrl("127.0.0.1")));

            // Calls that carry a source's API key: a redirect must not take it to another host
            serviceCollection.AddTransient<SourceRedirectHandler>();
            serviceCollection.AddHttpClient(SourceRedirectHandler.ClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false })
                .AddHttpMessageHandler<SourceRedirectHandler>();

            // Preview videos: redirects are followed by the controller, which chooses the headers of each host
            serviceCollection.AddHttpClient(PreviewController.NoRedirectClient).ConfigurePrimaryHttpMessageHandler(
                () => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All });

            // Projection theme: adds its script to jellyfin-web's page when EnableThemeScript is on (ThemeScriptMiddleware)
            serviceCollection.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, ThemeScriptStartupFilter>();

            // Photo libraries' pictures made in advance (scheduled task "ImagePreparationTask")
            serviceCollection.AddSingleton(sp => new ImagePreparationService(
                sp.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>(),
                sp.GetRequiredService<MediaBrowser.Controller.Drawing.IImageProcessor>(),
                sp.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>(),
                sp.GetRequiredService<ILogger<ImagePreparationService>>()));

            // Projection theme's filtered lists: filtering, counts and paging on the server (LibraryIndexController)
            serviceCollection.AddSingleton<LibraryIndexService>();
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<LibraryIndexService>());

            // « Mon année »: what each user watched, kept year by year (WatchHistoryTask, DiscoverController)
            serviceCollection.AddSingleton<WatchHistoryService>();
            // Watched states kept under the files' tags or content, put back after a rename
            serviceCollection.AddSingleton<MediaPrints>();
            serviceCollection.AddSingleton<WatchMarksService>();
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<WatchMarksService>());
            serviceCollection.AddSingleton<WatchTraces>();
            serviceCollection.AddSingleton<WatchLinksService>();
            serviceCollection.AddSingleton<WatchRepairService>();
            serviceCollection.AddScoped<MediaBrowser.Controller.Events.IEventConsumer<Jellyfin.Data.Events.Users.UserDeletedEventArgs>, WatchHistoryUserDeleted>();

            // Episode photo gallery: numbered folders and local "Photo" images, thumbnails, signed links for the image search
            serviceCollection.AddSingleton<EpisodeAlbumPhotos>();
            serviceCollection.AddSingleton<EpisodeAlbumSync>();
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<EpisodeAlbumSync>());
            serviceCollection.AddSingleton<EpisodePhotoService>();
            serviceCollection.AddSingleton<EpisodePhotoThumbnails>();
            serviceCollection.AddSingleton<EpisodePhotoLinks>();
            serviceCollection.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, EpisodePhotoDownloadStartupFilter>();

            serviceCollection.AddSingleton<PersonNetworkStore>();
            // Lets the person-network link providers answer their real names once Jellyfin has sorted them (see PersonNetworkUrlProvider.Ready)
            serviceCollection.AddHostedService<Providers.PersonNetworkReadyService>();

            // "Dump" sources: one catalogue downloaded once, served entry by entry and matched against file names
            serviceCollection.AddSingleton(sp => new DumpStore(
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<ILogger<DumpStore>>()));

            serviceCollection.AddSingleton(sp => new CustomApiClient(
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<ILogger<CustomApiClient>>(),
                sp.GetRequiredService<MetadataCacheService>(),
                sp.GetRequiredService<LocalSourceStore>(),
                sp.GetRequiredService<DumpStore>(),
                sp.GetRequiredService<StudioStore>()));

            // Studios: the directory (logos, codes of each source), also reachable as StudioStore.Current by the static helpers,
            // and what it does to the library
            serviceCollection.AddSingleton(sp => new StudioStore(sp.GetRequiredService<ILogger<StudioStore>>(), sp.GetRequiredService<LocalSourceStore>()));
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<StudioStore>());
            serviceCollection.AddSingleton<StudioService>();
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<StudioService>());

            serviceCollection.AddSingleton(sp => new SourceResolver(
                sp.GetRequiredService<ILogger<SourceResolver>>()));

            // Photo albums and photos: which source answers for a folder or a file
            serviceCollection.AddSingleton(sp => new PhotoLibraryService(
                sp.GetRequiredService<CustomApiClient>(),
                sp.GetRequiredService<SourceResolver>(),
                sp.GetRequiredService<ILogger<PhotoLibraryService>>()));

            // People of albums, photos and videos: Jellyfin keeps none on the first two
            serviceCollection.AddSingleton(sp => new AlbumCastStore(sp.GetRequiredService<ILogger<AlbumCastStore>>()));
            serviceCollection.AddSingleton(sp => new AlbumCastService(
                sp.GetRequiredService<PhotoLibraryService>(),
                sp.GetRequiredService<SourceResolver>(),
                sp.GetRequiredService<LocalSourceStore>(),
                sp.GetRequiredService<CastOverlayStore>(),
                sp.GetRequiredService<PeopleStore>(),
                sp.GetRequiredService<AlbumCastStore>(),
                sp.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>(),
                sp.GetRequiredService<LibraryIndexService>(),
                sp.GetRequiredService<ILogger<AlbumCastService>>()));

            // Pictures chosen for genres and tags
            serviceCollection.AddSingleton(sp => new TermImageStore(sp.GetRequiredService<ILogger<TermImageStore>>(), sp.GetRequiredService<LocalSourceStore>()));

            // Rules on genres and tags: also reachable as TaxonomyStore.Current by the providers and static helpers
            serviceCollection.AddSingleton(sp => new TaxonomyStore(sp.GetRequiredService<ILogger<TaxonomyStore>>()));
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<TaxonomyStore>());

            serviceCollection.AddSingleton(sp => new CastOverlayStore(
                sp.GetRequiredService<ILogger<CastOverlayStore>>()));

            serviceCollection.AddSingleton(sp => new SourceRefreshService(
                sp.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>(),
                sp.GetRequiredService<MediaBrowser.Model.IO.IFileSystem>(),
                sp.GetRequiredService<ILogger<SourceRefreshService>>(),
                sp.GetRequiredService<CustomApiClient>(),
                sp.GetRequiredService<SourceResolver>(),
                sp.GetRequiredService<MediaBrowser.Controller.Providers.IProviderManager>(),
                sp.GetRequiredService<DumpStore>()));

            serviceCollection.AddSingleton<CastCatalog>();
            serviceCollection.AddSingleton<AlbumCatalog>();
            serviceCollection.AddSingleton<CastInheritance>();
            serviceCollection.AddSingleton<CastApplyService>();

            // Source option "download the videos": a background queue, one download at a time
            serviceCollection.AddSingleton(sp => new EpisodePositionService(
                sp.GetRequiredService<CustomApiClient>(),
                sp.GetRequiredService<SourceResolver>(),
                sp.GetRequiredService<ILogger<EpisodePositionService>>()));
            // Preview video of a real episode (its source's preview.url), for the theme's hover preview (PreviewController)
            serviceCollection.AddSingleton(sp => new EpisodePreviewService(
                sp.GetRequiredService<CustomApiClient>(),
                sp.GetRequiredService<SourceResolver>(),
                sp.GetRequiredService<LocalSourceStore>(),
                sp.GetRequiredService<ILogger<EpisodePreviewService>>()));
            // Preview clips built with ffmpeg for episodes without a source preview (PreviewClipsTask)
            serviceCollection.AddSingleton(sp => new PreviewClipService(
                sp.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>(),
                sp.GetRequiredService<MediaBrowser.Controller.MediaEncoding.IMediaEncoder>(),
                sp.GetRequiredService<EpisodePreviewService>(),
                sp.GetRequiredService<ILogger<PreviewClipService>>()));
            serviceCollection.AddSingleton<VideoDownloadService>();
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<VideoDownloadService>());

            // Intros: a clip per series or season, searched in the episodes and given to Jellyfin as "Intro" segments
            serviceCollection.AddSingleton(sp => new IntroStore(sp.GetRequiredService<ILogger<IntroStore>>()));
            serviceCollection.AddSingleton(sp => new IntroDetector(
                sp.GetRequiredService<MediaBrowser.Controller.MediaEncoding.IMediaEncoder>(),
                sp.GetRequiredService<ILogger<IntroDetector>>()));
            serviceCollection.AddSingleton(sp => new IntroService(
                sp.GetRequiredService<IntroStore>(),
                sp.GetRequiredService<IntroDetector>(),
                sp.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>(),
                () => sp.GetRequiredService<MediaBrowser.Controller.MediaSegments.IMediaSegmentManager>(),
                sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
                sp.GetRequiredService<ILogger<IntroService>>()));
            serviceCollection.AddSingleton<MediaBrowser.Controller.MediaSegments.IMediaSegmentProvider, Providers.IntroSegmentProvider>();

            // Cutting a passage out of an episode's file, only when the administrator asks (originals kept until validated)
            serviceCollection.AddSingleton(sp => new CutStore(sp.GetRequiredService<ILogger<CutStore>>()));
            serviceCollection.AddSingleton(sp => new EpisodeCutter(
                sp.GetRequiredService<MediaBrowser.Controller.MediaEncoding.IMediaEncoder>(),
                sp.GetRequiredService<ILogger<EpisodeCutter>>()));
            serviceCollection.AddSingleton(sp => new CutService(
                sp.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>(),
                sp.GetRequiredService<EpisodeCutter>(),
                sp.GetRequiredService<CutStore>(),
                sp.GetRequiredService<MediaBrowser.Controller.Session.ISessionManager>(),
                sp.GetRequiredService<MediaBrowser.Controller.Library.ILibraryMonitor>(),
                sp.GetRequiredService<MediaBrowser.Controller.MediaSegments.IMediaSegmentManager>(),
                sp.GetRequiredService<MediaBrowser.Controller.Trickplay.ITrickplayManager>(),
                sp.GetRequiredService<MediaBrowser.Model.IO.IFileSystem>(),
                sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
                sp.GetRequiredService<ILogger<CutService>>()));
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<CutService>());

            serviceCollection.AddSingleton<MissingEpisodeService>();
            serviceCollection.AddSingleton<TaxonomyService>();
            // Applies the rules to a managed item each time it is saved
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<TaxonomyService>());
            // Saves the chapters of episodes that have a file once their refresh is over
            serviceCollection.AddHostedService<ChapterService>();
            // Keeps the dump coverage screen's results until the dump, its settings or the library change
            serviceCollection.AddSingleton<DumpCoverageCache>();
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<DumpCoverageCache>());
            serviceCollection.AddSingleton<DumpCoverageService>();
            serviceCollection.AddSingleton<DiagnosticService>();
            serviceCollection.AddSingleton<QualityService>();
            serviceCollection.AddSingleton<BackupService>();
            serviceCollection.AddSingleton<AutoRefreshService>();
            // « À faire »: what the services above and the missing episodes have to say, in one list
            serviceCollection.AddSingleton<TodoService>();
            // Messages to the administrator: also listens to SourceHealth
            serviceCollection.AddSingleton<NotificationService>();
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<NotificationService>());
        }
    }
}
