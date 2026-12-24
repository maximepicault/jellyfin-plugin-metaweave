// People screen in the REAL jellyfin-web (theme included) against the real server, through headless Chrome + the DevTools protocol.
// Usage: node config-people-real.mjs <base_url> <out_dir> [user] [password]
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { trackChrome, chromeTmp } from './chrome-session.mjs';

const [J, outDir, user = 'admin', password = 'admin'] = process.argv.slice(2).filter(a => !a.startsWith('--'));
if (!J || !outDir) { console.error('usage: node shoot.mjs <base_url> <out_dir> [user] [password]'); process.exit(2); }
fs.mkdirSync(outDir, { recursive: true });
const port = 9336;
const profile = fs.mkdtempSync(path.join(outDir, '.profile-'));
const chrome = spawn('google-chrome', ['--headless=new', '--no-sandbox', '--disable-gpu', '--hide-scrollbars',
  `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`, 'about:blank'], { stdio: 'ignore', detached: true, env: { ...process.env, TMPDIR: chromeTmp() } });
trackChrome(chrome, profile);
const wait = ms => new Promise(r => setTimeout(r, ms));

let targets = [];
for (let i = 0; i < 50 && !targets.length; i++) { try { targets = await (await fetch(`http://127.0.0.1:${port}/json`)).json(); } catch {} await wait(200); }
const ws = new WebSocket(targets.find(t => t.type === 'page').webSocketDebuggerUrl);
await new Promise(r => (ws.onopen = r));
let id = 0; const pending = {};
ws.onmessage = m => { const d = JSON.parse(m.data); if (d.id && pending[d.id]) { pending[d.id](d); delete pending[d.id]; }
  // "Leave the page?" (unsaved changes) blocks every later call until it is answered: leave
  if (d.method === 'Page.javascriptDialogOpening') { ws.send(JSON.stringify({ id: ++id, method: 'Page.handleJavaScriptDialog', params: { accept: true } })); } };
