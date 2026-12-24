// What users watched comes back after a file, a season folder or a series folder is renamed (WatchMarksService), and what they
// marked unwatched does not. Makes its own library and users, and removes them.
// Run it on a server just restarted (ui-test.sh --fast): Jellyfin gives a new account the number of a deleted one, and what its
// memory still holds under that number.
// Usage: CM_UI_WORK=<bench folder> node watch-marks.mjs <base_url>
import fs from 'node:fs';

const [J] = process.argv.slice(2), media = process.env.CM_UI_WORK && process.env.CM_UI_WORK + '/media';
if (!J || !media) { console.error('usage: CM_UI_WORK=<bench folder> node watch-marks.mjs <base_url>'); process.exit(2); }
const NAME = 'marques', OTHER = 'marques-autre', D = `${media}/${NAME}`, wait = ms => new Promise(r => setTimeout(r, ms));
let failed = 0;
const check = (name, ok, extra = '') => { if (!ok) { failed++; } console.log(`${ok ? 'PASS' : 'FAIL'} ${name} — ${extra}`); };
const api = async (token, method, url, body) => {
  const r = await fetch(J + url, { method, headers: { 'Content-Type': 'application/json', Authorization: `MediaBrowser Client="t", Device="cli", DeviceId="marks${token ? token.slice(0, 6) : Math.random()}", Version="1"${token ? `, Token="${token}"` : ''}` }, body: body && JSON.stringify(body) });
  const t = await r.text(); if (r.status >= 500) { console.log(method, url, r.status, t.slice(0, 200)); } try { return JSON.parse(t); } catch { return t; }
};
const login = (Username, Pw) => api(null, 'POST', '/Users/AuthenticateByName', { Username, Pw });
const admin = (await login('admin', 'admin')).AccessToken;
const clean = async () => {
  for (const u of (await api(admin, 'GET', '/Users')).filter(u => [NAME, OTHER].includes(u.Name))) { await api(admin, 'DELETE', `/Users/${u.Id}`); }
  await api(admin, 'DELETE', `/Library/VirtualFolders?name=${NAME}&refreshLibrary=true`);
  fs.rmSync(D, { recursive: true, force: true });
};
await clean();
try {
  const source = `${media}/series/Les Aventuriers {dm-aventuriers}`;
  // "Aventuriers" has tags of the bench's own library: a second copy of each video exists there. "Autre" has unknown tags
  fs.cpSync(source, `${D}/Aventuriers {dm-aventuriers}`, { recursive: true });
  const video = fs.readdirSync(source, { recursive: true }).map(f => `${source}/${f}`).find(f => f.endsWith('.mkv'));
  const s1 = `${D}/Autre {dm-mk}/Season 01 {dm-mks}`; fs.mkdirSync(s1, { recursive: true });
  for (const n of [1, 2, 3, 4, 5]) { fs.copyFileSync(video, `${s1}/E0${n} {dm-mk${n}}.mkv`); }
  fs.copyFileSync(video, `${s1}/E08 sans.mkv`);
  await api(admin, 'POST', `/Library/VirtualFolders?name=${NAME}&collectionType=tvshows&refreshLibrary=true`, { LibraryOptions: { PathInfos: [{ Path: `/media/${NAME}` }] } });
  for (const n of [NAME, OTHER]) { await api(admin, 'POST', '/Users/New', { Name: n, Password: n }); }
  const [me, other] = [await login(NAME, NAME), await login(OTHER, OTHER)];
  const items = async (who = me, type = 'Episode', all = false) => (await api(who.AccessToken, 'GET', `/Items?userId=${who.User.Id}&Recursive=true&IncludeItemTypes=${type}&Fields=Path&Limit=5000`)).Items.filter(i => all || i.Path?.startsWith(`/media/${NAME}/`));
  const state = async (id, body) => api(me.AccessToken, 'POST', `/UserItems/${id}/UserData?userId=${me.User.Id}`, body);
  const by = (list, tag) => list.find(i => i.Path.includes(`{dm-${tag}}`));
  const until = async (what, seconds = 90) => { for (let i = 0; i < seconds; i++) { if (await what()) { return true; } await wait(1000); } return false; };
  // the library is scanned again, then the plugin's task runs (it runs by itself 20 s after a change: checked once below)
  const task = async key => (await api(admin, 'GET', '/ScheduledTasks')).find(t => t.Key === key);
  const run = async key => { const t = await task(key); await api(admin, 'POST', `/ScheduledTasks/Running/${t.Id}`); await wait(700); await until(async () => (await task(key)).State === 'Idle'); };
  const rename = async pairs => {
    for (const [a, b] of pairs) { fs.renameSync(`${D}/${a}`, `${D}/${b}`); }
    await run('RefreshLibrary');
    return items();
  };
  const watched = async list => { list = list || await items(); return list.filter(i => i.UserData.Played).map(i => i.Path.match(/\{dm-(\w+)\}\.mkv/)?.[1] || 'sans').sort().join(' '); };

  await until(async () => (await items()).length === 13); await run('RefreshLibrary');
  let list = await items();
  const first = list.length; check('the library is there', first === 13, first);
  // Jellyfin gives a new account the number of a deleted one, and its states still in memory until a restart
  for (const who of [me, other]) {
    for (const i of [...await items(who, 'Episode', true), ...await items(who, 'Series', true)].filter(i => i.UserData.Played || i.UserData.IsFavorite || i.UserData.PlaybackPositionTicks)) {
      await api(who.AccessToken, 'POST', `/UserItems/${i.Id}/UserData?userId=${who.User.Id}`, { Played: false, IsFavorite: false, PlaybackPositionTicks: 0, PlayCount: 0 });
    }
  }
  for (const i of list.filter(i => !/mk[345]\}/.test(i.Path))) { await api(me.AccessToken, 'POST', `/UserPlayedItems/${i.Id}?userId=${me.User.Id}&datePlayed=2026-03-05T10:00:00Z`); }
  await state(by(list, 'mk3').Id, { PlaybackPositionTicks: 20000000, LastPlayedDate: '2026-04-01T10:00:00Z' });
  await state(by(list, 'mk4').Id, { IsFavorite: true });
  await state((await items(me, 'Series')).find(i => i.Path.includes('dm-mk')).Id, { IsFavorite: true });
  await wait(4500);
  await run('CustomMetadataWatchHistory');   // the files without a tag are known once read
  const start = await watched();

  // 1. a season folder and a series folder, without touching the plugin's task: it wakes up by itself
  await rename([['Aventuriers {dm-aventuriers}/Saison 2023 {dm-a3}', 'Aventuriers {dm-aventuriers}/Année 2023 {dm-a3}'], ['Autre {dm-mk}', 'Autre titre {dm-mk}']]);
  const kept = start.replace(' sans', '').replace('sans ', '');
  const lost = await watched();
  check('without the plugin some would be lost', lost.length < start.length, `${start} → ${lost}`);
  const woke = await until(async () => { const w = (await watched()).split(' '); return kept.split(' ').every(t => w.includes(t)); }, 60);
  await until(async () => (await items()).find(i => i.Path.includes('sans')).UserData.Played, 15);   // a moment later: its content is read first
  list = await items();
  const now = await watched(list);
  check('a season and a series folder renamed: watched again by itself', woke && kept.split(' ').every(t => now.split(' ').includes(t)), now);
  check('… with its date and count', by(list, 'mk1').UserData.LastPlayedDate?.startsWith('2026-03-05T10:00') && by(list, 'mk1').UserData.PlayCount === 1, JSON.stringify(by(list, 'mk1').UserData));
  check('… its resume point', by(list, 'mk3').UserData.PlaybackPositionTicks === 20000000 && !by(list, 'mk3').UserData.Played, by(list, 'mk3').UserData.PlaybackPositionTicks);
  check('… its heart, and the series’', by(list, 'mk4').UserData.IsFavorite && (await items(me, 'Series')).find(i => i.Path.includes('dm-mk}')).UserData.IsFavorite);
  check('what was never watched stays so', !by(list, 'mk5').UserData.Played && !by(list, 'mk4').UserData.Played);
  check('without a tag: by its content', list.find(i => i.Path.includes('sans')).UserData.Played);
  const elsewhere = (await items(me, 'Episode', true)).filter(i => i.UserData.Played && !i.Path?.startsWith(`/media/${NAME}/`));
  check('the other copies of the videos are left alone', !elsewhere.length, elsewhere.map(i => i.Path).join());
  // read in the database (the year in review), and in the plugin's own file: the web API may still show a deleted account's states
  const year = (await api(other.AccessToken, 'GET', '/CustomMetadata/Discover/Year?year=2026&zone=UTC')).Stats;
  const file = fs.readdirSync(`${process.env.CM_UI_WORK}/config/plugins`).map(d => `${process.env.CM_UI_WORK}/config/plugins/${d}/watch-marks/${other.User.Id}.json`).find(f => fs.existsSync(f));
  const marks = file ? JSON.parse(fs.readFileSync(file)).filter(m => m.Played || m.Position || m.Favorite) : [];
  check('another user gets nothing', year.Items === 0 && !marks.length, `${year.Items} watched, ${marks.length} marks`);

  // 2. unwatched on purpose, then renamed; a whole season at once too; renamed a second time, to the first name for one
  await api(me.AccessToken, 'DELETE', `/UserPlayedItems/${by(list, 'mk1').Id}?userId=${me.User.Id}`);
  const season = (await items(me, 'Season')).find(i => i.Path.includes('dm-a1}'));
  await api(me.AccessToken, 'DELETE', `/UserPlayedItems/${season.Id}?userId=${me.User.Id}`);
  await wait(4500);
  await rename([['Autre titre {dm-mk}', 'Autre {dm-mk}'], ['Aventuriers {dm-aventuriers}', 'Les aventuriers {dm-aventuriers}']]);
  await run('CustomMetadataWatchHistory'); list = await items();
  const second = await watched(list);
  check('renamed again: still watched', ['mk2', 'a2v1', 'a3v1', 'a3v2'].every(t => second.split(' ').includes(t)), second);
  check('unwatched on purpose: stays unwatched', !/mk1|a1v/.test(second), second);

  // 3. renamed, watched further, then renamed: the latest viewing wins
  await state(by(list, 'mk3').Id, { PlaybackPositionTicks: 30000000, LastPlayedDate: '2026-05-01T10:00:00Z' }); await wait(4500);
  await rename([['Autre {dm-mk}/Season 01 {dm-mks}', 'Autre {dm-mk}/Season 1 {dm-mks}']]);
  await run('CustomMetadataWatchHistory'); list = await items();
  check('the resume point is the latest one', by(list, 'mk3').UserData.PlaybackPositionTicks === 30000000, by(list, 'mk3').UserData.PlaybackPositionTicks);

  // unwatched again a moment after a rename, before the plugin came by; then renamed once more
  await rename([['Autre {dm-mk}/Season 1 {dm-mks}', 'Autre {dm-mk}/S1 {dm-mks}']]); list = await items();
  await api(me.AccessToken, 'DELETE', `/UserPlayedItems/${by(list, 'mk2').Id}?userId=${me.User.Id}`); await wait(4500);
  await run('CustomMetadataWatchHistory');
  await rename([['Autre {dm-mk}/S1 {dm-mks}', 'Autre {dm-mk}/Season 001 {dm-mks}']]); await run('CustomMetadataWatchHistory'); list = await items();
  check('unwatched just after a rename: stays unwatched', !by(list, 'mk2').UserData.Played, await watched(list));
  await api(me.AccessToken, 'POST', `/UserPlayedItems/${by(list, 'mk2').Id}?userId=${me.User.Id}`); await wait(4500);

  // 4. taken away, then put back under another name
  fs.renameSync(`${D}/Autre {dm-mk}`, `${media}/.marques-parked`); await run('RefreshLibrary'); await run('CustomMetadataWatchHistory');
  const away = (await items()).some(i => i.Path.includes('dm-mk'));
  fs.renameSync(`${media}/.marques-parked`, `${D}/Revenu {dm-mk}`); await run('RefreshLibrary'); await run('CustomMetadataWatchHistory'); list = await items();
  check('removed, then back under another name', !away && by(list, 'mk2')?.UserData.Played && !by(list, 'mk1').UserData.Played, await watched(list));
  const before = JSON.stringify(list.map(i => i.UserData)); await run('CustomMetadataWatchHistory');
  check('a further pass changes nothing', JSON.stringify((await items()).map(i => i.UserData)) === before);
  check('nothing is there twice', new Set(list.map(i => i.Path)).size === list.length && list.length === first, list.length);
} finally { fs.rmSync(`${media}/.marques-parked`, { recursive: true, force: true }); await clean(); }
console.log(failed ? `${failed} FAIL` : 'ALL PASS');
process.exit(failed ? 1 : 0);
