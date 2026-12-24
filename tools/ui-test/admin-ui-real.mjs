// The administration screens as a whole, in the REAL jellyfin-web: « À faire », the source list (one block per source, folded
// beyond five), the settings by section, the people gallery, the save bars, and the phone layouts.
// The answers of the server are replaced in the browser (page.route), so nothing is written: it can run beside another script.
// Usage: node admin-ui-real.mjs <base_url> <out_dir> [todo|sources|settings|people]…   (default: all, side by side)
import { createRequire } from 'node:module';
import fs from 'node:fs';
import path from 'node:path';

const require = createRequire(import.meta.url);
const { chromium } = require('playwright');
const { AxeBuilder } = require('@axe-core/playwright');

const [J, outDir, ...asked] = process.argv.slice(2);
if (!J || !outDir) { console.error('usage: node admin-ui-real.mjs <base_url> <out_dir> [todo|sources|settings|people]'); process.exit(2); }
fs.mkdirSync(outDir, { recursive: true });

let pass = 0, fail = 0;
const check = (name, ok, detail = '') => { console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${detail !== '' ? ' — ' + detail : ''}`); ok ? pass++ : fail++; };
const C = '#CustomMetadataConfigPage ', T = '#CustomMetadataTodoPage ', P = '#CustomMetadataPeoplePage ';
const CONFIG = 'Custom Metadata Provider';
const ago = minutes => new Date(Date.now() - minutes * 60000).toISOString();

// ---- made-up data
const source = (Name, Prefix, SourceType, more = {}) => ({ Name, Prefix, SourceType, Enabled: true, BaseUrl: SourceType === 'Local' ? '' : `https://${Prefix}.example.com`,
  LocalDataId: SourceType === 'Local' ? 'ld' + Prefix : '', ContentVideo: true, VideoFieldMappings: {}, SourceFieldMappings: {}, SeriesFieldMappings: {}, CustomHeaders: [], ...more });
const travel = [source('Vidéos voyage', 'vv', 'Api', { EpisodeListEndpoint: '/list/{id}' }), source('Vidéos voyage', 'vv', 'Local'), source('Vidéos voyage', 'vv', 'People')];
const few = [...travel, source('Conférences', 'cf', 'Dump'), source('Tutoriels', 'tu', 'Api', { Enabled: false })];
const many = [...few, ...['Concerts', 'Documentaires', 'Musée virtuel', 'Reportages', 'Web-séries'].map((n, i) => source(n, 'x' + i, 'Api'))];
const health = [{ Prefix: 'vv', SourceType: 'Api', BaseUrl: 'https://vv.example.com', FailuresInARow: 0, LastDurationMs: 120, LastSuccess: ago(12) },
  { Prefix: 'cf', SourceType: 'Dump', BaseUrl: 'https://cf.example.com', FailuresInARow: 6, LastError: 'délai dépassé', LastSuccess: ago(4000) }];
const withConfig = change => [/Plugins\/[^/]+\/Configuration$/i, async (request, route) => {
  if (request.method() !== 'GET') { return {}; }
  return change(await (await route.fetch()).json());
}];
const people = [
  { Id: 'a1', Name: 'Camille Durand', Photo: '', Bio: 'Comédienne.', Links: [{ Prefix: 'pe', ExternalId: 'p1' }] },
  { Id: 'a2', Name: 'Émile Lefèvre', Photo: 'data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7', Bio: '', Links: [] },
  { Id: 'a4', Name: 'Zoé Lambert', Photo: '', Bio: '', Links: [{ Prefix: 'pe', ExternalId: 'zoe-lambert-comedienne' }],
    Networks: [{ NetworkId: 'instagram', Value: 'https://www.instagram.com/zoe.lambert.officiel' }, { NetworkId: 'facebook', Value: 'https://www.facebook.com/profile.php?id=100012345678901' }] },
  { Id: 'a3', Name: 'camille  durand', Photo: '', Bio: '', Links: [] },
  ...Array.from({ length: 40 }, (_, i) => ({ Id: 'z' + i, Name: 'Personne ' + (i + 1), Photo: '', Bio: '', Links: [] }))];

