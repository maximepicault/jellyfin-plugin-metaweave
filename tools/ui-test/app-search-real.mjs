// The search of every Jellyfin app (/Items?searchTerm=, /Search/Hints) also finds by tag, genre, person, studio and synopsis
// (Providers/CustomSearchProvider): after the titles, for the kinds, the library and the user of the request, and only while the
// setting « Recherche étendue » is on.
// Usage: node app-search-real.mjs <base_url>
// Needs the demo media of ui-test.sh. A few seconds, no browser. Everything it changes is put back.
const J = process.argv[2];
if (!J) { console.error('usage: node app-search-real.mjs <base_url>'); process.exit(2); }
const PLUGIN = '12345678-1234-1234-1234-123456789abc';
const wait = ms => new Promise(r => setTimeout(r, ms));
const auth = await (await fetch(`${J}/Users/AuthenticateByName`, { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: 'MediaBrowser Client="t", Device="cli", DeviceId="app-search", Version="1"' }, body: JSON.stringify({ Username: 'admin', Pw: 'admin' }) })).json();
const U = auth.User.Id, H = { 'Content-Type': 'application/json', Authorization: `MediaBrowser Token="${auth.AccessToken}"` };
async function call(method, url, body) {
  const r = await fetch(J + url, { method, headers: H, body: body && JSON.stringify(body) });
  const text = await r.text();
  if (!r.ok) { throw new Error(`${method} ${url} → ${r.status} ${text.slice(0, 200)}`); }
  return text ? JSON.parse(text) : null;
}
const get = url => call('GET', url);
let passed = 0, failed = 0;
const check = (name, ok, detail = '') => { ok ? passed++ : failed++; console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${detail === '' ? '' : ' — ' + detail}`); };

// what an app asks when words are typed in its search field
const search = async (term, options = {}) => (await get('/Items?' + new URLSearchParams({ userId: U, Recursive: true, searchTerm: term, Limit: 50, ...options }))).Items;
const names = items => items.map(i => i.Name).join(' | ') || 'nothing';
async function finds(label, term, wanted, options) {
  const items = await search(term, options);
  check(label, items.length === wanted.length && wanted.every(w => items.some(i => i.Id === w.Id)), names(items));
}
const configure = async change => call('POST', `/Plugins/${PLUGIN}/Configuration`, { ...await get(`/Plugins/${PLUGIN}/Configuration`), ...change });
const setting = async on => { await configure({ EnableWideSearch: on }); await wait(300); };

const all = async (type, more = '') => (await get(`/Items?userId=${U}&Recursive=true&IncludeItemTypes=${type}&fields=Path&SortBy=SortName${more}`)).Items;
const plain = i => i.Path && !/\{/.test(i.Path);
const series = (await all('Series')).filter(plain), episodes = (await all('Episode', '&ExcludeLocationTypes=Virtual')).filter(plain);
const episode = episodes.find(e => series.some(s => s.Id === e.SeriesId)), show = episode && series.find(s => s.Id !== episode.SeriesId);
const film = (await all('Movie'))[0], missing = (await all('Episode', '&LocationTypes=Virtual'))[0];
const titled = (await all('Series')).find(s => /^Cuisine du monde/.test(s.Name));
if (!show || !episode || !film || !missing || !titled) { console.error('needs the demo media of ui-test.sh and theme-seed.mjs'); process.exit(2); }
// a tag given to a series in Jellyfin's editor is given to its episodes too, by Jellyfin itself
const own = (await all('Episode', '&ExcludeLocationTypes=Virtual')).filter(e => e.SeriesId === show.Id);
const libraries = await get('/Library/VirtualFolders');
const libraryOf = item => libraries.find(l => l.Locations.some(p => item.Path.startsWith(p + '/'))).ItemId;

const stamp = Date.now().toString(36).slice(-5);
const TAG = `Crépuscule${stamp}`, GENRE = `Épopée${stamp}`, PERSON = `Zarkov${stamp}`, STUDIO = `Brumeux${stamp}`, TOLD = `énigmatique${stamp}`;
const settings = await get(`/Plugins/${PLUGIN}/Configuration`);
const changed = new Map();   // what was edited, as it was
async function edit(item, change) {
  const now = await get(`/Items/${item.Id}?userId=${U}`);
  if (!changed.has(item.Id)) { changed.set(item.Id, now); }
  await call('POST', `/Items/${item.Id}`, { ...now, ...change(now) });
}
const tagged = extra => now => ({ Tags: [...(now.Tags || []), TAG, ...(extra || [])] });
let guest = null;

try {
  await setting(true);
  const usual = names(await search('Cuisine', { IncludeItemTypes: 'Series' }));
  await edit(show, now => ({
    ...tagged(['Cuisine'])(now), Genres: [...(now.Genres || []), GENRE], Studios: [...(now.Studios || []), { Name: `Atelier ${STUDIO}` }],
    People: [...(now.People || []), { Name: `Zoé ${PERSON}`, Type: 'Actor', Role: 'Test' }], Overview: `Un phare ${TOLD} au bout de la jetée.`
  }));
  await edit(film, tagged()); await edit(episode, tagged()); await edit(missing, tagged());
  await wait(1200);

  // ---------- where the words are ----------
  const one = { IncludeItemTypes: 'Series' };
  await finds('a series by its tag', TAG, [show], one);
  await finds('by its genre', GENRE, [show], one);
  await finds('by a person', PERSON, [show], one);
  await finds('by its studio', STUDIO, [show], one);
  await finds('by a word of the synopsis', TOLD, [show], one);
  await finds('without accents, in capitals', TAG.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toUpperCase(), [show], one);
  await finds('by the start of the word', TAG.slice(0, -2), [show], one);
  await finds('several words, each in another field', `${PERSON} ${TOLD} ${GENRE}`, [show], one);
  await finds('every word is needed', `${TAG} introuvable${stamp}`, [], one);
  await finds('a film by its tag', TAG, [film], { IncludeItemTypes: 'Movie' });
  await finds('an episode by its tag, not the missing one that has it too', TAG, [episode, ...own], { IncludeItemTypes: 'Episode' });

  // ---------- the titles first ----------
  const cooking = await search('Cuisine', one);
  check('a title comes before a tag', cooking[0]?.Id === titled.Id && cooking.at(-1).Id === show.Id, names(cooking));
  check('what the title finds has not changed', names(cooking.filter(i => i.Id !== show.Id)) === usual, usual);

  // ---------- only what the request is about ----------
  await finds('several kinds at once', TAG, [show, film, episode, ...own], { IncludeItemTypes: 'Movie,Series,Episode' });
  await finds('no kind given', TAG, [show, film, episode, ...own]);
  await finds('a kind left out', TAG, [show, episode, ...own], { ExcludeItemTypes: 'Movie' });
  await finds('only what plays', TAG, [film, episode, ...own], { MediaTypes: 'Video' });
  await finds('music: nothing added', TAG, [], { MediaTypes: 'Audio' });
  await finds('people: nothing added', TAG, [], { IncludeItemTypes: 'Person' });
  await finds('asked with photos: nothing added', TAG, [], { IncludeItemTypes: 'Photo,Movie' });
  await finds('inside a library', TAG, [film], { ParentId: libraryOf(film) });
  await finds('inside another library', TAG, [show, episode, ...own].filter(i => libraryOf(i) === libraryOf(show)), { ParentId: libraryOf(show) });
  await finds('inside a series', TAG, [episode], { ParentId: episode.SeriesId });
  const hints = (await get('/Search/Hints?' + new URLSearchParams({ userId: U, searchTerm: TAG, Limit: 20 }))).SearchHints;
  check('the quick search of the apps (/Search/Hints)', hints.length === 3 + own.length && [show, film, episode, ...own].every(w => hints.some(i => i.Id === w.Id)), names(hints));

  // ---------- only what the user may see, at this very request ----------
  guest = await call('POST', '/Users/New', { Name: `essai-${stamp}` });
  const allow = async change => call('POST', `/Users/${guest.Id}/Policy`, { ...(await get(`/Users/${guest.Id}`)).Policy, ...change });
  const theirs = { userId: guest.Id };
  await allow({ EnableAllFolders: false, EnabledFolders: [libraryOf(film)] });
  await finds('a user who has one library', TAG, [film], theirs);
  await allow({ EnabledFolders: [] });
  await finds('the library taken back: nothing, at once', TAG, [], theirs);
  await allow({ EnableAllFolders: true, BlockedTags: [TAG] });
  await finds('a tag hidden from the user', TAG, [], theirs);

  // ---------- the setting, and what stays as it was ----------
  const short = { on: names(await search('cu')) };
  await setting(false);
  await finds('setting off: nothing by tag', TAG, []);
  short.off = names(await search('cu'));
  check('two letters: the same with or without', short.on === short.off, short.off);
  await setting(true);
  await finds('setting on again: no restart needed', TAG, [show], one);
} finally {
  for (const [id, before] of changed) {
    const now = await get(`/Items/${id}?userId=${U}`);
    await call('POST', `/Items/${id}`, { ...now, Tags: before.Tags || [], Genres: before.Genres || [], Studios: before.Studios || [], People: before.People || [], Overview: before.Overview || '' });
  }
  if (guest) { await call('DELETE', `/Users/${guest.Id}`); }
  await call('POST', `/Plugins/${PLUGIN}/Configuration`, settings);
}
await wait(1200);
await finds('everything put back: nothing left to find', TAG, []);
const log = (await get('/System/Logs')).filter(l => /^log_/.test(l.Name)).sort((a, b) => b.DateModified.localeCompare(a.DateModified))[0];
const lines = (await (await fetch(`${J}/System/Logs/Log?name=${encodeURIComponent(log.Name)}`, { headers: H })).text()).split('\n').filter(l => /Search provider .* failed/.test(l));
check('no search failed in the server\'s log', lines.length === 0, lines.slice(0, 2).join(' / ').slice(0, 300));

console.log(`\n${passed} PASS, ${failed} FAIL`);
process.exit(failed ? 1 : 0);
