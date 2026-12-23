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