// ---- browser
const browser = await chromium.launch({ channel: 'chrome' });
const session = await (async () => {   // one login for every page
  const context = await browser.newContext(); const page = await context.newPage();
  await page.goto(`${J}/web/#/login`);
  await page.fill('#txtManualName', 'admin'); await page.fill('#txtManualPassword', 'admin');
  await page.click('.manualLoginForm button[type=submit]');
  await page.waitForFunction(() => !location.hash.includes('login'));
  const state = await context.storageState(); await context.close(); return state;
})();
async function open(name, width, mocks = []) {
  const phone = width < 700;
  const context = await browser.newContext({ storageState: session, viewport: { width, height: phone ? 900 : 950 }, isMobile: phone, hasTouch: phone, locale: 'fr-FR' });
  const page = await context.newPage(); page.setDefaultTimeout(20000);
  page.on('pageerror', e => { if (!/scrollHandler/.test(e.message)) { check('no script error', false, `${name} ${width}: ${e.message}`); } });   // scrollHandler: jellyfin-web's own
  for (const [url, answer] of mocks) {
    await page.route(url, async route => {
      const body = typeof answer === 'function' ? await answer(route.request(), route) : answer;
      await route.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
    });
  }
  await page.goto(`${J}/web/#/configurationpage?name=${encodeURIComponent(name)}`);
  return page;
}
const shot = (page, name) => page.screenshot({ path: path.join(outDir, name + '.png') });
const noOverflow = async (page, what) => { const extra = await page.evaluate(() => document.documentElement.scrollWidth - innerWidth); check(`${what}: no sideways scroll`, extra <= 0, extra); };
const axe = async (page, root, what) => { const { violations } = await new AxeBuilder({ page }).include(root.trim()).withTags(['wcag2a', 'wcag2aa']).analyze(); check(`${what}: axe`, !violations.length, violations.map(v => `${v.id} ${v.nodes[0].target}`).join()); };
const texts = (page, selector) => page.locator(selector).evaluateAll(els => els.filter(e => e.offsetParent).map(e => e.textContent.trim()));

