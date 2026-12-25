/*
 * Projection theme - photo libraries: jellyfin-web 12's "home videos and photos" library (its views « Dossiers »,
 * « Photos », « Albums photo » and « Vidéos ») and its albums, rebuilt.
 *
 * Served by the Custom Metadata plugin (CustomMetadata/Theme/projection-photos.js) and added to jellyfin-web's page with
 * projection.js when the plugin's "Améliorations du thème Projection" setting is on. It only acts when the theme's
 * stylesheet is the one that styles it (--pj-photos), only reads (the favourite button apart), and leaves the stock page
 * as it is for anything it does not handle (other libraries, the TV layout).
 *
 * The screens:
 * - the library: a wall of albums, one level at a time, with a search and the tags and genres one click away; its other
 *   views show every photo, album or video it holds, at any depth, with the same tools;
 * - an album: its picture at the head, whole whatever its shape (the ambient light of its colours beside it), its
 *   sheet, its sub-albums, then its photos and videos at their own ratios;
 * - a viewer: the photo or the video, and beside it what is known about it;
 * - the people linked to albums, photos and videos (kept by the plugin, CustomMetadata/AlbumCast): on the album, in the
 *   viewer, as a filter of the library, and as a section of jellyfin-web's person page.
 * Labels are French, like the rest of the theme.
 */
