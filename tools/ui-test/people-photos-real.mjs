// The « Photos » view of the People screen's « Distribution » tab, on a real Jellyfin: browsing the albums, linking people to
// albums and to several photos at once (folders and files WITHOUT any identifier included), saving, applying, and what the
// server then answers for each element. Then people taken off files that an album gives them, and an album that follows its
// episode: one chip per person, and the pictures of the people the episode's source names (fake API on port 8769).
// node people-photos-real.mjs <url> <out_dir> <host_media_dir>
// <host_media_dir> is the folder the container mounts as /media. Own media (ffmpeg), library and people; the configuration,
// the people directory and the People screen's casts are put back at the end.
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { chromium } from 'playwright';

const [url = 'http://localhost:8097', out = '/tmp/people-photos-shots', media = path.join(process.env.HOME, '.cache/cm-ui-test/media')] = process.argv.slice(2);
const AUTH = 'MediaBrowser Client="ui-test", Device="cli", DeviceId="cm-people-photos", Version="1.0"';
const LIBRARY = 'Albums à relier (test)';
const SHOWS = 'Épisodes à relier (test)', LINKED = 'Albums d\'épisodes (test)';
const ROOT2 = path.join(media, 'people-episode-test');
const API_HOST = '172.17.0.1', API_PORT = 8769, API = `http://${API_HOST}:${API_PORT}`;
const ROOT = path.join(media, 'people-photos-test');
const P = '#CustomMetadataPeoplePage';
const sleep = ms => new Promise(r => setTimeout(r, ms));
let passed = 0, failed = 0;
const check = (label, ok, detail) => { if (ok) { passed++; console.log('PASS', label); } else { failed++; console.log('FAIL', label, detail === undefined ? '' : JSON.stringify(detail)); } };

fs.mkdirSync(out, { recursive: true });
const ffmpeg = (file, ...args) => { fs.mkdirSync(path.dirname(file), { recursive: true }); execFileSync('ffmpeg', ['-loglevel', 'error', '-y', ...args, file]); };
const picture = (file, hue) => ffmpeg(file, '-f', 'lavfi', '-i', `gradients=s=900x600:c0=0x${hue}:c1=0x101820:n=2:x0=700:y0=80:x1=120:y1=560`, '-frames:v', '1');
const video = file => ffmpeg(file, '-f', 'lavfi', '-i', 'testsrc2=s=640x360:d=3', '-c:v', 'libx264', '-pix_fmt', 'yuv420p');
fs.rmSync(ROOT, { recursive: true, force: true });
const TOP = 'Vacances 2025', SEA = 'Bretagne', ISLAND = 'Corse {ph-co}', PARTY = 'Anniversaire de Chloé', LONG = 'Randonnées dans le Vercors, saison d’automne';
['4fa8b8', '3f9f7f', '4a7fb5', '6a5fb5', 'a85f9f'].forEach((h, i) => picture(`${ROOT}/${TOP}/${SEA}/IMG_210${i}.jpg`, h));
video(`${ROOT}/${TOP}/${SEA}/phare.mp4`);
['c0703f', 'b5563f'].forEach((h, i) => picture(`${ROOT}/${TOP}/${ISLAND}/IMG_220${i}.jpg`, h));
['c0508f', '8f50c0', '5060c0'].forEach((h, i) => picture(`${ROOT}/${PARTY}/IMG_230${i}.jpg`, h));
picture(`${ROOT}/${LONG}/IMG_2400.jpg`, '6fb54a');
// more than one page of files
for (let i = 0; i < 125; i++) picture(`${ROOT}/Grand album/IMG_${3000 + i}.jpg`, (0x305070 + i * 977).toString(16));
picture(`${ROOT}/à la racine.jpg`, '808080');

