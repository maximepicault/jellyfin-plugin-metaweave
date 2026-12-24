// What users watched follows a file whose name, folder and tag all changed, by its content (MediaPrints, WatchMarksService), and does
// not go to a copy or to something else; also after the plugin cut a passage out of it. Makes its own library and user, and removes
// them. Needs ffmpeg.
// Run it on a server just restarted (ui-test.sh --fast), as watch-marks.mjs.
// Usage: CM_UI_WORK=<bench folder> node watch-prints.mjs <base_url>
import fs from 'node:fs';
import { randomBytes } from 'node:crypto';
import { execFileSync } from 'node:child_process';

const [J] = process.argv.slice(2), work = process.env.CM_UI_WORK;
if (!J || !work) { console.error('usage: CM_UI_WORK=<bench folder> node watch-prints.mjs <base_url>'); process.exit(2); }
const NAME = 'empreintes', D = `${work}/media/${NAME}`, wait = ms => new Promise(r => setTimeout(r, ms));
let failed = 0;
const check = (name, ok, extra = '') => { if (!ok) { failed++; } console.log(`${ok ? 'PASS' : 'FAIL'} ${name} — ${extra}`); };
const api = async (token, method, url, body) => {
  const r = await fetch(J + url, { method, headers: { 'Content-Type': 'application/json', Authorization: `MediaBrowser Client="t", Device="cli", DeviceId="prints${token ? token.slice(0, 6) : ''}", Version="1"${token ? `, Token="${token}"` : ''}` }, body: body && JSON.stringify(body) });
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
  const clip = fs.readFileSync(`${work}/media/series/Les Aventuriers {dm-aventuriers}/Saison 2023 {dm-a3}/E01 Pilote {dm-a3v1}.mkv`);
  const S = `${D}/Vrac/Season 1`; fs.mkdirSync(S, { recursive: true });
  // each one its own content, but for the copies
  const put = (name, bytes = randomBytes(5000)) => fs.writeFileSync(`${S}/${name}.mkv`, Buffer.concat([clip, bytes])), same = [1, 2].map(() => randomBytes(5000));
  put('E01 rien'); put('E02 change {dm-w2}'); put('E03 perd {dm-w3}'); put('E04 gagne'); put('E05 cœur'); put('E06 retiré'); put('E07 retouché');
  put('E08 copie vue {dm-w8}', same[0]); put('E09 copie ancienne {dm-w9}', same[0]);
  put('E10 jumeau vu {dm-w10}', same[1]); put('E11 jumeau pas vu {dm-w11}', same[1]);
  put('E12 jamais vu');
  // long enough for a real cut by the plugin (CutService); a different sound each
  for (const [n, tone] of [['E13 intro coupée', 440], ['E14 coupe annulée', 550], ['E15 coupé aussi', 660]]) {
    execFileSync('ffmpeg', ['-v', 'error', '-y', '-f', 'lavfi', '-i', 'testsrc=s=320x180:r=25:d=60', '-f', 'lavfi', '-i', `sine=f=${tone}:d=60`, '-c:v', 'libx264', '-preset', 'ultrafast', '-g', '25', '-c:a', 'aac', `${S}/${n}.mkv`]);
  }
  await api(admin, 'POST', `/Library/VirtualFolders?name=${NAME}&collectionType=tvshows&refreshLibrary=true`, { LibraryOptions: { PathInfos: [{ Path: `/media/${NAME}` }], TypeOptions: ['Series', 'Season', 'Episode'].map(Type => ({ Type, MetadataFetchers: [], ImageFetchers: [] })) } });
  await api(admin, 'POST', '/Users/New', { Name: NAME, Password: NAME });
  const me = await login(NAME, NAME), T = me.AccessToken, U = me.User.Id;
  const items = async () => (await api(T, 'GET', `/Items?userId=${U}&Recursive=true&IncludeItemTypes=Episode&Fields=Path&Limit=5000`)).Items.filter(i => i.Path?.startsWith(`/media/${NAME}/`));
  const named = async n => (await items()).find(i => i.Path.includes(n));
  const until = async (what, seconds = 60) => { for (let i = 0; i < seconds * 2; i++) { if (await what()) { return true; } await wait(500); } return false; };
  const task = async key => (await api(admin, 'GET', '/ScheduledTasks')).find(t => t.Key === key);
  const run = async key => { const t = await task(key); await api(admin, 'POST', `/ScheduledTasks/Running/${t.Id}`); await wait(700); await until(async () => (await task(key)).State === 'Idle'); };
  const seen = async () => (await items()).filter(i => i.UserData.Played).map(i => i.Path.split('/').pop()).sort().join(', ');
  await until(async () => (await items()).length === 15); await run('RefreshLibrary');
  for (const i of (await items()).filter(i => i.UserData.Played || i.UserData.IsFavorite)) { await api(T, 'POST', `/UserItems/${i.Id}/UserData?userId=${U}`, { Played: false, IsFavorite: false, PlaybackPositionTicks: 0, PlayCount: 0 }); }
  await run('CustomMetadataWatchHistory');   // the files are read
  const file = fs.readdirSync(`${work}/config/plugins`).map(d => `${work}/config/plugins/${d}/media-prints.json`).find(f => fs.existsSync(f));
  const prints = () => Object.fromEntries(Object.entries(JSON.parse(fs.readFileSync(file)).Files).filter(([p]) => p.includes(`/${NAME}/`)).map(([p, f]) => [p.split('/').pop().slice(0, 3), f.Print]));
  const first = prints();
  check('every file has a print, the same for copies only', Object.keys(first).length === 15 && new Set(Object.values(first)).size === 13 && first.E08 === first.E09 && first.E10 === first.E11, JSON.stringify(first.E01));
  for (const n of ['E01', 'E02', 'E03', 'E04', 'E06', 'E07', 'E08', 'E10', 'E13', 'E14', 'E15']) { await api(T, 'POST', `/UserPlayedItems/${(await named(n)).Id}?userId=${U}&datePlayed=2026-03-05T10:00:00Z`); }
  await api(T, 'POST', `/UserItems/${(await named('E05')).Id}/UserData?userId=${U}`, { IsFavorite: true, PlaybackPositionTicks: 20000000, LastPlayedDate: '2026-04-01T10:00:00Z' });
  await wait(4500); await api(T, 'DELETE', `/UserPlayedItems/${(await named('E06')).Id}?userId=${U}`); await wait(4500);
  // a passage cut out: same path, other content; renamed after the plugin saw it
  put('E07 retouché'); await run('CustomMetadataWatchHistory');
  check('a file changed in place is read again', prints().E07 !== first.E07 && prints().E01 === first.E01);

  // cut with the plugin's own tool, two in a row, one put back; then renamed without waiting
  const C = '/CustomMetadata/Intros/FileCut', idle = () => until(async () => { const o = await api(admin, 'GET', C); return !o.Queue.length && o.Job?.State !== 'running'; });
  const original = Object.fromEntries(['E13', 'E14', 'E15'].map(n => [n, fs.statSync(`${S}/${fs.readdirSync(S).find(f => f.startsWith(n))}`).size]));
  const cut = async n => { const r = await api(admin, 'POST', C, { EpisodeId: (await named(n)).Id, Start: 5, End: 20, Mode: 'fast' }); if (!r.Job) { console.log(n, r); } };
  await cut('E14'); await idle();
  const undo = (await api(admin, 'GET', C)).Pending.find(p => p.Path?.includes('E14') || JSON.stringify(p).includes('E14'));
  await until(() => prints().E14 !== first.E14, 5);
  const between = prints().E14;
  await api(admin, 'POST', `${C}/${undo?.Id}/Restore`);
  await cut('E13'); await cut('E15'); await idle();
  const quick = await until(() => { const p = prints(); return p.E13 !== first.E13 && p.E15 !== first.E15 && p.E14 === first.E14; }, 8);
  const size = n => fs.statSync(`${S}/${fs.readdirSync(S).find(f => f.startsWith(n) && f.endsWith('.mkv'))}`).size;
  check('really cut by the plugin, one put back', size('E13') < original.E13 && size('E15') < original.E15 && size('E14') === original.E14, `${original.E13} → ${size('E13')}`);
  check('read again right after each cut, and after the restore', quick && between !== first.E14);
  // validated: nothing is left waiting
  for (const p of (await api(admin, 'GET', C)).Pending.filter(p => /E1[35]/.test(JSON.stringify(p)))) { await api(admin, 'POST', `${C}/${p.Id}/Validate`); }
  check('no cut left waiting', !(await api(admin, 'GET', C)).Pending.length && !fs.readdirSync(S).some(f => f.endsWith('.intro-original')));

  const N = `${D}/Rangé/Season 4`; fs.mkdirSync(N, { recursive: true });
  const move = (a, b) => fs.renameSync(`${S}/${fs.readdirSync(S).find(f => f.startsWith(a) && f.endsWith('.mkv'))}`, `${N}/${b}.mkv`);
  move('E13', 'E43 Générique enlevé'); move('E14', 'E44 Comme avant'); move('E15', 'E45 Avec identifiant {dm-x15}');
  move('E01', 'E31 Un tout autre titre'); move('E02', 'E32 Autre identifiant {dm-x2}'); move('E03', 'E33 Plus d’identifiant'); move('E04', 'E34 Identifié {dm-x4}');
  move('E05', 'E35 Aimé et commencé'); move('E06', 'E36 Décoché exprès'); move('E07', 'E37 Coupé puis renommé'); move('E12', 'E42 Toujours pas vu');
  fs.rmSync(`${S}/E08 copie vue {dm-w8}.mkv`);                            // deleted; its old copy has another tag
  move('E10', 'E40 Lequel {dm-x10}'); move('E11', 'E41 Des deux {dm-x11}');
  await run('RefreshLibrary'); await until(async () => (await items()).length === 14);
  const lost = await seen();
  check('the case is there: Jellyfin loses them', !lost, lost);
  // by itself, some 20 s after the scan
  await until(async () => (await named('E31')).UserData.Played, 60); await wait(1500);
  const back = await seen(), has = n => back.includes(n), one = (await named('E31')).UserData, five = (await named('E35')).UserData;
  check('no tag, all renamed: watched again by itself', has('E31'), back);
  check('… with its date and count', one.LastPlayedDate?.startsWith('2026-03-05T10:00') && one.PlayCount === 1, one.LastPlayedDate);
  check('another tag', has('E32')); check('tag removed', has('E33')); check('tag added', has('E34'));
  check('heart and resume point', five.IsFavorite && five.PlaybackPositionTicks === 20000000 && !five.Played);
  check('unwatched on purpose: stays so', !has('E36')); check('cut, then renamed', has('E37')); check('never watched: still not', !has('E42'));
  check('a copy that was already there gets nothing', !has('E09'));
  check('two identical files, both renamed: no guess', !has('E40') && !has('E41'));
  check('intro cut by the plugin, then renamed', has('E43') && has('E45')); check('cut undone, then renamed', has('E44'));
  // a second time, back to a tag used before, and unwatched just after a rename
  await api(T, 'DELETE', `/UserPlayedItems/${(await named('E33')).Id}?userId=${U}`); await wait(4500);
  for (const [a, b] of [['E31', 'E51 Encore {dm-w2}'], ['E32', 'E52 Encore'], ['E33', 'E53 Encore {dm-x3}']]) { fs.renameSync(`${N}/${fs.readdirSync(N).find(f => f.startsWith(a))}`, `${N}/${b}.mkv`); }
  await run('RefreshLibrary'); await run('CustomMetadataWatchHistory');
  const again = await seen();
  check('renamed again: still right', again.includes('E51') && again.includes('E52') && !again.includes('E53'), again);
  await run('CustomMetadataWatchHistory');
  check('a further pass changes nothing', await seen() === again);
} finally { await clean(); }
console.log(failed ? `${failed} FAIL` : 'ALL PASS');
process.exit(failed ? 1 : 0);
