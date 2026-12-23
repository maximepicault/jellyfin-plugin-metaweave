# The theme's home, search, similar items and year

`theme/projection-discover.js`, served as `CustomMetadata/Theme/projection-discover.js` and inserted by `ThemeScriptMiddleware` after the other theme scripts (setting `EnableThemeScript`). Styles: section 21 of `theme/projection.css`, whose `--pj-discover: 1` turns the script on. Not in the TV layout. Server: `Api/DiscoverController` → `Services/LibraryDiscovery` (pure) over `LibraryIndexService`'s snapshot. Test: `tools/ui-test/discover-real.mjs <url> <out_dir>` (makes its own user and history, deletes the user).

## Shared

- Cards, tiles and portraits come from `projection-index.js` through `window.__projectionCards`: change them there.
- A screen is a `.pj-dc` root inside `#homeTab` or `#searchPage`; `html.pj-dc-wait` hides jellyfin-web's own page meanwhile (6 s at most). A screen that cannot be built is dropped and the stock page shows (`refused`).
- Last answers are kept in memory, drawn at once, then asked again. `memory` holds what "back" needs (scroll, chosen time, chosen type), by history entry.
- Rights and watched states are always the caller's own; an API key gets 400. Items come from `LibraryIndexService.Details`, which asks Jellyfin's rights again for each. Missing episodes never appear.

## Home (`#/home`)

- Resume, next up and latest are Jellyfin's own routes. The hero is the first item to resume, else the next up, else the latest. An episode's own picture is used when it is wide enough, else its series' backdrop.
- `Discover/Time?minutes=`: under way first (counted from where it stopped), then the next episode of each series, then the rest, longest first.
- jellyfin-web's sections are read from the display preferences (`homesection0…9`): those with an equivalent are hidden (`REPLACED`), the others stay below. Library tiles show under 900 px, where the app bar has no library links.

## Search (`#/search`)

- `Discover/Search?q=&type=&limit=`: every word must be found somewhere. Order of the kinds: title, people, tags, genres, studios, series, season, synopsis (start of a word only). `Reasons` says which matched. Accents and case are folded character for character (`LibraryDiscovery.Plain`), so positions stay valid.
- Music, books, collections, playlists, photos and channels are asked from Jellyfin by name (« Autres »). A search opened from music, live TV or books stays stock.
- The address follows with `history.replaceState`: no history entry per letter.

## « Dans le même esprit »

- `Discover/Similar?id=`: same type, weight = rarity of each shared tag, person (×0.8) or genre (×0.5). Words carried by 40 % of the items or more are ignored, and genres alone are not enough (both only from 20 items). Same series ×0.7, already seen ×0.6, four per series at most, neighbours in the season left out. No common point, no row.
- An episode without tags or genres is described by its series.

## The year (`#/home?view=annee&annee=2026`)

- Reached from « Mon année », last entry of jellyfin-web's menu (`menu()`): a copy of its Favourites entry, in the app bar (900 px and more) and in the drawer. React manages the other entries, so ours is put back last after each change. When the bar would need a second line (many libraries, narrow window), `fit()` keeps the icon only. A layout without that app bar has a link at the foot of the home instead.
- `Discover/Year?year=&zone=`: `zone` is the browser's IANA time zone, for days and hours.
- **Limit**: Jellyfin keeps only the last play date of each item. A rewatched video counts once, in its latest year, so an older year shrinks as things are watched again. Marking as seen by hand counts too. The page says so.
