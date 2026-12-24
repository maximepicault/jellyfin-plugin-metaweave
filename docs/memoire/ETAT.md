# État du projet
Dernière mise à jour : 2026-12-24 (D063, studios: committed in 585d41d, not deployed; everything up to D062 is deployed in 317e18d; file condensed the same day, its former text is in git at 317e18d)

## Objectif
Jellyfin 12.4 (only, D026; 10.11.6 up to 0.0.8) metadata/image provider plugin (`Jellyfin.Plugin.CustomMetadata`, version 0.0.8 alpha) enriching media from user-configured sources (REST API, Local, People, Dump). The `{PREFIX-ID}` tag in a file or folder name selects the source.

## Fait
Commits, test results, known limits and what was not verified: in each decision.
- Sources and metadata: multi-source and multi-tag files (D002, D003), local sources (D007, D010), dumps (D008, D016), genres and tags with pictures (D012, D048), posters (D011), dates (D060), season numbers (D050); missing episodes and downloads (D009, D014, D015).
- People, photos, intros: people directory and casts (D007, D030, D033, D038), episode photos (D022, D034), photo albums (D027, D029, D035 to D037, D039), prepared pictures (D031), intros and cuts (D040 to D043).
- Safety: source down or unreadable file (D049, D059), keys and cut lists (D062), backup (D051), years kept (D053), watched states after a rename (D055).
- Administration screens: D056 to D058, D061, Diagnostic page in four tabs (e6b9549). Projection theme: D013, D017 to D021, D023 to D025, D028, D032, D044 to D047, D052, D054.

## Déployé
Last successful deployment: 317e18d, develop, 2026-12-24
- Semaphore task 396, backup 20261224-210329. It holds every commit recorded here up to D062 [vérifié: git ancestry, 2026-12-24].
- Tried there by the maintainer: People page (led to D061), « Mon année » (the 10 h missing are back, D053), repair of watched states (D055: 19 + 23 given back, 117 left for linking by hand), one cut (D043). The rest is not reported as tried on the real server.

