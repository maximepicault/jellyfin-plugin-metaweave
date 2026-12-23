// « Relier les anciens « vu » » (watch-links.html, WatchLinksService): videos really played, then renamed beyond recognition; the
// repair task lists them, the page links them. Makes its own library and user, and removes them.
// Run it on a server just restarted (ui-test.sh --fast), as watch-marks.mjs.
// Usage: CM_UI_WORK=<bench folder> node watch-links.mjs <base_url> <out_dir>
import fs from 'node:fs';
import { chromium } from 'playwright';
import { AxeBuilder } from '@axe-core/playwright';

const [J, OUT] = process.argv.slice(2), work = process.env.CM_UI_WORK;
if (!J || !OUT || !work) { console.error('usage: CM_UI_WORK=<bench folder> node watch-links.mjs <base_url> <out_dir>'); process.exit(2); }
fs.mkdirSync(OUT, { recursive: true });
const NAME = 'relier', D = `${work}/media/${NAME}`, wait = ms => new Promise(r => setTimeout(r, ms));
let failed = 0;
const check = (name, ok, extra = '') => { if (!ok) { failed++; } console.log(`${ok ? 'PASS' : 'FAIL'} ${name} — ${extra}`); };
const call = (token, method, url, body) => fetch(J + url, { method, headers: { 'Content-Type': 'application/json', Authorization: `MediaBrowser Client="t", Device="cli", DeviceId="links${token ? token.slice(0, 6) : ''}", Version="1"${token ? `, Token="${token}"` : ''}` }, body: body && JSON.stringify(body) });
const api = async (...a) => { const t = await (await call(...a)).text(); try { return JSON.parse(t); } catch { return t; } };
const login = (Username, Pw) => api(null, 'POST', '/Users/AuthenticateByName', { Username, Pw });
const admin = (await login('admin', 'admin')).AccessToken;
const clean = async () => {
  for (const u of (await api(admin, 'GET', '/Users')).filter(u => u.Name === NAME)) { await api(admin, 'DELETE', `/Users/${u.Id}`); }
  await api(admin, 'DELETE', `/Library/VirtualFolders?name=${NAME}&refreshLibrary=true`);
  fs.rmSync(D, { recursive: true, force: true });
};
await clean();
const browser = await chromium.launch({ channel: 'chrome' });
let file;
try {
  const src = `${work}/media/series/Les Aventuriers {dm-aventuriers}/Saison 2023 {dm-a3}/E01 Pilote {dm-a3v1}.mkv`;
  const put = f => { fs.mkdirSync(`${D}/${f.split('/').slice(0, -1).join('/')}`, { recursive: true }); fs.copyFileSync(src, `${D}/${f}.mkv`); };
  ['VID_0412 montage', 'rando jour trois', 'export camp lac', 'effacée depuis'].forEach((n, i) => put(`Voyages bruts/Season 1/E0${i + 1} ${n}`));
  put('Bricolage brut/Season 1/E01 table avant');
  await api(admin, 'POST', `/Library/VirtualFolders?name=${NAME}&collectionType=tvshows&refreshLibrary=true`, { LibraryOptions: { PathInfos: [{ Path: `/media/${NAME}` }], TypeOptions: ['Series', 'Season', 'Episode'].map(Type => ({ Type, MetadataFetchers: [], ImageFetchers: [] })) } });
  await api(admin, 'POST', '/Users/New', { Name: NAME, Password: NAME });
  const me = await login(NAME, NAME), T = me.AccessToken, U = me.User.Id;
  const items = async () => (await api(T, 'GET', `/Items?userId=${U}&Recursive=true&IncludeItemTypes=Episode&Fields=Path&Limit=5000`)).Items.filter(i => i.Path?.startsWith(`/media/${NAME}/`));
  const named = async n => (await items()).find(i => i.Path.includes(n));
  const until = async (what, seconds = 60) => { for (let i = 0; i < seconds * 2; i++) { if (await what()) { return true; } await wait(500); } return false; };
  const task = async key => (await api(admin, 'GET', '/ScheduledTasks')).find(t => t.Key === key);
  const run = async key => { const t = await task(key); await api(admin, 'POST', `/ScheduledTasks/Running/${t.Id}`); await wait(700); await until(async () => (await task(key)).State === 'Idle'); };
  await until(async () => (await items()).length === 5); await run('RefreshLibrary');
  for (const i of (await items()).filter(i => i.UserData.Played)) { await api(T, 'DELETE', `/UserPlayedItems/${i.Id}?userId=${U}`); }
  let day = 10;
  for (const i of await items()) {
    await api(T, 'POST', '/Sessions/Playing', { ItemId: i.Id, CanSeek: true, PlayMethod: 'DirectPlay' }); await wait(300);
    await api(T, 'POST', '/Sessions/Playing/Stopped', { ItemId: i.Id, PositionTicks: 0 });
    await api(T, 'POST', `/UserPlayedItems/${i.Id}?userId=${U}&datePlayed=2026-02-${day++}T10:00:00Z`);
  }
  await wait(4500);
  const root = fs.readdirSync(`${work}/config/plugins`).map(d => `${work}/config/plugins/${d}`).find(d => fs.existsSync(`${d}/watch-marks/${U}.json`));
  file = `${root ?? `${work}/config/plugins/Jellyfin.Plugin.CustomMetadata`}/watch-links/${U}.json`;
  fs.rmSync(D, { recursive: true });
  ['Traversée des Alpes', 'Le col sous la neige', 'Bivouac au bord du lac', 'Préparer son été'].forEach((n, i) => put(`Carnets de route/Season 2/E0${i + 1} ${n} {dm-r${i + 1}}`));
  put('Atelier du dimanche/Season 1/E01 Restaurer un meuble');
  await run('RefreshLibrary'); await until(async () => (await items()).length === 5 && await named('Atelier'));
  await run('CustomMetadataWatchRepair');
  check('nothing could be recognised', !(await items()).some(i => i.UserData.Played));
  const list = async () => api(admin, 'GET', `/CustomMetadata/WatchLinks?userId=${U}`);
  const five = await list();
  check('the five are listed, by name, series and date', five.Total === 5 && five.Items.length === 5 && five.Items.some(i => i.Series === 'Voyages bruts' && /VID_0412 montage/.test(i.Name) && /^2026-02-1/.test(i.At)), JSON.stringify(five.Items?.[0]));
  const said = (await api(admin, 'GET', '/System/ActivityLog/Entries?limit=30')).Items.find(e => e.Name.includes(NAME) && e.Type === 'CustomMetadataWatchRepair');
  check('the dashboard says where to go', /5 à relier à la main/.test(said?.ShortOverview), said?.ShortOverview);
  const refused = await Promise.all([['GET', '/Users'], ['GET', `?userId=${U}`], ['GET', `/Candidates?userId=${U}&lostId=${five.Items[0].Id}`], ['POST', '/Link', {}], ['POST', '/Dismiss', {}], ['POST', '/Undo', {}]].map(async ([m, u, b]) => (await call(T, m, '/CustomMetadata/WatchLinks' + u, b)).status));
  check('administrators only', refused.every(s => s === 403), refused.join(' '));

  const page = await (await browser.newContext({ viewport: { width: 1440, height: 900 } })).newPage(), errors = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.goto(`${J}/web/#/login`);
  await page.fill('#txtManualName', 'admin'); await page.fill('#txtManualPassword', 'admin'); await page.press('#txtManualPassword', 'Enter');
  await page.waitForFunction(() => !location.hash.includes('login')); await wait(1500);
  const P = '#CustomMetadataWatchLinksPage:not(.hide) ', $ = s => page.locator(P + s);
  await page.goto(`${J}/web/#/configurationpage?name=CustomMetadataDiagnostic`);
  await page.locator('#dgLinksTitle', { hasText: '(' }).waitFor();
  check('the Diagnostic page counts them', /\(\d+\)/.test(await page.locator('#dgLinksTitle').textContent()), await page.locator('#dgLinksTitle').textContent());
  await page.locator('#dgLinksOpen').click(); await $('.wl-old').first().waitFor();
  const pick = async () => { await $('#wlUser').selectOption({ label: await $('#wlUser option').filter({ hasText: NAME }).first().textContent() }); await $('.wl-old').filter({ hasText: 'VID_0412' }).waitFor(); };
  await pick();
  await $('.wl-old').filter({ hasText: 'VID_0412' }).click(); await $('#wlNew .wl-empty').filter({ hasText: 'Aucune série' }).waitFor();
  check('nothing alike: it says to search', true);
  await page.screenshot({ path: `${OUT}/relier-vide-1440.png` });
  await $('#wlSearch').fill('traversee alpes'); await $('.wl-cand').filter({ hasText: 'Traversée' }).waitFor();
  check('search without accents', await $('.wl-cand').count() === 1);
  await $('.wl-cand .wl-main').click(); await $('.wl-toast').waitFor(); await wait(400);
  const alps = await named('Traversée');
  check('linked: watched, with its real date', alps.UserData.Played && /^2026-02-1/.test(alps.UserData.LastPlayedDate), alps.UserData.LastPlayedDate);
  await $('.wl-cand').first().waitFor();
  check('then the same series is proposed, without the one linked', await $('.wl-cand').count() === 3, `${await $('.wl-cand').count()} / ${await $('#wlName').textContent()}`);
  check('the count follows', /^1 sur 5 traitées/.test(await $('#wlCount').textContent()), await $('#wlCount').textContent());
  check('… next to the user too, and the tag is written once', /\(4 à relier\)/.test(await $('#wlUser option:checked').textContent()) && !(await $('.wl-cand b').first().textContent()).includes('{'));
  await page.screenshot({ path: `${OUT}/relier-1440.png` });
  for (const [w, h] of [[1920, 1080], [412, 915]]) {
    await page.setViewportSize({ width: w, height: h }); await wait(500); await page.screenshot({ path: `${OUT}/relier-${w}.png`, fullPage: false });
    check(`no sideways scroll at ${w}`, await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  }
  await $('.wl-old').filter({ hasText: 'export' }).click(); await wait(500);
  check('on a phone, a name leads to the videos', await page.evaluate(() => { const y = document.querySelector('#CustomMetadataWatchLinksPage #wlName').getBoundingClientRect().top; return y > 50 && y < 300; }));
  await page.screenshot({ path: `${OUT}/relier-412-choix.png` });
  await page.setViewportSize({ width: 1440, height: 900 });
  const axe = (await new AxeBuilder({ page }).include('#CustomMetadataWatchLinksPage').exclude('.button-submit').withTags(['wcag2a', 'wcag2aa']).analyze()).violations;
  check('accessible (axe)', axe.length === 0, axe.map(v => `${v.id}: ${v.nodes[0].target}`).join(' | '));
  await $('.wl-toast button').click(); await until(async () => !(await named('Traversée')).UserData.Played, 10);
  const undone = (await named('Traversée')).UserData;
  check('undone: not watched any more, and back in the list', !undone.Played && !undone.LastPlayedDate && (await list()).Items.length === 5);
  await $('.wl-old').filter({ hasText: 'effacée' }).click(); await $('#wlGone').click(); await $('.wl-toast').filter({ hasText: 'retiré' }).waitFor();
  const four = await list();
  check('no longer there: out of the list', four.Items.length === 4 && four.Total === 5);
  await api(T, 'POST', `/UserPlayedItems/${(await named('Bivouac')).Id}?userId=${U}`);
  const id = n => four.Items.find(i => i.Name.includes(n)).Id, link = (lost, item) => call(admin, 'POST', '/CustomMetadata/WatchLinks/Link', { UserId: U, LostId: lost, ItemId: item });
  check('a video watched since is refused', (await link(id('rando'), (await named('Bivouac')).Id)).status === 409);
  check('a series is refused', (await link(id('rando'), (await named('Bivouac')).SeriesId)).status === 404);
  check('done', (await link(id('rando'), (await named('Le col')).Id)).status === 204);
  check('… only once', (await link(id('rando'), (await named('Préparer')).Id)).status === 404);
  const before = (await items()).filter(i => i.UserData.Played).length;
  await run('CustomMetadataWatchRepair');
  const again = await list();
  check('the task again: choices kept, nothing given twice', again.Items.length === 3 && again.Total === 5 && (await items()).filter(i => i.UserData.Played).length === before, `${again.Items.length}/${again.Total}`);
  await call(admin, 'POST', '/CustomMetadata/WatchLinks/Dismiss', { UserId: U, LostId: id('VID_0412') });
  await call(admin, 'POST', '/CustomMetadata/WatchLinks/Dismiss', { UserId: U, LostId: id('export') });
  await call(admin, 'POST', '/CustomMetadata/WatchLinks/Dismiss', { UserId: U, LostId: id('table') });
  await page.reload(); await $('#wlUser').waitFor(); await $('#wlUser').selectOption({ label: await $('#wlUser option').filter({ hasText: NAME }).first().textContent() });
  await $('#wlState').filter({ hasText: 'fini' }).waitFor({ timeout: 10000 });
  check('all done: it says so', true);
  check('no page error', !errors.length, errors.join(' | '));
  const there = fs.existsSync(file);
  await api(admin, 'DELETE', `/Users/${U}`); await wait(1000);
  check('a deleted account takes its list with it', there && !fs.existsSync(file));
} catch (e) { failed++; console.log('FAIL', e.message.slice(0, 900)); } finally { await browser.close(); await clean(); }
console.log(failed ? `${failed} FAIL` : 'ALL PASS');
process.exit(failed ? 1 : 0);
