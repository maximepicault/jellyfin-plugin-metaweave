// Episodes and photo albums sharing an identifier (SourceConfiguration.LinkEpisodeAlbums) on a real Jellyfin: which
// albums and photos reach the episode's gallery, who may see them, the image search, the "Photos" button, the source
// editor's check boxes, and what an album takes from its episode (SyncEpisodeAlbums): title, date, "date number title"
// sort title, people, and the release date on its photos and videos. Then the listing of the linked albums in a local
// source of the same prefix. node episode-albums-real.mjs <url> <out_dir> <host_media_dir>
// <host_media_dir> is the folder the container mounts as /media. Needs the demo series of ui-test.sh. Writes its own
// albums and library, a temporary user; restores the plugin configuration and removes everything.
import fs from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { chromium } from 'playwright';

const [url = 'http://localhost:8097', out = '/tmp/episode-albums-shots', media = path.join(process.env.HOME, '.cache/cm-ui-test/media')] = process.argv.slice(2);
const AUTH = 'MediaBrowser Client="ui-test", Device="cli", DeviceId="cm-episode-albums", Version="1.0"';
const LIBRARY = 'Albums liés (test)';
const ROOT = path.join(media, 'episode-albums-test');
const sleep = ms => new Promise(r => setTimeout(r, ms));
let passed = 0, failed = 0;
const check = (label, ok, detail) => { if (ok) { passed++; console.log('PASS', label); } else { failed++; console.log('FAIL', label, detail === undefined ? '' : JSON.stringify(detail)); } };

