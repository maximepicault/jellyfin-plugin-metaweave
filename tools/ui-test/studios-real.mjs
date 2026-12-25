// Studios on a real Jellyfin: a source that gives them (name, code, sheet, fallback), a source that IS one, the directory (links,
// other names, merge, deletion), what Jellyfin stores (names, logo, picture, text), then the « Studios » page and the setting of a source.
// node studios-real.mjs <url> <out_dir> <host_media_dir>
// <host_media_dir> is the folder the container mounts as /media. Own media (ffmpeg), fake API (port 8771), library, sources and
// studios; the configuration is put back at the end and the studios it made are removed.
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { chromium } from 'playwright';

const [url = 'http://localhost:8097', out = '/tmp/studios-shots', media = path.join(process.env.HOME, '.cache/cm-ui-test/media')] = process.argv.slice(2);
const API_HOST = '172.17.0.1', API_PORT = 8771;
const AUTH = 'MediaBrowser Client="ui-test", Device="cli", DeviceId="cm-studios", Version="1.0"';
const LIBRARY = 'Studios (test)';
const ROOT = path.join(media, 'studios-test');
const sleep = ms => new Promise(r => setTimeout(r, ms));
let passed = 0, failed = 0;
const check = (label, ok, detail) => { if (ok) { passed++; console.log('PASS', label); } else { failed++; console.log('FAIL', label, detail === undefined ? '' : JSON.stringify(detail)); } };
const until = async (test, ms = 15000) => { const end = Date.now() + ms; for (;;) { const r = await test(); if (r || Date.now() > end) return r; await sleep(300); } };

