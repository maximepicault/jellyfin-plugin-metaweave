// The task « Retrouver les « vu » perdus » (WatchRepairService): states lost by a rename while the plugin had no mark of them come
// back when a single episode can be theirs, and only then. Makes its own library and user, and removes them.
// Run it on a server just restarted (ui-test.sh --fast), as watch-marks.mjs.
// Usage: CM_UI_WORK=<bench folder> node watch-repair.mjs <base_url>
import fs from 'node:fs';

const [J] = process.argv.slice(2), media = process.env.CM_UI_WORK && process.env.CM_UI_WORK + '/media';
if (!J || !media) { console.error('usage: CM_UI_WORK=<bench folder> node watch-repair.mjs <base_url>'); process.exit(2); }
const NAME = 'reparation', D = `${media}/${NAME}`, wait = ms => new Promise(r => setTimeout(r, ms));
let failed = 0;
const check = (name, ok, extra = '') => { if (!ok) { failed++; } console.log(`${ok ? 'PASS' : 'FAIL'} ${name} — ${extra}`); };
const api = async (token, method, url, body) => {
  const r = await fetch(J + url, { method, headers: { 'Content-Type': 'application/json', Authorization: `MediaBrowser Client="t", Device="cli", DeviceId="repair${token ? token.slice(0, 6) : ''}", Version="1"${token ? `, Token="${token}"` : ''}` }, body: body && JSON.stringify(body) });
  const t = await r.text(); try { return JSON.parse(t); } catch { return t; }
};
const login = (Username, Pw) => api(null, 'POST', '/Users/AuthenticateByName', { Username, Pw });
const admin = (await login('admin', 'admin')).AccessToken;
const clean = async () => {
  for (const u of (await api(admin, 'GET', '/Users')).filter(u => u.Name === NAME)) { await api(admin, 'DELETE', `/Users/${u.Id}`); }
  await api(admin, 'DELETE', `/Library/VirtualFolders?name=${NAME}&refreshLibrary=true`);
  fs.rmSync(D, { recursive: true, force: true });
};
await clean();
try {
  // the seasons get their numbers from the source, after Jellyfin looked for the old states: that is what loses them
  fs.cpSync(`${media}/series/Les Aventuriers {dm-aventuriers}`, `${D}/Avant {dm-aventuriers}`, { recursive: true });
  await api(admin, 'POST', `/Library/VirtualFolders?name=${NAME}&collectionType=tvshows&refreshLibrary=true`, { LibraryOptions: { PathInfos: [{ Path: `/media/${NAME}` }] } });
  await api(admin, 'POST', '/Users/New', { Name: NAME, Password: NAME });
  const me = await login(NAME, NAME), T = me.AccessToken, U = me.User.Id;
  const video = `${process.env.CM_UI_WORK}/clip.mkv`;
  fs.copyFileSync(`${media}/series/Les Aventuriers {dm-aventuriers}/Saison 2023 {dm-a3}/E01 Pilote {dm-a3v1}.mkv`, video);
  const items = async () => (await api(T, 'GET', `/Items?userId=${U}&Recursive=true&IncludeItemTypes=Episode&Fields=Path&Limit=5000`)).Items.filter(i => i.Path?.startsWith(`/media/${NAME}/`));
  const code = i => i.Path.match(/\{dm-(\w+)\}\.mkv/)?.[1] || i.Path.match(/([^/]+)\.mkv$/)[1].replace(/^E\d+ /, '');
  const watched = async () => (await items()).filter(i => i.UserData.Played).map(code).sort().join(', ');
  const until = async (what, seconds = 90) => { for (let i = 0; i < seconds; i++) { if (await what()) { return true; } await wait(1000); } return false; };
  const task = async key => (await api(admin, 'GET', '/ScheduledTasks')).find(t => t.Key === key);
  const run = async key => { const t = await task(key); await api(admin, 'POST', `/ScheduledTasks/Running/${t.Id}`); await wait(700); await until(async () => (await task(key)).State === 'Idle'); };
  await until(async () => (await items()).length === 7); await run('RefreshLibrary');
  // see watch-marks.mjs: what Jellyfin's memory still holds under a deleted account's number
  for (const i of (await items()).filter(i => i.UserData.Played)) { await api(T, 'DELETE', `/UserPlayedItems/${i.Id}?userId=${U}`); }
  const mark = async (name, m = 'POST') => api(T, m, `/UserPlayedItems/${(await items()).find(i => code(i) === name).Id}?userId=${U}${m === 'POST' ? '&datePlayed=2026-02-03T10:00:00Z' : ''}`);
  // a1: season 2024, a2: the extras, numbered 1 or not at all, a3: season 2023; a1v2 is never watched
  for (const n of ['a1v1', 'a1v3', 'a2v1', 'a3v1', 'a3v2']) { await mark(n); }
  await wait(4500);
  const before = await watched();
  // as before the plugin kept anything
  const marks = fs.readdirSync(`${process.env.CM_UI_WORK}/config/plugins`).map(d => `${process.env.CM_UI_WORK}/config/plugins/${d}/watch-marks/${U}.json`).find(f => fs.existsSync(f));
  fs.rmSync(marks);
  fs.renameSync(`${D}/Avant {dm-aventuriers}`, `${D}/Après {dm-aventuriers}`);
  // two episodes swap their numbers, a third one takes a new one: only their tags say which is which
  const s24 = `${D}/Après {dm-aventuriers}/Saison 2024 {dm-a1}`;
  fs.renameSync(`${s24}/E01 Le départ {dm-a1v1}.mkv`, `${s24}/E02 Le départ {dm-a1v1}.mkv`); fs.renameSync(`${s24}/E02 Premier bivouac {dm-a1v2}.mkv`, `${s24}/E01 Premier bivouac {dm-a1v2}.mkv`);
  fs.renameSync(`${s24}/E03 La crevasse {dm-a1v3}.mkv`, `${s24}/E117 La crevasse {dm-a1v3}.mkv`);
  // a copy of a watched episode, under another name
  fs.copyFileSync(`${D}/Après {dm-aventuriers}/Saison 2023 {dm-a3}/E01 Pilote {dm-a3v1}.mkv`, `${D}/Après {dm-aventuriers}/Saison 2023 {dm-a3}/E01 Pilote bis {dm-a3v1}.mkv`);
  await run('RefreshLibrary'); await wait(1000);
  const lost = await watched();
  check('the case is there: a rename lost some', ['a1v1', 'a1v3', 'a3v1', 'a3v2'].every(n => before.includes(n) && !lost.includes(n)), `${before} → ${lost || 'none'}`);
  await mark('a3v2'); await mark('a3v2', 'DELETE');
  await run('CustomMetadataWatchRepair');
  const list = await items(), back = await watched(), one = list.find(i => code(i) === 'a1v1').UserData;
  check('given back by tag, whatever the numbers became', back === 'a1v1, a1v3, a2v1, a3v1', back);
  check('… with the date and the count', one.LastPlayedDate?.startsWith('2026-02-03T10:00') && one.PlayCount === 1, one.LastPlayedDate);
  check('never watched: still not, though it has the number of a watched one', !back.includes('a1v2') && !back.includes('Sans identifiant'));
  check('marked unwatched since: still not', !back.includes('a3v2'));
  check('the copy gets nothing', !list.find(i => i.Path.includes('Pilote bis')).UserData.Played);
  const elsewhere = (await api(T, 'GET', '/CustomMetadata/Discover/Year?year=2026&zone=UTC')).Stats;
  const others = (await api(T, 'GET', `/Items?userId=${U}&Recursive=true&IncludeItemTypes=Episode&Fields=Path&Limit=5000`)).Items.filter(i => i.UserData.Played && !i.Path?.includes(`/${NAME}/`));
  check('nothing given to the other copies', elsewhere.Items === 4 && !others.length, `${elsewhere.Items} ${others.map(i => i.Path)}`);
  const said = (await api(admin, 'GET', '/System/ActivityLog/Entries?limit=30')).Items.find(e => e.Name.includes(NAME) && e.Type === 'CustomMetadataWatchRepair');
  check('the dashboard says so', said?.Name.endsWith(': 4') && !said.ShortOverview, `${said?.Name} / ${said?.ShortOverview}`);
  await run('CustomMetadataWatchRepair');
  check('a second run changes nothing', await watched() === back);

  // a tag added to the folder of a series: its former name is a likely one
  fs.renameSync(`${D}/Après {dm-aventuriers}`, `${D}/Qzxwv tournage`); await run('RefreshLibrary'); await until(async () => (await items()).some(i => i.Path.includes('Qzxwv tournage')));
  for (const i of (await items()).filter(i => i.UserData.Played)) { await api(T, 'DELETE', `/UserPlayedItems/${i.Id}?userId=${U}`); }
  // another series: no tag at first, and names that say which is which, or do not
  const Z = `${D}/Zqxw`, file = f => { fs.mkdirSync(`${Z}/${f.split('/')[0]}`, { recursive: true }); fs.copyFileSync(video, `${Z}/${f}.mkv`); };
  ['Saison 1/E05 Le grand voyage', 'Saison 1/E07 Coulisses', 'Saison 1/E03 Une nuit blanche', 'Saison 1/E04 Jamais regardé'].forEach(file);
  const had = (await items()).length; await run('RefreshLibrary'); await until(async () => (await items()).length === had + 4);
  await mark('a1v2'); await mark('Le grand voyage'); await mark('Coulisses'); await mark('Une nuit blanche'); await wait(4500); fs.rmSync(marks, { force: true });
  fs.mkdirSync(`${Z}/Saison 2`);
  fs.renameSync(`${Z}/Saison 1/E05 Le grand voyage.mkv`, `${Z}/Saison 2/E12 Le grand voyage {dm-zz1}.mkv`);   // a tag, another season, another number
  fs.renameSync(`${Z}/Saison 1/E03 Une nuit blanche.mkv`, `${Z}/Saison 2/E05 Une nuit blanche.mkv`);            // still no tag
  fs.renameSync(`${Z}/Saison 1/E07 Coulisses.mkv`, `${Z}/Saison 1/E08 Coulisses.mkv`); fs.copyFileSync(video, `${Z}/Saison 2/E09 Coulisses.mkv`);
  fs.renameSync(`${Z}/Saison 1/E04 Jamais regardé.mkv`, `${Z}/Saison 1/E05 Jamais regardé.mkv`);                // takes the number of a watched one
  fs.renameSync(`${D}/Qzxwv tournage`, `${D}/Qzxwv tournage {dm-aventuriers}`); await run('RefreshLibrary'); await wait(1000);
  // renamed long ago: nothing in the logs any more (the open one goes on without a name)
  const logs = `${process.env.CM_UI_WORK}/config/log`; fs.readdirSync(logs).forEach(f => fs.rmSync(`${logs}/${f}`));
  const gone = await watched(); await run('CustomMetadataWatchRepair'); const named = await watched();
  check('a tag added to a series folder: given back', !gone.includes('a1v2') && (await watched()).includes('a1v2') && !(await watched()).includes('a3v2'), `${gone || 'none'} → ${await watched()}`);
  check('by its name: another season, another number, a tag added', !gone.includes('zz1') && named.includes('zz1'), named);
  check('by its name, still without a tag', !gone.includes('Une nuit') && named.includes('Une nuit blanche'));
  check('two episodes of one name: left alone', !named.includes('Coulisses'));
  check('the number of a watched one is not enough', !named.includes('Jamais'));
} finally { await clean(); }
console.log(failed ? `${failed} FAIL` : 'ALL PASS');
process.exit(failed ? 1 : 0);