fs.rmSync(ROOT2, { recursive: true, force: true });
video(`${ROOT2}/shows/Tournages {ep-serie}/Season 01/Tournages S01E01 {ep-e1}.mp4`);
picture(`${ROOT2}/photos/Plateau/Jour un {ep-e1}/a.jpg`, '3f8f8f');
picture(`${ROOT2}/photos/Plateau/Jour un {ep-e1}/b.jpg`, '8f3f5f');
picture(`${out}/face.jpg`, 'd0a040');
const server = http.createServer((req, res) => {
    const p = decodeURIComponent(req.url.split('?')[0]);
    if (p.startsWith('/img/')) { res.writeHead(200, { 'Content-Type': 'image/jpeg' }); return res.end(fs.readFileSync(`${out}/face.jpg`)); }
    const body = p === '/videos/e1' ? { id: 'e1', title: 'Jour un', indexNumber: 1, cast: [{ name: 'Alice Martin', image: `${API}/img/a.jpg` }, { name: 'Bruno Seul', image: `${API}/img/b.jpg` }, { name: 'chloe petit' }] }
        : p === '/series/serie' ? { title: 'Tournages' } : null;
    res.writeHead(body ? 200 : 404, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify(body || {}));
});
await new Promise(r => server.listen(API_PORT, API_HOST, r));

