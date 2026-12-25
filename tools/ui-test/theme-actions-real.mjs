// End-to-end test of what one can DO on the theme's own screens (theme/projection*.js), in the real jellyfin-web:
// - a library opened directly by its address: menu, right click, play, « Tout lire », long press, several items chosen;
// - what waits for the end of a selection (the next page), and what ends it (another filter);
// - « Vu » and « Favori » on a card, and a card that follows what is marked elsewhere;
// - a menu opened over a filtered list, which must keep its filters;
// - the filters « Favoris », « Statut » and « Classification », the favourites' own list, the sorts by length;
// - a list refreshed in place: the keyboard's focus, the cards that did not change, how many a series has left; its next
//   page while that refresh is on its way or refused; a series renamed since;
// - the other views of a photo library, and what a detail page says (missing, coming, end time, initials), also once
//   something changed after it was drawn: a mark, « back », somebody just given to it.
// Counts are compared with Jellyfin's own answers. Every value it changes is put back.
// Usage: node theme-actions-real.mjs <base_url> <out_dir>
// Needs the theme script setting on and theme-seed.mjs run once. The groups run side by side: about a minute and a half.
import { createRequire } from 'node:module';
import fs from 'node:fs';

const require = createRequire(import.meta.url);
const { chromium } = require('playwright');
const [J, out] = process.argv.slice(2).filter(a => !a.startsWith('--'));
const only = (process.argv.find(a => a.startsWith('--only=')) || '').slice(7).split(',').filter(Boolean);   // some groups, to work on them
if (!J || !out) { console.error('usage: node theme-actions-real.mjs <base_url> <out_dir>'); process.exit(2); }
fs.mkdirSync(out, { recursive: true });
const wait = ms => new Promise(r => setTimeout(r, ms));
let passed = 0, failed = 0;
const check = (name, ok, detail = '') => { ok ? passed++ : failed++; console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${detail === '' ? '' : ' — ' + String(detail).slice(0, 300)}`); };

const auth = await (await fetch(`${J}/Users/AuthenticateByName`, { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: 'MediaBrowser Client="t", Device="cli", DeviceId="theme-actions", Version="1"' }, body: JSON.stringify({ Username: 'admin', Pw: 'admin' }) })).json();
const U = auth.User.Id, S = auth.ServerId, H = { 'Content-Type': 'application/json', Authorization: `MediaBrowser Token="${auth.AccessToken}"` };
const get = url => fetch(J + url, { headers: H }).then(r => r.json());
const send = (method, url, body) => fetch(J + url, { method, headers: H, body: body === undefined ? undefined : JSON.stringify(body) }).then(r => { if (!r.ok) { throw new Error(`${method} ${url}: ${r.status}`); } return r; });
const items = async q => (await get(`/Items?${new URLSearchParams({ userId: U, Recursive: 'true', ExcludeLocationTypes: 'Virtual', Fields: 'Path', SortBy: 'SortName', ...q })}`)).Items;
const userData = async id => (await get(`/Items/${id}?userId=${U}`)).UserData;
const setSheet = async (id, more) => { const it = await get(`/Users/${U}/Items/${id}`); await send('POST', `/Items/${id}`, { ...it, ...more }); return Object.fromEntries(Object.keys(more).map(k => [k, it[k] ?? null])); };
const setFavourite = (id, on) => send(on ? 'POST' : 'DELETE', `/UserFavoriteItems/${id}?userId=${U}`);
const setSeen = (id, on) => send(on ? 'POST' : 'DELETE', `/UserPlayedItems/${id}?userId=${U}`);

const views = (await get(`/UserViews?userId=${U}`)).Items;
const tv = views.find(v => v.Name === 'Séries') || views.find(v => v.CollectionType === 'tvshows'), movies = views.find(v => v.CollectionType === 'movies'), photos = views.find(v => v.CollectionType === 'homevideos');
const series = await items({ ParentId: tv.Id, IncludeItemTypes: 'Series' }), films = await items({ ParentId: movies.Id, IncludeItemTypes: 'Movie' });
// the library with the most episodes: its list has several pages, one of its series several episodes left to see
const shows = views.filter(v => v.CollectionType === 'tvshows'), perShow = await Promise.all(shows.map(v => items({ ParentId: v.Id, IncludeItemTypes: 'Episode' })));
const seen = perShow.reduce((a, b) => b.length > a.length ? b : a), wide = shows[perShow.indexOf(seen)];
const EPISODES = `#/tv?topParentId=${wide.Id}&collectionType=tvshows&tab=5&serverId=${S}`;
const TV = `#/tv?topParentId=${tv.Id}&collectionType=tvshows&serverId=${S}`, FILMS = `#/movies?topParentId=${movies.Id}&collectionType=movies&serverId=${S}`;

const brandingBefore = await get('/System/Configuration/branding');
const browser = await chromium.launch({ channel: 'chrome', args: ['--no-sandbox', '--autoplay-policy=no-user-gesture-required'] });
const errors = [], undo = [];
let signedIn = null;
async function signIn() {
  const ctx = await browser.newContext(), login = await ctx.newPage();
  await login.goto(`${J}/web/#/login`);
  if (!await login.waitForSelector('#txtManualName', { timeout: 6000 }).catch(() => null)) { await login.click('.btnManual'); }
  await login.fill('#txtManualName', 'admin'); await login.fill('#txtManualPassword', 'admin'); await login.click('.manualLoginForm button[type=submit]');
  await login.waitForFunction(() => !location.hash.includes('login'));
  const state = await ctx.storageState(); await ctx.close();
  return state;
}
// a new browser each time: jellyfin-web starts on the very address, as after F5 or from a bookmark
async function open(hash, { mobile = false, state = signedIn } = {}) {
  const ctx = await browser.newContext({ viewport: mobile ? { width: 390, height: 844 } : { width: 1440, height: 900 }, storageState: state, ...(mobile ? { isMobile: true, hasTouch: true } : {}) });
  const page = await ctx.newPage();
  page.setDefaultTimeout(12000);
  page.on('pageerror', e => { if (e.message !== 'player cannot be null') { errors.push(e.message); } });   // jellyfin-web's own, when its player is left
  // `__refusing`: a test makes the server refuse, which the scripts are right to tell the console
  page.on('console', m => { if (/\[projection/.test(m.text()) && !page.__refusing) { errors.push(m.text()); } });
  await page.goto(`${J}/web/${hash}`);
  return { ctx, page };
}
const P = '.page:not(.hide)', CARD = `${P} .pj-ix-item:not(.pj-ix-miss)`;
const ready = async page => {
  await page.waitForFunction(() => { const r = [...document.querySelectorAll('.page:not(.hide) .pj-ix')].find(x => x.offsetParent !== null), p = r && r.querySelector('.pj-ix-under-title p'); return p && !p.textContent.includes('Chargement') && !r.classList.contains('pj-ix-busy') && r.querySelector('.pj-ix-item, .pj-ix-empty'); }, null, { timeout: 20000 });
  await wait(700);
};
const sheet = page => page.evaluate(() => [...document.querySelectorAll('.actionSheet .actionSheetMenuItem')].map(b => b.textContent.trim()));
const act = async (page, selector, nth = 0) => { const card = page.locator(CARD).nth(nth); await card.locator('.pj-ix-frame').hover(); await wait(250); await card.locator(selector).click(); };
const closeSheet = async page => { await page.locator('.dialogContainer').last().click({ position: { x: 5, y: 5 } }); await page.waitForFunction(() => !document.querySelector('.actionSheet')); await wait(300); };
const videoAsked = page => { const seen = []; page.on('request', r => { const m = /\/(?:Videos|Items)\/([0-9a-f]{32})\/(?:stream|PlaybackInfo)/.exec(r.url()); if (m) { seen.push(m[1]); } }); return seen; };
const terms = page => page.locator(`${P} .pj-ix-term b`).allInnerTexts();
const total = async (page, type) => Number((await page.locator(`${P} .pj-ix-type[data-type="${type}"] small`).innerText()).replace(/\D/g, ''));
// chooses a value in « Tous les filtres »
const choose = async (page, k, v) => {
  await page.click(`${P} .pj-ix-open`); await page.waitForFunction(() => { const b = document.querySelector('.pj-ix-pbody'); return b && !b.classList.contains('pj-ix-busy') && b.querySelector('[data-k]'); }); await wait(300);
  const b = page.locator(`.pj-ix-pbody [data-k="${k}"][data-v="${v}"]`).first(), said = Number((await b.locator('small').innerText()).replace(/\D/g, ''));
  await b.click(); await wait(500); await ready(page); await page.keyboard.press('Escape'); await wait(400);
  return said;
};
const until = async (test, ms = 9000) => { for (const end = Date.now() + ms; Date.now() < end; await wait(150)) { if (await test()) { return true; } } return false; };
const text = (page, selector) => page.locator(`${P} ${selector}`).first().innerText({ timeout: 500 }).then(t => t.replace(/\s+/g, ' ').trim(), () => '');
const shot = (page, name) => page.screenshot({ path: `${out}/${name}.png` });

const groups = {
  async 'opened directly'() {
    const { ctx, page } = await open(FILMS); await ready(page);
    check('opened directly: jellyfin-web has not loaded its own list element', await page.evaluate(() => typeof document.querySelector('.page:not(.hide) .pj-ix-list').refreshItems !== 'function'));
    await act(page, '[data-action=menu]'); await page.waitForSelector('.actionSheet');
    const menu = await sheet(page);
    check('opened directly: « Plus » opens the menu of the film', menu.length > 8 && menu.some(t => /Lire/.test(t)), menu.join(' | '));
    check('opened directly: with « vu », « favoris » and « Sélectionner »', menu.some(t => /comme (non )?vu/.test(t)) && menu.some(t => /favoris/.test(t)) && menu.includes('Sélectionner'));
    await shot(page, 'menu-1440'); await closeSheet(page);
    await page.locator(CARD).first().locator('.pj-ix-frame').click({ button: 'right' }); await page.waitForSelector('.actionSheet');
    check('opened directly: a right click opens it too', (await sheet(page)).length === menu.length);
    await closeSheet(page);
    const asked = videoAsked(page), id = await page.locator(CARD).nth(1).getAttribute('data-id');
    await act(page, '[data-action=resume]', 1); await wait(3500);
    check('opened directly: the play button plays that film', asked[0] === id, `${asked[0]} / ${id}`);
    await ctx.close();
  },
  async 'play all'() {
    const { ctx, page } = await open(FILMS); await ready(page);
    const asked = videoAsked(page), first = await page.locator(CARD).first().getAttribute('data-id');
    await page.click(`${P} [data-play=all]`); await wait(3500);
    check('opened directly: « Tout lire » starts with the first film', asked[0] === first, `${asked[0]} / ${first}`);
    await ctx.close();
  },
  async 'several at once'() {
    const { ctx, page } = await open(FILMS); await ready(page);
    await act(page, '[data-action=menu]'); await page.locator('.actionSheetMenuItem', { hasText: 'Sélectionner' }).click(); await page.waitForSelector('.selectionCommandsPanel'); await wait(500);
    const one = await page.evaluate(() => ({ boxes: document.querySelectorAll('.pj-ix .itemSelectionPanel').length, cards: document.querySelectorAll('.pj-ix .pj-ix-item').length, ticked: document.querySelectorAll('.pj-ix .chkItemSelect:checked').length }));
    check('selection: a box on every card, the first one ticked', one.boxes === one.cards && one.ticked === 1, JSON.stringify(one));
    await page.locator(CARD).nth(1).locator('.pj-ix-frame').click({ position: { x: 90, y: 120 } }); await wait(400);
    check('selection: a click adds a card instead of opening it', await page.locator('.itemSelectionCount').innerText() === '2' && /#\/movies/.test(page.url()));
    // something changes meanwhile: the cards being chosen stay
    const other = films[films.length - 1], before = await userData(other.Id);
    await setFavourite(other.Id, !before.IsFavorite); await wait(1200);
    check('selection: a change made elsewhere does not lose it', await page.evaluate(() => document.querySelectorAll('.pj-ix .chkItemSelect:checked').length) === 2);
    await setFavourite(other.Id, before.IsFavorite);
    await page.click('.btnSelectionPanelOptions'); await page.waitForSelector('.actionSheet'); await wait(500);
    check('selection: jellyfin-web\'s menu for several items', (await sheet(page)).some(t => /Ajouter à la collection/.test(t)), (await sheet(page)).join(' | '));
    await shot(page, 'selection-1440');
    await ctx.close();
  },
  async 'while choosing'() {
    const { ctx, page } = await open(EPISODES); await ready(page);
    const cards = () => page.locator(CARD).count(), bottom = () => page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight)), panel = () => page.locator('.selectionCommandsPanel').count();
    const start = async () => { await act(page, '[data-action=menu]'); await page.locator('.actionSheetMenuItem', { hasText: 'Sélectionner' }).click(); await page.waitForSelector('.selectionCommandsPanel'); await wait(500); };
    const begun = await cards(), whole = await total(page, 'Episode');
    if (whole <= begun) { console.log(`only ${whole} episodes on this server: a selection over two pages is not checked`); }
    await start(); await bottom(); await wait(1800);
    check('while choosing: scrolling brings no card that could not be chosen', await cards() === begun && await page.locator(`${P} .pj-ix .itemSelectionPanel`).count() === begun, `${begun} then ${await cards()}, ${await page.locator(`${P} .pj-ix .itemSelectionPanel`).count()} boxes`);
    await page.locator(CARD).last().locator('.pj-ix-frame').click({ position: { x: 90, y: 60 } }); await wait(400);
    check('while choosing: the last card can be', await page.locator('.itemSelectionCount').innerText() === '2');
    await page.click('.btnCloseSelectionPanel');
    if (whole > begun) { check('while choosing: the next page comes once it is over', await until(async () => await cards() === whole), `${await cards()} of ${whole}`); }
    await page.evaluate(() => window.scrollTo(0, 0)); await wait(400); await start();
    await page.locator(`${P} .pj-ix-sugg button`).first().click(); await wait(500); await ready(page);
    check('while choosing: another filter ends it, nothing out of sight stays chosen', !await panel() && !await page.locator('.chkItemSelect:checked').count() && (await terms(page)).length === 1);
    await ctx.close();
  },
  async 'kept in place'() {
    const { ctx, page } = await open(EPISODES, { state: await signIn() }); await ready(page);
    await choose(page, 'state', 'unseen');
    const ids = await page.locator(CARD).evaluateAll(all => all.slice(0, 6).map(c => c.getAttribute('data-id')));
    undo.push(() => setSeen(ids[1], false));
    await page.evaluate(() => { window.__kept = [...document.querySelectorAll('.page:not(.hide) .pj-ix-item')]; });
    // with the keyboard: a mark pressed on the second card
    await page.keyboard.press('Tab'); await page.locator(CARD).nth(1).locator('[data-mark=seen]').focus(); await page.keyboard.press('Enter');
    const left = await until(() => page.evaluate(id => !document.querySelector(`.page:not(.hide) .pj-ix-item[data-id="${id}"]`), ids[1]));
    const now = await page.evaluate(() => ({ card: document.activeElement.closest('.pj-ix-item')?.getAttribute('data-id'), mark: document.activeElement.getAttribute('data-mark'), same: window.__kept.filter(n => n.isConnected).length, before: window.__kept.length }));
    check('in place: an episode marked seen leaves the list of the unseen ones', left);
    check('in place: the keyboard goes on from the next one', now.card === ids[2] && now.mark === 'seen', JSON.stringify({ ...now, ids }));
    check('in place: the other cards were not drawn again', now.same === now.before - 1, JSON.stringify(now));
    await ctx.close();
  },
  async 'read again'() {
    const { ctx, page } = await open(EPISODES, { state: await signIn() }); await ready(page);
    const INDEX = /CustomMetadata\/Index(\?|$)/, cards = () => page.locator(CARD).count(), headings = () => page.locator(`${P} .pj-ix-group h2 > a`).allInnerTexts();
    const again = () => page.evaluate(() => document.querySelector('.page:not(.hide) .pj-ix-list').notifyRefreshNeeded());
    const bottom = () => page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
    const asked = route => JSON.parse(route.request().postData()), begun = await cards(), whole = await total(page, 'Episode');
    // read again, with every series renamed
    await page.route(INDEX, async route => {
      const a = await (await route.fetch()).json(), renamed = o => { if (o.SeriesName) { o.SeriesName += ' bis'; } };
      Object.values(a.Groups || {}).forEach(renamed); (a.Details || []).forEach(renamed);
      await route.fulfill({ json: a });
    });
    await again();
    check('read again: a series renamed since is under its new name', await until(async () => { const all = await headings(); return all.length && all.every(t => / bis$/.test(t)); }), (await headings()).join(' | '));
    await page.unroute(INDEX);
    await again(); await until(async () => !(await headings()).some(t => / bis$/.test(t)));
    if (whole <= begun) { console.log(`only ${whole} episodes on this server: the next page of a list read again is not checked`); await ctx.close(); return; }
    // the end reached while the list is being read again: the next page waits, nothing on screen goes away
    let held = 0, given = false;
    await page.route(INDEX, async route => { if (asked(route).Summary && !held++) { const answer = await route.fetch(); await wait(1500); await route.fulfill({ response: answer }); given = true; } else { await route.continue(); } });
    await page.evaluate(() => { let most = 0; window.__shrunk = 0; window.__watching = setInterval(() => { const n = document.querySelectorAll('.page:not(.hide) .pj-ix-item').length; window.__shrunk = Math.max(window.__shrunk, most - n); most = Math.max(most, n); }, 20); });
    await again(); await until(() => held > 0, 3000); await bottom(); await until(() => given); await wait(400);
    const came = await until(async () => await cards() === whole), shrunk = await page.evaluate(() => { clearInterval(window.__watching); return window.__shrunk; });
    check('read again: the next page waits for it, no card goes away meanwhile', came && !shrunk && new Set(await page.locator(CARD).evaluateAll(all => all.map(c => c.getAttribute('data-id')))).size === whole, `${await cards()} of ${whole}, ${shrunk} gone`);
    await page.unroute(INDEX);
    // a next page the server could not give is asked for again, without scrolling away and back
    await page.reload(); await ready(page);
    let refused = 0; page.__refusing = true;
    await page.route(INDEX, async route => { if (!asked(route).Summary && !refused++) { await route.fulfill({ status: 500, body: '' }); } else { await route.continue(); } });
    await bottom();
    check('next page: refused once, it comes a little later', await until(async () => await cards() === whole) && refused > 0, `${await cards()} of ${whole}, refused ${refused}`);
    await ctx.close();
  },
  async 'two filters in a row'() {
    const { ctx, page } = await open(EPISODES, { state: await signIn() }); await ready(page);
    const INDEX = /CustomMetadata\/Index(\?|$)/, asked = route => JSON.parse(route.request().postData());
    // the first search fails late, once the second one has been asked
    let held = 0, refused = false; page.__refusing = true;
    await page.route(INDEX, async route => { if (asked(route).Summary && !held++) { await wait(1500); await route.fulfill({ status: 500, body: '' }); refused = true; } else { await route.continue(); } });
    await page.click(`${P} .pj-ix-open`); await page.waitForSelector('.pj-ix-pbody [data-k="state"][data-v="unseen"]'); await wait(300);
    await page.click('.pj-ix-pbody [data-k="state"][data-v="unseen"]'); await until(() => held > 0, 3000);
    await page.click('.pj-ix-pbody [data-k="state"][data-v="seen"]');
    await until(() => refused); await wait(2500);
    const list = await page.locator(`${P} .pj-ix`).count(), cards = await page.locator(CARD).count(), applied = await page.locator(`${P} .pj-ix-term`).evaluateAll(all => all.map(t => t.getAttribute('data-v')).sort().join());
    check('two filters: the first search failing late leaves the list there', refused && list === 1 && cards > 0, JSON.stringify({ refused, list, cards }));
    check('two filters: both are applied', applied === 'seen,unseen', applied);
    await ctx.close();
  },
  async 'the last one'() {
    // the only favourite of the episodes, taken back with the keyboard: the list says it is empty, and the keyboard is there
    const mine = seen.filter(e => e.UserData.IsFavorite), one = seen[0];
    undo.push(async () => { await setFavourite(one.Id, false); for (const e of mine) { await setFavourite(e.Id, true); } });
    for (const e of mine) { await setFavourite(e.Id, false); }
    await setFavourite(one.Id, true);
    const { ctx, page } = await open(EPISODES, { state: await signIn() }); await ready(page);
    await choose(page, 'fav', 'favorite');
    const before = await page.locator(CARD).count();
    await page.keyboard.press('Tab'); await page.locator(CARD).first().locator('[data-mark=fav]').focus(); await page.keyboard.press('Enter');
    const empty = await until(async () => await page.locator(`${P} .pj-ix-empty`).count() === 1), at = await page.evaluate(() => document.activeElement.className);
    check('in place: after the last card, the keyboard is on the words that say so', before === 1 && empty && at === 'pj-ix-empty', JSON.stringify({ before, empty, at }));
    await ctx.close();
  },
  async 'a series follows its episodes'() {
    const { ctx, page } = await open(TV.replace(tv.Id, wide.Id), { state: await signIn() }); await ready(page);
    const one = seen.filter(e => !e.UserData.Played && e.SeriesId === seen.findLast(x => !x.UserData.Played && x.SeriesId)?.SeriesId).pop();
    const badge = () => text(page, `.pj-ix-item[data-id="${one.SeriesId}"] .pj-ix-badge`), before = await badge(), n = Number(before.replace(/\D/g, ''));
    undo.push(() => setSeen(one.Id, false));
    await setSeen(one.Id, true);
    const follows = await until(async () => { const t = await badge(); return n > 1 ? Number(t.replace(/\D/g, '')) === n - 1 : /vu/i.test(t); });
    check('series: an episode seen elsewhere, one less to see', n > 0 && follows, `${before} then ${await badge()}`);
    await ctx.close();
  },
  async marks() {
    // signed in on its own: the server tells what changed to ONE page of a browser, the last active, and the other groups have theirs
    const { ctx, page } = await open(FILMS, { state: await signIn() }); await ready(page);
    const card = page.locator(CARD).last(), id = await card.getAttribute('data-id'), before = await userData(id);
    undo.push(() => Promise.all([setSeen(id, before.Played), setFavourite(id, before.IsFavorite)]));
    const press = async what => { await card.locator('.pj-ix-frame').hover(); await wait(250); await card.locator(`[data-mark=${what}]`).click(); await wait(900); return userData(id); };
    check('marks: « Vu » on the card is kept by the server', (await press('seen')).Played === !before.Played);
    check('marks: « Favori » too', (await press('fav')).IsFavorite === !before.IsFavorite);
    await press('seen');
    check('marks: pressed again, it is taken back', (await press('fav')).IsFavorite === before.IsFavorite && (await userData(id)).Played === before.Played);
    // from another device (told half a second after the last change of anyone: the other groups can hold it back)
    const badge = () => card.evaluate(c => /Vu/.test((c.querySelector('.pj-ix-badge') || c).textContent));
    const shows = async on => { for (let i = 0; i < 40; i++) { if (await badge() === on) return true; await wait(200); } return false; };
    await page.mouse.move(5, 5); await setSeen(id, false);
    const unseen = await shows(false);
    await setSeen(id, true);
    check('marks: a card follows what is marked elsewhere', unseen && await shows(true));
    await ctx.close();
  },
  async 'menu over a filtered list'() {
    const { ctx, page } = await open(`#/home?serverId=${S}`); await wait(2500);
    // by a link, as a person does: the entry of a menu in the history then gets a key of its own
    await page.evaluate(h => { const a = document.createElement('a'); a.href = h; document.body.appendChild(a); a.click(); a.remove(); }, FILMS); await wait(500); await ready(page);
    await page.locator(`${P} .pj-ix-sugg button`).first().click(); await wait(500); await ready(page);
    const chosen = (await terms(page)).join();
    await page.evaluate(() => { document.querySelector('.page:not(.hide) .pj-ix').__mine = true; });
    await act(page, '[data-action=menu]'); await page.waitForSelector('.actionSheet'); await wait(700);
    const during = { terms: (await terms(page)).join(), same: await page.evaluate(() => !!document.querySelector('.page:not(.hide) .pj-ix').__mine) };
    await closeSheet(page); await wait(700);
    check('menu: a filtered list keeps its filters behind it', !!chosen && during.same && during.terms === chosen, JSON.stringify({ chosen, during }));
    check('menu: and after it', (await terms(page)).join() === chosen, (await terms(page)).join());
    await ctx.close();
  },
  async filters() {
    const { ctx, page } = await open(TV); await ready(page);
    const clear = async () => { while (await page.locator(`${P} .pj-ix-term`).count()) { await page.locator(`${P} .pj-ix-term`).first().click(); await wait(400); await ready(page); } };
    // asked for a rating, Jellyfin also gives the series of an episode that has it; the theme, the series that have it themselves
    const inTv = q => items({ ParentId: tv.Id, IncludeItemTypes: 'Series', ...q }).then(l => l.filter(i => !q.OfficialRatings || i.OfficialRating === q.OfficialRatings).length);
    for (const [name, k, v, q, title] of [
      ['favourites', 'fav', 'favorite', { Filters: 'IsFavorite' }, 'Favoris'],
      ['ended series', 'status', 'Ended', { SeriesStatus: 'Ended' }, 'Séries terminées'],
      ['coming series', 'status', 'Unreleased', { SeriesStatus: 'Unreleased' }, 'Séries à venir'],
      ['a rating', 'ratings', '12', { OfficialRatings: '12' }, null]]) {
      const got = { said: await choose(page, k, v), shown: await total(page, 'Series'), title: (await terms(page)).join() }, n = await inTv(q);
      check(`filter: ${name}, as many as Jellyfin finds`, n > 0 && got.shown === n && got.said === n && (!title || got.title === title), JSON.stringify({ ...got, n }));
      await clear();
    }
    await page.selectOption(`${P} .pj-ix-sort`, 'added'); await ready(page);
    check('filter: a list of series is not sorted by length', !(await page.locator(`${P} .pj-ix-sort option`).allInnerTexts()).some(t => /longs|courts/.test(t)));
    await page.evaluate(h => { location.hash = h; }, FILMS); await wait(700); await ready(page);
    await page.selectOption(`${P} .pj-ix-sort`, 'long'); await wait(400); await ready(page);
    const byLength = (await items({ ParentId: movies.Id, IncludeItemTypes: 'Movie', Fields: 'RunTimeTicks' })).sort((a, b) => b.RunTimeTicks - a.RunTimeTicks);
    check('sort: the longest film comes first', await page.locator(CARD).first().getAttribute('data-id') === byLength[0].Id, byLength[0].Name);
    await ctx.close();
  },
  async 'favourites list'() {
    const { ctx, page } = await open(`#/list?type=Series&IsFavorite=true&serverId=${S}`); await ready(page);
    const n = (await items({ IncludeItemTypes: 'Series', Filters: 'IsFavorite' })).length;
    check('favourites: the list behind the heading is the theme\'s, titled and counted', (await terms(page)).join() === 'Favoris' && await total(page, 'Series') === n && n > 0, `${(await terms(page)).join()} ${n}`);
    await ctx.close();
  },
  async photos() {
    if (!photos) { console.log('no photo library on this server: its views are not checked'); return; }
    for (const [tab, type, selector, name] of [[1, 'Photo', '.pj-ph-tile', 'photos'], [2, 'PhotoAlbum', '.pj-ph-card', 'albums']]) {
      const { ctx, page } = await open(`#/homevideos?topParentId=${photos.Id}&collectionType=homevideos&tab=${tab}&serverId=${S}`);
      await page.waitForSelector(`${P} ${selector}`); await wait(500);
      const n = (await items({ ParentId: photos.Id, IncludeItemTypes: type })).length, shown = await page.locator(`${P} ${selector}`).count();
      check(`photo library: every ${name.replace(/s$/, '')} in its view, whatever the album`, shown === Math.min(120, n) && n > 0, `${shown} / ${n}`);
      check(`photo library: the ${name} view is marked as the current one`, await page.locator(`${P} .pj-ph-views [aria-current]`).innerText() === (tab === 1 ? 'Toutes les photos' : 'Albums photo'));
      if (tab === 1) {
        const ratios = await page.evaluate(() => [...document.querySelectorAll('.page:not(.hide) .pj-ph-tile')].map(t => { const b = t.getBoundingClientRect(); return Math.round(b.width / b.height * 10) / 10; }));
        check('photo library: portraits and landscapes at their own shape', ratios.some(r => r < 1) && ratios.some(r => r > 1), ratios.join(' '));
        await page.locator(`${P} .pj-ph-tile`).first().click(); await wait(1200);
        check('photo library: a photo opens in the viewer', await page.locator('.pj-ph-viewer').count() === 1);
        await shot(page, 'photos-viewer-1440');
      }
      await ctx.close();
    }
  },
  async 'detail pages'() {
    const facts = async id => { const { ctx, page } = await open(`#/details?id=${id}&serverId=${S}`); await page.waitForSelector(`${P} .pj-aff-facts`); await wait(500); const t = await page.locator(`${P} .pj-aff-facts`).innerText(); await ctx.close(); return t.replace(/\s+/g, ' '); };
    const missing = (await get(`/Items?userId=${U}&Recursive=true&IncludeItemTypes=Episode&LocationTypes=Virtual&Limit=1`)).Items[0];
    const long = films.concat(await items({ IncludeItemTypes: 'Movie' })).find(f => f.RunTimeTicks > 1200000000 && !f.UserData.Played);
    const [a, b, c] = await Promise.all([missing && facts(missing.Id), long && facts(long.Id), facts(seeded.Unreleased)]);
    if (missing) { check('detail: an episode without a file says so', /manquant|pas encore diffusé/i.test(a), a); }
    if (long) {
      const left = long.RunTimeTicks - long.UserData.PlaybackPositionTicks, at = new Date(Date.now() + left / 10000), said = /fin à (\d+):(\d+)/i.exec(b);
      check('detail: a film says when it would end', said && Math.abs(((+said[1] * 60 + +said[2]) - (at.getHours() * 60 + at.getMinutes()) + 1440 + 720) % 1440 - 720) <= 1, b);
    }
    check('detail: a series not out yet is « À venir », not « En cours »', /à venir/i.test(c) && !/en cours|depuis/i.test(c), c);
    const bare = (await items({ IncludeItemTypes: 'BoxSet,MusicArtist,PhotoAlbum' })).find(i => !(i.ImageTags || {}).Primary);
    if (bare) {
      const { ctx, page } = await open(`#/details?id=${bare.Id}&serverId=${S}`);
      const said = await page.waitForSelector(`${P} .detailImageContainer [data-pj-initials]`, { state: 'attached' }).then(e => e.getAttribute('data-pj-initials'), () => '');
      check('detail: an item without a picture shows its initials', said.length > 0 && said[0] === bare.Name.match(/\p{L}/u)[0].toUpperCase(), `${bare.Name}: ${said}`);
      await ctx.close();
    }
  },
  async 'detail pages afterwards'() {
    // a series of which several episodes are left
    const per = Map.groupBy(seen.filter(e => !e.UserData.Played && e.SeriesId), e => e.SeriesId), [show, left] = [...per].filter(([id]) => id !== seeded.Unreleased).sort((a, b) => b[1].length - a[1].length)[0];
    const [first, second] = left, SHOW = `#/details?id=${show}&serverId=${S}`;
    undo.push(() => Promise.all([setSeen(first.Id, false), setSeen(second.Id, false)]));
    const { ctx, page } = await open(SHOW, { state: await signIn() });
    const go = async hash => { await page.evaluate(h => { location.hash = h; }, hash); await page.waitForFunction(h => location.hash === h && document.querySelector('.page:not(.hide) .pj-aff-facts'), hash); await wait(1200); };
    const played = async () => Number((await text(page, '.pj-progress-text')).replace(/[\s\u202f]/g, '').split('/')[0]);
    await page.waitForSelector(`${P} .pj-progress-text`); await wait(800);
    const n = await played();
    await page.evaluate(() => { document.querySelector('.page:not(.hide) .pj-affiche').__mine = true; });
    const kept = () => page.evaluate(() => !!document.querySelector('.page:not(.hide) .pj-affiche')?.__mine);
    await setSeen(first.Id, true);
    check('later: a series says one more seen, its header not drawn again', await until(async () => await played() === n + 1) && await kept() && await page.locator(`${P} .pj-progress`).count() === 1, `${n} then ${await played()}`);
    // on the episode's own page
    await go(`#/details?id=${second.Id}&serverId=${S}`);
    const facts = () => text(page, '.pj-aff-facts'), had = await facts();
    await page.evaluate(() => { document.querySelector('.page:not(.hide) .pj-affiche').__mine = true; });
    await setSeen(second.Id, true);
    check('later: an episode marked seen says so in its header', !/\bvu\b/i.test(had) && await until(async () => /\bvu\b/i.test(await facts())) && await kept(), `${had} then ${await facts()}`);
    // « back »: jellyfin-web shows the series' page as it was left
    await page.goBack();
    check('later: back on the series, it counts what was seen meanwhile', await until(async () => await played() === n + 2), `${await played()} for ${n + 2}`);
    // somebody given to the series while its page is out of sight
    const cast = (await get(`/Users/${U}/Items/${show}`)).People || [], given = (await get(`/Persons?userId=${U}&limit=40`)).Items.find(p => !cast.some(c => c.Name === p.Name));
    await page.evaluate(h => { location.hash = h; }, `#/home?serverId=${S}`); await wait(1800);
    const before = await setSheet(show, { People: [{ Name: given.Name, Type: 'Actor', Role: 'Essai' }, ...cast] });
    undo.push(() => setSheet(show, before));
    await page.goBack();
    check('later: somebody just given to a series is in its credits, without F5', await until(async () => (await text(page, '.pj-aff-credits')).toLowerCase().includes(given.Name.toLowerCase())), `${given.Name}: ${await text(page, '.pj-aff-credits')}`);
    await shot(page, 'detail-later-1440');
    // two marks, the answer for the first one arriving last: the page keeps what is true
    const EPISODES_OF = new RegExp(`/Shows/${show}/Episodes`); let late = 0;
    await page.route(EPISODES_OF, async route => { if (!late++) { const answer = await route.fetch(); await wait(3000); await route.fulfill({ response: answer }); } else { await route.continue(); } });
    await setSeen(first.Id, false); await until(() => late > 0);
    await setSeen(second.Id, false);
    const right = await until(async () => await played() === n); await wait(3500);
    check('later: an older answer that arrives last changes nothing', late > 1 && right && await played() === n, `${await played()} for ${n}, ${late} asked`);
    await ctx.close();
  },
};

const seeded = {};
try {
  await send('POST', '/System/Configuration/branding', { ...brandingBefore, CustomCss: '@import url("../CustomMetadata/Theme/projection.css");' });
  // one series ended, one going on, one to come, with ratings; two favourites
  for (const [i, [Status, OfficialRating]] of [['Ended', '12'], ['Continuing', 'TP'], ['Unreleased', '16']].entries()) {
    const s = series[i], before = await setSheet(s.Id, { Status, OfficialRating });
    seeded[Status] = s.Id;
    undo.push(() => setSheet(s.Id, before));
  }
  for (const s of series.slice(0, 2)) { if (!(await userData(s.Id)).IsFavorite) { await setFavourite(s.Id, true); undo.push(() => setFavourite(s.Id, false)); } }
  // signed in once, then every page starts on its own address
  signedIn = await signIn();

  const queue = Object.entries(groups).filter(([name]) => !only.length || only.includes(name));
  await Promise.all([1, 2, 3].map(async () => {
    while (queue.length) {
      const [name, run] = queue.shift();
      try { await run(); } catch (e) { check(`${name}: finished`, false, e.message.split('\n')[0]); }
    }
  }));
  check('no script error from the theme', errors.length === 0, [...new Set(errors)].join(' ; '));
} finally {
  for (const back of undo.reverse()) { await back().catch(e => console.log('not put back: ' + e.message)); }
  await send('POST', '/System/Configuration/branding', brandingBefore).catch(e => console.log('custom CSS not put back: ' + e.message));
  await browser.close();
}
console.log(`\n${passed} PASS, ${failed} FAIL`);
process.exit(failed ? 1 : 0);
