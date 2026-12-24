// What the plugin does when something around it goes wrong: a source that is down, a video host that stays silent, a media disk
// that is not mounted, a file cut short, an API with unusual dates or addresses. Nothing may be lost, no key may leave its host.
// In the REAL server, against a stub API started here. Puts the configuration, the files and the library back at the end.
//
// The dates are only really tested on a server away from UTC (there, a wrong reading gives the right answer). Such a second bench:
//   CM_UI_NAME=cm-uitest-fr CM_UI_PORT=8100 CM_UI_WORK=/tmp/cm-fr CM_UI_LANG=fr_FR.UTF-8 CM_UI_TZ=Europe/Paris ./ui-test.sh
//
// Usage: node robustness-real.mjs <base_url> [work_dir]
//   work_dir: the bench's folder (CM_UI_WORK of ui-test.sh, default ~/.cache/cm-ui-test): its config/ and media/ are used
// Environment: CM_API_HOST (this machine seen from the container), CM_OTHER_HOST (another address of this machine),
//   CM_ONLY (names of the steps to run, e.g. redirects,longLists,log: the inner loop; everything without it)
import { createRequire } from 'node:module';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { createHash } from 'node:crypto';
import { DatabaseSync } from 'node:sqlite';

const { chromium } = createRequire(import.meta.url)('playwright');
const [J, WORK = path.join(os.homedir(), '.cache/cm-ui-test')] = process.argv.slice(2);
if (!J) { console.error('usage: node robustness-real.mjs <base_url> [work_dir]'); process.exit(2); }
const HOST = process.env.CM_API_HOST || '172.17.0.1';
const OTHER_HOST = process.env.CM_OTHER_HOST
  || Object.values(os.networkInterfaces()).flat().find(a => a.family === 'IPv4' && !a.internal && a.address !== HOST)?.address;
const PLUGIN = '12345678-1234-1234-1234-123456789abc';
const DATA = path.join(WORK, 'config/plugins/Jellyfin.Plugin.CustomMetadata');
const MEDIA = path.join(WORK, 'media');

