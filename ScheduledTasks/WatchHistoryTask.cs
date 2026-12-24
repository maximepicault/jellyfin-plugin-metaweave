using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.CustomMetadata.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.CustomMetadata.ScheduledTasks
{
    /// <summary>Scheduled task: copies what each user watched, before a new viewing or a deletion makes Jellyfin forget it</summary>
    public class WatchHistoryTask : IScheduledTask
    {
        private readonly WatchHistoryService _history;
        private readonly WatchMarksService _marks;

        public WatchHistoryTask(WatchHistoryService history, WatchMarksService marks)
        {
            _history = history;
            _marks = marks;
        }

        public string Name => "Enregistrer les bilans annuels";

        public string Key => "CustomMetadataWatchHistory";

        public string Description => "Garde ce que chaque utilisateur a regardé, année par année, pour « Mon année » : revoir ou supprimer une vidéo ne change plus les années passées. Remet aussi les « vu » perdus par un fichier ou un dossier renommé ou déplacé, reconnu par son identifiant {PREFIXE-ID} ou par son contenu.";

        public string Category => "Custom Metadata Provider";

        public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            // first: a renamed video has its state again when the years are read
            _marks.Pass(cancellationToken);
            _history.UpdateAll(progress, cancellationToken);
            return Task.CompletedTask;
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            // an interval also catches up after the server was off
            return new[] { new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(3).Ticks } };
        }
    }
}
