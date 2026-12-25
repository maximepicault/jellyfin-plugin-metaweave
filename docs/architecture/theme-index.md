# The theme's "Index" (filtered lists and library screens)

`theme/projection-index.js` rebuilds jellyfin-web's genre, tag, studio and person lists (`#/list`) and the Series, Episodes and Films views of a library (`#/tv`, `#/movies`). The plugin does the searching: `CustomMetadata/Index` (`Api/LibraryIndexController.cs`, `Services/LibraryIndexService.cs`, `Services/LibraryIndexQuery.cs`). Styles: section 18 of `theme/projection.css`. Tests: `tools/ui-test/index-real.mjs`; timing: `big-library.sh` then `index-perf.mjs`.

## Why

On the stock list (10.11.6, checked on the test bench): the experimental layout hides the page title, so nothing says which genre, tag or person is shown; a genre link asks for `Movie,Series,Video` only, so episodes never appear; a tag list mixes series, seasons and episodes in one grid.

Why a server search: the screens need counts for every filter, genres and tags that narrow each other, and episodes grouped by series. Jellyfin's `/Items` gives none of the counts and matches *any* of several tags. Reading the whole library in the browser took about 56 s with the cast for 12 600 items (6 s without) on the test bench.

## Activation

- Served as `CustomMetadata/Theme/projection-index.js`, inserted after `projection.js` by `ThemeScriptMiddleware` (setting `EnableThemeScript`).
- Does nothing unless the stylesheet defines `--pj-index: 1` (section 18): an older theme copy (jsDelivr `@main`) leaves stock screens.
- Not in the TV layout (`layout-tv`).
- Lists: `listRoute()` takes `genreId`, `studioId`, `personId`, `type=tag&tag=`. Another `type` (music, programmes), `IsFavorite`, or an arrival with no video item keeps jellyfin-web's list.
- Libraries: `libraryTarget()`. Experimental layout: the view comes from `tab=` in the address (0 = series or films, 5 = episodes); without it, from the user's default view for the library (`<userId>-landing-<libraryId>` in `localStorage`, as jellyfin-web reads it; `addressedType()`). Classic layout: the open `.pageTabContent` (`seriesTab`, `episodesTab`, `moviesTab`), each with its own screen and memory. The other views stay stock. The screen hides jellyfin-web 12's second app bar row (its view menu; the page moves up by itself) and offers the same views from its title, or from the line above it once filtered (`VIEWS`, `viewMenu`).

## No stock page before a screen

jellyfin-web draws its own page first, and the screen mounts a moment later (it showed for 40 to 400 ms). `veil()`, in `projection-index.js` and `projection-photos.js`, decides from the address alone whether a screen is coming, and sets `html.pj-ix-wait` / `html.pj-ph-wait`: the CSS (sections 18 and 19) then keeps the page's own content at opacity 0 and removes the app bar's view row. It is called from the `MutationObserver` callback itself, not the debounced run, so it applies before the new content is painted. It ends when the screen is in the page (photos: revealed), when the address is left to jellyfin-web (`ignored`: a list with no video, a folder that is not a photo one, a failed load), and after 8 s at most. A stylesheet without these rules just shows the stock page first, as before. On a full reload nothing is hidden until the theme's stylesheet has arrived (the app bar's view row shows briefly).

## Screens sooner

- Changes of the page are gathered for 120 ms, except while a screen waits (`veil()` on) and jellyfin-web's page of the address is there (`ready()`): the run then happens at once. A list or album page must have said so (`viewshow`).
- Index: the search starts beside the requests for the header's names (`named`), except for a genre, studio or person list, filtered by that name.
- Photos: a library proven to hold photos is remembered in `localStorage` (`pj-photo-libraries`), and its screen shows « Chargement… » at once next time; a library with no photo left goes back to jellyfin-web and is forgotten. The proof asks for one photo without a total (`anyPhoto()`), and the video count is asked beside the albums.
- **Seen before** (memory only, gone on reload): a screen shown again draws at once what it showed last, then asks again. Index: the last first pages of 30 screens (`seen`, keyed by user, route, filters, type, sort, « Manquants », number of results) and the header's names (`headings`); redrawn only if the new answer differs, no next page while checking. Photos: Jellyfin's last 300 answers by address (`read()` / `replay`); after drawing from them, `check()` asks each again and builds the screen once more if one changed, unless the user searched, filtered, scrolled further, is typing or has the viewer open. A check refused (401, 403, 404) forgets and leaves the screen to Jellyfin; another failure keeps what is shown. So a watched state or a new item may show a moment late.
- Photos: the albums of a library show as soon as they arrive, asked while the library is checked; the first photos are asked beside them, and the count line completes afterwards.
- Timing, median of a click in the app bar on the small test bench with 150 ms added to every API answer (committed scripts → these): screen shown 430-630 → 95-370 ms, first cards 690-1200 → 490-780 ms. With the items in the answer, seen-before screens and early albums: first visit's first cards 330-460 ms, a revisit's about 90-115 ms (with the screen).

