/*
 * Projection theme - home, search, « Dans le même esprit » and the year in review.
 *
 * Served by the Custom Metadata plugin (CustomMetadata/Theme/projection-discover.js) and added to jellyfin-web's page with
 * the theme's other scripts when the plugin's "Améliorations du thème Projection" setting is on. It only acts when the
 * theme's stylesheet is the one that styles it (--pj-discover), and not in the TV layout. It only reads.
 *
 * - Home (#/home): what one was watching in full width, « how long do you have? », then rows. The home sections it has no
 *   equivalent for (live TV, recordings, books, music under way) stay jellyfin-web's, below.
 * - Search (#/search): one field, results by type, each saying why it is there.
 * - An element's page: a row of what shares something telling with it, and what that is.
 * - The year (#/home?view=annee&annee=2026): the caller's own watching, in figures.
 *
 * Its cards are those of the filtered lists (projection-index.js, window.__projectionCards). Labels are French, like the
 * rest of the theme; names and texts of the library are only ever written as text nodes.
 */
(function () {
    'use strict';
    if (window.__projectionDiscover || !window.__projectionCards) { return; }
    window.__projectionDiscover = '1';

    var C = window.__projectionCards, h = C.h, button = C.button, icon = C.icon, nf = C.nf, client = C.client;
    var warn = function (where, error) { try { console.warn('[projection discover] ' + where, error); } catch (e) { /* no console */ } };
    function themed() { var root = document.documentElement; return !root.classList.contains('layout-tv') && getComputedStyle(root).getPropertyValue('--pj-discover').trim() === '1'; }
    function plural(n, one, many) { return nf(n) + ' ' + (n > 1 ? many : one); }
    function bare(id) { return String(id).replace(/-/g, ''); }

    // ---------- where we are ----------
    function route() {
        var q = C.params();
        if (/^#\/home(\.html)?(\?|$)/.test(location.hash) || location.hash === '' || location.hash === '#/') {
            if (q.get('tab') && q.get('tab') !== '0') { return null; }   // favourites
            return q.get('view') === 'annee' ? { kind: 'year', year: Number(q.get('annee')) || new Date().getFullYear() } : { kind: 'home' };
        }
        // a search started from the music or live TV screens stays jellyfin-web's
        if (/^#\/search(\.html)?(\?|$)/.test(location.hash) && ['music', 'livetv', 'books'].indexOf(q.get('collectionType')) < 0) { return { kind: 'search', q: q.get('query') || '' }; }
        return null;
    }
    function hostOf(r, page) {
        if (!r || !page) { return null; }
        return r.kind === 'search' ? (page.id === 'searchPage' ? page : null) : page.classList.contains('homePage') ? page.querySelector('#homeTab') : null;
    }

    // ---------- data ----------
    function ask(path, more) { var c = client(); return c.getJSON(c.getUrl(path, more || {})); }
    function user() { return client().getCurrentUserId(); }
    var ITEM = { Fields: 'Overview,PrimaryImageAspectRatio', EnableImageTypes: 'Primary,Backdrop,Thumb', ImageTypeLimit: 1 };
    function joined(answer) {
        var byId = new Map((answer.Details || []).map(function (it) { return [bare(it.Id), it]; }));
        return (answer.Rows || []).map(function (r) { return Object.assign({ raw: byId.get(bare(r.Id)) }, r); }).filter(function (r) { return r.raw; });
    }
    var kept = new Map();   // the last answers, in memory only: a screen shown again draws at once, then is checked
    function remember(key, value) { kept.delete(key); kept.set(key, value); if (kept.size > 40) { kept.delete(kept.keys().next().value); } }

    // ---------- pieces ----------
    function minutes(ticks) {
        var m = Math.max(1, Math.round(ticks / 6e8));
        return m < 60 ? m + ' min' : Math.floor(m / 60) + ' h' + (m % 60 ? ' ' + String(m % 60).padStart(2, '0') : '');
    }
    function left(raw) {
        var at = (raw.UserData || {}).PlaybackPositionTicks || 0;
        return at && raw.RunTimeTicks > at ? 'Il reste ' + minutes(raw.RunTimeTicks - at) : '';
    }
    function shape(raw) { return C.isWide(raw) ? 'wide' : /^(Audio|MusicAlbum|MusicArtist|Photo|PhotoAlbum|Playlist|AudioBook|LiveTvChannel|TvChannel)$/.test(raw.Type) ? 'square' : 'poster'; }
    function card(raw, why) {
        var node = C.card(raw);
        node.classList.add('pj-dc-' + shape(raw));
        if (why) { node.appendChild(h('div', { 'class': 'pj-dc-why' }, why)); }
        return node;
    }
    // jellyfin-web's own container element: its item actions (play, menu, selection) work inside
    var container = C.container;
    // a row that scrolls sideways, with arrows for a mouse
    function row(title, list) {
        var line = container('pj-dc-line');
        fill(line, list);
        var move = function (side) { return button('pj-dc-arrow', { 'data-move': side, 'aria-label': side < 0 ? 'Vers la gauche' : 'Vers la droite' }, icon(side < 0 ? 'chevron_left' : 'chevron_right')); };
        var arrows = h('div', { 'class': 'pj-dc-arrows' }, [move(-1), move(1)]);
        var section = h('section', { 'class': 'pj-dc-row' }, [h('header', null, [h('h2', null, title), arrows]), line]);
        var fit = function () {
            var room = line.scrollWidth - line.clientWidth;
            arrows.hidden = room < 8;
            arrows.firstChild.disabled = line.scrollLeft < 8;
            arrows.lastChild.disabled = line.scrollLeft > room - 8;
        };
        arrows.addEventListener('click', function (ev) {
            var b = ev.target.closest('[data-move]');
            if (b) { line.scrollBy({ left: Number(b.getAttribute('data-move')) * line.clientWidth * .85, behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' }); }
        });
        line.addEventListener('scroll', fit, { passive: true });
        if (window.ResizeObserver) { new ResizeObserver(fit).observe(line); }
        return section;
    }
    // the cards of a row, each made already or [item, what is written under it]: those that still say the same stay in place
    function fill(line, list) {
        var had = C.cardsById(line);
        C.keepFocus(line, function () {
            C.arrange(line, list.map(function (c) {
                if (c.nodeType) { return c; }
                var old = had.get(c[0].Id), why = old && old.querySelector('.pj-dc-why');
                return old && (why ? why.textContent : '') === (c[1] || '') && C.same(old, c[0]) || card(c[0], c[1]);
            }));
        });
        line.dispatchEvent(new Event('scroll'));   // its arrows
    }
    function termHref(t) { return t.Kind === 'genres' ? '#/list?genreId=' + bare(t.Id) + '&serverId=' + C.serverId() : '#/list?type=tag&tag=' + encodeURIComponent(t.Name) + '&serverId=' + C.serverId(); }
    function tiles(terms, words) {
        return h('div', { 'class': 'pj-ix-tiles pj-dc-tiles' }, terms.map(function (t) {
            var src = C.tiled(t, 480);
            return h('a', { 'class': 'pj-ix-tile', href: termHref(t) }, [src ? h('img', { alt: '', loading: 'lazy', src: src }) : null, h('b', null, marked(t.Name, words)), h('small', { text: (t.Kind === 'genres' ? 'Genre · ' : 'Étiquette · ') + nf(t.Count) })]);
        }));
    }
    function faces(people, persons, words, text) {
        return h('div', { 'class': 'pj-ix-faces pj-dc-faces' }, people.map(function (p) {
            var who = persons[p.Name], inside = [C.face(p.Name, who, 200), h('b', null, marked(p.Name, words)), h('small', { text: text(p) })];
            return who ? h('a', { 'class': 'pj-ix-facechoice', href: C.detailsHref(bare(who.Id)) }, inside) : h('div', { 'class': 'pj-ix-facechoice' }, inside);
        }));
    }
    // the words searched for, marked in a text
    function marked(text, words) {
        text = String(text || '');
        var flat = Array.from(text).map(function (c) { var p = c === '’' ? "'" : C.plain(c); return p.length === c.length ? p : c; }).join(''), cuts = [];
        (words || []).forEach(function (w) { var at = flat.indexOf(w); if (at >= 0) { cuts.push([at, at + w.length]); } });
        cuts.sort(function (a, b) { return a[0] - b[0]; });
        var out = [], from = 0;
        cuts.forEach(function (c) {
            if (c[0] < from) { return; }
            if (c[0] > from) { out.push(text.slice(from, c[0])); }
            out.push(h('mark', { text: text.slice(c[0], c[1]) }));
            from = c[1];
        });
        if (from < text.length) { out.push(text.slice(from)); }
        return out;
    }

    // ---------- a screen ----------
    var memory = new Map();   // history entry → what "back" needs (scroll, chosen time, chosen type)
    function visit() { return ((history.state && history.state.key) || '') + '|' + location.hash; }
    function build(host, r) {
        if (host.__pjDc) { drop(host); }
        var root = h('div', { 'class': 'pj-ix pj-dc pj-dc-' + r.kind });
        var s = { kind: r.kind, route: r, hash: location.hash, host: host, root: root, run: 0, visit: visit() };
        s.back = memory.get(s.visit) || {};
        s.arriving = !memory.has(s.visit);
        host.__pjDc = s;
        host.classList.add('pj-dc-on');
        host.appendChild(root);
        // a tag on a card opens its list; the rest are links or jellyfin-web's own actions
        root.addEventListener('click', function (ev) {
            var tag = ev.target.closest('.pj-ix-tag');
            if (tag) { ev.preventDefault(); ev.stopPropagation(); location.hash = termHref({ Kind: 'tags', Name: tag.getAttribute('data-v') }); }
        }, true);
        ({ home: home, search: search, year: year })[r.kind](s);
        return s;
    }
    // what "back" finds again, kept as it changes
    function keep(s) { if (s.hash === location.hash && !C.dialogOpen()) { memory.set(visit(), { top: window.scrollY, budget: s.budget, type: s.type }); } }
    function drop(host) {
        var s = host.__pjDc;
        if (!s) { return; }
        s.run++;
        C.endSelection(s.root);
        s.root.remove();
        host.classList.remove('pj-dc-on');
        host.__pjDc = null;
    }
    function alive(s) { return s.host.__pjDc === s; }
    // jellyfin-web's page comes back when a screen could not be made
    var refused = new Set();
    function failed(s, e) {
        warn(s.kind, e);
        if (!alive(s)) { return; }
        refused.add(s.hash);
        drop(s.host);
        // with the sections of its home that ours had replaced: hidden, they left an empty page
        DEFAULTS.forEach(function (_, i) { s.host.classList.remove('pj-dc-hide-' + i, 'pj-dc-libs-' + i); });
        veil();
    }

    // ---------- home ----------
    // jellyfin-web's sections (display preferences) that have no equivalent here stay, under ours
    var DEFAULTS = ['smalllibrarytiles', 'resume', 'resumeaudio', 'resumebook', 'livetv', 'nextup', 'latestmedia', 'none', 'none', 'none'];
    var REPLACED = ['smalllibrarytiles', 'librarybuttons', 'resume', 'nextup', 'latestmedia', 'none', 'folders'];
    function sections(s) {
        var c = client();
        return c.getDisplayPreferences('usersettings', user(), 'emby').then(function (p) {
            if (!alive(s)) { return; }
            var prefs = p.CustomPrefs || {};
            DEFAULTS.forEach(function (standard, i) {
                var kind = prefs['homesection' + i] || standard;
                s.host.classList.toggle('pj-dc-hide-' + i, REPLACED.indexOf(kind) >= 0);
                // the libraries are in the app bar, except on a narrow screen
                s.host.classList.toggle('pj-dc-libs-' + i, kind === 'smalllibrarytiles' || kind === 'librarybuttons');
            });
        });
    }
    function latest() {
        var c = client();
        return Promise.all([ask('UserViews', { userId: user() }), c.getCurrentUser()]).then(function (both) {
            var out = ((both[1].Configuration || {}).LatestItemsExcludes || []).map(bare);
            var views = (both[0].Items || []).filter(function (v) { return out.indexOf(bare(v.Id)) < 0 && ['livetv', 'boxsets', 'playlists', 'folders'].indexOf(v.CollectionType) < 0; });
            return Promise.all(views.map(function (v) {
                var video = v.CollectionType === 'tvshows';
                return ask('Items/Latest', Object.assign({ userId: user(), parentId: v.Id, limit: video ? 60 : 16, groupItems: !video }, ITEM)).then(function (items) {
                    // one series added whole must not fill the row
                    var per = {};
                    return { id: v.Id, name: v.Name, items: items.filter(function (it) { var k = it.SeriesId; if (!k) { return true; } per[k] = (per[k] || 0) + 1; return per[k] <= 3; }).slice(0, 16) };
                }).catch(function () { return { id: v.Id, name: v.Name, items: [] }; });
            }));
        }).then(function (rows) { return rows.filter(function (r) { return r.items.length; }); });
    }
    function home(s) {
        s.heroBox = s.root.appendChild(h('div', { 'class': 'pj-dc-herobox' }));
        s.timeBox = s.root.appendChild(h('div', { 'class': 'pj-dc-time' }));
        s.rowsBox = s.root.appendChild(h('div', { 'class': 'pj-dc-rows' }));
        s.budget = s.back.budget || 0;
        timeBar(s);
        sections(s).catch(function (e) { warn('sections', e); });
        var had = kept.get(user() + ' home');
        if (had) { drawHome(s, had); if (s.back.top) { window.scrollTo(0, s.back.top); } }
        s.refresh = function () {
            var run = ++s.run;
            return Promise.all([
                ask('UserItems/Resume', Object.assign({ userId: user(), mediaTypes: 'Video', limit: 13 }, ITEM)),
                ask('Shows/NextUp', Object.assign({ userId: user(), limit: 16, enableResumable: false }, ITEM)),
                latest()
            ]).then(function (all) {
                if (!alive(s) || run !== s.run) { return; }
                if (C.selecting()) { s.stale = true; return; }   // the cards being chosen stay: asked again afterwards
                var data = { resume: all[0].Items || [], next: all[1].Items || [], latest: all[2] };
                // compared with what is on screen now: a card marked in the meantime already shows it
                if (!s.data || JSON.stringify(s.data) !== JSON.stringify(data)) { drawHome(s, data); }
                remember(user() + ' home', data);
            }).catch(function (e) {
                if (!alive(s) || run !== s.run) { return; }   // a later one tells
                if (s.data) { warn('home refresh', e); } else { failed(s, e); }
            });
        };
        s.refresh();
        // the menu leads to the year; a layout without that menu keeps a link here
        if (!document.querySelector('.MuiAppBar-root')) {
            s.root.appendChild(h('a', { 'class': 'pj-dc-band', href: yearHref(new Date().getFullYear()) }, [h('b', { text: 'Mon année' }), icon('arrow_forward')]));
        }
    }
    // drawn again, only what changed is: the page does not jump, a row stays where it was moved to
    function drawHome(s, data) {
        s.data = data;
        var first = data.resume[0] || data.next[0] || (data.latest[0] || { items: [] }).items[0], started = data.resume[0] === first;
        var said = JSON.stringify([first, started]);
        if (s.said !== said) {
            s.said = said;
            s.heroBox.replaceChildren(first ? hero(first, started) : h('p', { 'class': 'pj-ix-empty', text: 'Rien à regarder pour l’instant : ajoutez des vidéos à une médiathèque.' }));
        }
        var lines = [], had = s.lines || new Map(), others = function (list) { return list.filter(function (it) { return !first || it.Id !== first.Id; }); };
        lines.push(['resume', 'Reprendre aussi', others(data.resume).map(function (it) { return [it, left(it)]; })]);
        lines.push(['next', 'À suivre', others(data.next).map(function (it) { return [it]; })]);
        data.latest.forEach(function (l) { lines.push([l.id, data.latest.length > 1 ? 'Ajouté récemment · ' + l.name : 'Ajouté récemment', l.items.map(function (it) { return [it]; })]); });
        s.lines = new Map();
        lines.forEach(function (l) {
            var key = l[0] + ' ' + l[1], section = had.get(key);
            if (!l[2].length) { return; }
            if (section) { fill(section.querySelector('.pj-dc-line'), l[2]); } else { section = row(l[1], l[2]); }
            s.lines.set(key, section);
        });
        // the last card of a row takes the row with it
        C.keepFocus(s.rowsBox, function () { C.arrange(s.rowsBox, Array.from(s.lines.values())); });
    }
    function hero(it, started) {
        var box = container('pj-dc-hero');
        [['data-id', it.Id], ['data-type', it.Type], ['data-serverid', it.ServerId || C.serverId()], ['data-mediatype', it.MediaType || ''], ['data-isfolder', String(!!it.IsFolder)], ['data-positionticks', String((it.UserData || {}).PlaybackPositionTicks || 0)]].forEach(function (a) { box.setAttribute(a[0], a[1]); });
        var picture = box.appendChild(h('div', { 'class': 'pj-dc-heropic', 'aria-hidden': 'true' }));
        // the episode's own picture says more than its series', as long as it is large enough not to blur
        var tries = [], tags = it.ImageTags || {}, width = Math.min(1920, Math.round(window.innerWidth * (window.devicePixelRatio || 1)));
        if (C.isWide(it) && tags.Primary) { tries.push([it.Id, 'Primary', tags.Primary, Math.min(1000, window.innerWidth * .65)]); }
        if ((it.BackdropImageTags || []).length) { tries.push([it.Id, 'Backdrop', it.BackdropImageTags[0], 0]); }
        if ((it.ParentBackdropImageTags || []).length) { tries.push([it.ParentBackdropItemId, 'Backdrop', it.ParentBackdropImageTags[0], 0]); }
        if (C.isWide(it) && tags.Primary) { tries.push([it.Id, 'Primary', tags.Primary, 0]); }
        (function next(k) {
            var t = tries[k];
            if (!t) { box.classList.add('pj-dc-nopic'); return; }
            var img = new Image();
            img.alt = '';
            img.onload = function () { if (img.naturalWidth < t[3] || img.naturalWidth / img.naturalHeight < 1.25) { next(k + 1); } else { picture.replaceChildren(img); } };
            img.onerror = function () { next(k + 1); };
            img.src = C.image(t[0], t[1], t[2], width);
        })(0);
        var ud = it.UserData || {}, over = [it.SeriesName, it.Type === 'Episode' ? C.episodeNumber(it) : it.ProductionYear].filter(Boolean).join(' · ');
        box.appendChild(h('div', { 'class': 'pj-dc-herotext' }, [
            over ? h('p', { 'class': 'pj-dc-eyebrow', text: over }) : null,
            h('h1', null, h('a', { href: C.detailsHref(it.Id), text: it.Name })),
            it.Overview ? h('p', { 'class': 'pj-dc-overview', text: it.Overview.replace(/<[^>]*>/g, ' ') }) : null,
            ud.PlayedPercentage && !ud.Played ? h('div', { 'class': 'pj-dc-track' }, h('i', { style: 'width:' + Math.round(ud.PlayedPercentage) + '%' })) : null,
            h('div', { 'class': 'pj-dc-act' }, [
                button('itemAction pj-ix-btn pj-ix-go', { 'data-action': 'resume' }, [icon('play_arrow'), started ? 'Reprendre' : 'Lire']),
                h('a', { 'class': 'pj-ix-btn', href: C.detailsHref(it.Id), text: 'Voir la fiche' }),
                h('span', { text: left(it) || (it.RunTimeTicks ? C.runtime(it.RunTimeTicks) : '') })])]));
        return box;
    }
    // --- how long do you have?
    function timeBar(s) {
        s.timeBar = s.timeBox.appendChild(h('div', { 'class': 'pj-dc-budget', role: 'group', 'aria-label': 'Combien de temps avez-vous ?' }, [h('span', { text: 'J’ai' })].concat([[15, '15 minutes'], [30, '30 minutes'], [60, '1 heure'], [120, '2 heures']].map(function (o) {
            return button('pj-dc-pill', { 'data-min': o[0], 'aria-pressed': String(s.budget === o[0]) }, o[1]);
        }))));
        s.timeRow = s.timeBox.appendChild(h('div', { 'aria-live': 'polite' }));
        s.timeBar.addEventListener('click', function (ev) {
            var b = ev.target.closest('[data-min]');
            if (!b) { return; }
            var m = Number(b.getAttribute('data-min'));
            s.budget = s.budget === m ? 0 : m;
            Array.prototype.forEach.call(s.timeBar.querySelectorAll('[data-min]'), function (n) { n.setAttribute('aria-pressed', String(Number(n.getAttribute('data-min')) === s.budget)); });
            keep(s);
            fitting(s);
        });
        if (s.budget) { fitting(s); }
    }
    // also asked again for the time on screen (`fitted`), once something was watched: what was leaves the row, the rest stays
    function fitting(s) {
        var wanted = s.budget, run = s.timed = (s.timed || 0) + 1;
        if (!wanted) { s.fitted = 0; C.endSelection(s.timeRow); s.timeRow.replaceChildren(); return; }
        ask('CustomMetadata/Discover/Time', { minutes: wanted }).then(function (a) {
            if (!alive(s) || run !== s.timed) { return; }
            var again = s.fitted === wanted;
            if (again && C.selecting()) { s.stale = true; return; }
            s.fitted = wanted;
            var span = wanted < 60 ? wanted + ' minutes' : wanted === 60 ? 'une heure' : wanted / 60 + ' heures';
            var list = joined(a).map(function (r) { return [r.raw, left(r.raw) || minutes(r.LeftTicks)]; });
            var title = plural(a.Total, 'vidéo tient', 'vidéos tiennent') + ' en ' + span, line = again && list.length && s.timeRow.querySelector('.pj-dc-line');
            if (line) { s.timeRow.querySelector('h2').textContent = title; fill(line, list); return; }
            C.endSelection(s.host);   // in whatever row it was: these cards would have no box
            C.keepFocus(s.timeRow, function () { s.timeRow.replaceChildren(list.length ? row(title, list) : h('p', { 'class': 'pj-dc-none', text: 'Rien d’assez court parmi ce que vous n’avez pas vu.' })); });
        }).catch(function (e) {
            warn('time', e);
            if (run !== s.timed || s.fitted === wanted) { return; }
            s.fitted = 0;
            C.endSelection(s.timeRow);
            s.timeRow.replaceChildren(h('p', { 'class': 'pj-dc-none', text: 'La recherche n’a pas abouti. Réessayez.' }));
        });
    }

    // ---------- search ----------
    var KINDS = [['Episode', 'Épisodes'], ['Series', 'Séries'], ['Movie', 'Films'], ['Season', 'Saisons'], ['Video', 'Vidéos']];
    // what the plugin's index does not hold, asked from Jellyfin by name
    var OTHERS = 'BoxSet,Playlist,MusicArtist,MusicAlbum,Audio,Book,AudioBook,PhotoAlbum,Photo,LiveTvChannel';
    function split(q) { return C.plain(q).replace(/’/g, "'").split(/\s+/).filter(Boolean).slice(0, 8); }
    function search(s) {
        s.q = s.route.q; s.type = s.back.type || '';
        s.field = h('input', { type: 'search', 'class': 'pj-dc-field', placeholder: 'Chercher un titre, une personne, un sujet…', 'aria-label': 'Rechercher', autocomplete: 'off', spellcheck: 'false', enterkeyhint: 'search' });
        s.field.value = s.q;
        s.count = h('p', { 'class': 'pj-dc-count', role: 'status' });
        s.types = h('div', { 'class': 'pj-dc-types', role: 'group', 'aria-label': 'Type de résultat' });
        s.out = h('div', { 'class': 'pj-dc-results' });
        s.root.appendChild(h('header', { 'class': 'pj-dc-searchhead' }, [s.field, s.types, s.count]));
        s.root.appendChild(s.out);
        var timer = null;
        s.field.addEventListener('input', function () {
            clearTimeout(timer);
            timer = setTimeout(function () {
                if (!alive(s) || s.field.value.trim() === s.q.trim()) { return; }
                s.q = s.field.value; s.type = '';
                // the address follows without a new history entry, so that "back" and a reload find the search again
                history.replaceState(history.state, '', '#/search' + (s.q.trim() ? '?query=' + encodeURIComponent(s.q.trim()) : ''));
                s.hash = location.hash; s.visit = visit();
                find(s);
            }, 220);
        });
        // a finger's keyboard closes on « search »; the arrow goes down to the results
        s.field.addEventListener('keydown', function (ev) {
            if (ev.key === 'Enter') { s.field.blur(); }
            if (ev.key === 'ArrowDown') { var first = s.out.querySelector('a, button'); if (first) { ev.preventDefault(); first.focus(); } }
        });
        s.types.addEventListener('click', function (ev) {
            var b = ev.target.closest('[data-type]');
            if (b) { s.type = b.getAttribute('data-type'); keep(s); find(s); }
        });
        s.out.addEventListener('click', function (ev) {
            var b = ev.target.closest('[data-all]');
            if (b) { s.type = b.getAttribute('data-all'); window.scrollTo(0, 0); keep(s); find(s); }
        });
        find(s, true);
        if (!s.q || matchMedia('(hover: hover)').matches) { s.field.focus({ preventScroll: true }); }
    }
    function find(s, arriving) {
        var run = ++s.run, q = s.q.trim(), type = s.type, c = client(), key = [user(), 'search', q, type].join(' ');
        var words = split(q), draw = function (data) { C.endSelection(s.out); if (words.length) { results(s, data, words); } else { nothing(s, data); } };
        var had = kept.get(key);
        if (had) { draw(had); if (arriving && s.back.top) { window.scrollTo(0, s.back.top); } }
        s.root.classList.add('pj-dc-busy');
        var narrowed = KINDS.some(function (k) { return k[0] === type; });
        var asked = !words.length ? ask('CustomMetadata/Discover/Terms')
            : Promise.all([ask('CustomMetadata/Discover/Search', { q: q, type: narrowed ? type : '', limit: type ? 120 : 12 }),
                ask('Items', { userId: c.getCurrentUserId(), searchTerm: q, recursive: true, includeItemTypes: OTHERS, limit: 60 }).catch(function () { return { Items: [] }; })]);
        return asked.then(function (data) {
            if (!alive(s) || run !== s.run) { return; }
            s.root.classList.remove('pj-dc-busy');
            remember(key, data);
            if (!had || JSON.stringify(had) !== JSON.stringify(data)) { draw(data); }
        }).catch(function (e) {
            if (run !== s.run || !alive(s)) { return; }
            s.root.classList.remove('pj-dc-busy');
            warn('search', e);
            if (arriving && !had) { failed(s, e); } else { s.count.textContent = 'La recherche n’a pas abouti. Réessayez.'; }
        });
    }
    function nothing(s, terms) {
        s.types.replaceChildren(); s.count.textContent = '';
        s.out.replaceChildren(terms.length ? h('section', { 'class': 'pj-dc-block' }, [h('h2', { text: 'Parcourir' }), tiles(terms)]) : h('p', { 'class': 'pj-ix-empty', text: 'La médiathèque est vide.' }));
    }
    var REASONS = { people: 'Avec ', tags: 'Étiquette : ', genres: 'Genre : ', studios: 'Studio : ', season: 'Saison : ', overview: '' };
    function results(s, data, words) {
        var a = data[0], others = data[1].Items || [], blocks = [], total = 0;
        var count = {}, only = s.type;
        KINDS.forEach(function (k) { count[k[0]] = (a.Types[k[0]] || {}).Total || 0; });
        count.people = a.PeopleTotal; count.terms = a.Terms.length; count.others = others.length;
        var names = KINDS.concat([['people', 'Personnes'], ['terms', 'Genres et étiquettes'], ['others', 'Autres']]);
        names.forEach(function (k) { total += count[k[0]]; });
        if (only && !count[only]) { s.type = only = ''; }
        s.types.replaceChildren.apply(s.types, total ? [['', 'Tout']].concat(names).filter(function (k) { return !k[0] || count[k[0]]; }).map(function (k) {
            return button('pj-dc-pill', { 'data-type': k[0], 'aria-pressed': String(only === k[0]) }, [k[1], h('small', { text: nf(k[0] ? count[k[0]] : total) })]);
        }) : []);
        s.count.textContent = total ? plural(total, 'résultat', 'résultats') : '';
        var block = function (kind, title, content, shown) {
            if (only && only !== kind) { return; }
            blocks.push(h('section', { 'class': 'pj-dc-block' }, [h('header', null, [h('h2', { text: title }), !only && count[kind] > shown ? button('pj-dc-all', { 'data-all': kind, text: 'Voir les ' + nf(count[kind]) }) : null]), content]));
        };
        // people and words first: a person's or a subject's page says more than a list of episodes
        if (count.people) { var p = only ? a.People : a.People.slice(0, 8); block('people', 'Personnes', faces(p, a.Persons, words, function (x) { return plural(x.Count, 'vidéo', 'vidéos'); }), p.length); }
        if (count.terms) { var t = only ? a.Terms : a.Terms.slice(0, 8); block('terms', 'Genres et étiquettes', tiles(t, words), t.length); }
        var byId = new Map((a.Details || []).map(function (it) { return [bare(it.Id), it]; }));
        KINDS.forEach(function (k) {
            var rows = ((a.Types[k[0]] || {}).Rows || []).filter(function (r) { return byId.has(bare(r.Id)); });
            if (!rows.length) { return; }
            var grid = container('pj-ix-grid ' + (k[0] === 'Episode' || k[0] === 'Video' ? 'pj-ix-wide' : 'pj-ix-posters'));
            rows.forEach(function (r) { grid.appendChild(found(byId.get(bare(r.Id)), r.Reasons, words)); });
            block(k[0], k[1], grid, rows.length);
        });
        if (others.length) {
            var more = container('pj-ix-grid pj-ix-posters pj-dc-squares');
            others.slice(0, only ? 60 : 12).forEach(function (it) { more.appendChild(found(it, [], words)); });
            block('others', 'Autres', more, 12);
        }
        if (!blocks.length) { blocks.push(h('p', { 'class': 'pj-ix-empty', text: 'Rien pour « ' + s.q.trim() + ' ». Essayez un mot plus court, ou le nom d’une personne.' })); }
        s.out.replaceChildren.apply(s.out, blocks);
    }
    function found(raw, reasons, words) {
        // the title and the series are on the card already: marked there, not repeated
        var say = reasons.filter(function (r) { return REASONS[r.Kind] !== undefined; }), why = [];
        say.slice(0, 2).forEach(function (r, i) { if (i) { why.push(' · '); } why.push(REASONS[r.Kind]); why.push.apply(why, marked(r.Text, words)); });
        var node = card(raw, why.length ? why : null);
        [['.pj-ix-name', 'name'], ['.pj-ix-sub', 'series']].forEach(function (x) {
            var box = node.querySelector(x[0]);
            if (box && (x[1] === 'name' || reasons.some(function (r) { return r.Kind === x[1]; }))) { box.replaceChildren.apply(box, marked(box.textContent, words)); }
        });
        return node;
    }

    // ---------- in the same spirit ----------
    var SPIRIT = ['Episode', 'Movie', 'Video', 'Series'];
    function spirit(page) {
        var id = C.params().get('id');
        if (!/^#\/details/.test(location.hash) || !id || !page.classList.contains('itemDetailPage') || page.__pjSpirit === id) { return; }
        if (C.selecting()) { return; }   // its cards would have no box: asked once the selection ends
        var spot = page.querySelector('#similarCollapsible');
        if (!spot) { return; }
        page.__pjSpirit = id;
        // a page shown again keeps its row while it is asked for: the page stays where it was scrolled to
        var had = page.querySelector('.pj-dc-spirit');
        if (had && had.getAttribute('data-for') !== id) { clearSpirit(page); had = null; }
        var show = function (a) {
            var rows = joined(a).map(function (r) { return [r.raw, 'En commun : ' + r.Reasons.map(function (x) { return x.Text; }).join(', ')]; });
            if (page.__pjSpirit !== id) { return; }
            if (C.selecting()) { page.__pjSpirit = null; return; }
            if (!rows.length || SPIRIT.indexOf(rows[0][0].Type) < 0) { clearSpirit(page); return; }
            if (had && had.isConnected) { fill(had.querySelector('.pj-dc-line'), rows); return; }
            clearSpirit(page);
            var section = row('Dans le même esprit', rows);
            section.classList.add('pj-dc-spirit', 'pj-ix');
            section.setAttribute('data-for', id);
            section.addEventListener('click', function (ev) {
                var tag = ev.target.closest('.pj-ix-tag');
                if (tag) { ev.preventDefault(); ev.stopPropagation(); location.hash = termHref({ Kind: 'tags', Name: tag.getAttribute('data-v') }); }
            }, true);
            spot.parentNode.insertBefore(section, spot);
            page.classList.add('pj-dc-spirited');   // jellyfin-web's own list of similar items, without reasons, gives way
        };
        ask('CustomMetadata/Discover/Similar', { id: id }).then(show).catch(function (e) {
            // an item the index does not hold (music, a person, a season...): nothing to show
            if (e && e.status !== 404 && e.status !== 400) { warn('similar', e); }
        });
    }
    function clearSpirit(page) {
        page.classList.remove('pj-dc-spirited');
        Array.prototype.forEach.call(page.querySelectorAll('.pj-dc-spirit'), function (n) { n.remove(); });
    }

    // ---------- the year ----------
    var MONTHS = ['janvier', 'février', 'mars', 'avril', 'mai', 'juin', 'juillet', 'août', 'septembre', 'octobre', 'novembre', 'décembre'];
    var DAYS = ['lundi', 'mardi', 'mercredi', 'jeudi', 'vendredi', 'samedi', 'dimanche'];
    function zone() { try { return Intl.DateTimeFormat().resolvedOptions().timeZone || ''; } catch (e) { return ''; } }
    function yearHref(y) { return '#/home?view=annee&annee=' + y; }
    // whole hours above one, minutes below
    function hours(ticks) { var n = ticks / 3.6e10; return n >= 1 ? nf(n < 10 ? Math.round(n * 10) / 10 : Math.round(n)) + ' h' : Math.round(ticks / 6e8) + ' min'; }
    function year(s) {
        var y = s.route.year, key = user() + ' year ' + y, had = kept.get(key);
        if (had) { drawYear(s, had); if (s.back.top) { window.scrollTo(0, s.back.top); } } else { s.root.appendChild(h('p', { 'class': 'pj-ix-empty', text: 'Chargement…' })); window.scrollTo(0, 0); }
        ask('CustomMetadata/Discover/Year', { year: y, zone: zone() }).then(function (a) {
            remember(key, a);
            if (alive(s) && JSON.stringify(a) !== JSON.stringify(had)) { drawYear(s, a); }
        }).catch(function (e) { if (!had) { failed(s, e); } });
    }
    // "le dimanche soir": the busiest weekday, and the busiest part of the day over it
    function habit(cells) {
        var perDay = DAYS.map(function (_, d) { return cells.slice(d * 24, d * 24 + 24).reduce(function (n, v) { return n + v; }, 0); });
        var total = perDay.reduce(function (n, v) { return n + v; }, 0), day = perDay.indexOf(Math.max.apply(null, perDay));
        // no habit to name in a handful of videos, or when every day is alike
        if (total < 10 || perDay[day] < total / 5) { return ''; }
        var parts = [['matin', 5, 12], ['après-midi', 12, 18], ['soir', 18, 24], ['nuit', 0, 5]].map(function (p) { return [p[0], cells.slice(day * 24 + p[1], day * 24 + p[2]).reduce(function (n, v) { return n + v; }, 0)]; });
        parts.sort(function (a, b) { return b[1] - a[1]; });
        return 'Surtout le ' + DAYS[day] + (parts[0][0] === 'nuit' ? ', la nuit' : ' ' + parts[0][0]) + '.';
    }
    function drawYear(s, a) {
        var y = a.Stats, byId = new Map((a.Details || []).map(function (it) { return [bare(it.Id), it]; })), now = new Date().getFullYear();
        var older = y.Years.filter(function (n) { return n < y.Year; })[0], newer = y.Years.concat(now).filter(function (n) { return n > y.Year; }).sort()[0];
        var nav = h('nav', { 'class': 'pj-dc-years', 'aria-label': 'Année' }, [
            older ? h('a', { 'class': 'pj-dc-pill', href: yearHref(older), text: '← ' + older }) : null, h('b', { text: String(y.Year) }), newer ? h('a', { 'class': 'pj-dc-pill', href: yearHref(newer), text: newer + ' →' }) : null]);
        if (!y.Items) { s.root.replaceChildren(nav, h('p', { 'class': 'pj-ix-empty', text: 'Rien de regardé en ' + y.Year + '.' })); return; }
        var what = [y.Episodes ? plural(y.Episodes, 'épisode', 'épisodes') + (y.Series > 1 ? ' de ' + nf(y.Series) + ' séries' : '') : null, y.Movies ? plural(y.Movies, 'film', 'films') : null].filter(Boolean).join(' et ') || plural(y.Items, 'vidéo', 'vidéos');
        var change = y.PreviousTicks ? Math.round(100 * (y.Ticks - y.PreviousTicks) / y.PreviousTicks) : null;
        var wall = wallOf(y, byId);
        if (wall) { nav.appendChild(motion(wall)); }
        var out = [h('div', { 'class': 'pj-dc-walled' + (wall ? '' : ' pj-dc-nowall') }, [wall, nav, h('header', { 'class': 'pj-dc-yearhead' }, [
            h('h1', { 'aria-label': hours(y.Ticks) }, [h('span', { 'class': 'pj-dc-big', text: hours(y.Ticks) })]),
            h('p', { text: 'C’est ce que vous avez regardé en ' + y.Year + '\u00a0: ' + what + '. ' + habit(y.Hours) }),
            change !== null && Math.abs(change) < 1000 ? h('p', { 'class': 'pj-dc-dim', text: change === 0 ? 'Autant qu’en ' + (y.Year - 1) + '.' : Math.abs(change) + ' % de ' + (change > 0 ? 'plus' : 'moins') + ' qu’en ' + (y.Year - 1) + ' (' + hours(y.PreviousTicks) + ').' }) : null])])];

        var best = y.BestDay ? new Date(y.BestDay + 'T12:00:00').toLocaleDateString('fr-FR', { day: 'numeric', month: 'long' }).replace(/^1 /, '1er ') : '';
        out.push(h('dl', { 'class': 'pj-dc-figures' }, [
            [nf(y.ActiveDays), y.ActiveDays > 1 ? 'jours avec au moins une vidéo' : 'jour avec au moins une vidéo'],
            [plural(y.LongestStreak, 'jour', 'jours'), 'la plus longue série de jours d’affilée'],
            [hours(y.BestDayTicks), 'le ' + best + ', votre plus grosse journée'],
            [minutes(y.Ticks / y.Items), 'durée moyenne d’une vidéo'],
            [nf(y.Finished.length), y.Finished.length > 1 ? 'séries terminées' : 'série terminée']
        ].map(function (f) { return h('div', null, [h('dt', { text: f[1] }), h('dd', { text: f[0] })]); })));

        var line = function (title, list, say, poster, cls) {
            var cards = list.filter(function (x) { return x && x.Id; }).map(function (x) { return byId.has(bare(x.Id)) ? card(byId.get(bare(x.Id)), say(x)) : goneCard(x, say(x), poster); });
            if (cards.length) { out.push(row(title, cards)); if (cls) { out[out.length - 1].classList.add(cls); } }
        };
        out.push(part('Mois par mois', h('div', null, [monthChart(y, byId), h('p', { 'class': 'pj-dc-dim pj-dc-note', text: 'Chaque barre porte l’image de ce que vous avez le plus regardé ce mois-là.' })]), 'pj-dc-full'));
        line('Vos séries', y.TopSeries, function (x) { return hours(x.Ticks) + ' · ' + plural(x.Count, 'épisode', 'épisodes'); }, true, 'pj-dc-podium');
        if (y.Genres.length) { out.push(part('Vos genres', genreWall(y.Genres, a.Genres || [], byId), 'pj-dc-full')); }
        out.push(h('div', { 'class': 'pj-dc-two' }, [
            part('Quand vous regardez', heat(y.Hours)),
            y.Tags.length ? part('Vos sujets', bars(y.Tags.slice(0, 8), function (t) { return termHref({ Kind: 'tags', Name: t.Name }); })) : null,
            y.Studios.length > 1 ? part('Vos studios', bars(y.Studios)) : null]));
        if (y.People.length) { out.push(part('Les plus présents à l’écran', faces(y.People, a.Persons, null, function (p) { return plural(p.Count, 'vidéo', 'vidéos') + ' · ' + hours(p.Ticks); }), 'pj-dc-full pj-dc-cast')); }
        line('Terminées cette année', y.Finished.slice(0, 12), function (x) { return plural(x.Count, 'épisode', 'épisodes') + ' · ' + hours(x.Ticks); }, true);
        line('Vus et revus', y.Replayed, function (x) { return 'Vu ' + nf(x.Count) + ' fois'; });
        line('Vos repères', [[y.First, 'Le premier de l’année'], [y.Last, 'Le dernier en date'], [y.Longest, 'Le plus long']].map(function (l) { return l[0] && { Id: l[0].Id, Name: l[0].Name, t: l[1] }; }), function (x) { return x.t; });
        out.push(h('p', { 'class': 'pj-dc-dim pj-dc-foot', text: 'Chaque année est enregistrée sur le serveur : revoir ou supprimer une vidéo plus tard ne change pas les années passées. Une vidéo vue plusieurs fois dans l’année compte une seule fois. Ce que vous marquez « vu » à la main compte aussi. Cette page ne montre votre historique qu’à vous.' }));
        s.root.replaceChildren.apply(s.root, out);
        deal(s, wall, y.Ticks);
    }
    // deleted since: its name is all that is left
    function goneCard(x, why, poster) {
        return h('article', { 'class': 'pj-ix-item pj-dc-gone ' + (poster ? 'pj-dc-poster' : 'pj-dc-wide') }, [
            h('div', { 'class': 'pj-ix-frame' }, h('span', { 'class': 'pj-ix-noimg', 'aria-hidden': 'true', text: x.Name })),
            h('div', { 'class': 'pj-ix-name', text: x.Name }), h('div', { 'class': 'pj-ix-sub', text: 'Supprimé de la médiathèque' }), h('div', { 'class': 'pj-dc-why' }, why)]);
    }
    function part(title, content, cls) { return h('section', { 'class': 'pj-dc-part ' + (cls || '') }, [h('h2', { text: title }), content]); }
    function bars(values, href) {
        var max = Math.max.apply(null, values.map(function (v) { return v.Ticks || 0; }).concat(1));
        return h('div', { 'class': 'pj-stats-bars pj-dc-bars' }, values.map(function (v) {
            return h(href ? 'a' : 'div', { href: href ? href(v) : null, title: v.Name + ' : ' + hours(v.Ticks) + ', ' + plural(v.Count, 'vidéo', 'vidéos') }, [
                h('span', { text: v.Name }), h('span', { 'class': 'pj-stats-track' }, h('i', { style: 'width:' + (100 * v.Ticks / max) + '%' })), h('em', { text: hours(v.Ticks) })]);
        }));
    }
    function monthChart(y, byId) {
        var max = Math.max.apply(null, y.MonthTicks.concat(1)), top = y.MonthTicks.indexOf(max);
        return h('ol', { 'class': 'pj-dc-months' }, y.MonthTicks.map(function (t, i) {
            var first = (y.MonthTop || [])[i], src = t && first ? poster(byId.get(bare(first.Id)), 400) : null;
            var text = MONTHS[i].charAt(0).toUpperCase() + MONTHS[i].slice(1) + ' : ' + (t ? hours(t) + ', ' + plural(y.MonthItems[i], 'vidéo', 'vidéos') + (first && first.Name ? ', surtout ' + first.Name : '') : 'rien');
            return h('li', { title: text, 'class': i === top ? 'pj-dc-top' : null }, [
                h('span', { 'aria-hidden': 'true' }, [h('em', { text: t ? hours(t) : '' }), h('i', { style: 'height:' + (t ? Math.max(1.5, 100 * t / max) : 0) + '%' }, picture(src))]), h('b', { 'aria-hidden': 'true', text: MONTHS[i].slice(0, i >= 5 && i <= 7 ? 4 : 3) }), h('span', { 'class': 'pj-dc-sr', text: text })]);
        }));
    }
    // --- pictures: what cannot be loaded leaves the plain colour under it
    function picture(src) {
        if (!src) { return null; }
        var img = h('img', { alt: '', loading: 'lazy', decoding: 'async', src: src });
        img.addEventListener('error', function () { img.remove(); });
        return img;
    }
    function poster(it, width) {
        var tags = (it && it.ImageTags) || {}, back = (it && it.BackdropImageTags) || [];
        return tags.Primary ? C.image(it.Id, 'Primary', tags.Primary, width) : back.length ? C.image(it.Id, 'Backdrop', back[0], width) : tags.Thumb ? C.image(it.Id, 'Thumb', tags.Thumb, width) : null;
    }
    // the year's posters behind its hours; under six different ones it would only be a repetition
    function wallOf(y, byId) {
        var all = (y.Wall || []).map(function (id) { return poster(byId.get(bare(id)), 320); }).filter(Boolean);
        if (all.length < 6) { return null; }
        // three rows of twelve; a row holds its posters twice, so that sliding by half comes back to the same picture. A second
        // round of the same posters starts elsewhere, so that one is not under itself
        var rows = [0, 1, 2].map(function (r) {
            var cells = [];
            for (var c = 0; c < 24; c++) {
                var n = r * 12 + c % 12, img = picture(all[(n + 4 * Math.floor(n / all.length)) % all.length]);
                img.loading = 'eager';
                cells.push(h('span', c < 10 ? { style: '--n:' + (r * 10 + c) } : null, img));
            }
            return h('div', null, cells);
        });
        return h('div', { 'class': 'pj-dc-wall', 'aria-hidden': 'true' }, h('div', null, rows));
    }
    // --- the wall moves: its posters fall in place on arrival while the hours count up, then its rows slide along
    var STILL = 'pj-dc-still';
    function still(set) { try { if (set === undefined) { return localStorage.getItem(STILL) === '1'; } localStorage.setItem(STILL, set ? '1' : '0'); } catch (e) { /* no storage */ } return !!set; }
    function calm() { return matchMedia('(prefers-reduced-motion: reduce)').matches; }
    // what moves by itself can be stopped, and stays so the next time
    function motion(wall) {
        var b = button('pj-dc-pill pj-dc-motion', {});
        var show = function (off) {
            wall.classList.toggle('pj-dc-stopped', off);
            b.replaceChildren(icon(off ? 'play_arrow' : 'pause'), document.createTextNode(off ? 'Animer' : 'Arrêter'));
            b.setAttribute('aria-label', off ? 'Animer le mur d’affiches' : 'Arrêter l’animation du mur d’affiches');
        };
        show(still());
        b.addEventListener('click', function () { show(still(!still())); });
        // nothing moves out of sight
        if (window.IntersectionObserver) { new IntersectionObserver(function (seen) { wall.classList.toggle('pj-dc-unseen', !seen[seen.length - 1].isIntersecting); }).observe(wall); }
        return b;
    }
    function deal(s, wall, ticks) {
        if (!wall || !s.arriving || still() || calm()) { return; }
        s.arriving = false;
        wall.classList.add('pj-dc-dealing');
        var big = s.root.querySelector('.pj-dc-big'), text = big.textContent, whole = Math.floor(ticks / 3.6e10), started = false;
        if (whole > 1) { big.textContent = '0 h'; }
        // the posters fall once there are posters to see, or after a second and a half
        var start = function () {
            if (started) { return; }
            started = true;
            wall.classList.add('pj-dc-dealt');
            if (whole < 2) { return; }
            var from = performance.now(), step = function (now) {
                var p = Math.min(1, Math.max(0, (now - from) / 1700));
                big.textContent = p < 1 ? nf(Math.round(whole * (1 - Math.pow(1 - p, 3)))) + ' h' : text;
                if (p < 1 && big.isConnected) { requestAnimationFrame(step); }
            };
            requestAnimationFrame(step);
        };
        Promise.all(Array.prototype.map.call(wall.querySelectorAll('[style] img'), function (img) { return img.decode().catch(function () { /* an empty frame falls too */ }); })).then(start);
        setTimeout(start, 1500);
    }
    // the more hours, the larger
    function genreWall(genres, pictures, byId) {
        return h('div', { 'class': 'pj-dc-tiles pj-dc-genres', 'data-n': genres.length }, genres.map(function (g) {
            var own = pictures.filter(function (p) { return p.Name === g.Name; })[0];
            return h('a', { 'class': 'pj-ix-tile', href: termHref({ Kind: 'genres', Id: g.Id }) }, [
                picture((own && C.tiled(own, 900)) || poster(byId.get(bare(g.From || '')), 600)), h('b', { text: g.Name }), h('small', { text: hours(g.Ticks) + ' · ' + plural(g.Count, 'vidéo', 'vidéos') })]);
        }));
    }
    // weekday × part of the day, in blocks of two hours: 7 × 12 cells can be read, 7 × 24 cannot on a phone
    function heat(cells) {
        var sums = DAYS.map(function (_, d) { return Array.from({ length: 12 }, function (_, k) { return cells[d * 24 + k * 2] + cells[d * 24 + k * 2 + 1]; }); });
        var max = Math.max.apply(null, [].concat.apply([1], sums));
        return h('div', { 'class': 'pj-dc-heatbox' }, [h('table', { 'class': 'pj-dc-heat' }, [
            h('thead', null, h('tr', null, [h('td')].concat([0, 6, 12, 18].map(function (n) { return h('th', { scope: 'col', colspan: 3, text: n + ' h' }); })))),
            h('tbody', null, sums.map(function (line, d) {
                return h('tr', null, [h('th', { scope: 'row', text: DAYS[d].slice(0, 3), 'aria-label': DAYS[d] })].concat(line.map(function (n, k) {
                    var text = DAYS[d] + ', de ' + k * 2 + ' h à ' + (k * 2 + 2) + ' h : ' + (n ? plural(n, 'vidéo', 'vidéos') : 'rien');
                    // five steps of one colour, the lightest still apart from an empty cell
                    return h('td', { title: text, 'data-step': n ? Math.max(1, Math.ceil(5 * n / max)) : 0 }, h('span', { 'class': 'pj-dc-sr', text: String(n) }));
                })));
            }))]),
            h('p', { 'class': 'pj-dc-legend', 'aria-hidden': 'true' }, ['Moins'].concat([0, 1, 2, 3, 4, 5].map(function (n) { return h('i', { 'data-step': n }); })).concat('Plus'))]);
    }

    // ---------- while a screen is on its way, jellyfin-web's own page is not shown (CSS, html.pj-dc-wait) ----------
    var VEIL_MAX = 6000, veiled = { hash: null, at: 0 };
    function veil() {
        var r = route(), page = C.currentPage(), host = hostOf(r, page);
        var wanted = !!r && !refused.has(location.hash) && !(host && host.__pjDc && host.__pjDc.hash === location.hash) && themed();
        if (!wanted) { veiled.hash = null; }
        else if (veiled.hash !== location.hash) { veiled = { hash: location.hash, at: Date.now() }; setTimeout(veil, VEIL_MAX + 50); }
        document.documentElement.classList.toggle('pj-dc-wait', wanted && Date.now() - veiled.at < VEIL_MAX);
        return wanted;
    }

    // ---------- « Mon année » in jellyfin-web's menu: the app bar on wide screens, the drawer on narrow ones ----------
    // A copy of the Favourites entry, kept last: React adds and removes its own entries around it.
    window.addEventListener('resize', function () { menu(); });
    var YEAR_ICON = 'M19 3H5c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2V5c0-1.1-.9-2-2-2zM9 17H7v-7h2v7zm4 0h-2V7h2v10zm4 0h-2v-4h2v4z';
    // many libraries on a narrow window: the entry keeps its icon only, or the bar's buttons go to a second line
    function fit(list, ours) {
        var key = window.innerWidth + '|' + list.textContent, bar = list.parentNode;
        if (list.__pjFit === key) { return; }
        list.__pjFit = key;
        ours.classList.remove('pj-dc-short');
        ours.classList.toggle('pj-dc-short', bar.lastElementChild.getBoundingClientRect().top >= list.getBoundingClientRect().bottom);
    }
    function menu() {
        var on = themed(), r = route(), here = !!r && r.kind === 'year';
        [['.MuiAppBar-root .MuiStack-root > a[href="#/home?tab=1"]', false], ['.MuiDrawer-paper li > a[href="#/home?tab=1"]', true]].forEach(function (m) {
            var model = document.querySelector(m[0]);
            if (!model) { return; }
            var from = m[1] ? model.parentNode : model, list = from.parentNode, ours = list.querySelector(':scope > .pj-dc-menu');
            if (!on) { if (ours) { ours.remove(); } return; }
            if (!ours) {
                ours = from.cloneNode(true);
                ours.classList.add('pj-dc-menu');
                var svg = ours.querySelector('svg'), label = ours.querySelector('.MuiListItemText-primary'), path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
                path.setAttribute('d', YEAR_ICON);
                if (svg) { svg.removeAttribute('data-testid'); svg.replaceChildren(path); }
                if (label) { label.textContent = 'Mon année'; }
                else { Array.prototype.slice.call(ours.childNodes).forEach(function (n) { if (n.nodeType === 3) { n.remove(); } }); ours.appendChild(h('span', { 'class': 'pj-dc-menulabel', text: 'Mon année' })); ours.title = 'Mon année'; }
            }
            var link = m[1] ? ours.querySelector('a') : ours, href = yearHref(new Date().getFullYear());
            if (link.getAttribute('href') !== href) { link.setAttribute('href', href); }
            if (list.lastElementChild !== ours) { list.appendChild(ours); }
            // the copy may have been made while Favourites was the current page
            link.classList.toggle(m[1] ? 'Mui-selected' : 'MuiButton-textPrimary', here);
            if (here) { link.setAttribute('aria-current', 'page'); } else { link.removeAttribute('aria-current'); }
            if (!m[1]) { fit(list, ours); }
        });
    }

    // ---------- runner ----------
    var scheduled = null, last = '';
    function run() {
        scheduled = null;
        if (!client() || !themed()) { return; }
        var page = C.currentPage();
        if (!page) { return; }
        var r = route(), host = hostOf(r, page);
        menu();
        document.documentElement.classList.toggle('pj-dc-shown', !!host && !refused.has(location.hash));
        if (host && !refused.has(location.hash)) {
            var s = host.__pjDc;
            if (!s || s.hash !== location.hash || !host.contains(s.root)) { build(host, r); }
            else if (C.dialogOpen()) { return; }   // the menu of a card is no new visit
            // back on a home still built: what was watched meanwhile shows
            else if (s.refresh && (last !== visit() || s.stale && !C.selecting())) { again(s); }
            last = visit();
        } else { last = ''; }
        spirit(page);
        veil();
    }
    function again(s) {
        s.stale = false;
        s.refresh();
        if (s.budget) { fitting(s); }
    }
    function schedule(delay) { if (!scheduled) { scheduled = setTimeout(run, delay); } }
    // the place reached on a screen, for "back"
    var scrolling = null;
    window.addEventListener('scroll', function () {
        if (scrolling) { return; }
        scrolling = setTimeout(function () {
            scrolling = null;
            var host = hostOf(route(), C.currentPage()), s = host && host.__pjDc;
            if (s) { keep(s); }
        }, 200);
    }, { passive: true });
    // something was watched, or marked so (projection-index.js, follow): it leaves « Reprendre », the next one comes up
    document.addEventListener('pj-watched', function () {
        var host = hostOf(route(), C.currentPage()), s = host && host.__pjDc;
        if (s && s.kind === 'home') { again(s); }
    });
    window.addEventListener('hashchange', function () { veil(); menu(); schedule(30); });
    document.addEventListener('viewshow', function (ev) {
        veil();
        // a detail page shown again keeps its row; what was watched since may change it
        if (ev.target && ev.target.classList && ev.target.classList.contains('itemDetailPage')) { ev.target.__pjSpirit = null; }
        schedule(0);
    }, true);
    new MutationObserver(function (records) {
        menu();
        for (var i = 0; i < records.length; i++) {
            var t = records[i].target;
            if (!(t.closest && t.closest('.pj-ix, .pj-ix-panelbox, .pj-preview'))) { schedule(veil() ? 0 : 120); return; }
        }
    }).observe(document.body, { childList: true, subtree: true });
    veil();
    menu();
    schedule(0);
})();
