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
const data = (rows, more = {}) => ({ Name: 'Demo', Year: 2026, Rows: rows, Finished: [], Visible: [], ...more });

function page() {
    const dom = new JSDOM('<button id="opener">x</button>', { url: 'https://example.test/jellyfin/web/index.html', runScripts: 'outside-only', pretendToBeVisual: true });
    const { window } = dom;
    const written = [];
    const context = new Proxy({ measureText: text => ({ width: [...text].length * parseFloat(/([\d.]+)px/.exec(context.font)[1]) * .55 }),
        fillText: (text, x) => { written.push({ text, x, width: context.measureText(text).width, align: context.textAlign, color: context.fillStyle, clip: context.clipped }); },
        clip: rule => { context.clipped = rule; }, restore: () => { context.clipped = undefined; } },
        { get: (target, key) => key in target ? target[key] : () => {}, set: (target, key, value) => { target[key] = value; return true; } });
    window.HTMLCanvasElement.prototype.getContext = () => context;
    window.HTMLCanvasElement.prototype.toBlob = function (done) { done(new window.Blob(['png'], { type: 'image/png' })); };
    window.eval(readFileSync('src/Web/wrapped.js', 'utf8'));
    return { window, written, context, api: window.PersonalAIWrapped };
}

const same = (a, b, why) => assert.equal(JSON.stringify(a), JSON.stringify(b), why);
const { window, written, context, api } = page();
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
    // Jellyfin gives a film or a song another ID when its file changes, and a song can be in two albums.
    const moved = stats([film('Mudada', '2026-03-01T20:00:00Z', 3000, { Item: 'old' }), film('Mudada', '2026-04-01T20:00:00Z', 3000, { Item: 'new', ProviderIds: { Imdb: 'tt1' }, Finished: true })]);
    same([moved.films.length, moved.films[0].seconds, moved.unfinished.length], [1, 6000, 0], 'a film whose file changed is still one, and finished');
    assert.equal(stats([song('Himno', 'Grupo', '2026-03-01T20:00:00Z', { Item: 'old' }), song('Himno', 'Grupo', '2026-06-01T20:00:00Z', { Item: 'new' }),
        song('Himno', 'Grupo', '2026-07-01T20:00:00Z')]).songs.length, 1, 'a song in two albums is one song');
    assert.equal(stats([film('Igual', '2026-03-01T20:00:00Z', 100, { Item: 'a', ProviderIds: { Tmdb: '5' } }), film('Igual', '2026-03-02T20:00:00Z', 100, { Item: 'b', ProviderIds: { Tmdb: '6' } })]).films.length, 2,
        'but not two films that a service tells apart');
    // A series has no year to tell it from another with the same name.
    assert.equal(stats([episode('Remake', 1, '2026-03-01T20:00:00Z', 3000, { SeriesItem: 'a' }), episode('Remake', 1, '2026-03-05T20:00:00Z', 3000, { SeriesItem: 'b' })]).shows.length, 2);
    // A title with two names keeps both when it is joined to another.
    assert.equal(stats([film('Uno', '2026-03-01T20:00:00Z', 100, { ProviderIds: { Tmdb: '1' } }), film('Uno', '2026-03-02T20:00:00Z', 100, { ProviderIds: { Imdb: 'tt9' } }),
        film('Dos', '2026-03-03T20:00:00Z', 100, { ProviderIds: { Imdb: 'tt9' } }), film('Dos', '2026-03-04T20:00:00Z', 100)]).films.length, 1, 'whatever the order of its names');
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
    same(names([film('Enero', '2026-12-20T20:00:00Z', 3000, { Item: 'aa' })], { Finished: [film('Enero', '2027-01-20T20:00:00Z', 3000, { Item: 'aa', Finished: true })] }), [], 'finished the next year');
    same(names([film('Vista', '2026-03-20T20:00:00Z', 3000, { Item: 'aa' })], { Finished: [film('Vista', '2024-01-20T20:00:00Z', 6000, { Item: 'aa', Finished: true })] }), [], 'finished in an earlier year');
    same(names([film('Vista', '2025-12-31T20:00:00Z', 6000, { Item: 'aa', Finished: true }), film('Vista', '2026-03-20T20:00:00Z', 3000, { Item: 'aa' })]), [], 'also in the last day of it');
    same(names([film('Reciente', '2026-12-20T20:00:00Z', 3000, { Item: 'aa' })], { Finished: [film('Otra', '2024-01-20T20:00:00Z', 6000, { Item: 'bb', Finished: true })] }), ['Reciente'], 'another title');
    const s = stats([film('Enero', '2026-12-20T20:00:00Z', 3000)], { Finished: [film('Ajena', '2027-01-20T20:00:00Z', 3000, { Finished: true })] });
    same([s.films.length, s.seconds, s.unfinished.length], [1, 3000, 1], 'what came later does not count as seen in the year');
    same(api.stats(data([film('Reciente', '2026-12-20T20:00:00Z', 3000)]), new Date('2027-01-05T12:00:00Z')).unfinished, [], 'not in the last thirty days');
    // The first day of the next year comes with the rows, because of the time zones, and not apart.
    const edge = stats([film('Uvas', '2026-11-10T20:00:00Z', 3000, { Item: 'aa' }), film('Uvas', '2027-01-01T16:00:00Z', 3000, { Item: 'aa', Finished: true }),
        episode('Serie', 1, '2026-11-10T20:00:00Z', 1500, { Finished: false }), episode('Serie', 1, '2027-01-01T17:00:00Z', 1500),
        film('Otra', '2026-11-10T20:00:00Z', 3000), film('Otra', '2027-01-01T16:00:00Z', 2000)]);
    same(edge.unfinished.map(u => u.name), ['Otra'], 'finished on the first day of the next year');
    same([edge.films.length, edge.shows.length, edge.seconds], [2, 1, 7500], 'and that day does not count as seen in the year');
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

    // Two and a half trips are two trips, counted with the hours that the screen shows.
    const alt = (hours, key) => api.screens(stats([film('Larga', '2026-05-02T10:00:00Z', hours * 3600, { Finished: true })])).find(p => p.key === key).alt;
    assert.match(alt(190, 'time'), /ir 2 veces\./);
    assert.match(alt(228, 'time'), /ir 3 veces\./);
    assert.match(alt(100, 'time'), /Te habría dado tiempo a ir\.$/);
    assert.match(alt(151.6, 'time'), /152 horas\..* ir 2 veces\./);
    assert.match(alt(227.6, 'time'), /228 horas\..* ir 3 veces\./);
    assert.match(alt(75.6, 'time'), /76 horas\..*Te habría dado tiempo a ir\.$/);
    assert.match(alt(75.4, 'time'), /75 horas\. Es lo mismo que 50 partidos/);

    // Music goes apart from everything else.
    const music = stats([1, 2, 3, 4, 5].flatMap(n => Array.from({ length: 30 }, (_, i) => song('C' + n, 'Grupo', `2026-05-02T0${n - 1}:${10 + i}:00Z`, { Genres: ['Rock'] }))));
    same(keys(music), ['intro', 'music', 'summary']);
    same([music.seconds, music.music, music.marathon, music.night.times, music.genres.length], [0, 27000, null, 0, 0]);
    same(keys(stats([1, 2, 3, 4].map(n => song('C' + n, 'Grupo', day + '10:00:00Z')))), ['intro', 'summary']);

    const placed = { Ranking: { Hours: [3, 2, 1], Place: 2 } };
    assert.ok(keys(stats([film('A', '2026-03-01T10:00:00Z', 7200)], placed)).includes('ranking'));
    // The server gives the first place to whoever asks when nobody has seen anything.
    for (const rows of [[], [1, 2, 3, 4, 5].map(n => song('C' + n, 'Grupo', `2026-05-02T0${n}:00:00Z`))]) {
        const shown = api.screens(stats(rows, { Ranking: { Hours: [0, 0, 0], Place: 1 } }));
        assert.ok(!shown.some(page => page.key === 'ranking') && !/Puesto/.test(shown.at(-1).alt), 'no place without films or series');
    }
    const many = { hours: Array.from({ length: 100 }, (_, i) => 100 - i), place: 50 };
    same(api.places(many).map(p => p.place), [1, 2, 3, 48, 49, 50, 51, 52]);
    assert.equal(api.places(many).filter(p => p.you).length, 1);
    same(api.places({ ...many, place: 100 }).map(p => p.place), [1, 2, 3, 98, 99, 100]);
    const old = data([film('A', '2023-08-12T10:00:00Z', 100)], { Year: 2023 });
    assert.match(api.screens(api.stats(old, NOW), { first: true })[0].alt, /Cuenta desde agosto/);
    assert.doesNotMatch(api.screens(api.stats(old, NOW))[0].alt, /Cuenta desde|\s$/);
}

