// End-to-end test of the theme's home, search, similar items and year screens (theme/projection-discover.js and the plugin's
// CustomMetadata/Discover) in the real jellyfin-web. It makes its own user, with a watching history over two years, and
// deletes it at the end. Needs the theme script setting on, the theme's CSS as custom CSS, and theme-seed.mjs run once.
// Usage: node discover-real.mjs <base_url> <out_dir>
import { createRequire } from 'node:module';
import fs from 'node:fs';

const require = createRequire(import.meta.url);
const { chromium } = require('playwright');
const AxeBuilder = require('@axe-core/playwright').default;
const [J, out] = process.argv.slice(2);
if (!J || !out) { console.error('usage: node discover-real.mjs <base_url> <out_dir>'); process.exit(2); }
fs.mkdirSync(out, { recursive: true });
const wait = ms => new Promise(r => setTimeout(r, ms));
let failed = 0, passed = 0;
const check = (name, ok, extra = '') => { ok ? passed++ : failed++; console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${extra === '' ? '' : ' — ' + String(extra).slice(0, 260)}`); };
const api = async (token, method, url, body) => {
  const r = await fetch(J + url, { method, headers: { 'Content-Type': 'application/json', Authorization: `MediaBrowser Client="t", Device="cli", DeviceId="discover${token ? token.slice(0, 6) : ''}", Version="1"${token ? `, Token="${token}"` : ''}` }, body: body === undefined ? undefined : JSON.stringify(body) });
  const t = await r.text(); let j; try { j = JSON.parse(t); } catch { j = t; }
  return { status: r.status, body: j };
};
const NAME = 'annee-test', PASSWORD = 'annee-test';
const admin = (await api(null, 'POST', '/Users/AuthenticateByName', { Username: 'admin', Pw: 'admin' })).body.AccessToken;
for (const u of (await api(admin, 'GET', '/Users')).body.filter(u => u.Name === NAME)) { await api(admin, 'DELETE', `/Users/${u.Id}`); }
const made = (await api(admin, 'POST', '/Users/New', { Name: NAME, Password: PASSWORD })).body;
let browser;
try {
  const me = (await api(null, 'POST', '/Users/AuthenticateByName', { Username: NAME, Pw: PASSWORD })).body, T = me.AccessToken, U = me.User.Id;
  const get = async url => (await api(T, 'GET', url)).body;
  const all = (await get(`/Items?userId=${U}&Recursive=true&IncludeItemTypes=Episode&Fields=Path&SortBy=SeriesSortName,SortName&Limit=400`)).Items.filter(i => i.Path);
  const year = new Date().getFullYear();
  // --- a history: item n was played on a known day (January to December, evenings), a few last year
  const plays = all.slice(0, 40).map((it, n) => ({ it, at: n < 34 ? new Date(Date.UTC(year, n % 11, 1 + n % 27, 19, 10)) : new Date(Date.UTC(year - 1, 5, n - 33, 9, 0)) })).filter(p => p.at < new Date());
  for (const p of plays) { await api(T, 'POST', `/UserPlayedItems/${p.it.Id}?userId=${U}&datePlayed=${p.at.toISOString()}`); }
  const started = all[45];
  await api(T, 'POST', `/UserItems/${started.Id}/UserData?userId=${U}`, { PlaybackPositionTicks: Math.round(started.RunTimeTicks / 2), LastPlayedDate: new Date(Date.UTC(year - 1, 0, 5)).toISOString() });

  // ---- the server
  const thisYear = plays.filter(p => p.at.getUTCFullYear() === year);
  const full = await get(`/CustomMetadata/Discover/Year?year=${year}&zone=Europe/Paris`), y = full.Stats;
  check('year: every video of the year, no other', y.Items === thisYear.length, `${y.Items} / ${thisYear.length}`);
  check('year: time watched', y.Ticks === thisYear.reduce((n, p) => n + (p.it.RunTimeTicks || 0), 0), y.Ticks);
  check('year: months', y.MonthItems.every((n, m) => n === thisYear.filter(p => p.at.getUTCMonth() === m).length), y.MonthItems.join());
  check('year: a title for each month watched, and the wall', y.MonthTop.every((m, i) => !!m === !!y.MonthItems[i]) && y.Wall.length > 5 && new Set(y.Wall).size === y.Wall.length && y.Wall.every(i => full.Details.some(d => d.Id === i)), y.Wall.length);
  check('year: days', y.ActiveDays === new Set(thisYear.map(p => p.at.toISOString().slice(0, 10))).size, y.ActiveDays);
  // 19:10 UTC is 20:10 or 21:10 in Paris: the hours follow the time zone, summer time included
  const at = h => y.Hours.reduce((n, v, k) => n + (k % 24 === h ? v : 0), 0);
  check('year: hours in the browser\'s time zone', at(20) + at(21) === y.Items && at(20) > 0 && at(21) > 0, `${at(20)} + ${at(21)}`);
  check('year: last year apart', (await get(`/CustomMetadata/Discover/Year?year=${year - 1}&zone=UTC`)).Stats.Items === plays.length - thisYear.length + 1);
  const other = (await api(admin, 'GET', `/CustomMetadata/Discover/Year?year=${year}&zone=UTC&userId=${U}`)).body.Stats;
  check('year: only one\'s own, whatever is asked', other.Items !== y.Items || other.BestDay !== y.BestDay, `${other.Items} for the administrator`);
  check('nobody signed in: refused', (await api(null, 'GET', '/CustomMetadata/Discover/Year?year=2026')).status === 401);

  // --- the years are kept: what Jellyfin forgets afterwards changes the current year only
  const stats = async n => (await get(`/CustomMetadata/Discover/Year?year=${n}&zone=UTC`)).Stats;
  const mark = (id, on, at) => api(T, on ? 'POST' : 'DELETE', `/UserPlayedItems/${id}?userId=${U}${at ? '&datePlayed=' + at.toISOString() : ''}`);
  const lastYear = await stats(year - 1), again = plays.find(p => p.at.getUTCFullYear() === year - 1);
  await mark(again.it.Id, true, new Date(Date.UTC(year, 0, 1, 10)));
  const [then, now] = [await stats(year - 1), await stats(year)];
  check('kept: seen again this year, last year does not move', then.Items === lastYear.Items && then.Ticks === lastYear.Ticks && now.Items === y.Items + 1, `${lastYear.Items} then ${then.Items}, ${now.Items} this year`);
  check('kept: compared with the kept year', now.PreviousTicks === lastYear.Ticks, now.PreviousTicks);
  await mark(again.it.Id, false);
  check('kept: marked unwatched, gone from this year only', (await stats(year)).Items === y.Items && (await stats(year - 1)).Items === lastYear.Items);
  await mark(again.it.Id, true, again.at);
  const tasks = (await api(admin, 'GET', '/ScheduledTasks')).body, copy = tasks.find(t => t.Key === 'CustomMetadataWatchHistory');
  await api(admin, 'POST', `/ScheduledTasks/Running/${copy.Id}`);
  let ran; for (let i = 0; i < 30 && !ran; i++) { await wait(500); const t = (await api(admin, 'GET', `/ScheduledTasks/${copy.Id}`)).body; ran = t.State === 'Idle' && t.LastExecutionResult?.Status; }
  check('kept: the scheduled task', ran === 'Completed', ran);
  let deleted;
  if (process.env.CM_UI_WORK) {
    // a video of its own, renamed then deleted
    const src = all[0].Path.replace(/^\/media/, process.env.CM_UI_WORK + '/media'), dir = src.slice(0, src.lastIndexOf('/')), ext = src.slice(src.lastIndexOf('.'));
    const names = ['Test bilan S01E901' + ext, 'Test bilan bis S01E902' + ext];
    const scan = async done => { await api(admin, 'POST', '/Library/Refresh'); for (let i = 0; i < 90; i++) { await wait(1000); const r = await done(); if (r) { return r; } } return null; };
    // the library's snapshot is served up to some seconds after a change
    const until = async ok => { let a = await stats(year - 1); for (let i = 0; i < 25 && !ok(a); i++) { await wait(1000); a = await stats(year - 1); } return a; };
    const find = async name => (await get(`/Items?userId=${U}&Recursive=true&IncludeItemTypes=Episode&Fields=Path&ParentId=${all[0].SeriesId}&Limit=400`)).Items.find(i => i.Path?.endsWith('/' + name));
    try {
      fs.copyFileSync(src, `${dir}/${names[0]}`);
      const one = await scan(() => find(names[0]));
      check('kept: the video to delete is in the library', !!one);
      await mark(one.Id, true, new Date(Date.UTC(year - 1, 0, 1, 8)));
      const having = await until(a => a.Items > lastYear.Items);
      check('kept: it counts last year', having.Items === lastYear.Items + 1 && having.First.Id.replace(/-/g, '') === one.Id, having.Items);
      fs.renameSync(`${dir}/${names[0]}`, `${dir}/${names[1]}`);
      const two = await scan(async () => !await find(names[0]) && await find(names[1]));
      if (!(await get(`/Items/${two.Id}?userId=${U}`)).UserData.Played) { await mark(two.Id, true, new Date(Date.UTC(year - 1, 0, 1, 8))); }
      let after = await until(a => a.First.Id.replace(/-/g, '') === two.Id);
      check('kept: renamed, it counts once', after.Items === having.Items && after.First.Id.replace(/-/g, '') === two.Id, `${after.Items}, ${after.First.Name}`);
      fs.rmSync(`${dir}/${names[1]}`);
      const left = await scan(async () => !await find(names[1]));
      let seen; for (let i = 0; i < 25; i++) { seen = await get(`/CustomMetadata/Discover/Year?year=${year - 1}&zone=UTC`); if (i > 11 && !seen.Details.some(d => d.Id.replace(/-/g, '') === two.Id)) { break; } await wait(1000); }
      after = seen.Stats;
      check('kept: deleted, it still counts, with its name', left && after.Items === having.Items && after.Ticks === having.Ticks && !!after.First.Name, after.First.Name);
      deleted = after.First.Name;
    } finally { names.forEach(n => fs.rmSync(`${dir}/${n}`, { force: true })); }
  } else { console.log('SKIP kept: renamed and deleted videos (set CM_UI_WORK)'); }

  const time = await get('/CustomMetadata/Discover/Time?minutes=1&limit=100');
  const longest = Math.max(...time.Rows.map(r => r.LeftTicks));
  check('time: only what fits', time.Rows.length > 0 && longest <= 6e8, longest / 1e7 + ' s');
  check('time: what is under way first, counted from where it stopped', time.Rows[0].Id.replace(/-/g, '') === started.Id && time.Rows[0].LeftTicks < started.RunTimeTicks, time.Rows[0].LeftTicks);
  check('time: nothing already seen', !time.Rows.some(r => plays.some(p => p.it.Id === r.Id.replace(/-/g, ''))));

  const tagged = (await get(`/Items?userId=${U}&Recursive=true&IncludeItemTypes=Episode&Tags=Montagne&Fields=Tags&Limit=1`)).Items[0];
  const like = await get(`/CustomMetadata/Discover/Similar?id=${tagged.Id}`);
  const tags = new Map(like.Details.map(d => [d.Id, d.Tags || []]));
  check('similar: each says what it shares', like.Rows.length > 0 && like.Rows.every(r => r.Reasons.length), like.Rows.map(r => r.Reasons[0].Text).join());
  check('similar: the shared tag is really there', like.Rows.every(r => r.Reasons.filter(x => x.Kind === 'tags').every(x => !(tags.get(r.Id.replace(/-/g, '')) || []).length || tags.get(r.Id.replace(/-/g, '')).includes(x.Text))));
  check('similar: not itself', !like.Rows.some(r => r.Id.replace(/-/g, '') === tagged.Id));
  check('similar: an item it does not know', (await api(T, 'GET', `/CustomMetadata/Discover/Similar?id=${U}`)).status === 404);

  const search = async q => get(`/CustomMetadata/Discover/Search?q=${encodeURIComponent(q)}`);
  const accents = await search('EXPÉDITION'), without = await search('expedition');
  check('search: accents and capitals do not matter', JSON.stringify(accents.Types) === JSON.stringify(without.Types) && Object.keys(accents.Types).length > 0);
  const [s1, s2] = [await search('montagne'), await search('montagne hiver')];
  const n = s => Object.values(s.Types).reduce((t, g) => t + g.Total, 0);
  check('search: every word counts', n(s2) > 0 && n(s2) <= n(s1), `${n(s1)} → ${n(s2)}`);
  check('search: words of the library with their count', s1.Terms.some(t => t.Name === 'Montagne'), s1.Terms.map(t => t.Name).join());
  const cast = (await search('roussel'));
  check('search: a person, and what they are in', cast.People.some(p => /Roussel/.test(p.Name)), cast.People.map(p => p.Name).join());
  check('search: nothing', n(await search('zzzzqq')) === 0);

  // ---- the pages
  browser = await chromium.launch({ channel: 'chrome' });
  const errors = [];
  const open = async (width, height, before) => {
    const context = await browser.newContext({ viewport: { width, height }, locale: 'fr-FR', timezoneId: 'Europe/Paris', ...(width < 500 ? { hasTouch: true, isMobile: true, userAgent: 'Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36' } : {}) });
    // jellyfin-web makes this id from the time: two contexts opened in the same millisecond would share it, and the second
    // login would then end the first one's session
    await context.addInitScript(id => { localStorage.setItem('_deviceId2', id); }, 'discover-real-' + width);
    const p = await context.newPage();
    if (before) { await before(p); }
    p.on('pageerror', e => { if (/Theme\/projection/.test(e.stack || '')) { errors.push(e.message); } });
    p.on('console', m => { if (/projection discover/.test(m.text())) { errors.push(m.text()); } });
    await p.goto(J + '/web/'); await wait(2500);
    if (!await p.locator('#txtManualName').isVisible()) { const b = p.locator('.btnManual'); if (await b.isVisible()) { await b.click(); } }
    await p.locator('#txtManualName').fill(NAME); await p.locator('#txtManualPassword').fill(PASSWORD); await p.keyboard.press('Enter');
    await p.waitForSelector('.pj-dc-home .pj-dc-row', { timeout: 20000 }).catch(async e => { await p.screenshot({ path: `${out}/stopped-${width}.png` }); throw new Error(`${width}: ${await p.evaluate(() => location.hash + ' ' + document.documentElement.className)} ${e.message}`); });
    return p;
  };
  const go = async (p, hash, selector) => { await p.evaluate(x => { location.hash = x; }, hash); await p.waitForSelector(selector, { timeout: 15000 }); await wait(900); };
  const sideways = p => p.evaluate(() => document.documentElement.scrollWidth - innerWidth);
  const axe = async (p, scope) => (await new AxeBuilder({ page: p }).include(scope).withTags(['wcag2a', 'wcag2aa']).analyze()).violations.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(x => x.target).join(' ')}`);
  const shot = (p, name, full = true) => p.screenshot({ path: `${out}/${name}.png`, fullPage: full });

  const widths = async (width, height) => {
    const p = await open(width, height), tag = ` (${width})`, main = width === 1440;
    await wait(1500);
    check('home: opens on what was started' + tag, (await p.locator('.pj-dc-hero h1').textContent()) === started.Name, await p.locator('.pj-dc-hero h1').textContent());
    check('home: jellyfin-web\'s same rows are gone' + tag, await p.evaluate(() => ![...document.querySelectorAll('#homeTab .sections .verticalSection')].some(s => s.offsetHeight && /Reprendre|À suivre|Ajout/.test(s.textContent))));
    await p.locator('.pj-dc-budget [data-min="15"]').click(); await p.waitForSelector('.pj-dc-time .pj-dc-row');
    check('home: how long do you have' + tag, /en 15 minutes/.test(await p.locator('.pj-dc-time h2').textContent()), await p.locator('.pj-dc-time h2').textContent());
    check('home: no sideways scroll' + tag, await sideways(p) <= 0);
    let bad = await axe(p, '.pj-dc'); check('home: axe' + tag, !bad.length, bad.join(' | '));
    await shot(p, `home-${width}`);
    if (main) {
      const first = p.locator('.pj-dc-rows .pj-ix-link').first(), href = await first.getAttribute('href');
      await first.click(); await p.waitForFunction(h => location.hash === h, href); await wait(1500);
      await p.goBack(); await p.waitForSelector('.pj-dc-home .pj-dc-row'); await wait(600);
      check('home: back finds the chosen time', await p.locator('.pj-dc-budget [data-min="15"]').getAttribute('aria-pressed') === 'true');
    }
    await go(p, '#/search', '.pj-dc-search .pj-ix-tile');
    await p.locator('.pj-dc-field').fill('montagne'); await p.waitForSelector('.pj-dc-search .pj-ix-item'); await wait(700);
    check('search: the address follows' + tag, await p.evaluate(() => location.hash) === '#/search?query=montagne');
    check('search: a reason on the cards' + tag, /Étiquette : Montagne/.test(await p.locator('.pj-dc-results').textContent()));
    check('search: jellyfin-web\'s own field is gone' + tag, !await p.locator('#searchTextInput').isVisible());
    check('search: no sideways scroll' + tag, await sideways(p) <= 0);
    bad = await axe(p, '.pj-dc'); check('search: axe' + tag, !bad.length, bad.join(' | '));
    await shot(p, `search-${width}`);
    if (main) {
      const total = Number((await p.locator('.pj-dc-types [data-type="Episode"] small').textContent()));
      await p.locator('.pj-dc-types [data-type="Episode"]').click(); await wait(900);
      check('search: one type only', await p.locator('.pj-dc-block').count() === 1 && await p.locator('.pj-dc-results .pj-ix-item').count() === total, total);
      await p.locator('.pj-dc-results .pj-ix-link').first().click(); await wait(2000); await p.goBack(); await p.waitForSelector('.pj-dc-search .pj-ix-item'); await wait(500);
      check('search: back finds the search again', await p.locator('.pj-dc-field').inputValue() === 'montagne');
      await p.locator('.pj-dc-field').fill('zzzzqq'); await wait(1200);
      check('search: nothing found is said', /Rien pour « zzzzqq »/.test(await p.locator('.pj-dc-results').textContent()));
    }
    await go(p, `#/details?id=${tagged.Id}`, '.page:not(.hide) .pj-dc-spirit .pj-ix-item');
    check('similar: a row with reasons' + tag, /En commun : /.test(await p.locator('.page:not(.hide) .pj-dc-spirit .pj-dc-why').first().textContent()), await p.locator('.page:not(.hide) .pj-dc-spirit .pj-dc-why').first().textContent());
    check('similar: jellyfin-web\'s own list is gone' + tag, !await p.locator('.page:not(.hide) #similarCollapsible').isVisible());
    await p.locator('.page:not(.hide) .pj-dc-spirit').scrollIntoViewIfNeeded(); await wait(500);
    bad = await axe(p, '.page:not(.hide) .pj-dc-spirit'); check('similar: axe' + tag, !bad.length, bad.join(' | '));
    await shot(p, `similar-${width}`, false);
    // the demo videos last two seconds: the picture of the page is taken with their lengths multiplied
    await p.route('**/CustomMetadata/Discover/Year*', async r => {
      const a = await (await r.fetch()).json(), f = 700, up = l => l.forEach(x => { x.Ticks *= f; });
      a.Stats.Ticks *= f; a.Stats.PreviousTicks *= f * 5; a.Stats.BestDayTicks *= f; a.Stats.MonthTicks = a.Stats.MonthTicks.map(t => t * f);
      [a.Stats.Genres, a.Stats.Tags, a.Stats.People, a.Stats.Studios, a.Stats.TopSeries, a.Stats.Finished, a.Stats.Replayed].forEach(up);
      await r.fulfill({ json: a });
    });
    await go(p, '#/home', '.pj-dc-home .pj-dc-row');
    check('menu: no second way at the foot of the home' + tag, !await p.locator('.pj-dc-band').count());
    if (width < 900) { await p.getByRole('button', { name: 'Ouvrir le menu' }).click(); await wait(600); }
    const entry = p.locator('.pj-dc-menu').filter({ visible: true });
    check('menu: « Mon année », once and last' + tag, await entry.count() === 1 && await entry.evaluate(e => e.textContent === 'Mon année' && !e.nextElementSibling));
    const box = await entry.boundingBox();
    check('menu: the entry is wholly on screen' + tag, box.x >= 0 && box.x + box.width <= width, JSON.stringify(box));
    await shot(p, `menu-${width}`, false);
    await entry.click(); await p.waitForSelector('.pj-dc-yearhead', { timeout: 15000 });
    const total = await p.locator('.pj-dc-yearhead h1').getAttribute('aria-label'), big = () => p.locator('.pj-dc-big').textContent();
    const slid = () => p.evaluate(() => new DOMMatrix(getComputedStyle(document.querySelector('.pj-dc-wall > div > div')).transform).m41);
    const early = await big(); await p.waitForSelector('.pj-dc-dealt', { state: 'attached' });
    check('wall: on arrival the posters fall and the hours count up' + tag, early !== total, `${early} then ${total}`);
    await wait(2700);
    const s1 = await slid(); await wait(600); const s2 = await slid();
    check('wall: then it slides to the left' + tag, await big() === total && s2 < s1 && s1 - s2 < 40, `${s1} ${s2}`);
    const seam = await p.evaluate(() => { const d = document.querySelector('.pj-dc-wall > div > div'), k = d.children; return { off: k[12].offsetLeft - k[0].offsetLeft - (d.offsetWidth + parseFloat(getComputedStyle(d).columnGap)) / 2, spare: d.offsetWidth / 2 - innerWidth * 1.1, same: k[12].firstChild.src === k[0].firstChild.src }; });
    check('wall: no seam where it starts again' + tag, Math.abs(seam.off) < 1.5 && seam.spare > 0 && seam.same, JSON.stringify(seam));
    await p.locator('.pj-dc-motion').click(); const s3 = await slid(); await wait(400);
    check('wall: it can be stopped' + tag, await slid() === s3 && await p.locator('.pj-dc-motion').textContent() !== '', s3);
    if (main) {
      await p.reload(); await p.waitForSelector('.pj-dc-wall', { state: 'attached', timeout: 20000 }); await wait(500);
      check('wall: stopped, it stays so the next time', await slid() === 0 && !await p.locator('.pj-dc-dealing').count() && await big() === total);
      await p.locator('.pj-dc-motion').click(); await wait(500);
      check('wall: and starts again', await slid() < 0);
      await p.evaluate(() => scrollTo(0, 2000)); await wait(400); const s4 = await slid(); await wait(400);
      check('wall: nothing moves out of sight', await slid() === s4, s4); await p.evaluate(() => scrollTo(0, 0));
      await p.locator('.pj-dc-podium .pj-ix-link').first().click(); await wait(2000); await p.goBack(); await p.waitForSelector('.pj-dc-wall', { state: 'attached' }); await wait(300);
      check('wall: no second arrival on "back"', !await p.locator('.pj-dc-dealing').count() && await big() === total);
      await p.emulateMedia({ reducedMotion: 'reduce' }); await wait(300);
      check('wall: still when the device asks for less motion', await slid() === 0 && !await p.locator('.pj-dc-motion').isVisible());
      await p.emulateMedia({ reducedMotion: null });
    }
    check('menu: shown as the current page' + tag, width < 900 ? !await p.locator('.MuiDrawer-paper').filter({ visible: true }).count() : await entry.getAttribute('aria-current') === 'page', width < 900 ? 'drawer closed' : '');
    check('year: the page' + tag, new RegExp('en ' + year).test(await p.locator('.pj-dc-yearhead').textContent()), await p.locator('.pj-dc-yearhead').textContent());
    check('year: twelve months, seven days' + tag, await p.locator('.pj-dc-months li').count() === 12 && await p.locator('.pj-dc-heat tbody tr').count() === 7);
    const shown = await p.evaluate(() => { const top = s => Math.round(document.querySelector(s).getBoundingClientRect().top); return { wall: document.querySelectorAll('.pj-dc-wall span').length, genres: document.querySelectorAll('.pj-dc-genres a').length, order: top('.pj-dc-yearhead') < top('.pj-dc-figures'), feet: [...new Set([...document.querySelectorAll('.pj-dc-podium .pj-ix-frame')].map(f => Math.round(f.getBoundingClientRect().bottom)))] }; });
    check('year: posters behind the hours, genres as pictures' + tag, shown.wall === 72 && shown.genres > 2 && shown.order, JSON.stringify(shown));
    check('year: the series stand on one line' + tag, Math.max(...shown.feet) - Math.min(...shown.feet) <= 1, shown.feet.join());
    check('year: a month carries the picture of what was watched' + tag, await p.locator('.pj-dc-months img').count() > 0 || !y.MonthTop.some(m => m && full.Details.find(d => d.Id === m.Id)?.ImageTags?.Primary), await p.locator('.pj-dc-months img').count());
    check('year: no sideways scroll' + tag, await sideways(p) <= 0);
    bad = await axe(p, '.pj-dc'); check('year: axe' + tag, !bad.length, bad.join(' | '));
    await shot(p, `year-${width}`);
    if (main) {
      await p.locator('.pj-dc-years a').first().click(); await wait(1200);
      check('menu: current on another year too', await p.locator('.pj-dc-menu').getAttribute('aria-current') === 'page');
      check('year: the year before', (await p.locator('.pj-dc-years b').textContent()) === String(year - 1));
      if (deleted) {
        const gone = p.locator('.pj-dc-gone').first();
        check('kept: a deleted video keeps its name, without a link', (await gone.textContent()).includes(deleted) && /Supprimé de la médiathèque/.test(await gone.textContent()) && !await gone.locator('a').count());
        bad = await axe(p, '.pj-dc'); check('year before: axe', !bad.length, bad.join(' | '));
        await gone.scrollIntoViewIfNeeded(); await shot(p, 'year-gone', false);
      }
      await go(p, '#/home', '.pj-dc-home .pj-dc-hero'); check('home again after the year', await p.locator('.pj-dc-year').count() === 0);
      await go(p, '#/home?tab=1', '#favoritesTab'); check('menu: not current on the favourites', await p.locator('.pj-dc-menu').getAttribute('aria-current') === null); check('favourites stay jellyfin-web\'s', !await p.locator('.pj-dc:visible').count());
      // last: a demo video ends by itself after two seconds and goes back
      await go(p, '#/home', '.pj-dc-home .pj-dc-hero');
      await p.locator('.pj-dc-hero .pj-ix-go').click();
      const playing = await p.waitForFunction(() => /video/.test(location.hash) || document.querySelector('video'), null, { timeout: 10000 }).then(() => true, () => false);
      check('home: « Reprendre » plays', playing);
    }
    await p.context().close();
  };
  // a narrow window and many libraries: the entry gives up its words, not the bar's buttons their line
  const crowded = async () => {
    const p = await open(900, 700, x => x.route('**/UserViews*', async r => {
      const a = await (await r.fetch()).json(), t = a.Items[0];
      for (let i = 0; i < 7; i++) { a.Items.push({ ...t, Name: 'Médiathèque ' + i, Id: t.Id.slice(0, 30) + (10 + i) }); }
      await r.fulfill({ json: a });
    }));
    await wait(800);
    const line = () => p.evaluate(() => { const b = document.querySelector('.MuiAppBar-root .MuiToolbar-root'); return b.lastElementChild.getBoundingClientRect().top < b.firstElementChild.getBoundingClientRect().bottom; });
    check('menu: one line in a narrow, crowded bar', await line() && await p.locator('.pj-dc-short').count() === 1);
    check('menu: its name is still read out', await p.getByRole('link', { name: 'Mon année' }).count() === 1);
    await shot(p, 'menu-crowded', false);
    await p.setViewportSize({ width: 1440, height: 900 }); await wait(500);
    check('menu: its words are back when there is room', await line() && !await p.locator('.pj-dc-short').count());
    await p.context().close();
  };
  for (const r of await Promise.allSettled([widths(1440, 900), widths(1920, 1080), widths(390, 844), crowded()])) {
    if (r.reason) { failed++; console.log('FAIL stopped:', r.reason.stack.split('\n').slice(0, 4).join(' ')); }
  }
  check('no script error', !errors.length, [...new Set(errors)].join(' | '));
} catch (e) { failed++; console.log('FAIL stopped:', e.stack.split('\n').slice(0, 4).join(' ')); } finally {
  if (browser) { await browser.close(); }
  const years = process.env.CM_UI_WORK && `${process.env.CM_UI_WORK}/config/plugins/Jellyfin.Plugin.CustomMetadata/watch-history/${made.Id.replace(/-/g, '')}`;
  const had = years && fs.existsSync(years);
  await api(admin, 'DELETE', `/Users/${made.Id}`);
  if (years) { await wait(1000); check('kept: a deleted account takes its years with it', had && !fs.existsSync(years), `there before: ${had}`); }
}
console.log(failed ? `\n${failed} FAIL, ${passed} PASS` : `\nALL PASS (${passed})`);
process.exit(failed ? 1 : 0);
