// How soon a change shows in the theme's filters (CustomMetadata/Index) and search (CustomMetadata/Discover/Search):
// a person given to a series in Jellyfin's own editor, on the People page (series with and without an identifier), taken
// back, and a file added then removed. Each must be there at the first request made once Jellyfin itself knows it.
// The filters are asked without pause meanwhile: Jellyfin announces a refreshed item before it writes its people, and a
// read made in between must not hide them until the next whole read of the library (10 minutes).
// Usage: node index-fresh-real.mjs <base_url> [films_dir]
//   films_dir: the host folder of the « films » library (…/media/films), for the added and removed file
// About 20 s, no browser. Everything it changes is put back.
import fs from 'node:fs';
import path from 'node:path';

const [J, films] = process.argv.slice(2).filter(a => !a.startsWith('--'));
if (!J) { console.error('usage: node index-fresh-real.mjs <base_url> [films_dir]'); process.exit(2); }
const wait = ms => new Promise(r => setTimeout(r, ms));
const auth = await (await fetch(`${J}/Users/AuthenticateByName`, { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: 'MediaBrowser Client="t", Device="cli", DeviceId="index-fresh", Version="1"' }, body: JSON.stringify({ Username: 'admin', Pw: 'admin' }) })).json();
const U = auth.User.Id, H = { 'Content-Type': 'application/json', Authorization: `MediaBrowser Token="${auth.AccessToken}"` };
async function call(method, url, body) {
  const r = await fetch(J + url, { method, headers: H, body: body && JSON.stringify(body) });
  const text = await r.text();
  if (!r.ok) { throw new Error(`${method} ${url} → ${r.status} ${text.slice(0, 200)}`); }
  return text ? JSON.parse(text) : null;
}
const get = url => call('GET', url);
const ask = body => call('POST', '/CustomMetadata/Index', body);
let passed = 0, failed = 0;
const check = (name, ok, detail = '') => { ok ? passed++ : failed++; console.log(`${ok ? '✅' : '❌'} ${name}${detail === '' ? '' : ' — ' + detail}`); };

const itemHas = async (id, name) => ((await get(`/Items/${id}?userId=${U}&fields=People`)).People || []).some(p => p.Name === name);
const filterHas = async name => (await ask({ Type: 'Series', Facets: ['people'], FacetQuery: name, FacetLimit: 5 })).Facets.people.Values.some(v => v.Value === name && v.Count > 0);
const searchHas = async name => (await get(`/CustomMetadata/Discover/Search?q=${encodeURIComponent(name)}`)).People.some(p => p.Name === name);
const SOON = 700, GIVE_UP = 12000;   // ms: a few requests, far under the former 20 s

// from the moment Jellyfin's own page of the item shows it, how long the filters and the search take
async function follow(label, id, name, wanted) {
  const start = Date.now(), at = {};
  while (Date.now() - start < GIVE_UP && !(at.item && at.filters && at.search)) {
    const [item, filters, search] = await Promise.all([itemHas(id, name), filterHas(name), searchHas(name)]);
    const now = Date.now();
    if (item === wanted) { at.item ??= now; } if (filters === wanted) { at.filters ??= now; } if (search === wanted) { at.search ??= now; }
    await wait(30);
  }
  const late = t => (t ? Math.max(0, t - at.item) + ' ms' : 'never');
  check(label, !!at.item && at.filters - at.item < SOON && at.search - at.item < SOON,
    at.item ? `on the item after ${at.item - start} ms, then filters ${late(at.filters)}, search ${late(at.search)}` : 'never on the item itself');
}