let pass = 0, fail = 0;
const check = (name, ok, detail = '') => { console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${detail !== '' ? ' — ' + detail : ''}`); ok ? pass++ : fail++; };
const wait = ms => new Promise(r => setTimeout(r, ms));
const until = async (fn, ms = 30000) => { for (const end = Date.now() + ms; Date.now() < end; await wait(300)) { const v = await fn(); if (v) { return v; } } return null; };

const login = await (await fetch(J + '/Users/AuthenticateByName', { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: 'MediaBrowser Client="t", Device="cli", DeviceId="cm-robustness", Version="1"' }, body: '{"Username":"admin","Pw":"admin"}' })).json();
// Jellyfin reads a request in the language of its browser: English here, French in the server's settings (ui-test.sh)
const call = (method, url, body, language = 'en-US') => fetch(J + url, { method, headers: { Authorization: `MediaBrowser Token="${login.AccessToken}"`, 'Content-Type': 'application/json', 'Accept-Language': language }, body: body === undefined ? undefined : JSON.stringify(body) });
const get = async url => (await call('GET', url)).json();
const send = async (method, url, body, language) => { const r = await call(method, url, body, language); const text = await r.text(); let json; try { json = JSON.parse(text); } catch { json = text; } return { status: r.status, body: json }; };
const save = async c => { const r = await call('POST', `/Plugins/${PLUGIN}/Configuration`, c); if (!r.ok) { throw new Error('configuration not saved: HTTP ' + r.status); } await wait(300); };
const refresh = async (tag, images = false, language = undefined) => {
  await send('POST', '/CustomMetadata/Refresh', { Prefix: 'dm', Tag: tag, ReplaceImages: images }, language);
  await wait(300);
  await until(async () => !(await get('/CustomMetadata/Refresh/Status')).Running, 60000);
};

// ---------------------------------------------------------------------------------------------------------- stub servers
const [picture, thumb] = fs.readdirSync(path.join(WORK, 'img')).filter(f => /\.jpe?g$/i.test(f)).slice(0, 2).map(f => fs.readFileSync(path.join(WORK, 'img', f)));
let down = null;            // null: answers; a status: every element gets it
let withThumb = true;
let dumpUp = false, dumpCalls = 0;
const dates = {}, ratings = {}, previews = {}, seen = [], playedOut = {};
let lists = {};             // season id → items
const PAGE = 3, pagesAsked = [];   // a list asked by pages gives 3 items at a time
const listen = handler => new Promise(resolve => { const s = http.createServer(handler); s.listen(0, '0.0.0.0', () => resolve(s)); });
const secrets = q => [q.headers['x-api-key'], q.headers['x-private'], /SECRET/.test(q.headers.referer || '') ? q.headers.referer : ''].filter(Boolean).join(' ');
const json = (r, value, status = 200, type = 'application/json') => { r.writeHead(status, { 'Content-Type': type }); r.end(typeof value === 'string' ? value : JSON.stringify(value)); };

const api = await listen((q, r) => {
  const p = new URL(q.url, 'http://x').pathname, id = decodeURIComponent(p.split('/').pop());
  if (p.startsWith('/preview/')) { seen.push({ url: q.url, own: true, secrets: secrets(q) }); r.writeHead(302, { Location: `${OTHER}/preview/moved` }); r.end(); return; }
  if (p.startsWith('/pics/')) { r.writeHead(200, { 'Content-Type': 'image/jpeg' }); r.end(p.includes('thumb') ? thumb : picture); return; }
  if (p.startsWith('/dump')) { dumpCalls++; dumpUp ? json(r, [{ id: 1, title: 'Une entrée du dump' }]) : json(r, {}, 503); return; }
  if (p.startsWith('/query')) { seen.push({ url: q.url }); json(r, { title: 'Requête' }); return; }
  if (p.startsWith('/charset/')) { json(r, { title: 'Été' }, 200, 'application/json; charset=utf8'); return; }
  if (p.startsWith('/moved/')) { r.writeHead(302, { Location: `${OTHER}/answer/moved` }); r.end(); return; }
  if (p.startsWith('/refused/')) { r.writeHead(301, { Location: `${OTHER}/answer/refused` }); r.end(); return; }
  if (p.startsWith('/slash/')) { r.writeHead(308, { Location: '/final/' + id }); r.end(); return; }
  if (p.startsWith('/loop/')) { r.writeHead(302, { Location: q.url }); r.end(); return; }
  if (p.startsWith('/final/')) { seen.push({ url: q.url, own: true, secrets: secrets(q) }); json(r, { title: 'Arrivé' }); return; }
  if (p.startsWith('/list/')) {
    const page = new URL(q.url, 'http://x').searchParams.get('page'), items = lists[id] || [];
    if (page) { pagesAsked.push(page); }
    json(r, { items: page ? items.slice((page - 1) * PAGE, page * PAGE) : items });
    return;
  }
  if (down) { json(r, {}, down); return; }
  json(r, { title: 'Titre ' + id, overview: 'Résumé ' + id, date: dates[id] || '2024-04-03', note: ratings[id] ?? 7.5, poster: `${API}/pics/poster.jpg`, thumb: withThumb ? '/pics/thumb.jpg?v=2' : null });
});
const other = await listen((q, r) => {
  const p = q.url.split('?')[0];
  playedOut[p] = (playedOut[p] || 0) + 1;
  if (p.startsWith('/preview/')) { seen.push({ url: q.url, own: false, secrets: secrets(q) }); r.writeHead(200, { 'Content-Type': 'video/mp4' }); r.end('fake video'); return; }
  if (p.startsWith('/answer/')) { seen.push({ url: q.url, own: false, secrets: secrets(q) }); json(r, { title: 'Ailleurs' }, p.endsWith('refused') ? 401 : 200); return; }
  if (p === '/v/stalled.mp4') { r.writeHead(200, { 'Content-Type': 'video/mp4', 'Content-Length': '50000000' }); r.write(Buffer.concat([Buffer.from('000000186674797069736f6d', 'hex'), Buffer.alloc(200000)])); return; }   // then nothing more
  if (p === '/v/mute.mp4' || p === '/v/segment.ts') { return; }                                                       // never answers
  if (p === '/v/stream.m3u8') { r.writeHead(200, { 'Content-Type': 'application/vnd.apple.mpegurl' }); r.end(`#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\n${OTHER}/v/segment.ts\n#EXT-X-ENDLIST\n`); return; }
  r.writeHead(404); r.end();
});
const API = `http://${HOST}:${api.address().port}`, OTHER = `http://${OTHER_HOST || HOST}:${other.address().port}`;

