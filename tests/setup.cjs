// The page of the dashboard, offline. Run with jsdom available in NODE_PATH.
const { JSDOM } = require('jsdom');
const { readFileSync } = require('node:fs');
const { pathToFileURL } = require('node:url');
const assert = require('node:assert/strict');

async function run() {
    const html = readFileSync('src/Web/setup.html', 'utf8');
    const dom = new JSDOM(html, { url: 'http://192.168.0.10:8096/web/index.html', pretendToBeVisual: true });
    const { window } = dom, doc = window.document;
    const view = doc.querySelector('[data-role=page]');
    assert.equal(view.dataset.controller, '__plugin/personalsync.js');
    const services = () => ({
        Trakt: { Id: null, Secret: false, Ready: false, Callback: 'urn:ietf:wg:oauth:2.0:oob' },
        AniList: { Id: '123', Secret: false, Ready: true, Callback: 'https://anilist.co/api/v2/oauth/pin' },
        MyAnimeList: { Id: null, Secret: false, Ready: false, Callback: 'http://localhost:8765/callback' }
    });
    let info = { Broken: false, Enabled: false, Empty: true, Own: null, Key: true, Name: 'Casa', Peers: [], Plain: [], Services: services() };
    let found, fails, asked = [], state = 'Waiting', allows = null, question, answer = true, copied;
    window.ApiClient = { accessToken: () => 'mock', getCurrentUserId: () => 'abc', serverAddress: () => 'http://192.168.0.10:8096', getUrl: p => 'http://192.168.0.10:8096/' + p };
    Object.assign(globalThis, { window, document: doc, confirm: text => { question = text; return answer; } });
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { clipboard: { writeText: async text => { copied = text; } } } });
    globalThis.fetch = async (url, options) => {
        assert.equal(options.headers.Authorization, 'MediaBrowser Token="mock"');
        const operation = url.split('/AI/Setup')[1].slice(1);
        if (!operation) return { ok: true, status: 200, json: async () => structuredClone(info) };
        const data = JSON.parse(options.body);
        asked.push([operation, data]);
        if (fails) { const code = fails; fails = undefined; return { ok: false, status: 409, json: async () => ({ Error: code }) }; }
        const body = { Look: found, Check: { State: state, Match: allows }, Add: { Code: 'PSYNC1-secret' }, Renew: { Code: 'PSYNC1-again' }, Accept: { Name: '<img src=x>' } }[operation];
        return { ok: true, status: body ? 200 : 204, json: async () => body };
    };
    const tick = () => new Promise(resolve => setTimeout(resolve, 15));
    const buttons = () => [...view.querySelectorAll('button')].filter(b => !b.closest('[hidden]'));
    const find = text => buttons().find(b => b.textContent === text);
    const click = async text => { assert.ok(find(text), text + ' in ' + buttons().map(b => b.textContent)); find(text).click(); await tick(); };
    const input = text => [...view.querySelectorAll('label')].find(l => l.firstChild.textContent === text)?.querySelector('input,textarea');
    const last = operation => asked.filter(a => a[0] === operation).at(-1)?.[1];
    const show = async () => { view.dispatchEvent(new window.Event('viewshow')); await tick(); await tick(); };

    const { default: controller, exposed } = await import('data:text/javascript;base64,' + readFileSync('src/Web/setup.js').toString('base64'));
    controller(view);
    await show();
    assert.match(view.textContent, /Todavía no hay ninguno/);
    assert.equal(view.querySelector('.ps-switch'), null, 'nothing to turn on yet');

    // Find another server, and get a code for its administrator.
    await click('Añadir un servidor');
    input('Dirección del otro Jellyfin').value = 'b.test/web';
    found = { Url: 'https://b.test', State: 'Unknown' };
    await click('Buscar');
    assert.match(view.querySelector('.ps-panel [role=alert]').textContent, /Dirección no encontrada/);
    fails = 'Http';
    await click('Buscar');
    assert.match(view.querySelector('.ps-panel .ps-error').textContent, /https:\/\//);
    found = { Url: 'https://b.test', State: 'Found', Version: '12.4.0', Plugin: true, Name: 'Amigo' };
    await click('Buscar');
    assert.ok(!view.querySelector('.ps-error') && !find('Buscar'), 'one step at a time');
    assert.equal(input('Dirección del otro Jellyfin').value, 'https://b.test');
    assert.equal(input('Nombre para reconocerlo').value, 'Amigo');
    assert.equal(input('Dirección de este servidor').value, '', 'an address of the local network is of no use to the other server');
    input('Dirección de este servidor').value = 'https://a.test';
    fails = 'NameTaken';
    await click('Crear código');
    assert.match(view.querySelector('.ps-error').textContent, /Ya hay un servidor con ese nombre/);
    assert.equal(input('Dirección de este servidor').value, 'https://a.test', 'an error keeps what was written');
    info = { ...info, Enabled: true, Empty: false, Peers: [{ Name: 'Amigo', Url: 'https://b.test', Accounts: 0 }] };
    await click('Crear código');
    assert.deepEqual(last('Add'), { Name: 'Amigo', Url: 'https://b.test', Own: 'https://a.test' });
    assert.equal(input('Código').value, 'PSYNC1-secret');
    await click('Copiar código');
    assert.equal(copied, 'PSYNC1-secret');
    assert.match(view.querySelector('.ps-server').textContent, /Falta el otro servidor.*ninguna cuenta vinculada.*Tengo un código/);
    assert.ok(view.querySelector('.ps-card>.ps-note').hidden, 'nobody can link an account yet');
    await click('Hecho');
    assert.doesNotMatch(view.innerHTML, /PSYNC1-secret/, 'the code goes away');

    state = 'Ready';
    info.Peers[0].Accounts = 2;
    info.Own = 'https://a.test';
    await show();
    assert.match(view.querySelector('.ps-server').textContent, /Conectado.*2 cuentas vinculadas/);
    assert.ok(view.querySelector('.ps-card>.ps-note').hidden, 'the accounts are already linked');
    info.Peers[0].Accounts = 0;
    await show();
    assert.ok(!view.querySelector('.ps-card>.ps-note').hidden && /Siguiente paso/.test(view.querySelector('.ps-card>.ps-note').textContent));
    info.Peers[0].Accounts = 2;
    await show();
    assert.equal(view.querySelector('.ps-card>.ps-note a').getAttribute('href'), '#/userprofile?userId=abc');
    await click('Crear otro código');
    assert.equal(input('Dirección de este servidor').value, 'https://a.test');
    await click('Crear código');
    assert.deepEqual(last('Renew'), { Name: 'Amigo', Own: 'https://a.test' });
    await click('Cambiar dirección');
    input('Nueva dirección').value = 'https://c.test';
    input('Nueva dirección').dispatchEvent(new window.KeyboardEvent('keydown', { key: 'Enter' }));
    await tick();
    assert.deepEqual(last('Move'), { Name: 'Amigo', Url: 'https://c.test' }, 'Enter saves');
    answer = false;
    await click('Quitar');
    assert.ok(!last('Remove') && /2 cuentas dejarán/.test(question));
    answer = true;
    await click('Quitar');
    assert.deepEqual(last('Remove'), { Name: 'Amigo' });

    // Without HTTPS, only after a warning.
    const place = url => exposed(new URL(url));
    assert.deepEqual(['http://203.0.113.7:8096', 'http://jelly.example.com:5946', 'http://172.32.0.1', 'https://jelly.example.com', 'http://192.168.0.10:8096', 'http://172.17.0.2', 'http://nas:8096', 'http://nas.local', 'http://[::1]', 'http://localhost'].map(place),
        [true, true, true, false, false, false, false, false, false, false]);
    await click('Añadir un servidor');
    input('Dirección del otro Jellyfin').value = 'http://b.test:5946/web/';
    asked = [];
    answer = false;
    await click('Buscar');
    assert.ok(!asked.length && /sin https/.test(question) && /va cifrado/.test(question), 'nothing is asked without a yes');
    answer = true;
    found = { Url: 'http://b.test:5946', State: 'Found', Version: '12.4.0', Plugin: false, Name: 'Amigo' };
    await click('Buscar');
    assert.deepEqual(last('Look'), { Url: 'http://b.test:5946/web/', Http: true });
    assert.ok(/no tiene el plugin ni https/.test(view.querySelector('.ps-panel').textContent) && !find('Añadir'), 'a session would travel in the clear');
    await click('Cancelar');
    await click('Añadir un servidor');
    input('Dirección del otro Jellyfin').value = 'http://b.test:5946';
    found.Plugin = true;
    await click('Buscar');
    input('Dirección de este servidor').value = 'https://a.test';
    info.Peers[0].Url = 'http://b.test:5946';
    await click('Crear código');
    assert.deepEqual(last('Add'), { Name: 'Amigo', Url: 'http://b.test:5946', Own: 'https://a.test', Http: true });
    assert.match(view.textContent, /Desde su red local, no por Internet/);
    assert.match(view.querySelector('.ps-server').textContent, /Sin https/);
    await click('Hecho');
    await click('Tengo un código');
    input('Pega el código que te han enviado').value = 'PSYNC1-x';
    answer = false;
    fails = 'CodeHttp';
    await click('Conectar');
    assert.ok(!last('Accept').Http && find('Conectar'));
    answer = true;
    fails = 'CodeHttp';
    await click('Conectar');
    assert.deepEqual(last('Accept'), { Code: 'PSYNC1-x', Http: true });
    info.Peers[0].Url = 'https://b.test';
    await show();

    // The accounts with the same Trakt, when both administrators want it.
    const own = () => view.querySelector('.ps-server .ps-switch input');
    const flip = async on => { own().checked = on; own().dispatchEvent(new window.Event('change')); await tick(); await tick(); };
    answer = false;
    await flip(true);
    assert.ok(!last('Match') && !own().checked && /no se deshace/.test(question), 'nothing without a yes');
    answer = true;
    fails = 'Disk';
    await flip(true);
    assert.ok(!own().checked && /no ha podido guardar/.test(view.querySelector('.ps-server .ps-error').textContent));
    info.Peers[0].Match = true;
    allows = 'Off';
    await flip(true);
    assert.deepEqual(last('Match'), { Name: 'Amigo', On: true });
    assert.match(view.querySelector('.ps-server').textContent, /Falta que el administrador de Amigo.*Falta configurar Trakt/);
    allows = 'Old';
    info.Services.Trakt.Ready = true;
    await show();
    assert.ok(/actualizar el plugin a la versión 2\.6/.test(view.querySelector('.ps-server').textContent) && !/Falta configurar/.test(view.querySelector('.ps-server').textContent));
    allows = 'Ready';
    await show();
    assert.match(view.querySelector('.ps-server').textContent, /Activado en los dos servidores/);
    const had = info.Key, traktPill = () => [...view.querySelectorAll('summary')].find(x => /^Trakt/.test(x.textContent)).querySelector('.ps-pill').textContent;
    info.Key = false;
    await show();
    assert.equal(traktPill(), 'Solo para vincular cuentas');
    info.Peers[0].Match = false;
    await show();
    assert.equal(traktPill(), 'Falta la clave');
    info.Peers[0].Match = true;
    info.Key = had;
    await show();
    await flip(false);
    assert.deepEqual(last('Match'), { Name: 'Amigo', On: false });
    info.Peers[0].Match = false;
    allows = null;
    info.Services.Trakt.Ready = false;

    // The other side. What comes from a server is never HTML.
    await click('Tengo un código');
    input('Pega el código que te han enviado').value = 'PSYNC1-x';
    fails = 'Code';
    await click('Conectar');
    assert.match(view.querySelector('.ps-error').textContent, /El código no está completo/);
    await click('Conectar');
    assert.deepEqual(last('Accept'), { Code: 'PSYNC1-x' });
    assert.ok(view.textContent.includes('<img src=x>') && !view.querySelector('img'));

    // One without the plugin, and without the key that it needs.
    info.Key = false;
    await show();
    assert.deepEqual([...view.querySelectorAll('.ps-pill')].map(p => p.textContent).slice(-3), ['Sin configurar', 'Falta la clave', 'Sin configurar']);
    await click('Añadir un servidor');
    found = { Url: 'https://d.test', State: 'Found', Version: '10.11.0', Plugin: false, Name: 'D' };
    await click('Buscar');
    assert.match(view.querySelector('.ps-panel').textContent, /Conexión rápida.*Falta una clave en este servidor/);
    assert.match(view.querySelector('.ps-panel code').textContent, /^PERSONAL_SYNC_KEY=[A-Za-z0-9+/]{43}=$/);
    await click('Añadir');
    assert.deepEqual(last('AddPlain'), { Name: 'D', Url: 'https://d.test' });

    // The services. A stored secret is never shown.
    info.Key = true;
    info.Services.Trakt = { Id: 'client', Secret: true, Ready: true, Callback: 'urn:x' };
    await show();
    const trakt = view.querySelector('details');
    assert.match(trakt.textContent, /Trakt.*Configurado.*Hay uno guardado/);
    assert.equal(trakt.querySelector('input[type=password]').value, '');
    trakt.querySelector('.ps-main').click();
    await tick();
    assert.deepEqual(last('Service'), { Service: 'Trakt', Id: 'client', Secret: '' });

    await click('Guardar nombre');
    assert.deepEqual(last('Rename'), { Name: 'Casa' });
    const power = view.querySelector('.ps-switch input');
    power.checked = false;
    power.dispatchEvent(new window.Event('change'));
    await tick();
    assert.deepEqual(last('Turn'), { On: false });

    info = { Broken: true };
    await show();
    assert.ok(/sync\.json tiene un error/.test(view.textContent) && buttons().length === 0, 'a broken file is not touched');
    globalThis.fetch = async () => { throw new TypeError('offline'); };
    await show();
    assert.match(view.textContent, /No hay conexión con Jellyfin/);
    assert.ok(find('Reintentar'));
    console.log('Dashboard page checks passed');
}
run().catch(error => { console.error(error); process.exitCode = 1; });
