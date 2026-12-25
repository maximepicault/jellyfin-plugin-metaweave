// Test of the LOCAL SOURCE editor of config.html, without Jellyfin or Docker:
// the real page is loaded in headless Chrome with an in-memory fake ApiClient/Dashboard
// (playing the role of LocalSourceController: ids generated for elements without one, GET/PUT/DELETE).
// The Jellyfin style and the emby-* elements do not exist here: logic and layout are checked,
// not the final look (see ui-test.sh / shoot.mjs for the real jellyfin-web).
// Usage : node config-local-ui.mjs <out_dir>
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { trackChrome, chromeTmp } from './chrome-session.mjs';

const outDir = process.argv[2];
if (!outDir) { console.error('usage: node config-local-ui.mjs <out_dir>'); process.exit(2); }
fs.mkdirSync(outDir, { recursive: true });

const shim = `
window.__mock = { refresh: {}, calls: [], alerts: [], local: {}, people: [{ Id: 'p1', Name: 'Camille Durand', Photo: '', Links: [] }, { Id: 'p2', Name: 'Émile Lefèvre', Photo: '', Links: [] }, { Id: 'p3', Name: 'Zoé Martin', Photo: '', Links: [] }], config: { EnableMetadata: true, EnableImages: true, EnableCasting: true, CreateVirtualEpisodes: true, EnableCache: true, CacheTTLHours: 24, PatternPrefix: 'custom',
  Sources: [{ Name: 'API démo', Prefix: 'dm', BaseUrl: 'http://api.test', VideoEndpoint: '/videos/{id}', SourceEndpoint: '/sources/{id}', SeriesEndpoint: '/series/{id}', EpisodeListEndpoint: '/sources/{id}/videos', Enabled: true,
    VideoFieldMappings: { Title: 'title' }, SourceFieldMappings: {}, SeriesFieldMappings: {}, EpisodeListMappings: {}, CustomHeaders: [] }] } };
var clone = function (o) { return JSON.parse(JSON.stringify(o)); };
var rid = function () { return Math.random().toString(36).slice(2, 8); };
window.ApiClient = {
  getUrl: function (p, q) { if (p.indexOf('/Image/') > 0) { return 'data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7#/' + p + '?ApiKey=' + (q && q.ApiKey); } return '/' + p + (q ? '?' + Object.keys(q).map(function (k) { return k + '=' + q[k]; }).join('&') : ''); },
  accessToken: function () { return 'TOKEN'; },
  getPluginConfiguration: function () { return Promise.resolve(clone(__mock.config)); },
  updatePluginConfiguration: function (id, c) { __mock.config = clone(c); __mock.calls.push('PLUGIN'); return Promise.resolve({}); },
  getJSON: function (url) {
    if (/CustomMetadata\\/Refresh\\/Status/.test(url)) { __mock.calls.push('REFRESH-STATUS'); return Promise.resolve({ Running: false, Prefix: __mock.refresh.Prefix, Total: 3, Done: 3, Failed: 0, Series: 1, Seasons: 1, Episodes: 1, LocalFilesKept: __mock.kept || 0 }); }
    if (/CustomMetadata\\/Taxonomy\\/Names/.test(url)) { return Promise.resolve({ genre: ['Documentaire', 'Voyage', 'Aventure'], tag: ['Technologie'] }); }
    if (/CustomMetadata\\/Studios\\/Names/.test(url)) { return Promise.resolve([{ Id: 's1', Name: 'Studio Un' }, { Id: 's2', Name: 'Studio Deux' }]); }
    if (/CustomMetadata\\/Sources\\/Health/.test(url)) { return Promise.resolve([]); }
    if (/CustomMetadata\\/Status/.test(url)) { return Promise.resolve({ Sources: __mock.config.Sources.length, MissingEpisodes: 3, SourceErrors: 0, People: __mock.people.length, NotEnriched: null, TaggedSeries: __mock.tagged || 0 }); }
    if (/Library\\/VirtualFolders/.test(url)) { return Promise.resolve(clone(__mock.libraries || [])); }
    if (/CustomMetadata\\/People/.test(url)) { __mock.calls.push('GET people'); return Promise.resolve(clone({ Version: 1, People: __mock.people })); }
    var m = url.match(/CustomMetadata\\/Local\\/(.+)$/);
    __mock.calls.push('GET ' + m[1]);
    return Promise.resolve(clone(__mock.local[m[1]] || { Version: 1, Series: [] }));
  },
  ajax: function (o) {
    if (/CustomMetadata\\/FolderImages\\/Import$/.test(o.url)) { __mock.calls.push('FOLDER-IMPORT ' + o.data); return Promise.resolve({ Items: 1, Images: [{ Type: 'Primary', Url: 'local://img/x/a.jpg', Name: 'Principal/a.jpg' }, { Type: 'Backdrop', Url: 'local://img/x/b.jpg', Name: 'Fond/b.jpg' }], Refused: [] }); }
    if (/CustomMetadata\\/Refresh$/.test(o.url)) { __mock.refresh = JSON.parse(o.data); __mock.calls.push('REFRESH ' + o.data); return Promise.resolve({ Running: true, Prefix: __mock.refresh.Prefix, Total: 3, Done: 0, Failed: 0, Series: 1, Seasons: 1, Episodes: 1 }); }
    if (o.url.indexOf('ImportEpisodes') >= 0) {
      var tag = JSON.parse(o.data).Tag; __mock.calls.push('IMPORT ' + tag);
      if (tag !== 'dm-123') { return Promise.reject({ text: function () { return Promise.resolve('"Aucune source API active n\\'a le préfixe « zz »."'); } }); }
      __mock.imports = (__mock.imports || 0) + 1;
      return Promise.resolve([1, 2, 3].map(function (n) {
        var title = (n === 2 && __mock.imports > 1) ? 'API 2 bis' : 'API ' + n;   // the API changes a title between two syncs
        var f = { Title: title, Overview: 'Résumé API ' + n, IndexNumber: n, Duration: '24:30', Thumb: 'https://img.example/t' + n + '.jpg' };
        return Object.assign({ Id: 'dm-e' + n, ApiBase: JSON.parse(JSON.stringify(f)) }, f);
      }));
    }
    if (/CustomMetadata\\/TestSource$/.test(o.url)) {
      var answer = { results: [{ title: 'Un film', cast: [{ name: 'Camille Durand', images: [{ url: 'https://img.example/c.jpg' }] }] }] };
      return Promise.resolve({ Success: true, StatusCode: 200, RawJson: JSON.stringify(answer), PickJson: JSON.stringify(answer), PickCounts: {} });
    }
    var m = o.url.match(/CustomMetadata\\/Local\\/(.+)$/);
    if (o.type === 'PUT') {
      var c = JSON.parse(o.data);
      c.Series.forEach(function (s) { s.Id = s.Id || rid(); (s.Seasons || []).forEach(function (se) { se.Id = se.Id || rid(); (se.Episodes || []).forEach(function (e) { e.Id = e.Id || rid(); }); }); });
      __mock.local[m[1]] = c; __mock.calls.push('PUT ' + m[1]); return Promise.resolve(clone(c));
    }
    if (o.type === 'DELETE') { delete __mock.local[m[1]]; __mock.calls.push('DELETE ' + m[1]); return Promise.resolve(); }
    __mock.calls.push(o.type + ' ' + o.url); return Promise.resolve({});
  }
};
window.fetch = function (url, o) {
  if (o && o.method === 'POST' && url.indexOf('/Image') >= 0) {
    var id = url.match(/CustomMetadata\\/Local\\/([^/]+)\\/Image/)[1];
    __mock.calls.push('UPLOAD ' + url + ' ' + o.headers['Content-Type'] + ' ' + o.headers['Authorization'] + ' ' + (o.body && o.body.size));
    return Promise.resolve({ ok: true, json: function () { return Promise.resolve({ Url: 'local://img/' + id + '/ep-' + rid() + '.jpg' }); } });
  }
  return Promise.reject(new Error('fetch inattendu'));
};
window.Dashboard = { showLoadingMsg: function () {}, hideLoadingMsg: function () {}, processPluginConfigurationUpdateResult: function () {}, alert: function (m) { __mock.alerts.push(m); } };
window.__cmdAnswer='ok'; if(!window.__cmdAuto){window.__cmdAuto=new MutationObserver(function(){var b=document.querySelector('.cmd-backdrop [data-cmd='+window.__cmdAnswer+']'); if(b){b.click();}}); window.__cmdAuto.observe(document.documentElement,{childList:true,subtree:true});}
`;
let html = fs.readFileSync(new URL('../../Configuration/config.html', import.meta.url), 'utf8');
html = html.replace('<head>', `<head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><style>body{background:#101010;color:#fff;font:16px/1.4 sans-serif;margin:0;padding:0 16px} input,textarea,select{background:#1e1e1e;color:#fff;border:1px solid #555;padding:8px;width:100%;box-sizing:border-box;font:inherit} button{font:inherit;color:#fff;background:#333;border:1px solid #555;padding:8px 14px;border-radius:4px} .inputContainer{margin:0 0 12px} .inputLabel{display:block;margin-bottom:4px}</style><script>${shim}</script>`);
const harness = path.join(outDir, 'harness-config.html');
fs.writeFileSync(harness, html);