// A call that never answers (page navigating under a pending evaluation, ...) used to hang the whole run for ever: give up after 30 s and say which one
const send = (method, params = {}) => new Promise(r => {
  const i = ++id; pending[i] = r; ws.send(JSON.stringify({ id: i, method, params }));
  setTimeout(() => { if (pending[i]) { delete pending[i]; console.log('⚠️ no answer in 30 s:', method, JSON.stringify(params).slice(0, 120)); r({}); } }, 30000);
});
const evalJs = async expr => (await send('Runtime.evaluate', { expression: expr, awaitPromise: true, returnByValue: true })).result?.result?.value;
const size = (w, h, mobile = false) => send('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: 1, mobile });
const shot = async name => { const r = await send('Page.captureScreenshot', { format: 'png' }); const f = path.join(outDir, `${name}.png`); fs.writeFileSync(f, Buffer.from(r.result.data, 'base64')); console.log('📸', f); };
const until = async (expr, ms = 20000) => { const t = Date.now(); while (Date.now() - t < ms) { if (await evalJs(expr)) return true; await wait(300); } console.log('⚠️ timeout:', expr); return false; };

// Starting state prepared by the script itself (people source « pe », directory, casts), restored at the end
const SEED = `(async function(){
  var tok = ApiClient.accessToken(), pid = '12345678-1234-1234-1234-123456789abc';
  var cfg = await ApiClient.getPluginConfiguration(pid);
  window.__seedBackup = { sources: JSON.parse(JSON.stringify(cfg.Sources || [])) };
  cfg.EnableCasting = true;   // an interrupted run may have left it off
  cfg.Sources = (cfg.Sources || []).filter(function(s){ return s.SourceType !== 'People'; });
  cfg.Sources.push({ Name: 'Personnes démo', Prefix: 'pe', SourceType: 'People', BaseUrl: 'http://172.17.0.1:8765', PersonEndpoint: '/people/{id}', PersonMappings: { Name: 'name', Photo: 'photo', Bio: 'bio' }, Enabled: true, SendOriginReferer: false });
  // Two people sources whose answer is a LIST (a search url taking the identifier as a parameter): root list, and list inside an object
  cfg.Sources.push({ Name: 'Personnes liste', Prefix: 'pl', SourceType: 'People', BaseUrl: 'http://172.17.0.1:8765', PersonEndpoint: '/people-list?user={id}', PersonMappings: { Name: '[0].profile.displayName', Photo: '[0].profile.avatar', Bio: '[0].profile.about' }, Enabled: true, SendOriginReferer: false });
  cfg.Sources.push({ Name: 'Personnes recherche', Prefix: 'pw', SourceType: 'People', BaseUrl: 'http://172.17.0.1:8765', PersonEndpoint: '/people-wrapped?user={id}', PersonMappings: { Name: 'results[0].name', Photo: 'results[0].photo', Bio: 'results[0].bio' }, Enabled: true, SendOriginReferer: false });
  cfg.Sources.push({ Name: 'Personnes liste sans chemin', Prefix: 'px', SourceType: 'People', BaseUrl: 'http://172.17.0.1:8765', PersonEndpoint: '/people-list?user={id}', PersonMappings: { Name: 'profile.displayName', Photo: '', Bio: '' }, Enabled: true, SendOriginReferer: false });
  // The photo is a path ("/p1.jpg") that lives on another address than the API: prefix form, and {value} template form
  cfg.Sources.push({ Name: 'Personnes chemin', Prefix: 'pi', SourceType: 'People', BaseUrl: 'http://172.17.0.1:8765', PersonEndpoint: '/people-path/{id}', PersonMappings: { Name: 'name', Photo: 'profile_path', PhotoBaseUrl: 'http://172.17.0.1:8765/img', Bio: 'bio' }, Enabled: true, SendOriginReferer: false });
  cfg.Sources.push({ Name: 'Personnes gabarit', Prefix: 'pt', SourceType: 'People', BaseUrl: 'http://172.17.0.1:8765', PersonEndpoint: '/people-path/{id}', PersonMappings: { Name: 'name', Photo: 'profile_path', PhotoBaseUrl: 'http://172.17.0.1:8765/img/{value}?size=200', Bio: 'bio' }, Enabled: true, SendOriginReferer: false });
  cfg.Sources.push({ Name: 'Personnes images en liste', Prefix: 'pg', SourceType: 'People', BaseUrl: 'http://172.17.0.1:8765', PersonEndpoint: '/people-images/{id}', PersonMappings: { Name: '[0].name', Photo: '[0].images[0].file_path', PhotoBaseUrl: 'http://172.17.0.1:8765/img', Bio: '[0].bio' }, Enabled: true, SendOriginReferer: false });
  cfg.Sources.push({ Name: 'Personnes chemin sans base', Prefix: 'pn', SourceType: 'People', BaseUrl: 'http://172.17.0.1:8765', PersonEndpoint: '/people-path/{id}', PersonMappings: { Name: 'name', Photo: 'profile_path', Bio: 'bio' }, Enabled: true, SendOriginReferer: false });
  await ApiClient.updatePluginConfiguration(pid, cfg);
  async function put(path, body) { await fetch(ApiClient.getUrl(path), { method: 'PUT', headers: { 'Content-Type': 'application/json', Authorization: 'MediaBrowser Token="' + tok + '"' }, body: JSON.stringify(body) }); }
  await put('CustomMetadata/People', { Version: 1, People: [
    { Id: 'pers01', Name: 'Camille Durand', Photo: 'http://172.17.0.1:8765/img/p1.jpg', Bio: 'Comédienne.', Links: [{ Prefix: 'pe', ExternalId: 'p1' }] },
    { Id: 'manu01', Name: 'Invité Maison', Photo: '', Bio: 'Saisi à la main.', Links: [] },
    ] });
  await put('CustomMetadata/People/EpisodeCast', { Version: 1, Episodes: [] });
  return true; })()`;
const RESTORE = `(async function(){
  var tok = ApiClient.accessToken(), pid = '12345678-1234-1234-1234-123456789abc';
  var cfg = await ApiClient.getPluginConfiguration(pid);
  cfg.Sources = (cfg.Sources || []).filter(function(s){ return s.SourceType !== 'People' && s.SourceType !== 'Local'; });
  await ApiClient.updatePluginConfiguration(pid, cfg);
  async function put(path, body) { await fetch(ApiClient.getUrl(path), { method: 'PUT', headers: { 'Content-Type': 'application/json', Authorization: 'MediaBrowser Token="' + tok + '"' }, body: JSON.stringify(body) }); }
  await put('CustomMetadata/People', { Version: 1, People: [] });
  await put('CustomMetadata/People/EpisodeCast', { Version: 1, Episodes: [] });
  return true; })()`;
const P = '#CustomMetadataPeoplePage';
let pass = 0, fail = 0;
const check = (name, ok, detail = '') => { if (ok) { pass++; console.log('PASS', name); } else { fail++; console.log('FAIL', name, detail); } };
const click = sel => evalJs(`(function(){var e=document.querySelector(${JSON.stringify(sel)}); if(!e) return false; e.click(); return true;})()`);
const type = (sel, v) => evalJs(`(function(){var e=document.querySelector(${JSON.stringify(sel)}); e.value=${JSON.stringify(v)}; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`);
const api = async (path, init = {}) => evalJs(`(async function(){var r=await fetch(ApiClient.getUrl(${JSON.stringify(path)}),{headers:{Authorization:'MediaBrowser Token="'+ApiClient.accessToken()+'"'}}); return JSON.stringify(await r.json());})()`);
const cropperChecks = async () => {
  await evalJs(`(async function(){
    var c=document.createElement('canvas'); c.width=300; c.height=300; var g=c.getContext('2d'); g.fillStyle='#8a5cd0'; g.fillRect(0,0,300,300); g.fillStyle='#fff'; g.font='120px sans-serif'; g.fillText('É',100,190);
    var blob=await new Promise(function(r){c.toBlob(r,'image/png');});
    var dt=new DataTransfer(); dt.items.add(new File([blob],'emile.png',{type:'image/png'}));
    var i=document.querySelector('${P} [data-file]'); i.files=dt.files; i.dispatchEvent(new Event('change',{bubbles:true})); return true;})()`);
  // The cropper opens first: zoom with the slider, drag with real mouse events, then validate
  await until(`!!document.querySelector('${P} .pp-crop-view img') && document.querySelector('${P} .pp-crop-view img').naturalWidth > 0`, 8000);
  check('cropper opens after choosing a file', (await evalJs(`!!document.querySelector('${P} .pp-crop')`)) === true);
  const tf0 = await evalJs(`document.querySelector('${P} .pp-crop-view img').style.transform`);
  await evalJs(`(function(){var r=document.querySelector('${P} .pp-crop input[type=range]'); r.value='2'; r.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
  const tf1 = await evalJs(`document.querySelector('${P} .pp-crop-view img').style.transform`);
  check('cropper: slider zooms (scale grows)', tf1 !== tf0 && /scale\(([\d.]+)\)/.test(tf1) && parseFloat(/scale\(([\d.]+)\)/.exec(tf1)[1]) > parseFloat(/scale\(([\d.]+)\)/.exec(tf0)[1]), tf0 + ' -> ' + tf1);
  const box = JSON.parse(await evalJs(`JSON.stringify(document.querySelector('${P} .pp-crop-view').getBoundingClientRect())`));
  const cx = box.x + box.width / 2, cy = box.y + box.height / 2;
  await send('Input.dispatchMouseEvent', { type: 'mousePressed', x: cx, y: cy, button: 'left', clickCount: 1 });
  await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: cx - 40, y: cy - 30, button: 'left' });
  await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: cx - 40, y: cy - 30, button: 'left', clickCount: 1 });
  const tf2 = await evalJs(`document.querySelector('${P} .pp-crop-view img').style.transform`);
  check('cropper: dragging moves the picture', tf2 !== tf1, tf1 + ' -> ' + tf2);
  // One framing, shown in the two places Jellyfin uses a person's picture: round in the casts, whole on the person's page
  const shapes = async () => JSON.parse(await evalJs(`JSON.stringify(['.pp-crop-view', '.pp-crop-out', '.pp-crop-out.pp-page'].map(function(s){var r=document.querySelector('${P} '+s).getBoundingClientRect(); return Math.round(100*r.height/r.width)/100;}))`));
  const square = await shapes();
  check('cropper: a square picture starts square', square.join() === '1,1,1', square.join());
  await click(`${P} [data-crop-shape="1.5"]`); await wait(200);
  const tall = await shapes();
  check('cropper: « En hauteur » frames 2:3, the circle stays round', tall[0] === 1.5 && tall[1] === 1 && tall[2] === 1.5, tall.join());
  check('cropper: both previews follow the same framing', (await evalJs(`Array.from(document.querySelectorAll('${P} .pp-crop-out img')).every(function(i){return /translate\\(.*scale\\(/.test(i.style.transform);})`)) === true);
  await shot('P3b-cropper-1440');
  await click(`${P} [data-crop-ok]`);
  await wait(1500);
  check('cropper closes after validation', (await evalJs(`!document.querySelector('${P} .pp-crop')`)) === true);
};
const QUICK = process.argv.includes('--quick');   // only the photo cropper (about 20 s) instead of the whole screen
try {
  await send('Page.enable'); await send('Runtime.enable');
  await size(1440, 1000);
  await send('Page.navigate', { url: `${J}/web/#/login` });
  if (await until(`!!document.querySelector('#txtManualName')`)) {
    await evalJs(`(function(){var n=document.querySelector('#txtManualName'); n.value=${JSON.stringify(user)}; n.dispatchEvent(new Event('input',{bubbles:true}));
      var p=document.querySelector('#txtManualPassword'); p.value=${JSON.stringify(password)}; p.dispatchEvent(new Event('input',{bubbles:true}));
      document.querySelector('.manualLoginForm button[type=submit]').click(); return true;})()`);
    if (!(await until(`!location.hash.includes('login')`))) { await shot('login-stuck'); console.log(await evalJs(`location.href + ' | ' + document.body.innerText.slice(0, 200)`)); }
    await wait(1500);
  }
  await evalJs(SEED); await wait(500);
  if (QUICK) {
    await send('Page.navigate', { url: `${J}/web/#/configurationpage?name=CustomMetadataPeople` });
    await until(`!!document.querySelector('${P} .pp-item')`, 30000); await wait(1200);
    await evalJs(`(function(){var b=Array.from(document.querySelectorAll('${P} .pp-item')).find(function(x){return x.textContent.indexOf('Invité')>=0;}); b.click(); return true;})()`); await wait(300);
    await cropperChecks();
    console.log(`\n${pass} PASS, ${fail} FAIL (quick)`);
    await evalJs(RESTORE);
    throw Object.assign(new Error('quick-done'), { quick: true });
  }

  // A people source whose answer is a LIST (search url with the identifier as a parameter): paths with a position, "[0]"
  const fetchPerson = prefix => evalJs(`(async function(){var r=await fetch(ApiClient.getUrl('CustomMetadata/People/Fetch'),{method:'POST',headers:{'Content-Type':'application/json',Authorization:'MediaBrowser Token="'+ApiClient.accessToken()+'"'},body:JSON.stringify({Prefix:${JSON.stringify(prefix)},ExternalId:'p1'})}); return JSON.stringify(await r.json());})()`).then(JSON.parse);
  // Fallback between fields: "a || b" uses the first one that exists and is not null / empty / blank
  const testSource = (mappings, type = 'video') => evalJs(`(async function(){var src={Name:'t',Prefix:'fb',SourceType:'Api',BaseUrl:'http://172.17.0.1:8765',VideoEndpoint:'/fallback/{id}',SourceEndpoint:'/fallback/{id}',SeriesEndpoint:'/fallback/{id}',VideoFieldMappings:${JSON.stringify(mappings)},Enabled:true,SendOriginReferer:false}; var r=await fetch(ApiClient.getUrl('CustomMetadata/TestSource'),{method:'POST',headers:{'Content-Type':'application/json',Authorization:'MediaBrowser Token="'+ApiClient.accessToken()+'"'},body:JSON.stringify({Source:src,ItemType:${JSON.stringify(type)},Id:'x'})}); return JSON.stringify(await r.json());})()`).then(JSON.parse);
  const fb = await testSource({ Title: 'title || name', Overview: 'overview || summary', Tags: 'tags || categories[].label', Genres: 'missing.path || genres_csv' });
  const md = fb.Metadata || {};
  check('fallback: null field -> next one (title || name)', md.Title === 'Nom de repli', JSON.stringify(fb).slice(0, 400));
  check('fallback: empty text -> next one (overview || summary)', md.Overview === 'Résumé de repli', JSON.stringify(md));
  check('fallback: empty list -> next list, with the [] notation', JSON.stringify(md.Tags) === JSON.stringify(['aventure', 'nature']), JSON.stringify(md.Tags));
  check('fallback: missing path -> next one, comma-separated string', JSON.stringify(md.Genres) === JSON.stringify(['docu', 'voyage']), JSON.stringify(md.Genres));
  const first = await testSource({ Title: 'alt || alt2' });
  check('fallback: the first usable alternative wins', (first.Metadata || {}).Title === 'premier', JSON.stringify(first.Metadata));
  const spaced = await testSource({ Title: '  title  ||   alt2 ' });
  check('fallback: spaces around the separator are ignored', (spaced.Metadata || {}).Title === 'second', JSON.stringify(spaced.Metadata));
  const none = await testSource({ Title: 'title || nothing.here' });
  check('fallback: nothing usable -> no value, no error', !(none.Metadata || {}).Title, JSON.stringify(none.Metadata));
  const listPos = await testSource({ Title: 'title || list[0].label' });
  check('fallback combined with a list position', (listPos.Metadata || {}).Title === 'L1', JSON.stringify(listPos.Metadata));
  const plain = await testSource({ Title: 'alt' });
  check('a path without || behaves as before', (plain.Metadata || {}).Title === 'premier', JSON.stringify(plain.Metadata));
  const rootList = await fetchPerson('pl');
  check('list source (root list): name read with [0]', rootList.Name === 'Camille Durand', JSON.stringify(rootList));
  check('list source (root list): photo and bio read too', !!rootList.Photo && !!rootList.Bio, JSON.stringify(rootList));
  const wrapped = await fetchPerson('pw');
  check('list source (list inside an object): name read with results[0]', wrapped.Name === 'Camille Durand', JSON.stringify(wrapped));
  const noPath = await fetchPerson('px');
  check('list source without [0]: a clear hint instead of a silent miss', !noPath.Name && /\[0\]/.test(noPath.Error || ''), JSON.stringify(noPath));
  const plainObject = await fetchPerson('pe');
  check('plain object source unchanged', plainObject.Name === 'Camille Durand', JSON.stringify(plainObject));
  // Photo path completed with another address than the API's
  const prefixed = await fetchPerson('pi');
  check('photo path + image address (prefix): joined with one slash', prefixed.Photo === 'http://172.17.0.1:8765/img/p1.jpg', JSON.stringify(prefixed));
  const templated = await fetchPerson('pt');
  check('photo path + image address ({value} template)', templated.Photo === 'http://172.17.0.1:8765/img/p1.jpg?size=200', JSON.stringify(templated));
  const inList = await fetchPerson('pg');
  check('photo path inside a list of images (and a list answer): first image, completed with the image address', inList.Name === 'Camille Durand' && inList.Photo === 'http://172.17.0.1:8765/img/p1.jpg', JSON.stringify(inList));
  const noBase = await fetchPerson('pn');
  check('photo path without image address: completed with the API address (as before)', noBase.Photo === 'http://172.17.0.1:8765/p1.jpg', JSON.stringify(noBase));
  const plainUrl = await fetchPerson('pe');
  check('photo that is already an address or relative to the API: unchanged', plainUrl.Photo === 'http://172.17.0.1:8765/img/p1.jpg', JSON.stringify(plainUrl));
  await send('Page.navigate', { url: `${J}/web/#/configurationpage?name=CustomMetadataPeople` });
  await until(`!!document.querySelector('${P} .pp-item')`, 30000); await wait(1200);
  check('directory loaded', (await evalJs(`document.querySelectorAll('${P} .pp-item').length`)) === 2);
  check('people source offered', (await evalJs(`document.querySelector('${P} #ppAddSource').value`)) === 'pe');
  await shot('P1-people-1440');

  // Fetch a new person by identifier, then add them
  await type(`${P} #ppAddId`, 'pe-p2'); await click(`${P} #ppFetch`);
  check('fetch: entry found', await until(`!!document.querySelector('${P} [data-found-add]')`, 10000));
  check('fetch: bio decoded', (await evalJs(`document.querySelector('${P} #ppFound').textContent`)).includes('Réalisateur & scénariste'));
  await shot('P2-found-1440');
  await click(`${P} [data-found-add]`); await wait(400);
  check('added to the directory: selected and unsaved', (await evalJs(`document.querySelector('${P} #ppDetail h3').textContent`)) === 'Émile Lefèvre' && (await evalJs(`document.querySelector('${P} #ppDirty').textContent`)).includes('non enregistrées'));

  // Deduplication: p3 has the same name as Camille Durand
  await type(`${P} #ppAddId`, 'p3'); await click(`${P} #ppFetch`);
  await until(`!!document.querySelector('${P} [data-found-merge]')`, 10000);
  check('duplicate by name detected', (await evalJs(`document.querySelector('${P} #ppFound').textContent`)).includes('Même nom que la fiche'));
  await shot('P3-duplicate-1440');
  await click(`${P} [data-found-merge]`); await wait(400);
  check('identifier added to the existing entry', (await evalJs(`document.querySelector('${P} #ppDetail h3').textContent`)) === 'Camille Durand' && (await evalJs(`document.querySelectorAll('${P} .pp-link-row').length`)) === 2);
  check('no new entry created', (await evalJs(`document.querySelectorAll('${P} .pp-item').length`)) === 3);

  // Complete / Overwrite
  await click(`${P} [data-link-fill="1"]`); await until(`!document.querySelector('${P} #ppLinkMsg').hidden`, 8000); await wait(300);
  check('"Compléter": nothing to complete', (await evalJs(`document.querySelector('${P} #ppLinkMsg').textContent`)).includes('Rien à compléter'));

  // Photo uploaded for Émile
  await evalJs(`(function(){var b=Array.from(document.querySelectorAll('${P} .pp-item')).find(function(x){return x.textContent.indexOf('Émile')>=0;}); b.click(); return true;})()`); await wait(300);
  await cropperChecks();
  check('uploaded photo: plugin file', (await evalJs(`document.querySelector('${P} [data-f="Photo"]').disabled`)) === true && (await evalJs(`document.querySelector('${P} #ppDetail .pp-avatar img').complete && document.querySelector('${P} #ppDetail .pp-avatar img').naturalWidth > 0`)) === true);
  await shot('P4-detail-1440');

  // Save and read back from the server
  await click(`${P} #ppSave`); await wait(1200);
  const saved = JSON.parse(await api('CustomMetadata/People'));
  const camille = saved.People.find(p => p.Name === 'Camille Durand');
  const emile = saved.People.find(p => p.Name === 'Émile Lefèvre');
  check('saved: 3 people', saved.People.length === 3, String(saved.People.length));
  check('saved: Camille has two identifiers (pe-p1, pe-p3)', camille && camille.Links.map(l => l.Prefix + '-' + l.ExternalId).sort().join() === 'pe-p1,pe-p3', JSON.stringify(camille && camille.Links));
  check('saved: Émile with uploaded photo', emile && /^local:\/\/img\/people-directory\//.test(emile.Photo), JSON.stringify(emile));
  check('indicator reset', (await evalJs(`document.querySelector('${P} #ppDirty').textContent`)).includes('Enregistré'));
  await wait(4500);
  check('save bar gone once nothing is left to save', (await evalJs(`document.querySelector('${P} #ppSave').offsetParent === null`)) === true);

  // Manual entry (unsaved)
  await click(`${P} #ppAddManual`); await wait(300);
  check('manual entry: name field ready', (await evalJs(`document.activeElement && document.activeElement.id`)) === 'ppName');
  await type(`${P} #ppName`, 'Zoé Martin'); await wait(200);
  await shot('P5-manual-1440');
  await size(1920, 1100); await wait(600);
  await evalJs(`window.scrollTo(0,0); true`); await shot('P7-people-1920');
  const w = await evalJs(`Math.round(document.querySelector('${P} #ppDetail').getBoundingClientRect().width)`);
  check('form: width capped at 1920 px (' + w + ' px)', w <= 981, String(w));
  await size(412, 900, true); await wait(600);
  await evalJs(`window.scrollTo(0,0); true`); await shot('P6-mobile');
  await size(1440, 1000);
  // Casting disabled in the plugin settings: the screen says so
  const setCasting = value => evalJs(`(async function(){var pid='12345678-1234-1234-1234-123456789abc'; var cfg=await ApiClient.getPluginConfiguration(pid); cfg.EnableCasting=${value}; await ApiClient.updatePluginConfiguration(pid, cfg); return true;})()`);
  check('casting on: no warning', (await evalJs(`document.querySelector('${P} #ppCastOff').hidden`)) === true);
  await setCasting(false);
  await send('Page.navigate', { url: `${J}/web/#/configurationpage?name=CustomMetadataPeople` }); await send('Page.reload'); await wait(2500);
  await until(`!!document.querySelector('${P} .pp-item')`, 20000);
  check('casting off: warning shown', (await evalJs(`!document.querySelector('${P} #ppCastOff').hidden`)) === true);
  await shot('P8-casting-off-1440');
  await setCasting(true);
  console.log(`\n${pass} PASS, ${fail} FAIL`);
  await evalJs(RESTORE);
} catch (e) { if (!e.quick) { throw e; } } finally { ws.close(); chrome.kill(); try { fs.rmSync(profile, { recursive: true, force: true, maxRetries: 10, retryDelay: 300 }); } catch {} process.exit(fail ? 1 : 0); }
