// Secondary facts of the sheets on a real Jellyfin (Services/ItemDetails): status and years of a series, original title, tagline,
// age rating, critics, trailer, sort title; genres and rating of a season; a fixed value between quotes; the link to the page of
// the source's site; what stays when the source is down; a local source over the API; the page of a person created by a cast.
// Then the fields of the settings page (mappings, link, local content) and the series' page in jellyfin-web.
// node details-real.mjs <url> <out_dir> <host_media_dir> [--no-ui]
// <host_media_dir> is the folder the container mounts as /media. Own media (ffmpeg), fake API (port 8772), library and sources;
// the configuration, the directory and the casts are put back at the end. About 60 s.
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { chromium } from 'playwright';

const [url = 'http://localhost:8097', out = '/tmp/details-shots', media = path.join(process.env.HOME, '.cache/cm-ui-test/media')] = process.argv.slice(2).filter(a => !a.startsWith('--'));
const withUi = !process.argv.includes('--no-ui');
const API_HOST = '172.17.0.1', API_PORT = 8772;
const AUTH = 'MediaBrowser Client="ui-test", Device="cli", DeviceId="cm-details", Version="1.0"';
const LIBRARY = 'Fiches (test)', LOCAL = 'detailstest01';
const ROOT = path.join(media, 'details-test');
const sleep = ms => new Promise(r => setTimeout(r, ms));
let passed = 0, failed = 0;
const check = (label, ok, detail) => { if (ok) { passed++; console.log('PASS', label); } else { failed++; console.log('FAIL', label, detail === undefined ? '' : JSON.stringify(detail)); } };
const until = async (test, ms = 15000) => { const end = Date.now() + ms; for (;;) { const r = await test(); if (r || Date.now() > end) return r; await sleep(300); } };

