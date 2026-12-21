// Offline Jellyfin profile fixture. Run with jsdom available in NODE_PATH.
const { JSDOM } = require('jsdom');
const { readFileSync } = require('node:fs');
const assert = require('node:assert/strict');

async function run() {
    const dom = new JSDOM('<div id="userProfilePage"><div class="readOnlyContent"></div></div>', {
        url: 'https://example.test/jellyfin/web/index.html', runScripts: 'outside-only'
    });
    const window = dom.window;
    const doc = window.document;
    const script = doc.createElement('script');
    script.src = '/jellyfin/AI/profile.js';
    Object.defineProperty(doc, 'currentScript', { value: script });
    window.requestAnimationFrame = fn => window.setTimeout(fn, 0);
    window.ApiClient = { getCurrentUserId: () => 'abc', accessToken: () => 'mock',
        getUrl: path => '/jellyfin/' + path };
    let status = 'Pending';
    let issued;
    let approved = false;
    let linked = false;
    window.confirm = () => approved;
    const before = { Favorite: true, Played: true, Rating: 8, Position: 0, PlayCount: 2 };
    const after = { Favorite: false, Played: false, Rating: 0, Position: 0, PlayCount: 0 };
    const batch = { Id: '123', Source: '<img src=x>', Agent: 'Agent', Created: new Date().toISOString(),
        Skipped: 1, Matched: 1, Changes: 1 };
    window.fetch = async (url, opts) => {
        assert.equal(opts.headers.Authorization, 'MediaBrowser Token="mock"');
        const path = opts.method + ' ' + url.pathname.replace('/jellyfin/AI/', '');
        let body;
        if (path === 'GET Keys') body = [];
        else if (path === 'POST Keys') {
            issued = JSON.parse(opts.body);
            body = { Key: 'fixture' };
        } else if (path === 'GET Imports') body = [{ ...batch, Status: status }];
        else if (path === 'GET Imports/123') body = { ...batch, Status: status,
            Rows: [{ Title: 'Example', Type: 'Movie', Before: before, After: after }] };
        else if (path === 'POST Imports/123/Confirm') status = 'Applied';
        else if (path === 'POST Imports/123/Undo') status = 'Undone';
        else if (path === 'GET Sync') body = { Enabled: true, Name: 'A', Peers: ['B'],
            Links: linked ? [{ Peer: 'B', Id: '456' }] : [], Conflicts: [], Offline: [], Pending: 0 };
        else if (path === 'POST Sync/Invite') body = { Code: 'x'.repeat(43) };
        else if (path === 'POST Sync/Preview') body = { Id: '456', Mode: 'Merge', Counts: [
            { Server: 'B', Changes: 1, Missing: 0, Conflicts: 0, Ambiguous: 0 }] };
        else if (path === 'POST Sync/Confirm') linked = true;
        else if (path === 'POST Sync/Unlink') linked = false;
        else throw Error(path);
        return { ok: true, status: body ? 200 : 204, json: () => body };
    };
    window.eval(readFileSync('src/Web/profile.js', 'utf8'));
    const tick = () => new Promise(resolve => setTimeout(resolve, 25));
    const find = text => Array.from(doc.querySelectorAll('button')).find(b => b.textContent === text);
    const click = async text => { assert.ok(find(text), text); find(text).click(); await tick(); };
    await tick();
    const panel = doc.querySelector('.personal-ai');
    assert.equal(panel.querySelector('summary').textContent, 'Jellyfin Personal Sync & AI');
    panel.open = true;
    await tick();
    const form = panel.querySelector('form');
    assert.equal(form.querySelectorAll('input:checked').length, 0);
    assert.ok(form.elements.WriteRatings);
    form.elements.agent.value = 'Demo';
    form.elements.WriteRatings.checked = true;
    form.requestSubmit();
    await tick();
    assert.equal(issued, undefined);
    form.elements.Library.checked = true;
    form.requestSubmit();
    await tick();
    assert.ok(issued.Permissions.WriteRatings && !issued.Permissions.WritePlayed);
    assert.equal(panel.querySelector('img'), null);
    assert.ok(!find('Confirmar cambios'));
    await click('Revisar');
    assert.match(panel.textContent, /8 → 0/);
    await click('Confirmar cambios');
    assert.equal(status, 'Pending');
    approved = true;
    await click('Confirmar cambios');
    assert.equal(status, 'Applied');
    await click('Ver cambios');
    await click('Deshacer cambios');
    assert.equal(status, 'Undone');
    await click('Crear invitación');
    assert.equal(panel.querySelector('.sync-code').value, 'x'.repeat(43));
    await click('Vista previa');
    assert.ok(!linked && panel.textContent.includes('1 cambios'));
    await click('Confirmar y vincular');
    assert.ok(linked);
    await click('Desvincular');
    assert.ok(!linked);
    assert.equal(panel.querySelector('img'), null);
    dom.window.close();
    console.log('PASS - profile scopes, review, cancellation, confirmation, undo and text escaping');
}
run().catch(e => { console.error(e); process.exitCode = 1; });
