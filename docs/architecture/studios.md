# Studios

> Read it when touching `StudioStore`, `StudioService`, `StudioTile`, `StudiosController`, `studios.html`, the « Studio » section of a source, or anything that fills `Studios` of an element. `CLAUDE.md` still holds the rules that apply everywhere. Decision: D063.

**The model.** One directory of studios, common to all sources (`DataFolderPath/studios.json`, `StudioStore`). An entry (`Studio`) has a name (the one Jellyfin gets), other names (`Aliases`, valid for every source), a text, a website, a country, a year, a logo, a background image, a tile colour, and `Links` = `{Prefix, Value}`: what ONE source sends for it (code, identifier or name). A name, an alias or a link leads to one studio only: `StudioStore.Change` refuses the rest with a French sentence naming the studio that has it. Names are compared with `TaxonomyStore.Key` (case and accents ignored).

**The setting of a source** (`SourceConfiguration`, one rule per PREFIX, the page copies it to every connector of the source; `StudioStore.RuleOf` reads the first connector that says something):

| `StudioMode` | Meaning | Other fields |
|---|---|---|
| `Is` | the source IS a studio: all its elements carry `StudioId` | `StudioKeepOwn`: except those the source gives one to |
| empty (default) | the source gives the studio of each element | `FieldMapping.StudioCode` (code) and `Studio` (name) of each content, `StudioFallbackId` when it gives none, `StudioEndpoint` + `StudioMappings` = its sheet of one studio |
| `None` | the plugin writes no studio, Jellyfin's stay | — |

**Resolution** (`StudioStore.Resolve`, called by `CustomApiClient` for every kind of source): code and name are paired when both lists have the same length, otherwise each value stands alone. `Match`: link of the code, link of the name, name or alias, code taken as a name. **A value linked to nothing is written as it came** (the name, or the code when there is no name): nothing is lost while it waits. With a `StudioEndpoint`, an unknown code is asked to the source once and its sheet creates or completes the entry (`Learn`).

**Six traps.**
- **A refresh MERGES studios** (the former name stays next to the new one), so `StudioService` settles them each time an element of a source is saved (`ItemAdded` / `ItemUpdated`, idempotent) instead of trusting the provider alone. It does so **inside the event, on the copy just saved** (`OnItemChanged`; the refresh waits, no lock is held there). Written a moment later from another thread, that copy undid what the refresh had saved meanwhile: a scan saves a season three or four times, and about one in two hundred lost its title and its identifier that way (D064, `scan-race-real.mjs`). Only Jellyfin's own studio items are written in the background, and only for a name not seen yet.
- **A refresh with « replace metadata » erases the studios when the provider returns none.** With `None`, the providers therefore return those Jellyfin has (`KnownMetadata.Studios`).
- **Two studios that each hold the other's name among their codes have no answer**: settled, saved, settled back, the element would be written without end. `StudioStore.Settle` follows its own result until it no longer moves (10 steps at most); without an end the studios stay as they are, and the log says so once.
- **An element saved without a studio is read back with one empty name** (`Studios = [""]`: `BaseItemMapper` splits the column without dropping the empty part, unlike genres and tags). Always go through `StudiosOf`: compared as it is, the list never equals « no studio », and every such element was written again at each save.
- **A tagged episode that has a file keeps no `custom` identifier.** The source of an element is found from the tag of its own file or folder name first, then the stored identifier, then the album's tag for photos and videos (`ReadLibrary`, `TagsFor`; same rule as `SourceRefreshService.TagsOf`).
- **Saved as `MetadataEdit`, an element has every picture read again** (size, blurhash), although only its studios changed: linking a value was slow and the filters filled little by little. `ItemSave.SaveTextsAsync` saves as `MetadataImport` and asks for the NFO file apart; a long run also saves 25 elements at a time, one transaction for those of a folder, each read again just before its group (D064, D069).

**What is written in Jellyfin** (`WriteStudioAsync`): the item of the studio is created when missing, then receives the text, year, country and pictures. `studios-written.json` remembers what was written, so that it is not written twice and can be taken back; what Jellyfin has and the directory does not say is left as it is. One logo file gives three pictures: `Logo` as provided, `Thumb` and `Primary` = the 16:9 tile of `StudioTile` (margins cut, colour behind it chosen from the logo unless set). An SVG becomes a PNG in the browser. The website is shown by `StudioUrlProvider` (« Site officiel »).

**Where it shows.** `#/details?id=<studio>` has the pictures, the text, the year and the elements: it is the « Voir sa page » link. A click on a studio from an element opens `#/list?studioId=…`, a plain list without them (jellyfin-web's choice).

**Elements that are rewritten.** Only those of a source, never one locked in Jellyfin (whole element or its « Studios » field; it is not counted as « à mettre à jour » either). Linking a value applies at once; « Enregistrer et appliquer » and the question asked after saving a source call `Start` (background, one run at a time, work asked meanwhile joins it, `GET Studios/Status`).

**The page** (`Configuration/studios.html`, page `CustomMetadataStudios`, tab after « Personnes », same gestures as the People page). Gallery of tiles with the sheet beside it, in three parts (Fiche, Logo, Sources et codes). It shows every studio of the library, those without an entry included (saved as a new entry on the first change). Filters: Tous, Sans logo, À relier.
- « À relier » = values carried by an element of a source that lead nowhere AND are a bare code or look like a known studio (`Looks`: words such as « studio » or « films » left out). A name that looks like nothing is simply a new studio, not something that waits. The same count is the number on the tab and a line of « À faire ».
- Two entries for one studio: saving a name that belongs to another one offers « Réunir » (`POST Merge`). A studio used by the setting of a source can't be deleted.
- A reload in the background never redraws the form while it is changed or unchanged (only its head, `#stHead`): it used to lose a picture that was still being fetched.
- Notes from other pages: `sessionStorage['cm-open-studio']` (an id) and `['cm-studios-filter']`.

**In the editor of a source**: section `studio` (`data-go="studio"`, `fillStudioFields`, `readStudioFields`, `shareStudioRule`). The fields of the other contents follow those of the videos until one is changed by hand (`studioLed`).

**Files and backup.** `studios.json`, `studios-seen.json` (values received at import, for the codes that wait), `studios-written.json`, pictures under the data id `studio-images`. `studios.json` and the pictures are in the backup. An unreadable `studios.json` is empty for the providers and nothing is saved over it (D059); a file replaced by a restore is noticed (D062).

**Routes**: `CustomMetadata/Studios` (admin; pictures and tiles are public, `<img>` can't send a header). See the route table in `code-map.md`.

**Test**: `tools/ui-test/studios-real.mjs <url> <out_dir>` (own library, own fake API on port 8771, everything restored).