const parts = {
  async todo() {
    const lines = [{ Kind: 'sourceDown', Level: 'alert', Count: 6, Names: ['Conférences'], Prefix: 'cf', SourceType: 'Dump', Error: 'délai dépassé', Since: ago(1500) },
      { Kind: 'missing', Level: 'warn', Count: 12, Names: ['Les Aventuriers'] }];
    const mocks = [withConfig(c => ({ ...c, Sources: few })), [/Sources\/Health/, health],
      [/CustomMetadata\/Local\/ld/, { Version: 1, Series: [] }], [/CustomMetadata\/Todo/, { CheckedAt: ago(3), MissingAnalyzedAt: ago(10), RefreshedAt: ago(700), BackupAt: ago(60 * 24 * 45), Lines: lines }]];
    const page = await open('CustomMetadataTodo', 1440, mocks);
    await page.waitForSelector(T + '.td-line');
    check('to do: one line per thing to look at, the alert first', (await page.locator(T + '.td-line').evaluateAll(els => els.map(e => e.dataset.kind + ':' + e.dataset.level).join())) === 'sourceDown:alert,missing:warn');
    check('to do: a line says what and where', (await texts(page, T + '.td-line')).every((t, i) => t.includes(lines[i].Names[0])));
    await axe(page, T, 'to do'); await noOverflow(page, 'to do'); await shot(page, 'A1-todo-1440');
    await page.click(T + '[data-kind="sourceDown"] button');
    await page.waitForSelector(C + '#editorView', { state: 'visible' });
    check('to do: « Tester la source » opens that very connector', await page.inputValue(C + '#srcPrefix') === 'cf' && await page.getAttribute(C + '#editorView', 'data-source-type') === 'dump');
    await page.goBack(); await page.waitForSelector(T + '#tdBackup', { state: 'visible' });
    await page.click(T + '#tdBackup');
    await page.waitForSelector(C + '#btnBackup', { state: 'visible' });
    check('to do: the old backup leads to the backup section', (await texts(page, C + '[data-set-section]')).length === 1);
    await page.context().close();

    const quiet = await open('CustomMetadataTodo', 412, [mocks[0], mocks[1], [/CustomMetadata\/Todo/, { CheckedAt: ago(1), Lines: [] }]]);
    await quiet.waitForSelector(T + '.td-fine');
    check('to do: nothing to do is said, no empty list', await quiet.locator(T + '.td-line').count() === 0);
    await noOverflow(quiet, 'to do, phone'); await shot(quiet, 'A2-todo-fine-412');
    await quiet.context().close();
  },

  async sources() {
    const mocks = list => [withConfig(c => ({ ...c, Sources: list })), [/Sources\/Health/, health], [/CustomMetadata\/Local\/ld/, { Version: 1, Series: [] }], [/Library\/VirtualFolders/, []]];
    let page = await open(CONFIG, 1440, mocks(few));
    await page.waitForSelector(C + '[data-source-key]');
    check('sources: one block per source, its connectors inside', await page.locator(C + '[data-source-key]').count() === 3 && await page.locator(C + '[data-source-key="vv"] .cm-con').count() === 3);
    check('sources: up to five, everything is open and there is no search', await page.locator(C + '[data-source-open]').count() === 0 && !(await page.isVisible(C + '#sourceFind')));
    check('sources: a source switched off has no refresh row', await page.locator(C + '[data-source-key="tu"] [data-refresh]').count() === 0 && await page.locator(C + '[data-source-key="vv"] [data-refresh]').count() === 1);
    await page.click(C + '[data-source-add="vv"]').catch(() => {});
    const offered = await page.locator(C + '[data-source-key="vv"] [data-add-kind]').evaluateAll(els => els.map(e => e.dataset.addKind).join());
    check('sources: a full source offers nothing, an API never offers a dump', offered === '', offered);
    await page.click(C + '[data-source-add="cf"]');
    check('sources: a dump offers local and people', (await page.locator(C + '[data-source-key="cf"] [data-add-kind]').evaluateAll(els => els.map(e => e.dataset.addKind).join())) === 'local,people');
    await axe(page, C, 'sources'); await shot(page, 'B1-sources-1440');
    await page.click(C + '[data-source-key="cf"] [data-add-kind="people"]');
    await page.waitForSelector(C + '#editorView', { state: 'visible' });
    check('sources: a new connector starts with the name and the prefix of its source', await page.inputValue(C + '#srcName') === 'Conférences' && await page.inputValue(C + '#srcPrefix') === 'cf' && await page.getAttribute(C + '#editorView', 'data-source-type') === 'people');
    await page.context().close();

    page = await open(CONFIG, 1440, mocks(many));
    await page.waitForSelector(C + '[data-source-open]');
    const shown = async () => (await page.locator(C + '[data-source-key]').evaluateAll(els => els.filter(e => e.offsetParent).map(e => e.dataset.sourceKey))).join();
    check('many sources: one closed line each, with a search', await page.locator(C + '[data-source-key]').count() === 8 && await page.locator(C + '.cm-con').count() === 0 && await page.isVisible(C + '#sourceSearch'));
    await shot(page, 'B2-sources-many-1440');
    await page.click(C + '[data-source-open="vv"]');
    check('many sources: a click opens one', await page.locator(C + '.cm-con').count() === 3 && await page.getAttribute(C + '[data-source-open="vv"]', 'aria-expanded') === 'true');
    await page.click(C + '[data-source-open="cf"]');
    check('many sources: opening another closes the first', await page.getAttribute(C + '[data-source-open="vv"]', 'aria-expanded') === 'false' && await page.locator(C + '.cm-con').count() === 1);
    await page.click(C + '[data-source-filter="bad"]');
    check('many sources: « À vérifier » keeps the one that fails', await shown() === 'cf', await shown());
    await page.click(C + '[data-source-filter="off"]');
    check('many sources: the switched-off ones', await shown() === 'tu', await shown());
    await page.click(C + '[data-source-filter="all"]'); await page.fill(C + '#sourceSearch', 'musee');
    check('many sources: search without accents', await shown() === 'x2', await shown());
    await page.fill(C + '#sourceSearch', 'zzz');
    check('many sources: no result is said', await shown() === '' && /[Aa]ucune/.test(await page.textContent(C + '#sourcesList')));
    await page.fill(C + '#sourceSearch', '');
    await page.click(C + '#btnAddSource'); await page.fill(C + '#newSourceName', 'Autre'); await page.fill(C + '#newSourcePrefix', 'VV');
    check('new source: a prefix already used is told, with its source', (await page.textContent(C + '#newSourceHint')).includes('Vidéos voyage'));
    await page.context().close();

    page = await open(CONFIG, 412, mocks(many));
    await page.waitForSelector(C + '[data-source-open]'); await page.click(C + '[data-source-open="vv"]');
    await noOverflow(page, 'sources, phone'); await page.locator(C + '[data-source-open="vv"]').scrollIntoViewIfNeeded(); await shot(page, 'B3-sources-412');
    await page.locator(C + '[data-source-key="vv"] .cm-con button.raised').first().click();
    await page.waitForSelector(C + '#editorView', { state: 'visible' });
    await page.fill(C + '#srcName', 'Vidéos de voyage'); await noOverflow(page, 'source editor, phone');
    const buttons = await page.locator(C + '#editorView .cm-savebar button').evaluateAll(els => els.filter(e => e.offsetParent).map(e => Math.round(e.getBoundingClientRect().height)));
    check('source editor, phone: the buttons keep one line each', buttons.length >= 2 && buttons.every(height => height <= 48), buttons.join());
    await shot(page, 'B4-editor-412');
    await page.context().close();
  },

  async settings() {
    let stored = null;
    const mocks = [[/Plugins\/[^/]+\/Configuration$/i, async (request, route) => {
      if (request.method() !== 'GET') { stored = request.postDataJSON(); return {}; }
      return stored || { ...await (await route.fetch()).json(), EnableMetadata: true, EnableCache: true, NotificationType: '' };
    }], [/Library\/VirtualFolders/, []]];
    let page = await open(CONFIG, 1440, mocks);
    await page.waitForSelector(C + '#tabSettings'); await page.click(C + '#tabSettings');
    const sections = await page.locator(C + '[data-set-go]').evaluateAll(els => els.map(e => e.dataset.setGo));
    check('settings: one section at a time, in a menu', sections.join() === 'meta,missing,theme,notify,cache,backup,legacy' && await page.locator(C + '[data-set-section]:visible').count() === 1, sections.join());
    for (const name of sections) {
      await page.click(`${C}[data-set-go="${name}"]`);
      check(`settings « ${name} »: shown, current in the menu, nothing to save`, await page.isVisible(`${C}[data-set-section="${name}"]`) && await page.getAttribute(`${C}[data-set-go="${name}"]`, 'aria-current') === 'page' && !(await page.isVisible(C + '#settingsSaveBar')));
      await axe(page, C, `settings « ${name} »`);
      if (name === 'meta' || name === 'notify') { await shot(page, `C1-settings-${name}-1440`); }
    }
    await page.click(C + '[data-set-go="cache"]');
    await page.fill(C + '#txtCacheTTL', '48');
    check('settings: a change shows the save bar', await page.isVisible(C + '#settingsSaveBar'));
    await page.click(C + '#btnUndoSettings');
    check('settings: « Annuler » puts the value back', await page.inputValue(C + '#txtCacheTTL') !== '48' && !(await page.isVisible(C + '#settingsSaveBar')));
    await page.click(C + '#chkEnableCache');
    check('settings: what depends on a switched-off setting is greyed', await page.isDisabled(C + '#txtCacheTTL'));
    await page.click(C + '#settingsSaveBar button[type=submit]');
    await page.waitForFunction(selector => /enregistrés$/.test(document.querySelector(selector).textContent), C + '#settingsDirtyText');
    check('settings: saved and said', stored && stored.EnableCache === false && await page.isVisible(C + '#settingsSaveBar'));
    await page.waitForSelector(C + '#settingsSaveBar', { state: 'hidden' });
    check('settings: the bar leaves by itself', true);
    await page.context().close();

    page = await open(CONFIG, 412, mocks);
    await page.waitForSelector(C + '#tabSettings'); await page.click(C + '#tabSettings');
    check('settings, phone: the list of sections first', await page.locator(C + '[data-set-go]:visible').count() === 7 && await page.locator(C + '[data-set-section]:visible').count() === 0);
    await shot(page, 'C2-settings-412');
    await page.click(C + '[data-set-go="notify"]');
    check('settings, phone: then the section alone', await page.locator(C + '[data-set-go]:visible').count() === 0 && await page.isVisible(C + '[data-set-section="notify"]'));
    await noOverflow(page, 'settings, phone'); await shot(page, 'C3-settings-notify-412');
    await page.locator(C + '[data-set-back]:visible').click();
    check('settings, phone: and back', await page.locator(C + '[data-set-go]:visible').count() === 7);
    await page.context().close();
  },

  async people() {
    let stored = { Version: 1, People: people };
    const mocks = [[/CustomMetadata\/People(\?|$)/, request => { if (request.method() === 'PUT') { stored = request.postDataJSON(); } return stored; }], [/CustomMetadata\/People\/EpisodeCast/, { Version: 1, Episodes: [] }]];
    let page = await open('CustomMetadataPeople', 1440, mocks);
    await page.waitForSelector(P + '.pp-item');
    const faces = await page.locator(P + '.pp-item .pp-avatar').evaluateAll(els => els.slice(0, 12).map(e => { const r = e.getBoundingClientRect(); return [Math.round(r.width) === Math.round(r.height), getComputedStyle(e).borderRadius]; }));
    check('people: a gallery of round faces', faces.length === 12 && faces.every(f => f[0] && f[1] === '50%'), JSON.stringify(faces[0]));
    const perRow = await page.locator(P + '.pp-item').evaluateAll(els => els.filter(e => e.offsetTop === els[0].offsetTop).length);
    check('people: several per row', perRow >= 4, perRow);
    check('people: no save bar while nothing changed', !(await page.isVisible(P + '#ppSave')));
    await page.click(P + '[data-people-filter="nophoto"]');
    check('people: « Sans photo »', await page.locator(P + '.pp-item', { hasText: 'Émile' }).count() === 0);
    await page.click(P + '[data-people-filter="dup"]');
    check('people: « En double » finds the same name written differently', await page.locator(P + '.pp-item').count() === 2, await page.locator(P + '.pp-item').count());
    await page.click(P + '[data-people-filter="all"]');
    await page.locator(P + '.pp-item', { hasText: 'Émile' }).click();
    check('people: the card opens beside the gallery', await page.inputValue(P + '#ppName') === 'Émile Lefèvre' && await page.isVisible(P + '.pp-item >> nth=0'));
    const tabs = await page.locator(P + '[data-ptab-btn]').evaluateAll(els => els.map(e => e.dataset.ptabBtn).join());
    check('people: the card in four tabs', tabs === 'info,images,links,sources', tabs);
    for (const tab of tabs.split(',')) { await page.click(`${P}[data-ptab-btn="${tab}"]`); await axe(page, P, `people « ${tab} »`); }
    await page.click(P + '[data-ptab-btn="info"]'); await shot(page, 'D1-people-1440');
    const half = await page.evaluate(P => document.querySelector(P + '#ppDetail').offsetWidth / document.querySelector(P + '#ppDir').offsetWidth, P);
    check('people: the card takes half of the screen', half > 0.48 && half < 0.52, half.toFixed(2));
    for (const width of [1280, 1440, 1920]) {
      await page.setViewportSize({ width, height: 950 });
      await page.locator(P + '.pp-item', { hasText: 'Zoé' }).click();
      for (const tab of ['links', 'sources']) {
        await page.click(`${P}[data-ptab-btn="${tab}"]`);
        const cut = await page.locator(`${P}[data-ppane="${tab}"] input[type="text"]`).evaluateAll(els => [els.length, ...els.filter(e => e.scrollWidth > e.clientWidth).map(e => `${e.clientWidth}/${e.scrollWidth}`)].join());
        check(`people, ${width}: addresses and identifiers are shown whole (${tab})`, cut === (tab === 'links' ? '2' : '1'), cut);
      }
      await noOverflow(page, `people, ${width}`);
    }
    await page.setViewportSize({ width: 1440, height: 950 }); await page.click(P + '[data-ptab-btn="info"]');
    await page.locator(P + '.pp-item', { hasText: 'Émile' }).click();
    await page.fill(P + '#ppName', 'Émile Lefebvre');
    check('people: a change shows the save bar', await page.isVisible(P + '#ppSave'));
    await page.click(P + '#ppSave'); await page.click(P + '[data-cmd="ok"]');   // two entries share a name: the page asks
    await page.waitForFunction(selector => document.querySelector(selector).textContent.includes('Enregistré'), P + '#ppDirty');
    check('people: saved and said', stored.People.some(p => p.Name === 'Émile Lefebvre'));
    await page.waitForSelector(P + '#ppSave', { state: 'hidden' });
    await page.click(P + '#ppAddOpen');
    check('people: « Ajouter une personne » opens its panel', await page.isVisible(P + '#ppAddId') && await page.getAttribute(P + '#ppAddOpen', 'aria-expanded') === 'true');
    await page.context().close();

    page = await open('CustomMetadataPeople', 412, mocks);
    await page.waitForSelector(P + '.pp-item'); await noOverflow(page, 'people, phone'); await shot(page, 'D2-people-412');
    await page.locator(P + '.pp-item', { hasText: 'Camille Durand' }).first().click();
    check('people, phone: the card takes the screen', await page.isVisible(P + '#ppName') && !(await page.isVisible(P + '.pp-item >> nth=0')));
    await noOverflow(page, 'person, phone'); await shot(page, 'D3-person-412');
    await page.click(P + '[data-people-back]'); await page.locator(P + '.pp-item', { hasText: 'Zoé' }).click(); await page.click(P + '[data-ptab-btn="links"]');
    const lines = await page.locator(P + '.pp-net-row input').evaluateAll(els => els.map(e => e.offsetWidth / e.closest('.pp-net-row').offsetWidth));
    check('person, phone: an address has the whole line', lines.length === 2 && lines.every(r => r > 0.99), lines.map(r => r.toFixed(2)).join());
    await noOverflow(page, 'networks, phone'); await shot(page, 'D4-networks-412');
    await page.context().close();
  }
};

try {
  const run = asked.length ? asked : Object.keys(parts);
  await Promise.all(run.map(name => parts[name]().catch(e => check(name + ': ran to the end', false, e.message.split('\n').slice(0, 3).join(' ')))));
} finally { await browser.close(); }
console.log(`\n${pass} PASS, ${fail} FAIL`);
process.exit(fail ? 1 : 0);
