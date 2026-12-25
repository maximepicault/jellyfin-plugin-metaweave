// A new library read several times on a real Jellyfin: every element must keep the details its source gave it. A scan saves each
// season three or four times, and whatever the plugin writes on an element at that moment must not put an old copy back: it
// happened to about one season in two hundred, which then showed the name of its folder (elements without a studio were written
// again after every save, a moment later).
// node scan-race-real.mjs <url> [host_media_dir] [rounds]
// <host_media_dir> is the folder the container mounts as /media. Own media (ffmpeg), fake API (port 8774), library and source;
// everything is put back at the end. 3 rounds of 60 seasons: about 60 s.
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { execFileSync } from 'node:child_process';

const [url = 'http://localhost:8097', media = path.join(process.env.HOME, '.cache/cm-ui-test/media'), rounds = 3] = process.argv.slice(2);
const API_HOST = '172.17.0.1', API_PORT = 8774, SERIES = 30;
const AUTH = 'MediaBrowser Client="ui-test", Device="cli", DeviceId="cm-race", Version="1.0"';
const LIBRARY = 'Course (test)', ROOT = path.join(media, 'race-test');
const sleep = ms => new Promise(r => setTimeout(r, ms));
let passed = 0, failed = 0;
const check = (label, ok, detail) => { if (ok) { passed++; console.log('PASS', label); } else { failed++; console.log('FAIL', label, detail === undefined ? '' : JSON.stringify(detail)); } };

const server = http.createServer((req, res) => {
    const id = req.url.split('?')[0].split('/').pop();
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ title: `Titre ${id}`, originalTitle: `Title ${id}` }));
});
await new Promise(r => server.listen(API_PORT, API_HOST, r));

const login = await (await fetch(`${url}/Users/AuthenticateByName`, { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: AUTH }, body: JSON.stringify({ Username: 'admin', Pw: 'admin' }) })).json();
const H = { 'Content-Type': 'application/json', Authorization: `${AUTH}, Token="${login.AccessToken}"` };
async function api(method, route, body) {
    const r = await fetch(url + route, { method, headers: H, body: body === undefined ? undefined : JSON.stringify(body) }), text = await r.text();
    if (r.status >= 300) throw new Error(`${method} ${route} → ${r.status} ${text.slice(0, 200)}`);
    try { return JSON.parse(text); } catch { return text; }
}
const dropLibrary = () => api('DELETE', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&refreshLibrary=false`).catch(() => {});
const scanning = async () => (await api('GET', '/ScheduledTasks?isHidden=false')).some(t => t.Key === 'RefreshLibrary' && t.State !== 'Idle');
const only = type => ({ Type: type, MetadataFetchers: ['Custom Metadata Provider'], MetadataFetcherOrder: ['Custom Metadata Provider'], ImageFetchers: [], ImageFetcherOrder: [] });

const plugin = (await api('GET', '/Plugins')).find(p => /custom ?metadata/i.test(p.Name)), CONFIG = `/Plugins/${plugin.Id}/Configuration`, saved = await api('GET', CONFIG);
saved.Sources = (saved.Sources || []).filter(s => s.Prefix !== 'rc');   // left by a run that was stopped
try {
    fs.rmSync(ROOT, { recursive: true, force: true });
    fs.mkdirSync(ROOT, { recursive: true });
    const clip = path.join(ROOT, '.clip.mp4');
    execFileSync('ffmpeg', ['-loglevel', 'error', '-y', '-f', 'lavfi', '-i', 'color=c=gray:s=64x36:d=1', '-c:v', 'libx264', '-pix_fmt', 'yuv420p', clip]);
    const config = structuredClone(saved);
    config.Sources = config.Sources.concat({
        SourceType: 'Api', Enabled: true, MaxRetries: 0, Name: LIBRARY, Prefix: 'rc', BaseUrl: `http://${API_HOST}:${API_PORT}`, SeriesEndpoint: '/series/{id}', SourceEndpoint: '/sources/{id}', VideoEndpoint: '/videos/{id}',
        VideoFieldMappings: {}, SourceFieldMappings: {}, SeriesFieldMappings: {}
    });
    Object.assign(config, { EnableMetadata: true, EnableCache: false });
    await api('POST', CONFIG, config);

    for (let round = 1; round <= Number(rounds); round++) {
        // new folders each time: only an element Jellyfin has just created goes through all these saves
        await dropLibrary();
        const folder = `${Date.now().toString(36)}`;
        for (let s = 1; s <= SERIES; s++) for (const n of ['a', 'b']) {
            const season = `${ROOT}/${folder}/Dossier ${s} {rc-s${s}}/Saison ${n} {rc-n${s}${n}}`;
            fs.mkdirSync(season, { recursive: true });
            fs.copyFileSync(clip, `${season}/E01 {rc-e${s}${n}}.mp4`);
        }
        await api('POST', `/Library/VirtualFolders?name=${encodeURIComponent(LIBRARY)}&collectionType=tvshows&refreshLibrary=true`, { LibraryOptions: { EnableRealtimeMonitor: false, PathInfos: [{ Path: `/media/race-test/${folder}` }], TypeOptions: ['Series', 'Season', 'Episode'].map(only) } });
        const start = Date.now();
        // the server is kept busy meanwhile, as by people watching: a late write then comes later still
        let busy = true;
        const ask = async () => { while (busy) { await api('GET', `/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=Series,Season,Episode&Fields=Path,Overview,People,Studios,Genres,Tags&Limit=200`).catch(() => {}); } };
        const people = Array.from({ length: 6 }, ask);
        do { await sleep(500); } while (await scanning() && Date.now() - start < 120000);
        busy = false;
        await Promise.all(people);
        const items = (await api('GET', `/Items?userId=${login.User.Id}&Recursive=true&IncludeItemTypes=Series,Season,Episode&Fields=Path,OriginalTitle`)).Items.filter(i => (i.Path || '').includes(`/race-test/${folder}/`));
        const lost = items.filter(i => !/^Titre /.test(i.Name) || !/^Title /.test(i.OriginalTitle || ''));
        check(`round ${round}: ${SERIES * 5} elements read, each with its titles`, items.length === SERIES * 5 && lost.length === 0,
            { read: items.length, lost: lost.map(i => `${i.Type} ${i.Name}`).slice(0, 5), count: lost.length });
    }
} catch (e) {
    check('finished', false, e.message);
} finally {
    await dropLibrary();
    await api('POST', CONFIG, saved).catch(e => console.log('configuration not put back: ' + e.message));
    fs.rmSync(ROOT, { recursive: true, force: true });
    await api('POST', '/Library/Refresh').catch(() => {});
    server.close();
}
console.log(`\n${passed} PASS, ${failed} FAIL`);
process.exit(failed ? 1 : 0);
