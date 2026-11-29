// The « Intros » page in the REAL jellyfin-web, driven with Playwright (system Google Chrome), with real mouse clicks.
// Needs the test container of ui-test.sh and ffmpeg on the host. Adds its own series (intro-media.py), removes it.
// Usage: node intro-ui-real.mjs <base_url> <out_dir> <host_media_dir> [user] [password]
import { createRequire } from 'node:module';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const { chromium } = require('playwright');

const [J, outDir, media, user = 'admin', password = 'admin'] = process.argv.slice(2);
if (!J || !outDir || !media) { console.error('usage: node intro-ui-real.mjs <base_url> <out_dir> <host_media_dir> [user] [password]'); process.exit(2); }
fs.mkdirSync(outDir, { recursive: true });
const here = path.dirname(fileURLToPath(import.meta.url));
const makeMedia = (...extra) => execFileSync('python3', [path.join(here, 'intro-media.py'), media, ...extra], { stdio: 'pipe' });

let pass = 0, fail = 0;
const check = (name, ok, detail = '') => { console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${detail === '' ? '' : ' — ' + (typeof detail === 'string' ? detail : JSON.stringify(detail))}`); ok ? pass++ : fail++; };
const P = '#CustomMetadataIntrosPage';
const sleep = ms => new Promise(r => setTimeout(r, ms));
const until = async (probe, ms = 60000) => { const end = Date.now() + ms; let v; while (Date.now() < end) { v = await probe().catch(() => false); if (v) return v; await sleep(250); } return v; };

// ---- REST helpers (set up and verification)
const client = 'MediaBrowser Client="ui-test", Device="intro-ui", DeviceId="cm-intro-ui", Version="1.0"';
const login = await (await fetch(`${J}/Users/AuthenticateByName`, { method: 'POST', headers: { Authorization: client, 'Content-Type': 'application/json' }, body: JSON.stringify({ Username: user, Pw: password }) })).json();
const rest = async (method, url, body) => {
  const r = await fetch(J + url, { method, headers: { Authorization: `MediaBrowser Token="${login.AccessToken}"`, ...(body ? { 'Content-Type': 'application/json' } : {}) }, body: body ? JSON.stringify(body) : undefined });
  const t = await r.text(); try { return t ? JSON.parse(t) : null; } catch { return t; }
};
const testEpisodes = async () => (await rest('GET', '/Items?IncludeItemTypes=Episode&Recursive=true&Fields=Path')).Items.filter(i => (i.Path || '').includes('/series/Intro Test') && i.RunTimeTicks);
const intros = async () => (await rest('GET', '/CustomMetadata/Intros')).Intros;
const removeClips = async () => { for (const c of await intros()) await rest('DELETE', `/CustomMetadata/Intros/${c.Id}`); };
const idle = () => until(async () => { const s = await rest('GET', '/CustomMetadata/Intros/Status'); return !s.Running && !s.Queued; }, 120000);
const segments = async id => (await rest('GET', `/MediaSegments/${id}?includeSegmentTypes=Intro`)).Items.map(s => [s.StartTicks / 1e7, s.EndTicks / 1e7]);

console.log('Test videos…');
await removeClips();
makeMedia();
await rest('POST', '/Library/Refresh');
const episodes = await until(async () => { const e = await testEpisodes(); return e.length === 7 && e; }, 240000);
if (!episodes) { console.error('the test series did not appear'); process.exit(1); }
await until(async () => (await rest('GET', '/ScheduledTasks')).every(t => t.State === 'Idle'), 240000);
const byName = n => episodes.find(e => e.Path.endsWith(`/Intro Test ${n}.mkv`));
const e1 = byName('S01E01'), e2 = byName('S01E02'), e4 = byName('S01E04');

const browser = await chromium.launch({ channel: 'chrome', args: ['--autoplay-policy=no-user-gesture-required', '--mute-audio'] });
const pageErrors = [];
try {
  const context = await browser.newContext({ viewport: { width: 1440, height: 1000 } });
  const page = await context.newPage();
  // "CancelledError" comes from jellyfin-web's own requests dropped when a page is left
  page.on('pageerror', e => { if (e.message !== 'CancelledError') pageErrors.push(`${e.message} ${(e.stack || '').split('\n')[1] || ''}`); else console.log('ignored:', (e.stack || e.message).split('\n').slice(0, 3).join(' | ')); });
  const shot = async (name, full = false) => { const f = path.join(outDir, `${name}.png`); await page.screenshot({ path: f, fullPage: full }); console.log('📸', f); };
  const $ = s => page.locator(`${P} ${s}`);
  const text = async s => ((await $(s).first().textContent()) || '').replace(/\s+/g, ' ').trim();
  const video = (scope, fn) => $(`${scope} video`).first().evaluate(fn);

  await page.goto(`${J}/web/#/login`);
  await page.fill('#txtManualName', user);
  await page.fill('#txtManualPassword', password);
  await page.click('.manualLoginForm button[type=submit]');
  await page.waitForFunction(() => !location.hash.includes('login'));

  console.log('Overview');
  await page.goto(`${J}/web/#/configurationpage?name=CustomMetadataIntros`);
  await $('.in-empty .in-btn').waitFor({ timeout: 30000 });
  check('empty state says what to do', (await text('.in-empty')).includes('Aucune intro pour le moment'));
  check('two tabs, empty', (await text('[data-tab="intros"]')) === 'Intros 0' && (await text('[data-tab="series"]')) === 'Séries 0');
  check('the Intros tab is current', (await text('.cmn-tab[aria-current="page"]')).startsWith('Intros'));
  await shot('01-empty-1440');

  console.log('Add a clip by cutting an episode');
  await $('.in-head [data-add]').click();
  await $('#inSearch').fill('Intro T');
  await $('[data-series][data-name="Intro Test"]').click();
  await $('#inEpisode option', ).first().waitFor({ state: 'attached' });
  check('the name is suggested from the series', (await $('#inName').inputValue()) === 'Intro de Intro Test');
  await $('#inName').fill('Opening Test');
  await until(async () => (await $('#inEpisode option').count()) === 5);
  check('every episode with a file is offered', (await $('#inEpisode option').count()) === 5);
  check('scope: the whole series by default', (await $('#inScope option:checked').textContent()) === 'Toute la série');
  check('save is not possible yet', await $('[data-save]').isDisabled());
  await $('#inEpisode').selectOption(e2.Id.replace(/-/g, ''));
  const ready = scope => until(async () => (await $(`${scope} input[type=range]`).isEnabled()) && (await video(scope, v => v.readyState >= 2)));
  check('the player reads the episode directly', await ready('[data-pane="cut"]') && (await video('[data-pane="cut"]', v => v.src.includes('static=true'))));
  const step = async (label, times) => { for (let i = 0; i < times; i++) await $(`[data-pane="cut"] .in-controls button:text-is("${label}")`).click(); };
  const position = () => video('[data-pane="cut"]', v => v.currentTime);
  await step('+10 s', 3); await step('+1 s', 7); await step('image ›', 8);
  await sleep(400);
  check('the step buttons move to 37.32 s', Math.abs((await position()) - 37.32) < 0.05, String(await position()));
  await $('[data-here="Start"]').click();
  await step('+1 s', 2);
  await sleep(200);
  await $('[data-here="End"]').click();
  check('2 s: refused with the reason', (await text('[data-length]')).includes('il faut entre 3 et 180 secondes') && await $('[data-save]').isDisabled(), await text('[data-length]'));
  await step('+1 s', 1);
  await sleep(200);
  await $('[data-here="End"]').click();
  check('3 s: accepted', (await text('[data-length]')) === 'Extrait de 3 s' && await $('[data-save]').isEnabled(), await text('[data-length]'));
  await step('+10 s', 2); await step('+1 s', 1);
  await sleep(400);
  await $('[data-here="End"]').click();
  check('24 s: accepted', (await text('[data-length]')) === 'Extrait de 24 s' && await $('[data-save]').isEnabled(), await text('[data-length]'));
  check('fields filled with the player position', (await $('#inStart').inputValue()) === '0:37,32' && (await $('#inEnd').inputValue()) === '1:01,32', [await $('#inStart').inputValue(), await $('#inEnd').inputValue()]);
  await $('[data-range]').click();
  await sleep(1500);
  check('"Écouter l\'extrait" plays from the start of the clip', await video('[data-pane="cut"]', v => !v.paused && v.currentTime > 37.5 && v.currentTime < 41), String(await position()));
  await $('.in-controls [data-p="toggle"]').first().click();
  await shot('02-add-cut-1440', true);

  await $('[data-save]').click();
  await $('[data-rows] .in-item').first().waitFor({ timeout: 60000 });
  check('the detail of the intro opens, under its name', !!(await until(async () => (await text('.in-head h2')) === 'Opening Test')), await text('.in-head h2'));
  const row = id => $(`[data-episode="${id.replace(/-/g, '')}"] .in-row`).first();
  const rowText = async id => ((await row(id).textContent()) || '').replace(/\s+/g, ' ');
  const analysed = await until(async () => (await $('[data-rows] .in-state:has-text("En attente")').count()) === 0 && (await $('#inLive').textContent()) === '', 120000);
  check('the analysis finishes by itself on the page', !!analysed);
  check('E01 found at 0:00', (await rowText(e1.Id)).includes('Trouvée') && /0:00,0\d → 0:2(3,9|4,0)\d/.test(await rowText(e1.Id)), await rowText(e1.Id));
  check('E02 found at 0:37', /0:37,[23]\d → 1:01,[23]\d/.test(await rowText(e2.Id)), await rowText(e2.Id));
  check('E04 (AC-3) found at 0:20', /0:(19,9|20,0)\d → 0:4(3,9|4,0)\d/.test(await rowText(e4.Id)), await rowText(e4.Id));
  check('one absent episode', (await $('[data-rows] .in-state:has-text("Absente")').count()) >= 1);
  check('the reference clip plays (ApiKey accepted)', !!(await until(async () => video('[data-clipbox]', v => v.readyState >= 1 && Math.abs(v.duration - 24) < 0.2), 20000)));
  check('the tab counts the intro', !!(await until(async () => (await text('[data-cmn-count="intros"]')) === '1', 10000)));
  check('one series: its block is open', (await $('[data-toggle]').count()) === 1 && (await $('[data-toggle]').getAttribute('aria-expanded')) === 'true');
  await shot('03-detail-1440', true);

  console.log('Look at and correct an episode');
  await row(e2.Id).locator('[data-act="view"]').click();
  check('"Voir" plays from three seconds before the intro', !!(await until(async () => video('.in-panel', v => !v.paused && v.currentTime > 34 && v.currentTime < 40), 20000)));
  await shot('04-view-1440');
  await $('.in-panel [data-close]').click();
  await row(e1.Id).locator('[data-act="edit"]').click();
  await ready('.in-panel');
  check('"Corriger" starts with the times found', (await $('.in-panel #inStart').inputValue()) === '0:00,00');
  await $('.in-panel #inEnd').fill('0:00');
  check('end before start: cannot be saved', await $('.in-panel [data-store]').isDisabled());
  await $('.in-panel #inStart').fill('0:01');
  await $('.in-panel #inEnd').fill('20,5');
  await $('.in-panel [data-store]').click();
  check('typed times saved and shown as typed', !!(await until(async () => (await rowText(e1.Id)).includes('Corrigée'))) && (await rowText(e1.Id)).includes('0:01,00 → 0:20,50'), await rowText(e1.Id));
  check('Jellyfin has the typed segment', JSON.stringify(await segments(e1.Id)) === '[[1,20.5]]', await segments(e1.Id));
  await row(e1.Id).locator('[data-act="reset"]').click();
  check('"Rétablir" goes back to the detection', !!(await until(async () => (await rowText(e1.Id)).includes('Trouvée'))));
  await row(e1.Id).locator('[data-act="ignore"]').click();
  check('"Ignorer" removes the segment', !!(await until(async () => (await rowText(e1.Id)).includes('Ignorée'))) && (await segments(e1.Id)).length === 0);
  await $('[data-filter="ignored"]').click();
  check('filter: only the ignored episode', (await $('[data-rows] .in-item').count()) === 1);
  await $('[data-filter=""]').click();

  console.log('A file the browser cannot play');
  await row(e4.Id).locator('[data-act="view"]').click();
  const converted = await until(async () => video('.in-panel', v => v.src.includes('stream.mp4') && !v.paused && v.currentTime > 0.5 && v.videoWidth > 0), 60000);
  check('AC-3 sound: the server converts, and it plays', !!converted, await video('.in-panel', v => ({ time: v.currentTime, ready: v.readyState, error: v.error && v.error.message })));
  check('the page says why seeking takes an instant', (await text('.in-panel [data-p="note"]')).includes('Lecture convertie'));
  const shownTime = await text('.in-panel .in-time');
  check('the time shown is the episode\'s (about 0:17 to 0:30)', /^0:(1[7-9]|2\d),/.test(shownTime), shownTime);
  await $('.in-panel .in-controls button:text-is("+10 s")').click();
  await $('.in-panel .in-controls button:text-is("+10 s")').click();
  check('a jump restarts the conversion at the right place', !!(await until(async () => /^0:(3[6-9]|4\d|50),/.test(await text('.in-panel .in-time')), 30000)), await text('.in-panel .in-time'));
  await $('.in-panel [data-close]').click();
  check('closing removes the player', (await $('.in-panel video').count()) === 0);

  console.log('Rename');
  await $('[data-rename]').click();
  await $('[data-rename-field]').fill('Opening A');
  await $('[data-rename-field]').press('Enter');
  check('renamed', !!(await until(async () => (await text('.in-head h2')) === 'Opening A')) && (await intros())[0].Name === 'Opening A');

  console.log('A studio logo, then the series that use it');
  await $('[data-back]').click();
  await $('.in-card').first().waitFor();
  await $('.in-head [data-add]').click();
  await $('[data-series][data-name="Intro Test Bis"]').click();
  await ready('[data-pane="cut"]');
  await $('#inName').fill('Studio Test');
  await $('#inStart').fill('0');
  await $('#inEnd').fill('4');
  await $('[data-save]').click();
  check('the logo opens with its first series', !!(await until(async () => (await text('.in-head h2')) === 'Studio Test' && (await text('[data-rows]')).includes('0:00,0'), 60000)), await text('[data-rows]'));
  await $('[data-choose-series]').first().click();
  await $('[data-chosen-list]').waitFor();
  check('the picker lists the series already chosen, ticked', (await text('[data-chosen-list]')) === 'Intro Test Bis' && await $('[data-chosen-list] input').isChecked());
  await $('[data-auto]').click();
  check('automatic search ends with its result', !!(await until(async () => (await text('[data-searching]')).startsWith('Recherche terminée'), 90000)), await text('[data-searching]'));
  check('it says where the logo was heard', (await text('[data-chosen-list]')).includes('trouvée dans 2 épisodes sur 2'), await text('[data-chosen-list]'));
  await $('#inAddSeries').fill('Intro Test');
  await $('[data-pickseries][data-name="Intro Test"]').click();
  check('a series added by hand is ticked', (await $('[data-chosen-list] input:checked').count()) === 2, await text('[data-chosen-list]'));
  await shot('05-picker-1440', true);
  await $('[data-apply]').click();
  check('two series after applying', !!(await until(async () => (await $('[data-toggle]').count()) === 2, 60000)));
  await idle();
  await sleep(2500);
  check('several series: blocks closed', (await $('[data-toggle][aria-expanded="false"]').count()) >= 1);
  const bisBlock = $('.in-group', ).filter({ hasText: 'Intro Test Bis' });
  if ((await bisBlock.locator('[data-toggle]').getAttribute('aria-expanded')) !== 'true') await bisBlock.locator('[data-toggle]').click();
  check('a block opens on its rows', !!(await until(async () => /0:12,0\d → 0:16,0\d|0:11,9\d → 0:1(5,9|6,0)\d/.test(await bisBlock.textContent()))), await bisBlock.textContent());
  await shot('06-logo-1440', true);
  await $('[data-choose-series]').first().click();
  await $('[data-chosen-list] label', ).filter({ hasText: /^\s*Intro Test\s*$/ }).locator('input').uncheck();
  await $('[data-apply]').click();
  await $('.cmd-box').waitFor();
  check('removing a series asks first', (await text('.cmd-box')).includes('Retirer des séries'));
  await $('.cmd-box [data-cmd="ok"]').click();
  check('one series left', !!(await until(async () => (await $('[data-toggle]').count()) === 1)));

  console.log('Series tab: reuse, season clip from a file, removal');
  await $('[data-back]').click();
  await $('.in-card').nth(1).waitFor();
  check('two intro cards', (await $('.in-card').count()) === 2 && (await text('[data-tab="intros"]')) === 'Intros 2');
  await shot('07-intros-1440');
  await $('[data-tab="series"]').click();
  check('series tab: one card per series', (await $('.in-card').count()) === 2, await text('#inContent'));
  await shot('08-series-1440');
  await $('[data-open-series]').filter({ hasText: /Intro Test(?! Bis)/ }).first().click();
  await $('[data-seriesbox]').waitFor();
  check('series detail: its intro', (await text('[data-seriesbox]')).includes('Opening A'));
  await $('[data-reuse]').selectOption({ label: await $('[data-reuse] option').nth(1).textContent() });
  await $('[data-reuse-add]').click();
  const used = async () => (await $('.in-used-intro').allTextContents()).join(' | ');
  check('the logo is reused here', !!(await until(async () => (await used()).includes('Studio Test'))), await used());
  await idle();
  check('one row per episode and intro', !!(await until(async () => (await $('[data-rows] .in-item').count()) === 10)), String(await $('[data-rows] .in-item').count()));
  check('rows name their intro', (await text('[data-rows]')).includes('Studio Test') && (await text('[data-rows]')).includes('Opening A'));
  await $('[data-new-here]').click();
  await until(async () => (await $('#inScope option').count()) === 3);
  check('"nouvelle intro" starts from this series', (await text('[data-chosen]')) === 'Intro Test');
  const season2 = await $('#inScope option', ).nth(2).getAttribute('value');
  await $('#inScope').selectOption(season2);
  await $('#inName').fill('Saison 2 Test');
  await $('[data-mode="file"]').click();
  await $('#inFile').setInputFiles({ name: 'faux.mp4', mimeType: 'video/mp4', buffer: Buffer.from('not a video '.repeat(20)) });
  await $('[data-save]').click();
  check('a wrong file: the server\'s sentence is shown', !!(await until(async () => (await text('.in-add [data-error]')).includes('Format non reconnu'))), await text('.in-add [data-error]'));
  await $('#inFile').setInputFiles(path.join(media, '..', 'intro-clip-b.mkv'));
  await $('[data-save]').click();
  check('the season intro opens and is found', !!(await until(async () => (await text('.in-head h2')) === 'Saison 2 Test' && /0:(14,9|15,0)\d → 0:3(4,9|5,0)\d/.test(await text('[data-rows]')), 60000)), await text('[data-rows]'));
  await $('[data-replace]').click();
  check('"Remplacer" starts from the same season', !!(await until(async () => (await $('#inScope').inputValue()) === season2 && (await $('#inName').count()) === 0)));
  await $('[data-cancel]').click();
  await $('[data-back]').click();
  await $('[data-tab="series"]').click();
  await $('[data-open-series]').filter({ hasText: /Intro Test(?! Bis)/ }).first().click();
  await $('[data-seriesbox]').waitFor();
  await shot('09-series-detail-1440', true);
  await $('.in-used-intro', ).filter({ hasText: 'Studio Test' }).locator('[data-leave]').click();
  await $('.cmd-box [data-cmd="ok"]').click();
  check('the logo leaves the series', !!(await until(async () => !(await used()).includes('Studio Test'))), await used());
  await $('[data-back]').click();
  check('back to the series tab', !!(await until(async () => (await $('[data-tab="series"]').getAttribute('aria-selected')) === 'true')));

  console.log('Other widths');
  for (const [width, height] of [[1920, 1080], [412, 900]]) {
    await page.setViewportSize({ width, height });
    await sleep(600);
    const overflow = async label => {
      const o = await page.evaluate(sel => { const w = document.querySelector(sel + ' .in-wrap'); return [w.scrollWidth - w.clientWidth, document.documentElement.scrollWidth - innerWidth]; }, P);
      check(`${width}px ${label}: nothing overflows sideways`, o[0] <= 0 && o[1] <= 0, o);
    };
    await $('[data-tab="intros"]').click();
    await $('.in-card').first().waitFor();
    await shot(`10-intros-${width}`);
    await $('.in-card').filter({ hasText: 'Opening A' }).click();
    await $('[data-rows] .in-item').first().waitFor();
    await sleep(800);
    await shot(`11-detail-${width}`, width === 412);
    await overflow('intro');
    await row(e2.Id).locator('[data-act="edit"]').click();
    await ready('.in-panel');
    await sleep(500);
    await $('.in-panel').scrollIntoViewIfNeeded();
    await shot(`12-editor-${width}`);
    await $('.in-panel [data-close]').click();
    await $('[data-choose-series]').first().click();
    await $('[data-chosen-list]').waitFor();
    await shot(`13-picker-${width}`, true);
    await overflow('picker');
    await $('[data-pickbox] [data-cancel]').click();
    await $('[data-back]').click();
    await $('[data-tab="series"]').click();
    await $('[data-open-series]').filter({ hasText: /Intro Test(?! Bis)/ }).first().click();
    await $('[data-rows] .in-item').first().waitFor();
    await sleep(500);
    await shot(`14-series-detail-${width}`, true);
    await overflow('series');
    await $('[data-new-here]').click();
    await ready('[data-pane="cut"]');
    await sleep(500);
    await shot(`15-add-${width}`, true);
    await overflow('new intro');
    await $('[data-cancel]').click();
    await $('[data-back]').click();
    await $('.in-card').first().waitFor();
  }
  await page.setViewportSize({ width: 1440, height: 1000 });

  console.log('Delete');
  await $('[data-tab="intros"]').click();
  await $('.in-card').filter({ hasText: 'Saison 2 Test' }).click();
  await $('[data-delete]').click();
  await $('.cmd-box').waitFor();
  await shot('16-confirm-1440');
  await $('.cmd-box [data-cmd="cancel"]').click();
  check('cancel keeps the intro', (await intros()).length === 3);
  await $('[data-delete]').click();
  await $('.cmd-box [data-cmd="ok"]').click();
  await $('.in-card').first().waitFor();
  check('delete removes it', !!(await until(async () => (await $('.in-card').count()) === 2)) && (await intros()).length === 2);

  console.log('Leaving the page');
  await $('.in-head [data-add]').click();
  await $('[data-series][data-name="Intro Test"]').click();
  await ready('[data-pane="cut"]');
  await page.click(`${P} .cmn-tab:has-text("Diagnostic")`);
  await page.waitForSelector('#CustomMetadataDiagnosticPage .cmn-nav', { state: 'visible' });
  check('the player is gone once the page is left', (await page.locator(`${P} video`).count()) === 0);
  check('no script error on the pages', pageErrors.length === 0, pageErrors);
} finally {
  await browser.close();
  console.log('Cleaning up…');
  await removeClips();
  await idle();
  makeMedia('--remove');
  await rest('POST', '/Library/Refresh');
}
console.log(`\n${pass} passed, ${fail} failed`);
process.exit(fail ? 1 : 0);
