# Maintenance: backup, source health, scheduled refresh, notifications, incomplete elements

REST: `Api/MaintenanceController` (administrators only). Pages: `config.html` (Réglages, cards, editor → Général) and `diagnostic.html`. Test: `tools/ui-test/maintenance-real.mjs <url> <out_dir> [api|ui]` (set `CM_UI_WORK` to also test a new missing episode).

**Backup (`BackupService`, log `🗄️ [BACKUP]`).**
- `GET CustomMetadata/Backup?videos=` returns a zip: `backup.json` (manifest), `configuration.xml`, `data/…`. The data set is the `Files` and `Folders` lists: **a new store of typed data must be added there.**
- Left out on purpose: caches, built clips, and what only describes this server's library or files (reports, `cuts.json`, `cast-backdrops.json`, `cast-inherited.json`).
- Restore has two steps: `POST Backup/Check` (body = the file) validates every entry and describes it, `POST Backup/Restore?id=` applies it. The replaced state is saved first in `DataFolderPath/backups/before-restore-*.zip` (five kept) and is restored through the same route.
- A store that caches without looking at the file's date needs a `Forget()` called there (`IntroStore`, `TermImageStore`).
- Refused while an analysis or a refresh runs. The file and the copies hold the API keys.

**Source health (`SourceHealth`, static, log `📶 [SOURCE HEALTH]`).** `ResilientHttp.GetStringAsync` records each real call; there is no probe. A 404/410 counts as an answer. A failed source test is not recorded (it runs with settings being typed). `FailuresBeforeAlert` (5) failures in a row raise `Changed`. Stored in `source-health.json`, at most every 30 s.

**A source that does not answer must never erase data (`KnownMetadata`, log `🛟`).** With `ReplaceAllMetadata`, Jellyfin empties an episode's synopsis and genres when the provider returns nothing, and a partial result (only a cast from the overlay) does the same. The series, season and episode providers pass an `unanswered` callback to `GetMetadataAsync` and complete the result with what the item holds. A new provider or call path must do the same.

**Scheduled refresh (`AutoRefreshService`, log `⏰ [AUTO REFRESH]`).** `SourceConfiguration.AutoRefreshDays` (0 = never); sources sharing a prefix run together at the shortest delay. Metadata only. Last runs in `auto-refresh.json`; a source that is down is tried again the next night.

**Notifications (`NotificationService`, log `🔔 [NOTIFY]`).** Types `discord`, `ntfy`, `json`. The address is a secret and never logged. Missing episodes: only seasons whose previous list was read are compared, so a first analysis or a source coming back is not news. Downloads: one message once the queue is empty.

**Incomplete elements (`QualityService`, log `🩺 [QUALITY]`).** Tagged series, seasons and episodes with a file; seasons are not asked for a date or a cast. The last scan stays in memory. « Compléter » and the theme's « Modifier dans le plugin » button leave `cm-open-source` = `{ prefix, node }` in `sessionStorage`; `config.html` opens the local source on that node (`openPendingNode`).

**Watched states after a rename (`WatchMarksService`, `Services/WatchMarks.cs`, log `🔁 [WATCH MARKS]`).**
- For Jellyfin another path is another item. It looks for the old state under the series id + season + episode number; measured on 12.4: a tagged file renamed alone keeps its state, a renamed season or series folder usually loses it, and another scan does not bring it back.
- The plugin keeps, in `watch-marks/{userId}.json`, one mark per item and user under the tags of its OWN name (`Video:dm-1+dm-2`, `Season:dm-a1`, `Series:dm-x`; only prefixes of the configured sources, since `{imdb-…}` or `{edition-…}` say nothing here). Videos: played, count, date, resume point, favourite. Seasons and series: favourite only, the rest comes from their episodes. No tag, no return.
- A user's change is noted from `UserDataSaved` (written 3 s later). A pass over the library (1 min after the start, 20 s after the last item added or removed and never during a scan, and in `WatchHistoryTask`) copies the states and, for each mark whose item is gone, gives it to an item with the same tags: the one whose path is the closest, one mark per item. A mark without a taker stays: the video may come back.
- « Non vu » is respected: only a user's own click empties a mark, an emptied one takes nothing back, and when a path used before returns, the state Jellyfin digs up for it is removed if it is older than that click. **A full pass never empties a mark**: a state missing in Jellyfin may just be the one it lost.
- Writes through `IUserDataManager.SaveUserData` (reason `Import`), never in the database (D005). Part of the backup; a deleted account takes its file with it.
- States lost before the plugin had a mark: see the repair below.
- Test: `tools/ui-test/watch-marks.mjs`. Pitfall for tests: Jellyfin reuses the internal number of a deleted user, and its cache then shows the new account the deleted one's states until a restart.