const wait = () => new Promise(done => setTimeout(done, 20));

// What each screen writes, with invented data and no covers.
async function words() {
    const drawn = async (rows, more) => {
        written.length = 0;
        const shown = await api.open(data(rows, more), { url: path => path, token: () => 'mock', now: NOW });
        for (let i = 0; i < shown.pages.length; i++) await shown.go(i);
        shown.close();
        return { alts: shown.pages.map(p => p.alt).join(' | '), text: written.map(w => w.text).join(' | '), written: [...written] };
    };
    // Less than an hour is told in minutes, never as no hours.
    const short = await drawn([film('Uno', '2026-03-01T20:00:00Z', 3360, { Finished: true }), film('Dos', '2026-03-02T20:00:00Z', 120, { Finished: true }),
        film('Tres', '2026-03-03T20:00:00Z', 90, { Finished: true })]);
    assert.ok(!/(^|[^\d,])0 horas/.test(short.text + short.alts), 'no hours at all: ' + short.text);
    assert.match(short.text, /56 minutos/);
    assert.match(short.text, /2 minutos/);
    assert.match(short.alts, /Resumen de 2026: 1 hora, de películas y series/);
    assert.match((await drawn([film('Uno', '2026-03-01T20:00:00Z', 60, { Finished: true })])).alts, /Resumen de 2026: 1 minuto, de películas y series/);
    assert.match((await drawn([film('Uno', '2026-03-01T20:00:00Z', 3540, { Finished: true })])).alts, /Resumen de 2026: 59 minutos, de películas y series/);

    // Music without the name of who sings it.
    const nameless = await drawn([1, 2, 3, 4, 5].map(n => song('C' + n, null, `2026-05-02T0${n}:00:00Z`)));
    assert.match(nameless.alts, /Tu música: 15 minutos y 5 canciones\. /);
    assert.ok(/minutos y 5 canciones/.test(nameless.text) && !/artista/.test(nameless.text + nameless.alts), nameless.text);
    const named = await drawn([1, 2, 3, 4, 5].map(n => song('C' + n, 'Grupo', `2026-05-02T0${n}:00:00Z`)));
    assert.match(named.alts, /Tu música: 15 minutos, 5 canciones y 1 artista\. /);
    assert.match(named.text.replaceAll(' | ', ' '), /minutos, 5 canciones y 1 artista/, named.text);

    // The place of who looks is read over its bar and beside it, wherever the bar ends.
    const rank = await drawn([film('Uno', '2026-03-01T20:00:00Z', 7200, { Finished: true })], { Ranking: { Hours: [100, 85, 40, 30, 5], Place: 4 } });
    const colors = (text, from = rank) => from.written.filter(w => w.text === text).map(w => w.color + ' ' + w.clip).sort();
    same(colors('4.º Tú'), ['#1d1346 nonzero', '#fff evenodd'], 'its own label, dark inside the bar and white outside');
    same(colors('30 horas'), ['#1d1346 nonzero', '#fff evenodd'], 'and its own hours');
    same([colors('1.º'), colors('100 horas'), colors('5.º')], [['#fff undefined'], ['#fff undefined'], ['#fff undefined']], 'the others are only white');
    // The server sends the hours rounded, and rounding them again must not give another figure than the other screens.
    const twice = await drawn([film('Uno', '2026-03-01T20:00:00Z', 433692, { Finished: true })], { Ranking: { Hours: [500, 120.5, 2.2], Place: 2 } });
    assert.match(twice.alts, /Has visto 120 horas\..*Clasificación: puesto 2 de 3, con 120 horas\./);
    same([colors('120 horas', twice).filter(ink => !ink.endsWith('undefined')).length, colors('121 horas', twice).length], [2, 0], 'its own hours as on the other screens');
    // But never fewer hours than whoever comes next, whose figure the server has rounded.
    const close = await drawn([film('Uno', '2026-03-01T20:00:00Z', 433692, { Finished: true })], { Ranking: { Hours: [500, 120.5, 120.5], Place: 2 } });
    const row = text => close.written.filter(w => w.text === text).map(w => w.clip || 'plain').sort();
    same([row('121 horas'), row('120 horas').filter(clip => clip !== 'plain')], [['evenodd', 'nonzero', 'plain'], []], 'the order of the list is kept');
    assert.match(close.alts, /Clasificación: puesto 2 de 3, con 121 horas\./);
    // Nor more than whoever comes before: the server rounds two hours and a quarter down, and here they would go up.
    const under = await drawn([film('Uno', '2026-03-01T20:00:00Z', 8100, { Finished: true })], { Ranking: { Hours: [5, 2.2, 2.2], Place: 3 } });
    same([under.written.filter(w => w.text === '2,2 horas').length, under.written.filter(w => w.text === '2,3 horas' && w.clip).length], [3, 0], 'the last one does not pass the one before');
    const little = await drawn([film('Uno', '2026-03-01T20:00:00Z', 90)], { Ranking: { Hours: [5, 0, 0], Place: 2 } });
    assert.match(little.alts, /Clasificación: puesto 2 de 3, con 2 minutos\./);
    // In another time zone the year of the server is not cut at the same moment, and then its figure stays.
    const apart = await drawn([film('Uno', '2026-03-01T20:00:00Z', 7200, { Finished: true })], { Ranking: { Hours: [500, 120.5, 2.2], Place: 2 } });
    assert.match(apart.alts, /con 121 horas\./);

    // Opening another one, also before the first has finished, leaves one screen and not two.
    const one = await api.open(data([film('A', '2026-03-01T10:00:00Z', 9000)]), { url: path => path, token: () => 'mock', now: NOW });
    const [two, three] = await Promise.all(['B', 'C'].map(name => api.open(data([film(name, '2026-03-01T10:00:00Z', 9000)]), { url: path => path, token: () => 'mock', now: NOW })));
    assert.equal(window.document.querySelectorAll('.ai-wrapped').length, 1, 'one at a time');
    assert.equal(window.document.querySelector('.ai-wrapped'), three.node);
    one.close();
    two.close();
    assert.equal(window.document.querySelector('.ai-wrapped'), three.node, 'closing the ones before does nothing');
    three.node.dispatchEvent(new window.KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    assert.equal(window.document.querySelector('.ai-wrapped'), null, 'and Escape closes it');
    // The script can arrive twice, when the block of the profile is made again while it loads. It must be the same one.
    const known = window.PersonalAIWrapped;
    window.eval(readFileSync('src/Web/wrapped.js', 'utf8'));
    assert.equal(window.PersonalAIWrapped, known, 'loaded twice, it is still one');
}

async function screen() {
    const doc = window.document;
    const long = 'Supercalifragilisticoespialidoso'.repeat(9);
    const covers = [];
    window.Image = class { set src(value) { covers.push(value); setTimeout(() => value.includes('bad') ? this.onerror() : this.onload()); } get width() { return 200; } get height() { return 300; } };
    const calls = [];
    let refuse = true, broken = false;
    window.fetch = async (url, options) => {
        calls.push([String(url), options]);
        return url.includes('gone') ? { ok: false } : { ok: true, blob: async () => new window.Blob(['mp3']) };
    };
    const players = [];
    window.Audio = class { paused = true; constructor() { players.push(this); } async play() { if (broken) throw Object.assign(Error(), { name: 'NotSupportedError' }); if (refuse) { refuse = false; throw Object.assign(Error(), { name: 'NotAllowedError' }); } this.paused = false; }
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
    // An older browser draws them with square corners.
    context.roundRect = undefined;
    for (let i = 0; i < 11; i++) { await shown.go(i); }
    delete context.roundRect;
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
    sound.focus();
    sound.click();
    assert.ok(!sound.disabled, 'a button that is turned off loses the focus, and the keys with it');
    await wait();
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

    // A browser drops, without saying so, what passes ten downloads in a second.
    const every = [], times = [];
    window.HTMLAnchorElement.prototype.click = function () { every.push(this.download); times.push(Date.now()); };
    overlay.querySelector('.all').click();
    for (let i = 0; i < 300 && overlay.querySelector('.note').textContent !== 'Imágenes descargadas.'; i++) await wait();
    assert.equal(every.length, 10, 'all of them');
    assert.ok(times.every((time, i) => !i || time - times[i - 1] >= 100), 'one after another, not in a burst');
    assert.deepEqual([every[0], every[9]], ['wrapped-2026-01-time.png', 'wrapped-2026-10-summary.png']);
    assert.equal(overlay.dataset.page, 'time', 'the screen does not move');

    press('Escape');
    assert.equal(doc.querySelector('.ai-wrapped'), null);
    assert.equal(players[0].paused, true, 'the music stops');
    assert.equal(doc.activeElement.id, 'opener');
    assert.ok(calls.every(([url]) => !/Sessions|Playing/.test(url)), 'Jellyfin is not told that something is playing');

    // Songs that this browser cannot play: a few tries, the button goes, and the keys still reach the screen.
    calls.length = 0;
    broken = true;
    const eight = Array.from({ length: 8 }, (_, i) => 'ok' + i);
    const failing = await api.open(data(eight.map(id => song('C' + id, 'Grupo', '2026-05-02T10:00:00Z', { Item: id })), { Visible: eight }),
        { url: path => path, token: () => 'mock', now: NOW });
    const mute = failing.node.querySelector('.sound');
    mute.focus();
    mute.click();
    for (let i = 0; i < 100 && !mute.hidden; i++) await wait();
    assert.ok(mute.hidden, 'the button goes when nothing can be played');
    assert.equal(calls.length, 3, 'without downloading every song');
    assert.equal(failing.node.querySelector('.note').textContent, 'No se pudo reproducir la música.');
    assert.equal(doc.activeElement, failing.node);
    failing.close();
    broken = false;

    // Who did not listen to music has no button, and going back closes it. The profile turns its button off while
    // this loads, so the focus is no longer there, and it says which one it was.
    doc.activeElement.blur();
    assert.equal(doc.activeElement, doc.body);
    await api.open(data([film('A', '2026-03-01T10:00:00Z', 9000)]), { url: path => path, token: () => 'mock', now: NOW, back: doc.getElementById('opener') });
    assert.equal(doc.querySelector('.ai-wrapped .sound'), null);
    window.dispatchEvent(new window.Event('popstate'));
    assert.equal(doc.querySelector('.ai-wrapped'), null);
    assert.equal(doc.activeElement.id, 'opener', 'the focus goes back to what opened it');
}

// A link: what is sent to create it, and what somebody without an account sees.
async function links() {
    const doc = window.document, press = (node, key) => node.dispatchEvent(new window.KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
    const until = async done => { for (let i = 0; i < 200 && !done(); i++) await wait(); assert.ok(done()); };
    // The theme song of what was seen the most, after the own songs, and only of what has one.
    const themed = (rows, more) => stats(rows, { Visible: ['s1', 's2', 'f1', 'c1'], Themes: { s1: 't1', f1: 't3' }, ...more }).tracks;
    const seen = [film('F', '2026-03-01T10:00:00Z', 9000, { Item: 'f1' }), episode('Sin', 1, '2026-03-02T10:00:00Z', 9000, { SeriesItem: 's2' }), episode('Con', 1, '2026-03-02T10:00:00Z', 900, { SeriesItem: 's1' })];
    same(themed(seen), ['t1', 't3'], 'the theme song of the series, and then of the films');
    same(themed([...seen, song('C', 'G', '2026-03-02T10:00:00Z', { Item: 'c1' })]), ['c1', 't1', 't3'], 'the own songs go first');
    same(themed(seen, { Visible: [] }), [], 'nothing of what cannot be seen');
    same(themed(seen, { Themes: undefined }), [], 'a server without them');

    const nights = [1, 2, 3].map(n => film('N' + n, `2026-05-0${n}T01:07:00Z`, 3600, { Finished: true, Item: 'secret-id' + n }));
    const types = [];
    window.HTMLCanvasElement.prototype.toBlob = function (done, type) { types.push(type); done(new window.Blob(['jpg'], { type })); };
    let asked, sent, answer = true;
    window.confirm = text => { asked = text; return answer; };
    const link = { ask: '¿Seguro?', create: async pages => { sent = pages; return { address: 'https://example.test/x#1', about: 'Caduca pronto.' }; } };
    const options = { url: path => path, token: () => 'mock', now: NOW };
    const plainOne = await api.open(data(nights), options);
    assert.equal(plainOne.node.querySelector('.link'), null, 'no button when it cannot be shared');
    const shown = await api.open(data(nights, { Ranking: { Hours: [30, 3, 1], Place: 2 } }), { ...options, link });
    const button = shown.node.querySelector('.link'), note = shown.node.querySelector('.note');
    answer = false;
    button.click(); await wait();
    assert.ok(asked === '¿Seguro?' && !sent, 'it asks first');
    answer = true;
    written.length = 0;
    button.click();
    await until(() => note.querySelector('input'));
    same(sent.map(p => p.Key), ['intro', 'time', 'films', 'night', 'summary'], 'every screen but the place among the others');
    assert.ok(sent.every(p => p.Image === Buffer.from('jpg').toString('base64') && p.Alt) && types.every(t => t === 'image/jpeg'));
    const drawn = written.map(w => w.text).join(' | ');
    assert.ok(/Búho/.test(drawn) && !/3:07|Lo más tarde|Puesto/.test(drawn + JSON.stringify(sent)), 'neither at what time something began: ' + drawn);
    assert.ok(!JSON.stringify(sent).includes('secret-id'), 'no ID of the library');
    assert.match(note.textContent, /^Copia el enlace\. Caduca pronto\.$/);
    assert.equal(note.querySelector('input').value, 'https://example.test/x#1');
    note.querySelector('input').focus();
    press(note.querySelector('input'), 'ArrowRight'); await wait();
    assert.equal(shown.node.dataset.page, 'intro', 'the arrows move through the address');
    let copied;
    Object.defineProperty(window.navigator, 'clipboard', { configurable: true, value: { writeText: async text => { copied = text; } } });
    button.click();
    await until(() => /^Enlace copiado/.test(note.textContent));
    assert.equal(copied, 'https://example.test/x#1');
    link.create = async () => { throw Error('No cabe.'); };
    button.click();
    await until(() => note.textContent === 'No cabe.');
    shown.close();
    assert.equal(shown.node.querySelector('.video'), null, 'no video when nobody can see it');

    // The video for the apps: every screen, also the place among the others, with its two halves side by side.
    const placed = [];
    context.drawImage = (...all) => placed.push(all.slice(1));
    // Something between 200 and 700, and between 1400 and 1500.
    context.getImageData = (x, y, w, h) => {
        const pixels = new Uint8ClampedArray(w * h * 4);
        for (const [top, bottom, left, right] of [[200, 700, 100, 500], [1400, 1500, 100, 900]])
            for (let row = top; row < bottom; row++) pixels.fill(255, (row * w + left) * 4, (row * w + right) * 4);
        return { data: pixels };
    };
    const sizes = [], blob = window.HTMLCanvasElement.prototype.toBlob;
    window.HTMLCanvasElement.prototype.toBlob = function (...all) { sizes.push([this.width, this.height]); blob.apply(this, all); };
    const video = { text: 'Vídeo para sus apps', ask: '¿Vídeo?', create: async (pages, tracks) => { sent = [pages, tracks]; return 'En marcha.'; } };
    const filmed = await api.open(data([...nights, song('C', 'G', '2026-03-02T10:00:00Z', { Item: 'c1' })], { Visible: ['c1'], Ranking: { Hours: [30, 3, 1], Place: 2 } }), { ...options, video });
    const film2 = filmed.node.querySelector('.video'), said = filmed.node.querySelector('.note');
    sent = undefined;
    answer = false;
    film2.click(); await wait();
    assert.ok(asked === '¿Vídeo?' && !sent, 'it asks first');
    answer = true;
    placed.length = 0;
    film2.click();
    await until(() => said.textContent === 'En marcha.');
    same(sent[0].map(p => p.Key), filmed.pages.map(p => p.key), 'every screen');
    assert.ok(sent[0].some(p => p.Key === 'ranking') && sizes.every(([w, h]) => w === 1920 && h === 1080), 'as wide as a television');
    same(sent[1], ['c1'], 'and what plays');
    // The first screen splits between the two: 400 x 500 and 800 x 100, in the middle of 1920.
    same(placed.slice(0, 2), [[100, 200, 400, 500, 295, 330, 400, 500], [100, 1400, 800, 100, 825, 530, 800, 100]], 'one beside the other');
    assert.equal(film2.textContent, 'Vídeo para sus apps');
    // The same for an administrator who makes many, without opening any.
    const [before, wideOnes] = [doc.querySelectorAll('.ai-wrapped').length, sizes.length];
    const alone = await api.film(data([...nights, song('C', 'G', '2026-03-02T10:00:00Z', { Item: 'c1' })], { Visible: ['c1'], Ranking: { Hours: [30, 3, 1], Place: 2 } }), { url: options.url, now: options.now });
    same(alone.pages.map(p => [p.Key, p.Alt]), sent[0].map(p => [p.Key, p.Alt]), 'with the same screens');
    same(alone.tracks, sent[1], 'and the same music');
    assert.equal(doc.querySelectorAll('.ai-wrapped').length, before, 'and nothing opens');
    assert.ok(sizes.length === wideOnes + alone.pages.length && sizes.every(([w, h]) => w === 1920 && h === 1080));
    video.create = async () => { throw Error('Ya hay otro.'); };
    film2.click();
    await until(() => said.textContent === 'Ya hay otro.');
    filmed.close();

    // The page of the link has nothing behind, so it does not close.
    const got = [], drawings = [];
    let fail = true;
    context.drawImage = (...all) => drawings.push(all.length);
    const info = { Name: 'Ana', Year: 2026, Pages: [{ Key: 'intro', Alt: 'Uno' }, { Key: 'summary', Alt: 'Dos' }] };
    const open = await api.shared(info, async page => { got.push(page); if (page === '1' && fail) throw Error(); return new window.Blob(['jpg']); });
    const say = open.node.querySelector('.say');
    await until(() => got.length === 2);
    assert.ok(say.textContent === 'Uno' && drawings.at(-1) === 5, 'the picture is the screen');
    assert.ok(!open.node.querySelector('.close') && !open.node.querySelector('.sound') && !open.node.querySelector('.link') && open.node.querySelector('.share'));
    assert.equal(open.node.getAttribute('aria-modal'), null);
    press(open.node, 'Escape');
    window.dispatchEvent(new window.Event('pagehide'));
    assert.ok(open.node.isConnected, 'it stays open');
    const tab = new window.KeyboardEvent('keydown', { key: 'Tab', bubbles: true, cancelable: true });
    open.node.dispatchEvent(tab);
    assert.ok(!tab.defaultPrevented, 'and the focus can leave it');
    written.length = 0;
    press(open.node, 'ArrowRight'); await wait();
    assert.ok(say.textContent === 'Dos' && /No se pudo cargar esta pantalla/.test(written.map(w => w.text).join(' ')));
    fail = false;
    press(open.node, 'ArrowLeft'); await wait();
    press(open.node, 'ArrowRight'); await wait();
    assert.equal(drawings.length, 3, 'what failed is asked for again');
    same(got.filter(page => page === '0'), ['0'], 'and what did not, is not');
    // The video of the link comes later, with the music inside. It is brought once for both.
    const bar = open.node.querySelector('.sound');
    assert.ok(!bar && !open.node.querySelector('.video'));
    let brought = 0, broke = true;
    open.offer(async () => { brought++; if (broke) throw Error('Ahora no'); return new window.Blob(['mp4']); }, true);
    const [sound, take] = [open.node.querySelector('.sound'), open.node.querySelector('.video')], status = open.node.querySelector('.note');
    assert.ok(sound.textContent.includes('Poner música') && take.textContent.includes('Descargar vídeo'));
    take.click(); await until(() => status.textContent === 'Ahora no');
    broke = false;
    const saves = [];
    window.HTMLAnchorElement.prototype.click = function () { saves.push(this.download); };
    take.click(); await until(() => status.textContent === 'Vídeo descargado.');
    same(saves, ['wrapped-2026.mp4']);
    sound.click(); await until(() => sound.textContent.includes('Quitar música'));
    assert.equal(brought, 2, 'what failed is asked for again, and what is here is not');
    open.close();
    const quiet = await api.shared(info, async () => new window.Blob(['jpg']));
    quiet.offer(async () => assert.fail(), false);
    assert.ok(!quiet.node.querySelector('.sound') && quiet.node.querySelector('.video'), 'a video without music has no button for it');
    quiet.close();
    quiet.offer(async () => assert.fail(), true);
    delete context.drawImage;

    // The page itself.
    const visit = async (hash, reply) => {
        const dom = new JSDOM(readFileSync('src/Web/shared.html', 'utf8').replace(/<script.*<\/script>/g, ''), { url: 'https://example.test/jellyfin/AI/Wrapped/Shared?x=1' + hash, runScripts: 'outside-only' });
        const calls = [], shows = [];
        dom.window.fetch = async (url, options) => { calls.push([String(url), options.headers['X-Wrapped-Link']]); return reply(String(url)); };
        const offers = [];
        dom.window.PersonalAIWrapped = { shared: async (data, fetched) => { shows.push(data); await fetched('0'); return { offer: (bring, music) => offers.push([bring, music]) }; } };
        dom.window.setTimeout = done => setTimeout(done, 0);
        dom.window.eval(readFileSync('src/Web/shared.js', 'utf8'));
        await wait(); await wait(); await wait();
        for (const [bring] of offers) await bring();
        const result = { calls, shows, offers, text: dom.window.document.querySelector('p')?.textContent, title: dom.window.document.title };
        dom.window.close();
        return result;
    };
    const secret = 'ab'.repeat(16);
    const good = await visit('#' + secret, () => ({ ok: true, json: async () => info, blob: async () => 'x' }));
    same(good.calls, ['Data', '0'].map(what => ['https://example.test/jellyfin/AI/Wrapped/Shared/' + what, secret]), 'the secret is never in an address');
    assert.ok(good.shows.length === 1 && good.text === undefined && good.title === 'Wrapped 2026 de Ana');
    assert.equal(good.offers.length, 0, 'an older link has no video');
    let looked = 0;
    const later = await visit('#' + secret, url => ({ ok: true, blob: async () => 'x', json: async () => ({ ...info, Working: ++looked < 3, Film: looked >= 3, Music: true }) }));
    same(later.calls.map(call => call[0].split('/').pop()), ['Data', '0', 'Data', 'Data', 'Film'], 'the video is waited for, and only asked for when wanted');
    assert.ok(later.shows.length === 1 && later.offers.length === 1 && later.offers[0][1] === true && later.calls.every(call => call[1] === secret));
    let tries = 0;
    const cut = await visit('#' + secret, () => { if (++tries > 2) return { ok: false, status: 503 }; return { ok: true, blob: async () => 'x', json: async () => ({ ...info, Working: true }) }; });
    assert.ok(cut.text === undefined && cut.offers.length === 0, 'without the video the screens stay');
    const ended = await visit('#' + secret, () => ({ ok: false, status: 404 }));
    assert.match(ended.text, /ha caducado o se ha anulado/);
    assert.match((await visit('#' + secret, () => ({ ok: false, status: 503 }))).text, /Ahora no se puede abrir/);
    const none = await visit('', () => assert.fail());
    assert.ok(!none.calls.length && /no es válido/.test(none.text));
}

(async () => {
    counting();
    abandoned();
    conditions();
    await words();
    await screen();
    await links();
    window.close();
    console.log('PASS - Wrapped counts, screens, sharing, links, music and keyboard');
})().catch(error => { console.error(error); process.exit(1); });