const port = 9334;
const profile = fs.mkdtempSync(path.join(outDir, '.profile-'));
const chrome = spawn('google-chrome', ['--headless=new', '--no-sandbox', '--disable-gpu', '--hide-scrollbars', `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`, 'about:blank'], { stdio: 'ignore', detached: true, env: { ...process.env, TMPDIR: chromeTmp() } });
trackChrome(chrome, profile);
const wait = ms => new Promise(r => setTimeout(r, ms));
let targets = [];
for (let i = 0; i < 50 && !targets.length; i++) { try { targets = await (await fetch(`http://127.0.0.1:${port}/json`)).json(); } catch {} await wait(200); }
const ws = new WebSocket(targets.find(t => t.type === 'page').webSocketDebuggerUrl);
await new Promise(r => (ws.onopen = r));
let id = 0; const pending = {};
ws.onmessage = m => { const d = JSON.parse(m.data); if (d.id && pending[d.id]) { pending[d.id](d); delete pending[d.id]; } };
const send = (method, params = {}) => new Promise(r => { const i = ++id; pending[i] = r; ws.send(JSON.stringify({ id: i, method, params })); });
const ev = async expr => { const r = (await send('Runtime.evaluate', { expression: expr, awaitPromise: true, returnByValue: true })).result; if (r?.exceptionDetails) console.log('⚠️ JS:', r.exceptionDetails.exception?.description || r.exceptionDetails.text); return r?.result?.value; };
const size = (w, h, mobile = false) => send('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: 1, mobile });
const shot = async name => { const r = await send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }); const f = path.join(outDir, `${name}.png`); fs.writeFileSync(f, Buffer.from(r.result.data, 'base64')); console.log('📸', f); };
let pass = 0, fail = 0;
const check = (name, ok, detail = '') => { if (ok) { pass++; console.log('PASS', name); } else { fail++; console.log('FAIL', name, detail); } };
const P = '#CustomMetadataConfigPage';
const type = (sel, value) => ev(`(function(){var e=document.querySelector(${JSON.stringify(sel)}); e.value=${JSON.stringify(value)}; e.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
const click = sel => ev(`(function(){var e=document.querySelector(${JSON.stringify(sel)}); if(!e) return false; e.click(); return true;})()`);
const vis = sel => ev(`(function(){var e=document.querySelector(${JSON.stringify(sel)}); return !!e && e.offsetParent!==null;})()`);
// Episodes are not in the tree: open each season's table until the row is there ('' = the first episode found)
const openEp = key => ev(`(function(){var row=function(){return document.querySelector(${JSON.stringify(key ? '#lfEpRows .cm-ep-item[data-node="' + key + '"]' : '#lfEpRows .cm-ep-item[data-node^="e:"]')});};
  var seasons=Array.from(document.querySelectorAll('#localTree [data-node^="n:"]')).map(function(b){return b.getAttribute('data-node');});
  for (var i=0;i<seasons.length && !row();i++) { document.querySelector('#localTree [data-node="'+seasons[i]+'"]').click(); var t=document.querySelector('[data-ltab-btn="episodes"]'); if(t) t.click(); }
  if(!row()) return false; row().click(); return true;})()`);
// The season's table, whatever sub-tab was open
const openTable = async key => { await click(`#localTree [data-node="${key}"]`); await wait(150); await ltab('episodes'); await wait(150); };
// Keys, titles and numbers of the table's rows
const rows = (what) => ev(`Array.from(document.querySelectorAll('#lfEpRows .cm-ep-item[data-node]')).map(function(r){return ${what};}).join(' | ')`);
// The element form has sub-tabs (Informations / Images / Distribution): open the one a check looks at
const ltab = name => ev(`(function(){var b=document.querySelector('[data-ltab-btn="${name}"]'); if(b) b.click(); return !!b;})()`);

try {
  await send('Page.enable'); await send('Runtime.enable');
  await size(1440, 1000);
  await send('Page.navigate', { url: 'file://' + harness }); await wait(800);
  await ev(`document.querySelector('${P}').dispatchEvent(new Event('pageshow')); true`); await wait(400);

  // 1. List + type choice
  check('setup guide: shown while no series folder is tagged, the next step is explained', (await vis('#setupGuide')) && (await ev(`document.querySelector('#setupGuide li[data-next] strong').textContent`)).includes('tag') && (await ev(`document.querySelector('#setupGuide li[data-next] small').textContent`)).includes('{dm-123}'));
  check('setup guide: the steps already done are ticked', (await ev(`document.querySelectorAll('#setupGuide li[data-done="true"]').length`)) === 4, await ev(`document.querySelector('#setupGuide .cm-guide-head span').textContent`));
  check('list: 1 API source', (await ev(`document.querySelectorAll('${P} #sourcesList .cm-card').length`)) === 1);
  check('list: no type choice at the start', !(await vis('#typeChooserWrap')));
  await click(`${P} #btnAddSource`); await wait(200);
  check('"Ajouter une source" offers API / Locale / Dump / Personnes', (await vis('#typeChooser')) && (await ev(`document.querySelectorAll('#typeChooser [data-new-type]').length`)) === 4);
  await shot('L1-chooser-1440');

  // 2. Local source: the editor only shows Général / Contenu / Miniatures
  await click('#typeChooser [data-new-type="local"]'); await wait(300);
  const nav = await ev(`Array.from(document.querySelectorAll('${P} .cm-nav-item')).filter(function(b){return b.offsetParent!==null;}).map(function(b){return b.getAttribute('data-go');}).join(',')`);
  check('local editor: visible sections = general,studio,content,thumbs', nav === 'general,studio,content,thumbs', nav);
  check('local editor: base URL and API key hidden', !(await vis('#srcBaseUrl')) && !(await vis('#srcApiKey')));
  check('local editor: test panel hidden', !(await vis('.cm-test')));
  check('local editor: base URL not required', (await ev(`document.querySelector('#srcBaseUrl').required`)) === false);
  await type('#srcName', 'Mes vidéos'); await type('#srcPrefix', 'loc');
  await shot('L2-general-local-1440');

  // 3. Content: series → season → episode + bulk add
  await click(`${P} [data-go="content"]`); await wait(200);
  check('content: empty state with an "Ajouter une série" button', await vis('#localDetail [data-add="series"]'));
  await shot('L3-content-empty-1440');
  await click('#localDetail [data-add="series"]'); await wait(200);
  await type('#lf-Title', 'Ma série');
  await click('#localTree [data-add="season"]'); await wait(200);
  await type('#lf-Title', 'Saison 1');
  await click('#localDetail [data-add="episode"]'); await wait(200);
  await type('#lf-Title', 'Le pilote'); await type('#lf-Duration', '24:30'); await type('#lf-Thumb', 'data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7'); await ev(`(function(){var n=document.querySelector('#lf-Tags'); n.value='a, b, A'; n.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',bubbles:true,cancelable:true})); return true;})()`);
  // image: web address (preview), then uploaded file (replaces the address), then "Retirer"
  await ev(`document.querySelector('#lf-Thumb').dispatchEvent(new Event('change',{bubbles:true})); true`); await wait(200);
  check('image: preview of the web address', (await ev(`(document.querySelector('.cm-imgprev img')||{}).src`)) === 'data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7');
  await ltab('images');
  check('image: "Retirer" button offered', await vis('[data-clear-img="Thumb"]'));
  check('sub-tabs: an episode has Informations / Images / Distribution', (await ev(`Array.from(document.querySelectorAll('[data-ltab-btn]')).map(function(b){return b.getAttribute('data-ltab-btn');}).join()`)) === 'info,images,cast');
  check('sub-tabs: the title field is hidden while Images is open', !(await vis('#lf-Title')));
  await ltab('info');
  check('suggestions: the terms of the "Genres et tags" screen are offered under Genres and Tags, in the order the server ranks them', (await ev(`Array.from(document.querySelectorAll('[data-chip="Genres"]')).map(function(b){return b.getAttribute('data-term');}).join()`)) === 'Documentaire,Voyage,Aventure' && (await ev(`Array.from(document.querySelectorAll('[data-chip="Tags"]')).map(function(b){return b.getAttribute('data-term');}).join()`)) === 'Technologie', await ev(`'genres=' + document.querySelectorAll('[data-chip="Genres"]').length + ' tags=' + document.querySelectorAll('[data-chip="Tags"]').length + ' lfGenres=' + !!document.querySelector('#lf-Genres') + ' sel=' + document.querySelector('#localDetail h4')?.textContent`));
  await click('[data-chip="Genres"][data-term="Voyage"]'); await wait(150);
  check('suggestions: a click adds the term to the field and the chip goes away', (await ev(`document.querySelector('[data-terms="Genres"] .cm-pills').textContent`)).includes('Voyage') && (await ev(`document.querySelectorAll('[data-chip="Genres"][data-term="Voyage"]').length`)) === 0 && (await ev(`document.querySelector('#dirtyState').textContent`)).includes('non enregistrées'));
  // paste "x, y / z" into Tags: three pills at once; copy with nothing selected gives the list back
  await ev(`(function(){var n=document.querySelector('#lf-Tags'); var dt=new DataTransfer(); dt.setData('text/plain','x, y\\nz'); n.dispatchEvent(new ClipboardEvent('paste',{clipboardData:dt,bubbles:true,cancelable:true})); return true;})()`); await wait(150);
  check('paste: "x, y" + new line "z" become three pills', (await ev(`Array.from(document.querySelectorAll('[data-terms="Tags"] .cm-pill')).map(function(p){return p.firstChild.textContent;}).join()`)) === 'a,b,x,y,z');
  check('copy button present on Tags and Genres', (await ev(`document.querySelectorAll('#localDetail [data-term-copy]').length`)) === 2, String(await ev(`document.querySelectorAll('[data-term-copy]').length`)));
  await ev(`(function(){var dt=new DataTransfer(); var n=document.querySelector('#lf-Tags'); n.dispatchEvent(new ClipboardEvent('copy',{clipboardData:dt,bubbles:true,cancelable:true})); window.__copied=dt.getData('text/plain'); return true;})()`);
  check('copy with nothing selected: the whole list', (await ev(`window.__copied`)) === 'a, b, x, y, z');
  await ev(`(function(){var n=document.querySelector('#lf-Tags'); for (var k=0;k<3;k++) { n.dispatchEvent(new KeyboardEvent('keydown',{key:'Backspace',bubbles:true,cancelable:true})); } return true;})()`); await wait(100);
  await ev(`(function(){var dt=new DataTransfer(); dt.items.add(new File([new Uint8Array([255,216,255,224,0,16,74,70,73,70,0,1])],'a.jpg',{type:'image/jpeg'})); var i=document.querySelector('[data-file="Thumb"]'); i.files=dt.files; i.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`); await wait(400);
  check('image: file sent to the server', (await ev(`__mock.calls.filter(function(c){return c.indexOf('UPLOAD')===0;}).length`)) === 1);
  const uploadCall = await ev(`__mock.calls.filter(function(c){return c.indexOf('UPLOAD')===0;})[0]`);
  check('image: upload with the element id and the file type', /\/Image\?node=[a-z0-9]{6}/.test(uploadCall) && uploadCall.includes('image/jpeg') && uploadCall.includes('TOKEN'), uploadCall);
  check('image: the address field is greyed out and the preview goes through the plugin', (await ev(`document.querySelector('#lf-Thumb').disabled`)) === true && (await ev(`document.querySelector('.cm-imgprev img').src`)).includes('/Image/') && (await ev(`document.querySelector('.cm-imgprev img').src`)).includes('ApiKey=TOKEN'));
  await shot('L3b-image-uploaded-1440');
  // Gallery: extra images by type, offered in Jellyfin's image picker
  await ltab('images');
  check('gallery: block shown for an episode with Miniature and Affiche', (await vis('#lfGallery')) && (await ev(`Array.from(document.querySelectorAll('#lfGalType option')).map(function(o){return o.value;}).join()`)) === 'auto,Thumb,Primary,Backdrop,Logo,Banner,Photo');
  // a "Photo" goes to the episode gallery only: never a default image
  await ev(`var s=document.querySelector('#lfGalType'); s.value='Photo'; true`); await type('#lfGalUrl', 'https://img.test/photo.jpg'); await click('[data-gal-url]'); await wait(250);
  await click('#lfGallery [data-gal-sel="0"]'); await wait(200);
  await shot('L3b2-gallery-photo-1440');
  check('gallery: a Photo has no default badge and cannot be made the default', (await ev(`document.querySelector('#lfGallery .cm-gal-pick .cm-gal-meta').textContent`)) === 'Photo' && (await ev(`document.querySelector('[data-gal-act="default"]').disabled`)) === true);
  await click('[data-gal-act="remove"]'); await wait(200);
  await ev(`var s2=document.querySelector('#lfGalType'); s2.value='auto'; true`);
  await type('#lfGalUrl', 'https://img.test/a.jpg');
  await click('[data-gal-url]'); await wait(250);
  check('gallery: an address is added with its type', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-item:not(.cm-gal-default)').length`)) === 1 && (await ev(`document.querySelector('#lfGallery .cm-gal-meta span').textContent`)) === 'Miniature');
  await ev(`(function(){var dt=new DataTransfer(); ['b.jpg','c.png'].forEach(function(n){dt.items.add(new File([new Uint8Array([255,216,255,224,0,16,74,70,73,70,0,1])],n,{type:'image/jpeg'}));}); var i=document.querySelector('[data-gal-file]'); i.files=dt.files; i.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`); await wait(900);
  check('gallery: several files are sent and added', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-item:not(.cm-gal-default)').length`)) === 3, String(await ev(`document.querySelectorAll('#lfGallery .cm-gal-item:not(.cm-gal-default)').length`)));
  // Episode, real images: the same shape rule as a series (1600x1067 -> Fond, 800x450 -> Miniature)
  await ev(`(async function(){var dt=new DataTransfer(); var sizes=[[1600,1067,'e1.png'],[800,450,'e2.png'],[600,900,'e3.png']]; for (var k=0;k<sizes.length;k++){var c=document.createElement('canvas'); c.width=sizes[k][0]; c.height=sizes[k][1]; var b=await new Promise(function(r){c.toBlob(r,'image/png');}); dt.items.add(new File([b],sizes[k][2],{type:'image/png'}));} var i=document.querySelector('[data-gal-file]'); i.files=dt.files; i.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`); await wait(1200);
  check('detection on an episode: 1600x1067 is a Fond, 800x450 a Miniature, a portrait an Affiche kept out of the defaults', (await ev(`Array.from(document.querySelectorAll('#lfGallery .cm-gal-pick .cm-gal-meta span:first-child')).slice(3).map(function(e){return e.textContent;}).join()`)) === 'Fond,Miniature,Affiche' && (await ev(`Array.from(document.querySelectorAll('#lfGallery .cm-gal-pick')).pop().querySelector('.cm-gal-badge').textContent`)) === 'Hors défaut');
  for (let k = 0; k < 3; k++) { await click('#lfGallery [data-gal-sel="3"]'); await wait(150); await click('[data-gal-act="remove"]'); await wait(200); }
  // a folder: the "Affiche/" folder name is ignored on an episode and the text file is skipped
  await ev(`(function(){var dt=new DataTransfer(); [['Affiche','p.jpg','image/jpeg'],['Affiche','notes.txt','text/plain']].forEach(function(a){var f=new File([new Uint8Array([255,216,255,224,0,16,74,70,73,70,0,1])],a[1],{type:a[2]}); Object.defineProperty(f,'webkitRelativePath',{value:'root/'+a[0]+'/'+a[1]}); dt.items.add(f);}); var i=document.querySelector('[data-gal-dir]'); i.files=dt.files; i.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`); await wait(900);
  check('gallery folder: only the image is added, an episode ignores image-named folders (type from the format, unreadable test file = Miniature)', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-pick').length`)) === 4 && (await ev(`Array.from(document.querySelectorAll('#lfGallery .cm-gal-pick .cm-gal-meta span:first-child')).pop().textContent`)) === 'Miniature');
  await click('#lfGallery [data-gal-sel="3"]'); await wait(250);
  await ev(`var r=document.querySelector('[data-gal-retype]'); r.value='Primary'; r.dispatchEvent(new Event('change',{bubbles:true})); true`); await wait(250);
  check('gallery: the type of a selected image can be changed', (await ev(`Array.from(document.querySelectorAll('#lfGallery .cm-gal-pick .cm-gal-meta span:first-child')).pop().textContent`)) === 'Affiche' && (await ev(`document.querySelectorAll('#lfGallery .cm-gal-selected').length`)) === 1);
  await ev(`var r=document.querySelector('[data-gal-retype]'); r.value='Thumb'; r.dispatchEvent(new Event('change',{bubbles:true})); true`); await wait(250);
  await click('[data-gal-act="remove"]'); await wait(250);
  await click('#lfGallery [data-gal-sel="0"]'); await wait(250);
  check('gallery: clicking an image selects it and enables the buttons', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-selected').length`)) === 1 && (await ev(`document.querySelector('[data-gal-act="remove"]').disabled`)) === false);
  await click('[data-gal-act="remove"]'); await wait(250);
  check('gallery: "Retirer" removes one', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-item:not(.cm-gal-default)').length`)) === 2);
  // make a gallery image the default: it swaps with the previous default (the Thumb field holds an uploaded file here)
  const thumbBefore = await ev(`document.querySelector('#lf-Thumb').disabled`);
  check('default: the current default is shown first with its badge', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-default').length`)) === 1 && (await ev(`document.querySelector('#lfGallery .cm-gal-badge').textContent`)) === 'Par défaut');
  await click('#lfGallery [data-gal-sel="0"]'); await wait(250);
  await click('[data-gal-act="default"]'); await wait(300);
  check('default: the selected image became the default and the old one took its place', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-pick').length`)) === 2 && (await ev(`document.querySelector('#lfGallery .cm-gal-default .cm-imgprev img') !== null`)));
  // a data-types attribute on it once matched the editor's per-source-type visibility rule: the button was always hidden
  check('apply images: the button is visible', await vis('[data-apply-images]'));
  await click('[data-apply-images]'); await wait(600);
  const applied = JSON.parse(await ev(`JSON.stringify(__mock.refresh)`));
  check('apply images: the request targets the tag, replaces images, episode only', /^[a-z]+-[a-z0-9]{6}$/i.test(applied.Tag) && applied.ReplaceImages === true && JSON.stringify(applied.Types) === '["episode"]' && applied.IncludeChildren === false, JSON.stringify(applied));
  check('apply images: the result is shown', (await ev(`document.querySelector('#lfApplyMsg').textContent`)).includes('3 élément'));
  await shot('L3c-gallery-1440');
  // Series: the images of the library sub-folders can be copied into the gallery (never twice)
  check('folders: no import button for an episode', !(await vis('[data-gal-folders]')));
  await click('#localTree [data-node^="s:"]'); await wait(300);
  await ltab('images');
  check('folders: the series form offers the import and names the folders', (await vis('[data-gal-folders]')) && (await ev(`document.querySelector('#lfGallery').textContent`)).includes('Primary'));
  await click('[data-gal-folders]'); await wait(500);
  check('folders: the request carries the tag and the data id', (await ev(`__mock.calls.filter(function(c){return c.indexOf('FOLDER-IMPORT')===0;})[0]`)).includes('"Tag":"loc-'));
  check('folders: two images imported with their types', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-item').length`)) === 2 && (await ev(`document.querySelector('#lfGalMsg').textContent`)).includes('2 images importées'));
  await click('[data-gal-folders]'); await wait(500);
  check('folders: a second import adds nothing', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-item').length`)) === 2 && (await ev(`document.querySelector('#lfGalMsg').textContent`)).includes('2 déjà présentes'));
  check('default: with no default field, the first image of each type carries the badge', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-badge').length`)) === 2);
  // Detection by shape on a series (real decodable images): 1600x1067 and 1280x720 -> Fond, 800x450 -> Miniature, 800x1200 -> Affiche, 2400x600 -> Bannière
  await ev(`document.querySelector('#lfGalType').value='auto'; true`);
  await ev(`(async function(){var dt=new DataTransfer(); var sizes=[[1600,1067,'a.png'],[800,1200,'b.png'],[2400,600,'c.png'],[1280,720,'d.png'],[800,450,'e.png']]; for (var k=0;k<sizes.length;k++){var c=document.createElement('canvas'); c.width=sizes[k][0]; c.height=sizes[k][1]; var b=await new Promise(function(r){c.toBlob(r,'image/png');}); dt.items.add(new File([b],sizes[k][2],{type:'image/png'}));} var i=document.querySelector('[data-gal-file]'); i.files=dt.files; i.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`); await wait(1500);
  check('detection: shapes give Fond, Affiche, Bannière, Fond, Miniature', (await ev(`Array.from(document.querySelectorAll('#lfGallery .cm-gal-pick .cm-gal-meta span:first-child')).slice(2).map(function(e){return e.textContent;}).join()`)) === 'Fond,Affiche,Bannière,Fond,Miniature', await ev(`Array.from(document.querySelectorAll('#lfGallery .cm-gal-pick .cm-gal-meta span:first-child')).map(function(e){return e.textContent;}).join()`));
  // Multi-selection: click, Ctrl+click, Shift+click range -> retype all, demote all, remove all
  const mclick = async (idx, mods) => { await ev(`document.querySelector('#lfGallery [data-gal-sel="${idx}"]').dispatchEvent(new MouseEvent('click',{bubbles:true,ctrlKey:${!!mods.ctrl},shiftKey:${!!mods.shift}})); true`); await wait(200); };
  const baseCount = await ev(`document.querySelectorAll('#lfGallery .cm-gal-pick').length`);
  await click('#lfGallery [data-gal-sel="2"]'); await wait(200);
  await mclick(4, { ctrl: true }); await mclick(6, { shift: true });
  check('multi: click + Ctrl+click + Shift+click range select 4 images', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-selected').length`)) === 4 && (await ev(`document.querySelector('#lfGallery .cm-gal-actions .cm-hint').textContent`)).includes('4 images sélectionnées'));
  await ev(`var r=document.querySelector('[data-gal-retype]'); r.value='Banner'; r.dispatchEvent(new Event('change',{bubbles:true})); true`); await wait(250);
  check('multi: the type menu retypes all of them', (await ev(`Array.from(document.querySelectorAll('#lfGallery .cm-gal-selected .cm-gal-meta span:first-child')).map(function(e){return e.textContent;}).join()`)) === 'Bannière,Bannière,Bannière,Bannière');
  await click('[data-gal-act="mflag"]'); await wait(250);
  check('multi: "Ne plus utiliser par défaut" flags all of them', (await ev(`Array.from(document.querySelectorAll('#lfGallery .cm-gal-badge')).filter(function(e){return e.textContent==='Hors défaut';}).length`)) === 4);
  await click('[data-gal-act="mremove"]'); await wait(250);
  check('multi: "Retirer la sélection" removes them all at once', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-pick').length`)) === baseCount - 4);
  await click('[data-gal-act="all"]'); await wait(200);
  check('multi: "Tout sélectionner" selects every gallery image', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-selected').length`)) === baseCount - 4);
  await click('[data-gal-act="none"]'); await wait(200);
  await click('#lfGallery [data-gal-sel="2"]'); await wait(150); await click('[data-gal-act="remove"]'); await wait(200);
  await click('#lfGallery .cm-gal-pick'); await wait(200);
  check('default: the image that already is the default offers to stop being it (not to be chosen again)', (await ev(`document.querySelector('[data-gal-act="default"]').textContent.trim()`)) === 'Ne plus utiliser par défaut');
  // a second Primary image: select it and make it the default (no default field: it fills the field above and leaves the gallery)
  await ev(`document.querySelector('#lfGalType').value='Primary'; true`);
  await type('#lfGalUrl', 'https://img.test/second.jpg'); await click('[data-gal-url]'); await wait(250);
  await click('#lfGallery .cm-gal-pick:last-of-type'); await wait(200);
  await click('[data-gal-act="default"]'); await wait(250);
  check('default: another image fills the empty default field and leaves the gallery', (await ev(`var d=document.querySelector('#lfGallery .cm-gal-item.cm-gal-default:not(.cm-gal-pick)'); !!d && d.querySelector('.cm-gal-meta span').textContent==='Affiche' && document.querySelectorAll('#lfGallery .cm-gal-pick').length===2`)) === true);
  // A default image (single field) can be selected: retyped (it moves to the gallery) or removed
  await ev(`(function(){var n=document.querySelector('#lfGallery [data-gal-field]'); return !!n;})()`);
  check('default image: it is selectable', (await ev(`document.querySelectorAll('#lfGallery [data-gal-field]').length`)) >= 1);
  const defBefore = await ev(`document.querySelectorAll('#lfGallery [data-gal-field]').length`);
  await click('#lfGallery [data-gal-field]'); await wait(250);
  check('default image: selecting it enables the retype menu and "Retirer"', (await ev(`document.querySelectorAll('#lfGallery .cm-gal-selected').length`)) === 1 && (await ev(`!!document.querySelector('[data-gal-retype]') && document.querySelector('[data-gal-act="remove"]').disabled`)) === false);
  check('default image: the button offers to stop using it by default', (await ev(`document.querySelector('[data-gal-act="default"]').textContent.trim()`)) === 'Ne plus utiliser par défaut' && (await ev(`document.querySelector('[data-gal-act="default"]').disabled`)) === false);
  const galBefore = await ev(`document.querySelectorAll('#lfGallery .cm-gal-pick').length`);
  await click('[data-gal-act="default"]'); await wait(250);
  check('default image: demoted, it moves to the gallery flagged (not deleted)', (await ev(`document.querySelectorAll('#lfGallery [data-gal-field]').length`)) === defBefore - 1 && (await ev(`document.querySelectorAll('#lfGallery .cm-gal-pick').length`)) === galBefore + 1 && (await ev(`document.querySelector('#lfGallery .cm-gal-selected .cm-gal-badge').textContent`)) === 'Hors défaut');
  check('demoted image: the button offers to use it as default again', (await ev(`document.querySelector('[data-gal-act="default"]').textContent.trim()`)) === 'Utiliser comme image par défaut');
  await click('[data-gal-act="default"]'); await wait(250);
  check('demoted image: used as default again, back in its field', (await ev(`document.querySelectorAll('#lfGallery [data-gal-field]').length`)) === defBefore && (await ev(`document.querySelectorAll('#lfGallery .cm-gal-pick').length`)) === galBefore);
  await click('#lfGallery [data-gal-field]'); await wait(250);
  await click('[data-gal-act="remove"]'); await wait(250);
  check('default image: "Retirer" empties its field', (await ev(`document.querySelectorAll('#lfGallery [data-gal-field]').length`)) === defBefore - 1);
  // backdrops are a slideshow: no single default, each one shows its rank, any can be put first
  await ev(`document.querySelector('#lfGalType').value='Backdrop'; true`);
  await type('#lfGalUrl', 'https://img.test/back2.jpg'); await click('[data-gal-url]'); await wait(250);
  const rank = async () => await ev(`Array.from(document.querySelectorAll('#lfGallery .cm-gal-pick')).filter(function(e){return e.querySelector('.cm-gal-meta span').textContent==='Fond';}).map(function(e){return (e.querySelector('.cm-gal-badge')||{}).textContent;}).join()`);
  check('backdrops: each shows its rank in the slideshow, none is "Par défaut"', (await rank()) === 'Diaporama · 1,Diaporama · 2', await rank());
  await click('#lfGallery .cm-gal-pick:last-of-type'); await wait(200);
  check('backdrops: the button offers to put it at the head of the slideshow', (await ev(`document.querySelector('[data-gal-act="default"] span').textContent`)) === 'Placer en tête du diaporama' && (await ev(`document.querySelector('[data-gal-act="default"]').disabled`)) === false);
  await click('[data-gal-act="default"]'); await wait(250);
  check('backdrops: it moved to the head (rank 1)', (await ev(`document.querySelector('#lfGallery .cm-gal-selected .cm-gal-badge').textContent`)) === 'Diaporama · 1');
  await shot('L3d-gallery-folders-1440');
  await openEp(''); await wait(300);
  await click('[data-clear-img="Thumb"]'); await wait(200);
  check('image: "Retirer" empties the field', (await ev(`document.querySelector('#lf-Thumb').value`)) === '' && !(await vis('[data-clear-img="Thumb"]')));
  await ev(`(function(){var dt=new DataTransfer(); dt.items.add(new File([new Uint8Array([255,216,255,224,0,16,74,70,73,70,0,1])],'b.jpg',{type:'image/jpeg'})); var i=document.querySelector('[data-file="Thumb"]'); i.files=dt.files; i.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`); await wait(400);
  const epId = 'e:' + await ev(`document.querySelector('#lf-NodeId').value`);
  check('tree: no episode in it, the season of the edited one stays current', (await ev(`document.querySelectorAll('#localTree [data-node^="e:"]').length`)) === 0 && (await ev(`document.querySelector('#localTree [aria-current="true"]').getAttribute('data-node')`)).startsWith('n:'));
  check('episode: {loc-id} tag shown', (await ev(`document.querySelector('#lfTag').textContent`)) === '{loc-' + epId.slice(2) + '}');
  check('episode: number 1 assigned', (await ev(`document.querySelector('#lf-IndexNumber').value`)) === '1');
  // saison : ajout en lot
  const seasonId = await ev(`document.querySelector('#localTree [data-node^="n:"]').getAttribute('data-node')`);
  await openTable(seasonId);
  await type('#lfBulk', 'Deuxième\n\n  Troisième  \nQuatrième');
  await click(`#localDetail [data-bulk="${seasonId}"]`); await wait(300);
  const labels = await rows(`r.querySelector('.cm-ep-title button').textContent`);
  check('bulk add: 3 episodes (empty lines ignored)', labels === 'Le pilote | Deuxième | Troisième | Quatrième', labels);
  const nums = await rows(`r.querySelector('.cm-ep-num').textContent`);
  check('bulk add: numbers 01..04', nums === '01 | 02 | 03 | 04', nums);
  check('table: the missing information is named', (await rows(`r.querySelector('.cm-ep-warn').textContent`)).includes('miniature, date'));
  await type('#lfEpSearch', 'troisieme'); await wait(100);
  check('table: the search ignores accents and keeps its field', (await rows(`r.querySelector('.cm-ep-title button').textContent`)) === 'Troisième' && (await ev(`!!document.querySelector('#lfEpSearch')`)));
  await type('#lfEpSearch', 'zzz');
  check('table: a message when nothing matches', (await ev(`document.querySelector('#lfEpRows').textContent`)).includes('Aucun épisode ne correspond'));
  await type('#lfEpSearch', '');
  await ev(`(function(){var s=document.querySelector('[data-ep-by]'); s.value='Title'; s.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`); await wait(100);
  check('table: sort by title', (await rows(`r.querySelector('.cm-ep-title button').textContent`)) === 'Deuxième | Le pilote | Quatrième | Troisième');
  await ev(`(function(){var s=document.querySelector('[data-ep-by]'); s.value='IndexNumber'; s.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`); await wait(100);
  await openEp(epId);
  await click('.cm-ep-nav [data-node]:not(.cm-linkbtn):not([data-add])'); await wait(150);
  check('episode: "Suivant" goes to the next number', (await ev(`document.querySelector('#lf-Title').value`)) === 'Deuxième');
  await shot('L3d-episode-nav-1440');
  await click('.cm-ep-nav .cm-linkbtn'); await wait(150);
  check('episode: the back link returns to the table', await vis('#lfEpRows'));
  await shot('L3e-table-1440');
  await ltab('info');
  // The id of a series/season can be changed; "prefix-id" is the tag of an API element that it overrides
  await click(`#localTree [data-node="${seasonId}"]`); await wait(200);
  const setId = v => ev(`(function(){var e=document.querySelector('#lf-NodeId'); e.value=${JSON.stringify(v)}; e.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`);
  check('id: field offered on a season', await vis('#lf-NodeId'));
  await setId('dm-123'); await wait(200);
  check('id: "prefix-id" accepted, the tag is the API element\'s', (await ev(`document.querySelector('#lfTag').textContent`)) === '{dm-123}' && (await ev(`document.querySelector('#lf-NodeId').value`)) === 'dm-123');
  check('id: the renamed season stays selected in the tree', (await ev(`document.querySelector('#localTree [aria-current="true"]').getAttribute('data-node')`)) === 'n:dm-123');
  // Synchronise the episode list of the API season (button): add the missing ones, complete empty fields, never overwrite
  check('sync: button offered on a season with a "prefix-id" id', await vis('[data-sync-episodes]'));
  await click('[data-sync-episodes]'); await wait(300);
  check('sync: 3 API episodes added with their API tag as id', (await ev(`document.querySelectorAll('#lfEpRows .cm-ep-item[data-node^="e:dm-e"]').length`)) === 3);
  check('sync: message says what was done', (await ev(`document.querySelector('#lfSyncMsg').textContent`)).includes('3 ajoutés'));
  await openEp('e:dm-e1'); await wait(200);
  check('sync: imported episode shows the API tag and its data', (await ev(`document.querySelector('#lfTag').textContent`)) === '{dm-e1}' && (await ev(`document.querySelector('#lf-Title').value`)) === 'API 1' && (await ev(`document.querySelector('#lf-Duration').value`)) === '24:30');
  await type('#lf-Title', 'Mon titre');
  await click('#localTree [data-node="n:dm-123"]'); await wait(200);
  await click('[data-sync-episodes]:not([data-overwrite])'); await wait(300);
  check('sync again: nothing added, one episode updated, one with a kept change', (await ev(`document.querySelector('#lfSyncMsg').textContent`)).includes('0 ajouté') && (await ev(`document.querySelector('#lfSyncMsg').textContent`)).includes('1 mis à jour') && (await ev(`document.querySelector('#lfSyncMsg').textContent`)).includes('1 avec des champs modifiés'));
  await openEp('e:dm-e1'); await wait(200);
  check('sync again: the title I typed is kept', (await ev(`document.querySelector('#lf-Title').value`)) === 'Mon titre');
  await openEp('e:dm-e2'); await wait(200);
  check('sync again: an untouched field follows the API (title changed there)', (await ev(`document.querySelector('#lf-Title').value`)) === 'API 2 bis');
  await click('#localTree [data-node="n:dm-123"]'); await wait(200);
  await click('[data-overwrite]'); await wait(300);
  await openEp('e:dm-e1'); await wait(200);
  check('"Remettre les valeurs de l\'API" discards what I typed', (await ev(`document.querySelector('#lf-Title').value`)) === 'API 1');
  for (const n of [1, 2, 3]) { await openEp(`e:dm-e${n}`); await wait(150); await click(`#localDetail [data-del="e:dm-e${n}"]`); await wait(200); }
  await click('#localTree [data-node="n:dm-123"]'); await wait(200);
  await setId('not valid!'); await wait(200);
  check('id: an invalid id is refused with a message under the field and the id is kept', (await ev(`document.querySelector('#lfIdMsg').textContent`)).includes('refusé') && (await ev(`document.querySelector('#lf-NodeId').value`)) === 'dm-123');
  await click('#localTree [data-node="n:dm-123"]'); await wait(200);
  await ev(`__mock.alerts.length = 0; true`);
  await setId('3f2a-91bc-77'); await wait(200);
  check('id: an API-style id with several hyphens is accepted and tagged with the source prefix', (await ev(`document.querySelector('#lf-NodeId').value`)) === '3f2a-91bc-77' && (await ev(`document.querySelector('#lfTag').textContent`)) === '{loc-3f2a-91bc-77}', await ev(`document.querySelector('#lfTag').textContent`));
  await setId(seasonId.slice(2)); await wait(200);
  check('id: renamed back, the tag is the source\'s again', (await ev(`document.querySelector('#lfTag').textContent`)) === '{loc-' + seasonId.slice(2) + '}');
  await openEp(epId); await wait(200);
  check('episode id: the field is offered on an episode', await vis('#lf-NodeId'));
  const epOld = epId.slice(2);
  await setId('ep-renomme'); await wait(200);
  check('episode id: renamed (tag, selection in the tree)', (await ev(`document.querySelector('#lfTag').textContent`)) === '{loc-ep-renomme}' && (await ev(`'e:'+document.querySelector('#lf-NodeId').value`)) === 'e:ep-renomme');
  await click(`#localTree [data-node="n:${seasonId.slice(2)}"]`); await wait(150);
  await openEp('e:ep-renomme'); await wait(150);
  await openTable(seasonId);
  const otherEp = await ev(`Array.from(document.querySelectorAll('#lfEpRows .cm-ep-item[data-node]')).map(function(x){return x.getAttribute('data-node');}).filter(function(k){return k!=='e:ep-renomme';})[0]||''`);
  await openEp('e:ep-renomme');
  if (otherEp) {
    await setId(otherEp.slice(2)); await wait(200);
    check('episode id: an id already used by another episode is refused, the id is kept', (await ev(`document.querySelector('#lfIdMsg').textContent`)).includes('refusé') && (await ev(`document.querySelector('#lf-NodeId').value`)) === 'ep-renomme');
  }
  await setId('dm-a1v3'); await wait(200);
  check('episode id: an API episode\'s tag is accepted (it then overrides that episode)', (await ev(`document.querySelector('#lfTag').textContent`)) === '{dm-a1v3}');
  await setId(epOld); await wait(200);
  check('episode id: renamed back', (await ev(`document.querySelector('#lfTag').textContent`)) === '{loc-' + epOld + '}');
  // Series id: changed, shown in the tag, kept after saving
  const seriesNode = await ev(`document.querySelector('#localTree [data-node^="s:"]').getAttribute('data-node')`);
  await click(`#localTree [data-node="${seriesNode}"]`); await wait(200);
  check('series id: the field is offered on a series', await vis('#lf-NodeId'));
  await setId('ser1'); await wait(200);
  check('series id: renamed (tag, selection)', (await ev(`document.querySelector('#lfTag').textContent`)) === '{loc-ser1}' && (await ev(`document.querySelector('#localTree [aria-current="true"]').getAttribute('data-node')`)) === 's:ser1');
  // A series and its season may carry the same id (the API numbers them separately)
  await click(`#localTree [data-node="${seasonId}"]`); await wait(200);
  await setId('ser1'); await wait(200);
  check('id: a season may carry the same id as its series', (await ev(`document.querySelector('#lf-NodeId').value`)) === 'ser1' && !(await ev(`document.querySelector('#lfIdMsg').textContent`)));
  check('id: both are still there and told apart in the tree', (await ev(`document.querySelectorAll('#localTree .cm-t-item[data-node="s:ser1"], #localTree .cm-t-item[data-node="n:ser1"]').length`)) === 2);
  check('id: the season keeps its own form (not the series\')', (await ev(`document.querySelector('#lfTag').textContent`)) === '{loc-ser1}' && (await ev(`!!document.querySelector('[data-bulk]')`)));
  await click('#localTree [data-node="s:ser1"]'); await wait(200);
  check('id: selecting the series shows the series, not the season', !(await ev(`!!document.querySelector('[data-bulk]')`)));
  await setId('ser1'); await wait(200);
  await click('#localTree [data-node="n:ser1"]'); await wait(200);
  await setId(seasonId.slice(2)); await wait(200);
  // Two seasons cannot share an id (same level): a second season is refused the first one's id, then removed
  await click('#localTree [data-add="season"]'); await wait(250);
  await setId(seasonId.slice(2)); await wait(200);
  check('id: an id already used at the same level is refused', (await ev(`document.querySelector('#lfIdMsg').textContent`)).includes('déjà utilisé'));
  await click('#localDetail [data-del]'); await wait(250);
  check('Contenu section counter', (await ev(`document.querySelector('[data-count-for="content"]').textContent`)) === '4 épisodes');
  await openEp(epId); await wait(200);
  await shot('L4-content-1440');

  // 3b. Cast: people of the directory, role, type, "whole season"
  await ltab('cast');
  check('cast: block shown for an episode', await vis('.cm-cast'));
  const addCast = async name => { await type('#lfCastAdd', name); await click('[data-cast-add]'); await wait(150); };
  await addCast('camille DURAND');
  check('cast: add by name (case-insensitive)', (await ev(`document.querySelectorAll('.cm-cast-row').length`)) === 1 && (await ev(`document.querySelector('.cm-cast-name').textContent`)) === 'Camille Durand');
  await addCast('Inconnu Total');
  check('cast: unknown person refused with a message', (await ev(`document.querySelector('#lfCastMsg').textContent`)).includes('pas dans l\'annuaire') && (await ev(`document.querySelectorAll('.cm-cast-row').length`)) === 1);
  await addCast('emile lefevre');
  check('cast: add without accents', (await ev(`document.querySelectorAll('.cm-cast-row').length`)) === 2);
  await addCast('Émile Lefèvre');
  // The same person may hold another job on the same episode: a second row with the next free job (Actor is taken -> Director)
  check('cast: the same person can take another job (second row, next free job)', (await ev(`document.querySelectorAll('.cm-cast-row').length`)) === 3 && (await ev(`document.querySelector('[data-cast-type="2"]').value`)) === 'Director');
  await click('[data-cast-remove="2"]'); await wait(150);
  check('cast: back to two rows', (await ev(`document.querySelectorAll('.cm-cast-row').length`)) === 2);
  await type('[data-cast-role="0"]', 'Elle-même');
  await ev(`(function(){var s=document.querySelector('[data-cast-type="1"]'); s.value='Director'; s.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`);
  await addCast('Zoé Martin'); await click('[data-cast-remove="2"]'); await wait(150);
  check('cast: removal', (await ev(`document.querySelectorAll('.cm-cast-row').length`)) === 2);
  // Autocomplete with a preview (photo, name): suggestions on focus, filtered while typing, a click adds the person
  await ev(`document.querySelector('#lfCastAdd').dispatchEvent(new FocusEvent('focusin',{bubbles:true})); true`); await wait(300);
  check('cast autocomplete: suggestions with an avatar and a name', (await ev(`document.querySelectorAll('.cm-ac-opt').length`)) >= 1 && (await ev(`Array.from(document.querySelectorAll('.cm-ac-opt')).every(function(o){return !!o.querySelector('.cm-avatar') && !!o.querySelector('strong');})`)) === true);
  check('cast autocomplete: people already in the cast stay listed with what they already do', (await ev(`Array.from(document.querySelectorAll('.cm-ac-opt')).map(function(o){return o.querySelector('strong').textContent + ':' + (o.querySelector('.cm-ac-text span')||{textContent:''}).textContent;}).join('|')`)).includes('Camille Durand:déjà : Acteur') );
  await type('#lfCastAdd', 'zoe mar');
  check('cast autocomplete: filtered by the typed words, without accents', (await ev(`document.querySelectorAll('.cm-ac-opt').length`)) === 1);
  await shot('L4c-cast-autocomplete-1440');
  await click('.cm-ac-opt'); await wait(250);
  check('cast autocomplete: a click on a suggestion adds the person', (await ev(`document.querySelectorAll('.cm-cast-row').length`)) === 3 && (await ev(`Array.from(document.querySelectorAll('.cm-cast-name')).map(function(b){return b.textContent;}).includes('Zoé Martin')`)) === true);
  await click('[data-cast-remove="2"]'); await wait(150);
  await shot('L4b-cast-1440');
  // casting disabled in the settings: the cast block says so
  check('cast: no warning when casting is on', !(await vis('.cm-cast-msg[role="alert"]')));
  await ev(`document.querySelector('#CustomMetadataConfigPage').setAttribute('data-casting','off'); true`);
  await click(`#localTree [data-node="${seasonId}"]`); await wait(150); await openEp(epId); await wait(250);
  await ltab('cast');
  check('cast: warning when casting is off', (await vis('.cm-cast-msg[role="alert"]')) && (await ev(`document.querySelector('.cm-cast-msg[role="alert"]').textContent`)).includes('Importer le casting'));
  await ev(`document.querySelector('#CustomMetadataConfigPage').setAttribute('data-casting','on'); true`);
  await click(`#localTree [data-node="${seasonId}"]`); await wait(150); await openEp(epId); await wait(250);
  await click('[data-cast-season]'); await wait(200);
  check('cast: applied to the whole season', (await ev(`document.querySelector('#lfCastMsg').textContent`)).startsWith('6 ajout'));

  await openTable(seasonId);
  check('cards: large view by default, the people of each episode as chips', (await ev(`document.querySelectorAll('#localDetail .cm-ep-card .cm-ep-person').length`)) >= 4);
  check('cards: the list takes the whole width, a season selector replaces the tree', !(await vis('#localTree')) && (await vis('[data-ep-season]')));
  await shot('L3f-cards-1440');
  const sortBy = async v => { await ev(`(function(){var s=document.querySelector('[data-ep-by]'); s.value='${v}'; s.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`); await wait(150); };
  await sortBy('added');
  check('sort: "Dernier ajouté" puts the newest first', (await rows(`r.querySelector('.cm-ep-title button').textContent`)).startsWith('Quatrième'));
  await sortBy('Duration');
  check('sort: by duration, the one that has a duration comes last', (await rows(`r.querySelector('.cm-ep-title button').textContent`)).endsWith('Le pilote'));
  await sortBy('IndexNumber');
  await click('[data-ep-size="compact"]'); await wait(150);
  check('table: the compact view has no chips', (await ev(`document.querySelectorAll('#localDetail .cm-ep-person').length`)) === 0 && (await ev(`!!document.querySelector('.cm-ep-table')`)));
  await click('[data-ep-size="grid"]'); await wait(150);
  check('grid: cards without overview or names, several per row', !(await vis('.cm-ep-cards.grid .cm-ep-pname')) && (await ev(`(function(){var c=document.querySelectorAll('.cm-ep-cards.grid .cm-ep-card'); return c.length>1 && c[0].offsetTop===c[1].offsetTop;})()`)));
  await shot('L3g-grid-1440');
  await click('[data-ep-size="large"]'); await wait(150);
  await ltab('info');
  check('cards: the tree comes back on the other sub-tabs', await vis('#localTree'));

  // Title case: setting of the source, buttons, paste preview, batch on the season
  const fire = (sel, value, type) => ev(`(function(){var e=document.querySelector(${JSON.stringify(sel)}); e.value=${JSON.stringify(value)}; e.dispatchEvent(new Event('${type}',{bubbles:true})); return true;})()`);
  const val = sel => ev(`document.querySelector('${sel}').value`);
  await ev(`document.querySelector('#srcTitleCase').value='words'; true`);
  await openEp(epId);
  const typedTitle = await val('#lf-Title');
  await fire('#lf-Title', "L'ÉQUIPE DE SAINT-MALO, PARTIE II", 'change');
  check('case: a title in capitals is converted on leaving the field', (await val('#lf-Title')) === "L'Équipe De Saint-Malo, Partie II", await val('#lf-Title'));
  await click('[data-case-undo]');
  check('case: "Annuler" gives back what was typed', (await val('#lf-Title')) === "L'ÉQUIPE DE SAINT-MALO, PARTIE II");
  await fire('#lf-Title', 'Retour de la NASA', 'change');
  check('case: a title written by hand is left alone', (await val('#lf-Title')) === 'Retour de la NASA');
  await click('[data-case="upper"]');
  check('case: the buttons force a style', (await val('#lf-Title')) === 'RETOUR DE LA NASA');
  await shot('L3h-case-title-1440');
  await openTable(seasonId);
  await fire('#lfBulk', 'LE RETOUR À PARIS', 'input');
  check('case: the pasted list is previewed', (await ev(`document.querySelector('#lfBulkPreview b').textContent`)) === 'Le Retour À Paris');
  await fire('#lfBulk', '', 'input');
  await click('[data-case-open]'); await wait(150);
  check('case: batch lists the changes, capitals ticked and hand-written titles not', (await ev(`document.querySelectorAll('[data-case-row]:checked').length`)) === 1 && (await ev(`document.querySelectorAll('[data-case-row]').length`)) >= 1);
  await shot('L3i-case-batch-1440');
  await click('[data-case-apply]'); await wait(200);
  check('case: batch applied', (await rows(`r.querySelector('.cm-ep-title button').textContent`)).includes('Retour De La Nasa'));
  await openEp(epId);
  await fire('#lf-Title', typedTitle, 'input');
  await ev(`document.querySelector('#srcTitleCase').value=''; true`);

  // 4. Saving: content first, then the source
  check('unsaved changes flagged', (await ev(`document.querySelector('#dirtyState').textContent`)).includes('non enregistrées'));
  await click('#btnSaveStay'); await wait(600);
  check('save and stay: the editor is still open, nothing pending', !(await ev(`document.querySelector('#editorView').hidden`)) && (await ev(`document.querySelector('#dirtyState').textContent`)).startsWith('Enregistré à') && (await ev(`document.querySelector('#btnCancelEdit').textContent`)).trim() === 'Fermer');
  check('save and stay: the source is in the config once', (await ev(`__mock.config.Sources.filter(function(s){return s.SourceType==='Local';}).length`)) === 1 && (await ev(`document.querySelector('#editIndex').value`)) !== '-1');
  await click('#btnSaveQuit'); await wait(600);
  check('save and quit: back to the list, still one source', (await ev(`document.querySelector('#editorView').hidden`)) && (await ev(`__mock.config.Sources.filter(function(s){return s.SourceType==='Local';}).length`)) === 1);
  const mock = await ev(`JSON.stringify({calls: __mock.calls, alerts: __mock.alerts, sources: __mock.config.Sources, local: __mock.local})`);
  const m = JSON.parse(mock);
  const src = m.sources.find(s => s.SourceType === 'Local') || {};
  check('content PUT before the config', m.calls.findIndex(c => c.startsWith('PUT ')) >= 0 && m.calls.findIndex(c => c.startsWith('PUT ')) < m.calls.indexOf('PLUGIN'), m.calls.join(','));
  check('source saved: type, prefix, name', src.SourceType === 'Local' && src.Prefix === 'loc' && src.Name === 'Mes vidéos');
  check('source saved: imposed endpoints and mappings', src.BaseUrl === 'local://local' && src.VideoEndpoint === '/videos/{id}' && src.EpisodeListEndpoint === '/sources/{id}/videos'
    && src.VideoFieldMappings.Title === 'title' && src.EpisodeListMappings.PreviewUrl === 'preview.url' && src.EpisodeListMappings.Id === 'id');
  check('source saved: LocalDataId (16 hex)', /^[0-9a-f]{16}$/.test(src.LocalDataId || ''));
  const content = m.local[src.LocalDataId];
  const ep = content && content.Series[0].Seasons[0].Episodes.find(e => e.Title === 'Le pilote');
  check('series id: the new id is what was saved', content && content.Series[0].Id === 'ser1', JSON.stringify(content && content.Series[0].Id));
  check('content saved: 1 series, 1 season, 4 episodes', content && content.Series.length === 1 && content.Series[0].Seasons[0].Episodes.length === 4);
  check('content saved: episode fields', ep && ep.Duration === '24:30' && /^local:\/\/img\/[0-9a-f]{16}\/ep-[a-z0-9]+\.jpg$/.test(ep.Thumb) && ep.IndexNumber === 1 && ep.Tags.join() === 'a,b', JSON.stringify(ep));
  check('the API already present is untouched', m.sources[0].Name === 'API démo' && !m.sources[0].SourceType);
  check('aucune alerte d\'erreur', m.alerts.length === 0, m.alerts.join(' / '));

  const castSaved = JSON.parse(await ev(`JSON.stringify(Object.values(__mock.local)[0].Series[0].Seasons[0].Episodes.map(function(e){return {t:e.Title,c:e.Cast};}))`));
  const pilot = castSaved.find(e => e.t === 'Le pilote');
  check('cast saved: role and type', pilot && pilot.c.length === 2 && pilot.c[0].PersonId === 'p1' && pilot.c[0].Role === 'Elle-même' && pilot.c[1].Type === 'Director', JSON.stringify(pilot));
  check('cast saved: copied to the 3 other episodes', castSaved.filter(e => e.c && e.c.length === 2).length === 4, JSON.stringify(castSaved.map(e => e.c && e.c.length)));

  // 5. Back on the list: "Locale" card, statistics, banner
  check('back on the list', await vis('#listView'));
  check('local card: "Locale" badge, no Tester link', (await ev(`(function(){var c=document.querySelectorAll('${P} #sourcesList .cm-card')[1]; return !!c.querySelector('.cm-kind') && !Array.from(c.querySelectorAll('button')).some(function(b){return b.textContent.trim()==='Tester';});})()`)));
  check('local card: statistics', (await ev(`document.querySelector('#sourcesList [data-local-stats]').textContent`)) === '1 série · 1 saison · 4 épisodes');
  check('banner after saving', await vis('#postSaveNotice'));
  check('banner: "Appliquer aux épisodes" offered', await vis('#btnNoticeApply'));
  await click('#btnNoticeApply'); await wait(300);
  check('"Appliquer aux épisodes" calls the server for this source', (await ev(`__mock.calls.filter(function(c){return c.indexOf('POST')===0 && c.indexOf('People/Apply')>0;}).length`)) === 1);
  await shot('L5-list-1440');

  // 6. Reopening: the content is reloaded, deleting an episode, saving
  await ev(`document.querySelectorAll("#sourcesList article.cm-card")[2-1].querySelector(".raised").click(); true`); await wait(500);
  check('reopening: local type and content reloaded', (await ev(`document.querySelector('#editorView').getAttribute('data-source-type')`)) === 'local' && (await ev(`document.querySelectorAll('#localTree .cm-t-item').length`)) === 2);
  await click(`${P} [data-go="content"]`); await wait(200);
  await openTable(seasonId);
  const quatriemeId = await ev(`Array.from(document.querySelectorAll('#lfEpRows .cm-ep-item[data-node]')).find(function(b){return b.textContent.indexOf('Quatrième')>=0;}).getAttribute('data-node')`);
  await openEp(quatriemeId); await wait(150);
  await click(`#localDetail [data-del="${quatriemeId}"]`); await wait(250);
  await openTable(seasonId);
  check('deleting an episode', (await ev(`document.querySelectorAll('#lfEpRows .cm-ep-item[data-node]').length`)) === 3);
  await click('#btnSaveQuit'); await wait(600);
  const after = JSON.parse(await ev(`JSON.stringify(__mock.local)`));
  const key = Object.keys(after)[0];
  check('deletion saved', after[key].Series[0].Seasons[0].Episodes.length === 3);

  // 7. Mobile
  await size(390, 900, true);
  await ev(`document.querySelectorAll("#sourcesList article.cm-card")[2-1].querySelector(".raised").click(); true`); await wait(400);
  await click(`${P} [data-go="content"]`); await wait(200);
  await openEp(epId); await wait(300);
  const overflow = await ev(`document.documentElement.scrollWidth > window.innerWidth + 2`);
  check('mobile: no horizontal scroll', !overflow);
  await shot('L6-content-mobile');
  await openTable(seasonId);
  check('mobile: the table fits, no horizontal scroll', !(await ev(`document.documentElement.scrollWidth > window.innerWidth + 2`)));
  await ev(`document.querySelector('#lfEpRows').scrollIntoView({block:'center'}); true`);
  await shot('L6b-table-mobile');
  await size(1440, 1000);

  // 8. Deleting the source: also deletes its content
  await click('#btnDeleteSource'); await wait(500);
  const end = JSON.parse(await ev(`JSON.stringify({calls: __mock.calls, sources: __mock.config.Sources.length, local: Object.keys(__mock.local).length})`));
  check('deletion: source removed and content deleted', end.sources === 1 && end.local === 0 && end.calls.some(c => c.startsWith('DELETE ')), JSON.stringify(end));

  // 8b. People source: third type, dedicated editor
  await click(`${P} #btnAddSource`); await wait(200);
  check('type choice: 4 options', (await ev(`document.querySelectorAll('#typeChooser [data-new-type]').length`)) === 4);
  await click('#typeChooser [data-new-type="people"]'); await wait(300);
  const pnav = await ev(`Array.from(document.querySelectorAll('${P} .cm-nav-item')).filter(function(b){return b.offsetParent!==null;}).map(function(b){return b.getAttribute('data-go');}).join(',')`);
  check('people source: sections = general,person,network,thumbs', pnav === 'general,person,network,thumbs', pnav);
  check('people source: URL visible, endpoint and mapping pre-filled', (await vis('#srcBaseUrl')) && (await ev(`document.querySelector('#srcPersonEndpoint').value`)) === '/people/{id}' && (await ev(`document.querySelector('#srcPersonName').value`)) === 'name');
  check('people source: the test only offers "Personne"', (await ev(`Array.from(document.querySelector('#testItemType').options).filter(function(o){return !o.hidden;}).map(function(o){return o.value;}).join(',')`)) === 'person' && (await ev(`document.querySelector('#testItemType').value`)) === 'person');
  await type('#srcName', 'Personnes démo'); await type('#srcPrefix', 'pe'); await type('#srcBaseUrl', 'http://people.test');
  check('people source: the image address field is empty by default', (await ev(`document.querySelector('#srcPersonPhotoBase').value`)) === '');
  await type('#srcPersonPhotoBase', 'https://images.test/p/w185');
  await shot('L8-people-source-1440');
  await click('#btnSaveQuit'); await wait(600);
  const ps = JSON.parse(await ev(`JSON.stringify(__mock.config.Sources)`)).find(x => x.SourceType === 'People') || {};
  check('people source saved', ps.Prefix === 'pe' && ps.PersonEndpoint === '/people/{id}' && ps.PersonMappings.Photo === 'photo' && ps.BaseUrl === 'http://people.test' && !ps.EpisodeListEndpoint, JSON.stringify(ps));
  check('people source saved: image address kept', ps.PersonMappings.PhotoBaseUrl === 'https://images.test/p/w185', JSON.stringify(ps.PersonMappings));
  check('card: "Personnes" badge', (await ev(`Array.from(document.querySelectorAll('${P} #sourcesList .cm-kind')).map(function(b){return b.textContent;}).join()`)).includes('Personnes'));
  await ev(`document.querySelectorAll("#sourcesList article.cm-card")[2-1].querySelector(".raised").click(); true`); await wait(300);
  await click('#btnDeleteSource'); await wait(400);

  // Targeted refresh: cards grouped by prefix, a header with the types and a button (never automatic)
  check('refresh: the API source has a group header with its prefix', (await vis('.cm-group-head[data-group="dm"]')) && (await ev(`document.querySelector('.cm-group-head[data-group="dm"] .cm-tag').textContent`)).includes('dm'));
  check('refresh: the header offers series / seasons / episodes on, images on', (await ev(`['series','season','episode'].every(function(t){return document.querySelector('.cm-group-head[data-group="dm"] [data-rf="'+t+'"]').checked;}) && document.querySelector('.cm-group-head[data-group="dm"] [data-rf="images"]').checked`)) === true);
  await shot('L11-source-groups-1440');
  // Richer list for the screenshots: an API + local pair sharing a prefix, a second API, a People source, a disabled source
  await ev(`(function(){var base=JSON.parse(JSON.stringify(__mock.config.Sources[0]));
    var loc=Object.assign({},base,{Name:'Surcharges locales',SourceType:'Local',LocalDataId:'zz11',BaseUrl:'local://local'});
    var yt=Object.assign({},base,{Name:'API YouTube',Prefix:'yt',BaseUrl:'https://yt.example.org/api',Enabled:false,EpisodeListEndpoint:''});
    var pe=Object.assign({},base,{Name:'Annuaire acteurs',Prefix:'pe',SourceType:'People',BaseUrl:'http://people.test'});
    window.renderSourcesList([base,loc,yt,pe]); return true;})()`);
  await size(1440, 900); await wait(400); await shot('L12-groups-pair-1440');
  await size(1920, 900); await wait(400); await shot('L12-groups-pair-1920');
  await size(412, 900, true); await wait(400); await shot('L12-groups-pair-mobile');
  await size(1440, 900); await wait(300);
  const choice = () => ev(`(function(){var l=document.querySelector('.cm-group-head[data-group="dm"] [data-rf="season"]').closest('label'); var s=getComputedStyle(l); var r=l.getBoundingClientRect(); return JSON.stringify({w:Math.round(r.width*10)/10, h:Math.round(r.height*10)/10, bg:s.backgroundColor, color:s.color, mark:getComputedStyle(l.querySelector('span'),'::before').content});})()`).then(JSON.parse);
  await ev(`document.activeElement && document.activeElement.blur(); true`);
  const ticked = await choice();
  await ev(`document.querySelector('.cm-group-head[data-group="dm"] [data-rf="season"]').click(); true`); await wait(200);
  const unticked = await choice();
  check('refresh: a choice left out looks off (no fill, grey words, hollow mark)', ticked.bg !== unticked.bg && unticked.bg === 'rgba(0, 0, 0, 0)' && ticked.color !== unticked.color && unticked.mark !== ticked.mark, JSON.stringify([ticked, unticked]));
  check('refresh: a choice keeps its size, chosen or not', ticked.w === unticked.w && ticked.h === unticked.h, JSON.stringify([ticked, unticked]));
  await shot('L13-choices-1440');
  await click('.cm-group-head[data-group="dm"] [data-refresh]'); await wait(1800);
  const sent = JSON.parse(await ev(`JSON.stringify(__mock.refresh)`));
  check('refresh: the request carries the prefix, the checked types, images replaced by default', sent.Prefix === 'dm' && JSON.stringify(sent.Types) === JSON.stringify(['series', 'episode']) && sent.ReplaceImages === true, JSON.stringify(sent));
  check('refresh: the progress is shown then the result', (await ev(`document.querySelector('.cm-group-status[data-refresh-status="dm"]').textContent`)).includes('Terminé : 3 / 3'));
  check('refresh: the button is usable again', (await ev(`document.querySelector('.cm-group-head[data-group="dm"] [data-refresh]').disabled`)) === false);
  // Images unticked: metadata only
  await ev(`document.querySelector('.cm-group-head[data-group="dm"] [data-rf="images"]').click(); true`);
  await click('.cm-group-head[data-group="dm"] [data-refresh]'); await wait(1800);
  const sentImages = JSON.parse(await ev(`JSON.stringify(__mock.refresh)`));
  check('refresh: with Images unticked only the metadata is replaced', sentImages.ReplaceImages === false, JSON.stringify(sentImages));
  // An old poster.jpg left in a media folder: the result says so (Jellyfin would pick it again at the next scan)
  await ev(`__mock.kept = 2; true`);
  await click('.cm-group-head[data-group="dm"] [data-refresh]'); await wait(1800);
  const keptText = await ev(`document.querySelector('.cm-group-status[data-refresh-status="dm"]').textContent`);
  check('refresh: old image files left in the media folders are reported', /2 anciens fichiers image restent/.test(keptText) && /supprimez-les/.test(keptText), keptText);
  await shot('L13-refresh-kept-files');
  await ev(`__mock.kept = 0; true`);
  // Library whose provider lists do not include the plugin: a warning names the library and the types (read-only check)
  check('libraries: no warning while every library uses the plugin', (await ev(`document.querySelector('#libraryWarn').hidden`)) === true);
  await ev(`__mock.libraries = [
    { Name: 'Séries', CollectionType: 'tvshows', LibraryOptions: { TypeOptions: [
      { Type: 'Series', MetadataFetchers: ['Custom Metadata Provider'], ImageFetchers: ['TheMovieDb'] },
      { Type: 'Season', MetadataFetchers: ['Custom Metadata Provider'], ImageFetchers: [] },
      { Type: 'Episode', MetadataFetchers: ['TheMovieDb'], ImageFetchers: ['Custom Image Provider'] }] } },
    { Name: 'Films', CollectionType: 'movies', LibraryOptions: { TypeOptions: [{ Type: 'Movie', MetadataFetchers: [], ImageFetchers: [] }] } },
    { Name: 'Animés', CollectionType: 'tvshows', LibraryOptions: { TypeOptions: [] } }]; true`);
  await ev(`document.querySelector('${P}').dispatchEvent(new Event('pageshow')); true`); await wait(500);
  const libText = await ev(`document.querySelector('#libraryWarn').hidden ? '' : document.querySelector('#libraryWarn').textContent`);
  check('libraries: the warning names the library whose providers miss the plugin', /Médiathèque « Séries »/.test(libText), libText);
  check('libraries: images missing for series and seasons, metadata for episodes', /Custom Image Provider » n'est pas coché pour les séries et saisons/.test(libText) && /Custom Metadata Provider » n'est pas coché pour les épisodes/.test(libText), libText);
  check('libraries: a movie library and a library without provider lists are not reported', !/Films/.test(libText) && !/Animés/.test(libText), libText);
  check('libraries: the warning says where to tick the providers', /Tableau de bord → Médiathèques → « Séries »/.test(libText), libText);
  await shot('L14-library-providers-warning');
  await ev(`__mock.libraries = []; true`);
  await ev(`document.querySelector('${P}').dispatchEvent(new Event('pageshow')); true`); await wait(500);
  check('libraries: the warning goes away once the libraries are fine', (await ev(`document.querySelector('#libraryWarn').hidden`)) === true);
  // 9. API source: the editor is unchanged
  await ev(`document.querySelectorAll("#sourcesList article.cm-card")[1-1].querySelector(".raised").click(); true`); await wait(300);
  const shown_ = (selector) => ev(`Array.from(document.querySelectorAll('${P} ${selector}')).filter(function(b){return b.offsetParent!==null;}).map(function(b){return b.getAttribute('data-go');}).join(',')`);
  check('API source: one menu entry for its videos', (await shown_('.cm-nav-item')) === 'general,studio,group-video,network,thumbs', await shown_('.cm-nav-item'));
  check('API source: no sub-tab on « Général »', (await shown_('.cm-subitem')) === '');
  await click(`${P} [data-go="group-video"]`); await wait(200);
  check('API source: the five video sections are its sub-tabs', (await shown_('.cm-subitem')) === 'endpoints,video,season,series,episodes', await shown_('.cm-subitem'));
  await click(`${P} .cm-subitem[data-go="series"]`); await wait(200);
  await click(`${P} [data-go="general"]`); await click(`${P} [data-go="group-video"]`); await wait(200);
  check('API source: back on a content, the section last shown', await vis('[data-section="series"]'));
  await click(`${P} [data-go="general"]`); await wait(200);
  check('source API : URL de base visible et obligatoire', (await vis('#srcBaseUrl')) && (await ev(`document.querySelector('#srcBaseUrl').required`)) === true);
  check('source API : panneau de test visible', await vis('.cm-test'));
  // changing the prefix of an existing source: warning then confirmation
  check('prefix unchanged: no warning', !(await vis('#prefixWarn')));
  await type('#srcPrefix', 'zz');
  check('prefix changed: warning with the old and the new tag', (await vis('#prefixWarn')) && (await ev(`document.querySelector('#prefixWarn').textContent`)).includes('{dm-…}') && (await ev(`document.querySelector('#prefixWarn').textContent`)).includes('{zz-…}'));
  await shot('L9-prefix-warning-1440');
  await type('#srcPrefix', 'dm');
  check('prefix restored: warning removed', !(await vis('#prefixWarn')));
  await type('#srcPrefix', 'zz');
  await ev(`window.__cmdAnswer='cancel'; if(!window.__cmdAuto){window.__cmdAuto=new MutationObserver(function(){var b=document.querySelector('.cmd-backdrop [data-cmd='+window.__cmdAnswer+']'); if(b){b.click();}}); window.__cmdAuto.observe(document.documentElement,{childList:true,subtree:true});} true`);
  await click('#btnSaveQuit'); await wait(400);
  check('prefix: confirmation refused = stay in the editor, nothing saved', (await vis('#editorView')) && JSON.parse(await ev(`JSON.stringify(__mock.config.Sources.map(function(x){return x.Prefix;}))`))[0] === 'dm');
  await ev(`window.__cmdAnswer='ok'; if(!window.__cmdAuto){window.__cmdAuto=new MutationObserver(function(){var b=document.querySelector('.cmd-backdrop [data-cmd='+window.__cmdAnswer+']'); if(b){b.click();}}); window.__cmdAuto.observe(document.documentElement,{childList:true,subtree:true});} true`);
  await click('#btnSaveQuit'); await wait(500);
  check('prefix: confirmation = saved', JSON.parse(await ev(`JSON.stringify(__mock.config.Sources.map(function(x){return x.Prefix;}))`))[0] === 'zz');
  // Custom headers: quotes in a value are kept (typed, saved, shown again)
  await ev(`document.querySelectorAll("#sourcesList article.cm-card")[1-1].querySelector(".raised").click(); true`); await wait(300);
  await click('[data-go="network"]'); await wait(200);
  await click('button[onclick="addHeader()"]'); await wait(150);
  const quoted = '"Chromium";v="120", "Not?A_Brand";v="8"';
  await ev(`(function(){var r=document.querySelectorAll('.cm-header-row input'); var k=r[r.length-2], v=r[r.length-1]; k.value='sec-ch-ua'; k.dispatchEvent(new Event('input',{bubbles:true})); v.value=${JSON.stringify(quoted)}; v.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
  await click('#btnSaveQuit'); await wait(500);
  const savedHeaders = JSON.parse(await ev(`JSON.stringify(__mock.config.Sources[0].CustomHeaders || [])`));
  check('headers: quotes kept in the saved value', savedHeaders.some(h => h.Key === 'sec-ch-ua' && h.Value === quoted), JSON.stringify(savedHeaders));
  await ev(`document.querySelectorAll("#sourcesList article.cm-card")[1-1].querySelector(".raised").click(); true`); await wait(300);
  await click('[data-go="network"]'); await wait(200);
  const shown = await ev(`Array.from(document.querySelectorAll('.cm-header-row input')).map(function(i){return i.value;}).join('|')`);
  check('headers: quotes kept when the source is reopened', shown.includes(quoted), shown);
  // Switch per header: off = kept but not sent
  check('headers: a new header is on by default', (await ev(`Array.from(document.querySelectorAll('.cm-header-row input.cm-switch')).every(function(c){return c.checked;})`)) === true);
  await ev(`(function(){var c=Array.from(document.querySelectorAll('.cm-header-row input.cm-switch')).pop(); c.click(); return true;})()`); await wait(150);
  await ev(`document.querySelector('.cm-header-row').scrollIntoView({block:'center'}); true`); await wait(150);
  await shot('L10-headers-switch-1440');
  check('headers: the Réseau counter only counts the headers that are on', (await ev(`document.querySelector('[data-count-for="network"]').textContent`)) === 'Par défaut');
  check('headers: switching off dims the row', (await ev(`document.querySelector('.cm-header-row:last-child').classList.contains('cm-header-off')`)) === true);
  await click('#btnSaveQuit'); await wait(500);
  const offHeaders = JSON.parse(await ev(`JSON.stringify(__mock.config.Sources[0].CustomHeaders || [])`));
  check('headers: the switch is saved (Enabled false)', offHeaders.some(h => h.Key === 'sec-ch-ua' && h.Enabled === false), JSON.stringify(offHeaders));
  await ev(`document.querySelectorAll("#sourcesList article.cm-card")[1-1].querySelector(".raised").click(); true`); await wait(300);
  await click('[data-go="network"]'); await wait(200);
  check('headers: reopened, the header is still switched off', (await ev(`Array.from(document.querySelectorAll('.cm-header-row input.cm-switch')).pop().checked`)) === false);
  // Click-to-fill for the people: the list may be nested, and one of its entries may hold a list of its own
  await click('[data-go="video"]'); await wait(200);
  await type('#testItemId', '1');
  await click('#btnTestSource'); await wait(400);
  const pick = async (field, path) => {
    await ev(`document.querySelector('${field}').dispatchEvent(new FocusEvent('focusin',{bubbles:true})); true`);
    await click(`#pickTree .cm-pick-leaf[data-path="${path}"]`); await wait(100);
    return ev(`document.querySelector('${field}').value`);
  };
  let picked = await pick('#srcVideoCast', 'results[0].cast');
  check('click-to-fill: a click on the list of people writes that list', picked === 'results[0].cast', picked);
  picked = await pick('#srcVideoCastName', 'results[0].cast[0].name');
  check('click-to-fill: a field of a person is relative to one entry of the list', picked === 'name', picked);
  picked = await pick('#srcVideoCastImage', 'results[0].cast[0].images[0].url');
  check('click-to-fill: a photo inside a list of the person keeps its whole path', picked === 'images[0].url', picked);
  picked = await pick('#srcVideoCast', 'results[0].cast[0].name');
  check('click-to-fill: a click on a name writes the list it is in', picked === 'results[0].cast', picked);
  await click('#btnCancelEdit'); await wait(300);
  await shot('L7-api-editor-1440');
} catch (e) { fail++; console.log('FAIL stopped:', e.stack.split('\n').slice(0, 3).join(' ')); } finally {
  console.log(`\n${pass} PASS, ${fail} FAIL`);
  ws.close(); chrome.kill(); try { fs.rmSync(profile, { recursive: true, force: true, maxRetries: 10, retryDelay: 300 }); } catch {}
  process.exit(fail ? 1 : 0);
}