const series = (await get(`/Items?userId=${U}&Recursive=true&IncludeItemTypes=Series&fields=Path`)).Items;
const tagOf = s => (/\{(dm-[^}]+)\}/.exec(s.Path || '') || [])[1]?.toLowerCase();
const tagged = series.find(tagOf), plain = series.find(s => !/\{/.test(s.Path || ''));
if (!tagged || !plain) { console.error('needs the demo series of ui-test.sh and theme-seed.mjs'); process.exit(2); }
const stamp = Date.now().toString(36).slice(-5);
const people = await get('/CustomMetadata/People'), casts = await get('/CustomMetadata/People/EpisodeCast');
const order = async () => (await ask({ Type: 'Episode', Sort: 'serie', Limit: 600 })).Items.map(i => i.Id).join();
const orderBefore = await order();

try {
  // ---------- Jellyfin's own metadata editor ----------
  const inEditor = `Editeur ${stamp}`, before = await get(`/Items/${plain.Id}?userId=${U}`);
  await filterHas(inEditor);
  await call('POST', `/Items/${plain.Id}`, { ...before, People: [...(before.People || []), { Name: inEditor, Type: 'Actor', Role: 'Test' }] });
  await follow('Jellyfin\'s editor: a person added to a series', plain.Id, inEditor, true);
  await call('POST', `/Items/${plain.Id}`, { ...await get(`/Items/${plain.Id}?userId=${U}`), People: before.People || [] });
  await follow('Jellyfin\'s editor: the person taken back', plain.Id, inEditor, false);

  // ---------- the People page: directory, distribution, « Appliquer » ----------
  // one person per case: a name left somewhere by a failed case must not hide the next one
  const persons = ['a', 'b'].map((c, i) => ({ Id: (c + stamp).slice(0, 6), Name: `Annuaire ${c}${stamp}`, Links: [], Backdrops: [], Networks: [], i }));
  await call('PUT', '/CustomMetadata/People', { ...people, People: [...people.People, ...persons.map(({ i, ...p }) => p)] });
  for (const [label, s, key, person] of [['with an identifier', tagged, tagOf(tagged), persons[0]], ['without identifier', plain, `jf-${plain.Id}`, persons[1]]]) {
    const others = (casts.Episodes || []).filter(e => !(e.Type === 'series' && e.Key === key));
    const give = async cast => {
      await call('PUT', '/CustomMetadata/People/EpisodeCast', { ...casts, Episodes: cast.length ? [...others, { Type: 'series', Key: key, Cascade: false, Cast: cast }] : others });
      await call('POST', '/CustomMetadata/People/Apply', { SeriesKeys: [key] });
    };
    await give([{ PersonId: person.Id, Role: 'Test', Type: 'Actor' }]);
    await follow(`People page, series ${label}: a person added`, s.Id, person.Name, true);
    await give([]);
    await follow(`People page, series ${label}: the person taken off`, s.Id, person.Name, false);
  }

  // ---------- an episode read again alone keeps its place among the others ----------
  const episode = (await get(`/Items?userId=${U}&Recursive=true&IncludeItemTypes=Episode&ExcludeLocationTypes=Virtual&Limit=1&SortBy=Random`)).Items[0];
  const whole = await get(`/Items/${episode.Id}?userId=${U}`), tag = `Fraîcheur ${stamp}`;
  await call('POST', `/Items/${episode.Id}`, { ...whole, Tags: [...(whole.Tags || []), tag] });
  const found = await ask({ Filters: { tags: [tag] }, Limit: 5 });
  check('a tag added to an episode filters at the next request', found.Total === 1, `${found.Total} result`);
  check('an episode read again keeps its place in its series', await order() === orderBefore);
  await call('POST', `/Items/${episode.Id}`, { ...await get(`/Items/${episode.Id}?userId=${U}`), Tags: whole.Tags || [] });
  check('the tag taken back is gone at the next request', (await ask({ Filters: { tags: [tag] }, Limit: 5 })).Total === 0);

  // ---------- a file added, then removed ----------
  const model = films && fs.existsSync(films) && fs.readdirSync(films, { recursive: true }).find(f => /\.(mp4|mkv)$/.test(f));
  if (model) {
    const name = `Fraicheur ${stamp}`, folder = path.join(films, `${name} (2020)`);
    const known = async () => (await get(`/Items?userId=${U}&Recursive=true&IncludeItemTypes=Movie&searchTerm=${encodeURIComponent(name)}`)).TotalRecordCount;
    const listed = async () => (await ask({ Type: 'Movie', Sort: 'added', Limit: 600, Details: true })).Details.some(i => i.Name.startsWith(name));
    const until = async (what, want) => { for (let i = 0; i < 300; i++) { if (!!await what() === want) { return true; } await wait(100); } return false; };
    fs.mkdirSync(folder);
    try {
      fs.copyFileSync(path.join(films, model), path.join(folder, `${name} (2020)${path.extname(model)}`));
      await call('POST', '/Library/Refresh');
      check('a new film is listed as soon as Jellyfin has it', await until(known, true) && (await listed() || (await wait(SOON), await listed())));
    } finally { fs.rmSync(folder, { recursive: true, force: true }); }
    await wait(1500);
    await call('POST', '/Library/Refresh');
    check('a removed film leaves the list with Jellyfin\'s', await until(known, false) && (!await listed() || (await wait(SOON), !await listed())));
  } else { console.log('(no films_dir with a video: the added and removed file was not tested)'); }
} finally {
  await call('PUT', '/CustomMetadata/People/EpisodeCast', casts);
  await call('PUT', '/CustomMetadata/People', people);
}
console.log(`\n${passed} PASS, ${failed} FAIL`);
process.exit(failed ? 1 : 0);