## The server search

`POST CustomMetadata/Index`, any signed-in user (400 for an API key: no user). Body (`IndexRequest`): `ParentId`, `Filters` (genres, tags, studios, people, years, state, letter), `Type`, `Missing`, `Sort`, `Seed`, then what is wanted: `StartIndex`/`Limit` (a page of ids with their section), `Summary` (counts per type, suggestions, letters), `Facets` + `FacetQuery`/`FacetLimit`, `Play` (`all`/`shuffle`, at most 200 ids).

- **Snapshot**: every video item (genres, tags, studios, cast, season order, backdrop, parental rating, a series' status) read from Jellyfin's database in three queries through `IDbContextFactory<JellyfinDbContext>`, kept in memory (about 0.8 s for 12 960 items). **Read only.** The entity names come from Jellyfin 10.11 (D001): check them on a server upgrade.
- **What changes is read again alone, at the next request** (`Changed`, `ReadAgain`; D065), so an edit shows at once. The whole library is read again after 10 minutes, or past 2 000 changes. After a read the snapshot is served as it is for five times as long as the read took, half a second at most (`IsDue`): a scan announces changes without pause. Five seconds at most after a whole read caused by the number of changes: a first scan of a large library would have it read again and again.
  - **Jellyfin announces an element BEFORE it writes its people** (`MetadataService.SaveItemAsync`), and announces nothing when only the people change (`UpdatePeopleAsync`). That is why people just given to a series were missing from the filters until its next change. So a change stays listed for 10 s and is read at each request meanwhile (`Settling`), and code that writes people itself calls `LibraryIndexService.Changed(id)`.
  - The ids a user may see are kept with `AccessVersion`, which moves only when an element is added, gone, moved, or changes its tags or its parental rating (the one Jellyfin filters by: typed over the element's own, or its series', `AccessRating`).
  - A read that fails serves what is known and tries again at the next request.
- **Rights**: the ids a user may see come from `ILibraryManager.GetItemIds` with that user (kept 60 s). A library (`CollectionFolder`) is narrowed by its folders (`TopParentId`); a view grouping several libraries answers 404 and keeps the stock screen. Missing episodes exist only with the user's `DisplayMissingEpisodes`. Watched states are read at each request.
- **Filtering**: genres, tags, studios and people narrow each other (all of them); years, playback states and the letter widen within their own kind. Counts are "results if chosen". A series or season is "seen" when all its episodes with a file are.
- **Missing items** (state `miss`: a virtual item, or a virtual series or season with no file) are left out of results and counts unless `Missing` is true or the state `miss` is chosen. The `state` facet always counts them, so `miss` can be chosen; the summary's `Missing` is their number for the type and the other filters, which the screen's « Manquants » switch shows (no switch while a playback state is chosen). Off on each new visit, kept by "back".
- **Seasons order**: number, else the number in the season's name, else first release date; specials last (Jellyfin often leaves episodes without a season number).
- Rows are ids and sections. With `Details` (the screen asks for it with every page) the answer also holds the page's items, built by Jellyfin's `IDtoService` with the fields `/Items?Ids=` was asked before, so images and user data are Jellyfin's own. Rights are asked again **for each item at that request** (`ILibraryManager.GetItemById(id, user)`): the ids may be up to 60 s old, and an `InternalItemsQuery` by ids does not apply the user's libraries by itself. An item refused there is simply absent.

- **Person statistics** (`projection.js`, `statsTabs`/`stats`): the person page's « Statistiques » tab asks this route with `Type: "Episode"` and `Filters.people`, twice (all facets; then `people` with a small limit, since each name costs a lookup). The `months` facet (`yyyy-MM`, from the release date) feeds the monthly histogram (scrollable) and filters the list from a cell. The `ages` facet needs `BirthDate`; every facet answers `Without` (results with no value). Tags equal to a genre (case and accents ignored) are dropped in the browser. A bar leaves `window.__pjIxPreset`, which `projection-index.js` adds once to the person list's filters.

## The screen

- The script appends `.pj-ix` inside jellyfin-web's page or tab and hides its other children (`pj-ix-on`). A list or classic page is built once `viewshow` fired for the current address (`__pjView`); the experimental library page changes view without that event.
- **Pages** of 60: the next one when the end comes near (`IntersectionObserver`), or up to 600 at once when "back" restores a screen. The current results stay, dimmed, while a new search runs (`pj-ix-busy`).
- **Memory**: filters, type, order and number of results are kept per history entry (`history.state.key`, plus the view of a library), so "back" restores them. Nothing is written to the address or to storage.
- **Actions** go through jellyfin-web: cards sit in an `emby-itemscontainer`, so `itemAction` buttons (`resume`, `menu`) and right click work; « Tout lire » / « Aléatoire » click a hidden `playallfromhere` queue built from the server's ids. The cards carry `.pj-ix-item` / `.pj-ix-frame`, which `projection.js`'s hover preview accepts.
- **Panel** (« Tous les filtres » or `/`): appended to `body`; it takes the keyboard at window capture (as the preview viewer does), so Enter and Escape are handled there. People come 240 at a time (600 at most), then by search.
- Library names, tags and people are only ever written as text nodes, never as HTML.
- **Header**: the detail pages' « Affiche » (section 8 of the CSS) around a picture of the results: whole (`contain`, `--pj-ix-ph` high, below the app bar), the picture's ambient light on both sides (`.pj-aff-fill`), the title on the veiled lower left. `projection.js` exposes its colour reading as `window.__projectionColours`; `paint()` keeps the result and `followBar()` gives the page that ground (`html.pj-ix-art-on`, variables `--pj-ix-bg` / `--pj-ix-veil`, so a detail page's own colours are never touched). Without `projection.js` the screen keeps the theme's ink. While a screen shows (`html.pj-ix-shown`), jellyfin-web's own backdrop (« Backdrops » display setting) is hidden.

## Genre and tag pictures

Genres and tags are tiles. `LibraryIndexQuery.Pictures` gives each one the picture chosen on the « Genres et tags » page (`Services/TermImageStore`, `term-images.json`: an item's backdrop, an episode's own picture (`Thumb`, never chosen automatically) or an uploaded file, matched like `TaxonomyStore.Key`), else the backdrop of one of its items, the least used first. A chosen item the user may not see falls back to the automatic one. Routes: `CustomMetadata/Taxonomy/Images` (administrators) and `Taxonomy/Image/{file}` (anonymous, random names). A term renamed by a rule loses its chosen picture.

The last part of `theme/projection.js` adds a search field (from 10 options) to the genre and tag lists of jellyfin-web's own filter menus (CSS section 20).

## Jellyfin 12

The plugin is built for 12.4 only (D026). Check these screens with `ui-test.sh`, the theme script setting turned on, `theme-seed.mjs`, then `index-real.mjs`.

- `BaseItemEntity.PrimaryVersionId` changed type between 10.11 and 12: it is read with `EF.Property<object>`, which does not bind to the type (a build made for the other version threw `MissingMethodException` on a typed access, at run time only).
- jellyfin-web 12 has one layout (the « classic » setting too), draws the library toolbar in a second row of the app bar (found by its view menu `[aria-controls="library-view-menu"]`, hidden under `html.pj-ix-libon`), starts pages below the bar (`--pj-ix-covered`) and makes every `.itemsContainer` a flex box.

## Depends on jellyfin-web

`.alphaPicker` (marks the list page), `viewshow`, `itemShortcuts` data attributes, `#tvshowsPage` / `#moviesPage` and `.MuiButtonGroup-root` (experimental library), the tab ids (classic), `.MuiAppBar-root` / `.skinHeader` (ribbon offset). The stock page under the screen still loads its own first items. Re-run `index-real.mjs` after a server upgrade.