## En cours
- D063, studios (maintainer's request; one directory, setting « Studio » of a source, page « Studios »; `docs/architecture/studios.md`): committed in 585d41d on develop, **NOT deployed.** `studios-real` 73/73 on the 12.4 bench and eleven regression scripts without a failure.
- Never commit `theme/previews/` (untracked mockups and screenshots). `.claude/hooks/` is untracked too (Stop hook reminding to update this file).

## Prochaines étapes
- D063: deploy, then on the real server fill « Studio » in one source of each kind (is a studio, gives one), link a code, look at « Voir sa page » and at the time « Studios » takes to open on the large library.
- D053, before the end of the year: on the real server check that the task « Enregistrer les bilans annuels » runs and that `watch-history/` fills; what is not copied by then can be lost.
- D062, real server: no source fails with 401/403 because of a redirect (the error names the host to put in the base URL), no season reports a list that is too long (else raise « Nombre de pages maximum »).
- Intros and cuts, real server: a real logo on real series, conversion of existing intros, playback and skip button (D040 to D042). D043: first a copy of one episode (both methods, time, subtitles, chapters, restore), then two queued cuts, the player after a cut and a restore (Jellyfin's own too), « Fichiers coupés » → « Sur le disque ». The maintainer's second cut: a search for `*.intro-*` files found none on 2026-11-30; only the server log (`✂️ [CUT] ❌`) can tell whether it failed [supposé].
- Photos, real server: turn on « Galerie photos des épisodes », « Photos des albums sur les épisodes » (only if videos and albums share their numbering), « L'album suit son épisode », « Préparer les images des photothèques »; check titles, dates, people, order, linked albums in the local source, a large album, scan and task times, cache size (D027 to D031, D034 to D039).
- Theme, real server: « Améliorations du thème Projection » on, old « Episode Gallery » plugin removed (D019, D022); home, search and « Mon année » on the real library (D052, D054); no stock page first, screen times, memory, a limited user (D025, D032; if slow: requests sent when the header button is hovered, an idea not asked for); pictures of genres and tags, « Filtres » search (D048); person page, playlists, player queue, a collection and a season (D046, D047); statistics: bar clicks, several months filled (D044, D045). Turn off the personal duration script [supposé: else lengths show twice].
- Tests not reported as run again since D030: `local-gallery-real`, the full `theme-audit.mjs` (44 to 52 FAIL, D028).

## Pièges découverts
Those of Jellyfin 12 are in `CLAUDE.md`, those of an area in its `docs/architecture/` file, those of test scripts also in the skill `jellyfin-ui` (3b).
- Studios (D063): a tagged episode with a file has no `custom` identifier in the database; a refresh merges studios, or erases them when the provider returns none.
- Jellyfin data: never filter an episode on its series being listed, a series spread over several folders is listed once (D053); an `InternalItemsQuery` by ids does not apply the user's libraries, check `GetItemById(id, user)` (D032); `ParentId` set to a library returns nothing, use `TopParentId` (D025); the plugin's own class `Person` hides Jellyfin's in `typeof(Person)`; genres no item uses are deleted, so no « already ensured » cache (`TaxonomyService`); the `UNIQUE constraint … UserData` error is not a plugin bug (D005).
- Refreshes: a series refresh deletes a virtual episode whose number a real one holds, all unnumbered seasons being one group (D009); « replace all images » wipes virtual episodes' thumbnails until a reprocess; an old `poster.jpg` in the media folder wins again at the next scan; cast changes reach enriched episodes only by « Analyser » and « Appliquer aux épisodes » (D007); a library whose image fetchers leave the plugin out never calls it, silently.
- Photos: the EXIF reader rewrites the fields of an unlocked photo, and a scan alone does not apply a source change (D027); `UpdatePeopleAsync` stores nothing on albums, folders and photos (D030); a numbered photo folder becomes an empty season unless the photo gallery is on (D022); « Clean Cache Directory » deletes old prepared pictures (D031).
- Files and video: a file that changes behind the same address needs a new URL, the browser replays its copy (D043); `File.Delete` throws when the folder is gone; ffmpeg concat needs `outpoint` in decoding time and a `duration` (D043); a segment provider is resolved late and keeps its segments when it throws (D040).
- Theme and pages: `config.html` inside jellyfin-web is much narrower than a mockup, about 494 px for a sheet at 1440 (D039); one picture header for all the cached detail pages, each page shown again is checked on its own (`__pjItem`); a `window` capture `keydown` with `stopPropagation` silences the target's own handlers (D024); Jellyfin 12 wraps the info rows, no `>` under `.itemDetailsGroup` (D027); find the person page by `.verticalSection` (D023); the experimental layout changes view without `viewshow` (D025).
- Test bench: 8096 belongs to another project, use 8097 (a second bench: `CM_UI_IMAGE`, `CM_UI_NAME`, `CM_UI_PORT`, `CM_UI_WORK` together); a script stopped halfway can leave « Importer le casting » off; the same `DeviceId` revokes the former token; `/Persons` searches fail on accents; wait for images being replaced; two films of `theme-seed` in `/media/films` make `dump-real` count 9 files instead of 7. Seen once: first scan timed out, server crash in `WebSocketController` (run again). Jellyfin refuses to start under 2 GiB free, and the main disk was nearly full on 2026-11-28 (`CM_UI_WORK` on tmpfs worked).
- Working method (maintainer): show variants before building an interface.

## Questions ouvertes
- Seen in passing, not changed: `missing-ignored.json` (`MissingEpisodeService.LoadIgnored` / `SetIgnored`) has the defect of D059, unreadable = empty then written over, and is written without a temporary file; after a restore, API answers kept in memory stay until they expire (`CacheTTLHours`, 24 h by default) [vérifié: read in the code, 2026-12-24].
- Assistant's choices never confirmed by the maintainer, listed in the decisions: D025, D027 to D032, D035, D036, D040 to D043, D044, D048, D053, D062; for D063 (all but the page's variant) it was not reported.
- Which stylesheet does the server load? `theme/` is not on `origin/main` (local reference read on 2026-12-24), so the public `@main` import (README) works only after the release pull request; the maintainer was advised to use the plugin's route (D013, D018, D046).
- D026: facts read or tested on 10.11 (D005, D009 internals, library pages) are not reported as checked again on 12.
- Not built: a screen to compare years (show variants first), dump sources for albums, cast on local-source series and seasons, series/season ordering, Diagnostic replay of a dump name match, targeted refresh of API-source movies. `config.html`: long header lists and many sources unchecked.
