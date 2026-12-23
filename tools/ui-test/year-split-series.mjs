// The year in review counts every episode Jellyfin says was watched, also those of a series spread over two folders that the
// library merges into one (Jellyfin lists such a series once). Makes its own library and user, and removes them.
// Usage: CM_UI_WORK=<bench folder> node year-split-series.mjs <base_url>
import fs from 'node:fs';

const [J] = process.argv.slice(2), media = process.env.CM_UI_WORK && process.env.CM_UI_WORK + '/media';
if (!J || !media) { console.error('usage: CM_UI_WORK=<bench folder> node year-split-series.mjs <base_url>'); process.exit(2); }
const NAME = 'bilan-reparti', wait = ms => new Promise(r => setTimeout(r, ms));
let failed = 0;
const check = (name, ok, extra) => { if (!ok) { failed++; } console.log(`${ok ? 'PASS' : 'FAIL'} ${name} — ${extra}`); };
const api = async (token, method, url, body) => {
  const r = await fetch(J + url, { method, headers: { 'Content-Type': 'application/json', Authorization: `MediaBrowser Client="t", Device="cli", DeviceId="split${token ? token.slice(0, 6) : ''}", Version="1"${token ? `, Token="${token}"` : ''}` }, body: body && JSON.stringify(body) });
  const t = await r.text(); try { return JSON.parse(t); } catch { return t; }
};
const login = async (Username, Pw) => api(null, 'POST', '/Users/AuthenticateByName', { Username, Pw });
const admin = (await login('admin', 'admin')).AccessToken;
const folders = ['a', 'b'].map(f => `${media}/${NAME}-${f}`);
const clean = async () => {
  for (const u of (await api(admin, 'GET', '/Users')).filter(u => u.Name === NAME)) { await api(admin, 'DELETE', `/Users/${u.Id}`); }
  await api(admin, 'DELETE', `/Library/VirtualFolders?name=${NAME}&refreshLibrary=true`);
  folders.forEach(f => fs.rmSync(f, { recursive: true, force: true }));
};
await clean();
try {
  const some = (await api(admin, 'GET', '/Items?Recursive=true&IncludeItemTypes=Episode&Fields=Path&Limit=50')).Items.find(i => i.Path?.startsWith('/media/'));
  const video = some.Path.replace(/^\/media/, media), ext = video.slice(video.lastIndexOf('.'));
  folders.forEach((f, n) => {
    const season = `${f}/Série répartie {dm-reparti}/Season 0${n + 1}`; fs.mkdirSync(season, { recursive: true });
    for (let e = 1; e <= 3; e++) { fs.copyFileSync(video, `${season}/Série répartie S0${n + 1}E0${e}${ext}`); }
  });
  await api(admin, 'POST', `/Library/VirtualFolders?name=${NAME}&collectionType=tvshows&refreshLibrary=true`, { LibraryOptions: { EnableAutomaticSeriesGrouping: true, PathInfos: folders.map(f => ({ Path: f.replace(media, '/media') })) } });
  await api(admin, 'POST', '/Users/New', { Name: NAME, Password: NAME });
  const me = await login(NAME, NAME), T = me.AccessToken, U = me.User.Id;
  const mine = async type => (await api(T, 'GET', `/Items?userId=${U}&Recursive=true&IncludeItemTypes=${type}&Fields=Path&Limit=5000`)).Items.filter(i => i.Path?.includes(NAME));
  let eps = []; for (let i = 0; i < 60 && eps.length < 6; i++) { await wait(1000); eps = await mine('Episode'); }
  let listed; for (let i = 0; i < 20 && listed !== 1; i++) { await wait(1000); listed = (await mine('Series')).length; }
  check('the case is there: two series, one listed', listed === 1 && new Set(eps.map(e => e.SeriesId)).size === 2, `${listed} listed, ${eps.length} episodes`);
  for (const e of eps) { await api(T, 'POST', `/UserPlayedItems/${e.Id}?userId=${U}`); }
  const year = new Date().getUTCFullYear();
  let stats; for (let i = 0; i < 90 && stats?.Items !== eps.length; i++) { await wait(1000); stats = (await api(T, 'GET', `/CustomMetadata/Discover/Year?year=${year}&zone=UTC`)).Stats; }
  check('every episode counts', stats.Items === eps.length, `${stats.Items} / ${eps.length}`);
  check('all their time counts', stats.Ticks === eps.reduce((n, e) => n + e.RunTimeTicks, 0), stats.Ticks);
} finally { await clean(); }
console.log(failed ? `${failed} FAIL` : 'ALL PASS');
process.exit(failed ? 1 : 0);
