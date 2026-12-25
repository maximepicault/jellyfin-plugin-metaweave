# The theme's home, search, similar items and year

`theme/projection-discover.js`, served as `CustomMetadata/Theme/projection-discover.js` and inserted by `ThemeScriptMiddleware` after the other theme scripts (setting `EnableThemeScript`). Styles: section 21 of `theme/projection.css`, whose `--pj-discover: 1` turns the script on. Not in the TV layout. Server: `Api/DiscoverController` → `Services/LibraryDiscovery` (pure) over `LibraryIndexService`'s snapshot. Test: `tools/ui-test/discover-real.mjs <url> <out_dir>` (makes its own user and history, deletes the user).

## Shared

- Cards, tiles and portraits come from `projection-index.js` through `window.__projectionCards`: change them there.
- A screen is a `.pj-dc` root inside `#homeTab` or `#searchPage`; `html.pj-dc-wait` hides jellyfin-web's own page meanwhile (6 s at most). A screen that cannot be built is dropped and the stock page shows (`refused`), the sections of jellyfin-web's home that ours replaces (`pj-dc-hide-N`) included.
- Last answers are kept in memory, drawn at once, then asked again. `memory` holds what "back" needs (scroll, chosen time, chosen type), by history entry.
- Rights and watched states are always the caller's own; an API key gets 400. Items come from `LibraryIndexService.Details`, which asks Jellyfin's rights again for each. Missing episodes never appear.

## Home (`#/home`)

- Resume, next up and latest are Jellyfin's own routes. The hero is the first item to resume, else the next up, else the latest. An episode's own picture is used when it is wide enough, else its series' backdrop; with neither (`pj-dc-nopic`), the hero is only as tall as its text, instead of an empty band above the title.
- `Discover/Time?minutes=`: under way first (counted from where it stopped), then the next episode of each series, then the rest, longest first.
- Something watched or marked (event `pj-watched` of `projection-index.js`) asks the home again, the chosen time included (`fitting`; `s.fitted` is the time on screen): it leaves « Reprendre » and « J'ai 15 minutes », and the next episode comes up. **Only what changed is drawn again** (`s.lines`, `s.said`, `fill`): a row keeps its cards and how far it was moved. While several items are being chosen on the home, it waits for the end of the selection (`theme-index.md`); another time chosen meanwhile ends the selection, as its new cards could not be chosen.
- **Of several requests on their way, the last one tells** (`s.run`, `s.timed`), its failure included: with nothing drawn yet the page goes back to jellyfin-web, otherwise what is on screen stays.
- jellyfin-web's sections are read from the display preferences (`homesection0…9`): those with an equivalent are hidden (`REPLACED`), the others stay below. Library tiles show under 900 px, where the app bar has no library links.

## Search (`#/search`)

- `Discover/Search?q=&type=&limit=`: every word must be found somewhere. Order of the kinds: title, people, tags, genres, studios, series, season, synopsis (start of a word only). `Reasons` says which matched. Accents and case are folded character for character (`LibraryDiscovery.Plain`), so positions stay valid.
- **The other apps** get the same matches through `Providers/CustomSearchProvider` (`IInternalSearchProvider`: `/Items?searchTerm=`, `/Search/Hints`). Internal, because the results of an external provider replace Jellyfin's, music and people included. Its points stay under 50, the least Jellyfin gives a title. It checks the rights itself for each result: Jellyfin does not check the library of what an internal provider names. Nothing is added when photos are asked too (a photo library counts what titles find), nor under three letters.
- Music, books, collections, playlists, photos and channels are asked from Jellyfin by name (« Autres »). A search opened from music, live TV or books stays stock.
- The address follows with `history.replaceState`: no history entry per letter.

## « Dans le même esprit »

- `Discover/Similar?id=`: same type, weight = rarity of each shared tag, person (×0.8) or genre (×0.5). Words carried by 40 % of the items or more are ignored, and genres alone are not enough (both only from 20 items). Same series ×0.7, already seen ×0.6, four per series at most, neighbours in the season left out. No common point, no row.
- An episode without tags or genres is described by its series.
- On "back" the row stays while it is asked for again (`data-for` = the item it speaks of), or the page would lose its place. During a selection it is not added: it is asked for once the selection is over.
- **The other apps** get the same list for series and films through `Providers/CustomSimilarItemsProvider` (`ILocalSimilarItemsProvider`, « Custom Metadata Provider » among a library's « similar » providers). Local providers are always on. Jellyfin asks them in the library's order and stops once it has enough; without an order its own « Local Genre/Tag » leads (at random among what shares a genre or a tag), and the plugin's only completes the list: move it to the top in the library's options. Episodes have no such providers in 12.4.

## The year (`#/home?view=annee&annee=2026`)

- Reached from « Mon année », last entry of jellyfin-web's menu (`menu()`): a copy of its Favourites entry, in the app bar (900 px and more) and in the drawer. React manages the other entries, so ours is put back last after each change. When the bar would need a second line (many libraries, narrow window), `fit()` keeps the icon only. A layout without that app bar has a link at the foot of the home instead.
- `Discover/Year?year=&zone=`: `zone` is the browser's IANA time zone, for days and hours.
- **Pictures** (variant « Mur d'affiches »): `Stats.Wall` (27 ids: series and films by time watched, then episodes with a picture, one of each series in turn) is the leaning wall behind the hours, not shown under six pictures; `Stats.MonthTop` gives each month's bar the poster of its most watched series or film; genres are tiles in a six-column grid whose last line is always full, with the « Genres et tags » picture (`YearAnswer.Genres`), else the poster of what was most watched in the genre (`From`). A picture that does not exist or load leaves plain amber (months) or a plain tile.
- **The wall moves** (`motion`, `deal`): on arrival the posters fall in place while the hours count up (not on "back", nor under 2 h for the count), then the three rows slide left along the wall's slope, 120 s a round, in CSS only. A row holds its twelve posters twice, so half its width plus half a gap comes back to the same picture. « Arrêter » is kept in `localStorage` (`pj-dc-still`) and also skips the arrival; paused out of sight; nothing with `prefers-reduced-motion`. The `h1` carries the total in `aria-label`, not the count.
- **Kept years (`WatchHistoryService`, log `📅 [WATCH HISTORY]`)**: Jellyfin has one play date per item, the last one, and forgets deleted items. The plugin copies each user's plays to `watch-history/{userId}/{year}.json` every 3 hours (`WatchHistoryTask`) and each time a year is opened; the figures are always computed from these copies (`LibraryDiscovery.Year`), never stored themselves, so a new figure also works on old years.
  - The current year follows Jellyfin: marked unwatched, a video goes away. A past year only grows, with what was not copied yet. A deleted video stays (« Supprimé de la médiathèque »); a renamed file is a new item, recognised by its play date or its name and number, and replaces the old one.
  - Years are cut at the server's midnight, the answer at the browser's. What exists but may no longer be seen by the user is left out. Never ask that of an episode's series: Jellyfin lists a series spread over several folders once, and the episodes of its other folders would be lost (`tools/ui-test/year-split-series.mjs`).
  - Part of the backup; a restore keeps the years the backup does not hold, and replaces those it holds (a video deleted since then drops out of that year; the state before is in the safety copy). Deleting a user deletes their folder (`WatchHistoryUserDeleted`). An unreadable file is set aside as `.bak`.
  - **Limits**: what was lost before the first copy stays lost, and so does a video watched again or deleted within the same 3 hours around New Year. Several viewings in a year count once. Marking as seen by hand counts.