(function () {
    'use strict';
    if (window.__projectionPhotos) { return; }
    window.__projectionPhotos = '1';

    var warn = function (where, error) { try { console.warn('[projection photos] ' + where, error); } catch (e) { /* no console */ } };
    var PAGE = 120, ALBUMS = 600, SLIDE_MS = 5000, SHORT_RIBBON = 18, SHORT_PEOPLE = 10;
    var ALBUM_TYPES = 'PhotoAlbum,Folder', MEDIA_TYPES = 'Photo,Video';
    // the library's other views, as jellyfin-web's own view menu lists them (their `tab=` number)
    var VIEWS = [['Albums', 0], ['Toutes les photos', 1], ['Albums photo', 2], ['Vidéos', 3]];
    // the views that show what the library holds at any depth, whatever the album
    var FLAT = { 1: { type: 'Photo', one: 'photo', many: 'photos' }, 2: { type: 'PhotoAlbum', one: 'album', many: 'albums' }, 3: { type: 'Video', one: 'vidéo', many: 'vidéos' } };
    var SORTS = [['name', 'Par nom'], ['date', 'Plus récents'], ['added', 'Ajoutés récemment']];
    var ORDER = {
        name: { SortBy: 'SortName', SortOrder: 'Ascending' },
        date: { SortBy: 'PremiereDate,SortName', SortOrder: 'Descending,Ascending' },
        added: { SortBy: 'DateCreated,SortName', SortOrder: 'Descending,Ascending' }
    };

    // ---------- helpers ----------
    function client() { return window.ApiClient && window.ApiClient.getCurrentUserId && window.ApiClient.getCurrentUserId() ? window.ApiClient : null; }
    // elements are always built with text nodes: names and tags come from the library and are never read as HTML
    function h(tag, attrs, children) {
        var e = document.createElement(tag);
        Object.keys(attrs || {}).forEach(function (k) {
            var v = attrs[k];
            if (v == null || v === false) { return; }
            if (k === 'text') { e.textContent = v; } else { e.setAttribute(k, v === true ? '' : v); }
        });
        [].concat(children || []).forEach(function (c) { if (c != null && c !== false && c !== '') { e.appendChild(typeof c === 'string' ? document.createTextNode(c) : c); } });
        return e;
    }
    function button(cls, attrs, children) { return h('button', Object.assign({ type: 'button', 'class': cls }, attrs), children); }
    function icon(name) { return h('span', { 'class': 'material-icons ' + name, 'aria-hidden': 'true' }); }
    function nf(n) { try { return Number(n).toLocaleString('fr-FR'); } catch (e) { return String(n); } }
    function count(n, one, many) { return nf(n) + ' ' + (n > 1 ? many : one); }
    function day(value) {
        var d = value ? new Date(value) : null;
        return d && !isNaN(d.getTime()) ? d.toLocaleDateString('fr-FR', { day: 'numeric', month: 'long', year: 'numeric', timeZone: 'UTC' }) : '';
    }
    function themed() { var root = document.documentElement; return !root.classList.contains('layout-tv') && getComputedStyle(root).getPropertyValue('--pj-photos').trim() === '1'; }
    function currentPage() { return document.querySelector('.page:not(.hide)'); }
    function params() { var at = location.hash.indexOf('?'); return new URLSearchParams(at < 0 ? '' : location.hash.slice(at + 1)); }
    function serverId() { var c = client(); return c && c.serverId ? c.serverId() : ''; }
    function href(path, id) { return '#/' + path + '=' + id + (serverId() ? '&serverId=' + serverId() : ''); }
    function albumHref(id) { return href('list?parentId', id); }
    function detailsHref(id) { return href('details?id', id); }
    function image(id, type, tag, width, height) {
        var o = { type: type, maxWidth: width, quality: 90 };
        if (height) { o.maxHeight = height; }
        if (tag) { o.tag = tag; }
        return client().getImageUrl(id, o);
    }
    // The server makes each size from the original file, which takes seconds on a large photo. Pictures are therefore asked
    // in a few fixed boxes: what the server made then serves again, and the plugin can make them in advance. These boxes
    // must stay those of Services/ImagePreparationService.
    var CARD = 640, TILE = [1200, 360], SCREEN = [1920, 1080], WIDE_SCREEN = [2560, 1440];
    // the box of a large picture: the wide one only for a place that clearly shows more than Full HD
    function screenBox(width, height) {
        var k = Math.min(window.devicePixelRatio || 1, 2);
        return width * k > 2000 || height * k > 1150 ? WIDE_SCREEN : SCREEN;
    }
    // priority 'high': ahead of the thumbnails the browser is still waiting for
    function fetchImage(url, priority) { var img = new Image(); img.fetchPriority = priority; img.src = url; return img; }
    function stopImage(img) { if (img && !img.complete) { img.onload = img.onerror = null; img.removeAttribute('src'); } }
    // ---------- seen before ----------
    // the answers a screen was drawn from are kept in memory: shown again, it draws at once from them, then asks again and
    // is drawn again only if one changed
    var SEEN_MAX = 300, seen = new Map(), replay = null;   // replay: the screen being drawn, with what it took from memory
    function key(url) { return client().getCurrentUserId() + ' ' + url; }
    function ask(url) {
        var k = key(url);
        return client().getJSON(url).then(function (answer) {
            seen.delete(k); seen.set(k, JSON.stringify(answer));
            if (seen.size > SEEN_MAX) { seen.delete(seen.keys().next().value); }
            return answer;
        });
    }
    function read(url) {
        var had = replay && seen.get(key(url));
        if (!had) { return ask(url); }
        replay.add(url);
        return Promise.resolve(JSON.parse(had));
    }
    function get(path, query) { var c = client(); return read(c.getUrl(path, Object.assign({ userId: c.getCurrentUserId() }, query || {}))); }
    // asks again for what a screen took from memory; draws it again if an answer changed and nobody is using it yet
    function check(s, taken) {
        if (!taken.size || !alive(s)) { return; }
        Promise.all(Array.from(taken, function (url) {
            var k = key(url), before = seen.get(k);
            return ask(url).then(function () { return seen.get(k) !== before; }, function (e) {
                // no longer allowed or gone: forgotten, and the screen drawn from what Jellyfin says now
                if (e && [401, 403, 404].indexOf(e.status) >= 0) { seen.delete(k); return true; }
                warn('refresh', e);
                return false;
            });
        })).then(function (changed) {
            var busy = s.turn > 1 || s.loaded > PAGE || viewer || (document.activeElement && document.activeElement.tagName === 'INPUT' && s.root.contains(document.activeElement));
            if (!changed.some(Boolean) || !alive(s) || s.hash !== location.hash || busy) { return; }
            var top = window.scrollY;
            build(s.host, s.route, true).then(function () { window.scrollTo(0, top); });
        });
    }
    function list(query) {
        return get('Items', Object.assign({ Fields: 'Overview,Tags,Genres,Studios,ChildCount,PrimaryImageAspectRatio,Width,Height', EnableImageTypes: 'Primary,Backdrop', ImageTypeLimit: 1 }, query));
    }
    function isAlbum(it) { return it.Type === 'PhotoAlbum' || it.Type === 'Folder'; }
    function ratioOf(it) { var r = it.PrimaryImageAspectRatio || (it.Width && it.Height ? it.Width / it.Height : 0); return r > 0.2 && r < 5 ? r : (it.Type === 'Video' ? 16 / 9 : 1.5); }
    // "1:02:03" or "4:05", from Jellyfin's ticks
    function length(ticks) {
        var t = Math.round((ticks || 0) / 1e7), s = t % 60, m = Math.floor(t / 60) % 60, hours = Math.floor(t / 3600), two = function (n) { return (n < 10 ? '0' : '') + n; };
        return t ? (hours ? hours + ':' : '') + two(m) + ':' + two(s) : '';
    }
    // "12 photos · 2 vidéos", from the number of media and how many of them are videos
    function mediaCounts(total, videos) {
        return [total - videos > 0 ? count(total - videos, 'photo', 'photos') : '', videos ? count(videos, 'vidéo', 'vidéos') : ''];
    }
    function mediaTitle(total, videos) { return !videos ? 'Photos' : (videos >= total ? 'Vidéos' : 'Photos et vidéos'); }
    function howMany(query) { return list(Object.assign({}, query, { IncludeItemTypes: 'Video', Limit: 0, StartIndex: 0 })).then(function (r) { return r.TotalRecordCount; }); }
    // whether a library holds a photo at all (no total asked for: counting a large library takes much longer)
    function anyPhoto(parentId) {
        return get('Items', { ParentId: parentId, Recursive: true, IncludeItemTypes: 'Photo', Limit: 1, EnableTotalRecordCount: false, EnableImages: false }).then(function (r) { return r.Items.length > 0; });
    }
    // the libraries already seen to be photo ones, kept by the browser: their screen shows without waiting for that proof
    var KNOWN = 'pj-photo-libraries';
    function known() { try { return JSON.parse(localStorage.getItem(KNOWN)) || []; } catch (e) { return []; } }
    function remember(id, photos) {
        var ids = known().filter(function (x) { return x !== id; });
        if (photos) { ids.push(id); }
        try { localStorage.setItem(KNOWN, JSON.stringify(ids.slice(-50))); } catch (e) { /* no storage */ }
    }

    // ---------- people ----------
    function cast(path, query) { return read(client().getUrl('CustomMetadata/AlbumCast/' + path, query || {})); }
    // a person as a chip (their photo when there is one): a link to their albums and photos in the library, or a button
    function personChip(person, attrs, extra) {
        var picture = person.Image ? (/^https?:/i.test(person.Image) ? person.Image : client().getUrl(person.Image)) : null;
        var face = h('span', { 'class': 'pj-ph-face', 'aria-hidden': 'true' }, picture ? h('img', { alt: '', loading: 'lazy', src: picture }) : (person.Name || '?').charAt(0).toUpperCase());
        var inside = [face, h('span', {}, [person.Name, person.Role ? h('small', { text: person.Role }) : null]), extra || null];
        return attrs.href ? h('a', Object.assign({ 'class': 'pj-ph-person' }, attrs), inside) : button('pj-ph-person' + (attrs['aria-pressed'] === 'true' ? ' pj-ph-on-chip' : ''), attrs, inside);
    }
    function personHref(libraryId, name) { return href('homevideos?topParentId', libraryId) + '&pjperson=' + encodeURIComponent(name); }
    // one entry per person (a person may hold several jobs)
    function once(members) {
        var seen = new Set();
        return (members || []).filter(function (m) { var k = String(m.Name).toLowerCase(); if (seen.has(k)) { return false; } seen.add(k); return true; });
    }
    // what a person is linked to (`found`: the ids, albums first, and how many albums and videos are among them), a page at a
    // time as one scrolls: the two sections and the mark of their end, and the promise of the first page
    function linked(s, found, albumsTitle, mediaTitleEnd) {
        var ids = found.Ids, media = ids.length - found.Albums;
        var shelf = h('div', { 'class': 'pj-ph-albums' }), wall = h('div', { 'class': 'pj-ph-wall' });
        var albums = section(albumsTitle, shelf), photos = section(mediaTitle(media, found.Videos) + mediaTitleEnd, wall);
        albums.hidden = photos.hidden = true;
        s.total = media;
        var page = function (from) {
            // a hundred ids: an address cannot hold more
            var wanted = ids.slice(from, from + 100), next = from + wanted.length, last = next >= ids.length;
            return (wanted.length ? list({ Ids: wanted.join(',') }) : Promise.resolve({ Items: [] })).then(function (r) {
                // Jellyfin no longer knows any of them: the next ones
                if (!r.Items.length && !last) { return page(next); }
                var at = new Map(wanted.map(function (id, k) { return [id, k]; }));
                return { items: r.Items.sort(function (a, b) { return at.get(a.Id) - at.get(b.Id); }), next: next, last: last };
            });
        };
        var paged = pages(s, page, function (it) {
            if (isAlbum(it)) { albums.hidden = false; shelf.appendChild(albumCard(it)); return; }
            photos.hidden = false;
            s.media.push(it);
            wall.appendChild(mediaTile(s, it));
        });
        return { parts: [albums, photos, paged.end], first: paged.first, none: function () { return albums.hidden && photos.hidden; } };
    }

    // ---------- which pages are ours ----------
    // a view of a library (« Dossiers » by default), or the list of a folder
    function route() {
        var q = params();
        if (/^#\/homevideos(\.html)?\?/.test(location.hash)) {
            var view = Number(q.get('tab') || 0);
            return q.get('topParentId') && (view === 0 || FLAT[view]) ? { kind: 'library', view: view, id: q.get('topParentId'), tag: q.get('pjtag'), person: q.get('pjperson') } : null;
        }
        if (/^#\/list(\.html)?\?/.test(location.hash) && q.get('parentId')) {
            var other = ['genreId', 'studioId', 'personId', 'type', 'IsFavorite', 'musicGenreId'].some(function (k) { return q.get(k); });
            return other ? null : { kind: 'album', id: q.get('parentId') };
        }
        return null;
    }

    // ---------- a screen ----------
    var ignored = new Set();     // screens left to jellyfin-web: not a photo library, or one that could not be built
    // `again`: drawn a second time, from answers just checked
    function build(host, r, again) {
        if (host.__pjPh) { drop(host.__pjPh); }
        var root = h('div', { 'class': 'pj-ph pj-ph-' + r.kind });
        var s = { host: host, route: r, hash: location.hash, root: root, run: 0, sort: r.view === 1 || r.view === 3 ? 'date' : 'name', photos: [], total: 0, tag: r.tag || null, genre: null, person: r.person || null, people: [], search: '' };
        host.__pjPh = s;
        // hidden until the screen is known to be a photo one: another folder's list stays jellyfin-web's, without a flash
        root.hidden = true;
        root.appendChild(h('p', { 'class': 'pj-ph-note', text: 'Chargement…' }));
        host.appendChild(root);
        var taken = replay = new Set();
        var done = function () { if (replay === taken) { replay = null; } };
        if (r.kind === 'library' && known().indexOf(r.id) >= 0) { reveal(s); }
        return (r.kind === 'library' ? library(s) : album(s)).then(function () {
            done();
            if (!again) { check(s, taken); }
        }, function (error) {
            done();
            warn('load', error);
            ignored.add(s.hash);
            drop(s);
            veil();
        });
    }
    function drop(s) {
        s.run++;
        if (s.watch) { s.watch.disconnect(); }
        s.root.remove();
        s.host.classList.remove('pj-ph-on');
        s.host.__pjPh = null;
    }
    function alive(s) { return s.host.__pjPh === s; }
    function reveal(s) {
        if (!s.root.hidden) { return; }
        s.root.hidden = false;
        s.host.classList.add('pj-ph-on');
        window.scrollTo(0, 0);
        followBar();
        veil();
    }

    // an album Jellyfin gave no cover: its first photo at any depth, else a frame of its first video
    function firstPhoto(id) {
        var first = function (type) {
            return list({ ParentId: id, Recursive: true, IncludeItemTypes: type, Limit: 5, SortBy: 'SortName' }).then(function (r) {
                var it = r.Items.filter(function (x) { return x.ImageTags && x.ImageTags.Primary; })[0];
                return it ? { id: it.Id, type: 'Primary', tag: it.ImageTags.Primary } : null;
            });
        };
        return first('Photo').then(function (found) { return found || first('Video'); });
    }
    // a picture the server could not send (it makes each size when asked, and may give up on a heavy file): asked for once
    // more, then an icon in its place, not the browser's broken frame
    function picture(src, spare) {
        var img = h('img', { alt: '', loading: 'lazy', fetchpriority: 'low', src: src }), again = true;
        img.addEventListener('error', function () {
            if (!again) { img.replaceWith(icon(spare)); return; }
            again = false;
            setTimeout(function () { img.src = src; }, 2000);
        });
        return img;
    }
    // done once an element comes near the screen
    var near = !window.IntersectionObserver ? null : new IntersectionObserver(function (entries) {
        entries.forEach(function (e) {
            if (e.isIntersecting) { near.unobserve(e.target); e.target.__pjPhNear(); }
        });
    }, { rootMargin: '600px 0px' });
    function whenNear(element, act) {
        if (!near) { act(); return; }
        element.__pjPhNear = act;
        near.observe(element);
    }
    // the pictures found for the albums without a cover of their own: a wall shown again has them at once
    var covers = new Map();
    function albumCard(it) {
        var tag = it.ImageTags && it.ImageTags.Primary, mine = key(it.Id);
        var frame = h('span', { 'class': 'pj-ph-frame' }, tag ? picture(image(it.Id, 'Primary', tag, CARD), 'photo_library') : icon('photo_library'));
        var show = function (c) {
            var img = picture(image(c.id, c.type, c.tag, CARD), 'photo_library');
            img.addEventListener('error', function () { covers.delete(mine); });   // gone since: looked for again next time
            frame.replaceChildren(img);
        };
        if (!tag && covers.has(mine)) { show(covers.get(mine)); }
        else if (!tag) {
            whenNear(frame, function () { firstPhoto(it.Id).then(function (c) { if (c) { covers.set(mine, c); show(c); } }, function (e) { warn('cover', e); }); });
        }
        var meta = [it.ChildCount != null ? count(it.ChildCount, 'élément', 'éléments') : '', it.ProductionYear ? String(it.ProductionYear) : ''].filter(Boolean).join(' · ');
        return h('a', { 'class': 'pj-ph-card', href: albumHref(it.Id) }, [h('span', { 'class': 'pj-ph-stack' }, frame), h('strong', { text: it.Name }), h('span', { 'class': 'pj-ph-meta', text: meta })]);
    }
    // the wall's thumbnail of a photo or video, also what the viewer shows while the large picture is on its way
    function thumbnail(it) { return image(it.Id, 'Primary', it.ImageTags && it.ImageTags.Primary, TILE[0], TILE[1]); }
    function mediaTile(s, it) {
        var tag = it.ImageTags && it.ImageTags.Primary, ratio = ratioOf(it), video = it.Type === 'Video';
        var inside = [tag ? picture(thumbnail(it), video ? 'movie' : 'photo') : icon(video ? 'movie' : 'photo'),
            h('span', { 'class': 'pj-ph-cap', text: it.Name })];
        if (video) { inside.push(icon('play_arrow'), h('span', { 'class': 'pj-ph-length', text: length(it.RunTimeTicks) })); }
        var tile = button('pj-ph-tile' + (video ? ' pj-ph-video' : ''), { 'aria-label': (video ? 'Vidéo : ' : '') + it.Name }, inside);
        // a tile of the results being replaced no longer opens anything
        tile.addEventListener('click', function () { var at = s.media.indexOf(it); if (at >= 0) { openViewer(s, at, tile, false); } });
        tile.style.setProperty('--r', String(ratio));
        return tile;
    }
    function section(title, content) { return h('section', { 'class': 'pj-ph-section' }, [title ? h('h2', { text: title }) : null, content]); }

    // a list that comes a page at a time as one scrolls. `page(from)` gives its elements from a place (`items`), the place
    // after them (`next`), whether nothing follows (`last`) and, when only the answer tells it, how many there are (`total`);
    // `place` shows one of them. Gives the mark to put after the list and the promise of the first page: its failure is
    // the caller's to say, what could not be read is not an empty list
    function pages(s, page, place) {
        var end = h('div', { 'class': 'pj-ph-sentinel', 'aria-hidden': 'true' }), running = null, run = ++s.run;
        s.media = []; s.loaded = 0; s.all = false;
        s.more = function () {
            if (running || s.all || run !== s.run) { return running || Promise.resolve(); }
            running = page(s.loaded).then(function (answer) {
                running = null;
                if (run !== s.run) { return; }
                s.loaded = answer.next; s.all = answer.last;
                if (answer.total != null) { s.total = answer.total; }
                answer.items.forEach(place);
                // a page of small cards may leave the end in view: said again
                watched();
            }, function (error) {
                running = null;
                // asked again a little later, if its end is still looked at
                setTimeout(function () { if (run === s.run) { watched(); } }, 5000);
                throw error;
            });
            return running;
        };
        var watched = function () { if (s.watch) { s.watch.unobserve(end); s.watch.observe(end); } };
        if (s.watch) { s.watch.disconnect(); }
        if (window.IntersectionObserver) {
            s.watch = new IntersectionObserver(function (e) { if (e[e.length - 1].isIntersecting) { s.more().catch(function (x) { warn('photos', x); }); } }, { rootMargin: '0px 0px 900px' });
            s.watch.observe(end);
        }
        return { end: end, first: s.more() };
    }
    // the photos and videos a query finds (`albums`: the albums)
    function mediaWall(s, query, albums) {
        var wall = h('div', { 'class': albums ? 'pj-ph-albums' : 'pj-ph-wall' });
        s.total = 0;
        var paged = pages(s, function (from) {
            return list(Object.assign({ StartIndex: from, Limit: PAGE }, query)).then(function (r) {
                var next = from + r.Items.length, none = !r.Items.length;   // nothing there: the end, whatever was announced
                return { items: r.Items, next: next, total: none ? from : r.TotalRecordCount, last: none || next >= r.TotalRecordCount };
            });
        }, function (it) {
            if (!albums) { s.media.push(it); }
            wall.appendChild(albums ? albumCard(it) : mediaTile(s, it));
        });
        return { box: h('div', {}, [wall, paged.end]), first: paged.first };
    }

    // ---------- the library: a wall of albums ----------
    function library(s) {
        var id = s.route.id;
        // the tags and the people take longer to gather on a large library: the screen does not wait for them
        var filtersAsked = get('Items/Filters', { ParentId: id, IncludeItemTypes: ALBUM_TYPES + ',Photo' }).catch(function () { return {}; });
        var peopleAsked = cast('People', { parentId: id }).catch(function (e) { warn('people', e); return []; });
        // the library's own level is asked for while it is checked
        var early = s.tag || s.person || s.route.view ? null : request(s, { ParentId: id, Recursive: false });
        return Promise.all([
            get('Items/' + id),
            anyPhoto(id)
        ]).then(function (answers) {
            if (!alive(s)) { return; }
            var item = answers[0];
            s.homeId = id;
            var photos = item.CollectionType === 'homevideos' && answers[1];
            remember(id, photos);
            if (!photos) { throw new Error('not a photo library'); }
            reveal(s);
            s.terms = [];
            s.countLine = h('span', { 'class': 'pj-ph-meta' });
            var search = h('input', { 'class': 'pj-ph-search', type: 'search', placeholder: s.route.view ? 'Chercher dans cette vue…' : 'Chercher un album, une photo…', 'aria-label': s.route.view ? 'Chercher dans cette vue' : 'Chercher un album ou une photo' });
            var timer = null;
            search.addEventListener('input', function () { clearTimeout(timer); timer = setTimeout(function () { if (alive(s) && s.search !== search.value.trim()) { s.search = search.value.trim(); renew(s); } }, 300); });
            var sort = h('select', { 'class': 'pj-ph-sort', 'aria-label': 'Trier' }, SORTS.map(function (o) { return h('option', { value: o[0], text: o[1] }); }));
            sort.value = s.sort;
            sort.addEventListener('change', function () { s.sort = sort.value; renew(s); });
            s.ribbonBox = h('div', { 'class': 'pj-ph-ribbon', role: 'group', 'aria-label': 'Étiquettes et genres' });
            s.peopleBox = h('div', { 'class': 'pj-ph-ribbon pj-ph-peoplebar', role: 'group', 'aria-label': 'Personnes' });
            s.resultsBox = h('div', { 'class': 'pj-ph-results', 'aria-live': 'polite', tabindex: '-1' });
            var views = h('nav', { 'class': 'pj-ph-views', 'aria-label': 'Vues de la médiathèque' }, VIEWS.map(function (view) {
                return view[1] === s.route.view ? h('span', { 'aria-current': 'page', text: view[0] }) : h('a', { href: href('homevideos?topParentId', id) + '&tab=' + view[1], text: view[0] });
            }));
            s.root.replaceChildren(h('header', { 'class': 'pj-ph-libhead' }, [h('div', {}, [views, h('h1', { text: item.Name }), s.countLine]), search, sort]), s.ribbonBox, s.peopleBox, s.resultsBox);
            ribbon(s);
            peopleRibbon(s);
            filtersAsked.then(function (filters) {
                if (!alive(s)) { return; }
                s.terms = ((filters || {}).Tags || []).map(function (t) { return ['tag', t]; }).concat(((filters || {}).Genres || []).map(function (g) { return ['genre', g]; }));
                ribbon(s);
            });
            peopleAsked.then(function (people) { if (alive(s)) { s.people = people || []; peopleRibbon(s); } });
            return renew(s, early);
        });
    }
    // the results for what is searched, sorted or chosen; a failure is said in their place
    function renew(s, early) {
        var asked = results(s, early), turn = s.turn;
        return asked.catch(function (error) {
            warn('results', error);
            if (!alive(s) || turn !== s.turn) { return; }
            s.turn++; s.run++;   // nothing of these results that is still on its way joins the screen
            var again = button('pj-ph-btn', {}, [icon('refresh'), 'Réessayer']);
            // the button goes with its message: the focus stays on the results
            again.addEventListener('click', function () { s.resultsBox.focus({ preventScroll: true }); renew(s); });
            s.countLine.textContent = '';
            s.resultsBox.replaceChildren(h('div', { 'class': 'pj-ph-note' }, [h('p', { text: 'Cette liste n’a pas pu être lue.' }), again]));
        });
    }
    function ribbon(s) {
        var open = !!s.allTerms, chip = function (label, on, apply) {
            var b = button('pj-ph-chip' + (on ? ' pj-ph-on-chip' : ''), { 'aria-pressed': on ? 'true' : 'false', text: label });
            b.addEventListener('click', function () { apply(); ribbon(s); peopleRibbon(s); renew(s); });
            return b;
        };
        var shown = open ? s.terms : s.terms.slice(0, SHORT_RIBBON);
        // the chosen word stays in sight
        var chosen = s.terms.filter(function (t) { return (t[0] === 'tag' ? s.tag : s.genre) === t[1]; })[0];
        if (chosen && shown.indexOf(chosen) < 0) { shown = [chosen].concat(shown); }
        var chips = [chip('Tout', !s.tag && !s.genre && !s.person, function () { s.tag = null; s.genre = null; s.person = null; })].concat(shown.map(function (t) {
            var on = (t[0] === 'tag' ? s.tag : s.genre) === t[1];
            return chip(t[1], on, function () { s.tag = !on && t[0] === 'tag' ? t[1] : null; s.genre = !on && t[0] === 'genre' ? t[1] : null; });
        }));
        if (s.terms.length > SHORT_RIBBON) {
            var more = button('pj-ph-chip pj-ph-all', { 'aria-expanded': open ? 'true' : 'false', text: open ? 'Réduire' : 'Tous (' + nf(s.terms.length) + ')' });
            more.addEventListener('click', function () { s.allTerms = !open; ribbon(s); });
            chips.push(more);
        }
        // « Tout » also leaves a chosen person, even in a library without a single tag
        s.ribbonBox.replaceChildren.apply(s.ribbonBox, s.terms.length || s.person ? chips : []);
    }
    // the people of the library's albums and photos: one at a time
    function peopleRibbon(s) {
        var open = !!s.allPeople, shown = open ? s.people : s.people.slice(0, SHORT_PEOPLE);
        var chosen = s.people.filter(function (p) { return p.Name === s.person; })[0];
        if (chosen && shown.indexOf(chosen) < 0) { shown = [chosen].concat(shown); }
        var chips = shown.map(function (p) {
            var on = p.Name === s.person;
            var b = personChip(p, { 'aria-pressed': on ? 'true' : 'false' }, h('span', { 'class': 'pj-ph-count', text: nf(p.Count) }));
            b.addEventListener('click', function () { s.person = on ? null : p.Name; if (s.person) { s.tag = null; s.genre = null; } ribbon(s); peopleRibbon(s); renew(s); });
            return b;
        });
        if (s.people.length > SHORT_PEOPLE) {
            var more = button('pj-ph-chip pj-ph-all', { 'aria-expanded': open ? 'true' : 'false', text: open ? 'Réduire' : 'Toutes les personnes (' + nf(s.people.length) + ')' });
            more.addEventListener('click', function () { s.allPeople = !open; peopleRibbon(s); });
            chips.push(more);
        }
        s.peopleBox.replaceChildren.apply(s.peopleBox, chips);
    }
    // everything one person is linked to in this library
    function personResults(s, turn) {
        var person = s.person;
        return cast('Items', { person: person, parentId: s.route.id }).then(function (found) {
            if (!alive(s) || turn !== s.turn) { return null; }
            var paged = linked(s, found, 'Albums avec ' + person, ' avec ' + person);
            return paged.first.then(function () {
                if (!alive(s) || turn !== s.turn) { return; }
                s.countLine.textContent = paged.none() ? 'Aucun résultat' : [found.Albums ? count(found.Albums, 'album', 'albums') : ''].concat(mediaCounts(s.total, found.Videos)).filter(Boolean).join(' · ');
                s.resultsBox.replaceChildren.apply(s.resultsBox, paged.none() ? [h('p', { 'class': 'pj-ph-note', text: 'Aucun album, photo ni vidéo avec ' + person + ' dans cette médiathèque.' })] : paged.parts);
            });
        });
    }
    // every photo, album or video of the library, at any depth; what is searched or chosen narrows them
    function flat(s, turn, query) {
        var kind = FLAT[s.route.view], filtered = query.Recursive;
        var wall = mediaWall(s, Object.assign({ IncludeItemTypes: kind.type }, query, { Recursive: true }, ORDER[s.sort]), s.route.view === 2);
        return wall.first.then(function () {
            if (!alive(s) || turn !== s.turn) { return; }
            s.countLine.textContent = s.total ? count(s.total, kind.one, kind.many) : 'Aucun résultat';
            s.resultsBox.replaceChildren(!s.total ? h('p', { 'class': 'pj-ph-note', text: filtered ? 'Rien ne correspond. Essayez un autre mot, ou « Tout ».' : 'Aucun élément de ce type dans cette médiathèque.' })
                : section(null, wall.box));
        });
    }
    // the albums of a result (the first ones: see `shelve`) and its number of videos
    function albumsOf(s, query, from) { return list(Object.assign({ IncludeItemTypes: ALBUM_TYPES, StartIndex: from, Limit: ALBUMS }, query, ORDER[s.sort])); }
    function request(s, query) {
        var albums = albumsOf(s, query, 0);
        albums.catch(function () { /* handled by whoever shows them */ });
        return { albums: albums, videos: howMany(query).catch(function (e) { warn('videos', e); return 0; }) };
    }
    // the albums stand before the photos, which are what comes as one scrolls: the next ones join them as they arrive
    function shelve(s, turn, query, shelf, answer) {
        answer.Items.forEach(function (it) { shelf.appendChild(albumCard(it)); });
        if (!answer.Items.length || shelf.children.length >= answer.TotalRecordCount) { return; }
        albumsOf(s, query, shelf.children.length).then(function (next) { if (alive(s) && turn === s.turn) { shelve(s, turn, query, shelf, next); } }, function (e) { warn('albums', e); });
    }
    // the library's own level, or, once something is searched or chosen, everything that matches, at any depth
    // `early`: the library's own level, already asked for
    function results(s, early) {
        var id = s.route.id, filtered = !!(s.search || s.tag || s.genre);
        var query = { ParentId: id, Recursive: filtered };
        if (s.search) { query.SearchTerm = s.search; }
        if (s.tag) { query.Tags = s.tag; }
        if (s.genre) { query.Genres = s.genre; }
        var turn = s.turn = (s.turn || 0) + 1;
        // a person is a filter of its own: a search or a tag chosen afterwards leaves it
        if (s.person && !s.search && !s.tag && !s.genre) { return personResults(s, turn); }
        if (s.route.view) { return flat(s, turn, query); }
        var asked = early || request(s, query);
        // the first photos are asked for beside the albums, which show as soon as they arrive
        var media = mediaWall(s, Object.assign({ IncludeItemTypes: MEDIA_TYPES }, query, ORDER[s.sort]));
        media.first.catch(function () { /* said below, unless the albums failed first */ });
        return asked.albums.then(function (albums) {
            if (!alive(s) || turn !== s.turn) { return null; }
            var cards = h('div', { 'class': 'pj-ph-albums' }), shelf = albums.Items.length ? section(filtered ? 'Albums' : null, cards) : null;
            shelve(s, turn, query, cards, albums);
            var line = albums.TotalRecordCount ? count(albums.TotalRecordCount, 'album', 'albums') : '';
            if (shelf) { s.countLine.textContent = line; s.resultsBox.replaceChildren(shelf, media.box); }
            return Promise.all([asked.videos, media.first]).then(function (counted) {
                if (!alive(s) || turn !== s.turn) { return; }
                var videos = counted[0];
                s.countLine.textContent = [line].concat(mediaCounts(s.total, videos)).filter(Boolean).join(' · ') || 'Aucun résultat';
                var parts = shelf ? [shelf] : [];
                if (s.total) { parts.push(section(filtered || shelf ? mediaTitle(s.total, videos) : null, media.box)); }
                if (!parts.length) { parts.push(h('p', { 'class': 'pj-ph-note', text: filtered ? 'Rien ne correspond. Essayez un autre mot, ou « Tout ».' : 'Cette médiathèque est vide.' })); }
                s.resultsBox.replaceChildren.apply(s.resultsBox, parts);
            });
        });
    }

    // ---------- an album ----------
    function album(s) {
        var id = s.route.id;
        var self = get('Items/' + id).then(function (item) {
            // Jellyfin only makes a PhotoAlbum in a photo library: that screen is ours at once
            if (alive(s) && item.Type === 'PhotoAlbum') {
                reveal(s);
                // its head picture is asked for before the wall's thumbnails
                var own = ownPictures(item)[0];
                if (own) { fetchImage(headImage(own), 'high'); }
            }
            return item;
        });
        var peopleAsked = cast('Item/' + id).catch(function (e) { warn('people', e); return []; });
        return Promise.all([
            self,
            get('Items/' + id + '/Ancestors'),
            list(Object.assign({ ParentId: id, IncludeItemTypes: ALBUM_TYPES }, ORDER.name))
        ]).then(function (answers) {
            if (!alive(s)) { return null; }
            var item = answers[0], ancestors = answers[1] || [], albums = answers[2].Items;
            var home = ancestors.filter(function (a) { return a.CollectionType === 'homevideos'; })[0];
            s.homeId = home && home.Id;
            if (!isAlbum(item) || !home) { throw new Error('not a photo album'); }
            // a library of home videos without any photo keeps jellyfin-web's own screens
            var photos = item.Type === 'PhotoAlbum' ? Promise.resolve(true) : anyPhoto(home.Id);
            return photos.then(function (has) {
            if (!has) { throw new Error('not a photo library'); }
            if (!alive(s)) { return null; }
            s.item = item;
            reveal(s);
            var media = mediaWall(s, Object.assign({ ParentId: id, IncludeItemTypes: MEDIA_TYPES }, ORDER.name));
            return Promise.all([howMany({ ParentId: id }), media.first]).then(function (counted) {
                if (!alive(s)) { return; }
                var videos = counted[0];
                // from the library down to the parent: the folders above the library are not part of the path
                var path = ancestors.slice(0, ancestors.indexOf(home) + 1).reverse();
                var crumbs = h('nav', { 'class': 'pj-ph-crumbs', 'aria-label': 'Chemin' }, path.map(function (a) {
                    return h('a', { href: a === home ? href('homevideos?topParentId', a.Id) : albumHref(a.Id), text: a.Name });
                }).concat(h('span', { 'aria-current': 'page', text: item.Name })));
                var meta = [day(item.PremiereDate), albums.length ? count(albums.length, 'sous-album', 'sous-albums') : ''].concat(mediaCounts(s.total, videos), [
                    item.CommunityRating ? '★ ' + nf(Math.round(item.CommunityRating * 10) / 10) : '', (item.Studios || []).map(function (x) { return x.Name; }).join(', ')]).filter(Boolean).join(' · ');
                var actions = h('div', { 'class': 'pj-ph-actions' });
                if (s.media.length) {
                    var play = button('pj-ph-btn pj-ph-main', {}, [icon('play_arrow'), 'Diaporama']);
                    play.addEventListener('click', function () { openViewer(s, 0, play, true); });
                    var shuffle = button('pj-ph-btn', {}, [icon('shuffle'), 'Aléatoire']);
                    shuffle.addEventListener('click', function () {
                        list({ ParentId: id, IncludeItemTypes: MEDIA_TYPES, SortBy: 'Random', Limit: 200 }).then(function (r) { if (alive(s) && r.Items.length) { openViewer(s, 0, shuffle, true, r.Items); } }, function (e) { warn('shuffle', e); });
                    });
                    actions.append(play, shuffle);
                }
                actions.append(favouriteButton(item), h('a', { 'class': 'pj-ph-btn pj-ph-round', href: detailsHref(item.Id), title: 'Fiche Jellyfin', 'aria-label': 'Fiche Jellyfin' }, icon('info')));
                var words = (item.Tags || []).map(function (t) { return h('a', { 'class': 'pj-ph-chip', href: href('homevideos?topParentId', home.Id) + '&pjtag=' + encodeURIComponent(t), text: t }); })
                    .concat((item.Genres || []).map(function (g) { return h('span', { 'class': 'pj-ph-chip', text: g }); }));
                var picture = h('div', { 'class': 'pj-ph-pic', 'aria-hidden': 'true' });
                var wordsRow = words.length ? h('div', { 'class': 'pj-ph-words' }, words) : null;
                var under = h('div', { 'class': 'pj-ph-under' }, [
                    crumbs, h('h1', { text: item.Name }), h('p', { 'class': 'pj-ph-meta', text: meta }), actions,
                    item.Overview ? overview(item.Overview) : null,
                    wordsRow
                ]);
                var hero = h('header', { 'class': 'pj-ph-hero pj-ph-bare' }, [picture, under]);
                peopleAsked.then(function (people) {
                    if (!alive(s) || !people || !people.length) { return; }
                    under.insertBefore(h('div', { 'class': 'pj-ph-people', 'aria-label': 'Personnes' }, once(people).map(function (p) { return personChip(p, { href: personHref(home.Id, p.Name) }); })), wordsRow);
                });
                var parts = [hero];
                if (albums.length) { parts.push(section('Albums', h('div', { 'class': 'pj-ph-albums' }, albums.map(albumCard)))); }
                if (s.total) { parts.push(section(mediaTitle(s.total, videos), media.box)); }
                if (!albums.length && !s.total) { parts.push(h('p', { 'class': 'pj-ph-note', text: 'Cet album est vide.' })); }
                s.root.replaceChildren.apply(s.root, parts);
                headPicture(s, hero, picture, albums);
            });
            });
        });
    }
    // a long description is folded to a few lines: the albums and photos stay in reach
    function overview(text) {
        var words = h('p', { 'class': 'pj-ph-overview', text: text });
        var more = button('pj-ph-more', { 'aria-expanded': 'false', text: 'Lire la suite', hidden: true });
        more.addEventListener('click', function () {
            var open = words.classList.toggle('pj-ph-open');
            more.setAttribute('aria-expanded', open ? 'true' : 'false');
            more.textContent = open ? 'Réduire' : 'Lire la suite';
        });
        var measure = function () { if (!words.classList.contains('pj-ph-open')) { more.hidden = words.scrollHeight <= words.clientHeight + 1; } };
        // measured again whenever the text's box changes (first layout, window width)
        if (window.ResizeObserver) { new ResizeObserver(measure).observe(words); } else { requestAnimationFrame(measure); }
        return h('div', { 'class': 'pj-ph-text' }, [words, more]);
    }
    // an album's own pictures for its head: its backdrop, else its cover
    function ownPictures(item) {
        var out = [], add = function (type, tag) { if (tag) { out.push({ id: item.Id, type: type, tag: tag }); } };
        add('Backdrop', item.BackdropImageTags && item.BackdropImageTags[0]);
        add('Primary', item.ImageTags && item.ImageTags.Primary);
        return out;
    }
    // shown under 60 % of the window's height
    function headImage(c) { var box = screenBox(window.innerWidth, window.innerHeight * 0.6); return image(c.id, c.type, c.tag, box[0], box[1]); }
    // the picture at the head: the album's backdrop, else its cover, else its first photo or its first sub-album's cover
    function headPicture(s, hero, box, albums) {
        var candidates = ownPictures(s.item), add = function (it, type, tag) { if (tag) { candidates.push({ id: it.Id, type: type, tag: tag }); } };
        // a photo before a video's frame
        var photo = s.media.filter(function (it) { return it.Type === 'Photo'; })[0] || s.media[0];
        [photo].concat(albums.slice(0, 1)).forEach(function (it) { if (it) { add(it, 'Primary', it.ImageTags && it.ImageTags.Primary); } });
        var deeper = false;
        var next = function (k) {
            var c = candidates[k];
            if (!alive(s)) { return; }
            if (!c) {
                // an album of albums without any picture of its own: a photo from further down
                if (!deeper) { deeper = true; firstPhoto(s.item.Id).then(function (found) { if (found) { candidates.push(found); next(k); } }, function (e) { warn('picture', e); }); }
                return;
            }
            // the card's size first (the browser often has it already from the library), then the screen's
            var full = fetchImage(headImage(c), 'high'), small = fetchImage(image(c.id, c.type, c.tag, CARD), 'high'), done = false;
            full.alt = small.alt = '';
            var place = function (img) {
                if (!alive(s)) { return; }
                var colours = null;
                try { colours = window.__projectionColours ? window.__projectionColours(img) : null; } catch (e) { warn('colours', e); }
                hero.classList.remove('pj-ph-bare');
                hero.style.setProperty('--pj-ph-ratio', String(img.naturalWidth / img.naturalHeight));
                // a square or upright picture keeps its edges: the long fade would eat it
                hero.classList.toggle('pj-ph-narrow', img.naturalWidth / img.naturalHeight < 1.25);
                Object.keys(colours || {}).forEach(function (name) { if (name.indexOf('--pj-amb-') === 0) { box.style.setProperty(name, colours[name]); } });
                // the screen takes the picture's deep shade, under its own element only
                if (colours) { s.root.style.setProperty('--pj-bg', colours['--pj-bg']); s.root.style.setProperty('--pj-veil', colours['--pj-veil']); }
                box.replaceChildren(h('div', { 'class': 'pj-aff-fill pj-aff-fill-l' }), h('div', { 'class': 'pj-aff-fill pj-aff-fill-r' }), h('div', { 'class': 'pj-ph-art' }, img));
            };
            full.onload = function () { done = true; place(full); };
            small.onload = function () { if (!done) { place(small); } };
            full.onerror = function () { next(k + 1); };
        };
        next(0);
    }

    function favouriteButton(item) {
        var data = item.UserData || (item.UserData = {});
        var b = button('pj-ph-btn pj-ph-round', {}, icon('favorite'));
        var paint = function () {
            b.classList.toggle('pj-ph-liked', !!data.IsFavorite);
            b.setAttribute('aria-pressed', data.IsFavorite ? 'true' : 'false');
            b.setAttribute('aria-label', 'Favori');
            b.title = data.IsFavorite ? 'Retirer des favoris' : 'Ajouter aux favoris';
            b.firstChild.className = 'material-icons ' + (data.IsFavorite ? 'favorite' : 'favorite_border');
        };
        b.addEventListener('click', function () {
            var wanted = !data.IsFavorite;
            client().updateFavoriteStatus(client().getCurrentUserId(), item.Id, wanted).then(function () { data.IsFavorite = wanted; paint(); }, function (e) { warn('favourite', e); });
        });
        paint();
        return b;
    }

    // ---------- the viewer: the photo or the video, and beside it what is known about it ----------
    var viewer = null;
    function openViewer(s, index, opener, playing, own) {
        closeViewer();
        var v = viewer = { s: s, own: own || null, index: Math.max(0, index), opener: opener, hash: location.hash, details: new Map(), people: new Map(), timer: null, loading: null, ahead: new Map() };
        v.counter = h('span', { 'class': 'pj-ph-counter' });
        v.favourite = h('span', {});
        v.playButton = button('pj-ph-btn pj-ph-round', { 'aria-label': 'Diaporama', title: 'Diaporama (espace)' }, icon('play_arrow'));
        var close = button('pj-ph-btn', {}, [icon('close'), 'Fermer']);
        var previous = button('pj-ph-arrow pj-ph-prev', { 'aria-label': 'Précédent' }, icon('chevron_left'));
        var next = button('pj-ph-arrow pj-ph-next', { 'aria-label': 'Suivant' }, icon('chevron_right'));
        v.stage = h('div', { 'class': 'pj-ph-stage' });
        v.panel = h('aside', { 'class': 'pj-ph-panel', 'aria-live': 'polite' });
        v.box = h('div', { 'class': 'pj-ph-viewer', role: 'dialog', 'aria-modal': 'true', 'aria-label': 'Visionneuse' }, [
            h('div', { 'class': 'pj-ph-top' }, [v.counter, v.playButton, v.favourite, close]),
            h('div', { 'class': 'pj-ph-view' }, [previous, v.stage, next]), v.panel]);
        close.addEventListener('click', closeViewer);
        previous.addEventListener('click', function () { step(-1); });
        next.addEventListener('click', function () { step(1); });
        v.playButton.addEventListener('click', function () { slideshow(!v.timer); });
        var from = null;
        // a drag on a video's own controls is not a swipe
        v.stage.addEventListener('pointerdown', function (ev) { from = ev.target.tagName === 'VIDEO' ? null : ev.clientX; });
        v.stage.addEventListener('pointerup', function (ev) { if (from !== null && Math.abs(ev.clientX - from) > 50) { step(ev.clientX < from ? 1 : -1); } from = null; });
        document.body.appendChild(v.box);
        document.documentElement.classList.add('pj-ph-locked');
        show();
        slideshow(!!playing);
        close.focus();
    }
    function mediaOf(v) { return v.own || v.s.media; }
    function stopVideo(v) {
        var video = v.stage.querySelector('video');
        // the file stops being downloaded
        if (video) { video.pause(); video.removeAttribute('src'); video.load(); }
    }
    function closeViewer() {
        var v = viewer;
        if (!v) { return; }
        viewer = null;
        clearInterval(v.timer);
        stopVideo(v);
        stopImage(v.loading);
        v.ahead.forEach(stopImage);
        v.box.remove();
        document.documentElement.classList.remove('pj-ph-locked');
        if (v.opener && v.opener.isConnected) { v.opener.focus(); }
    }
    function slideshow(on) {
        var v = viewer;
        if (!v) { return; }
        clearInterval(v.timer);
        // a video is watched to its end: the slideshow moves on from its `ended` event instead
        v.timer = on ? setInterval(function () { if (!v.stage.querySelector('video')) { step(1); } }, SLIDE_MS) : null;
        v.playButton.firstChild.className = 'material-icons ' + (on ? 'pause' : 'play_arrow');
        v.playButton.setAttribute('aria-pressed', on ? 'true' : 'false');
        var video = v.stage.querySelector('video');
        if (video && on) { video.play().catch(function () { /* the person presses play */ }); }
    }
    function step(by) {
        var v = viewer;
        if (!v) { return; }
        var media = mediaOf(v), wanted = v.index + by;
        // past the last file read: read the next page first
        if (wanted >= media.length && !v.own && !v.s.all) {
            v.s.more().then(function () { if (viewer === v && v.s.media.length > wanted) { v.index = wanted; show(); } }, function (e) { warn('photos', e); });
            return;
        }
        v.index = (wanted + media.length) % media.length;
        show();
    }
    function show() {
        var v = viewer, media = mediaOf(v), it = media[v.index];
        if (!it) { closeViewer(); return; }
        var total = v.own ? media.length : Math.max(media.length, v.s.total);
        v.counter.textContent = (v.s.item ? v.s.item.Name + ' · ' : '') + nf(v.index + 1) + ' / ' + nf(total);
        stopVideo(v);
        if (it.Type === 'Video') { stopImage(v.loading); v.loading = null; v.stage.replaceChildren(player(v, it)); } else { photo(v, it); }
        v.favourite.replaceChildren(favouriteButton(it));
        describe(it);
        if (!v.people.has(it.Id)) {
            cast('Item/' + it.Id).then(function (members) {
                v.people.set(it.Id, once(members));
                if (viewer === v && mediaOf(v)[v.index] === it) { describe(it); }
            }, function (e) { warn('people', e); });
        }
        if (!v.details.has(it.Id)) {
            get('Items/' + it.Id).then(function (full) {
                v.details.set(it.Id, full);
                if (viewer === v && mediaOf(v)[v.index] === it) { describe(it); }
            }, function (e) { warn('photo', e); });
        }
    }
    function largeImage(v, it) {
        var shown = v.stage.getBoundingClientRect(), box = screenBox(shown.width, shown.height);
        return image(it.Id, 'Primary', it.ImageTags && it.ImageTags.Primary, box[0], box[1]);
    }
    // a picture already asked for, unless it was stopped or refused on the way (complete and empty): that one is asked again
    function asked(v, url) { var img = v.ahead.get(url); return img && !(img.complete && !img.naturalWidth) ? img : null; }
    // a photo: its thumbnail at once, the screen-sized picture in its place as soon as the server has made it
    function photo(v, it) {
        var url = largeImage(v, it), full = asked(v, url) || fetchImage(url, 'high');
        if (v.loading !== full) { stopImage(v.loading); }
        v.loading = full;
        v.ahead.set(url, full);
        full.alt = it.Name;
        full.draggable = false;
        var ready = function () {
            if (viewer !== v || v.loading !== full) { return; }
            v.stage.replaceChildren(full);
            lookAhead(v, url);
        };
        if (full.complete && full.naturalWidth) { ready(); return; }
        // never larger than the photo itself: a small one does not grow, then shrink when the large picture arrives
        var most = it.Width && it.Height ? 'max-width: min(100%, ' + it.Width + 'px); max-height: min(100%, ' + it.Height + 'px)' : null;
        v.stage.replaceChildren(h('img', { 'class': 'pj-ph-low', alt: it.Name, draggable: 'false', fetchpriority: 'high', style: most, src: thumbnail(it) }));
        full.onload = ready;
        full.onerror = function () { v.ahead.delete(url); };
    }
    // once the photo shown is there, its neighbours are asked for: the arrows and the slideshow then wait for nothing
    function lookAhead(v, url) {
        var media = mediaOf(v), keep = new Map([[url, v.loading]]);
        [1, -1].forEach(function (by) {
            var it = media[(v.index + by + media.length) % media.length];
            if (!it || it === media[v.index] || it.Type === 'Video') { return; }
            var near = largeImage(v, it);
            if (!keep.has(near)) { keep.set(near, asked(v, near) || fetchImage(near, 'low')); }
        });
        // the pictures further away are let go: a long slideshow does not hold them all
        v.ahead.forEach(function (img, key) { if (!keep.has(key)) { stopImage(img); } });
        v.ahead = keep;
    }
    // the file itself, as it is (no transcoding): a format the browser cannot read is left to jellyfin-web's player
    function player(v, it) {
        var c = client(), tag = it.ImageTags && it.ImageTags.Primary;
        var video = h('video', { controls: true, playsinline: true, preload: 'metadata', 'aria-label': it.Name, poster: tag ? largeImage(v, it) : null,
            src: c.getUrl('Videos/' + it.Id + '/stream', { static: true, mediaSourceId: it.Id, ApiKey: c.accessToken() }) });
        video.addEventListener('ended', function () { if (viewer === v && v.timer) { step(1); } });
        video.addEventListener('error', function () {
            if (viewer !== v || !video.isConnected) { return; }
            v.stage.replaceChildren(h('div', { 'class': 'pj-ph-unplayable' }, [h('p', { text: 'Ce navigateur ne lit pas ce format ici.' }),
                h('a', { 'class': 'pj-ph-btn pj-ph-main', href: detailsHref(it.Id) }, [icon('play_arrow'), 'Lire dans Jellyfin'])]));
        });
        if (v.timer) { video.autoplay = true; }
        return video;
    }
    function describe(it) {
        var v = viewer, full = v.details.get(it.Id) || it, rows = [];
        var row = function (label, value) { if (value) { rows.push(h('dt', { text: label }), h('dd', {}, value)); } };
        var chips = function (words) { return words && words.length ? h('div', { 'class': 'pj-ph-words' }, words.map(function (w) { return h('span', { 'class': 'pj-ph-chip', text: w }); })) : null; };
        var members = v.people.get(it.Id);
        row('Personnes', members && members.length ? h('div', { 'class': 'pj-ph-people' }, members.map(function (p) {
            return personChip(p, { href: v.s.homeId ? personHref(v.s.homeId, p.Name) : '#/search?query=' + encodeURIComponent(p.Name) });
        })) : null);
        row('Date', day(full.PremiereDate));
        if (full.Type === 'Video') { row('Durée', length(full.RunTimeTicks)); }
        row('Étiquettes', chips(full.Tags));
        row('Genres', (full.Genres || []).join(', '));
        row('Studio', (full.Studios || []).map(function (x) { return x.Name; }).join(', '));
        row('Note', full.CommunityRating ? '★ ' + nf(Math.round(full.CommunityRating * 10) / 10) : '');
        row('Appareil', [full.CameraMake, full.CameraModel].filter(Boolean).join(' '));
        // the file's own name, never the folders of the server
        row('Fichier', [full.Path ? full.Path.split(/[\\/]/).pop() : '', full.Width && full.Height ? full.Width + ' × ' + full.Height : ''].filter(Boolean).join(' · '));
        v.panel.replaceChildren(h('h2', { text: full.Name }), full.Overview ? h('p', { text: full.Overview }) : '', h('dl', {}, rows),
            h('a', { 'class': 'pj-ph-btn', href: detailsHref(full.Id) }, [icon('info'), 'Fiche Jellyfin']));
    }
    // the viewer takes the keyboard (window capture, before jellyfin-web's own shortcuts)
    window.addEventListener('keydown', function (ev) {
        var v = viewer;
        if (!v || ev.ctrlKey || ev.metaKey || ev.altKey) { return; }
        var done = true;
        if (ev.key === 'Escape') { closeViewer(); }
        else if (ev.key === 'ArrowRight') { step(1); }
        else if (ev.key === 'ArrowLeft') { step(-1); }
        else if (ev.key === ' ' && !/BUTTON|^A$|VIDEO/.test(ev.target.tagName)) {
            // space plays or pauses the video shown, else the slideshow
            var video = v.stage.querySelector('video');
            if (!video) { slideshow(!v.timer); } else if (video.paused) { video.play().catch(function () { /* unreadable */ }); } else { video.pause(); }
        }
        else if (ev.key === 'Tab') {
            var all = Array.prototype.slice.call(v.box.querySelectorAll('button, a[href], video'));
            var at = all.indexOf(document.activeElement);
            all[(at + (ev.shiftKey ? -1 : 1) + all.length) % all.length].focus();
        } else { done = false; }
        if (done) { ev.preventDefault(); ev.stopPropagation(); }
        else if (ev.key !== 'Enter' && ev.key !== ' ') { ev.stopPropagation(); }
    }, true);

    // ---------- jellyfin-web's person page: their albums, photos and videos ----------
    function personPage() {
        var page = currentPage(), id = /^#\/details\?/.test(location.hash) ? params().get('id') : null;
        if (!page || !id || !page.classList.contains('itemDetailPage')) { return; }
        if (page.__pjPhPerson === id) { return; }
        page.__pjPhPerson = id;
        page.querySelectorAll('.pj-ph-appears').forEach(function (n) { n.remove(); });
        get('Items/' + id).then(function (person) {
            var here = function () { return page.__pjPhPerson === id; };
            if (person.Type !== 'Person' || !here()) { return null; }
            return cast('Items', { person: person.Name }).then(function (found) {
                if (!here() || !found.Ids.length) { return null; }
                // the next pages come while this one is on screen: its mark is not seen from another page
                var paged = linked({ run: 0 }, found, 'Albums photo', ' d\u2019albums');
                return paged.first.then(function () {
                    if (!here() || paged.none()) { return; }
                    (page.querySelector('.detailPageContent') || page.querySelector('.detailPagePrimaryContent') || page).appendChild(h('div', { 'class': 'pj-ph pj-ph-appears' }, paged.parts));
                });
            });
        }).catch(function (e) { warn('person', e); });
    }

    // ---------- while a screen is on its way ----------
    // jellyfin-web's own page stays unseen until ours is shown or the address proves not to be a photo one (CSS,
    // html.pj-ph-wait), or it would show for a moment. Decided before the next paint. Never for longer than VEIL_MAX
    var VEIL_MAX = 8000, veiled = { hash: '', at: 0 };
    function coming() {
        if (!route() || ignored.has(location.hash)) { return false; }
        var there = Array.prototype.some.call(document.querySelectorAll('.page:not(.hide) .pj-ph'), function (r) {
            var s = r.parentElement.__pjPh;
            return !!s && s.root === r && s.hash === location.hash && !r.hidden;
        });
        return !there && themed();
    }
    function veil() {
        var wanted = coming();
        if (!wanted) { veiled.hash = ''; }
        else if (veiled.hash !== location.hash) { veiled = { hash: location.hash, at: Date.now() }; setTimeout(veil, VEIL_MAX + 50); }
        return document.documentElement.classList.toggle('pj-ph-wait', wanted && Date.now() - veiled.at < VEIL_MAX);
    }
    // jellyfin-web's page of the address being waited for is there, and our screen is not yet in it
    function ready() {
        var page = currentPage(), r = route();
        if (!page || !r || !client() || (page.__pjPh && page.__pjPh.hash === location.hash)) { return false; }
        // a list page: only once it said it shows this address
        return r.kind === 'library' ? page.id === 'homevideos' : page.__pjPhView === location.hash && !!page.querySelector('.alphaPicker');
    }

    // ---------- run ----------
    var scheduled = null, soon = false;
    function run() {
        scheduled = null; soon = false;
        try { screens(); personPage(); } finally { followBar(); veil(); }
    }
    function screens() {
        var page = currentPage();
        if (viewer && viewer.hash !== location.hash) { closeViewer(); }
        if (!page || !client() || !themed()) { return; }
        var r = route(), host = null;
        if (r && r.kind === 'library' && page.id === 'homevideos') { host = page; }
        // jellyfin-web's list page, once it shows this address (the page being left stays shown for a moment)
        if (r && r.kind === 'album' && page.querySelector('.alphaPicker') && (!page.__pjPhView || page.__pjPhView === location.hash)) { host = page; }
        // a page jellyfin-web uses again for a view we leave alone: give it back
        if (page.__pjPh && page.__pjPh.hash !== location.hash) { drop(page.__pjPh); }
        if (host && !ignored.has(location.hash) && (!host.__pjPh || !host.contains(host.__pjPh.root))) { build(host, r); }
    }
    // while the library's screen shows, the app bar's second row (stock sort, filters and page arrows) acts on nothing
    // visible: it goes, and the page moves up with it
    function followBar() {
        var page = currentPage();
        document.documentElement.classList.toggle('pj-ph-libon', !!(page && page.__pjPh && page.__pjPh.route.kind === 'library' && page.__pjPh.hash === location.hash));
    }
    // changes are gathered for a moment, except when a screen waits for the page that just arrived
    function schedule(waiting) {
        if (soon) { return; }
        if (waiting && ready()) { clearTimeout(scheduled); soon = true; scheduled = setTimeout(run, 0); }
        else if (!scheduled) { scheduled = setTimeout(run, 120); }
    }
    window.addEventListener('hashchange', function () { closeViewer(); veil(); schedule(); });
    document.addEventListener('viewshow', function (ev) { if (ev.target && ev.target.classList) { ev.target.__pjPhView = location.hash; } schedule(veil()); }, true);
    new MutationObserver(function (records) {
        var waiting = veil();   // at once: this runs before the new content is painted
        // our own additions do not count
        for (var i = 0; i < records.length; i++) {
            var t = records[i].target;
            if (!(t.closest && t.closest('.pj-ph, .pj-ph-viewer'))) { schedule(waiting); return; }
        }
    }).observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });
    veil();
    schedule();
})();