const login = await (await fetch(`${url}/Users/AuthenticateByName`, { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: AUTH }, body: JSON.stringify({ Username: 'admin', Pw: 'admin' }) })).json();
const H = { 'Content-Type': 'application/json', Authorization: `${AUTH}, Token="${login.AccessToken}"` };
async function api(method, route, body) {
    const r = await fetch(url + route, { method, headers: H, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await r.text();
    if (!r.ok) throw new Error(`${method} ${route} → ${r.status} ${text.slice(0, 300)}`);
    return text ? JSON.parse(text) : null;
}
async function idle() {
    await sleep(4000);
    for (let i = 0; i < 150; i++) {
        if (!(await api('GET', '/ScheduledTasks?isHidden=false')).some(t => t.State === 'Running')) { await sleep(5000); return; }
        await sleep(2000);
    }
}

const plugin = (await api('GET', '/Plugins')).find(p => /custom ?metadata/i.test(p.Name));
const saved = await api('GET', `/Plugins/${plugin.Id}/Configuration`);
const directory = await api('GET', '/CustomMetadata/People');
const casts = await api('GET', '/CustomMetadata/People/EpisodeCast');
const names = ['Alice Martin', 'Bastien Roy', 'Chloé Petit', 'David Leroy', 'Emma Faure'];
const ids = ['pal001', 'pba002', 'pch003', 'pda004', 'pem005'];
try {
    await api('POST', `/Plugins/${plugin.Id}/Configuration`, { ...structuredClone(saved), EnableCasting: true, EnableMetadata: true });
    await api('PUT', '/CustomMetadata/People', { Version: 1, People: names.map((Name, i) => ({ Id: ids[i], Name })) });
    await api('PUT', '/CustomMetadata/People/EpisodeCast', { Version: 1, Episodes: [] });
    try { await api('DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&refreshLibrary=true`); await idle(); } catch { /* not there */ }
    await api('POST', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&collectionType=homevideos&refreshLibrary=true`, { LibraryOptions: { EnablePhotos: true, EnableRealtimeMonitor: false, PathInfos: [{ Path: '/media/people-photos-test' }] } });
    await idle();
    const lib = (await api('GET', `/UserViews?userId=${login.User.Id}`)).Items.find(v => v.Name === LIBRARY);
    const list = (await api('GET', `/Items?userId=${login.User.Id}&ParentId=${lib.Id}&Recursive=true&IncludeItemTypes=PhotoAlbum,Folder,Photo,Video&Fields=Path`)).Items;
    const at = end => list.find(i => (i.Path || '').endsWith(end)) || {};
    const linked = async end => (await api('GET', `/CustomMetadata/AlbumCast/Item/${at(end).Id}`)).map(m => m.Name.split(' ')[0]).sort().join();
    const jellyfin = async end => ((await api('GET', `/Items/${at(end).Id}?userId=${login.User.Id}`)).People || []).map(p => p.Name.split(' ')[0]).sort().join();

    const catalog = (await api('GET', '/CustomMetadata/People/Albums')).filter(a => a.Library === LIBRARY);
    const album = name => catalog.find(a => a.Name.startsWith(name)) || {};
    check('catalog: the albums, their tree and their counts', album(TOP).Albums === 2 && album(SEA).ParentId === album(TOP).Id && album(TOP).Photos === 7 && album(TOP).Videos === 1 && album(SEA).Files === 6, catalog.map(a => [a.Name, a.Albums, a.Photos, a.Videos, a.Files]));
    check('catalog: a key for a folder without identifier, the tag otherwise', /^jf-[0-9a-f]{32}$/.test(album(SEA).Key) && album('Corse').Key === 'ph-co', [album(SEA).Key, album('Corse').Key]);
    const root = catalog.find(a => a.IsRoot);
    check('catalog: the files loose at the root of the library', root && root.Files === 1 && !root.Key, root);
    const page2 = await api('GET', `/CustomMetadata/People/Albums/${album('Grand album').Id}/Files?start=120&limit=120`);
    check('catalog: files a page at a time', page2.Total === 125 && page2.Files.length === 5, [page2.Total, page2.Files.length]);

    const browser = await chromium.launch({ channel: 'chrome' });
    const errors = [];
    try {
        const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
        page.on('pageerror', e => errors.push(e.message));
        const shot = async name => {
            await page.waitForTimeout(500);
            await page.screenshot({ path: `${out}/${name}.png` });
            const wide = await page.$$eval(`${P} #ppTabEpisodes *, ${P} .pp-bottom *`, all => all.filter(e => e.offsetParent && !e.closest('.pp-ac-list') && e.getBoundingClientRect().right > innerWidth + 1).slice(0, 3).map(e => [e.className, Math.round(e.getBoundingClientRect().left), Math.round(e.getBoundingClientRect().right), innerWidth]));
            check(`${name}: nothing wider than the screen`, wide.length === 0, wide);
        };
        const card = name => page.locator(`${P} #ppPhotos .pp-card`, { has: page.locator('strong', { hasText: name }) });
        const file = name => page.locator(`${P} #ppPhotos .pp-file[aria-label="${name}"]`);
        const add = async (field, name) => { await page.fill(`${P} ${field}`, name); await page.keyboard.press('Enter'); await page.waitForTimeout(300); await page.keyboard.press('Escape'); };
        const save = async () => { await page.click(`${P} #ppSave`); await page.waitForSelector(`${P} #ppApply:not([hidden])`, { timeout: 15000 }); };
        const apply = async () => { await page.click(`${P} #ppApplyBtn`); await page.waitForTimeout(5000); };

        await page.goto(`${url}/web/`);
        await page.fill('#txtManualName', 'admin'); await page.fill('#txtManualPassword', 'admin'); await page.keyboard.press('Enter');
        await page.waitForFunction(() => !location.hash.includes('login'), null, { timeout: 20000 });
        await page.goto(`${url}/web/#/configurationpage?name=CustomMetadataPeople`);
        await page.waitForSelector(`${P} [data-pp-tab="episodes"]`, { timeout: 20000 });
        await page.waitForTimeout(1500);
        await page.click(`${P} [data-pp-tab="episodes"]`);
        await page.click(`${P} [data-pp-kind="photos"]`);
        await card(TOP).waitFor({ timeout: 20000 });
        await page.waitForTimeout(1500);
        check('top: the albums without their sub-albums', (await card(SEA).count()) === 0 && (await card(PARTY).count()) === 1);
        await shot('1-albums-1440');

        await card(TOP).click(); await card(SEA).waitFor();
        await page.waitForTimeout(1200);
        check('album: a tagged sub-album shows its title, without the tag', (await card('Corse').locator('strong').innerText()) === 'Corse');
        await shot('1b-album-with-sub-albums-1440');
        await card(SEA).click();
        await file('IMG_2100.jpg').waitFor();
        check('album: breadcrumb', (await page.locator(`${P} .pp-crumb`).innerText()).replace(/\s+/g, ' ').includes(`Albums › ${TOP} › ${SEA}`));
        await add('#ppPhAddAlbum', 'Bastien');
        await page.click(`${P} #ppPhotos .pp-crumb [data-ph-open="${album(TOP).Id}"]`);
        await add('#ppPhAddAlbum', 'Alice');
        await page.locator(`${P} #ppPhCascade`).check();
        await card(SEA).click();
        await file('IMG_2100.jpg').waitFor();
        check('album: its own person, and the one given by the album above (read only)', (await page.locator(`${P} .pp-panel .pp-pchip:not(.ro)`).count()) === 1 && (await page.locator(`${P} .pp-panel .pp-pchip.ro`).innerText()).includes(`vient de « ${TOP} »`));

        await file('IMG_2101.jpg').click(); await file('IMG_2103.jpg').click();
        check('selection: the bar counts it', (await page.locator(`${P} #ppPhDock strong`).first().innerText()).includes('2 photos sélectionnées'));
        await add('#ppPhAddSel', 'Chlo');
        await file('IMG_2103.jpg').click();
        await add('#ppPhAddSel', 'Emma');
        await page.locator(`${P} #ppPhDock [data-ph-edit="1"]`).click();
        await page.fill(`${P} #ppPhDock [data-ph-role]`, 'Au barbecue');
        await page.selectOption(`${P} #ppPhDock [data-ph-type]`, 'GuestStar');
        await shot('2-one-photo-edit-1440');
        await file('IMG_2103.jpg').click();
        check('selection: how many of the selected files hold each person', (await page.locator(`${P} #ppPhDock .pp-pchips`).innerText()).includes('1 sur 2'));
        await file('phare.mp4').click({ modifiers: ['Shift'] });
        check('selection: Shift takes the range', (await page.locator(`${P} .pp-file[aria-pressed="true"]`).count()) >= 3);
        await shot('3-selection-1440');
        await page.setViewportSize({ width: 1920, height: 1080 }); await shot('4-selection-1920');
        await page.setViewportSize({ width: 412, height: 880 });
        await page.locator(`${P} .pp-wall`).scrollIntoViewIfNeeded(); await shot('5-selection-mobile');
        await page.click(`${P} [data-ph-clear]`);
        await page.setViewportSize({ width: 1440, height: 900 });
        await file('phare.mp4').click(); await add('#ppPhAddSel', 'David'); await page.click(`${P} [data-ph-clear]`);

        await save();
        await page.waitForTimeout(500);
        check('notice: in view after saving from down an album', await page.$eval(`${P} #ppApply`, e => { const r = e.getBoundingClientRect(); return r.top >= 40 && r.bottom <= innerHeight; }));
        check('notice: worded for photos', (await page.locator(`${P} #ppApplyBtn`).innerText()).includes('Appliquer aux photos'), await page.locator(`${P} #ppApplyBtn`).innerText());
        const stored = (await api('GET', '/CustomMetadata/People/EpisodeCast')).Episodes;
        check('saved: albums and files, by keys without identifier', stored.filter(e => e.Type === 'album').length === 2 && stored.filter(e => e.Type === 'media').length >= 3 && stored.every(e => e.Key.startsWith('jf-')), stored.map(e => [e.Type, e.Key.slice(0, 6), e.Cast.length]));
        check('saved: the role and the job', stored.some(e => e.Cast.some(c => c.Role === 'Au barbecue' && c.Type === 'GuestStar')));
        await apply();
        check('server: the album and the one given from above', (await linked(`/${SEA}`)) === 'Alice,Bastien', await linked(`/${SEA}`));
        check('server: a photo gets its own and the whole-content ones', (await linked('IMG_2101.jpg')) === 'Alice,Chloé,Emma', await linked('IMG_2101.jpg'));
        check('server: two people on one photo', (await linked('IMG_2103.jpg')) === 'Alice,Chloé', await linked('IMG_2103.jpg'));
        check('server: a photo of a sibling album', (await linked('IMG_2200.jpg')) === 'Alice', await linked('IMG_2200.jpg'));
        check('server: the video, also in Jellyfin\'s cast', (await linked('phare.mp4')) === 'Alice,David' && (await jellyfin('phare.mp4')) === 'Alice,David', [await linked('phare.mp4'), await jellyfin('phare.mp4')]);
        check('server: another album untouched', (await linked('IMG_2300.jpg')) === '');

        // ---- taking off a file someone an album above gives -------------------------------------------------------------
        const off = () => page.locator(`${P} #ppPhDock .pp-off`);
        const tilePeople = async name => (await file(name).locator('.pp-stack').getAttribute('title').catch(() => '')) || '';
        await file('IMG_2101.jpg').click();
        await page.locator(`${P} #ppPhDock [data-ph-exclude="Alice Martin"]`).click();
        check('one photo: the inherited person leaves it, and can be brought back', (await off().innerText()).includes('Alice Martin') && !(await tilePeople('IMG_2101.jpg')).includes('Alice') && (await tilePeople('IMG_2102.jpg')).includes('Alice'));
        await shot('2b-taken-off-1440');
        await page.click(`${P} [data-ph-clear]`);
        for (const name of ['IMG_2102.jpg', 'IMG_2104.jpg', 'phare.mp4']) await file(name).click();
        await page.locator(`${P} #ppPhDock .pp-pchip`, { hasText: 'Alice' }).locator('[data-ph-removeall]').click();
        check('several files: the inherited person leaves them all', (await off().innerText()).includes('3 sur 3'), await off().innerText());
        await shot('2c-taken-off-several-1440');
        await page.setViewportSize({ width: 412, height: 880 }); await shot('2d-taken-off-mobile');
        await page.setViewportSize({ width: 1440, height: 900 });
        await page.click(`${P} [data-ph-clear]`);
        await save();
        const taken = (await api('GET', '/CustomMetadata/People/EpisodeCast')).Episodes.filter(e => (e.Excluded || []).length);
        check('saved: who is taken off, by directory identifier', taken.length === 4 && taken.every(e => e.Excluded.join() === 'id:pal001'), taken);
        await apply();
        check('server: taken off those files only', (await linked('IMG_2101.jpg')) === 'Chloé,Emma' && (await linked('IMG_2102.jpg')) === '' && (await linked('IMG_2103.jpg')) === 'Alice,Chloé' && (await linked(`/${SEA}`)) === 'Alice,Bastien',
            [await linked('IMG_2101.jpg'), await linked('IMG_2102.jpg'), await linked('IMG_2103.jpg'), await linked(`/${SEA}`)]);
        check('server: the video loses the person, also in Jellyfin\'s cast', (await linked('phare.mp4')) === 'David' && (await jellyfin('phare.mp4')) === 'David', [await linked('phare.mp4'), await jellyfin('phare.mp4')]);
        await file('IMG_2102.jpg').click();
        await page.locator(`${P} #ppPhDock [data-ph-restore="Alice Martin"]`).click();
        check('bringing back: the chip returns', (await page.locator(`${P} #ppPhDock [data-ph-exclude="Alice Martin"]`).count()) === 1 && (await off().count()) === 0);
        await page.click(`${P} [data-ph-clear]`);
        await file('phare.mp4').click(); await add('#ppPhAddSel', 'Alice'); await page.click(`${P} [data-ph-clear]`);
        await save();
        const back = (await api('GET', '/CustomMetadata/People/EpisodeCast')).Episodes.filter(e => e.Type === 'media');
        check('adding someone taken off brings them back, without typing them on the file', back.every(e => !e.Cast.some(c => c.PersonId === 'pal001')) && back.filter(e => (e.Excluded || []).length).length === 2, back);
        await apply();
        check('server: brought back', (await linked('IMG_2102.jpg')) === 'Alice' && (await linked('phare.mp4')) === 'Alice,David' && (await jellyfin('phare.mp4')) === 'Alice,David', [await linked('IMG_2102.jpg'), await linked('phare.mp4'), await jellyfin('phare.mp4')]);

        await page.click(`${P} #ppPhotos .pp-crumb [data-ph-open=""]`);
        await page.waitForTimeout(1500);
        check('top: an album whose people are only inside says so', (await card('Grand album').innerText()).includes('Aucune personne'));
        await page.click(`${P} [data-ph-filter="with"]`);
        check('filter: with people, at every depth', (await card(SEA).count()) === 1 && (await card(PARTY).count()) === 0);
        await page.click(`${P} [data-ph-filter="all"]`);
        await page.fill(`${P} #ppEpSearch`, 'bret');
        check('search: finds a sub-album and says where it is', (await card(SEA).innerText()).includes(`dans ${TOP}`));
        await page.fill(`${P} #ppEpSearch`, 'rien du tout');
        check('search: says when nothing matches', (await page.locator(`${P} #ppPhotos .pp-empty`).innerText()).includes('Aucun album ne correspond'));
        await page.fill(`${P} #ppEpSearch`, '');

        // paging, then the library's loose files
        await card('Grand album').click(); await page.locator(`${P} [data-ph-more]`).waitFor();
        check('big album: 120 files first', (await page.locator(`${P} .pp-file`).count()) === 120);
        await page.click(`${P} [data-ph-more]`); await page.waitForTimeout(1500);
        check('big album: then the rest', (await page.locator(`${P} .pp-file`).count()) === 125);
        await page.click(`${P} #ppPhotos .pp-crumb [data-ph-open=""]`);
        await card('Photos à la racine').click(); await file('à la racine.jpg').waitFor();
        check('library root: no people of its own', (await page.locator(`${P} .pp-panel`).count()) === 0);
        await shot('6-root-files-1440');

        // taking back: the cascade off, then a person removed from the selection
        await page.click(`${P} #ppPhotos .pp-crumb [data-ph-open=""]`);
        await card(TOP).click();
        await page.locator(`${P} #ppPhCascade`).uncheck();
        await card(SEA).click(); await file('IMG_2101.jpg').waitFor();
        await file('IMG_2101.jpg').click(); await file('IMG_2103.jpg').click();
        await page.locator(`${P} #ppPhDock .pp-pchip`, { hasText: 'Chloé' }).locator('[data-ph-removeall]').click();
        await save(); await apply();
        check('taking back: whole content off', (await linked('IMG_2200.jpg')) === '' && (await linked(`/${TOP}`)) === 'Alice', [await linked('IMG_2200.jpg'), await linked(`/${TOP}`)]);
        check('taking back: a person removed from several photos', (await linked('IMG_2101.jpg')) === 'Emma' && (await linked('IMG_2103.jpg')) === '', [await linked('IMG_2101.jpg'), await linked('IMG_2103.jpg')]);
        check('taking back: Jellyfin\'s cast of the video', (await jellyfin('phare.mp4')) === 'David', await jellyfin('phare.mp4'));

        // by identifier: the element linked above is not listed as a raw key, a typed one still is
        await page.click(`${P} [data-pp-kind="ids"]`);
        await page.selectOption(`${P} #ppIdType`, 'album'); await page.fill(`${P} #ppIdKey`, '{ph-co}'); await page.click(`${P} #ppIdAdd`);
        await page.waitForSelector(`${P} #ppCastAdd`);
        const idText = await page.locator(`${P} #ppEpDetail`).innerText();
        check('by identifier: the typed album under its title, no internal key', idText.includes('Corse') && !/jf-[0-9a-f]{8}/.test(idText), idText.slice(0, 400));
        await shot('7-by-identifier-1440');
        await page.click(`${P} [data-pp-kind="series"]`);
        check('series: still there', (await page.locator(`${P} [data-library-load]`).count()) === 1);
        await shot('8-series-1440');
        await page.click(`${P} [data-pp-kind="photos"]`);
        await page.setViewportSize({ width: 412, height: 880 }); await page.click(`${P} #ppPhotos .pp-crumb [data-ph-open=""]`); await card(TOP).waitFor(); await page.waitForTimeout(1200);
        await shot('9-albums-mobile');
        await page.setViewportSize({ width: 1920, height: 1080 }); await page.waitForTimeout(800); await shot('10-albums-1920');
        // ---- an album that follows its episode -------------------------------------------------------------------------
        await page.setViewportSize({ width: 1440, height: 900 });
        const config = await api('GET', `/Plugins/${plugin.Id}/Configuration`);
        config.Sources = config.Sources.filter(s => s.Prefix !== 'ep');
        config.Sources.push({ Name: 'Épisodes (test)', Prefix: 'ep', SourceType: 'Api', Enabled: true, BaseUrl: API, ContentVideo: true, ContentAlbums: false, MaxRetries: 0, LinkEpisodeAlbums: true, SyncEpisodeAlbums: true });
        await api('POST', `/Plugins/${plugin.Id}/Configuration`, { ...config, EnableImages: true, EnableCache: false });
        // two of the three are in the directory, with a picture of their own
        await api('PUT', '/CustomMetadata/People', { Version: 1, People: names.map((Name, i) => ({ Id: ids[i], Name, ...(i === 0 || i === 2 ? { Photo: `${API}/img/directory-${i}.jpg` } : {}) })) });
        await api('PUT', '/CustomMetadata/People/EpisodeCast', { Version: 1, Episodes: [] });
        for (const [name, type, dir, options] of [[SHOWS, 'tvshows', 'shows', {}], [LINKED, 'homevideos', 'photos', { EnablePhotos: true }]]) {
            try { await api('DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(name)}&refreshLibrary=true`); await idle(); } catch { /* not there */ }
            await api('POST', `/Library/VirtualFolders?name=${encodeURIComponent(name)}&collectionType=${type}&refreshLibrary=true`, { LibraryOptions: { ...options, EnableRealtimeMonitor: false, PathInfos: [{ Path: `/media/people-episode-test/${dir}` }] } });
            await idle();
        }
        const linkedItems = (await api('GET', `/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=PhotoAlbum,Folder&Fields=Path`)).Items.filter(i => (i.Path || '').includes('people-episode-test'));
        const day = linkedItems.find(i => i.Path.endsWith('Jour un {ep-e1}')), set = linkedItems.find(i => i.Path.endsWith('/Plateau'));
        const setKey = (await api('GET', '/CustomMetadata/People/Albums')).find(a => a.Id === set.Id).Key;
        await api('PUT', '/CustomMetadata/People/EpisodeCast', { Version: 1, Episodes: [{ Type: 'album', Key: setKey, Cascade: true, Cast: [{ PersonId: 'pal001', Role: '', Type: 'Actor' }] }] });
        await api('POST', '/CustomMetadata/People/Apply', { AlbumKeys: [setKey] });
        const record = async () => api('GET', `/CustomMetadata/AlbumCast/Item/${day.Id}`);
        let members = [];
        for (let i = 0; i < 30 && members.length < 3; i++) { await sleep(2000); members = await record(); }
        await sleep(4000); members = await record();
        check('episode album: each person once, spelt as in the directory', members.map(m => m.Name).sort().join() === 'Alice Martin,Bruno Seul,Chloé Petit', members);
        check('episode album: the directory\'s picture, else the source\'s', members.every(m => m.Image) && members.find(m => m.Name === 'Alice Martin').Image.startsWith('CustomMetadata/') && members.find(m => m.Name === 'Bruno Seul').Image.startsWith('Items/'), members);

        await page.reload();
        await page.waitForSelector(`${P} [data-pp-tab="episodes"]`, { timeout: 20000 }); await page.waitForTimeout(1500);
        await page.click(`${P} [data-pp-tab="episodes"]`); await page.click(`${P} [data-pp-kind="photos"]`);
        await card('Plateau').click(); await card('Jour un').click(); await file('a.jpg').waitFor(); await page.waitForTimeout(2000);
        const chips = await page.locator(`${P} .pp-panel .pp-pchip`).allInnerTexts();
        check('episode album: one chip per person, with both origins', chips.length === 3 && chips.some(c => c.replace(/\s+/g, ' ').includes('Alice Martin vient de « Plateau » et de la source')), chips);
        const pictures = await page.$$eval(`${P} .pp-panel .pp-pchip .pp-avatar img`, all => all.map(i => i.complete && i.naturalWidth > 0));
        check('episode album: every person has their picture', pictures.length === 3 && pictures.every(Boolean), pictures);
        await shot('11-episode-album-1440');
        await file('a.jpg').click();
        await page.locator(`${P} #ppPhDock [data-ph-exclude="Alice Martin"]`).click();
        await save(); await apply();
        const ofPhoto = async name => { const found = (await api('GET', `/Items?userId=${login.User.Id}&ParentId=${day.Id}&Fields=Path`)).Items.find(i => i.Path.endsWith(name)); return (await api('GET', `/CustomMetadata/AlbumCast/Item/${found.Id}`)).map(m => m.Name).join(); };
        check('episode album: a person taken off one photo stays on the other and on the album', (await ofPhoto('a.jpg')) === '' && (await ofPhoto('b.jpg')) === 'Alice Martin' && (await record()).length === 3, [await ofPhoto('a.jpg'), await ofPhoto('b.jpg')]);
        check('no script error', errors.length === 0, errors);
    } finally {
        await browser.close();
    }
} finally {
    await api('PUT', '/CustomMetadata/People', directory);
    await api('PUT', '/CustomMetadata/People/EpisodeCast', casts);
    await api('POST', `/Plugins/${plugin.Id}/Configuration`, saved);
    for (const name of [LIBRARY, SHOWS, LINKED]) {
        try { await api('DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(name)}&refreshLibrary=true`); } catch { /* not created */ }
    }
    fs.rmSync(ROOT, { recursive: true, force: true });
    fs.rmSync(ROOT2, { recursive: true, force: true });
    server.close();
}
console.log(`\n${passed} PASS, ${failed} FAIL`);
process.exit(failed ? 1 : 0);
