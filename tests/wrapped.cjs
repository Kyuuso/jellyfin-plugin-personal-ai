// The Wrapped with invented data. Run with jsdom available in NODE_PATH.
process.env.TZ = 'Europe/Madrid';
const { JSDOM } = require('jsdom');
const { readFileSync } = require('node:fs');
const assert = require('node:assert/strict');

const NOW = new Date('2027-02-15T12:00:00Z');
let next = 0;
const row = (type, title, start, seconds, more = {}) => ({ Id: 'r' + ++next, Group: 'g' + next, Type: type, Title: title, Item: null, Series: null, SeriesItem: null,
    Season: null, Episode: null, Year: 2020, Genres: [], ProviderIds: {}, Start: start, Seconds: seconds, Runtime: 6000, Finished: false, Device: 'TV', ...more });
const film = (title, start, seconds, more) => row('Movie', title, start, seconds, more);
const episode = (series, number, start, seconds, more) => row('Episode', 'Capítulo ' + number, start, seconds,
    { Series: series, Season: 1, Episode: number, Year: null, Runtime: 3000, Finished: true, ...more });
const song = (title, artist, start, more) => row('Audio', title, start, 180, { Artist: artist, Album: 'Disco', Year: null, Runtime: 200, ...more });
const data = (rows, more = {}) => ({ Name: 'Demo', Year: 2026, Rows: rows, Later: [], Visible: [], ...more });

function page() {
    const dom = new JSDOM('<button id="opener">x</button>', { url: 'https://example.test/jellyfin/web/index.html', runScripts: 'outside-only', pretendToBeVisual: true });
    const { window } = dom;
    const written = [];
    const context = new Proxy({ measureText: text => ({ width: [...text].length * parseFloat(/([\d.]+)px/.exec(context.font)[1]) * .55 }),
        fillText: (text, x) => { written.push({ text, x, width: context.measureText(text).width, align: context.textAlign }); } },
        { get: (target, key) => key in target ? target[key] : () => {}, set: (target, key, value) => { target[key] = value; return true; } });
    window.HTMLCanvasElement.prototype.getContext = () => context;
    window.HTMLCanvasElement.prototype.toBlob = function (done) { done(new window.Blob(['png'], { type: 'image/png' })); };
    window.eval(readFileSync('src/Web/wrapped.js', 'utf8'));
    return { window, written, api: window.PersonalAIWrapped };
}

const same = (a, b, why) => assert.equal(JSON.stringify(a), JSON.stringify(b), why);
const { window, written, api } = page();
const stats = (rows, more) => api.stats(data(rows, more), NOW);
const keys = s => api.screens(s).map(p => p.key);

function counting() {
    // Half past midnight in Madrid is still the year before in UTC.
    const s = stats([film('Dentro', '2025-12-31T23:30:00Z', 100), film('Fuera', '2026-12-31T23:30:00Z', 100), film('Antes', '2025-12-31T22:30:00Z', 100)]);
    same(s.films.map(f => f.name), ['Dentro'], 'the year is cut in local time');
    same(stats([film('Fuera', '2026-12-31T23:30:00Z', 100)], { Year: 2027 }).films.length, 1, 'and the next one has the rest');

    // Begun on one server and finished on the other.
    const joined = stats([film('Una Película', '2026-03-01T20:00:00Z', 2000), film('una pelicula!', '2026-03-02T20:00:00Z', 4000, { Item: 'aa', Finished: true })]);
    assert.equal(joined.films.length, 1);
    assert.equal(joined.films[0].seconds, 6000);
    assert.equal(joined.unfinished.length, 0);
    const ids = stats([film('Uno', '2026-03-01T20:00:00Z', 100, { ProviderIds: { Tmdb: '5' } }), film('Otro nombre', '2026-03-02T20:00:00Z', 100, { Item: 'aa', ProviderIds: { tmdb: '5' } }),
        film('Otro nombre', '2026-03-03T20:00:00Z', 100, { Item: 'aa' })]);
    assert.equal(ids.films.length, 1, 'joined by the IDs of the services and of Jellyfin');
    assert.equal(stats([film('Igual', '2026-03-01T20:00:00Z', 100, { ProviderIds: { Tmdb: '5' } }), film('Igual', '2026-03-02T20:00:00Z', 100, { ProviderIds: { Tmdb: '6' } }),
        film('Igual', '2026-03-02T20:00:00Z', 100, { Year: 2021 })]).films.length, 3, 'two films with one name');
    assert.equal(stats([song('Himno', 'A', '2026-03-01T20:00:00Z'), song('himno', 'a', '2026-03-01T21:00:00Z'), song('Himno', 'B', '2026-03-01T22:00:00Z')]).songs.length, 2);
    const show = stats([episode('Serie', 1, '2026-03-01T20:00:00Z', 3000), episode('Serie', 1, '2026-03-05T20:00:00Z', 3000, { SeriesItem: 'bb' }), episode('Serie', 2, '2026-03-06T20:00:00Z', 3000)]);
    assert.equal(show.shows.length, 1);
    assert.equal(show.shows[0].episodes, 2, 'an episode seen twice is one');
    // A film and a series can have the same number in a service.
    assert.equal(stats([film('X', '2026-03-01T20:00:00Z', 100, { ProviderIds: { Tmdb: '5' } }), episode('Y', 1, '2026-03-01T20:00:00Z', 100, { ProviderIds: { Tmdb: '5' } })]).films.length, 1);
}

