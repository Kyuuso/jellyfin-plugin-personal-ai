// The yearly summary. Everything is counted here, in the local time of the browser, and drawn on a canvas.
(() => {
    'use strict';
    // The profile can ask for this twice before it arrives. The second time changes nothing, so that there is one of everything.
    if (window.PersonalAIWrapped) return;
    const get = (value, key) => value?.[key] ?? value?.[key[0].toLowerCase() + key.slice(1)];
    const plain = text => String(text ?? '').normalize('NFD').replace(/\p{M}/gu, '').toLowerCase().replace(/[^\p{L}\p{N}]+/gu, ' ').trim();
    const sum = (list, pick) => list.reduce((total, item) => total + pick(item), 0);
    const by = (list, pick) => {
        const groups = new Map();
        for (const item of list) {
            const key = pick(item);
            if (groups.has(key)) groups.get(key).push(item); else groups.set(key, [item]);
        }
        return groups;
    };
    const DAY = 86400000;

    function read(row) {
        const type = get(row, 'Type');
        const show = type === 'Episode';
        const id = get(row, show ? 'SeriesItem' : 'Item');
        const title = get(row, 'Title') || '';
        const name = show ? get(row, 'Series') || title : title;
        return {
            type, title, name, id: id || null, group: get(row, 'Group'), start: new Date(get(row, 'Start')), seconds: get(row, 'Seconds') || 0,
            runtime: get(row, 'Runtime') || 0, finished: !!get(row, 'Finished'), genres: get(row, 'Genres') || [], artist: get(row, 'Artist') || '',
            ids: Object.entries(get(row, 'ProviderIds') || {}).map(([key, value]) => key.toLowerCase() + '=' + value),
            part: get(row, 'Episode') == null ? plain(title) : (get(row, 'Season') ?? '') + 'x' + get(row, 'Episode'),
            // The year of a series does not come in its episodes.
            key: plain(name) + '|' + (type === 'Movie' ? get(row, 'Year') ?? '' : show ? '' : plain(get(row, 'Artist')))
        };
    }

    // The same title can come from two servers: first by its Jellyfin ID, then by the IDs of other services, and then by its name.
    function titles(rows) {
        const found = [];
        const known = new Map();
        // The titles of each name, filled in once the IDs have been looked at.
        const names = new Map();
        for (const row of rows) {
            const keys = [...(row.id ? ['jellyfin=' + row.id] : []), ...row.ids];
            const hits = [...new Set(keys.map(key => known.get(key)).filter(Boolean))];
            const title = hits[0] || { rows: [], keys: new Set(), names: new Set(), order: found.length };
            if (!hits.length) found.push(title);
            for (const other of hits.slice(1)) join(title, other);
            title.rows.push(row);
            title.names.add(row.key);
            for (const key of keys) { title.keys.add(key); known.set(key, title); }
        }
        function join(title, other) {
            title.rows.push(...other.rows);
            for (const key of other.keys) { title.keys.add(key); known.set(key, title); }
            // Its names go with it, so that a row with one of them still finds it.
            for (const name of other.names) { title.names.add(name); names.get(name)?.add(title); }
            other.rows = [];
        }
        // Different IDs of one service mean different titles, even with the same name. The one of Jellyfin is another when
        // the file of a film or of a song changes, and a song can be in two albums, so there the name decides.
        // A series has no year to tell it from another with the same name.
        const series = rows.some(row => row.type === 'Episode');
        const clash = (a, b) => [...a.keys].some(key => {
            const service = key.slice(0, key.indexOf('=') + 1);
            return (series || service !== 'jellyfin=') && !b.keys.has(key) && [...b.keys].some(other => other.startsWith(service));
        });
        for (const title of found.filter(t => t.rows.length)) for (const name of title.names) names.set(name, (names.get(name) || new Set()).add(title));
        for (const all of names.values()) {
            const same = [...all].filter(t => t.rows.length).sort((a, b) => a.order - b.order);
            const sure = [];
            for (const title of same.filter(t => t.keys.size)) {
                if (!title.rows.length) continue;
                const match = sure.filter(t => t !== title && !clash(t, title));
                if (match.length === 1) join(match[0], title); else if (!sure.includes(title)) sure.push(title);
            }
            const loose = same.filter(t => t.rows.length && !t.keys.size);
            const target = sure.length === 1 ? sure[0] : loose[0];
            for (const title of loose) if (title !== target) join(target, title);
        }
        return found.filter(t => t.rows.length).map(title => {
            const list = title.rows.sort((a, b) => a.start - b.start);
            const linked = list.filter(r => r.id);
            const shown = (linked.length ? linked : list).at(-1);
            return { rows: list, name: shown.name, artist: shown.artist, items: [...new Set(linked.map(r => r.id))],
                seconds: sum(list, r => r.seconds), times: new Set(list.map(r => r.group)).size, last: list.at(-1).start };
        });
    }

    // Between a tenth and nine tenths, and never finished.
    function half(rows) {
        if (rows.some(r => r.finished)) return false;
        const best = Math.max(...[...by(rows, r => r.group).values()].map(g => sum(g, r => r.seconds) / (g.find(r => r.runtime)?.runtime || Infinity)));
        return best >= .1 && best <= .9;
    }

    function stats(data, now = new Date()) {
        const year = get(data, 'Year');
        const rows = (get(data, 'Rows') || []).map(read);
        const all = rows.filter(r => r.start.getFullYear() === year);
        // The rows bring a day more on each side, which also tells what was finished.
        const other = [...rows.filter(r => r.start.getFullYear() !== year && r.finished), ...(get(data, 'Finished') || []).map(read)];
        const visible = new Set(get(data, 'Visible') || []);
        const cover = title => title.items.find(id => visible.has(id)) || null;
        const most = (a, b) => b.seconds - a.seconds || a.name.localeCompare(b.name);
        const often = (a, b) => b.times - a.times || most(a, b);
        const video = all.filter(r => r.type !== 'Audio');
        // What was finished in another year only counts to know that it was finished.
        const seen = type => titles([...all, ...other].filter(r => r.type === type)).map(title => {
            const inside = title.rows.filter(r => r.start.getFullYear() === year);
            return { ...title, every: title.rows, rows: inside, last: inside.at(-1)?.start, seconds: sum(inside, r => r.seconds), times: new Set(inside.map(r => r.group)).size, cover: cover(title) };
        }).filter(title => title.rows.length);
        const films = seen('Movie').sort(often);
        const shows = seen('Episode').map(s => ({ ...s, episodes: new Set(s.rows.map(r => r.part)).size })).sort(most);
        const songs = titles(all.filter(r => r.type === 'Audio')).map(s => ({ ...s, cover: cover(s) })).sort(often);

        const day = r => r.start.getFullYear() + '-' + r.start.getMonth() + '-' + r.start.getDate();
        const days = [...by(video, day).values()].map(rows => ({ date: rows[0].start, seconds: sum(rows, r => r.seconds),
            names: [...by(rows, r => r.name)].sort((a, b) => sum(b[1], r => r.seconds) - sum(a[1], r => r.seconds)).map(([name]) => name) }))
            .sort((a, b) => b.seconds - a.seconds || a.date - b.date);
        const night = video.filter(r => r.start.getHours() < 6);
        const genres = new Map();
        let labelled = 0;
        for (const title of [...films, ...shows]) {
            // One list for each title, the one of the library if there is one.
            const list = (title.rows.findLast(r => r.id && r.genres.length) || title.rows.findLast(r => r.genres.length))?.genres;
            if (!list) continue;
            labelled++;
            for (const name of new Set(list)) genres.set(name, (genres.get(name) || 0) + title.seconds);
        }
        const old = title => now - title.rows.at(-1).start > 30 * DAY;
        const unfinished = [
            ...films.filter(f => old(f) && half(f.every)),
            ...shows.filter(s => old(s)).map(s => ({ ...s, left: [...by(s.every, r => r.part).values()].filter(half).length })).filter(s => s.left)
        ].sort((a, b) => b.last - a.last);
        const artists = [...by(songs.filter(s => s.artist), s => plain(s.artist)).values()]
            .map(list => ({ name: list[0].artist, seconds: sum(list, s => s.seconds), times: sum(list, s => s.times) })).sort(often);
        const ranking = get(data, 'Ranking');
        const themes = get(data, 'Themes') || {};
        return {
            name: get(data, 'Name') || '', year, first: all.length ? new Date(Math.min(...all.map(r => +r.start))) : null,
            seconds: sum(video, r => r.seconds), films, shows, songs, artists, music: sum(songs, s => s.seconds),
            marathon: days[0] || null, night: { times: new Set(night.map(r => r.group)).size, seconds: sum(night, r => r.seconds),
                latest: night.reduce((a, r) => !a || minutes(r) > minutes(a) ? r : a, null) },
            genres: [...genres].map(([name, seconds]) => ({ name, seconds })).sort(most), labelled, unfinished,
            ranking: ranking ? { hours: get(ranking, 'Hours'), place: get(ranking, 'Place') } : null,
            // Only what can be played now: the songs, the most listened first, and then the theme songs of what was seen the most.
            tracks: [...songs.map(s => s.cover), ...[...shows, ...films].map(title => themes[title.cover])].filter(Boolean)
        };
    }
    const minutes = row => row.start.getHours() * 60 + row.start.getMinutes();

    // The first three, and the ones around the user.
    function places(ranking) {
        const list = [];
        ranking.hours.forEach((hours, index) => {
            const place = index + 1;
            if (place <= 3 || Math.abs(place - ranking.place) <= 2 || ranking.hours.length <= 8) list.push({ place, hours, you: place === ranking.place });
        });
        return list;
    }

    const number = (value, digits = 0) => value.toLocaleString('es', { maximumFractionDigits: digits, useGrouping: 'always' });
    const count = (value, one, many) => number(value) + ' ' + (value === 1 ? one : many);
    function hours(seconds) {
        const value = seconds / 3600;
        const text = number(value, value < 10 ? 1 : 0);
        return { text, unit: text === '1' ? 'hora' : 'horas', full: text + (text === '1' ? ' hora' : ' horas') };
    }
    // In minutes under an hour, so that a short while is never "0 horas".
    function lasted(seconds) {
        const minutes = Math.round(seconds / 60);
        return minutes < 60 ? count(seconds && Math.max(1, minutes), 'minuto', 'minutos') : hours(seconds).full;
    }
    const and = list => list.length > 1 ? list.slice(0, -1).join(', ') + ' y ' + list.at(-1) : list[0];
    const date = (value, options) => value.toLocaleDateString('es', options);

    const W = 1080, H = 1920, M = 90, INK = '#fff', SOFT = 'rgba(255,255,255,.74)';
    const FONT = '"Noto Sans","Segoe UI",Roboto,"Helvetica Neue",Arial,sans-serif';

    function cut(c, text, width) {
        if (c.measureText(text).width <= width) return text;
        const letters = [...text];
        let low = 0, high = letters.length;
        while (low < high) {
            const middle = (low + high + 1) >> 1;
            if (c.measureText(letters.slice(0, middle).join('').trimEnd() + '…').width <= width) low = middle; else high = middle - 1;
        }
        return letters.slice(0, low).join('').trimEnd() + '…';
    }

    // Writes a text that always fits: smaller first, then on more lines, and then cut. Returns where it ends.
    function put(c, text, x, y, { size, least = size * .62, width = W - M - x, lines = 1, weight = 800, color = INK, align = 'left' }) {
        const words = String(text).replace(/\s+/g, ' ').trim().slice(0, 400).split(' ');
        let rows;
        for (; ; size -= 2) {
            c.font = `${weight} ${size}px ${FONT}`;
            rows = [];
            for (const word of words) {
                const longer = rows.length ? rows.at(-1) + ' ' + word : word;
                if (rows.length && c.measureText(longer).width <= width) rows[rows.length - 1] = longer; else rows.push(word);
            }
            if (rows.length <= lines && rows.every(row => c.measureText(row).width <= width) || size <= least) break;
        }
        if (rows.length > lines) rows = [...rows.slice(0, lines - 1), rows.slice(lines - 1).join(' ')];
        c.fillStyle = color;
        c.textAlign = align;
        c.textBaseline = 'alphabetic';
        for (const row of rows) {
            y += size * 1.14;
            c.fillText(cut(c, row, width), x, y - size * .24);
        }
        return y;
    }

    // Square where the browser is too old for round corners.
    const round = (c, x, y, width, height, radius) => c.roundRect ? c.roundRect(x, y, width, height, radius) : c.rect(x, y, width, height);

    function box(c, x, y, width, height, radius, color) {
        c.fillStyle = color;
        c.beginPath();
        round(c, x, y, width, height, radius);
        c.fill();
    }

    function picture(c, image, name, x, y, width, height, accent) {
        c.save();
        c.beginPath();
        round(c, x, y, width, height, 22);
        c.clip();
        if (image) {
            const scale = Math.max(width / image.width, height / image.height);
            c.drawImage(image, x + (width - image.width * scale) / 2, y + (height - image.height * scale) / 2, image.width * scale, image.height * scale);
        } else {
            c.fillStyle = accent;
            c.fillRect(x, y, width, height);
            const letter = ([...plain(name)][0] || '·').toUpperCase();
            c.fillStyle = 'rgba(0,0,0,.55)';
            c.textAlign = 'center';
            c.textBaseline = 'middle';
            c.font = `900 ${Math.min(width, height) * .5}px ${FONT}`;
            c.fillText(letter, x + width / 2, y + height / 2);
        }
        c.restore();
    }

    // Name, detail and a small cover for each one.
    function list(c, items, images, y, accent, height = 170) {
        for (const item of items) {
            const picturewidth = item.square ? height - 30 : (height - 30) * 2 / 3;
            picture(c, images.get(item.cover), item.name, M, y, picturewidth, height - 30, accent);
            const x = M + picturewidth + 36;
            const end = put(c, item.name, x, y + (item.detail ? 6 : 30), { size: 46, least: 38, weight: 700 });
            if (item.detail) put(c, item.detail, x, end + 4, { size: 36, least: 30, weight: 500, color: SOFT });
            y += height;
        }
        return y;
    }

    function screens(s, { first = false } = {}) {
        const pages = [];
        // "split" is the height where the second half begins, which goes beside the first one on a television.
        const page = (key, background, accent, alt, split, draw, covers = []) => pages.push({ key, background, accent, alt, split, draw, covers });
        const total = hours(s.seconds);
        const since = first && s.first?.getMonth() > 0 ? 'Cuenta desde ' + date(s.first, { month: 'long' }) + '.' : '';

        page('intro', '#1b1036', '#c792ea', `Wrapped ${s.year} de ${s.name}.${since && ' ' + since}`, 1390, (c, _, accent) => {
            put(c, String(s.year).slice(0, 2), M - 14, 330, { size: 560, weight: 900, color: accent });
            put(c, String(s.year).slice(2), M - 14, 810, { size: 560, weight: 900, color: accent });
            const end = put(c, s.name, M, 1420, { size: 104, least: 60, lines: 2, weight: 800 });
            put(c, 'Esto es lo que has visto y escuchado.' + (since ? ' ' + since : ''), M, end + 14, { size: 46, lines: 2, weight: 500, color: SOFT });
        });

        if (s.seconds >= 3600) {
            // Counted with the hours that the screen shows, so that the two never disagree.
            const h = s.seconds / 3600, whole = Math.round(h);
            const like = whole >= 152 ? `El Apolo 11 tardó 76 horas en llegar a la Luna. Te habría dado tiempo a ir ${number(Math.floor(whole / 76))} veces.`
                : whole >= 76 ? 'El Apolo 11 tardó 76 horas en llegar a la Luna. Te habría dado tiempo a ir.'
                : h >= 2.25 ? `Es lo mismo que ${number(h / 1.5)} partidos de fútbol.` : 'Más o menos, un partido de fútbol.';
            page('time', '#00303d', '#54d6ff', `Has visto ${total.full}. ${like}`, 970, (c, _, accent) => {
                put(c, 'Has visto', M, 420, { size: 76, weight: 700 });
                put(c, total.text, M - 10, 510, { size: 420, least: 200, weight: 900, color: accent });
                put(c, total.unit + ' de películas y series', M, 1010, { size: 76, lines: 2, weight: 700 });
                put(c, like, M, 1270, { size: 56, lines: 4, weight: 500, color: SOFT });
            });
        }

        const show = s.shows[0];
        if (show?.episodes >= 3) page('show', '#3a0d2c', '#ff8fc8', `Tu serie del año: ${show.name}. ${lasted(show.seconds)}, ${count(show.episodes, 'capítulo', 'capítulos')}.`, 1360,
            (c, images, accent) => {
                put(c, 'Tu serie del año', M, 260, { size: 64, weight: 700, color: accent });
                picture(c, images.get(show.cover), show.name, M, 380, 640, 960, accent);
                const end = put(c, show.name, M, 1390, { size: 100, least: 62, lines: 2, weight: 900 });
                put(c, `${lasted(show.seconds)} · ${count(show.episodes, 'capítulo', 'capítulos')}`, M, end + 14, { size: 54, weight: 500, color: SOFT });
            }, [show.cover]);

        if (s.films.length >= 3) {
            const top = s.films.slice(0, 5).map(f => ({ ...f, detail: lasted(f.seconds) + (f.times > 1 ? ` · ${f.times} veces` : '') }));
            page('films', '#431407', '#ffab73', `${count(s.films.length, 'película', 'películas')}. Las más vistas: ${top.map(f => f.name).join(', ')}.`, 720, (c, images, accent) => {
                put(c, number(s.films.length), M - 8, 230, { size: 300, weight: 900, color: accent });
                put(c, 'películas distintas', M, 560, { size: 76, weight: 700 });
                put(c, 'Las que más has visto', M, 740, { size: 46, weight: 500, color: SOFT });
                list(c, top, images, 840, accent, 186);
            }, top.map(f => f.cover));
        }

        if (s.marathon?.seconds >= 3 * 3600) {
            const day = date(s.marathon.date, { weekday: 'long', day: 'numeric', month: 'long' });
            const names = s.marathon.names.slice(0, 3);
            page('marathon', '#3d2c00', '#ffd45e', `Tu maratón: ${hours(s.marathon.seconds).full} el ${day}. ${names.join(', ')}.`, 880, (c, _, accent) => {
                put(c, 'Tu maratón fue el', M, 300, { size: 64, weight: 700, color: accent });
                put(c, day, M, 400, { size: 128, least: 80, lines: 3, weight: 900 });
                put(c, hours(s.marathon.seconds).full, M, 900, { size: 190, least: 120, weight: 900, color: accent });
                let y = put(c, 'Ese día viste', M, 1220, { size: 46, weight: 500, color: SOFT }) + 14;
                for (const name of names) y = put(c, name, M, y, { size: 60, least: 46, weight: 700 }) + 10;
                if (s.marathon.names.length > 3) put(c, 'y ' + number(s.marathon.names.length - 3) + ' más', M, y, { size: 46, weight: 500, color: SOFT });
            });
        }

        if (s.night.times >= 3) {
            const last = s.night.latest;
            page('night', '#0b1238', '#a9bcff', `Búho nocturno: ${number(s.night.times)} reproducciones entre las 0:00 y las 6:00, ${lasted(s.night.seconds)}.`, 900, (c, _, accent) => {
                c.fillStyle = accent;
                c.beginPath(); c.arc(790, 470, 190, 0, 7); c.fill();
                c.fillStyle = '#0b1238';
                c.beginPath(); c.arc(700, 410, 180, 0, 7); c.fill();
                put(c, 'Búho nocturno', M, 760, { size: 122, least: 90, weight: 900 });
                put(c, `Entre las 0:00 y las 6:00 le diste a reproducir ${number(s.night.times)} veces. En total, ${lasted(s.night.seconds)}.`, M, 930, { size: 60, lines: 5, weight: 500 });
                if (!last) return;
                const at = last.start.toLocaleTimeString('es', { hour: 'numeric', minute: '2-digit' });
                put(c, 'Lo más tarde que empezaste algo', M, 1390, { size: 46, weight: 500, color: SOFT });
                const end = put(c, at, M, 1450, { size: 140, weight: 900, color: accent });
                put(c, last.name, M, end, { size: 50, least: 42, weight: 700 });
            });
        }

        if (s.labelled >= 5 && s.genres.length) {
            const top = s.genres.slice(0, 6);
            page('genre', '#06301f', '#63e6a6', `Tu género favorito: ${top[0].name}. ${top.map(g => g.name + ', ' + lasted(g.seconds)).join('; ')}.`, 790, (c, _, accent) => {
                put(c, 'Tu género favorito', M, 260, { size: 64, weight: 700, color: accent });
                put(c, top[0].name, M, 350, { size: 170, least: 84, lines: 2, weight: 900 });
                let y = 820;
                for (const genre of top) {
                    const time = lasted(genre.seconds);
                    c.font = `600 42px ${FONT}`;
                    const room = c.measureText(time).width;
                    put(c, genre.name, M, y, { size: 48, least: 40, weight: 700, width: W - 2 * M - room - 40 });
                    put(c, time, W - M, y + 4, { size: 42, weight: 600, color: SOFT, align: 'right', width: 400 });
                    box(c, M, y + 72, W - 2 * M, 26, 13, 'rgba(255,255,255,.13)');
                    box(c, M, y + 72, Math.max(26, (W - 2 * M) * genre.seconds / top[0].seconds), 26, 13, accent);
                    y += 156;
                }
            });
        }

        if (s.unfinished.length) {
            const top = s.unfinished.slice(0, 5).map(u => ({ ...u, detail: u.left ? count(u.left, 'capítulo a medias', 'capítulos a medias') : 'Película' }));
            page('unfinished', '#33190f', '#f6b48f', `A medias: ${s.unfinished.map(u => u.name).slice(0, 5).join(', ')}.`, 735, (c, images, accent) => {
                put(c, 'A medias', M, 260, { size: 150, weight: 900, color: accent });
                put(c, s.unfinished.length === 1 ? 'Empezaste esto y ahí sigue, esperándote.' : `Empezaste ${count(s.unfinished.length, 'título', 'títulos')} y ahí siguen, esperándote.`,
                    M, 460, { size: 56, lines: 3, weight: 500 });
                list(c, top, images, 760, accent, 206);
            }, top.map(u => u.cover));
        }

        if (s.songs.length >= 5) {
            const top = s.songs.slice(0, 5).map(x => ({ ...x, square: true, detail: [x.artist, count(x.times, 'vez', 'veces')].filter(Boolean).join(' · ') }));
            const time = count(Math.round(s.music / 60), 'minuto', 'minutos');
            // Songs can come without the name of who sings them.
            const made = [count(s.songs.length, 'canción', 'canciones'), s.artists.length && count(s.artists.length, 'artista', 'artistas')].filter(Boolean);
            page('music', '#3d0a22', '#ff86ad', `Tu música: ${and([time, ...made])}. ` +
                `Las que más: ${top.map(x => x.name).join(', ')}.`, 955, (c, images, accent) => {
                put(c, 'Tu música', M, 240, { size: 64, weight: 700, color: accent });
                put(c, number(Math.round(s.music / 60)), M - 6, 310, { size: 250, least: 150, weight: 900 });
                put(c, and(['minutos', ...made]), M, 610, { size: 54, lines: 2, weight: 500 });
                if (s.artists[0]) {
                    put(c, 'A quien más escuchaste', M, 770, { size: 42, weight: 500, color: SOFT });
                    put(c, s.artists[0].name, M, 820, { size: 84, least: 54, weight: 900, color: accent });
                }
                list(c, top, images, 980, accent, 160);
            }, top.map(x => x.cover));
        }

        // Without anything to count, everybody would be the first one.
        if (s.ranking && s.seconds) {
            const rows = places(s.ranking);
            const most = Math.max(...s.ranking.hours, .1);
            const own = s.ranking.hours[s.ranking.place - 1];
            // Its own hours are written as on the other screens. The server sends them rounded, and counts the year in its
            // own time zone, so the ones of here are only used when both agree, and when they leave the list in order.
            const figure = value => value < 10 ? Math.round(value * 10) / 10 : Math.round(value);
            const here = s.seconds / 3600, above = s.ranking.hours[s.ranking.place - 2] ?? Infinity, below = s.ranking.hours[s.ranking.place] ?? 0;
            const mine = Math.abs(here - own) < .06 && figure(above) >= figure(here) && figure(here) >= figure(below) ? s.seconds : own * 3600;
            const shown = hours(mine).text === '0' ? lasted(mine) : hours(mine).full;
            page('ranking', '#1d1346', '#c9adff', `Clasificación: puesto ${s.ranking.place} de ${s.ranking.hours.length}, con ${shown}.`, 870, (c, _, accent) => {
                put(c, 'En este servidor vas', M, 260, { size: 64, weight: 700 });
                put(c, number(s.ranking.place) + '.º', M - 8, 340, { size: 320, least: 200, weight: 900, color: accent });
                put(c, `de ${number(s.ranking.hours.length)} personas, por horas de películas y series`, M, 700, { size: 50, lines: 2, weight: 500, color: SOFT });
                let y = 900, before = 0;
                for (const row of rows) {
                    if (row.place !== before + 1) {
                        for (let i = 0; i < 3; i++) box(c, M + 20 + i * 26, y + 10, 10, 10, 5, SOFT);
                        y += 44;
                    }
                    before = row.place;
                    const wide = W - 2 * M, bar = Math.max(14, wide * row.hours / most), top = y;
                    box(c, M, y, wide, 88, 20, 'rgba(255,255,255,.09)');
                    box(c, M, y, bar, 88, 20, row.you ? accent : 'rgba(201,173,255,.3)');
                    if (row.you) {
                        c.strokeStyle = accent;
                        c.lineWidth = 5;
                        c.beginPath(); round(c, M, y, wide, 88, 20); c.stroke();
                    }
                    // The own bar is light: the words are dark over it and white beside it, wherever it ends.
                    const write = (text, x, at, options) => {
                        if (!row.you) return put(c, text, x, at, options);
                        for (const over of [true, false]) {
                            c.save();
                            c.beginPath();
                            if (!over) c.rect(0, top, W, 88);
                            round(c, M, top, bar, 88, 20);
                            c.clip(over ? 'nonzero' : 'evenodd');
                            put(c, text, x, at, { ...options, color: over ? '#1d1346' : INK });
                            c.restore();
                        }
                    };
                    write(number(row.place) + '.º' + (row.you ? '  Tú' : ''), M + 28, y + 14, { size: 48, weight: row.you ? 900 : 700, width: 400 });
                    write(row.you ? shown : hours(row.hours * 3600).full, W - M - 28, y + 18, { size: 42, weight: 700, align: 'right', width: 420 });
                    y += 104;
                }
            });
        }

        const facts = [
            s.seconds >= 60 && [lasted(s.seconds), 'de películas y series'],
            s.films.length && [count(s.films.length, 'película', 'películas'), s.films[0].name],
            show && [count(sum(s.shows, x => x.episodes), 'capítulo', 'capítulos'), show.name],
            s.genres.length && s.labelled >= 5 && [s.genres[0].name, 'género favorito'],
            s.songs.length && [count(Math.round(s.music / 60), 'minuto de música', 'minutos de música'), s.artists[0]?.name || s.songs[0].name],
            s.ranking && s.seconds && [`Puesto ${s.ranking.place} de ${s.ranking.hours.length}`, 'en este servidor']
        ].filter(Boolean);
        const wall = [...new Set([...s.shows.slice(0, 3), ...s.films.slice(0, 3)].sort((a, b) => b.seconds - a.seconds).map(x => x.cover).filter(Boolean))].slice(0, 3);
        page('summary', '#1b1036', '#c792ea', `Resumen de ${s.year}: ${facts.map(f => f.join(', ')).join('. ') || 'sin datos'}.`, images => wall.some(id => images.get(id)) ? 930 : 440, (c, images, accent) => {
            put(c, 'Tu ' + s.year, M, 220, { size: 170, weight: 900, color: accent });
            let y = 470;
            const shown = wall.filter(id => images.get(id));
            shown.forEach((id, i) => picture(c, images.get(id), '', M + i * 310, y, 280, 420, accent));
            if (shown.length) y += 480;
            if (!facts.length) put(c, 'Este año no hay nada apuntado.', M, y, { size: 60, lines: 3, weight: 500 });
            const step = Math.min(200, (H - 110 - y) / Math.max(1, facts.length));
            for (const [big, small] of facts) {
                const end = put(c, big, M, y, { size: Math.min(74, step * .5), least: 44, weight: 800 });
                put(c, small, M, end, { size: Math.min(42, step * .28), least: 30, weight: 500, color: SOFT });
                y += step;
            }
        }, wall);
        return pages;
    }

    const heading = (c, s, x, y, right) => {
        put(c, 'Wrapped ' + s.year, x, y, { size: 40, weight: 700, color: SOFT, width: 340 });
        put(c, s.name, right, y, { size: 40, least: 38, weight: 700, color: SOFT, align: 'right', width: 520 });
    };

    function paint(canvas, page, images, s) {
        canvas.width = W;
        canvas.height = H;
        const c = canvas.getContext('2d');
        c.fillStyle = page.background || '#0c0a12';
        c.fillRect(0, 0, W, H);
        // The ones of a link are already drawn.
        if (!page.draw) {
            const whole = images.get(page.covers[0]);
            if (whole) c.drawImage(whole, 0, 0, W, H); else put(c, 'No se pudo cargar esta pantalla. Vuelve a ella para intentarlo de nuevo.', M, 780, { size: 60, lines: 4, weight: 500 });
            return;
        }
        heading(c, s, M, 90, W - M);
        page.draw(c, images, page.accent);
    }

    // The same screen for a television, with its two halves side by side and as large as they fit.
    function wide(canvas, page, images, s) {
        const whole = document.createElement('canvas');
        whole.width = W;
        whole.height = H;
        const from = whole.getContext('2d', { willReadFrequently: true });
        from.fillStyle = page.background;
        from.fillRect(0, 0, W, H);
        page.draw(from, images, page.accent);
        const { data } = from.getImageData(0, 0, W, H);
        // Where something is drawn between two heights.
        const drawn = (top, bottom) => {
            const at = { left: W, top: H, right: 0, bottom: 0 };
            for (let y = top; y < bottom; y += 2) for (let x = 0; x < W; x += 2) {
                const i = (y * W + x) * 4;
                if (Math.abs(data[i] - data[0]) + Math.abs(data[i + 1] - data[1]) + Math.abs(data[i + 2] - data[2]) < 12) continue;
                at.left = Math.min(at.left, x); at.right = Math.max(at.right, x + 2);
                at.top = Math.min(at.top, y); at.bottom = Math.max(at.bottom, y + 2);
            }
            return at;
        };
        const split = typeof page.split === 'function' ? page.split(images) : page.split;
        const halves = [drawn(0, split), drawn(split, H)].filter(half => half.right > half.left);
        canvas.width = H;
        canvas.height = W;
        const c = canvas.getContext('2d'), side = 110, gap = 130, room = 850;
        c.fillStyle = page.background;
        c.fillRect(0, 0, H, W);
        heading(c, s, side, 56, H - side);
        if (!halves.length) return;
        const width = sum(halves, half => half.right - half.left);
        const scale = Math.min(1, room / Math.max(...halves.map(half => half.bottom - half.top)), (H - 2 * side - gap) / width);
        let x = (H - width * scale - gap * (halves.length - 1)) / 2;
        c.imageSmoothingQuality = 'high';
        for (const { left, top, right, bottom } of halves) {
            const w = right - left, h = bottom - top;
            c.drawImage(whole, left, top, w, h, x, 580 - h * scale / 2, w * scale, h * scale);
            x += w * scale + gap;
        }
    }

    const style = `
      .ai-wrapped{position:fixed;inset:0;z-index:99999;display:grid;grid-template-rows:auto minmax(0,1fr) auto;background:#0c0a12;color:#fff;font:16px/1.4 ${FONT};
        padding:max(10px,env(safe-area-inset-top)) max(10px,env(safe-area-inset-right)) max(10px,env(safe-area-inset-bottom)) max(10px,env(safe-area-inset-left));gap:10px;box-sizing:border-box;overscroll-behavior:contain}
      .ai-wrapped header,.ai-wrapped footer{display:flex;align-items:center;gap:10px;width:100%;max-width:600px;margin:0 auto}
      .ai-wrapped footer{justify-content:center;flex-wrap:wrap}
      .ai-wrapped .bars{display:flex;gap:5px;flex:1}
      .ai-wrapped .bars i{flex:1;height:4px;border-radius:2px;background:#ffffff40}
      .ai-wrapped .bars i.on{background:#fff}
      .ai-wrapped .stage{position:relative;display:flex;justify-content:center;align-items:center;min-height:0}
      .ai-wrapped canvas{display:block;max-width:100%;max-height:100%;border-radius:14px;animation:ai-wrapped .28s ease-out}
      .ai-wrapped button{font:inherit;color:#fff;background:#ffffff24;border:0;border-radius:999px;min-height:44px;min-width:44px;padding:0 18px;cursor:pointer}
      .ai-wrapped button:hover{background:#ffffff3d}
      .ai-wrapped button:focus-visible{outline:3px solid #54d6ff;outline-offset:2px}
      .ai-wrapped .side{position:absolute;top:0;bottom:0;width:50%;border-radius:0;background:none!important;padding:0;-webkit-tap-highlight-color:transparent}
      .ai-wrapped .side:focus-visible{outline-offset:-6px}
      .ai-wrapped .side:disabled{cursor:default}
      .ai-wrapped .back{left:0}.ai-wrapped .next{right:0}
      @media (min-width:800px){.ai-wrapped .side::after{content:'‹';position:absolute;top:50%;right:min(24rem,60%);font-size:4rem;line-height:0;opacity:.7}
        .ai-wrapped .next::after{content:'›';right:auto;left:min(24rem,60%)}.ai-wrapped .side[aria-disabled=true]::after{opacity:.15}}
      .ai-wrapped .say{position:absolute;width:1px;height:1px;overflow:hidden;clip-path:inset(50%)}
      .ai-wrapped .note{flex-basis:100%;text-align:center;min-height:1.4em}
      .ai-wrapped .note:empty{display:none}
      .ai-wrapped .note input{display:block;width:100%;max-width:600px;margin:8px auto 0;padding:10px;box-sizing:border-box;font:inherit;color:#fff;background:#ffffff14;border:1px solid #ffffff40;border-radius:8px}
      @keyframes ai-wrapped{from{opacity:0;transform:scale(.985)}}
      @media (prefers-reduced-motion:reduce){.ai-wrapped canvas{animation:none}}`;

    function download(blob, name) {
        const link = document.createElement('a');
        link.href = URL.createObjectURL(blob);
        link.download = name;
        link.click();
        setTimeout(() => URL.revokeObjectURL(link.href), 10000);
    }

    const base64 = blob => new Promise((done, fail) => {
        const reader = new FileReader();
        reader.onload = () => done(reader.result.slice(reader.result.indexOf(',') + 1));
        reader.onerror = () => fail(Error('No se pudo crear la imagen.'));
        reader.readAsDataURL(blob);
    });

    const image = source => new Promise(done => {
        const image = new Image();
        image.onload = () => done(image);
        image.onerror = () => done(null);
        image.src = source;
    });
    const cover = url => id => image(url(`Items/${id}/Images/Primary?maxHeight=960&quality=90`));

    // The pictures of a screen, each one asked for once. With "again", one that did not arrive is asked for the next time.
    function gallery(load, again) {
        const loaded = new Map();
        const one = id => {
            if (!loaded.has(id)) loaded.set(id, load(id).then(found => {
                if (!found && again) loaded.delete(id);
                return found;
            }));
            return loaded.get(id);
        };
        return async page => new Map(await Promise.all([...new Set(page.covers)].filter(Boolean).map(async id => [id, await one(id)])));
    }

    // The screens as the server takes them.
    async function drawn(s, pages, pictures, quality, draw = paint) {
        const made = [];
        for (const page of pages) {
            const picture = document.createElement('canvas');
            draw(picture, page, await pictures(page), s);
            const blob = await new Promise(done => picture.toBlob(done, 'image/jpeg', quality));
            if (!blob) throw Error('No se pudo crear la imagen.');
            made.push({ Key: page.key, Alt: page.alt.slice(0, 2000), Image: await base64(blob) });
        }
        return made;
    }

    // What the server needs to make the video: all the screens, because only their owner sees it, and what can play.
    const filmed = async (s, pages, pictures) => ({ pages: await drawn(s, pages, pictures, .9, wide), tracks: s.tracks.slice(0, 3) });

    // The same without opening it, for the ones that an administrator makes one after another.
    function film(data, { url, first = false, now }) {
        const s = stats(data, now);
        return filmed(s, screens(s, { first }), gallery(cover(url)));
    }

    // The one that is open now.
    let current;

    // "url" gives the address of something in this Jellyfin, and "token" the session, which is never put in an address.
    // "back" gets the focus when this closes. The profile says which button it was, because it is off while this loads.
    // "link" is there when this one can be shared with a link: what to ask before, and how to create it. "video" is the same for the
    // video that the apps of Jellyfin show, with the text of its button.
    async function open(data, { url, token, first = false, now, back = document.activeElement, link, video } = {}) {
        const s = stats(data, now);
        return show(s, screens(s, { first }), { url, token, first, back, link, video });
    }

    // What somebody without an account sees. "fetched" brings the picture of a screen.
    const shared = (data, fetched) => show({ name: get(data, 'Name') || '', year: get(data, 'Year'), tracks: [] },
        get(data, 'Pages').map((page, i) => ({ key: get(page, 'Key'), alt: get(page, 'Alt'), covers: [String(i)] })), { fetched });

    async function show(s, pages, { url, token, first, back, link, video, fetched }) {
        // There is nothing behind the page of a link, so it stays open and does not hold the focus.
        const closes = !fetched;
        // One at a time: another one would stay behind this one, where the keys do not reach.
        current?.();
        current = close;
        const node = document.createElement('div');
        node.className = 'ai-wrapped';
        node.tabIndex = -1;
        node.setAttribute('role', closes ? 'dialog' : 'main');
        if (closes) node.setAttribute('aria-modal', 'true');
        node.setAttribute('aria-label', `Wrapped ${s.year} de ${s.name}`);
        const add = (parent, tag, css, text) => {
            const el = document.createElement(tag);
            if (css) el.className = css;
            if (text) el.textContent = text;
            parent.append(el);
            return el;
        };
        const press = (parent, css, text, label, run) => {
            const el = add(parent, 'button', css, text);
            el.type = 'button';
            if (label) el.setAttribute('aria-label', label);
            el.onclick = run;
            return el;
        };
        add(node, 'style').textContent = style;
        const header = add(node, 'header');
        const bars = add(header, 'div', 'bars');
        bars.setAttribute('aria-hidden', 'true');
        for (const _ of pages) add(bars, 'i');
        if (closes) press(header, 'close', '✕', 'Cerrar', close);
        const stage = add(node, 'div', 'stage');
        const say = add(stage, 'div', 'say');
        say.setAttribute('aria-live', 'polite');
        let canvas = add(stage, 'canvas');
        const previous = press(stage, 'side back', '', 'Anterior', () => go(index - 1));
        const following = press(stage, 'side next', '', 'Siguiente', () => go(index + 1));
        const footer = add(node, 'footer');
        let sound, audio;
        press(footer, 'share', 'Compartir', '', () => share([pages[index]]));
        // Some systems do not take more than ten at once. The first one says the least.
        press(footer, 'all', 'Compartir todas', '', () => share(pages.slice(-10)));
        if (link) press(footer, 'link', 'Crear enlace', '', publish);
        if (video) press(footer, 'video', video.text, '', record);
        const note = add(footer, 'div', 'note');
        note.setAttribute('role', 'status');
        if (s.tracks.length) loud();
        function loud() {
            sound = press(footer, 'sound', 'Poner música', '', music);
            footer.prepend(sound);
            audio = new Audio();
        }
        // The video of a link, which can arrive when this is already open. It has the music, so it is asked for only once.
        let film;
        function offer(bring, music) {
            if (closed) return;
            film = () => film.asked ||= bring().catch(error => { film.asked = undefined; throw error; });
            if (music) { queue.push(null); loud(); }
            note.before(press(footer, 'video', 'Descargar vídeo', '', save));
        }
        async function save() {
            if (sharing) return;
            sharing = true;
            note.textContent = 'Descargando el vídeo…';
            try {
                download(await film(), `wrapped-${s.year}.mp4`);
                note.textContent = 'Vídeo descargado.';
            } catch (error) { note.textContent = error.message; }
            finally { sharing = false; }
        }

        async function bring(id) {
            let source, found = null;
            try { found = await image(source = URL.createObjectURL(await fetched(id))); } catch { }
            if (source) URL.revokeObjectURL(source);
            return found;
        }
        // In a link it is the whole screen, so it is asked for again.
        const pictures = fetched ? gallery(bring, true) : gallery(cover(url));

        let index = -1, turn = 0, closed = false;
        async function go(to) {
            if (closed || to < 0 || to >= pages.length) return;
            index = to;
            const mine = ++turn;
            const page = pages[to];
            note.textContent = '';
            const images = await pictures(page);
            if (closed || mine !== turn) return;
            const next = document.createElement('canvas');
            next.setAttribute('role', 'img');
            next.setAttribute('aria-label', page.alt);
            paint(next, page, images, s);
            canvas.replaceWith(next);
            canvas = next;
            node.dataset.page = page.key;
            say.textContent = page.alt;
            [...bars.children].forEach((bar, i) => bar.classList.toggle('on', i <= to));
            // A disabled button would lose the focus.
            previous.setAttribute('aria-disabled', String(to === 0));
            following.setAttribute('aria-disabled', String(to === pages.length - 1));
            if (pages[to + 1]) pictures(pages[to + 1]);
        }

        let sharing = false;
        async function share(chosen) {
            if (sharing) return;
            sharing = true;
            note.textContent = chosen.length > 1 ? 'Preparando las imágenes…' : '';
            try {
                const files = [];
                for (const page of chosen) {
                    const picture = document.createElement('canvas');
                    paint(picture, page, await pictures(page), s);
                    const blob = await new Promise(done => picture.toBlob(done, 'image/png'));
                    if (!blob) { note.textContent = 'No se pudo crear la imagen.'; return; }
                    // Numbered, so that they stay in order.
                    const order = chosen.length > 1 ? String(files.length + 1).padStart(2, '0') + '-' : '';
                    files.push(new File([blob], `wrapped-${s.year}-${order}${page.key}.png`, { type: 'image/png' }));
                }
                if (closed) return;
                note.textContent = '';
                if (navigator.canShare?.({ files })) {
                    try { await navigator.share({ files }); return; }
                    catch (error) { if (error.name === 'AbortError') return; }
                }
                for (const file of files) {
                    // A browser drops, without saying so, what passes ten downloads in a second.
                    if (file !== files[0]) await new Promise(done => setTimeout(done, 150));
                    if (closed) return;
                    download(file, file.name);
                }
                note.textContent = files.length > 1 ? 'Imágenes descargadas.' : 'Imagen descargada.';
            } finally { sharing = false; }
        }

        async function record() {
            if (sharing || !confirm(video.ask)) return;
            sharing = true;
            note.textContent = 'Preparando el vídeo…';
            try {
                const made = await filmed(s, pages, pictures);
                if (closed) return;
                const about = await video.create(made.pages, made.tracks);
                if (!closed) note.textContent = about;
            } catch (error) { note.textContent = error.message; }
            finally { sharing = false; }
        }

        // The same screens, without what only interests who made them: the place among the others, and at what time something began.
        async function publish() {
            if (sharing || !confirm(link.ask)) return;
            sharing = true;
            note.textContent = 'Creando el enlace…';
            try {
                const made = await drawn(s, screens({ ...s, ranking: null, night: { ...s.night, latest: null } }, { first }), pictures, .8);
                if (closed) return;
                const { address, about } = await link.create(made, s.tracks.slice(0, 3));
                if (closed) return;
                // A browser can refuse this so long after the tap, so the address is also there to be copied by hand.
                const copied = await navigator.clipboard?.writeText(address).then(() => true, () => false);
                note.textContent = (copied ? 'Enlace copiado. ' : 'Copia el enlace. ') + about;
                const field = add(note, 'input');
                field.readOnly = true;
                field.value = address;
                field.setAttribute('aria-label', 'Enlace para compartir');
                field.onfocus = () => field.select();
            } catch (error) { note.textContent = error.message; }
            finally { sharing = false; }
        }

        // Only the file, without telling Jellyfin that something is playing. A browser that cannot play these files
        // would download every one of them, so a few are enough.
        const stopping = new AbortController();
        const queue = s.tracks.slice(0, 3);
        let source, loading = false;
        async function song(id) {
            const response = await fetch(url(`Audio/${id}/stream?static=true`), { signal: stopping.signal, redirect: 'error',
                headers: { Authorization: 'MediaBrowser Token="' + token() + '"' } });
            if (!response.ok) throw Error();
            return response.blob();
        }
        async function music() {
            // The button is not turned off meanwhile: it would lose the focus, and the keys with it.
            if (loading) return;
            if (!audio.paused) { audio.pause(); label(false); return; }
            loading = true;
            try {
                while (!source && queue.length && !closed) {
                    try {
                        const blob = await (queue[0] ? song(queue[0]) : film());
                        if (closed) return;
                        audio.src = source = URL.createObjectURL(blob);
                        audio.loop = true;
                        await audio.play();
                    } catch (error) {
                        if (closed) return;
                        // The browser wants another tap. The song is fine.
                        if (error.name === 'NotAllowedError') break;
                        if (source) URL.revokeObjectURL(source);
                        source = undefined;
                        queue.shift();
                    }
                }
                if (closed) return;
                if (!source) {
                    note.textContent = 'No se pudo reproducir la música.';
                    sound.hidden = true;
                    if (document.activeElement === sound || !node.contains(document.activeElement)) node.focus();
                    return;
                }
                if (audio.paused) await audio.play().catch(() => {});
                label(!audio.paused);
            } finally { loading = false; }
        }
        const label = on => {
            sound.textContent = on ? 'Quitar música' : 'Poner música';
            sound.setAttribute('aria-pressed', String(on));
        };

        function close() {
            if (closed) return;
            closed = true;
            if (current === close) current = undefined;
            stopping.abort();
            if (audio) { audio.pause(); audio.removeAttribute('src'); }
            if (source) URL.revokeObjectURL(source);
            removeEventListener('hashchange', close);
            removeEventListener('popstate', close);
            removeEventListener('pagehide', close);
            node.remove();
            if (back?.isConnected) back.focus?.();
        }

        // Jellyfin also listens to the keys, and must not move behind this.
        node.addEventListener('keydown', event => {
            event.stopPropagation();
            const move = { ArrowRight: 1, PageDown: 1, ArrowLeft: -1, PageUp: -1 }[event.key];
            // In the address of a link, the arrows move through its text.
            if (event.target.tagName === 'INPUT' && !['Escape', 'Tab'].includes(event.key)) return;
            if (event.key === 'Tab' && !closes) return;
            if (event.key === 'Escape') { if (closes) close(); }
            else if (move) go(index + move);
            else if (event.key === 'Home') go(0);
            else if (event.key === 'End') go(pages.length - 1);
            else if (event.key === 'Tab') {
                const all = [...node.querySelectorAll('button,input')].filter(b => !b.hidden && !b.disabled);
                const at = all.indexOf(document.activeElement);
                if (event.shiftKey ? at > 0 : at >= 0 && at < all.length - 1) return;
                all.at(event.shiftKey ? -1 : 0).focus();
            } else return;
            event.preventDefault();
        });
        if (closes) for (const event of ['hashchange', 'popstate', 'pagehide']) addEventListener(event, close);
        document.body.append(node);
        node.focus();
        await go(0);
        return { close, go, pages, node, offer };
    }

    window.PersonalAIWrapped = { open, film, shared, stats, screens, places };
})();