// ---- media: one series per source
fs.rmSync(ROOT, { recursive: true, force: true });
fs.mkdirSync(out, { recursive: true });
const clip = path.join(out, 'clip.mp4'), logo = path.join(out, 'logo.png'), svg = path.join(out, 'logo.svg');
execFileSync('ffmpeg', ['-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'color=c=teal:s=320x180:d=2', '-c:v', 'libx264', '-pix_fmt', 'yuv420p', clip]);
execFileSync('ffmpeg', ['-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'color=c=0x8fe3d0:s=600x200', '-frames:v', '1', logo]);
fs.writeFileSync(svg, '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 100"><circle cx="50" cy="50" r="40" fill="#e33"/><rect x="100" y="20" width="90" height="60" fill="#e33"/></svg>');
const NORTH = 'Grand Nord {st-s1}', WHOLE = 'Marque {sx-s1}';
const episode = (series, prefix, n) => { const d = `${ROOT}/${series}/Saison 1 {${prefix}-n1}`; fs.mkdirSync(d, { recursive: true }); fs.copyFileSync(clip, `${d}/E0${n} {${prefix}-e${n}}.mp4`); };
for (let n = 1; n <= 7; n++) episode(NORTH, 'st', n);
for (let n = 1; n <= 2; n++) episode(WHOLE, 'sx', n);

// ---- fake API
const aurelia = { id: 42, name: 'Aurélia Films' };
const STUDIO = { s1: aurelia, n1: aurelia, e1: aurelia, e2: { id: 'ST-58' }, e3: { name: 'Les Productions Aurélia' }, e4: { id: 'ST-7' }, e5: undefined, e6: { name: 'Inconnu & Cie' }, e7: [aurelia, { id: 'ST-7', name: 'Kumo' }] };
let sheets = 0;
const server = http.createServer((req, res) => {
    const p = decodeURIComponent(req.url.split('?')[0]).replace(/^\/sx/, '');
    const send = (body, type = 'application/json') => { res.writeHead(body ? 200 : 404, { 'Content-Type': type }); res.end(body && type !== 'application/json' ? body : JSON.stringify(body || {})); };
    if (p === '/studios/ST-7') { sheets++; return send({ name: 'Studio Kumo', logo: '/img/kumo.svg', description: 'Studio d\'animation.', website: 'https://kumo.example', country: 'Japon', year: '1998' }); }
    if (p === '/img/kumo.png') return send(fs.readFileSync(logo), 'image/png');
    if (p === '/img/kumo.svg') return send(fs.readFileSync(svg), 'image/svg+xml');
    const id = /^\/(series|sources|videos)\/(\w+)$/.exec(p)?.[2];
    if (!id) return send(null);
    send({ title: `Titre ${req.url.startsWith('/sx') ? 'marque ' : ''}${id}`, indexNumber: Number(id.slice(1)), studio: STUDIO[id] });
});
await new Promise(r => server.listen(API_PORT, API_HOST, r));

const login = await (await fetch(`${url}/Users/AuthenticateByName`, { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: AUTH }, body: JSON.stringify({ Username: 'admin', Pw: 'admin' }) })).json();
const H = { 'Content-Type': 'application/json', Authorization: `${AUTH}, Token="${login.AccessToken}"` };
async function call(method, route, body, headers = H) {
    const r = await fetch(url + route, { method, headers, body: body === undefined ? undefined : Buffer.isBuffer(body) ? body : JSON.stringify(body) });
    const text = await r.text();
    let json = null; try { json = JSON.parse(text); } catch { json = text; }
    return { status: r.status, json };
}
async function api(method, route, body) { const r = await call(method, route, body); if (r.status >= 300) throw new Error(`${method} ${route} → ${r.status} ${JSON.stringify(r.json).slice(0, 300)}`); return r.json; }
const S = '/CustomMetadata/Studios';
const applied = async () => { for (let i = 0; i < 200; i++) { const st = await api('GET', `${S}/Status`); if (!st.Running) return st; await sleep(250); } throw new Error('application never ended'); };
const refreshed = async prefix => { await api('POST', '/CustomMetadata/Refresh', { Prefix: prefix }); for (let i = 0; i < 90; i++) { await sleep(800); if (!(await api('GET', '/CustomMetadata/Refresh/Status')).Running) return; } throw new Error('refresh never ended'); };
const page0 = () => api('GET', S);
const cardOf = (data, name) => data.Studios.find(s => s.Entry.Name === name);

const plugin = (await api('GET', '/Plugins')).find(p => /custom ?metadata/i.test(p.Name));
const CONFIG = `/Plugins/${plugin.Id}/Configuration`;
const saved = await api('GET', CONFIG);
const before = new Set((await page0()).Studios.map(s => s.Entry.Id).filter(Boolean));
const setSource = async (prefix, change) => { const c = await api('GET', CONFIG); c.Sources.filter(s => s.Prefix === prefix).forEach(s => Object.assign(s, change)); await api('POST', CONFIG, c); };
const cleanup = async () => {
    await api('POST', CONFIG, saved);
    for (const s of (await page0()).Studios) if (s.Entry.Id && !before.has(s.Entry.Id)) await call('DELETE', `${S}/${s.Entry.Id}`);
};

try {
    // ---- the directory before any element
    let r = await call('POST', S, { Studio: { Name: '' } });
    check('a studio without a name is refused', r.status === 400, r);
    const image = (await call('POST', `${S}/Image`, fs.readFileSync(logo), { ...H, 'Content-Type': 'application/octet-stream' })).json.Url;
    check('a logo is uploaded', /^local:\/\/img\/studio-images\//.test(image), image);
    r = await call('POST', `${S}/Image`, Buffer.from('not an image'), { ...H, 'Content-Type': 'application/octet-stream' });
    check('a file that is not a picture is refused', r.status === 400, r);
    const north = (await api('POST', S, { Studio: { Name: 'Aurélia Films', Overview: 'Documentaires du Grand Nord.', Website: 'aurelia.example', Country: 'Canada', Year: 2009, Logo: image, Background: '#12324A', Links: [{ Prefix: 'st', Value: '42' }] } })).Studio;
    const brand = (await api('POST', S, { Studio: { Name: 'La Marque' } })).Studio;
    const none = (await api('POST', S, { Studio: { Name: 'Autoproduit' } })).Studio;
    check('a new studio gets an id, and a complete address', !!north.Id && north.Website === 'https://aurelia.example', north);
    r = await call('POST', S, { Studio: { Name: 'Autre', Aliases: ['aurelia films'] } });
    check('a name already taken is refused, and says by whom', r.status === 400 && /désigne déjà le studio « Aurélia Films »/.test(r.json), r);
    r = await call('POST', S, { Studio: { Name: 'Autre', Links: [{ Prefix: 'ST', Value: '42' }] } });
    check('a code already linked is refused', r.status === 400 && /déjà relié à « Aurélia Films »/.test(r.json), r);

    // ---- the library
    const config = structuredClone(saved);
    config.Sources = (config.Sources || []).filter(s => !['st', 'sx'].includes(s.Prefix));
    const mapping = { Title: 'title', IndexNumber: 'indexNumber', Studio: 'studio.name', StudioCode: 'studio.id' };
    const source = { SourceType: 'Api', Enabled: true, BaseUrl: `http://${API_HOST}:${API_PORT}`, MaxRetries: 0, SeriesEndpoint: '/series/{id}', SourceEndpoint: '/sources/{id}', VideoEndpoint: '/videos/{id}', VideoFieldMappings: mapping, SeriesFieldMappings: mapping, SourceFieldMappings: mapping };
    config.Sources.push(
        { ...source, Name: 'Donne le studio (test)', Prefix: 'st', StudioEndpoint: '/studios/{id}', StudioFallbackId: none.Id, VideoFieldMappings: { ...mapping, Studio: 'studio[].name || studio.name', StudioCode: 'studio[].id || studio.id' } },
        { ...source, Name: 'Est un studio (test)', Prefix: 'sx', BaseUrl: `${source.BaseUrl}/sx`, StudioMode: 'Is', StudioId: brand.Id });
    Object.assign(config, { EnableMetadata: true, EnableImages: true, EnableCache: false });
    await api('POST', CONFIG, config);
    await call('DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&refreshLibrary=false`);
    const only = t => ({ Type: t, MetadataFetchers: ['Custom Metadata Provider'], MetadataFetcherOrder: ['Custom Metadata Provider'], ImageFetchers: [], ImageFetcherOrder: [] });
    await api('POST', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&collectionType=tvshows&refreshLibrary=true`, { LibraryOptions: { EnableRealtimeMonitor: false, SaveLocalMetadata: false, EnableChapterImageExtraction: false, PathInfos: [{ Path: '/media/studios-test' }], TypeOptions: [only('Series'), only('Season'), only('Episode')] } });
    const items = async () => (await api('GET', `/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=Series,Season,Episode&Fields=Path,Studios,ProviderIds`)).Items.filter(i => (i.Path || '').includes('/studios-test/'));
    let list = [];
    await until(async () => { list = await items(); return list.length === 13 && list.every(i => /^Titre/.test(i.Name)); }, 90000);
    await until(async () => !(await api('GET', '/ScheduledTasks?isHidden=false')).some(t => t.State === 'Running'), 60000);
    const at = end => list.find(i => i.Path.includes(`{${end}}`) && (/-e\d$/.test(end) || !/\.mp4$/.test(i.Path)) && !(/-s1$/.test(end) && /Saison/.test(i.Path)));
    const names = end => (at(end)?.Studios || []).map(s => s.Name).sort().join('|');
    const expect = async (label, end, wanted) => { const ok = await until(async () => { list = await items(); return names(end) === wanted; }, 8000); check(label, ok, names(end)); };
    check('the test library is read', list.length === 13, list.map(i => i.Path));

    await expect('a series receives its studio', 'st-s1', 'Aurélia Films');
    await expect('a season receives its studio', 'st-n1', 'Aurélia Films');
    await expect('an episode: the code leads to the studio', 'st-e1', 'Aurélia Films');
    await expect('a code nobody knows is written as it is', 'st-e2', 'ST-58');
    await expect('a name nobody knows is written as it is', 'st-e3', 'Les Productions Aurélia');
    await expect('a code with a sheet: the studio is learned from the source', 'st-e4', 'Studio Kumo');
    await expect('no studio given: the one of the setting', 'st-e5', 'Autoproduit');
    await expect('an element with two studios', 'st-e7', 'Aurélia Films|Studio Kumo');
    for (const end of ['sx-s1', 'sx-n1', 'sx-e1']) await expect(`a source that is a studio: ${end}`, end, 'La Marque');

    let data = await page0();
    const kumo = cardOf(data, 'Studio Kumo');
    check('learned: text, country, year and code', kumo?.Entry.Overview === 'Studio d\'animation.' && kumo.Entry.Country === 'Japon' && kumo.Entry.Year === 1998 && kumo.Entry.Links.some(l => l.Value === 'ST-7'), kumo?.Entry);
    check('learned: its sheet is read once, not once per element', sheets <= 2, sheets);
    check('counts: series, season and two episodes', cardOf(data, 'Aurélia Films')?.Items === 4, cardOf(data, 'Aurélia Films'));
    const wait = v => data.Waiting.find(w => w.Value === v);
    check('waiting: the bare code', wait('ST-58')?.IsCode === true && wait('ST-58').Prefix === 'st', data.Waiting);
    check('waiting: a name that looks like a known one', wait('Les Productions Aurélia')?.SuggestedId === north.Id, data.Waiting);
    check('a name that looks like nothing does not wait', !wait('Inconnu & Cie') && !!cardOf(data, 'Inconnu & Cie'), data.Waiting);

    // ---- what Jellyfin holds
    const native = async name => (await call('GET', `/Studios/${encodeURIComponent(name)}?userId=${login.User.Id}`)).json;
    const n = await until(async () => { const s = await native('Aurélia Films'); return s?.ImageTags?.Primary && s.ImageTags.Thumb && s.ImageTags.Logo ? s : null; });
    check('Jellyfin: the picture, the thumbnail and the logo', !!n, n);
    const full = await api('GET', `/Items/${n.Id}?userId=${login.User.Id}`);
    check('Jellyfin: the text, the year and the website', full.Overview === 'Documentaires du Grand Nord.' && full.ProductionYear === 2009 && (full.ExternalUrls || []).some(u => u.Url === 'https://aurelia.example'), full);
    const thumb = Buffer.from(await (await fetch(`${url}/Items/${n.Id}/Images/Thumb`)).arrayBuffer());
    fs.writeFileSync(path.join(out, 'thumb.png'), thumb);
    const size = JSON.parse(execFileSync('ffprobe', ['-v', 'error', '-show_entries', 'stream=width,height', '-of', 'json', path.join(out, 'thumb.png')])).streams[0];
    check('Jellyfin: the picture is 16:9 whatever the logo', size.width * 9 === size.height * 16, size);
    const plain = cardOf(await page0(), 'Aurélia Films').Entry;
    const backdrops = async () => ((await native('Aurélia Films')).BackdropImageTags || []).length;
    await api('POST', S, { Studio: { ...plain, Backdrop: image }, Apply: true });
    check('Jellyfin: the background of its page', await until(async () => await backdrops() === 1), await backdrops());
    await api('POST', S, { Studio: { ...plain, Backdrop: null }, Apply: true });
    check('Jellyfin: the background taken back', await until(async () => await backdrops() === 0), await backdrops());

    // ---- linking, renaming, refreshing
    r = await api('POST', `${S}/Link`, { Prefix: 'st', Value: 'ST-58', IsCode: true, StudioId: north.Id });
    await applied();
    await expect('linked code: the element follows at once', 'st-e2', 'Aurélia Films');
    await api('POST', `${S}/Link`, { Prefix: 'st', Value: 'Les Productions Aurélia', IsCode: false, StudioId: north.Id });
    await applied();
    await expect('linked name: the element follows at once', 'st-e3', 'Aurélia Films');
    data = await page0();
    check('nothing waits any more', !data.Waiting.some(w => w.Prefix === 'st'), data.Waiting);
    await api('POST', `/Items/${at('st-e1').Id}`, { ...await api('GET', `/Items/${at('st-e1').Id}?userId=${login.User.Id}`), LockData: true });
    let entry = cardOf(data, 'Aurélia Films').Entry;
    entry = (await api('POST', S, { Studio: { ...entry, Name: 'Aurélia Productions' }, Apply: true })).Studio;
    const done = await applied();
    check('renamed: the former name stays known', entry.Aliases.includes('Aurélia Films'), entry.Aliases);
    await expect('renamed: the elements follow', 'st-s1', 'Aurélia Productions');
    await expect('renamed: an element with two studios keeps the other', 'st-e7', 'Aurélia Productions|Studio Kumo');
    await expect('an element locked in Jellyfin is left alone', 'st-e1', 'Aurélia Films');
    check('a locked element is not announced as « to update »', cardOf(await page0(), 'Aurélia Productions')?.Outdated === 0, cardOf(await page0(), 'Aurélia Productions'));
    check('the application says what it changed', done.Changed === 5 && done.Failed === 0, done);
    await refreshed('st');
    await expect('refreshed from the source: the new name, once', 'st-s1', 'Aurélia Productions');
    await expect('refreshed from the source: the linked code', 'st-e2', 'Aurélia Productions');
    await expect('refreshed from the source: two studios, no former name', 'st-e7', 'Aurélia Productions|Studio Kumo');
    // settled inside the save itself: written a moment later, from an old copy, it would undo what a refresh saves meanwhile
    const again = await api('GET', `/Items/${at('st-e2').Id}?userId=${login.User.Id}`);
    await api('POST', `/Items/${again.Id}`, { ...again, Studios: [{ Name: 'Aurélia Films' }] });
    const settled = (await api('GET', `/Items/${again.Id}?userId=${login.User.Id}`)).Studios.map(s => s.Name).join('|');
    check('a former name typed in Jellyfin is settled before the save is answered', settled === 'Aurélia Productions', settled);

    // ---- the setting of a source
    r = await call('DELETE', `${S}/${brand.Id}`);
    check('a studio a source points to is not deleted', r.status === 400 && /Est un studio \(test\)/.test(r.json), r);
    await setSource('sx', { StudioMode: 'Is', StudioId: north.Id });
    await api('POST', `${S}/Apply?prefix=sx`); await applied();
    await expect('another studio for the whole source', 'sx-e1', 'Aurélia Productions');
    await setSource('sx', { StudioMode: 'None' });
    await refreshed('sx');
    await expect('« no studio »: what Jellyfin has stays', 'sx-e1', 'Aurélia Productions');
    await setSource('sx', { StudioMode: 'Is', StudioId: north.Id, StudioKeepOwn: true });
    STUDIO.e2 = { name: 'Inconnu & Cie' };
    await refreshed('sx');
    await expect('« unless an element gives its own »', 'sx-e2', 'Inconnu & Cie');
    await expect('… and the others keep the studio of the source', 'sx-n1', 'Aurélia Productions');
    STUDIO.e2 = { id: 'ST-58' };

    // ---- merge, delete
    r = await api('POST', `${S}/Merge`, { Id: north.Id, OtherId: brand.Id });
    check('merge: one entry with both names', r.Studio.Aliases.includes('La Marque') && !(await page0()).Studios.some(s => s.Entry.Id === brand.Id), r.Studio);
    r = await call('GET', `${S}`, undefined, { 'Content-Type': 'application/json' });
    check('the directory is for administrators', r.status === 401, r.status);

    // ---- two studios that each have the other's name among their codes: no answer, nothing moves (settling them had no end)
    const pair = [];
    for (const [Name, Value] of [['Aller', 'Retour'], ['Retour', 'Aller']]) pair.push((await api('POST', S, { Studio: { Name, Links: [{ Prefix: 'st', Value }] } })).Studio);
    const sixth = await api('GET', `/Items/${at('st-e6').Id}?userId=${login.User.Id}`);
    await api('POST', `/Items/${sixth.Id}`, { ...sixth, Studios: [{ Name: 'Aller' }] });
    r = await call('GET', `/Items/${sixth.Id}?userId=${login.User.Id}`);
    check('two studios linked to each other\'s name: the element keeps the one it was given', r.status === 200 && r.json.Studios.map(s => s.Name).join('|') === 'Aller', r.json?.Studios);
    for (const s of pair) await call('DELETE', `${S}/${s.Id}`);
    await api('POST', `/Items/${sixth.Id}`, sixth);

    // ---- screens ----------------------------------------------------------------------------------------------------
    const browser = await chromium.launch({ channel: 'chrome' });
    try {
        const page = await (await browser.newContext({ viewport: { width: 1440, height: 900 } })).newPage();
        const errors = [];
        page.on('pageerror', e => errors.push(e.message));
        page.on('console', m => m.type() === 'error' && !/Failed to load resource/.test(m.text()) && errors.push(m.text()));
        await page.goto(url + '/web/');
        await page.fill('#txtManualName', 'admin'); await page.fill('#txtManualPassword', 'admin'); await page.keyboard.press('Enter');
        await page.waitForSelector('.homePage:not(.hide), #indexPage:not(.hide)', { timeout: 20000 });
        page.setDefaultTimeout(12000);
        const Q = '#CustomMetadataStudiosPage', C = '#CustomMetadataConfigPage';
        const shot = async name => { await page.waitForTimeout(700); await page.screenshot({ path: `${out}/${name}.png` }); console.log('📸', `${out}/${name}.png`); };
        const go = async (name, ready) => { await page.goto(`${url}/web/#/configurationpage?name=${name}`); await page.waitForSelector(ready, { timeout: 20000 }); await page.waitForTimeout(500); };
        const wide = () => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
        const said = text => page.waitForFunction(([q, t]) => { const el = document.querySelector(q + ' #stSay'); return el && !el.hidden && el.textContent.includes(t); }, [Q, text], { timeout: 15000 }).then(() => true, () => false);

        // The names and codes that wait
        STUDIO.e6 = { id: 'ST-99' }; STUDIO.e3 = { name: 'Productions Kumo' };
        await refreshed('st');
        await go('CustomMetadataTodo', '#CustomMetadataTodoPage .td-line');
        check('« À faire » : a line for the studios', await page.locator('#CustomMetadataTodoPage [data-kind="studios"]').waitFor({ timeout: 8000 }).then(() => true, () => false), [(await page0()).Waiting, (await api('GET', '/CustomMetadata/Todo')).Lines.map(l => l.Kind), names('st-e3'), names('st-e6')]);
        await page.locator('#CustomMetadataTodoPage [data-kind="studios"] button').click();
        await page.waitForSelector(`${Q} .st-wait .st-row`, { timeout: 15000 });
        const rows = await page.$$eval(`${Q} .st-wait .st-row code`, a => a.map(e => e.textContent));
        check('« À relier » : opened from there, with the values', rows.includes('ST-99') && rows.includes('Productions Kumo'), rows);
        check('the tab bar holds on one line at 1440', await page.$eval(`${Q} .cmn-nav`, e => e.scrollWidth <= e.clientWidth + 1), await page.$eval(`${Q} .cmn-nav`, e => [e.scrollWidth, e.clientWidth]));
        check('its tab carries the number', (await page.textContent(`${Q} [data-cmn-count="studios"]`)) === String(rows.length));
        await shot('S1-a-relier-1440');
        await page.locator(`${Q} .st-wait .st-row`, { hasText: 'Productions Kumo' }).locator('[data-st-accept]').click();
        check('« C\'est … » : linked and applied', await said('est relié à « Studio Kumo ». 1 élément mis à jour'), await page.textContent(`${Q} #stSay`));
        await expect('… in the library too', 'st-e3', 'Studio Kumo');
        await page.locator(`${Q} .st-wait .st-row`, { hasText: 'ST-99' }).locator('select').selectOption('+');
        await page.waitForSelector(`${Q} #stName`);
        await page.fill(`${Q} #stName`, 'Neuf Sources');
        await page.click(`${Q} [data-st-tab="codes"]`);
        check('a new studio starts with the code it was made for', (await page.inputValue(`${Q} [data-st-value="0"]`)) === 'ST-99');
        await shot('S2-nouveau-codes-1440');
        await page.click(`${Q} [data-st-act="save"]`);
        check('a new studio: its elements follow', await said('1 élément mis à jour'), await page.textContent(`${Q} #stSay`));
        await expect('… in the library too', 'st-e6', 'Neuf Sources');

        // The gallery and a sheet
        await page.click(`${Q} [data-st-filter="all"]`);
        await page.fill(`${Q} #stSearch`, 'st-58');
        check('search by code', (await page.$$eval(`${Q} .st-tile b`, a => a.map(e => e.textContent))).join() === 'Aurélia Productions');
        await page.fill(`${Q} #stSearch`, '');
        await page.locator(`${Q} .st-tile`, { hasText: 'Aurélia Productions' }).click();
        check('the open part of the sheet is kept from one studio to the next', await page.getAttribute(`${Q} [data-st-tab="codes"]`, 'aria-selected') === 'true');
        await page.click(`${Q} [data-st-tab="info"]`);
        await page.waitForSelector(`${Q} #stName`);
        await page.waitForTimeout(500);
        await shot('S3-fiche-1440');
        // Its page in Jellyfin, in another tab: the text and the elements
        const link = await page.getAttribute(`${Q} #stHead a[href*="/details"]`, 'href');
        const tab = await page.context().newPage();
        await tab.goto(`${url}/web/${link}`);
        check('« Voir sa page » leads to the studio in Jellyfin', await tab.waitForFunction(() => /Documentaires du Grand Nord/.test(document.querySelector('.itemDetailPage:not(.hide)')?.innerText || ''), null, { timeout: 15000 }).then(() => true, () => false), link);
        await tab.screenshot({ path: path.join(out, 'S15-page-jellyfin-1440.png') });
        await tab.close();
        await page.click(`${Q} [data-st-tab="logo"]`);
        await shot('S4-logo-1440');
        await page.click(`${Q} [data-st-tab="codes"]`);
        await shot('S5-codes-1440');
        check('codes: the source that is this studio, then its codes', (await page.$$(`${Q} .st-card .st-row`)).length >= 3);

        // A logo as an SVG file, a background, saved and applied
        await page.locator(`${Q} .st-tile`, { hasText: 'Neuf Sources' }).click();
        await page.click(`${Q} [data-st-tab="logo"]`);
        const [chooser] = await Promise.all([page.waitForEvent('filechooser'), page.click(`${Q} [data-st-act="logo"]`)]);
        await chooser.setFiles(svg);
        await page.waitForSelector(`${Q} [data-st-act="nologo"]`, { timeout: 15000 });
        await page.click(`${Q} [data-st-bg="#e9e4d8"]`);
        await page.waitForTimeout(600);
        check('SVG logo: drawn in the preview', await page.$eval(`${Q} .st-shapes img`, i => i.complete && i.naturalWidth > 0));
        await shot('S6-logo-svg-1440');
        await page.locator(`${Q} .st-tile`, { hasText: 'Studio Kumo' }).click();
        await page.waitForSelector(`${Q} .cmd-box`);
        await shot('S7-abandon-1440');
        await page.click(`${Q} [data-cmd="cancel"]`);
        check('unsaved changes: the sheet stays when one says no', (await page.textContent(`${Q} .st-who h3`)) === 'Neuf Sources');
        await page.click(`${Q} [data-st-act="apply"]`);
        await said('est enregistré');
        const nine = await until(async () => { const s = await native('Neuf Sources'); return s?.ImageTags?.Thumb && s.ImageTags.Logo ? s : null; });
        check('SVG logo: in Jellyfin as a picture', !!nine, nine);

        // Two sheets that are the same studio
        await page.click(`${Q} [data-st-tab="info"]`);
        await page.click(`${Q} [data-st-act="alias"]`); await page.fill(`${Q} #stAlias`, 'Autoproduit'); await page.keyboard.press('Enter');
        await page.click(`${Q} [data-st-act="save"]`);
        await page.waitForSelector(`${Q} .cmd-box`, { timeout: 10000 });
        await shot('S8-reunir-1440');
        await page.click(`${Q} [data-cmd="ok"]`);
        check('a name of another sheet: the two are put together', await said('est enregistré') && !!await until(async () => !cardOf(await page0(), 'Autoproduit')));
        await expect('… and the elements follow', 'st-e5', 'Neuf Sources');

        // The logo of the source (an SVG, which the server cannot draw)
        await page.locator(`${Q} .st-tile`, { hasText: 'Studio Kumo' }).click();
        await page.click(`${Q} [data-st-tab="logo"]`);
        await page.click(`${Q} [data-st-act="take"]`);
        check('« Prendre celui de la source »', await page.waitForSelector(`${Q} [data-st-act="nologo"]`, { timeout: 15000 }).then(() => true, () => false));
        await page.click(`${Q} [data-st-act="save"]`); await said('est enregistré');

        await page.setViewportSize({ width: 1920, height: 1000 }); await shot('S9-galerie-1920');
        await page.setViewportSize({ width: 412, height: 860 }); await page.waitForTimeout(400);
        check('phone: the sheet alone, nothing wider than the screen', await page.isHidden(`${Q} .st-gallery`) && await wide() <= 0, await wide());
        await shot('S10-fiche-412');
        await page.click(`${Q} [data-st-act="back"]`); await page.waitForTimeout(400);
        check('phone: back to the logos', await page.isVisible(`${Q} .st-gallery`) && await page.isHidden(`${Q} .st-card`));
        await shot('S11-galerie-412');
        await page.setViewportSize({ width: 1440, height: 900 });

        // The setting, in the editor of the source
        await page.locator(`${Q} .st-tile`, { hasText: 'Aurélia Productions' }).click();
        await page.click(`${Q} [data-st-tab="codes"]`);
        await page.click(`${Q} [data-st-source="sx"]`);
        await page.waitForSelector(`${C} .cm-pane[data-section="studio"]:not([hidden]) #srcStudioOpen:not([hidden])`, { timeout: 20000 });
        check('« Changer » opens the setting of the source', (await page.inputValue(`${C} #srcName`)) === 'Est un studio (test)' && await page.isChecked(`${C} input[name="srcStudioMode"][value="Is"]`));
        await shot('S12-source-est-1440');
        await page.click(`${C} input[name="srcStudioMode"][value=""]`);
        await shot('S13-source-donne-1440');
        await page.fill(`${C} #srcVideoStudioCode`, 'studio.code');
        check('the other contents follow the video fields', (await page.inputValue(`${C} #srcAlbumStudioCode`)) === 'studio.code' && (await page.inputValue(`${C} #srcSeriesStudioCode`)) === 'studio.code');
        await page.selectOption(`${C} #srcStudioFallback`, { label: 'Studio Kumo' });
        await page.click(`${C} #btnSaveStay`);
        await page.waitForSelector(`${C} .cmd-box`, { timeout: 15000 });
        await shot('S14-appliquer-1440');
        await page.click(`${C} [data-cmd="ok"]`);
        await page.waitForFunction(c => /Studio appliqué/.test(document.querySelector(c + ' #srcStudioSay').textContent), C, { timeout: 15000 }).catch(() => {});
        const stored = (await api('GET', CONFIG)).Sources.find(s => s.Prefix === 'sx');
        check('the setting is stored', stored.StudioMode === '' && stored.StudioFallbackId === kumo.Entry.Id && stored.VideoFieldMappings.StudioCode === 'studio.code' && stored.SeriesFieldMappings.StudioCode === 'studio.code' && stored.VideoFieldMappings.Studio === 'studio.name', stored);
        check('no script error', errors.length === 0, errors);
    } finally {
        await browser.close();
    }
} catch (e) {
    check('the script ran to its end', false, e.stack);
} finally {
    await cleanup().catch(e => check('cleaned up', false, e.message));
    await call('DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&refreshLibrary=true`);
    fs.rmSync(ROOT, { recursive: true, force: true });
    server.close();
}
console.log(`\n${passed} PASS, ${failed} FAIL`);
process.exit(failed ? 1 : 0);