// ---------------------------------------------------------------------------------------------------------- the library
const original = await get(`/Plugins/${PLUGIN}/Configuration`);
const dm = original.Sources.find(s => s.Prefix === 'dm');
const tagOf = item => /\{dm-([\w-]+)\}/.exec((item.Path || '').split('/').pop())?.[1];
const all = (await get(`/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=Series,Season,Episode&IsMissing=false&Fields=Path`)).Items;
const seasons = all.filter(i => i.Type === 'Season' && tagOf(i));
const episodes = all.filter(i => i.Type === 'Episode' && tagOf(i) && i.Path.split('/').pop().split('{').length === 2 && seasons.some(s => s.Id === i.SeasonId));
const serie = all.find(i => i.Type === 'Series' && tagOf(i));
const untagged = all.find(i => i.Type === 'Episode' && i.Path && !/\{/.test(i.Path.split('/').pop()));
if (episodes.length < 6 || !serie || !untagged) { console.error('The bench holds no usable demo library: run ui-test.sh first.'); process.exit(2); }

const map = m => ({ ...m, Title: 'title', Overview: 'overview', PremiereDate: 'date', CommunityRating: 'note', PosterUrl: 'poster', ThumbUrl: 'thumb', BackdropUrl: '', LogoUrl: '', BannerUrl: '', ImagesArray: '' });
const stub = {
  ...dm, BaseUrl: API, ApiKey: 'SECRET-KEY', CustomHeaders: [{ Key: 'X-Private', Value: 'SECRET-HEADER' }], MaxRetries: 0, TimeoutSeconds: 20, AutoDownloadVideos: true,
  VideoEndpoint: '/video/{id}', SourceEndpoint: '/season/{id}', SeriesEndpoint: '/series/{id}', EpisodeListEndpoint: '/list/{id}',
  VideoFieldMappings: map(dm.VideoFieldMappings), SeriesFieldMappings: map(dm.SeriesFieldMappings), SourceFieldMappings: map(dm.SourceFieldMappings),
  EpisodeListMappings: { ...dm.EpisodeListMappings, ItemsPath: 'items', Id: 'id', Title: 'title', IndexNumber: 'number', PreviewUrl: 'preview', VideoUrl: 'video', PageParameter: '' }
};
const settings = { ...original, EnableCache: true, EnableThemeScript: true, MaxParallelDownloads: 3 };
const withStub = (changes = {}, more = []) => ({ ...settings, Sources: [...original.Sources.map(s => s === dm ? { ...stub, ...changes } : s), ...more] });
const jobs = async () => (await get('/CustomMetadata/Downloads')).Items;
const analysed = () => until(async () => !(await get('/CustomMetadata/MissingEpisodes')).Running, 90000);

// files of the people page, put back byte for byte
const peopleFiles = ['people.json', 'people.json.bak', 'episode-cast.json', 'episode-cast.json.bak'].map(f => path.join(DATA, f));
const peopleBefore = peopleFiles.map(f => fs.existsSync(f) ? fs.readFileSync(f) : null);

const cacheFolder = path.join(DATA, 'cache'), cached = () => fs.existsSync(cacheFolder) ? fs.readdirSync(cacheFolder) : [];
const cachedBefore = cached();

// ---------------------------------------------------------------------------------------------------------- the checks
/** Three servers that stop talking, and two downloads waiting behind them. The end is read later, by downloadsEnd */
async function downloadsStart() {
  const season = seasons.find(s => episodes.some(e => e.SeasonId === s.Id));
  lists[tagOf(season)] = [...(lists[tagOf(season)] || []), ...['stalled.mp4', 'mute.mp4', 'stream.m3u8', 'gone1.mp4', 'gone2.mp4'].map((v, i) => ({ id: 'rob' + i, title: 'Absent ' + i, number: 90 + i, video: `${OTHER}/v/${v}` }))];
  await send('POST', '/CustomMetadata/Downloads/Clear');
  await send('POST', '/CustomMetadata/MissingEpisodes/Analyze?full=true');
  const started = await until(async () => { const l = await jobs(); return l.filter(j => ['downloading', 'converting'].includes(j.Status)).length === 3 && l.filter(j => j.Status === 'queued').length >= 2; });
  if (!started) { check('downloads: three running, two waiting', false, JSON.stringify((await jobs()).map(j => [j.Key, j.Status, j.Message]))); return 0; }
  const cancel = await send('POST', '/CustomMetadata/Downloads/Cancel', { Key: 'dm-rob3' }), retry = await send('POST', '/CustomMetadata/Downloads/Retry', { Key: 'dm-rob3' });
  const again = (await jobs()).find(j => j.Key === 'dm-rob3');
  check('downloads: one cancelled while waiting can be asked for again at once', cancel.status < 300 && retry.status < 300 && again?.Status === 'queued', `cancel ${cancel.status}, retry ${retry.status}, ${again?.Status}`);
  return Date.now();
}

async function downloadsEnd(startedAt) {
  if (!startedAt) { return; }
  const end = async (key, ms) => until(async () => { const j = (await jobs()).find(x => x.Key === key); return j && !['queued', 'downloading', 'converting'].includes(j.Status) ? j : null; }, Math.max(1000, startedAt + ms - Date.now()));
  for (const [key, what, ms] of [['dm-rob0', 'stops in the middle', 40000], ['dm-rob1', 'never answers', 40000], ['dm-rob2', 'stops in a stream converted by ffmpeg', 95000]]) {
    const job = await end(key, ms);
    check(`downloads: given up when the server ${what}`, job?.Status === 'failed' && /n'envoie plus rien/.test(job.Message || ''), job ? `${job.Status}: ${job.Message}` : 'still running');
  }
  const waiting = await Promise.all(['dm-rob3', 'dm-rob4'].map(k => end(k, 60000)));
  check('downloads: the ones waiting get their turn, once each', waiting.every(j => j?.Status === 'failed' && /404/.test(j.Message || '')) && playedOut['/v/gone1.mp4'] === 1 && playedOut['/v/gone2.mp4'] === 1,
    `${waiting.map(j => j?.Status + ' ' + j?.Message).join(' | ')} — asked ${playedOut['/v/gone1.mp4']} and ${playedOut['/v/gone2.mp4']} time(s)`);
  const left = fs.readdirSync(MEDIA, { recursive: true }).filter(f => /dm-rob\d/.test(f));
  check('downloads: no partial file left', left.length === 0, left.join(', '));
}

async function datesAndRatings() {
  const dayFirst = /^fr/.test((await get('/System/Configuration')).UICulture);
  const cases = [
    ['2024-04-03', '8.5', /^2024-04-03 00:00/, 8.5], ['2024-04-03T23:30:00-05:00', '8,5', /^2024-04-04 04:30/, 8.5],
    ['25/12/2023', '6,5', /^2023-12-25 00:00/, 6.5, 'fr-FR'], ['03/04/2024', 9, dayFirst ? /^2024-04-03 00:00/ : /^2024-03-04 00:00/, 9]
  ].map((c, i) => ({ episode: episodes[i], text: c[0], note: c[1], date: c[2], rating: c[3], language: c[4] }));
  for (const c of cases) { dates[tagOf(c.episode)] = c.text; ratings[tagOf(c.episode)] = c.note; }
  for (const c of cases) { await refresh('dm-' + tagOf(c.episode), false, c.language); }
  const db = new DatabaseSync(path.join(WORK, 'config/data/jellyfin.db'), { readOnly: true });
  try {
    for (const c of cases) {
      const row = db.prepare('SELECT PremiereDate d, CommunityRating r FROM BaseItems WHERE lower(replace(Id, \'-\', \'\')) = ?').get(c.episode.Id.toLowerCase());
      check(`dates: « ${c.text} » is stored as that day`, c.date.test(row?.d || ''), row?.d);
      check(`ratings: ${JSON.stringify(c.note)} is stored as ${c.rating}`, Math.abs((row?.r ?? 0) - c.rating) < 0.01, String(row?.r));
    }
  } finally { db.close(); }
}

async function images() {
  const target = [serie, episodes[4]];
  const kept = async i => (await get(`/Items/${i.Id}/Images`)).map(x => x.ImageType + ' ' + x.Size + ' ' + x.ImageTag).sort().join(', ');
  const offered = async i => (await get(`/Items/${i.Id}/RemoteImages`)).Images || [];
  const before = [];
  for (const i of target) { await refresh('dm-' + tagOf(i), true); before.push(await kept(i)); }
  check('images: applied while the source answers', before.every(b => /Primary/.test(b) && /Thumb/.test(b)), before.join(' | '));
  const urls = (await offered(target[1])).map(x => x.Url);
  check('images: an address without a host is completed with the source\'s', urls.length > 1 && urls.every(u => u.startsWith(API + '/pics/')), urls.map(u => u.replace(API, '…')).join(', '));
  for (const [what, status] of [['fails', 500], ['answers 404', 404]]) {
    down = status;
    for (const [n, i] of target.entries()) { await refresh('dm-' + tagOf(i), true); const now = await kept(i); check(`images: kept when the source ${what} during a refresh (${i.Type})`, now === before[n], now || 'none left'); }
  }
  // a failed answer must not be remembered as « no image »
  const fresh = episodes[5];
  down = 500;
  await refresh('dm-' + tagOf(fresh), true);   // drops what an earlier run left in the cache
  const nothing = await offered(fresh);
  down = null;
  const back = await offered(fresh);
  check('images: offered again as soon as the source is back', nothing.length === 0 && back.length > 0, `${nothing.length} then ${back.length}`);
  // and an image the source really no longer gives still goes away
  withThumb = false;
  await refresh('dm-' + tagOf(target[0]), true);
  const less = await kept(target[0]);
  check('images: one the source no longer gives is removed', /Primary/.test(less) && !/Thumb/.test(less), less);
  withThumb = true;
}

async function previewHeaders() {
  if (!OTHER_HOST) { console.log('SKIP previews: this machine has a single address, set CM_OTHER_HOST to test the headers sent to another host'); return; }
  const play = async tag => { const r = await call('GET', '/CustomMetadata/Preview/' + episodes.find(e => tagOf(e) === tag).Id); return { status: r.status, text: await r.text() }; };
  const [direct, moved, dead] = episodes.slice(0, 3).map(tagOf);
  const a = await play(direct), first = seen.find(s => s.url === '/preview/direct');
  check('previews: a video on another host gets no key and no private header', a.text === 'fake video' && first?.secrets === '', `HTTP ${a.status}, sent: ${first ? first.secrets || 'nothing' : 'never called'}`);
  const b = await play(moved), own = seen.find(s => s.own), after = seen.find(s => s.url === '/preview/moved');
  check('previews: the source\'s own host does get them', own?.secrets === 'SECRET-KEY SECRET-HEADER', own?.secrets);
  check('previews: they are not carried along by a redirect', b.text === 'fake video' && after?.secrets === '', `HTTP ${b.status}, sent: ${after ? after.secrets || 'nothing' : 'never called'}`);
  const c = await play(dead);
  check('previews: a host that does not answer gives a 404', c.status === 404, 'HTTP ' + c.status);
}

/** The metadata calls carry the key: a redirect must not take it away, and the server's log must not tell it */
async function redirects() {
  const test = async endpoint => (await send('POST', '/CustomMetadata/TestSource', { Source: { ...stub, VideoEndpoint: endpoint }, ItemType: 'video', Id: '12' })).body;
  const at = url => seen.filter(s => s.url === url).pop();
  const same = await test('/slash/{id}');
  check('redirects: followed on the source\'s own host, with the key and the private headers', same.Success === true && at('/final/12')?.secrets === 'SECRET-KEY SECRET-HEADER', `${same.Error || 'answered'}, sent: ${at('/final/12')?.secrets}`);
  const loop = await test('/loop/{id}');
  check('redirects: a loop ends with an error', loop.Success === false && /HTTP 302/.test(loop.Error || ''), loop.Error);
  if (!OTHER_HOST) { console.log('SKIP redirects to another host: this machine has a single address, set CM_OTHER_HOST'); return; }
  const moved = await test('/moved/{id}');
  check('redirects: another host answers, without the key nor the private headers', moved.Success === true && at('/answer/moved')?.secrets === '', `${moved.Error || 'answered'}, sent: ${at('/answer/moved')?.secrets || 'nothing'}`);
  const refused = await test('/refused/{id}');
  check('redirects: when it refuses, the error names it and says what to do', refused.Success === false && (refused.Error || '').includes(OTHER) && /URL de base/.test(refused.Error), refused.Error);
}

const logFolder = path.join(WORK, 'config/log'), logSize = f => fs.statSync(path.join(logFolder, f)).size;
const logBefore = new Map(fs.readdirSync(logFolder).filter(f => /^log_/.test(f)).map(f => [f, logSize(f)]));
async function log() {
  await wait(1500);
  const lines = fs.readdirSync(logFolder).filter(f => /^log_/.test(f)).flatMap(f => fs.readFileSync(path.join(logFolder, f)).subarray(logBefore.get(f) || 0).toString('utf8').split('\n'));
  const told = lines.filter(l => /SECRET/.test(l));
  check('log: neither the key nor a private header is written in it', told.length === 0, `${told.length} line(s), ${(told[0] || '').slice(40, 170)}`);
  check('log: it still says they were sent', lines.some(l => /X-API-Key/.test(l)) && lines.some(l => /X-Private/.test(l)));
}

/** A list longer than the page limit: its beginning must not pass for the whole */
async function longLists() {
  const season = seasons.find(s => episodes.some(e => e.SeasonId === s.Id)), id = tagOf(season);
  const paged = max => ({ ...withStub({ AutoDownloadVideos: false, EpisodeListMappings: { ...stub.EpisodeListMappings, PageParameter: 'page', MaxPages: max } }), CreateVirtualEpisodes: true });
  // read in the database: the API hides them from a user who does not show missing episodes
  const inLibrary = () => { const db = new DatabaseSync(path.join(WORK, 'config/data/jellyfin.db'), { readOnly: true }); try { return db.prepare("SELECT COUNT(*) n FROM BaseItems WHERE IsVirtualItem = 1 AND (Name LIKE 'Page %' OR Name LIKE 'Titre page%')").get().n; } finally { db.close(); } };
  const analyse = async max => {
    await save(paged(max));
    pagesAsked.length = 0;
    await send('POST', '/CustomMetadata/MissingEpisodes/Analyze');
    await wait(500);
    await analysed();
    const report = (await get('/CustomMetadata/MissingEpisodes')).Report || await get('/CustomMetadata/MissingEpisodes');
    return { season: (report.Seasons || []).find(s => s.SeasonId.replace(/-/g, '') === season.Id), virtual: inLibrary() };
  };
  const before = lists[id];
  lists[id] = [...before.filter(x => !/^rob/.test(x.id)), ...Array.from({ length: 8 }, (_, i) => ({ id: 'page' + i, title: 'Page ' + i, number: 200 + i }))];
  const pages = Math.ceil(lists[id].length / PAGE);
  try {
    const whole = await analyse(100);
    check('lists: read to their end', !whole.season?.Error && whole.season?.ApiCount === lists[id].length && whole.virtual === 8, `${whole.season?.ApiCount} of ${lists[id].length}, ${whole.virtual} missing episodes, ${whole.season?.Error || ''}`);
    const cut = await analyse(pages - 1);
    check('lists: one that goes on after the page limit is reported', new RegExp(`continue après ${pages - 1} pages?`).test(cut.season?.Error || ''), cut.season?.Error || `no error, ${cut.season?.ApiCount} episodes counted`);
    check('lists: its missing episodes stay in the library', cut.virtual === 8, `${cut.virtual} of 8 left`);
    const exact = await analyse(pages);
    check('lists: one that ends at the limit is whole', !exact.season?.Error && exact.season?.ApiCount === lists[id].length && exact.virtual === 8, exact.season?.Error || `${exact.season?.ApiCount} of ${lists[id].length}`);
    await save(paged(pages - 1));
    const imported = await send('POST', '/CustomMetadata/Local/ImportEpisodes', { Tag: 'dm-' + id });
    check('lists: its import into a local source says so too', imported.status === 400 && /continue après/.test(String(imported.body)), `HTTP ${imported.status}`);
  } finally { lists[id] = before; }
}

async function sourceTest() {
  const test = async (source, type = 'video') => send('POST', '/CustomMetadata/TestSource', { Source: { ...stub, ...source }, ItemType: type, Id: '12' });
  const relative = await test({});
  check('test: images without a host', relative.status === 200 && !relative.body.Error, `HTTP ${relative.status} ${relative.body.Error || ''}`);
  const charset = await test({ VideoEndpoint: '/charset/{id}' });
  check('test: an unknown charset is read as UTF-8', charset.status === 200 && !charset.body.Error && JSON.stringify(charset.body).includes('Été'), `HTTP ${charset.status} ${charset.body.Error || ''}`);
  const bare = await test({ BaseUrl: 'api.local' });
  check('test: an address without http:// is explained', bare.status === 200 && /http:\/\/ ou https:\/\//.test(bare.body.Error || ''), `HTTP ${bare.status} ${bare.body.Error || ''}`);
  await test({ BaseUrl: API + '/query?key=abc', VideoEndpoint: '/video?id={id}' });
  const url = seen.find(s => s.url.startsWith('/query'))?.url;
  check('test: one « ? » when base and endpoint both have parameters', url === '/query/video?id=12&key=abc', url);
}

async function health() {
  await save(withStub({ BaseUrl: API + '/' }));
  await send('POST', '/CustomMetadata/Diagnostic/Element', { Name: `x {dm-${tagOf(episodes[0])}}.mkv`, Kind: 'episode' });
  const entry = (await get('/CustomMetadata/Sources/Health')).find(h => h.Prefix === 'dm');
  check('health: found under the address as it is saved, with its final /', entry?.BaseUrl === API + '/' && !!entry.LastSuccess, entry?.BaseUrl?.replace(API, '…'));
}

async function dump() {
  const source = { ...stub, Name: 'Dump en panne', Prefix: 'robdump', SourceType: 'Dump', BaseUrl: API + '/dump', MaxRetries: 1, AutoDownloadVideos: false, Dump: { ItemsPath: '', IdPath: 'id', NamePath: 'title' } };
  await save(withStub({}, [source]));
  const times = [];
  for (let i = 0; i < 4; i++) { const from = Date.now(); await (await call('GET', `/Items/${untagged.Id}/RemoteImages`)).text(); times.push(Date.now() - from); }
  check('dump: down, it is asked once and not for every file', dumpCalls === 2 && times.slice(1).every(t => t < 800), `${dumpCalls} calls (one retry), ${times.join(', ')} ms`);
  const failed = await send('POST', '/CustomMetadata/TestSource', { Source: source, ItemType: 'video', Id: '' });
  check('dump: the test button really asks again', dumpCalls === 4 && !!failed.body.Error, `${dumpCalls} calls, ${failed.body.Error}`);
  dumpUp = true;
  const works = await send('POST', '/CustomMetadata/TestSource', { Source: source, ItemType: 'video', Id: '' });
  check('dump: back as soon as it answers', works.status === 200 && !works.body.Error, works.body.Error || '');
}

async function people() {
  const [file, bak, castFile] = peopleFiles;
  const count = f => (f?.Episodes || []).reduce((n, e) => n + (e.Cast || []).length, 0);
  const cast = { Version: 1, Episodes: [{ Key: 'dm-' + tagOf(episodes[0]), Cast: ['a', 'b'].map(c => ({ PersonId: c.repeat(32), Role: 'x', Type: 'Actor' })) }] };
  const directory = { Version: 1, People: [{ Id: 'a'.repeat(32), Name: 'Ada Exemple' }, { Id: 'b'.repeat(32), Name: 'Bob Exemple' }] };
  await send('PUT', '/CustomMetadata/People', directory); await send('PUT', '/CustomMetadata/People', directory);
  check('people: two entries in the cast', count((await send('PUT', '/CustomMetadata/People/EpisodeCast', cast)).body) === 2);
  const good = fs.readFileSync(file), saved = fs.readFileSync(bak);
  fs.writeFileSync(file, good.subarray(0, 60));
  const read = await send('GET', '/CustomMetadata/People'), put = await send('PUT', '/CustomMetadata/People', { Version: 1, People: [] }), putCast = await send('PUT', '/CustomMetadata/People/EpisodeCast', cast);
  check('people: a directory that cannot be read is not shown as empty', read.status === 409 && /people\.json est illisible/.test(String(read.body)), `HTTP ${read.status}`);
  check('people: nothing is saved over it', put.status === 409 && putCast.status === 409 && fs.readFileSync(file).length === 60 && fs.readFileSync(bak).equals(saved), `HTTP ${put.status} and ${putCast.status}`);
  check('people: the casts keep their people', count(JSON.parse(fs.readFileSync(castFile, 'utf8'))) === 2, String(count(JSON.parse(fs.readFileSync(castFile, 'utf8')))));

  const browser = await chromium.launch({ channel: 'chrome' });
  try {
    const page = await browser.newPage();
    await page.goto(`${J}/web/#/login`);
    await page.fill('#txtManualName', 'admin'); await page.fill('#txtManualPassword', 'admin');
    await page.click('.manualLoginForm button[type=submit]');
    await page.waitForFunction(() => !location.hash.includes('login'));
    const names = (await get('/web/ConfigurationPages')).map(p => p.Name);
    await page.goto(`${J}/web/#/configurationpage?name=${encodeURIComponent(names.find(n => /People|Personnes/i.test(n)))}`);
    const text = await page.waitForSelector('#ppItems .pp-empty', { timeout: 15000 }).then(e => e.textContent(), () => '');
    check('people: the page says why, and what to do', /people\.json est illisible, rien n'est enregistré par-dessus\. Restaurez une sauvegarde/.test(text), text);
  } finally { await browser.close(); }

  fs.writeFileSync(file, good);
  check('people: back once the file is', (await get('/CustomMetadata/People')).People?.length === 2);
}

async function clips() {
  const folder = path.join(DATA, 'episode-previews'), stale = path.join(folder, '0'.repeat(32) + '-0.mp4'), away = path.join(MEDIA, '.away');
  const list = () => fs.existsSync(folder) ? fs.readdirSync(folder).filter(f => f.endsWith('.mp4')).sort() : [];
  const run = async () => {
    const task = async () => (await get('/ScheduledTasks')).find(t => t.Key === 'CustomMetadataPreviewClips');
    await call('POST', '/ScheduledTasks/Running/' + (await task()).Id);
    await wait(700);
    await until(async () => (await task()).State === 'Idle', 120000);
  };
  // Clips that look already made (their name says which file they were made from): the demo videos are too short for real ones
  const before = list();
  fs.mkdirSync(folder, { recursive: true });
  for (const e of episodes) {
    const file = fs.statSync(path.join(MEDIA, e.Path.replace(/^\/media\//, '')), { bigint: true });
    const key = createHash('sha256').update(`${e.Path}|${file.size}|${file.mtimeNs / 100n + 621355968000000000n}`).digest('hex').slice(0, 12);
    const clip = path.join(folder, `${e.Id}-${key}.mp4`);
    if (!fs.existsSync(clip)) { fs.writeFileSync(clip, 'x'); }
  }
  await run();
  const built = list();
  fs.writeFileSync(stale, 'x');
  const tops = fs.readdirSync(MEDIA);
  fs.mkdirSync(away);
  try {
    for (const t of tops) { fs.renameSync(path.join(MEDIA, t), path.join(away, t)); }
    await run();
  } finally {
    for (const t of fs.readdirSync(away)) { fs.renameSync(path.join(away, t), path.join(MEDIA, t)); }
    fs.rmdirSync(away);
  }
  const left = list();
  for (const f of left) { if (!before.includes(f) && fs.statSync(path.join(folder, f)).size === 1) { fs.unlinkSync(path.join(folder, f)); } }
  check('clips: kept while the media disk is not mounted', built.length >= episodes.length && built.every(f => left.includes(f)), `${built.length} then ${left.length}`);
  check('clips: the one of an episode that is gone is removed', !fs.existsSync(stale));
}

// ---------------------------------------------------------------------------------------------------------- run
for (const s of seasons) { lists[tagOf(s)] = episodes.filter(e => e.SeasonId === s.Id).map((e, i) => ({ id: tagOf(e), title: tagOf(e), number: i + 1 })); }
for (const [i, url] of [`${OTHER}/preview/direct`, `${API}/preview/own`, `http://${HOST}:9/preview/dead`].entries()) {
  lists[tagOf(seasons.find(s => s.Id === episodes[i].SeasonId))].find(x => x.id === tagOf(episodes[i])).preview = url;
}

const from = Date.now(), wanted = step => !process.env.CM_ONLY || process.env.CM_ONLY.split(',').includes(step.name);
try {
  await save(withStub());
  const downloads = wanted(downloadsStart) ? await downloadsStart() : 0;   // these need about a minute: everything else goes on meanwhile
  for (const step of [previewHeaders, redirects, sourceTest, datesAndRatings, images, dump, health, people].filter(wanted)) {
    try { await step(); } catch (error) { check(step.name + ': ran to its end', false, error.stack.split('\n').slice(0, 2).join(' ')); }
  }
  await downloadsEnd(downloads);
  for (const step of [longLists, log].filter(wanted)) {
    try { await step(); } catch (error) { check(step.name + ': ran to its end', false, error.stack.split('\n').slice(0, 2).join(' ')); }
  }
  if (wanted(clips)) { await clips(); }
} finally {
  for (const j of await jobs()) { if (['queued', 'downloading', 'converting'].includes(j.Status)) { await send('POST', '/CustomMetadata/Downloads/Cancel', { Key: j.Key }); } }
  await send('POST', '/CustomMetadata/Downloads/Clear');
  peopleFiles.forEach((f, i) => { if (peopleBefore[i]) { fs.writeFileSync(f, peopleBefore[i]); } else { fs.rmSync(f, { force: true }); } });
  await save(original);
  await send('POST', '/CustomMetadata/Refresh', { Prefix: 'dm', ReplaceImages: true });
  await wait(500);
  await until(async () => !(await get('/CustomMetadata/Refresh/Status')).Running, 120000);
  await send('POST', '/CustomMetadata/MissingEpisodes/Analyze?full=true');
  await wait(1000);
  await analysed();
  for (const f of cached()) { if (!cachedBefore.includes(f)) { fs.rmSync(path.join(cacheFolder, f), { force: true }); } }   // the stub's answers
  for (const s of [api, other]) { s.close(); s.closeAllConnections(); }
}
check('the configuration is the same as before', JSON.stringify(await get(`/Plugins/${PLUGIN}/Configuration`)) === JSON.stringify(original));
console.log(`${pass} PASS, ${fail} FAIL (${Math.round((Date.now() - from) / 1000)} s)`);
process.exit(fail ? 1 : 0);
