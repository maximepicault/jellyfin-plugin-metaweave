// Who a distribution gives to the elements of a real Jellyfin, who stays and who is taken back (Services/CastApplyService): a title
// corrected in Jellyfin, an element locked there, a person added by hand (whom the distribution names too, or not), the last person taken
// off, a person the source names too, a source that does not answer, a person deleted from the directory, a cascade turned off, a
// distribution saved during an application, an unreadable record, the NFO files.
// node cast-keep-real.mjs <url> <out_dir> <host_media_dir>
// <host_media_dir> is the folder the container mounts as /media, beside its config folder. Own media (ffmpeg), fake API (port 8775),
// libraries and source; the configuration, the directory and the casts are put back at the end. About 80 s.
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { execFileSync } from 'node:child_process';

const [url = 'http://localhost:8097', out = '/tmp/cast-keep-shots', media = path.join(process.env.HOME, '.cache/cm-ui-test/media')] = process.argv.slice(2);
const API_HOST = '172.17.0.1', API_PORT = 8775;
const AUTH = 'MediaBrowser Client="ui-test", Device="cli", DeviceId="cm-castkeep", Version="1.0"';
const LIBRARY = 'Distribution (test)', NFO_LIBRARY = 'Distribution NFO (test)';
const ROOT = path.join(media, 'castkeep-test'), NFO_ROOT = path.join(media, 'castkeep-nfo-test');
const sleep = ms => new Promise(r => setTimeout(r, ms));
let passed = 0, failed = 0;
const check = (label, ok, detail) => { if (ok) { passed++; console.log('PASS', label); } else { failed++; console.log('FAIL', label, detail === undefined ? '' : JSON.stringify(detail)); } };
const until = async (test, ms = 15000) => { const end = Date.now() + ms; for (;;) { const r = await test(); if (r || Date.now() > end) return r; await sleep(300); } };