// ---- media
fs.rmSync(ROOT, { recursive: true, force: true });
fs.mkdirSync(out, { recursive: true });
const clip = path.join(out, 'clip.mp4');
execFileSync('ffmpeg', ['-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'color=c=navy:s=320x180:d=2', '-c:v', 'libx264', '-pix_fmt', 'yuv420p', clip]);
const file = name => { const target = `${ROOT}/${name}`; fs.mkdirSync(path.dirname(target), { recursive: true }); fs.copyFileSync(clip, target); };
file('Nord Secret {de-s1}/Coulisses {de-n1}/E01 {de-e1}.mp4');      // two seasons without a number: only the sort title orders them
file('Nord Secret {de-s1}/Archives {de-n2}/E01 {de-e2}.mp4');
file('Phare du bout {de-s2}/Saison 1/E01.mp4');
file('Vieux métiers {de-s3}/Saison 1/E01.mp4');
file('Demain {de-s4}/Saison 1/E01.mp4');
file('Sans rien {de-s5}/Saison 1/E01.mp4');
file('Carnets (1999) {de-s6}/Saison 1/E01.mp4');
fs.writeFileSync(`${ROOT}/Phare du bout {de-s2}/tvshow.nfo`, '<?xml version="1.0" encoding="utf-8"?>\n<tvshow><trailer>plugin://plugin.video.youtube/play/?video_id=AAAAAAAAAAA</trailer></tvshow>\n');
file('Une valeur fixe {df-s1}/Saison 1/E01.mp4');
file('Une valeur fixe bis {df-s2}/Saison 1/E01.mp4');

// ---- fake API
const SHEETS = {
    '/de/series/s1': { title: 'Nord secret', originalTitle: 'Northern Secret', tagline: 'Rien n&#39;est jamais gel&eacute;', state: 'En cours', premiereDate: '2019-04-03', officialRating: '-16', criticRating: 8.2, communityRating: 7.4, trailer: 'https://youtu.be/dQw4w9WgXcQ?t=3', sortTitle: 'Secret nord' },
    '/de/series/s2': { title: 'Phare du bout', finished: true, productionYear: 2001, endDate: '2004', officialRating: 'TV-14', criticRating: '82 %', trailer: 'https://exemple.test/film.mp4' },
    '/de/series/s3': { title: 'Vieux métiers', state: 'published', premiereDate: '2011-02-01', endDate: '2015-06-01', adult: true },
    '/de/series/s4': { title: 'Demain', state: 'COMING_SOON', premiereDate: '2099-01-01' },
    '/de/series/s5': { title: 'Sans rien', overview: 'Aucune de ces informations.\ud83d', pending: true },   // a text cut in the middle of an emoji
    '/de/series/s6': { title: 'Carnets', premiereDate: '2011-02-01', state: 'published', discontinued: true },
    '/de/sources/n1': { title: 'Coulisses', sortTitle: '02', genres: ['Making-of'], communityRating: 6.5, officialRating: '12 ans' },
    '/de/sources/n2': { title: 'Archives', sortTitle: '01', originalTitle: 'Archives, season two' },
    '/de/videos/e1': { title: 'Le vent', originalTitle: 'The Wind', officialRating: '18+' },
    '/de/videos/e2': { title: 'La glace' },
    '/df/series/s1': { title: 'Une valeur fixe' },
    '/df/series/s2': { title: 'Une valeur fixe bis', rating: 'TV-MA' }
};
let down = false;
const server = http.createServer((req, res) => {
    const body = down ? null : SHEETS[decodeURIComponent(req.url.split('?')[0])];
    res.writeHead(down ? 503 : body ? 200 : 404, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify(body || {}));
});
await new Promise(r => server.listen(API_PORT, API_HOST, r));

const login = await (await fetch(`${url}/Users/AuthenticateByName`, { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: AUTH }, body: JSON.stringify({ Username: 'admin', Pw: 'admin' }) })).json();
const H = { 'Content-Type': 'application/json', Authorization: `${AUTH}, Token="${login.AccessToken}"` };
async function call(method, route, body) {
    const r = await fetch(url + route, { method, headers: H, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await r.text();
    let json = null; try { json = JSON.parse(text); } catch { json = text; }
    return { status: r.status, json };
}
async function api(method, route, body) { const r = await call(method, route, body); if (r.status >= 300) throw new Error(`${method} ${route} → ${r.status} ${JSON.stringify(r.json).slice(0, 300)}`); return r.json; }
const idle = () => until(async () => !(await api('GET', '/ScheduledTasks?isHidden=false')).some(t => t.State === 'Running'), 60000);
const refreshed = async prefix => { await api('POST', '/CustomMetadata/Refresh', { Prefix: prefix }); await sleep(400); await until(async () => !(await api('GET', '/CustomMetadata/Refresh/Status')).Running, 60000); };
const FIELDS = 'Path,OriginalTitle,Taglines,SortName,ExternalUrls,RemoteTrailers,Genres,ProviderIds,Overview';
const items = async () => (await api('GET', `/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=Series,Season,Episode&Fields=${FIELDS}`)).Items.filter(i => (i.Path || '').includes('/details-test/'));
let list = [];
const at = end => list.find(i => i.Path.endsWith(`{${end}}`) || i.Path.endsWith(`{${end}}.mp4`)) || {};
const page = i => (i.ExternalUrls || []).find(u => u.Name === 'Page d\'origine')?.Url;
const day = d => (d || '').slice(0, 10);
const trailers = i => (i.RemoteTrailers || []).map(t => t.Url.split('=').pop()).sort().join();

const plugin = (await api('GET', '/Plugins')).find(p => /custom ?metadata/i.test(p.Name));
const CONFIG = `/Plugins/${plugin.Id}/Configuration`;
const saved = await api('GET', CONFIG), people = await api('GET', '/CustomMetadata/People'), casts = await api('GET', '/CustomMetadata/People/EpisodeCast');
const setSource = async (test, change) => { const c = await api('GET', CONFIG); c.Sources.filter(test).forEach(s => Object.assign(s, change)); await api('POST', CONFIG, c); };

try {
    const config = structuredClone(saved);
    config.Sources = (config.Sources || []).filter(s => !['de', 'df'].includes(s.Prefix));
    const mapping = { Status: 'state || finished || discontinued || pending', OfficialRating: 'officialRating || adult' };
    const source = { SourceType: 'Api', Enabled: true, MaxRetries: 0, SeriesEndpoint: '/series/{id}', SourceEndpoint: '/sources/{id}', VideoEndpoint: '/videos/{id}' };
    config.Sources.push(
        { ...source, Name: 'Fiches (test)', Prefix: 'de', BaseUrl: `http://${API_HOST}:${API_PORT}/de`, VideoFieldMappings: {}, SourceFieldMappings: {}, SeriesFieldMappings: mapping,
            VideoPageUrl: 'https://exemple.test/v/{id}', SeasonPageUrl: 'javascript:alert({id})', SeriesPageUrl: 'https://exemple.test/s/{ID}?vue=1' },
        { ...source, Name: 'Valeur fixe (test)', Prefix: 'df', BaseUrl: `http://${API_HOST}:${API_PORT}/df`, SeriesFieldMappings: { OfficialRating: 'rating || "FR-12"', Status: '"terminée"' } });
    Object.assign(config, { EnableMetadata: true, EnableCasting: true, EnableCache: false });
    await api('POST', CONFIG, config);
    await call('DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&refreshLibrary=false`);
    const only = t => ({ Type: t, MetadataFetchers: ['Custom Metadata Provider'], MetadataFetcherOrder: ['Custom Metadata Provider'], ImageFetchers: [], ImageFetcherOrder: [] });
    await api('POST', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&collectionType=tvshows&refreshLibrary=true`, { LibraryOptions: { EnableRealtimeMonitor: false, SaveLocalMetadata: false, EnableChapterImageExtraction: false, PathInfos: [{ Path: '/media/details-test' }], TypeOptions: ['Series', 'Season', 'Episode'].map(only) } });
    const ready = () => ['de-s1', 'de-s2', 'de-s3', 'de-s4', 'de-s5', 'de-s6', 'df-s1', 'df-s2'].every(k => at(k).Name && !/\{/.test(at(k).Name)) && at('de-e1').Name === 'Le vent' && at('de-n2').Name === 'Archives';
    await until(async () => { list = await items(); return ready(); }, 90000);
    await idle();
    list = await items();
    check('the test library is read', ready(), list.map(i => [i.Path, i.Name]));

    // ---- a series
    let s = at('de-s1');
    check('series: original title, and tagline with its entities decoded', s.OriginalTitle === 'Northern Secret' && s.Taglines?.[0] === 'Rien n\'est jamais gelé', [s.OriginalTitle, s.Taglines]);
    check('series: « En cours » is a series that continues, from its first year', s.Status === 'Continuing' && s.ProductionYear === 2019 && !s.EndDate, [s.Status, s.ProductionYear, s.EndDate]);
    check('series: « -16 » is an age of 16, 8.2 is 82 out of 100', s.OfficialRating === '16' && s.CriticRating === 82 && Math.abs(s.CommunityRating - 7.4) < 0.01, [s.OfficialRating, s.CriticRating, s.CommunityRating]);
    check('series: a short YouTube address becomes the one Jellyfin plays', s.RemoteTrailers?.length === 1 && s.RemoteTrailers[0].Url === 'https://www.youtube.com/watch?v=dQw4w9WgXcQ', s.RemoteTrailers);
    check('series: the sort title', s.SortName?.toLowerCase() === 'secret nord', s.SortName);
    s = at('de-s2');
    check('series: « finished: true » is ended, with its own years', s.Status === 'Ended' && s.ProductionYear === 2001 && day(s.EndDate) === '2004-12-31', [s.Status, s.ProductionYear, s.EndDate]);
    check('series: « 82 % », a known rating kept, a trailer that is not YouTube left out, the one of its NFO file read', s.CriticRating === 82 && s.OfficialRating === 'TV-14' && trailers(s) === 'AAAAAAAAAAA', [s.CriticRating, s.OfficialRating, s.RemoteTrailers]);
    s = at('de-s3');
    check('series: an unknown status with a last broadcast in the past is ended', s.Status === 'Ended' && s.ProductionYear === 2011 && day(s.EndDate) === '2015-06-01', [s.Status, s.ProductionYear, s.EndDate]);
    check('series: « adult: true » is 18', s.OfficialRating === '18', s.OfficialRating);
    check('series: « COMING_SOON » is announced', at('de-s4').Status === 'Unreleased', at('de-s4').Status);
    s = at('de-s5');
    check('series: a text cut in the middle of an emoji loses that half only', s.Name === 'Sans rien' && s.Overview === 'Aucune de ces informations.', [s.Name, s.Overview]);
    check('series: « published » says nothing, « discontinued: true » after it is ended, and the year in the name of the folder stays', at('de-s6').Status === 'Ended' && at('de-s6').ProductionYear === 1999, [at('de-s6').Status, at('de-s6').ProductionYear]);
    check('series: nothing given (« pending » says nothing), nothing written', !s.Status && !s.OfficialRating && !s.CriticRating && !s.OriginalTitle && !s.Taglines?.length && !s.ProductionYear, s);
    check('a fixed value between quotes, for the whole source', at('df-s1').OfficialRating === 'FR-12' && at('df-s1').Status === 'Ended', [at('df-s1').OfficialRating, at('df-s1').Status]);
    check('… only when the API gives none', at('df-s2').OfficialRating === 'TV-MA', at('df-s2').OfficialRating);

    // ---- seasons, episodes
    const seasons = (await api('GET', `/Shows/${at('de-s1').Id}/Seasons?userId=${login.User.Id}`)).Items.map(i => i.Name);
    check('seasons without a number: in the order of their sort title', seasons.join() === 'Archives,Coulisses', seasons);
    s = at('de-n1');
    check('season: genres, rating and age rating', s.Genres?.join() === 'Making-of' && s.CommunityRating === 6.5 && s.OfficialRating === '12', [s.Genres, s.CommunityRating, s.OfficialRating]);
    check('season: original title', at('de-n2').OriginalTitle === 'Archives, season two', at('de-n2').OriginalTitle);
    check('episode: original title and age rating', at('de-e1').OriginalTitle === 'The Wind' && at('de-e1').OfficialRating === '18', [at('de-e1').OriginalTitle, at('de-e1').OfficialRating]);

    // ---- the page on the source's site
    check('link: the series and the episode', page(at('de-s1')) === 'https://exemple.test/s/s1?vue=1' && page(at('de-e1')) === 'https://exemple.test/v/e1', [at('de-s1').ExternalUrls, at('de-e1').ExternalUrls]);
    check('link: an address that is not a web page is refused', !page(at('de-n1')), at('de-n1').ExternalUrls);
    check('link: a source without an address has none', !page(at('df-s1')), at('df-s1').ExternalUrls);
    await setSource(x => x.Prefix === 'de', { SeasonPageUrl: 'https://exemple.test/n/{id}' });
    list = await items();
    check('link: a corrected address shows at once, without a refresh', page(at('de-n1')) === 'https://exemple.test/n/n1', at('de-n1').ExternalUrls);

    // ---- the source stops answering during a full refresh
    down = true;
    await refreshed('de');
    list = await items();
    s = at('de-s1');
    check('source down: everything stays', s.Status === 'Continuing' && s.OriginalTitle === 'Northern Secret' && s.Taglines?.[0] === 'Rien n\'est jamais gelé' && s.OfficialRating === '16' && s.CriticRating === 82 && s.ProductionYear === 2019 && s.RemoteTrailers?.length === 1 && s.SortName?.toLowerCase() === 'secret nord',
        [s.Status, s.OriginalTitle, s.Taglines, s.OfficialRating, s.CriticRating, s.ProductionYear, s.RemoteTrailers, s.SortName]);
    check('source down: the last year too', at('de-s2').Status === 'Ended' && day(at('de-s2').EndDate) === '2004-12-31', [at('de-s2').Status, at('de-s2').EndDate]);
    down = false;

    // ---- the same source changes its mind, and a local source speaks over it
    SHEETS['/de/series/s1'].state = 'Terminé'; SHEETS['/de/series/s1'].endDate = '2022-05-06';
    SHEETS['/de/series/s1'].premiereDate = '2018-04-03';
    SHEETS['/de/series/s2'].trailer = 'https://youtu.be/CCCCCCCCCCC';
    const local = { ...source, SourceType: 'Local', BaseUrl: 'local://local', Name: 'Fiches à la main (test)', Prefix: 'de', LocalDataId: LOCAL, SourceFieldMappings: {}, VideoFieldMappings: {}, SeriesFieldMappings: {} };
    await api('PUT', `/CustomMetadata/Local/${LOCAL}`, { Series: [
        { Id: 's1', Tagline: 'Écrite à la main', Seasons: [] },
        { Id: 's5', Status: 'À venir', EndDate: '2031', OfficialRating: '-12', OriginalTitle: 'Q&amp;A', Trailer: 'https://www.youtube.com/embed/dQw4w9WgXcQ', SortTitle: 'zzz', Seasons: [] }] });
    const kept = (await api('GET', `/CustomMetadata/Local/${LOCAL}`)).Series[1];
    check('local content: cleaned when it is saved', kept.Status === 'Unreleased' && kept.EndDate === '2031' && kept.OriginalTitle === 'Q&A', kept);
    const withLocal = await api('GET', CONFIG); withLocal.Sources.push(local); await api('POST', CONFIG, withLocal);
    await refreshed('de');
    list = await items();
    s = at('de-s1');
    check('refreshed: the new status and the last year', s.Status === 'Ended' && day(s.EndDate) === '2022-05-06', [s.Status, s.EndDate]);
    check('refreshed: the year follows a corrected release date', s.ProductionYear === 2018 && day(s.PremiereDate) === '2018-04-03', [s.ProductionYear, s.PremiereDate]);
    check('refreshed: the trailer of the source comes with the one of the NFO file', trailers(at('de-s2')) === 'AAAAAAAAAAA,CCCCCCCCCCC', at('de-s2').RemoteTrailers);
    check('local over the API: the typed tagline, the rest from the API', s.Taglines?.[0] === 'Écrite à la main' && s.OriginalTitle === 'Northern Secret' && s.OfficialRating === '16', [s.Taglines, s.OriginalTitle, s.OfficialRating]);
    s = at('de-s5');
    check('local: status, age rating, original title, trailer', s.Status === 'Unreleased' && s.OfficialRating === '12' && s.OriginalTitle === 'Q&A' && s.RemoteTrailers?.[0]?.Url === 'https://www.youtube.com/watch?v=dQw4w9WgXcQ', [s.Status, s.OfficialRating, s.OriginalTitle, s.RemoteTrailers]);

    // ---- a corrected trailer takes the place of the former one, and only of that one
    SHEETS['/de/series/s2'].trailer = 'https://youtu.be/DDDDDDDDDDD';
    await refreshed('de');
    list = await items();
    check('a corrected trailer replaces the former one, the one of the NFO file stays', trailers(at('de-s2')) === 'AAAAAAAAAAA,DDDDDDDDDDD' && at('de-s2').RemoteTrailers.some(t => t.Url.endsWith('DDDDDDDDDDD') && /^Bande-annonce/.test(t.Name)), at('de-s2').RemoteTrailers);

    // ---- a person of the directory Jellyfin has never seen
    const stamp = Date.now().toString(36).slice(-5), person = { Id: `d${stamp}`.slice(0, 6), Name: `Inconnue ${stamp}`, Bio: 'Une vie en mer.', BirthDate: '1980-02-03', BirthPlace: 'Brest', Links: [], Backdrops: [], Networks: [] };
    await api('PUT', '/CustomMetadata/People', { ...people, People: [...people.People, person] });
    await api('PUT', '/CustomMetadata/People/EpisodeCast', { ...casts, Episodes: [...(casts.Episodes || []), { Type: 'series', Key: 'de-s2', Cascade: false, Cast: [{ PersonId: person.Id, Role: 'Gardienne', Type: 'Actor' }] }] });
    await api('POST', '/CustomMetadata/People/Apply', { SeriesKeys: ['de-s2'] });
    const known = await until(async () => { const r = await call('GET', `/Persons/${encodeURIComponent(person.Name)}?userId=${login.User.Id}`); return r.status === 200 && r.json.Overview ? r.json : null; }, 15000);
    check('a person Jellyfin did not know: her page is written after the series', known?.Overview === 'Une vie en mer.' && day(known.PremiereDate) === '1980-02-03' && known.ProductionLocations?.[0] === 'Brest', known);
    // … and when Jellyfin itself asks (« Actualiser » on the person's page)
    if (known) {
        await api('POST', `/Items/${known.Id}`, { ...known, Overview: '', LockData: false });
        await api('POST', `/Items/${known.Id}/Refresh?metadataRefreshMode=FullRefresh&imageRefreshMode=None&replaceAllMetadata=true`);
        const again = await until(async () => { const r = await api('GET', `/Items/${known.Id}?userId=${login.User.Id}`); return r.Overview ? r : null; }, 15000);
        check('a refresh of the person asks the directory', again?.Overview === 'Une vie en mer.' && again.Name === person.Name, again && [again.Name, again.Overview]);
    }

    // ---- screens ----------------------------------------------------------------------------------------------------
    if (withUi) {
        const browser = await chromium.launch({ channel: 'chrome' });
        try {
            const tab = await (await browser.newContext({ viewport: { width: 1440, height: 900 }, locale: 'fr-FR' })).newPage();
            const errors = [];
            tab.on('pageerror', e => errors.push(e.stack.split('\n').slice(0, 4).join(' ← ')));
            await tab.goto(url + '/web/');
            await tab.waitForSelector('#txtManualName', { state: 'attached' });
            // hidden behind a button on a server that lists its users
            if (!await tab.isVisible('#txtManualName')) await tab.click('.btnManual');
            await tab.fill('#txtManualName', 'admin'); await tab.fill('#txtManualPassword', 'admin'); await tab.keyboard.press('Enter');
            await tab.waitForSelector('.homePage:not(.hide), #indexPage:not(.hide)', { timeout: 20000 });
            tab.setDefaultTimeout(12000);
            const C = '#CustomMetadataConfigPage';
            const shot = async (name, what) => { await tab.waitForTimeout(500); await (what ? tab.locator(what) : tab).screenshot({ path: `${out}/${name}.png` }); console.log('📸', `${out}/${name}.png`); };
            const wide = () => tab.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
            const section = async name => {
                if (['video', 'season', 'series'].includes(name)) { await tab.click(`${C} #editorView [data-go="group-video"]`); await tab.click(`${C} .cm-subitem[data-go="${name}"]`); }
                else { await tab.click(`${C} #editorView .cm-nav-item[data-go="${name}"]`); }
                await tab.waitForSelector(`${C} .cm-pane[data-section="${name}"]:not([hidden])`);
            };
            const edit = async name => {
                await tab.goto(`${url}/web/#/home`); await tab.waitForTimeout(400);
                await tab.goto(`${url}/web/#/configurationpage?name=Custom%20Metadata%20Provider`);
                await tab.waitForSelector(`${C} button[onclick^="editSource("]:visible`, { timeout: 20000 });
                const index = (await api('GET', CONFIG)).Sources.findIndex(x => x.Name === name);
                await tab.evaluate(i => window.editSource(i), index);
                await tab.waitForSelector(`${C} #srcName:visible`);
            };
            await edit('Fiches (test)');
            check('settings: the link to the site is unfolded when it is filled', await tab.isVisible(`${C} #srcPageSeries`) && (await tab.inputValue(`${C} #srcPageSeries`)) === 'https://exemple.test/s/{ID}?vue=1');
            await shot('D1-lien-1440', `${C} #srcPages`);
            await section('series');
            check('settings: the fields that were missing are there, filled', (await tab.inputValue(`${C} #srcSeriesEnd`)) === 'endDate' && (await tab.inputValue(`${C} #srcSeriesTags`)) === 'tags' && (await tab.inputValue(`${C} #srcSeriesDate`)) === 'premiereDate' && await tab.isVisible(`${C} #srcSeriesBanner`));
            check('settings: the rarely filled ones are folded', await tab.isHidden(`${C} #srcSeriesTagline`) && await tab.isHidden(`${C} #srcSeriesCast`));
            await shot('D2-serie-1440', `${C} .cm-pane[data-section="series"]`);
            for (const fold of await tab.$$(`${C} .cm-pane[data-section="series"] .cm-fold > summary`)) await fold.click();
            await shot('D3-serie-depliee-1440', `${C} .cm-pane[data-section="series"]`);
            await tab.fill(`${C} #srcSeriesTagline`, 'infos.accroche'); await tab.fill(`${C} #srcSeriesEnd`, 'infos.fin');
            await section('season');
            await shot('D4-saison-1440', `${C} .cm-pane[data-section="season"]`);
            await tab.fill(`${C} #srcSourceGenres`, 'infos.genres');
            await section('video');
            await tab.locator(`${C} .cm-pane[data-section="video"] .cm-fold > summary`).first().click();
            await shot('D5-video-1440', `${C} .cm-pane[data-section="video"]`);
            await tab.fill(`${C} #srcVideoAge`, '"16"');
            await section('general');
            await tab.fill(`${C} #srcPageVideo`, 'https://exemple.test/regarder/{id}');
            await tab.click(`${C} #btnSaveStay`);
            const stored = await until(async () => { const x = (await api('GET', CONFIG)).Sources.find(y => y.Prefix === 'de' && y.SourceType !== 'Local'); return x.VideoPageUrl.includes('regarder') ? x : null; });
            check('settings: what was typed is stored', stored?.SeriesFieldMappings.Tagline === 'infos.accroche' && stored.SeriesFieldMappings.EndDate === 'infos.fin' && stored.SourceFieldMappings.Genres === 'infos.genres' && stored.VideoFieldMappings.OfficialRating === '"16"', stored);
            check('settings: the untouched fields keep their value', stored?.SeriesFieldMappings.Status === mapping.Status && stored.SeriesFieldMappings.OfficialRating === 'officialRating || adult' && stored.SeriesFieldMappings.CastName === 'name', stored?.SeriesFieldMappings);
            await tab.setViewportSize({ width: 412, height: 860 }); await tab.waitForTimeout(300);
            await section('series');
            check('settings, phone: nothing wider than the screen', await wide() <= 0, await wide());
            await shot('D6-serie-412');
            await tab.setViewportSize({ width: 1440, height: 900 });

            // The local content
            await edit('Fiches à la main (test)');
            await section('content');
            await tab.click(`${C} .cm-t-item[data-node="s:s5"]`);
            check('local content: the filled facts are unfolded', (await tab.inputValue(`${C} #lf-OfficialRating`)) === '-12' && (await tab.inputValue(`${C} #lf-Status`)) === 'Unreleased');
            await tab.locator(`${C} #lfSheet`).scrollIntoViewIfNeeded();
            await shot('D7-contenu-1440');
            await tab.fill(`${C} #lf-Tagline`, 'Tapée ici'); await tab.selectOption(`${C} #lf-Status`, 'Ended'); await tab.fill(`${C} #lf-EndDate`, '2020');
            await tab.click(`${C} #btnSaveStay`);
            const typed = await until(async () => { const x = (await api('GET', `/CustomMetadata/Local/${LOCAL}`)).Series.find(y => y.Id === 's5'); return x.Tagline === 'Tapée ici' ? x : null; });
            check('local content: what was typed is stored', typed?.Status === 'Ended' && typed.EndDate === '2020' && typed.SortTitle === 'zzz', typed);

            // The series' page
            await tab.goto(`${url}/web/#/details?id=${at('de-s1').Id}`);
            await tab.waitForSelector('.itemDetailPage:not(.hide) .itemMiscInfo');
            const text = await until(() => tab.evaluate(() => { const t = document.querySelector('.itemDetailPage:not(.hide)')?.innerText || ''; return /Page d'origine/.test(t) ? t : null; }), 10000);
            check('the series\' page: years, tagline, original title, link', /2018/.test(text) && /2022/.test(text) && /Écrite à la main/.test(text) && /Northern Secret/.test(text), text?.slice(0, 500));
            await shot('D8-page-serie-1440');
            check('no script error', errors.length === 0, errors);
        } finally {
            await browser.close();
        }
    }
} catch (e) {
    check('the script ran to its end', false, e.stack);
} finally {
    for (const [method, route, body] of [['POST', CONFIG, saved], ['PUT', '/CustomMetadata/People/EpisodeCast', casts], ['PUT', '/CustomMetadata/People', people], ['DELETE', `/CustomMetadata/Local/${LOCAL}`],
        ['DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&refreshLibrary=true`]]) {
        const r = await call(method, route, body).catch(e => ({ status: 0, json: e.message }));
        if (!(r.status >= 200 && r.status < 300)) check(`put back: ${method} ${route}`, false, r);
    }
    fs.rmSync(ROOT, { recursive: true, force: true });
    server.close();
}
console.log(`\n${passed} PASS, ${failed} FAIL`);
process.exit(failed ? 1 : 0);
