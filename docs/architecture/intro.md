# Intro detection

> Read it when touching `IntroService`, `IntroDetector`, `IntroMatcher`, `IntroStore`, `IntroSegmentProvider`, `IntroController` or `Configuration/intros.html`. `CLAUDE.md` still holds the rules that apply everywhere.

An **intro** is a named clip (a studio logo, an opening) used by any number of series or seasons, or by all series. The plugin finds it in their episodes and gives Jellyfin `Intro` **media segments** (skip button or automatic skip, according to each user's playback settings). **Video files are never modified.** The clip is cut out of an episode, or sent as a file, from the « Intros » page. Removing the intro from an episode's file is not built.

It does not depend on tags or sources: any episode with a local file is covered.

## Detection (`IntroDetector`, `IntroMatcher`)

Server ffmpeg (`IMediaEncoder.EncoderPath`), one detection at a time (`IntroService._detection`).

1. Sound (`IntroFingerprint`, mono 5512 Hz) of the clip and of the episode's **first audio track** (read once for all the episode's intros, up to the widest of their `SearchMinutes` + clip length): every 23 ms (2048-sample Hann frames), the level in dB of 33 logarithmic bands from 300 to 2000 Hz, floored 60 dB under the loudest. `aresample=async=1:first_pts=0` keeps video positions when the audio starts late.
2. The clip is slid along; the score is the **likeness**: correlation of the band levels, each band taken around its own average (volume and equalisation do not count), the clip's silent frames left out, 256 frames at most compared. From `MinLikeness` (0.65) the sound is enough. Between `MinLikenessWithPicture` (0.45) and it (a voice over the intro, for instance) the picture must clearly agree, else the intro is absent.
3. Around that position (±1 s), 16×9 gray frames at 25 fps (first 20 s of the clip, each frame's mean removed) place the start to the frame. If the pictures do not agree (difference too high, or no shift stands out), the audio time is kept.

Measured when the method was chosen, on generated music, synthetic speech and system sounds (2026-11-29): with the clip present and re-encoded (Opus 48k, MP3 64k, quiet and muffled AAC), likeness 0.92 or more at 3 to 10 s; without it, 0.62 at most from 2 to 5 s and 0.32 at 10 s; with a loud voice over, down to 0.29 (those are missed unless the picture confirms from 0.45). Chromaprint was dropped: a 3 s clip gives it about three values. A first attempt with sign bits (Haitsma-Kalker) was dropped too: on tonal sound most bands are empty and their bits are noise. A change of method raises `IntroDetector.Method`, so stored results are computed again.

Clip: MP4, WebM or MKV (first bytes, `LocalSourceStore.DetectVideo`), 3 to 180 s, with audible and changing sound (`IntroMatcher.IsUsable`), 200 MB at most. ffmpeg is limited to the `file` and `pipe` protocols.

A clip cut from an episode (`IntroDetector.CutAsync`) is re-encoded (H.264, 480 lines at most, AAC, MP4): exact bounds, and it plays in a browser. It may come from any episode.

## Intros, results and choices (`IntroStore`)

`intros.json` + `intro-clips/` in the plugin's data folder. An intro (`IntroEntry`): name, clip, search length, `Targets` (series and season ids), `AllSeries`. An episode uses **every** intro that targets its series or its season, plus the all-series ones: there is no override.

A result is kept per episode **and** intro, valid for one clip file, one `SearchMinutes`, one `IntroDetector.Method` and one file (path, size, modification time). A failed detection is stored with its message and retried next time. The administrator's choice (times typed, or intro refused) wins over the detection; typed times are dropped when the file changes. States: `pending`, `found`, `absent`, `error`, `manual`, `ignored`. A series taken out of an intro loses what was stored for it.

The first format (one unnamed clip per series or season, released in 836b6bd) is converted at the first read, the former file kept as `intros.json.v1.bak`; corrections wait under an empty intro id until the episode's intros are read (`Adopt`).

**Automatic search** (`IntroService.StartSearch`): the intro is looked for in the first 2 episodes of every series (specials last), nothing is stored or applied; progress and series heard are kept in memory.

## Segments (`IntroSegmentProvider`)

Registered as `IMediaSegmentProvider` in DI (not found by reflection); its name `Custom Metadata - intro` appears in each library's settings, where it can be turned off.

- Passages of one episode closer than `JoinGapSeconds` (1 s) or overlapping are joined into one segment (a logo, then the opening: one button).
- Jellyfin calls it from its **Media Segment Scan** task (every 12 h): new episodes are analysed there, with no action.
- The plugin applies a result at once with `IMediaSegmentManager.RunSegmentPluginProviders(item, options, false)`, which also asks the other enabled providers, as Jellyfin's task does.
- The manager **replaces** a provider's segments with what it returns, and **keeps** them when it throws: so a failed detection throws, and "no intro" returns an empty list. `Supports` accepts every episode, covered or not, otherwise the segment of a removed clip would stay.
- `IMediaSegmentManager` depends on the providers: `IntroService` resolves it late (a `Func`) to avoid a circular dependency.

## REST (`IntroController`, `CustomMetadata/Intros`, administrators)

| Call | Effect |
|---|---|
| `GET` | intros and series with episode counts by state, and the run's progress |
| `GET Status` | progress of the background run (`Kind`: analyse, apply, search) |
| `POST ?name=&target=&allSeries=&searchMinutes=` | new intro, body = clip file; 0 minutes = whole episode (600 at most) |
| `POST Cut` | new intro `{Name, Targets, AllSeries, SearchMinutes, EpisodeId, Start, End}` cut out of that episode |
| `POST {id}/File`, `POST {id}/Cut` | replaces the clip |
| `PUT {id}` | `{Name, Targets, AllSeries, SearchMinutes}`, absent fields unchanged |
| `DELETE {id}` | removes the intro and its segments |
| `GET {id}/Clip` | the clip file (Range), `ApiKey` in the address for the page's player |
| `GET {id}/Episodes`, `GET Series/{seriesId}/Episodes` | per episode (and intro): state, times, likeness, `ProviderEnabled` |
| `GET Scope/{seriesOrSeasonId}/Episodes` | episodes with a file, to cut a clip |
| `POST {id}/Analyze?force=` | background run (queued), detection then segments |
| `POST {id}/Search`, `GET {id}/Search` | automatic search of series |
| `PUT Episodes/{episodeId}/{id}` | `{Start, End}` or `{Ignored: true}`; `{}` goes back to the detection |

## Page (`Configuration/intros.html`, `CustomMetadataIntros`, tab « Intros », not in the left menu)

Maintainer's choices on mockups: cards then episodes, clip cut out of an episode; then two sub-tabs, **Intros** (a card per named intro → clip, « Choisir les séries » with the automatic search, episodes grouped by series) and **Séries** (a card per series using one → its intros, reuse or new, one row per episode and intro). « Voir » / « Corriger » opens a player under the row. While a run goes on the page asks `Intros/Status` every 2 s and reads the lists again only when it moved; an open editor is never redrawn.

**The page's player** (`createPlayer`) reads the file directly (`Videos/{id}/stream?static=true`) when container and codecs suit a browser; else, or on a playback error, it asks Jellyfin for a converted stream (`stream.mp4`, `StartTimeTicks`, no stream copy). Such a stream cannot be searched: a jump outside what is buffered restarts it, the episode time is the offset plus the video's own, and the previous conversion is stopped (`DELETE Videos/ActiveEncodings`, also when the player closes). It has no native controls: their timeline would be wrong on a converted stream.

## Test

`python3 tools/ui-test/intro-real.py <url> <host_media_dir>` against the test bench (ffmpeg on the host): generated series (`intro_gen.py`), REST, Jellyfin segments and its segment task, a 3 s clip on harder files; removes what it added.

`node tools/ui-test/intro-ui-real.mjs <url> <out_dir> <host_media_dir>`: the page in jellyfin-web with real clicks (both tabs, cut, direct and converted playback, corrections, search and sharing of a logo, file upload, three widths); its media come from `intro-media.py`. Logs: `⏭️ [INTRO]`.