function abandoned() {
    const names = (rows, more) => stats(rows, more).unfinished.map(u => u.name);
    same(names([film('Mitad', '2026-03-01T20:00:00Z', 3000), film('Poco', '2026-03-01T20:00:00Z', 500), film('Casi', '2026-03-01T20:00:00Z', 5700),
        film('Sin duración', '2026-03-01T20:00:00Z', 3000, { Runtime: null })]), ['Mitad']);
    same(names([film('Trozos', '2026-03-01T20:00:00Z', 400, { Group: 'x' }), film('Trozos', '2026-03-02T20:00:00Z', 400, { Group: 'x' })]), ['Trozos'], 'the pieces of a playback add up');
    same(names([film('Enero', '2026-12-20T20:00:00Z', 3000, { Item: 'aa' })], { Later: [film('Enero', '2027-01-20T20:00:00Z', 3000, { Item: 'aa', Finished: true })] }), [], 'finished the next year');
    const s = stats([film('Enero', '2026-12-20T20:00:00Z', 3000)], { Later: [film('Ajena', '2027-01-20T20:00:00Z', 3000, { Finished: true })] });
    same([s.films.length, s.seconds, s.unfinished.length], [1, 3000, 1], 'what came later does not count as seen in the year');
    same(api.stats(data([film('Reciente', '2026-12-20T20:00:00Z', 3000)]), new Date('2027-01-05T12:00:00Z')).unfinished, [], 'not in the last thirty days');
    const show = stats([episode('Serie', 1, '2026-03-01T20:00:00Z', 1500, { Finished: false }), episode('Serie', 2, '2026-03-01T21:00:00Z', 1500, { Finished: false }), episode('Serie', 2, '2026-03-02T20:00:00Z', 1500)]);
    assert.equal(show.unfinished[0].left, 1);
}

