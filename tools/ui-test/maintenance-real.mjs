// Backup/restore, health of the sources, scheduled refresh, notifications, incomplete elements, unsaved-settings warning,
// "edit in the plugin" link and season numbers of episodes, in the REAL server and web client.
// Needs the test container of ui-test.sh and its mock API. Puts the configuration back at the end.
// Usage: node maintenance-real.mjs <base_url> <out_dir> [part] — part: api | ui (default: both)
import { createRequire } from 'node:module';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';

const require = createRequire(import.meta.url);
const { chromium } = require('playwright');
const { AxeBuilder } = require('@axe-core/playwright');

const [J, outDir, part = ''] = process.argv.slice(2);
if (!J || !outDir) { console.error('usage: node maintenance-real.mjs <base_url> <out_dir> [api|ui]'); process.exit(2); }
fs.mkdirSync(outDir, { recursive: true });
const HOST = process.env.CM_API_HOST || '172.17.0.1';   // this machine as seen from the container (ui-test.sh)
const PLUGIN = '12345678-1234-1234-1234-123456789abc';

let pass = 0, fail = 0;
const check = (name, ok, detail = '') => { console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${detail !== '' ? ' — ' + detail : ''}`); ok ? pass++ : fail++; };
const wait = ms => new Promise(r => setTimeout(r, ms));
const until = async (fn, ms = 30000) => { for (const end = Date.now() + ms; Date.now() < end; await wait(400)) { const v = await fn(); if (v) { return v; } } return null; };

const login = await (await fetch(J + '/Users/AuthenticateByName', { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: `MediaBrowser Client="t", Device="cli", DeviceId="maintenance-${part}", Version="1"` }, body: '{"Username":"admin","Pw":"admin"}' })).json();
const auth = { Authorization: `MediaBrowser Token="${login.AccessToken}"` };
const call = (method, url, body, headers = { 'Content-Type': 'application/json' }) => fetch(J + url, { method, headers: { ...auth, ...headers }, body });
const get = async url => (await call('GET', url)).json();
const post = async (url, body) => { const r = await call('POST', url, body === undefined ? undefined : JSON.stringify(body)); const t = await r.text(); let j; try { j = JSON.parse(t); } catch { j = t; } return { status: r.status, body: j }; };
const config = () => get(`/Plugins/${PLUGIN}/Configuration`);
const save = c => post(`/Plugins/${PLUGIN}/Configuration`, c);
const runTask = async key => {
  const task = (await get('/ScheduledTasks')).find(t => t.Key === key);
  await post(`/ScheduledTasks/Running/${task.Id}`);
  await wait(1200);
  return until(async () => { const t = (await get('/ScheduledTasks')).find(x => x.Key === key); return t.State === 'Idle' ? t : null; }, 60000);
};

const original = await config();
const received = [];
const inbox = http.createServer((req, res) => { let b = ''; req.on('data', d => { b += d; }); req.on('end', () => { received.push({ url: req.url, headers: req.headers, body: b }); res.statusCode = req.url === '/refuse' ? 401 : 200; res.end('{}'); }); });
await new Promise(r => inbox.listen(0, '0.0.0.0', r));
const inboxUrl = `http://${HOST}:${inbox.address().port}`;

async function apiPart() {
  // ---- health
  await save({ ...original, NotificationType: 'json', NotificationUrl: inboxUrl + '/hook', NotificationToken: 'secret-test', NotifyMissing: true, NotifySourceDown: true });
  await post('/CustomMetadata/Diagnostic/Element', { Name: 'x {dm-a1v1}.mkv', Kind: 'episode' });
  const health = await get('/CustomMetadata/Sources/Health');
  const ok = health.find(h => h.Prefix === 'dm');
  check('health: a source that answered', ok && ok.FailuresInARow === 0 && !!ok.LastSuccess, JSON.stringify(ok));
  // the demo source itself breaks down: what the library already knows must survive a refresh
  const described = async () => (await get(`/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=Series,Season,Episode&IsMissing=false&Fields=Overview,Path`)).Items
    .filter(i => /\{dm-/.test(i.Path || '')).map(i => [i.Id, i.Name, (i.Overview || '').replace(/\s+/g, ' '), i.PremiereDate, i.IndexNumber].join('|')).sort().join('\n');
  const known = await described();
  const refreshed = async () => { await post('/CustomMetadata/Refresh', { Prefix: 'dm' }); await until(async () => !(await get('/CustomMetadata/Refresh/Status')).Running, 60000); };
  const watched = await config();
  await save({ ...watched, Sources: watched.Sources.map(s => s.Prefix === 'dm' ? { ...s, Name: 'Panne', BaseUrl: `http://${HOST}:9/${Date.now()}`, MaxRetries: 0 } : s) });   // an address never seen: its health starts from nothing
  await refreshed();
  const stopped = await get('/CustomMetadata/Refresh/Status');
  check('refresh with a source that is down: stops early, and says so', stopped.SourceDown && stopped.Failed >= 5 && stopped.Done === 0, `${stopped.Failed} of ${stopped.Total}`);
  const down = (await get('/CustomMetadata/Sources/Health')).find(h => h.Prefix === 'dm');
  // the refresh above stops at the fifth item: Jellyfin's own « replace all metadata » goes through them all
  const series = (await get(`/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=Series&Fields=Path`)).Items.filter(i => /\{dm-/.test(i.Path));
  const failures = async () => (await get('/CustomMetadata/Sources/Health')).find(h => h.Prefix === 'dm').FailuresInARow;
  const atFirst = await failures();
  for (const s of series) { await post(`/Items/${s.Id}/Refresh?Recursive=true&MetadataRefreshMode=FullRefresh&ImageRefreshMode=None&ReplaceAllMetadata=true`); }
  for (let last = -1, now = await failures(); now === atFirst || now !== last; now = await failures()) { last = now; await wait(3000); }
  const after = await described();
  // field by field: Jellyfin may ADD something meanwhile (a season without a date gets the one of its first episode), never take away
  const now = new Map(after.split('\n').map(l => [l.slice(0, 32), l.split('|')]));
  const lost = known.split('\n').filter(l => l.split('|').some((v, k) => v && (now.get(l.slice(0, 32)) || [])[k] !== v));
  check('refresh with a source that is down: nothing is lost', known.length > 0 && !lost.length, lost.slice(0, 4).map(l => `${l} → ${(now.get(l.slice(0, 32)) || []).join('|')}`).join(' // '));
  check('health: failures in a row are counted', down && down.FailuresInARow >= 5 && down.ReportedDown && !down.LastSuccess, JSON.stringify(down));
  const alert = await until(() => received.find(m => m.body.includes('Panne')), 5000);
  check('notification: a source that went down is reported once', alert && received.filter(m => m.body.includes('Panne')).length === 1, alert && JSON.parse(alert.body).title);
  check('notification: the token is sent as a header', alert && alert.headers.authorization === 'Bearer secret-test');

  // ---- notification formats
  const test = (Type, url, Token = '') => post('/CustomMetadata/Notifications/Test', { Type, Url: inboxUrl + url, Token });
  await test('discord', '/discord'); await test('ntfy', '/sujet');
  const discord = JSON.parse(received.find(m => m.url === '/discord').body), ntfy = received.find(m => m.url === '/sujet');
  check('notification: Discord body, mentions disabled', discord.content.includes('Message de test') && discord.allowed_mentions.parse.length === 0);
  check('notification: ntfy title encoded, text as body', /^=\?UTF-8\?B\?/.test(ntfy.headers.title) && ntfy.body.includes('Message de test'));
  check('notification: a refusal is told', (await test('json', '/refuse')).body.Error?.includes('401'));
  check('notification: a wrong address is told', !!(await post('/CustomMetadata/Notifications/Test', { Type: 'json', Url: 'file:///etc/passwd' })).body.Error);

  // ---- new missing episodes (the source answers again first)
  await save({ ...watched });
  await refreshed();
  check('notification: the source answering again is told', !!(await until(() => received.find(m => m.body.includes('rétablie')), 5000)) || !(await get('/CustomMetadata/Sources/Health')).some(h => h.Prefix === 'dm' && h.ReportedDown));
  await runTask('CustomMetadataMissingEpisodes');
  const before = received.length;
  await runTask('CustomMetadataMissingEpisodes');
  const report = (await get('/CustomMetadata/MissingEpisodes')).Report;
  check('notification: an analysis that finds nothing new sends nothing', received.length === before && report.Seasons.some(s => s.Missing.length), `${received.length - before} sent`);
  // a file taken away becomes a missing episode: the only news of the next analysis (needs the media folder of the container)
  const media = process.env.CM_UI_WORK && path.join(process.env.CM_UI_WORK, 'media/series/Les Aventuriers {dm-aventuriers}/Saison 2024 {dm-a1}');
  const name = media && fs.existsSync(media) ? fs.readdirSync(media).find(f => f.includes('{dm-a1v3}')) : null;
  if (name) {
    const aside = path.join(process.env.CM_UI_WORK, name);
    fs.renameSync(path.join(media, name), aside);
    try {
      await runTask('RefreshLibrary'); await runTask('CustomMetadataMissingEpisodes');
      const news = await until(() => received.slice(before).find(m => m.body.includes('La crevasse')), 5000);
      check('notification: a new missing episode is told, alone', news && JSON.parse(news.body).title === 'Un nouvel épisode manquant', news && news.body);
    } finally { fs.renameSync(aside, path.join(media, name)); await runTask('RefreshLibrary'); await runTask('CustomMetadataMissingEpisodes'); }
  } else { console.log('skipped: a new missing episode (CM_UI_WORK not set)'); }

  // ---- scheduled refresh (first run without a schedule: an earlier one is forgotten)
  await save(original);
  await refreshed();
  await runTask('CustomMetadataAutoRefresh');
  await save({ ...original, Sources: original.Sources.map(s => s.Prefix === 'dm' ? { ...s, AutoRefreshDays: 7 } : s) });
  check('schedule: the delay is stored', (await config()).Sources.find(s => s.Prefix === 'dm').AutoRefreshDays === 7);
  const startedAt = Date.now();
  await runTask('CustomMetadataAutoRefresh');
  const ran = await get('/CustomMetadata/Refresh/Status');
  check('schedule: the source is refreshed, images left alone', ran.Prefix === 'dm' && ran.Total > 0 && ran.Failed === 0 && new Date(ran.StartedAt).getTime() > startedAt - 2000, `${ran.Done}/${ran.Total}`);
  await runTask('CustomMetadataAutoRefresh');
  check('schedule: not refreshed again before its delay', (await get('/CustomMetadata/Refresh/Status')).StartedAt === ran.StartedAt);

  // ---- season numbers
  const seasons = (await get(`/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=Season`)).Items.filter(s => s.IndexNumber != null);
  const numbered = new Map(seasons.map(s => [s.Id, s.IndexNumber]));
  const episodes = (await get(`/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=Episode&IsMissing=false&Fields=Path`)).Items.filter(e => numbered.has(e.SeasonId) && /\{[\w-]+-[\w-]+\}/.test(e.Path));
  const without = episodes.filter(e => e.ParentIndexNumber !== numbered.get(e.SeasonId));
  check('season number: every episode of a numbered season has it', episodes.length > 0 && !without.length, `${episodes.length} episodes, wrong: ${without.map(e => e.Name).join()}`);

  // ---- quality
  const quality = await get('/CustomMetadata/Quality?refresh=true');
  const one = await get('/CustomMetadata/Quality?gap=cast&limit=1');
  check('quality: totals agree with the list', quality.Checked > 0 && quality.Total === quality.Checked - quality.Complete && quality.Entries.every(e => e.Gaps.length));
  check('quality: a gap filters and pages', one.Total === (quality.Counts.cast || 0) && one.Entries.length <= 1 && one.Entries.every(e => e.Gaps.includes('cast')), JSON.stringify(quality.Counts));

  // ---- backup, change, restore, undo
  await save(original);
  const people = await get('/CustomMetadata/People');
  const file = Buffer.from(await (await call('GET', '/CustomMetadata/Backup')).arrayBuffer());
  fs.writeFileSync(path.join(outDir, 'backup.zip'), file);
  check('backup: a zip file', file.subarray(0, 2).toString() === 'PK', `${file.length} bytes`);
  const anonymous = await fetch(J + '/CustomMetadata/Backup');
  check('backup: refused without an administrator', anonymous.status === 401, anonymous.status);
  await save({ ...original, DefaultSourceName: 'Changed after the backup', Sources: [] });
  await call('PUT', '/CustomMetadata/People', JSON.stringify({ ...people, People: [] }));
  const zip = { 'Content-Type': 'application/zip' };
  const bad = await call('POST', '/CustomMetadata/Backup/Check', Buffer.from('not a zip'), zip);
  check('restore: another file is refused', bad.status === 400, await bad.text());
  const received1 = await (await call('POST', '/CustomMetadata/Backup/Check', file, zip)).json();
  check('restore: the file is described, nothing changed yet', received1.Backup.Sources === original.Sources.length && (await config()).Sources.length === 0, JSON.stringify(received1.Backup));
  const done = await post(`/CustomMetadata/Backup/Restore?id=${received1.Id}`);
  const back = await config(), peopleBack = await get('/CustomMetadata/People');
  check('restore: configuration back, identical', done.status === 200 && JSON.stringify(back) === JSON.stringify(original), done.status);
  check('restore: people back', JSON.stringify(peopleBack.People) === JSON.stringify(people.People), `${peopleBack.People.length}`);
  await post(`/CustomMetadata/Backup/Restore?id=${done.body.Id}`);
  check('restore: can be undone', (await config()).DefaultSourceName === 'Changed after the backup' && (await get('/CustomMetadata/People')).People.length === 0);
  check('restore: a path is not an id', (await post('/CustomMetadata/Backup/Restore?id=..%2F..%2Fpeople')).status === 409);
  const again = await (await call('POST', '/CustomMetadata/Backup/Check', file, zip)).json();
  await post(`/CustomMetadata/Backup/Restore?id=${again.Id}`);
  check('restore: the same file again', JSON.stringify(await config()) === JSON.stringify(original));
}

async function uiPart() {
  const browser = await chromium.launch({ channel: 'chrome' });
  try {
    const context = await browser.newContext({ viewport: { width: 1440, height: 1000 }, acceptDownloads: true });
    const page = await context.newPage();
    const errors = []; page.on('pageerror', e => errors.push(e.message));
    const C = '#CustomMetadataConfigPage', D = '#CustomMetadataDiagnosticPage';
    const shot = name => page.screenshot({ path: path.join(outDir, name + '.png') });
    const open = async name => { await page.goto('about:blank'); await page.goto(`${J}/web/#/configurationpage?name=${name}`); };
    await page.goto(`${J}/web/#/login`);
    await page.fill('#txtManualName', 'admin'); await page.fill('#txtManualPassword', 'admin');
    await page.click('.manualLoginForm button[type=submit]');
    await page.waitForFunction(() => !location.hash.includes('login'));

    await post('/CustomMetadata/Diagnostic/Element', { Name: 'x {dm-a1v1}.mkv', Kind: 'episode' });
    await open('Custom%20Metadata%20Provider');
    await page.waitForSelector(`${C} [data-health="ok"]`, { timeout: 15000 });
    check('page: the card says the source answers', /^Répond en .*dernière réponse/.test(await page.textContent(`${C} [data-health="ok"]`)), await page.textContent(`${C} [data-health="ok"]`));
    await shot('M1-sources');

    // unsaved settings
    await page.click('#tabSettings'); await page.click('[data-set-go="cache"]');
    check('settings: nothing to save at first', await page.textContent('#settingsDirtyText') === '');
    if (await page.isDisabled('#txtCacheTTL')) { await page.click('#chkEnableCache'); }   // greyed while the cache is off
    await page.fill('#txtCacheTTL', '37');
    check('settings: a change is told', await page.textContent('#settingsDirtyText') === 'Modifications non enregistrées');
    await page.click(`${C} .cmn-tab:has-text("Personnes")`);
    check('settings: leaving asks first', await page.isVisible(`${C} .cmd-box`) && page.url().includes('Custom%20Metadata%20Provider'));
    await shot('M2-leave');
    await page.click(`${C} [data-cmd="cancel"]`);
    check('settings: staying keeps the value', await page.inputValue('#txtCacheTTL') === '37');
    await page.click(`${C} .cmn-tab:has-text("Personnes")`); await page.click(`${C} [data-cmd="ok"]`);
    await page.waitForFunction(() => location.hash.includes('CustomMetadataPeople'));
    check('settings: leaving anyway follows the link', true);
    await open('Custom%20Metadata%20Provider');
    await page.waitForSelector(`${C} .cm-card`); await page.click('#tabSettings'); await page.click('[data-set-go="notify"]');
    await page.selectOption('#selNotificationType', 'json'); await page.fill('#txtNotificationUrl', inboxUrl + '/page');
    await page.click('#btnNotifyTest');
    await page.waitForFunction(() => document.querySelector('#notifySay').getAttribute('data-tone') === 'ok');
    check('notifications: the test button sends', received.some(m => m.url === '/page'));
    await page.locator('#selNotificationType').scrollIntoViewIfNeeded(); await shot('M3-notifications');
    await page.click('#settingsSaveBar button[type=submit]'); await until(async () => (await config()).NotificationType === 'json', 8000);
    check('notifications: stored', (await config()).NotificationUrl === inboxUrl + '/page' && /enregistrés$/.test(await page.textContent('#settingsDirtyText')));

    // backup and restore from the page
    await page.click('[data-set-go="backup"]');
    const [download] = await Promise.all([page.waitForEvent('download'), page.click('#btnBackup')]);
    const file = path.join(outDir, 'from-page.zip'); await download.saveAs(file);
    check('backup: downloaded from the page', /^custom-metadata-\d{4}-\d\d-\d\d\.zip$/.test(download.suggestedFilename()) && fs.statSync(file).size > 500, download.suggestedFilename());
    await save({ ...(await config()), DefaultSourceName: 'Autre' });
    await page.setInputFiles('#fileRestore', file);
    await page.waitForSelector(`${C} .cmd-box`); await shot('M4-restore');
    await page.click(`${C} [data-cmd="ok"]`);
    await page.waitForFunction(() => document.querySelector('#backupSay').textContent.startsWith('Sauvegarde restaurée'));
    check('restore: from the page', (await config()).DefaultSourceName === original.DefaultSourceName && await page.isVisible('#btnUndoRestore'));
    await page.click('#btnUndoRestore');
    await page.waitForFunction(() => document.querySelector('#backupSay').textContent.includes('est revenu'));
    check('restore: undone from the page', (await config()).DefaultSourceName === 'Autre');
    await page.locator('#btnBackup').scrollIntoViewIfNeeded(); await shot('M5-backup');
    let axe = await new AxeBuilder({ page }).include(C).withTags(['wcag2a', 'wcag2aa']).analyze();
    check('axe: settings', !axe.violations.length, axe.violations.map(v => v.id + ' ' + v.nodes[0].target).join());

    // scheduled refresh in the editor
    await page.click('#tabSources'); await page.click(`${C} .cm-card button:has-text("Modifier")`);
    await page.selectOption('#srcAutoRefresh', '7'); await page.locator('#srcAutoRefresh').scrollIntoViewIfNeeded(); await shot('M6-auto');
    await page.evaluate(() => document.querySelector('#sourceForm').requestSubmit());
    const stored = await until(async () => (await config()).Sources.some(s => s.AutoRefreshDays === 7), 8000);
    check('schedule: chosen in the editor, stored', !!stored);

    // incomplete elements
    await open('CustomMetadataDiagnostic'); await page.click('#dgTab-quality'); await page.click('#dgQualityScan'); await page.waitForSelector(`${D} #dgQualityTiles .dg-tile`);
    await page.click('#dgQualityTiles .dg-tile:nth-child(2)'); await page.waitForTimeout(600);
    const label = await page.textContent('#dgQualityTiles .dg-tile[aria-pressed="true"] b');
    check('quality: a tile filters the list', String(Math.min(50, Number(label))) === String(await page.locator('#dgQualityList [data-fix]').count()), label);
    await page.locator('#dgQualityTitle').scrollIntoViewIfNeeded(); await shot('M7-quality');
    axe = await new AxeBuilder({ page }).include(D).withTags(['wcag2a', 'wcag2aa']).analyze();
    check('axe: diagnostic', !axe.violations.length, axe.violations.map(v => v.id).join());
    await page.locator('#dgQualityList [data-fix]').first().click();
    await page.waitForSelector('#editorView:not([hidden])', { state: 'visible' });
    check('quality: the button opens the source', true);

    // from a Jellyfin page to the plugin (theme script)
    if ((await config()).EnableThemeScript) {
      const episode = (await get(`/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=Episode&IsMissing=false&Fields=Path`)).Items.find(e => /\{dm-/.test(e.Path.split('/').pop()));
      await page.goto('about:blank'); await page.goto(`${J}/web/#/details?id=${episode.Id}`);
      await page.waitForSelector('.page:not(.hide) .pj-editbtn', { timeout: 15000 }); await page.waitForTimeout(800); await shot('M8-edit-link');
      await page.click('.page:not(.hide) .pj-editbtn');
      await page.waitForSelector('#editorView:not([hidden])', { state: 'visible' });
      check('edit link: opens the source of the element', (await page.textContent('#editorPrefix')).includes('dm'));
    }
    check('no page error', !errors.length, errors.join(' | '));
  } finally { await browser.close(); }
}

try {
  if (part !== 'ui') { await apiPart(); }
  if (part !== 'api') { await uiPart(); }
} catch (e) { check('the script ran to its end', false, e.message.split('\n')[0]); } finally {
  await save(original);
  inbox.close();
  console.log('configuration restored');
}
console.log(fail ? `${fail} FAIL, ${pass} PASS` : `ALL PASS (${pass})`);
process.exit(fail ? 1 : 0);