function picture(file, color, size = '1200x800') {
    fs.mkdirSync(path.dirname(file), { recursive: true });
    execFileSync('ffmpeg', ['-loglevel', 'error', '-y', '-f', 'lavfi', '-i', `color=c=${color}:s=${size}`, '-frames:v', '1', file]);
}
fs.rmSync(ROOT, { recursive: true, force: true });
fs.mkdirSync(out, { recursive: true });
const TAGGED = `${ROOT}/Séance {DM-A1V1}`;                       // the tag in another case than the episode's
picture(`${TAGGED}/img10.jpg`, 'teal');
picture(`${TAGGED}/img2.jpg`, 'olive', '800x1200');
picture(`${TAGGED}/Coulisses/sous-album.jpg`, 'maroon');           // a sub-album's photo: left out
execFileSync('ffmpeg', ['-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'testsrc2=s=640x360:d=2', '-c:v', 'libx264', '-pix_fmt', 'yuv420p', `${TAGGED}/clip.mp4`]);
picture(`${ROOT}/Zoé {dm-a1v1}/deuxieme.jpg`, 'navy');           // a second album with the same identifier
picture(`${ROOT}/Sans identifiant/saisi.jpg`, 'purple');           // linked by an external id typed in Jellyfin
picture(`${ROOT}/Autre {dm-zzz}/etranger.jpg`, 'gray');            // linked to nothing

const login = async (name, pw) => (await fetch(`${url}/Users/AuthenticateByName`, { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: AUTH.replace('cm-episode-albums', 'cm-ea-' + name) }, body: JSON.stringify({ Username: name, Pw: pw }) })).json();
const admin = await login('admin', 'admin');
const headers = token => ({ 'Content-Type': 'application/json', Authorization: `${AUTH}, Token="${token}"` });
const H = headers(admin.AccessToken);
H.Authorization = `MediaBrowser Token="${admin.AccessToken}"`;
async function api(method, route, body) {
    const r = await fetch(url + route, { method, headers: H, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await r.text();
    if (!r.ok) throw new Error(`${method} ${route} → ${r.status} ${text.slice(0, 300)}`);
    return text ? JSON.parse(text) : null;
}
const raw = (route, h = H) => fetch(route.startsWith('http') ? route : `${url}/${route.replace(/^\//, '')}`, { headers: h });
async function idle() {
    await sleep(4000);
    for (let i = 0; i < 120; i++) {
        const tasks = await api('GET', '/ScheduledTasks?isHidden=false');
        if (!tasks.some(t => t.State === 'Running')) { await sleep(3000); return; }
        await sleep(2000);
    }
}
const items = async query => (await api('GET', `/Items?userId=${admin.User.Id}&Recursive=true&Fields=Path&${query}`)).Items;

const plugin = (await api('GET', '/Plugins')).find(p => /custom ?metadata/i.test(p.Name));
const saved = await api('GET', `/Plugins/${plugin.Id}/Configuration`);
const configure = async (linked, extra = {}, sync = false) => {
    const config = structuredClone(saved);
    config.EnableEpisodePhotos = true;
    Object.assign(config, extra);
    Object.assign(config.Sources.find(s => s.Prefix === 'dm'), { LinkEpisodeAlbums: linked, SyncEpisodeAlbums: sync });
    await api('POST', `/Plugins/${plugin.Id}/Configuration`, config);
};
let guest = null, browser = null, localData = null;
try {
    await configure(false);
    try { await api('DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&refreshLibrary=true`); await idle(); } catch { /* not there */ }
    await api('POST', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&collectionType=homevideos&refreshLibrary=true`, { LibraryOptions: { EnablePhotos: true, EnableRealtimeMonitor: false, PathInfos: [{ Path: '/media/episode-albums-test' }] } });
    await idle();

    const episodes = await items('IncludeItemTypes=Episode&IsMissing=false&Limit=1000');
    const episode = episodes.find(e => /\{dm-a1v1\}/.test(e.Path || '')), other = episodes.find(e => /\{dm-a1v2\}/.test(e.Path || ''));
    check('demo episodes found', !!episode && !!other);
    const library = await items('IncludeItemTypes=Photo,PhotoAlbum,Folder');
    const photo = name => library.find(i => (i.Path || '').endsWith('/' + name));
    check('test albums are in the library', ['img2.jpg', 'img10.jpg', 'deuxieme.jpg', 'saisi.jpg', 'etranger.jpg', 'sous-album.jpg'].every(photo), library.map(i => i.Path));

    const list = async (item, h) => { const r = await raw(`CustomMetadata/Photos/${item.Id}`, h); return r.ok ? (await r.json()).Photos : r.status; };
    const names = photos => photos.map(p => p.Name).join('|');

    const before = await list(episode);
    check('check box off: no album photo', !before.some(p => p.Key.startsWith('.album-')), names(before));

    await configure(true);
    let photos = await list(episode);
    let fromAlbums = photos.filter(p => p.Key.startsWith('.album-'));
    check('check box on: the photos of both albums, natural order, no sub-album, no video, any case of the tag',
        names(fromAlbums) === 'img2.jpg|img10.jpg|deuxieme.jpg', names(photos));
    check('album photos come after the episode\'s own', names(photos) === names([...before, ...fromAlbums]), names(photos));
    check('sizes are given', fromAlbums[0].Width === 800 && fromAlbums[0].Height === 1200, fromAlbums[0]);
    check('another episode gets nothing from these albums', !(await list(other)).some(p => p.Key.startsWith('.album-')));

    const untagged = library.find(i => (i.Path || '').endsWith('/Sans identifiant'));
    const full = await api('GET', `/Items/${untagged.Id}?userId=${admin.User.Id}`);
    await api('POST', `/Items/${untagged.Id}`, { ...full, ProviderIds: { ...full.ProviderIds, custom: 'dm-a1v1' } });
    photos = await list(episode);
    fromAlbums = photos.filter(p => p.Key.startsWith('.album-'));
    check('an untagged album linked by its external id', fromAlbums.some(p => p.Name === 'saisi.jpg') && fromAlbums.length === 4, names(photos));

    const first = fromAlbums[0];
    const thumb = await raw(first.ThumbnailUrl + '?width=320');
    check('thumbnail is a WebP', thumb.status === 200 && thumb.headers.get('content-type') === 'image/webp', thumb.status);
    check('original is served', (await raw(first.ImageUrl)).status === 200);
    check('without a session: 401', (await raw(first.ImageUrl, {})).status === 401);
    const id = item => item.Id.replace(/-/g, '');
    const route = (item, key) => `CustomMetadata/Photos/${item.Id}/Image/${key}`;
    for (const [label, item, key] of [
        ['a photo of an unrelated album', episode, `.album-${id(photo('etranger.jpg'))}`],
        ['a sub-album photo', episode, `.album-${id(photo('sous-album.jpg'))}`],
        ['a video of the album', episode, `.album-${id((await items('IncludeItemTypes=Video')).find(v => (v.Path || '').endsWith('/clip.mp4')))}`],
        ['an item that is no photo', episode, `.album-${id(other)}`],
        ['a malformed key', episode, '.album-..%2F..%2Fetc'],
        ['the album photo asked through another episode', other, first.Key]]) {
        const status = (await raw(route(item, key))).status;
        check(`refused ${label}: 404`, status === 404, status);
    }

    // ---- a user who sees the series but not the albums' library
    const folders = await api('GET', '/Library/VirtualFolders');
    guest = await api('POST', '/Users/New', { Name: 'albums-guest', Password: 'albums-guest' });
    await api('POST', `/Users/${guest.Id}/Policy`, { ...guest.Policy, EnableAllFolders: false, EnabledFolders: folders.filter(f => f.Name !== LIBRARY).map(f => f.ItemId) });
    const session = await login('albums-guest', 'albums-guest');
    const G = { Authorization: `MediaBrowser Token="${session.AccessToken}"` };
    const seen = await list(episode, G);
    check('a user without the albums library: the episode\'s own photos only', Array.isArray(seen) && names(seen) === names(before), seen);
    check('a user without the albums library: 404 on an album photo and its thumbnail', (await raw(first.ImageUrl, G)).status === 404 && (await raw(first.ThumbnailUrl, G)).status === 404);
    const guestSearch = await raw(`Items/${episode.Id}/RemoteImages?providerName=${encodeURIComponent("Photos de l'épisode")}&IncludeAllLanguages=true`, G);
    const guestImages = guestSearch.ok ? (await guestSearch.json()).Images : [];
    check('a user without the albums library: no album photo through the image search', !guestImages.some(i => i.Url.includes('.album-')), guestImages.map(i => i.Url));
    await api('POST', `/Users/${guest.Id}/Policy`, { ...guest.Policy, EnableAllFolders: true });
    check('the same user with the library sees them', (await list(episode, G)).length === photos.length && (await raw(first.ImageUrl, G)).status === 200);

    const search = (await api('GET', `/Items/${episode.Id}/RemoteImages?providerName=${encodeURIComponent("Photos de l'épisode")}&IncludeAllLanguages=true`)).Images;
    const linked = search.filter(i => i.Url.includes('.album-'));
    check('image search offers the album photos', linked.length === 4 && search.length === photos.length, search.map(i => i.Url));
    check('their signed link opens without a session', !!linked.length && (await raw(linked[0].Url, {})).status === 200);

    // ---- jellyfin-web: the button, the wall, the source editor
    browser = await chromium.launch({ channel: 'chrome' });
    const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    page.on('console', m => { if (m.text().includes('[photos]')) { errors.push(m.text()); } });
    await page.goto(url + '/web/#/login');
    await page.fill('#txtManualName', 'admin'); await page.fill('#txtManualPassword', 'admin'); await page.keyboard.press('Enter');
    await page.waitForFunction(() => !location.hash.includes('login'));
    await sleep(1500);
    await page.goto(`${url}/web/#/details?id=${episode.Id}`);
    const button = page.locator('.itemDetailPage:not(.hide) .eg-btn');
    await button.waitFor({ timeout: 20000 });
    check('the button counts the album photos', (await button.textContent()).includes(String(photos.length)), await button.textContent());
    await sleep(1500);
    await page.screenshot({ path: `${out}/1-episode.png` });
    await button.click();
    await page.waitForFunction(n => document.querySelectorAll('.eg-tile img.eg-loaded').length === n, photos.length, { timeout: 20000 });
    await sleep(800);
    await page.screenshot({ path: `${out}/2-wall.png` });
    await page.keyboard.press('Escape');

    const root = '#CustomMetadataConfigPage';
    const openSource = async () => {
        await page.goto(url + '/web/#/dashboard'); await sleep(800);
        await page.goto(url + '/web/#/configurationpage?name=Custom%20Metadata%20Provider');
        await page.locator(`${root} article.cm-card`, { hasText: 'Démo API' }).getByRole('button', { name: 'Modifier' }).click();
        await sleep(900);
    };
    const stored = async () => (await api('GET', `/Plugins/${plugin.Id}/Configuration`)).Sources.find(s => s.Prefix === 'dm').LinkEpisodeAlbums;
    await openSource();
    const box = page.locator(`${root} #srcLinkEpisodeAlbums`);
    check('page: the box shows the stored choice', await box.isChecked());
    await box.scrollIntoViewIfNeeded();
    await page.screenshot({ path: `${out}/3-source-1440.png` });
    await box.uncheck();
    await page.click(`${root} #btnSaveStay`); await sleep(2500);
    check('page: unticking is saved', await stored() === false, await stored());
    await openSource();
    check('page: and shown unticked again', !(await box.isChecked()));
    await box.check();
    await page.click(`${root} #btnSaveStay`); await sleep(2500);
    check('page: ticking is saved', await stored() === true, await stored());
    await page.setViewportSize({ width: 412, height: 880 }); await sleep(600);
    await box.scrollIntoViewIfNeeded();
    await page.screenshot({ path: `${out}/4-source-mobile.png` });
    const wide = await page.$eval(`${root} #srcLinkEpisodeAlbums`, e => { const r = e.closest('label').getBoundingClientRect(); return [r.left, r.right, innerWidth]; });
    check('page: the box fits the mobile screen', wide[0] >= 0 && wide[1] <= wide[2] + 1, wide);
    check('page: no script error', errors.filter(e => !/player cannot be null|reading 'selectedIndex'/.test(e)).length === 0, errors);

    // ---- the album takes its episode's title and date, and sorts by the episode's number
    const pad = (n, w) => String(n).padStart(w, '0');
    const item = id => api('GET', `/Items/${id}?userId=${admin.User.Id}`);
    const sortName = async id => (await api('GET', `/Items?userId=${admin.User.Id}&Ids=${id}&Fields=SortName`)).Items[0].SortName;
    const until = async (test, seconds = 25) => { for (let i = 0; i < seconds; i++) { if (await test()) { return true; } await sleep(1000); } return false; };
    const tagged = library.find(i => (i.Path || '').endsWith('/Séance {DM-A1V1}'));
    const unrelated = library.find(i => (i.Path || '').endsWith('/Autre {dm-zzz}'));
    const source = await item(episode.Id);
    const original = await item(tagged.Id);
    check('without the second box: the album keeps its own title', original.Name !== source.Name, [original.Name, source.Name]);

    await configure(true, {}, true);
    const followed = await until(async () => (await item(tagged.Id)).Name === source.Name);
    const album = await item(tagged.Id);
    check('saving the settings: the album takes the episode\'s title', followed, [album.Name, source.Name]);
    check('and its release date', !!source.PremiereDate && album.PremiereDate === source.PremiereDate && album.ProductionYear === new Date(source.PremiereDate).getUTCFullYear(), [album.PremiereDate, source.PremiereDate, album.ProductionYear]);
    const sortTitle = (date, number, name) => `${date.slice(0, 10).replace(/-/g, '')} ${pad(number, 3)} ${name}`;
    const expected = sortTitle(source.PremiereDate, source.IndexNumber, source.Name);
    check('and a sort title "date number title"', album.ForcedSortName === expected, [album.ForcedSortName, expected]);
    const sorted = await sortName(tagged.Id);
    check('which Jellyfin sorts by', /^\d{10} \d{10} /.test(sorted), sorted);
    check('the album linked by its external id follows too', (await item(untagged.Id)).Name === source.Name);
    // ---- the photos and videos take the episode's date, the album its people
    const fileId = async name => (await items('IncludeItemTypes=Photo,Video')).find(i => (i.Path || '').endsWith('/' + name)).Id;
    const ids = { first: await fileId('img2.jpg'), second: await fileId('img10.jpg'), clip: await fileId('clip.mp4'), sub: await fileId('sous-album.jpg'), other: await fileId('etranger.jpg') };
    const dated = async (key, date) => (await item(ids[key])).PremiereDate === date;
    check('the photos and the video of the album take the release date', await until(async () => await dated('first', source.PremiereDate) && await dated('second', source.PremiereDate) && await dated('clip', source.PremiereDate)),
        [(await item(ids.first)).PremiereDate, (await item(ids.clip)).PremiereDate, source.PremiereDate]);
    check('a photo of a sub-album and one of an unrelated album do not', !(await dated('sub', source.PremiereDate)) && !(await dated('other', source.PremiereDate)));
    await api('POST', `/Items/${ids.first}`, { ...(await item(ids.first)), PremiereDate: '2001-02-03T00:00:00.0000000Z' });
    check('a photo whose date is changed takes the episode\'s again', await until(() => dated('first', source.PremiereDate)), (await item(ids.first)).PremiereDate);
    await api('POST', `/Items/${ids.second}`, { ...(await item(ids.second)), PremiereDate: '2001-02-03T00:00:00.0000000Z', LockData: true });
    await sleep(8000);
    check('a locked photo keeps its date', (await item(ids.second)).PremiereDate.startsWith('2001-02-03'), (await item(ids.second)).PremiereDate);
    await api('POST', `/Items/${ids.second}`, { ...(await item(ids.second)), LockData: false });

    const cast = async id => (await api('GET', `/CustomMetadata/AlbumCast/Item/${id}`)).map(m => `${m.Name}:${m.Type}:${m.Role || ''}`);
    await api('POST', `/Items/${episode.Id}`, { ...source, People: [{ Name: 'Camille Essai', Type: 'Actor', Role: 'Guide' }, { Name: 'Zoé Essai', Type: 'Director' }] });
    const linkedCast = async () => { const c = await cast(tagged.Id); return c.includes('Camille Essai:Actor:Guide') && c.some(m => m.startsWith('Zoé Essai:Director')); };
    check('the episode\'s people are linked to the album', await until(linkedCast), await cast(tagged.Id));
    check('not to the unrelated album, nor to the photos', (await cast(unrelated.Id)).length === 0 && (await cast(ids.first)).length === 0, [await cast(unrelated.Id), await cast(ids.first)]);
    await api('POST', `/Items/${episode.Id}`, { ...source, People: [{ Name: 'Camille Essai', Type: 'Actor', Role: 'Guide' }] });
    check('someone taken off the episode leaves the album', await until(async () => !(await cast(tagged.Id)).some(m => m.startsWith('Zoé Essai'))), await cast(tagged.Id));

    check('an unrelated album is left alone', (await item(unrelated.Id)).Name === unrelated.Name && !(await item(unrelated.Id)).ForcedSortName);

    await api('POST', `/Items/${episode.Id}`, { ...source, Name: 'Titre corrigé', PremiereDate: '2021-03-04T00:00:00.0000000Z' });
    check('an edited episode: its albums follow', await until(async () => {
        const a = await item(tagged.Id);
        return a.Name === 'Titre corrigé' && a.PremiereDate.startsWith('2021-03-04') && a.ForcedSortName === sortTitle('2021-03-04', source.IndexNumber, 'Titre corrigé');
    }), await item(tagged.Id));
    check('and their photos', await until(async () => (await item(ids.first)).PremiereDate.startsWith('2021-03-04')), (await item(ids.first)).PremiereDate);

    await api('POST', `/Items/${tagged.Id}`, { ...(await item(tagged.Id)), Name: 'Saisi à la main' });
    check('an unlocked album edited by hand takes the episode\'s title again', await until(async () => (await item(tagged.Id)).Name === 'Titre corrigé'));
    await api('POST', `/Items/${tagged.Id}`, { ...(await item(tagged.Id)), Name: 'Nom verrouillé', LockedFields: ['Name'] });
    await sleep(8000);
    const locked = await item(tagged.Id);
    check('a locked name is kept, the sort title built on it', locked.Name === 'Nom verrouillé' && locked.ForcedSortName.endsWith(' Nom verrouillé'), [locked.Name, locked.ForcedSortName]);
    await api('POST', `/Items/${tagged.Id}`, { ...locked, Name: 'Album verrouillé', ForcedSortName: 'zzz', LockedFields: [], LockData: true });
    await sleep(8000);
    const whole = await item(tagged.Id);
    check('a locked album is left alone', whole.Name === 'Album verrouillé' && whole.ForcedSortName === 'zzz', [whole.Name, whole.ForcedSortName]);
    await api('POST', `/Items/${episode.Id}`, source);

    await api('POST', `/Items/${untagged.Id}`, { ...(await item(untagged.Id)), LockData: false });
    await api('POST', `/Items/${episode.Id}`, { ...source, ParentIndexNumber: 2 });
    await sleep(8000);
    check('the season number does not enter the sort title', (await item(untagged.Id)).ForcedSortName === expected, (await item(untagged.Id)).ForcedSortName);
    await api('POST', `/Items/${episode.Id}`, source);

    await configure(true);
    await openSource();
    const syncBox = page.locator(`${root} #srcSyncEpisodeAlbums`);
    check('page: the second box shows under the first, unticked', await syncBox.isVisible() && !(await syncBox.isChecked()));
    await box.uncheck();
    check('page: it hides when the first is unticked', !(await syncBox.isVisible()));
    await box.check();
    await syncBox.check();
    await syncBox.scrollIntoViewIfNeeded();
    await page.screenshot({ path: `${out}/5-sync-mobile.png` });
    await page.click(`${root} #btnSaveStay`); await sleep(2500);
    const storedSync = async () => (await api('GET', `/Plugins/${plugin.Id}/Configuration`)).Sources.find(s => s.Prefix === 'dm').SyncEpisodeAlbums;
    check('page: the second box is saved', await storedSync() === true, await storedSync());
    await page.setViewportSize({ width: 1440, height: 900 }); await sleep(600);
    await syncBox.scrollIntoViewIfNeeded();
    await page.screenshot({ path: `${out}/6-sync-1440.png` });
    await box.uncheck();
    await page.click(`${root} #btnSaveStay`); await sleep(2500);
    check('page: unticking the first also saves the second off', await storedSync() === false, await storedSync());
    check('page: still no script error', errors.filter(e => !/player cannot be null|reading 'selectedIndex'/.test(e)).length === 0, errors);

    // ---- a local source of the same prefix lists the linked albums and their files
    const LOCAL = 'e9a1b2c3d4e5f607';
    const listing = async (linked = true) => {
        const config = structuredClone(saved);
        config.Sources.find(s => s.Prefix === 'dm').LinkEpisodeAlbums = linked;
        config.Sources.push({ Name: 'Albums locaux liés (test)', Prefix: 'dm', SourceType: 'Local', Enabled: true, BaseUrl: 'local://local', LocalDataId: LOCAL, ContentVideo: false, ContentAlbums: true });
        await api('POST', `/Plugins/${plugin.Id}/Configuration`, config);
    };
    localData = LOCAL;
    const content = () => api('GET', `/CustomMetadata/Local/${LOCAL}`);
    const files = album => (album?.Photos || []).map(p => p.File).sort().join('|');
    await listing(false);
    await sleep(8000);
    check('local: nothing listed without the link', (await content()).Albums.length === 0, (await content()).Albums);
    await listing();
    const all = ['clip.mp4', 'deuxieme.jpg', 'img10.jpg', 'img2.jpg', 'saisi.jpg'].join('|');
    check('local: the linked albums appear, one entry per identifier', await until(async () => files((await content()).Albums[0]) === all), await content());
    let local = await content();
    const entry = local.Albums[0];
    check('local: same identifier, the episode\'s title, nothing else; no entry for the unrelated album',
        local.Albums.length === 1 && entry.Id === 'dm-a1v1' && entry.Title === (await item(episode.Id)).Name && !entry.PremiereDate && entry.Photos.every(p => !p.Title), local.Albums);
    entry.Title = 'Mon titre';
    entry.Overview = 'Écrit à la main';
    entry.Photos = [{ File: 'IMG2.JPG', Title: 'Ma photo' }, { File: 'disparue.jpg', Title: 'Gardée' }];
    await api('PUT', `/CustomMetadata/Local/${LOCAL}`, local);
    await listing();
    check('local: the missing files come back to the list', await until(async () => (await content()).Albums[0].Photos.length === 6), await content());
    local = await content();
    check('local: what was typed is kept, no file twice', local.Albums.length === 1 && local.Albums[0].Title === 'Mon titre' && local.Albums[0].Overview === 'Écrit à la main'
        && local.Albums[0].Photos.find(p => p.File === 'IMG2.JPG')?.Title === 'Ma photo' && local.Albums[0].Photos.some(p => p.File === 'disparue.jpg' && p.Title === 'Gardée')
        && !local.Albums[0].Photos.some(p => p.File === 'img2.jpg'), local.Albums[0]);
    picture(`${TAGGED}/tardive.jpg`, 'yellow');
    await api('POST', '/Library/Refresh');
    check('local: a file added later joins the list after the scan', await until(async () => (await content()).Albums[0].Photos.some(p => p.File === 'tardive.jpg'), 90), files((await content()).Albums[0]));
    await idle();
    await api('PUT', `/CustomMetadata/Local/${LOCAL}`, { Version: 1, Series: [], Albums: [] });
    await listing();
    check('local: a deleted entry comes back while the album stays linked', await until(async () => (await content()).Albums[0]?.Id === 'dm-a1v1'), await content());

    await configure(true, { EnableEpisodePhotos: false });
    check('gallery off: nothing served', (await list(episode)).length === 0 && (await raw(first.ImageUrl)).status === 404);
} finally {
    await browser?.close();
    if (guest) { await api('DELETE', `/Users/${guest.Id}`); }
    if (localData) { try { await api('DELETE', `/CustomMetadata/Local/${localData}`); } catch { /* nothing stored */ } }
    await api('POST', `/Plugins/${plugin.Id}/Configuration`, saved);
    try { await api('DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&refreshLibrary=true`); } catch { /* not created */ }
    fs.rmSync(ROOT, { recursive: true, force: true });
}
console.log(`\n${passed} PASS, ${failed} FAIL`);
process.exit(failed ? 1 : 0);