function conditions() {
    same(keys(stats([])), ['intro', 'summary'], 'without data');
    const day = '2026-05-02T';
    same(keys(stats([film('A', day + '10:00:00Z', 3599)])), ['intro', 'unfinished', 'summary']);
    const three = ['A', 'B', 'C'].map((n, i) => film(n, `${day}1${i}:00:00Z`, 3600, { Finished: true }));
    same(keys(stats(three)), ['intro', 'time', 'films', 'marathon', 'summary']);
    same(keys(stats([1, 2, 3].map(n => episode('S', n, `2026-05-0${n}T10:00:00Z`, 1300)))), ['intro', 'time', 'show', 'summary']);
    same(keys(stats([1, 2, 3].map(n => film('N' + n, `2026-05-0${n}T01:00:00Z`, 100, { Finished: true })))), ['intro', 'films', 'night', 'summary']);
    assert.ok(!keys(stats([1, 2, 3].map(n => film('N', `2026-05-0${n}T04:00:00Z`, 100)))).includes('night'), 'six in Madrid is not the night');
    const five = [1, 2, 3, 4, 5].map(n => film('G' + n, `2026-05-0${n}T10:00:00Z`, 100 * n, { Finished: true, Genres: n > 2 ? ['Drama', 'Acción'] : ['Acción'] }));
    const genre = stats(five);
    assert.ok(keys(genre).includes('genre'));
    same(genre.genres, [{ name: 'Acción', seconds: 1500 }, { name: 'Drama', seconds: 1200 }]);
    assert.ok(!keys(stats(five.slice(1))).includes('genre'));

    // Music goes apart from everything else.
    const music = stats([1, 2, 3, 4, 5].flatMap(n => Array.from({ length: 30 }, (_, i) => song('C' + n, 'Grupo', `2026-05-02T0${n - 1}:${10 + i}:00Z`, { Genres: ['Rock'] }))));
    same(keys(music), ['intro', 'music', 'summary']);
    same([music.seconds, music.music, music.marathon, music.night.times, music.genres.length], [0, 27000, null, 0, 0]);
    same(keys(stats([1, 2, 3, 4].map(n => song('C' + n, 'Grupo', day + '10:00:00Z')))), ['intro', 'summary']);

    assert.ok(keys(stats([], { Ranking: { Hours: [3, 2, 1], Place: 2 } })).includes('ranking'));
    const many = { hours: Array.from({ length: 100 }, (_, i) => 100 - i), place: 50 };
    same(api.places(many).map(p => p.place), [1, 2, 3, 48, 49, 50, 51, 52]);
    assert.equal(api.places(many).filter(p => p.you).length, 1);
    same(api.places({ ...many, place: 100 }).map(p => p.place), [1, 2, 3, 98, 99, 100]);
    const old = data([film('A', '2023-08-12T10:00:00Z', 100)], { Year: 2023 });
    assert.match(api.screens(api.stats(old, NOW), { first: true })[0].alt, /Cuenta desde agosto/);
    assert.doesNotMatch(api.screens(api.stats(old, NOW))[0].alt, /Cuenta desde/);
}

const wait = () => new Promise(done => setTimeout(done, 20));