**States lost earlier (`WatchRepairService`, task « Retrouver les « vu » perdus », key `CustomMetadataWatchRepair`, no trigger: started by hand; log `🩹 [WATCH REPAIR]`).**
- Jellyfin keeps the states of a removed item under a placeholder item, by data key: the item's own id, and series id + season + episode number. **The numbered keys are never used**: numbers get given again, and a state would go to the wrong episode (the first version did use them).
- The item's id is a hash of its path; its name is not kept. So former paths and names are looked for; a path whose hash is there is a proof:
  0. `WatchTraces` reads what still ties the old id to a path or a name: Jellyfin's backups (`data/backups/*.zip`) and the copies of its database left by upgrades (`data/SQLiteBackups`, `library.db.old`…), its activity list (30 days by default, « X is playing Series - Episode on Y »), the Playback Reporting plugin's database, the years kept for « Mon année ». Read only (`immutable=1`); an unreadable source is skipped with a warning;
  1. every video path still in Jellyfin's logs, playlists and collections. For 0 and 1: the same tag, else the same title in the same series, else a title of 12 letters or more that no other video has (`TitleOf`: letters only, without tag, number, « E03 », « Saison 2 »);
  2. the same file name under former series and season folder names (`FormerNames`: without the tag, by the title, with the year; `Seasons`; series paths of the « Removing item » log lines);
  3. the same tag or title with any other number, in any season folder of the series, with or without the tag, and the usual ways to write the episode's title (`FormerFiles`).
- Left alone: an item its user has something on or marked unwatched, a title two videos share, a short title in another series. Copies with the same tag are one video: the closest path gets the state. The latest « non vu » wins over older states.
- What is left is counted per user in three parts: held by another video (same date: Jellyfin hands a state to the video that takes the same number), known by name but not found in the library (named in the log), without a trace.
- **By hand** (`WatchLinksService`, `watch-links.html`, opened from the Diagnostic page, administrators only): those known by name but not found are listed in `watch-links/{userId}.json` with a copy of their name and state, since Jellyfin's activity list and its set-aside states fade. The page shows the former names on the left, the videos of today on the right (those the user has something on last, marked « Déjà vu »): those of the series of the same name, or of the one an earlier link of that former series led to; else a search in the whole library (title, series, tag, no accents needed). A link gives the state with its real date. Several former names can go to one video (renamed several times): `Sum` puts their states together with what the user had (`WatchMarks.Combine`: latest date, highest count, nothing taken away), and `Before` keeps what an undo goes back to; « N'existe plus » only takes the name off the list; « Annuler » takes the state back unless the user did something with the video since. The next runs of the task keep the choices. Test: `watch-links.mjs`, 28 checks.
- Not found: a file whose tag AND title changed, or whose folder had a name neither in those sources nor guessable.
- Cost: about 30 s for a series of 1000 episodes in 10 seasons on half of 8 cores; at most 40 folders per series.
- The result is one line per user in the dashboard's activity (administrators see the name and the count, not the titles).
- Test: `tools/ui-test/watch-repair.mjs`.