// ---- media
fs.mkdirSync(out, { recursive: true });
const clip = path.join(out, 'clip.mp4');
execFileSync('ffmpeg', ['-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'color=c=teal:s=320x180:d=2', '-c:v', 'libx264', '-pix_fmt', 'yuv420p', clip]);
const photo = path.join(out, 'photo.jpg');
execFileSync('ffmpeg', ['-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'color=c=orange:s=300x450', '-frames:v', '1', photo]);
const file = target => { fs.mkdirSync(path.dirname(target), { recursive: true }); fs.copyFileSync(clip, target); };
for (const root of [ROOT, NFO_ROOT]) fs.rmSync(root, { recursive: true, force: true });
for (const n of [1, 2, 3, 4]) file(`${ROOT}/Distribution {ca-s1}/Saison 1 {ca-n1}/E0${n} {ca-e${n}}.mp4`);
file(`${ROOT}/Distribution {ca-s1}/Saison 1 {ca-n1}/E06 Sans identifiant.mp4`);
file(`${NFO_ROOT}/Fichiers NFO {ca-s2}/Saison 1 {ca-n2}/E01 {ca-e5}.mp4`);

// ---- fake API: some elements come with people of their own
const theirs = { name: 'Source Un', role: 'Elle' };
const SHEETS = {
    '/series/s1': { title: 'Distribution' }, '/series/s2': { title: 'Fichiers NFO' },
    '/sources/n1': { title: 'Saison 1' }, '/sources/n2': { title: 'Saison 1' },
    '/videos/e1': { title: 'Un', cast: [theirs] }, '/videos/e2': { title: 'Deux' }, '/videos/e3': { title: 'Trois', cast: [theirs] },
    '/videos/e4': { title: 'Quatre' }, '/videos/e5': { title: 'Cinq' }
};
let down = false, slow = 0, heard = 0;
const server = http.createServer(async (req, res) => {
    heard = Date.now();
    if (slow) await sleep(slow);
    if (req.url === '/photo.jpg') { res.writeHead(200, { 'Content-Type': 'image/jpeg' }); res.end(fs.readFileSync(photo)); return; }
    const body = down ? null : SHEETS[decodeURIComponent(req.url.split('?')[0])];
    res.writeHead(down ? 503 : body ? 200 : 404, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify(body || {}));
});
await new Promise(r => server.listen(API_PORT, API_HOST, r));

const login = await (await fetch(`${url}/Users/AuthenticateByName`, { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: AUTH }, body: JSON.stringify({ Username: 'admin', Pw: 'admin' }) })).json();
const H = { 'Content-Type': 'application/json', Authorization: `${AUTH}, Token="${login.AccessToken}"` };
async function call(method, route, body) {
    const r = await fetch(url + route, { method, headers: H, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await r.text();
    let json = null; try { json = JSON.parse(text); } catch { json = text; }
    return { status: r.status, json };
}
async function api(method, route, body) { const r = await call(method, route, body); if (r.status >= 300) throw new Error(`${method} ${route} → ${r.status} ${JSON.stringify(r.json).slice(0, 300)}`); return r.json; }
const idle = () => until(async () => !(await api('GET', '/ScheduledTasks?isHidden=false')).some(t => t.State === 'Running'), 60000);
let list = [];
const read = async () => { list = (await api('GET', `/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=Series,Season,Episode&Fields=Path,People`)).Items.filter(i => /\/castkeep-/.test(i.Path || '')); return list; };
const at = key => list.find(i => i.Path.endsWith(`{${key}}`) || i.Path.endsWith(`{${key}}.mp4`) || i.Path.endsWith(`${key}.mp4`)) || {};
const namesOf = item => (item.People || []).map(p => p.Name).join();
const names = key => namesOf(at(key));
const becomes = async (key, wanted, ms) => until(async () => { await read(); return names(key) === wanted; }, ms);
const edit = async (key, change) => { const item = await api('GET', `/Items/${at(key).Id}?userId=${login.User.Id}`); await api('POST', `/Items/${item.Id}`, { ...item, ...change(item) }); };

const plugin = (await api('GET', '/Plugins')).find(p => /custom ?metadata/i.test(p.Name));
const CONFIG = `/Plugins/${plugin.Id}/Configuration`;
const saved = await api('GET', CONFIG), people = await api('GET', '/CustomMetadata/People'), casts = await api('GET', '/CustomMetadata/People/EpisodeCast');
const directory = extra => api('PUT', '/CustomMetadata/People', { ...people, People: [...people.People, ...extra] });
const person = (Id, Name) => ({ Id, Name, Photo: '', Bio: '', Links: [], Backdrops: [], Networks: [] });
const P1 = person('ckeep1', 'Donnée Main'), P2 = person('ckeep2', 'Autre Main'), P3 = person('ckeep3', 'Cascade Main');
// what the distributions screen saves: the whole list of casts, each time
const given = {};
const save = async change => {
    Object.assign(given, change);
    const Episodes = Object.entries(given).filter(([, e]) => e).map(([key, e]) => ({ Type: key.split(':')[0], Key: key.split(':')[1], Cascade: !!e.Cascade, Cast: e.Cast }));
    await api('PUT', '/CustomMetadata/People/EpisodeCast', { ...casts, Episodes: [...(casts.Episodes || []), ...Episodes] });
};
const cast = (...who) => ({ Cast: who.map(([p, Role = '']) => ({ PersonId: p.Id, Role, Type: 'Actor' })) });
const own = (...keys) => api('POST', '/CustomMetadata/People/Apply', { Own: true, EpisodeKeys: keys });
const cascade = () => api('POST', '/CustomMetadata/People/Apply', { SeriesKeys: ['ca-s1'], ExpandKeys: ['series:ca-s1'] });

// The elements of this test have the same ids at each run: what the last one left in the record would count
const RECORD = path.join(media, '../config/plugins/Jellyfin.Plugin.CustomMetadata/cast-inherited.json');
const forgetOurs = () => {
    if (!fs.existsSync(RECORD)) return;
    const ids = new Set(list.map(i => i.Id));
    fs.writeFileSync(RECORD, JSON.stringify(Object.fromEntries(Object.entries(JSON.parse(fs.readFileSync(RECORD, 'utf8'))).filter(([key]) => !ids.has(key) && !key.includes(':ca-')))));
};

try {
    const config = structuredClone(saved);
    config.Sources = (config.Sources || []).filter(s => s.Prefix !== 'ca');
    const mapping = { Title: 'title', Cast: 'cast', CastName: 'name', CastRole: 'role' };
    config.Sources.push({ SourceType: 'Api', Enabled: true, MaxRetries: 0, Name: 'Distribution (test)', Prefix: 'ca', BaseUrl: `http://${API_HOST}:${API_PORT}`,
        SeriesEndpoint: '/series/{id}', SourceEndpoint: '/sources/{id}', VideoEndpoint: '/videos/{id}', VideoFieldMappings: mapping, SourceFieldMappings: mapping, SeriesFieldMappings: mapping });
    Object.assign(config, { EnableMetadata: true, EnableCasting: true, EnableCache: false });
    await api('POST', CONFIG, config);
    await directory([P1, P2, P3]);
    await idle();   // a library added during a scan is not read by it
    const only = t => ({ Type: t, MetadataFetchers: ['Custom Metadata Provider'], MetadataFetcherOrder: ['Custom Metadata Provider'], ImageFetchers: [], ImageFetcherOrder: [] });
    for (const [name, folder, MetadataSavers] of [[LIBRARY, 'castkeep-test', []], [NFO_LIBRARY, 'castkeep-nfo-test', ['Nfo']]]) {
        await call('DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(name)}&refreshLibrary=false`);
        await api('POST', `/Library/VirtualFolders?name=${encodeURIComponent(name)}&collectionType=tvshows&refreshLibrary=${name === NFO_LIBRARY}`, { LibraryOptions: { EnableRealtimeMonitor: false, SaveLocalMetadata: MetadataSavers.length > 0, MetadataSavers, EnableChapterImageExtraction: false, PathInfos: [{ Path: `/media/${folder}` }], TypeOptions: ['Series', 'Season', 'Episode'].map(only) } });
    }
    const ready = () => at('ca-e1').Name === 'Un' && at('ca-e4').Name === 'Quatre' && at('ca-e5').Name === 'Cinq' && names('ca-e1') === 'Source Un' && names('ca-e3') === 'Source Un';
    await until(async () => { await read(); return ready(); }, 90000);
    await idle();
    await read();
    check('the test libraries are read, with the people of the source', ready(), list.map(i => [i.Path, i.Name, names(i)]));

    forgetOurs();

    // ---- a distribution is saved: its people come, nothing else moves
    await edit('ca-e1', i => ({ People: [...i.People, { Name: P2.Name, Role: 'À la main', Type: 'Actor' }] }));
    await edit('ca-e2', () => ({ Name: 'Titre corrigé' }));
    await edit('ca-e3', () => ({ LockData: true }));
    await edit('ca-e4', () => ({ LockedFields: ['Cast'] }));
    await save({ 'episode:ca-e1': cast([P1]), 'episode:ca-e2': cast([P1, 'Rôle']), 'episode:ca-e3': cast([P1]), 'episode:ca-e4': cast([P1]) });
    await own('ca-e1', 'ca-e2', 'ca-e3', 'ca-e4');
    check('saved: the person comes after those the source and somebody by hand gave', await becomes('ca-e1', 'Source Un,Autre Main,Donnée Main'), names('ca-e1'));
    check('saved: the person comes with their role', await becomes('ca-e2', 'Donnée Main') && at('ca-e2').People[0].Role === 'Rôle', at('ca-e2').People);
    await sleep(1500);
    await read();
    check('saved: a title corrected in Jellyfin stays', at('ca-e2').Name === 'Titre corrigé', at('ca-e2').Name);
    check('saved: an element locked in Jellyfin is left alone, and one whose people are locked', names('ca-e3') === 'Source Un' && names('ca-e4') === '', [names('ca-e3'), names('ca-e4')]);

    // ---- changed, then taken off
    await save({ 'episode:ca-e1': cast([P1, 'Nouveau rôle']) });
    await own('ca-e1');
    check('changed: a new role, everybody keeps their place', await until(async () => { await read(); return names('ca-e1') === 'Source Un,Autre Main,Donnée Main' && at('ca-e1').People[2].Role === 'Nouveau rôle'; }), at('ca-e1').People);
    await save({ 'episode:ca-e2': null });
    await own('ca-e2');
    check('taken off: the last person of a distribution leaves', await becomes('ca-e2', ''), names('ca-e2'));

    // ---- the source has its say
    SHEETS['/videos/e1'].cast = [theirs, { name: P1.Name, role: 'Rôle de la source' }];
    await save({ 'episode:ca-e1': null, 'episode:ca-e2': cast([P1]) });
    await own('ca-e1', 'ca-e2');
    await becomes('ca-e2', 'Donnée Main');
    await sleep(1500);
    await read();
    check('taken off, but the source names the person too: they stay', names('ca-e1') === 'Source Un,Autre Main,Donnée Main', names('ca-e1'));
    down = true;
    await save({ 'episode:ca-e2': null });
    await own('ca-e2');
    await sleep(2500);
    await read();
    check('taken off while the source does not answer: nobody leaves yet', names('ca-e2') === 'Donnée Main', names('ca-e2'));
    down = false;
    await own('ca-e2');
    check('… and the person leaves at the next application', await becomes('ca-e2', ''), names('ca-e2'));

    // ---- « Appliquer » on the People screen
    await save({ 'episode:ca-e2': cast([P2]) });
    await own('ca-e2');
    await becomes('ca-e2', 'Autre Main');
    await directory([P1, P3]);
    await api('POST', '/CustomMetadata/People/Apply', { PersonIds: [P2.Id] });
    check('a person deleted from the directory leaves the element they were given to', await becomes('ca-e2', ''), names('ca-e2'));
    check('… not the one where somebody put them by hand', names('ca-e1').includes('Autre Main'), names('ca-e1'));
    await directory([P1, P2, P3]);
    await save({ 'episode:ca-e2': cast([P1]) });
    await own('ca-e2');
    await becomes('ca-e2', 'Donnée Main');
    await save({ 'episode:ca-e2': null });   // saved, and the application never came
    await api('POST', '/CustomMetadata/People/Apply', { PersonIds: [P1.Id] });
    check('taken off without an application: the next one, for anybody, does it', await becomes('ca-e2', ''), names('ca-e2'));

    // ---- a cascade
    await save({ 'series:ca-s1': { ...cast([P3]), Cascade: true } });
    await api('POST', '/CustomMetadata/People/Apply', { SeriesKeys: ['ca-s1'] });
    check('cascade: the episodes below receive the person', await until(async () => { await read(); return names('ca-e2') === 'Cascade Main' && names('ca-e1').includes('Cascade Main'); }), [names('ca-e1'), names('ca-e2')]);
    await save({ 'series:ca-s1': cast([P3]) });
    await api('POST', '/CustomMetadata/People/Apply', { SeriesKeys: ['ca-s1'] });
    check('cascade turned off: the episodes lose the person, the series keeps them', await until(async () => { await read(); return names('ca-e2') === '' && !names('ca-e1').includes('Cascade Main'); }) && names('ca-s1') === 'Cascade Main', [names('ca-s1'), names('ca-e1'), names('ca-e2')]);

    // ---- somebody put by hand, whom a distribution names too
    const NONE = 'Sans identifiant', EPISODES = ['ca-e2', NONE];   // our providers see the first, not the other
    const role = key => (at(key).People || []).map(p => p.Role || '').join();
    const both = (who, what) => EPISODES.every(k => names(k) === who && (what === undefined || role(k) === what));
    const seen = () => EPISODES.map(k => [k, names(k), role(k)]);
    await save({ 'series:ca-s1': null });
    await cascade();
    await becomes('ca-s1', '');
    for (const key of EPISODES) await edit(key, () => ({ People: [{ Name: P3.Name, Role: 'À la main', Type: 'Actor' }] }));
    await save({ 'series:ca-s1': { ...cast([P3]), Cascade: true } });
    await save({ 'series:ca-s1': null });
    await cascade();
    await sleep(4000);
    await read();
    check('by hand, and a cascade saved then taken off before any application: they stay, with their role', both(P3.Name, 'À la main'), seen());
    const [e2, none] = ['episode:ca-e2', `episode:jf-${at(NONE).Id}`];
    await save({ [e2]: cast([P3, 'Rôle donné']), [none]: cast([P3, 'Rôle donné']) });
    await own('ca-e2', none.split(':')[1]);
    check('by hand, then named by their own distribution: there once, with the role it gives', await until(async () => { await read(); return both(P3.Name, 'Rôle donné'); }), seen());
    for (const key of EPISODES) await edit(key, item => ({ Overview: `${item.Overview || ''} Enregistré entre-temps.` }));   // the date of the element says nothing any more
    await save({ [e2]: null, [none]: null });
    await own('ca-e2', none.split(':')[1]);
    await sleep(2500);
    await read();
    check('… and no longer named, the element saved meanwhile: they stay', both(P3.Name), seen());
    await save({ 'series:ca-s1': { ...cast([P3], [P2]), Cascade: true } });
    await cascade();
    const now = expected => until(async () => { await read(); return expected(); });
    check('by hand, and a cascade applied: the elements receive the other person', await now(() => both('Cascade Main,Autre Main')), seen());
    await save({ 'series:ca-s1': null });
    await cascade();
    check('… taken off and applied: they lose that one, not the one put by hand', await now(() => both('Cascade Main') && names('ca-e1') === 'Source Un,Donnée Main'), [seen(), names('ca-e1')]);

    // ---- a photo that comes after its person
    const P4 = person('ckeep4', `Photo Tardive ${Date.now() % 1e6}`);   // a name of this run: Jellyfin keeps a person for a while
    await directory([P1, P2, P3, P4]);
    await save({ [e2]: cast([P4]) });
    await own('ca-e2');
    await becomes('ca-e2', `Cascade Main,${P4.Name}`);
    const face = async () => !!(await api('GET', `/Persons/${encodeURIComponent(P4.Name)}?userId=${login.User.Id}`)).ImageTags?.Primary;
    const faceless = !(await face());
    await directory([P1, P2, P3, { ...P4, Photo: `http://${API_HOST}:${API_PORT}/photo.jpg` }]);
    await own('ca-e2');
    check('a photo added to the directory reaches a person already given', faceless && await until(face), [faceless, names('ca-e2')]);
    await save({ [e2]: null });
    await own('ca-e2');
    await becomes('ca-e2', 'Cascade Main');

    // ---- a distribution saved while an application runs
    slow = 1200;
    await save({ 'series:ca-s1': { ...cast([P2]), Cascade: true } });
    await cascade();
    await becomes('ca-s1', 'Autre Main');   // the first of them; the others follow, a second or two each
    await save({ 'series:ca-s1': null });
    await until(() => Date.now() - heard > 4000, 60000);
    slow = 0;
    await api('POST', '/CustomMetadata/People/Apply', { PersonIds: [P1.Id] });
    check('taken off while an application runs: the next one, for anybody, does it', await until(async () => { await read(); return !list.some(i => namesOf(i).includes(P2.Name)); }, 20000), list.map(i => [i.Name, namesOf(i)]));

    // ---- the record of who was given cannot be read
    await sleep(1500);   // the end of the application writes in it
    const held = fs.readFileSync(RECORD, 'utf8'), damaged = held.slice(0, held.length >> 1);
    fs.writeFileSync(RECORD, damaged);
    await save({ [e2]: cast([P1]) });
    await own('ca-e2');
    check('an unreadable record: people are still given, and nothing is written over it', await until(async () => { await read(); return names('ca-e2').includes('Donnée Main'); }) && fs.readFileSync(RECORD, 'utf8') === damaged, [names('ca-e2'), fs.readFileSync(RECORD, 'utf8').length, damaged.length]);
    fs.writeFileSync(RECORD, held);

    // ---- a library that writes NFO files
    const nfo = () => { try { return fs.readFileSync(`${NFO_ROOT}/Fichiers NFO {ca-s2}/Saison 1 {ca-n2}/E01 {ca-e5}.nfo`, 'utf8'); } catch { return ''; } };
    await save({ 'episode:ca-e5': cast([P1]) });
    await own('ca-e5');
    check('NFO: the person is written in the file', await becomes('ca-e5', 'Donnée Main') && await until(() => nfo().includes('Donnée Main')), nfo().slice(0, 400));
    await save({ 'episode:ca-e5': null });
    await own('ca-e5');
    check('NFO: taken off, the person leaves the file too', await becomes('ca-e5', '') && await until(() => nfo() !== '' && !nfo().includes('Donnée Main')), nfo().slice(0, 400));
    await api('POST', `/Items/${at('ca-e5').Id}/Refresh?metadataRefreshMode=FullRefresh&imageRefreshMode=None&replaceAllMetadata=true`);
    await sleep(3000);
    await read();
    check('NFO: a full refresh does not bring them back', names('ca-e5') === '' && at('ca-e5').Name === 'Cinq', [names('ca-e5'), at('ca-e5').Name]);
} finally {
    down = false;
    for (const name of [LIBRARY, NFO_LIBRARY]) await call('DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(name)}&refreshLibrary=${name === NFO_LIBRARY}`);
    await api('PUT', '/CustomMetadata/People/EpisodeCast', casts);
    await api('PUT', '/CustomMetadata/People', people);
    forgetOurs();
    await api('POST', CONFIG, saved);
    for (const root of [ROOT, NFO_ROOT]) fs.rmSync(root, { recursive: true, force: true });
    server.close();
}
console.log(`\n${passed} PASS, ${failed} FAIL`);
process.exit(failed ? 1 : 0);