async function screen() {
    const doc = window.document;
    const long = 'Supercalifragilisticoespialidoso'.repeat(9);
    const covers = [];
    window.Image = class { set src(value) { covers.push(value); setTimeout(() => value.includes('bad') ? this.onerror() : this.onload()); } get width() { return 200; } get height() { return 300; } };
    const calls = [];
    let refuse = true;
    window.fetch = async (url, options) => {
        calls.push([String(url), options]);
        return url.includes('gone') ? { ok: false } : { ok: true, blob: async () => new window.Blob(['mp3']) };
    };
    const players = [];
    window.Audio = class { paused = true; constructor() { players.push(this); } async play() { if (refuse) { refuse = false; throw Object.assign(Error(), { name: 'NotAllowedError' }); } this.paused = false; }
        pause() { this.paused = true; } removeAttribute() { this.src = ''; } };
    window.URL.createObjectURL = () => 'blob:x';
    window.URL.revokeObjectURL = () => {};
    const rows = [];
    for (let i = 0; i < 4000; i++) rows.push(film(long + (i % 900), new Date(Date.UTC(2026, 0, 1 + i % 360, i % 24)).toISOString(), 1800 + i, { Genres: [long, 'Drama'], Item: i % 900 === 1 ? 'bad' : 'f' + i % 900 }));
    for (let i = 0; i < 40; i++) rows.push(episode(long, i, `2026-07-02T0${i % 6}:00:00Z`, 1500, { Finished: i > 3, SeriesItem: 's' }));
    for (let i = 0; i < 30; i++) rows.push(song(long + i % 10, long, '2026-07-02T10:00:00Z', { Item: i % 10 ? 'ok' + i % 10 : 'gone', Group: 'm' + i }));
    for (let i = 0; i < 5; i++) rows.push(song(long + 0, long, '2026-07-02T10:00:00Z', { Item: 'gone' }));
    const full = data(rows, { Name: long, Ranking: { Hours: Array.from({ length: 100 }, (_, i) => 12345 - i), Place: 50 },
        Visible: ['s', 'gone', ...Array.from({ length: 900 }, (_, i) => 'f' + i), 'bad', ...Array.from({ length: 10 }, (_, i) => 'ok' + i)] });
    doc.getElementById('opener').focus();
    const shown = await api.open(full, { url: path => '/jellyfin/' + path, token: () => 'mock', now: NOW });
    const overlay = doc.querySelector('.ai-wrapped');
    const press = (key, more) => overlay.dispatchEvent(new window.KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...more }));
    assert.equal(shown.pages.length, 11);
    assert.equal(overlay.getAttribute('aria-modal'), 'true');
    for (let i = 0; i < 11; i++) { await shown.go(i); }
    // Nothing leaves the picture, however long it is.
    for (const { text, x, width, align } of written) {
        const left = align === 'right' ? x - width : align === 'center' ? x - width / 2 : x;
        assert.ok(left >= 0 && left + width <= 1080, `"${text.slice(0, 30)}" leaves the picture`);
    }
    assert.ok(!/plex|tautulli|tracearr/i.test(shown.pages.map(p => p.alt).join() + written.map(w => w.text).join()), 'nothing says where it comes from');
    assert.ok(covers.every(c => c.startsWith('/jellyfin/Items/')) && new Set(covers).size === covers.length, 'covers only from this Jellyfin, once each');

    press('Home'); await wait();
    assert.equal(overlay.dataset.page, 'intro');
    let leaked = 0;
    doc.addEventListener('keydown', () => leaked++);
    press('ArrowLeft'); await wait();
    assert.equal(overlay.dataset.page, 'intro');
    press('ArrowRight'); await wait();
    assert.equal(overlay.dataset.page, 'time');
    overlay.querySelector('.next').click(); await wait();
    overlay.querySelector('.back').click(); await wait();
    assert.equal(overlay.dataset.page, 'time');
    assert.equal(leaked, 0, 'Jellyfin does not get the keys');
    for (let i = 0; i < 6; i++) { press('Tab'); assert.ok(overlay.contains(doc.activeElement), 'the focus stays inside'); }

    // Silent until it is asked for. A song that is gone gives way to the next one.
    const sound = overlay.querySelector('.sound');
    assert.equal(calls.length, 0);
    sound.click(); await wait();
    assert.equal(calls.length, 2);
    assert.match(calls[1][0], /^\/jellyfin\/Audio\/ok\d\/stream\?static=true$/);
    assert.equal(calls[1][1].headers.Authorization, 'MediaBrowser Token="mock"');
    if (players[0].paused) { sound.click(); await wait(); }
    assert.equal(players[0].paused, false);
    assert.equal(sound.textContent, 'Quitar música');
    assert.equal(calls.length, 2, 'the same song is not asked for again');

    let shared;
    window.navigator.canShare = () => true;
    window.navigator.share = async what => { shared = what.files[0]; };
    overlay.querySelector('.share').click(); await wait();
    assert.equal(shared.name, 'wrapped-2026-time.png');
    delete window.navigator.canShare;
    let saved;
    window.HTMLAnchorElement.prototype.click = function () { saved = this.download; };
    overlay.querySelector('.share').click(); await wait();
    assert.equal(saved, 'wrapped-2026-time.png');

    const every = [];
    window.HTMLAnchorElement.prototype.click = function () { every.push(this.download); };
    overlay.querySelector('.all').click(); await wait(); await wait();
    assert.equal(every.length, 10, 'all of them at once');
    assert.deepEqual([every[0], every[9]], ['wrapped-2026-01-time.png', 'wrapped-2026-10-summary.png']);
    assert.equal(overlay.dataset.page, 'time', 'the screen does not move');

    press('Escape');
    assert.equal(doc.querySelector('.ai-wrapped'), null);
    assert.equal(players[0].paused, true, 'the music stops');
    assert.equal(doc.activeElement.id, 'opener');
    assert.ok(calls.every(([url]) => !/Sessions|Playing/.test(url)), 'Jellyfin is not told that something is playing');

    // Who did not listen to music has no button, and going back closes it.
    await api.open(data([film('A', '2026-03-01T10:00:00Z', 9000)]), { url: path => path, token: () => 'mock', now: NOW });
    assert.equal(doc.querySelector('.ai-wrapped .sound'), null);
    window.dispatchEvent(new window.Event('popstate'));
    assert.equal(doc.querySelector('.ai-wrapped'), null);
}

(async () => {
    counting();
    abandoned();
    conditions();
    await screen();
    window.close();
    console.log('PASS - Wrapped counts, screens, sharing, music and keyboard');
})().catch(error => { console.error(error); process.exit(1); });
