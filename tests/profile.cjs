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
    let seerr = true;
    let ticket = 'Pending';
    let importsFail = false;
    let quotaFull = true;
    let elsewhere = false;
    let approved = false;
    let linked = false;
    let keepLocal = true;
    let waiting = false, recognized = false, reviewed = false, stale = false;
    const draft = {Peer:'B',Id:'456',Mode:'Merge',Expires:new Date(Date.now()+300000).toISOString()};
    let prompt;
    const last = new Date().getFullYear() - 1;
    let another = false;
    let syncOff, titles, noEntry = false, extra = [], keyed = {Mal:true,Trakt:true,AniList:'123'};
    let yearly = {Enabled:false,Administrator:false,RecoveryRequired:false,Years:[]};
    let people = [], guests = [], down = false, slowList, links = [], tooBig = false, videos = [], channel = {}, busy = false, theirs = [], tooLarge = '', admitted = [], shutOut = '';
    let full = false, removed = false, hold, keys = [], listed = false;
    let keysFail = false, halfErased = false, preview;
    let quotaFail = false, requestsFail = false, mismatch = false, revokeFail = false;
    let remote = false;
    let remoteRules = {Send:0,Receive:0,Relay:false,Forward:false};
    let rules;
    let options, choices = [];
    let withdrawn;
    let csv;
    window.confirm = message => { prompt = message; return approved; };
    const before = { Favorite: true, Played: true, Rating: 8, Position: 0, PlayCount: 2 };
    const after = { Favorite: false, Played: false, Rating: 0, Position: 0, PlayCount: 0 };
    const batch = { Id: '123', Source: '<img src=x>', Agent: 'Agent', Created: new Date().toISOString(),
        Skipped: 1, Matched: 1, Changes: 1 };
    window.fetch = async (url, opts) => {
        assert.equal(opts.headers.Authorization, 'MediaBrowser Token="mock"');
        const path = opts.method + ' ' + url.pathname.replace('/jellyfin/AI/', '');
        let body;
        if (path === 'GET Keys' && keysFail) return {ok:false,status:500};
        if (path === 'GET Keys') body = keys;
        else if (path.startsWith('DELETE Keys/') && revokeFail) return {ok:false,status:404};
        else if (path.startsWith('DELETE Keys/')) keys = keys.filter(key => !path.endsWith('/' + key.Id));
        else if (withdrawn && ['GET Imports','GET Requests'].includes(path)) return {ok:false,status:403};
        else if (['GET Requests/Quota', 'GET Requests'].includes(path) && (path.endsWith('Quota') ? quotaFail : requestsFail)) return {ok:false,status:500};
        else if (path === 'GET Requests/Quota') body = { Movie: { Limit: 5, Remaining: 2, Days: 7 }, Tv: { Limit: 0 } };
        else if (path === 'GET Requests') body = { Enabled: seerr, Items: seerr ? [
            { ...batch, Status: ticket, Media: { Type: 'Series', Tmdb: 12, Title: '<img src=x>', Year: 2011, Seasons: [2] } }
        ] : [] };
        else if (path === 'POST Requests/123/Confirm') {
            if (quotaFull) body = { Status: 'QuotaExceeded', Required: 1,
                Quota: { Movie: { Limit: 5, Remaining: 2, Days: 7 }, Tv: { Limit: 1, Remaining: 0, Days: 30 } } };
            else if (elsewhere) body = { Status: 'AvailableElsewhere', Review: 'checked',
                Availability: { Servers: [{ Server:'C <img src=x>', Status:'EpisodesAvailable',
                    Qualities:['4K HDR'], Seasons:[{Season:2,Episodes:[1,3]}] }, {Server:'B', Status:'Unknown'}] } };
            else ticket = 'Submitted';
        }
        else if (path === 'POST Requests/123/ConfirmAnyway') {
            assert.deepEqual(JSON.parse(opts.body), {Review:'checked'});
            ticket = 'Submitted';
        }
        else if (path === 'POST Requests/123/Reject') ticket = 'Rejected';
        else if (path === 'POST Keys') {
            issued = JSON.parse(opts.body);
            body = { Id: 'new-key', Key: 'fixture' };
            if (listed) keys = [...keys, { Id: 'new-key', Name: issued.Name, Created: new Date().toISOString(), Permissions: issued.Permissions }];
        } else if (path === 'GET Imports') {
            if (importsFail) return { ok: false, status: 500, text: async () => '', json: async () => ({}) };
            body = [{ ...batch, Status: status }];
        }
        else if (path === 'GET Imports/123') body = { ...batch, Status: status, Hidden: status === 'Undoing' ? 3 : 0,
            Rows: [{ Title: 'Example', Type: 'Movie', Before: before, After: after }], ...preview };
        else if (path === 'POST Imports/123/Confirm') status = 'Applied';
        else if (path === 'POST Imports/123/Undo') status = 'Undone';
        else if (path === 'GET Sync' && withdrawn) body = { Enabled: true, Name: 'A', Restricted: true, Jellyfin: { Links: [] },
            Links: withdrawn.length > 0 ? [] : [{Id:'link-1',Peer:'B'}],
            Services: { Connections: withdrawn.length > 1 ? [] : [{Provider:1,Session:'trakt-1'}] } };
        else if (path === 'GET Sync' && syncOff) body = syncOff;
        else if (path === 'GET Sync') body = { Enabled: true, Name: 'A', Peers: ['B'],
            Waiting: waiting ? [draft] : [],
            Reviewed: reviewed ? [draft] : [],
            Claims: waiting && !recognized ? [{Id:'456', Peer:'B', Claimant:'Manuel <img src=x>',Mode:'Merge'}] : [],
            Jellyfin:{Servers:['D'],Links:remote ? [{Server:'D',Session:'session-1',Name:'Other <img src=x>',Mode:'Future',
                Rules:remoteRules,Sent:0,Received:0,Conflicts:0}] : []},
            Folders: [{Id:'folder',Name:'Movies <img src=x>'}],
            Services:{...keyed, Connections:[...extra,{Provider:1,Session:'trakt-1',Name:'Tester',Mask:0,Minutes:15,
                Ready:true,IncludeLinked:false,Exclude:[],Confirmed:0,Uncertain:0,Skipped:0}]},
            Links: linked ? [{ Peer: 'B', Id: '456', Rules:rules }] : [], Offline: [], Pending: 0,
            Conflicts: linked && keepLocal ? [{ Item:'movie', Title:'Film', Version:'snapshot',
                Local:{Played:true,Position:0}, Options:choices }] : [] };
        else if (path === 'POST Sync/Resolve') {
            assert.deepEqual(JSON.parse(opts.body), { Item:'movie', Choice:'00000000-0000-0000-0000-000000000000', Version:'snapshot' });
            keepLocal = false;
        }
        else if (path === 'POST Sync/Jellyfin/Start' && hold) { await hold; return {ok:false,status:409}; }
        else if (path === 'POST Sync/Jellyfin/Start') {
            assert.deepEqual(JSON.parse(opts.body), {Server:'D',Mode:'Future'});
            body = {Code:'456789'};
        } else if (path === 'POST Sync/Jellyfin/Poll') { remote=true; body={Connected:true}; }
        else if (path === 'POST Sync/Jellyfin/Settings') {
            assert.equal(JSON.parse(opts.body).Session,'session-1');
            remoteRules=JSON.parse(opts.body).Rules;
        }
        else if (path === 'POST Sync/Jellyfin/Preview') body=[{Server:'D',Changes:0,Missing:0,Ambiguous:0,Conflicts:0},{Server:'A',Offline:true}];
        else if (path === 'POST Sync/Jellyfin/Disconnect') { remote=false; body={Revoked:true}; }
        else if (path === 'POST Sync/Now') body = {};
        else if (path === 'POST Sync/Invite') {
            rules = JSON.parse(opts.body).Rules;
            body = { Code: 'x'.repeat(43) };
        }
        else if (path === 'POST Sync/Rules') rules = JSON.parse(opts.body).Rules;
        else if (path === 'POST Sync/Services/Start') {
            options = JSON.parse(opts.body);
            body = options.Provider === 1 ? {Url:'https://trakt.tv/activate', UserCode:'TRAKT-CODE'} : {Url:'https://myanimelist.net/v1/oauth2/authorize?state=fixture'};
        } else if (path === 'POST Sync/Services/Poll') {
            options = JSON.parse(opts.body);
            if (another) return {ok:false,status:another};
            body = {Connected:true};
        } else if (path === 'POST Sync/Services/Connect') options = JSON.parse(opts.body);
        else if (path === 'POST Sync/Services/Titles') { options = JSON.parse(opts.body); body = titles; }
        else if (/^POST Sync\/Services\/(Match|Unmatch|Again)$/.test(path)) {
            options = {...JSON.parse(opts.body), Operation:path.split('/')[2]};
            if (noEntry) return {ok:false,status:404};
            if (path.endsWith('Again')) extra[0].Again = [];
            else titles[0].Fixes = path.endsWith('/Match') ? [{Entry:options.Entry,Title:'Other <img src=x>',From:options.From,Start:options.Start}] : [];
            if (path.endsWith('/Match')) body = {Title:'Other'};
        }
        else if (path === 'POST Sync/Services/Settings') options = JSON.parse(opts.body);
        else if (path === 'DELETE Imports/123') removed = true;
        else if (path === 'POST Letterboxd/Import') {
            if (full) return {ok:false,status:429};
            csv = JSON.parse(opts.body);
            body = { Matched: 1, Skipped: 1, Ambiguous: 1 };
        }
        else if (path === 'POST Sync/Preview' && mismatch) return {ok:false,status:409};
        else if (path === 'POST Sync/Preview') { waiting = true; body = {Id:'456',AwaitingApproval:true}; }
        else if (path === 'POST Sync/Approve') recognized = true;
        else if (path === 'POST Sync/Review' && recognized) {
            assert.deepEqual(JSON.parse(opts.body), {Id:'456'});
            if (stale) return {ok:false,status:409};
            waiting = false;
            reviewed = true;
            body = { Id: '456', Mode: 'Merge', Counts: [
                { Server: 'B', Changes: 1, Missing: 0, Conflicts: 0, Ambiguous: 0 }] };
        }
        else if (path === 'POST Sync/Confirm') {
            if (stale) return {ok:false,status:409};
            reviewed=false; linked=true;
        }
        else if (withdrawn && ['POST Sync/Unlink','POST Sync/Services/Disconnect'].includes(path)) {
            withdrawn.push(JSON.parse(opts.body));
            if (path.includes('Services')) body = {Revoked:false};
        }
        else if (path === 'POST Sync/Unlink') linked = reviewed = recognized = waiting = false;
        else if (down && path.includes('Wrapped')) return {ok:false,status:503};
        else if (path === 'GET Wrapped') body = yearly;
        else if (path === 'GET Wrapped/Users') { assert.ok(yearly.Administrator, 'only an administrator asks for the others'); body = people; }
        else if (path === 'GET Wrapped/Guests') { assert.ok(yearly.Administrator); await slowList; if (guests === null) return {ok:false,status:500}; body = guests; }
        else if (path === 'GET Wrapped/Links') { if (links === null) return {ok:false,status:500}; body = links; }
        else if (/^POST Wrapped\/(Guests\/g1\/)?\d+\/Link$/.test(path)) {
            if (tooBig) return {ok:false,status:413};
            assert.deepEqual(JSON.parse(opts.body), {Pages:[{Key:'intro'}], Tracks:['t1']});
            body = {Id:'l1',Token:'a'.repeat(32),Name:'<img src=x>',Guest:path.includes('Guests'),Year:last,Expires:'2027-01-24T12:00:00Z'};
            links = [body];
        }
        else if (path === 'DELETE Wrapped/Links/l1') links = [];
        else if (path === 'GET Wrapped/Videos') { if (videos === null) return {ok:false,status:500}; body = {Channel:'Wrapped de <img src=x>',Restart:false,Hidden:false,...channel,Videos:videos}; }
        else if (path === 'POST Wrapped/' + last + '/Video') {
            if (busy) return {ok:false,status:409};
            assert.deepEqual(JSON.parse(opts.body), {Pages:[{Key:'intro'}],Tracks:['t1']});
            videos = [{Year:last,State:'Working'}];
        }
        else if (path === 'DELETE Wrapped/Videos/' + last) videos = [];
        else if (path === 'GET Wrapped/Users/Videos') { assert.ok(yearly.Administrator); if (theirs === null) return {ok:false,status:500}; body = theirs; }
        else if (/^POST Wrapped\/Users\/\w+\/\d+\/Video$/.test(path)) {
            const [, , who, year] = path.split('/');
            if (who === tooLarge) return {ok:false,status:413};
            const sent = JSON.parse(opts.body);
            assert.deepEqual(sent, {Pages:[{Key:'intro'}],Tracks:['t1']});
            theirs = theirs.map(one => one.Id === who ? {...one, Videos:[{Year:+year,State:'Working'}]} : one);
        }
        else if (/^POST Wrapped\/Users\/\w+\/Channel$/.test(path)) {
            const who = path.split('/')[2];
            if (who === shutOut) return {ok:false,status:500};
            admitted.push(who);
            theirs = theirs.map(one => one.Id === who ? {...one, Hidden:false} : one);
        }
        else if (path === 'POST Wrapped') yearly = {...yearly, ...JSON.parse(opts.body)};
        else if (path === 'DELETE Wrapped' && halfErased) { yearly = {...yearly, Enabled:false}; return {ok:false,status:500}; }
        else if (path === 'DELETE Wrapped') yearly = {...yearly, Enabled:false, RecoveryRequired:false, Years:[]};
        else if (path === 'GET Wrapped/Users/gone/' + last) return {ok:false,status:404};
        else if (/^GET Wrapped\/((Users\/(def|two)|Guests\/g1)\/)?\d+$/.test(path)) body = {Asked:path,Name:'<img src=x>'};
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
    assert.ok(form.elements.ProposeRequests && form.elements.SendRequests);
    assert.ok(form.elements.Availability && !form.elements.Availability.checked);
    assert.ok(form.elements.Wrapped && !form.elements.Wrapped.checked);
    assert.match(form.elements.Wrapped.closest('label').textContent, /clasificación.*hora/, 'who allows it knows what the videos show');
    assert.ok(!panel.querySelector('.ai-request-options').hidden);
    assert.equal(panel.querySelector('.ai-requests img'), null);
    await click('Consultar cuota');
    assert.match(panel.querySelector('.ai-requests').textContent, /Películas.*2 de 5.*7 días.*Temporadas.*sin límite/);
    await click('Enviar a Seerr');
    assert.equal(ticket, 'Pending');
    approved = true;
    await click('Enviar a Seerr');
    assert.equal(ticket, 'Pending');
    assert.match(panel.querySelector('.ai-request-feedback').textContent, /Cuota insuficiente/);
    assert.match(panel.querySelector('.ai-quota-info').textContent, /Temporadas.*0 de 1.*30 días/);
    quotaFull = false;
    elsewhere = true;
    await click('Enviar a Seerr');
    assert.equal(ticket, 'Pending');
    assert.match(panel.querySelector('.ai-request-feedback').textContent, /C <img src=x>.*4K HDR.*T2.*1, 3.*B.*[Dd]esconocid/);
    assert.ok(!panel.querySelector('.ai-request-feedback img'));
    approved = false;
    await click('Pedir igualmente');
    assert.equal(ticket, 'Pending');
    approved = true;
    await click('Pedir igualmente');
    assert.equal(ticket, 'Submitted');
    ticket = 'Pending';
    await click('Actualizar peticiones');
    await click('Rechazar petición');
    assert.equal(ticket, 'Rejected');
    approved = false;
    form.elements.agent.value = 'Demo';
    form.elements.WriteRatings.checked = true;
    form.requestSubmit();
    await tick();
    assert.equal(issued, undefined);
    form.elements.Library.checked = true;
    form.requestSubmit();
    await tick();
    assert.ok(issued.Permissions.WriteRatings && !issued.Permissions.WritePlayed);
    assert.ok(!issued.Permissions.ProposeRequests && !issued.Permissions.SendRequests);
    assert.ok(!issued.Permissions.WriteDirectly && !issued.Permissions.TrackRequests);
    issued = undefined;
    form.elements.agent.value = 'Directo';
    form.elements.Library.checked = form.elements.WriteDirectly.checked = true;
    approved = true;
    form.requestSubmit();
    await tick();
    assert.equal(issued, undefined);
    form.elements.WriteRatings.checked = true;
    approved = false;
    form.requestSubmit();
    await tick();
    assert.equal(issued, undefined);
    approved = true;
    form.requestSubmit();
    await tick();
    assert.ok(issued.Permissions.WriteDirectly && issued.Permissions.WriteRatings);
    form.elements.agent.value = 'Estado';
    form.elements.TrackRequests.checked = true;
    form.requestSubmit();
    await tick();
    assert.deepEqual(Object.keys(issued.Permissions).filter(k => issued.Permissions[k]), ['TrackRequests']);
    assert.match(panel.querySelector('.ai-key textarea').value, /^GET \S*\/AI\/Requests\/Status\nX-AI-Key: /);
    approved = false;
    form.elements.agent.value = 'Peticiones';
    form.elements.SendRequests.checked = true;
    form.elements.Availability.checked = true;
    form.requestSubmit();
    await tick();
    assert.ok(!issued.Permissions.SendRequests);
    approved = true;
    form.requestSubmit();
    await tick();
    assert.ok(issued.Permissions.SendRequests && !issued.Permissions.ProposeRequests);
    assert.match(panel.querySelector('.ai-key textarea').value, /POST .*Requests\/Search/);
    assert.match(panel.querySelector('.ai-key textarea').value, /POST .*AI\/Availability/);
    assert.ok(!issued.Permissions.Wrapped && !/WrappedVideos/.test(panel.querySelector('.ai-key textarea').value));
    form.elements.agent.value = 'Resumen';
    form.elements.Wrapped.checked = true;
    form.requestSubmit();
    await tick();
    assert.deepEqual(Object.keys(issued.Permissions).filter(k => issued.Permissions[k]), ['Wrapped']);
    assert.match(panel.querySelector('.ai-key textarea').value, /^GET \S*\/AI\/WrappedVideos\nX-AI-Key: /);
    approved = false;
    seerr = false;
    await click('Actualizar peticiones');
    assert.ok(panel.querySelector('.ai-request-options').hidden && panel.querySelector('.ai-requests').hidden);
    assert.equal(panel.querySelector('img'), null);
    assert.ok(!find('Confirmar cambios'));
    await click('Revisar');
    assert.match(panel.textContent, /8 → 0/);
    await click('Confirmar cambios');
    assert.equal(status, 'Pending');
    approved = true;
    await click('Confirmar cambios');
    assert.equal(status, 'Applied');
    // Some titles were deleted or changed since then, and at last all of them.
    preview = { Kept: 1 };
    await click('Ver cambios');
    assert.match(panel.textContent, /modificó después: 1 título\./);
    assert.ok(find('Deshacer cambios'));
    await click('Ver cambios');
    preview = { Kept: 2, Rows: [] };
    await click('Ver cambios');
    assert.ok(/modificó después: 2 títulos\./.test(panel.textContent) && !find('Deshacer cambios'), 'nothing left to undo');
    await click('Ver cambios');
    preview = undefined;
    await click('Ver cambios');
    assert.ok(!/modificó después/.test(panel.textContent));
    await click('Deshacer cambios');
    assert.equal(status, 'Undone');
    status = 'Undoing';
    panel.querySelector('.ai-reload').click(); await tick();
    await click('Ver cambios');
    assert.match(panel.textContent, /no tienes acceso a 3 títulos/);
    status = 'Undone';
    panel.querySelector('.ai-reload').click(); await tick();
    importsFail = true;
    panel.open = false;
    await tick();
    panel.open = true;
    await tick();
    await tick();
    assert.ok(!panel.querySelector('.ai-sync').hidden && panel.querySelector('.sync-panel').textContent, 'a failed import list must not hide sync');
    importsFail = false;
    panel.querySelector('.ai-reload').click(); await tick();
    assert.ok(panel.textContent.includes('Trakt') && panel.textContent.includes('AniList'));
    // An authorization that is over is done again without losing the settings.
    assert.ok(!find('Conectar Trakt') && find('Guardar Trakt'));
    await click('Volver a autorizar Trakt');
    assert.deepEqual([options.Provider, options.Session], [1, 'trakt-1']);
    assert.ok(panel.querySelector('.sync-provider-again').textContent.includes('TRAKT-CODE'));
    another = 424;
    await click('Comprobar autorización');
    assert.match(panel.textContent, /Trakt no ha admitido esta cuenta/, 'an application only admits those it invites');
    another = 422;
    await click('Comprobar autorización');
    assert.match(panel.textContent, /Esa es otra cuenta/, 'another account does not take the place of this one');
    another = false;
    await click('Comprobar autorización');
    assert.ok(!panel.textContent.includes('TRAKT-CODE') && !/Esa es otra cuenta/.test(panel.textContent) && find('Guardar Trakt'));
    await click('Conectar MyAnimeList');
    const mal = panel.querySelector('a[href^="https://myanimelist.net/"]').parentNode.querySelector('input');
    assert.equal(mal.type,'password');
    mal.value = 'http://localhost/cb?state=fixture&code=ok';
    await click('Validar MyAnimeList');
    assert.equal(options.Provider, 4);
    assert.equal(mal.value, '');
    await click('Conectar con D');
    assert.ok(panel.textContent.includes('456789'));
    await click('Comprobar D');
    const compatible = panel.querySelector('.sync-compat');
    assert.ok(compatible.textContent.includes('Other <img src=x>') && !compatible.querySelector('img'));
    assert.equal(compatible.querySelector('.sync-direction').value,'none');
    compatible.querySelector('.sync-direction').value = 'in';
    await click('Guardar permisos de D');
    assert.match(prompt, /A · sin respuesta/);
    assert.ok(!prompt.includes('undefined'));
    assert.equal(remoteRules.Receive,15);
    assert.equal(remoteRules.Send,0);
    assert.equal(remoteRules.Services,0);
    assert.ok(!remoteRules.Relay && !remoteRules.Forward);
    const again = panel.querySelector('.sync-compat');
    again.querySelector('.sync-direction').value = 'none';
    [...again.querySelectorAll('label')].find(l => l.textContent.includes('Consultar disponibilidad')).querySelector('input').checked = true;
    await click('Guardar permisos de D');
    assert.deepEqual([remoteRules.Send, remoteRules.Receive, remoteRules.Availability], [0, 0, true]);
    await click('Desconectar de D');
    assert.ok(!remote);
    const picker = panel.querySelector('.letterboxd-file');
    const file = { name: 'ratings.csv', size: 130, text: async () =>
        '\ufeffDate,Name,Year,Letterboxd URI,Rating,Review\r\n2026-01-03,"A, ""B""",2005,test,4.5,"private\nreview"\r\n2026-01-04,Other,2009,test,2,'
        + '\r\n2026-01-05,"Two\nlines\u0007",2011,test,3,' };
    Object.defineProperty(picker, 'files', {value:[file]});
    await click('Preparar CSV');
    assert.equal(csv.Items[0].Title, 'A, "B"');
    assert.equal(csv.Items[0].Rating, 9);
    assert.equal(csv.Items[1].Year, 2009);
    assert.equal(csv.Items[2].Title, 'Two lines');
    file.text = async () => 'imdbID,Rating\ntt0000000,4\ntt0133093,5\n';
    await click('Preparar CSV');
    assert.deepEqual(csv.Items.map(i => i.ProviderIds.Imdb), ['tt0133093']);
    assert.ok(!JSON.stringify(csv).includes('private') && !csv.Items[0].Played);
    assert.equal(panel.querySelector('.sync-invite .sync-direction').value, 'both');
    panel.querySelector('.sync-invite .sync-direction').value = 'in';
    const syncPanel = panel.querySelector('.sync-panel');
    const mergeNotice = /historial.*vinculen más adelante.*permisos/i;
    const selectMerge = () => {
        const scope = syncPanel.querySelector(':scope > label > select option[value="Merge"]').parentElement;
        assert.equal(scope.value,'Future');
        assert.doesNotMatch(syncPanel.textContent, mergeNotice);
        scope.value = 'Merge';
        scope.dispatchEvent(new window.Event('change'));
        assert.match(syncPanel.textContent, mergeNotice);
    };
    selectMerge();
    await click('Crear invitación');
    assert.equal(rules.Send, 0);
    assert.equal(rules.Receive, 15);
    assert.equal(rules.Services, 0);
    assert.equal(panel.querySelector('.sync-code').value, 'x'.repeat(43));
    assert.equal(rules.Clears, false);
    assert.equal(rules.Availability, false);
    await click('Canjear invitación');
    assert.ok(!find('Confirmar y vincular') && panel.textContent.includes('Manuel <img src=x>') && !panel.querySelector('img'));
    await click('Reconozco esta cuenta');
    assert.match(prompt, mergeNotice);
    await click('Vista previa');
    assert.ok(!linked && syncPanel.textContent.includes('1 cambios'));
    await click('Actualizar conexiones');
    assert.ok(!find('Crear invitación') && !find('Confirmar y vincular') && find('Cancelar'));
    await click('Vista previa');
    assert.ok(syncPanel.textContent.includes('1 cambios') && find('Confirmar y vincular'));
    stale = true;
    await click('Vista previa');
    assert.ok(!find('Confirmar y vincular') && !syncPanel.textContent.includes('1 cambios'));
    await click('Cancelar');
    assert.ok(!reviewed && find('Crear invitación'));
    stale = false;
    selectMerge();
    await click('Crear invitación');
    await click('Canjear invitación');
    await click('Reconozco esta cuenta');
    await click('Vista previa');
    await click('Actualizar conexiones');
    await click('Vista previa');
    stale = true;
    await click('Confirmar y vincular');
    assert.ok(!linked && !find('Confirmar y vincular') && find('Cancelar'));
    assert.match(syncPanel.textContent, /datos modificados/);
    stale = false;
    await click('Vista previa');
    await click('Confirmar y vincular');
    assert.match(prompt, mergeNotice);
    assert.ok(linked);
    await click('Conservar en este servidor · Visto');
    assert.ok(!keepLocal && !find('Conservar en este servidor · Visto'));
    panel.querySelector('.sync-link .sync-direction').value = 'out';
    assert.ok(!panel.querySelector('.sync-link').textContent.includes('siguen excluidas'));
    panel.querySelector('.sync-link .sync-folder').checked = true;
    await click('Guardar vínculo');
    assert.equal(rules.Send, 15);
    assert.equal(rules.Receive, 0);
    assert.deepEqual(rules.Exclude, ['folder']);
    rules.Exclude = ['folder', 'gone'];
    Object.assign(rules, { Services: 5, Availability: true });
    await click('Actualizar conexiones');
    panel.querySelector('.sync-link .sync-direction').value = 'none';
    await click('Guardar vínculo');
    assert.deepEqual([rules.Send, rules.Receive, rules.Services, rules.Availability], [0, 0, 5, true], 'pausing a link keeps its other permissions');
    rules.Exclude = ['folder', 'gone'];
    Object.assign(rules, { Send: 0, Receive: 0, LastSend: 1, LastReceive: 4 });
    await click('Actualizar conexiones');
    const paused = panel.querySelector('.sync-link .sync-direction');
    assert.equal(paused.value, 'none');
    paused.value = 'both';
    await click('Guardar vínculo');
    assert.deepEqual([rules.Send, rules.Receive], [1, 4], 'resuming a link must not widen it');
    rules.Exclude = ['folder', 'gone'];
    await click('Actualizar conexiones');
    assert.match(panel.querySelector('.sync-link').textContent, /Bibliotecas que ahora no ves y siguen excluidas: 1\./);
    await click('Guardar Trakt');
    assert.equal(options.Session,'trakt-1');
    assert.equal(options.Mask, 0);
    assert.equal(options.IncludeLinked, false);
    assert.ok(panel.textContent.includes('Trakt') && !find('Guardar AniList'), 'the service that was saved is still there, and the one that is not connected has nothing to save');
    await click('Desvincular');
    assert.ok(!linked);
    assert.equal(panel.querySelector('img'), null);
    // The entries of AniList: the question about a second viewing, and what the user corrects.
    extra = [{Provider:2,Session:'ani-1',Name:'Tester',Mask:5,Minutes:1,Ready:true,IncludeLinked:false,Exclude:[],Confirmed:0,Uncertain:0,Skipped:0,
        Again:[{Entry:101,Title:'Again <img src=x>'}]}];
    titles = [{Item:'e1',Kind:'Episode',Season:2,Name:'Show <img src=x>',Anime:true,Entries:[{Id:101,From:1},{Id:102,From:13}],Missing:1,Fixes:[]},
        {Item:'e2',Kind:'Episode',Season:0,Name:'Show',Anime:true,Entries:[{Id:190,From:1}],Missing:0,Fixes:[]},
        {Item:'m1',Kind:'Movie',Season:null,Name:'Plain film',Anime:false,Entries:[],Missing:1,Fixes:[]}];
    await click('Actualizar conexiones');
    const services = () => [...panel.querySelectorAll('.sync-service')].find(s => s.querySelector('summary').textContent.startsWith('AniList'));
    assert.match(services().textContent, /Aún no se han descargado las correspondencias/);
    assert.deepEqual([...services().querySelector('fieldset').querySelectorAll('label')].map(l => l.textContent), ['Películas vistas','Episodios vistos']);
    keyed.Lists = '2026-12-24T12:00:00Z';
    await click('Actualizar conexiones');
    assert.match(services().textContent, /Correspondencias de anime actualizadas el /);
    assert.match(panel.querySelector('.sync-again').textContent, /¿Estás volviendo a ver «Again <img src=x>»\? En AniList/);
    await click('Sí, empezar otra vuelta');
    assert.deepEqual(options, {Provider:2,Session:'ani-1',Entry:101,Yes:true,Operation:'Again'});
    assert.ok(!panel.querySelector('.sync-again'), 'an answered question goes away');
    await click('Ver fichas');
    assert.deepEqual(options, {Provider:2,Session:'ani-1'});
    const entries = () => [...services().querySelectorAll('.sync-entries article')];
    assert.equal(entries().length, 3);
    assert.match(entries()[0].textContent, /^Show <img src=x> · Temporada 2.*Ficha 102 · vista desde el episodio 13.*1 episodios vistos sin ficha/);
    assert.match(entries()[1].textContent, /Especiales/);
    assert.equal(entries()[0].querySelector('a').href, 'https://anilist.co/anime/101');
    assert.ok(entries()[2].closest('.sync-others') && !entries()[0].closest('.sync-others'), 'what is not anime is apart');
    const correct = async (at, entry, ...numbers) => {
        entries()[at].querySelector('details').open = true;
        await tick();
        const fields = entries()[at].querySelectorAll('input');
        fields[0].value = entry;
        numbers.forEach((n, i) => { fields[i + 1].value = n; });
        return [...entries()[at].querySelectorAll('button')];
    };
    const press = async (buttons, text) => { options = null; buttons.find(b => b.textContent === text).click(); await tick(); };
    for (const bad of ['', '0', 'abc', 'https://myanimelist.net/anime/700', 'https://anilist.co/manga/700', 'https://evil.test/https://anilist.co/anime/700']) {
        await press(await correct(0, bad, 1, 1), 'Guardar ficha');
        assert.ok(options === null && /Pega el enlace de la ficha/.test(panel.textContent), bad);
    }
    await press(await correct(0, '700', '1.5', 1), 'Guardar ficha');
    assert.ok(options === null && /Revisa los números de episodio/.test(panel.textContent));
    noEntry = true;
    await press(await correct(0, '700', 1, 1), 'Guardar ficha');
    assert.match(panel.textContent, /Esa ficha no existe o tiene menos episodios/);
    noEntry = false;
    // The list is asked for again after it, so the correction is read from what it leaves.
    await press(await correct(0, 'https://anilist.co/anime/700/Some-Title/', 13, 2), 'Guardar ficha');
    assert.deepEqual(titles[0].Fixes, [{Entry:700,Title:'Other <img src=x>',From:13,Start:2}]);
    assert.match(entries()[0].textContent, /Corregido por ti · desde el episodio 13 · Other <img src=x>, a partir de su episodio 2/);
    await press(await correct(0, '', 3, 1), 'No enviar');
    assert.deepEqual(titles[0].Fixes[0].Entry, 0);
    assert.match(entries()[0].textContent, /desde el episodio 3 · no se envía/);
    await press(await correct(0, ''), 'Quitar correcciones');
    assert.ok(titles[0].Fixes.length === 0 && !/Corregido por ti/.test(entries()[0].textContent));
    assert.equal((await correct(2, '')).length, 2);
    assert.equal(entries()[2].querySelectorAll('input').length, 1, 'a film has no episodes');
    assert.equal(panel.querySelector('img'), null);
    // A server where something is not configured says so.
    extra = [];
    keyed = {Mal:false,Trakt:true,AniList:null};
    await click('Actualizar conexiones');
    assert.match(panel.querySelector('.sync-missing').textContent, /Sin configurar en este servidor: AniList, MyAnimeList\. Cuando el administrador lo configure/);
    syncOff = {Enabled:false,Administrator:true};
    await click('Actualizar conexiones');
    assert.ok(!panel.querySelector('.ai-sync').hidden && !find('Crear invitación'));
    assert.equal(panel.querySelector('.sync-panel a').getAttribute('href'), '#/configurationpage?name=PersonalSync', 'an administrator finds where to add a server');
    assert.equal(panel.querySelector('.sync-missing a').textContent, 'Configurar los servicios');
    syncOff = {Enabled:false,Administrator:false};
    panel.open = false; await tick(); panel.open = true; await tick(); await tick();
    assert.ok(panel.querySelector('.ai-sync').hidden && !panel.querySelector('.sync-missing a'), 'and the others are not sent to a page that they cannot open');
    syncOff = {Enabled:false,Administrator:true};
    panel.open = false; await tick(); panel.open = true; await tick(); await tick();
    assert.match(panel.querySelector('.sync-missing').textContent, /Trakt, AniList, MyAnimeList\. Como administrador/);
    syncOff = undefined;
    keyed = {Mal:true,Trakt:true,AniList:'123'};
    panel.open = false; await tick(); panel.open = true; await tick(); await tick();
    assert.ok(!panel.querySelector('.sync-missing'));
    withdrawn = [];
    await click('Actualizar conexiones');
    assert.ok(!find('Crear invitación') && !find('Sincronizar ahora') && !find('Guardar Trakt'), 'an excluded account can only withdraw');
    await click('Desconectar B');
    assert.deepEqual(withdrawn, [{Id:'link-1'}]);
    await click('Desconectar Trakt');
    assert.deepEqual(withdrawn[1], {Provider:1,Session:'trakt-1'});
    assert.match(panel.textContent, /Revoca también la autorización en Trakt/);
    assert.ok(panel.querySelector('.ai-sync').hidden, 'nothing is left to withdraw');
    assert.match(panel.querySelector('.ai-services').textContent, /no puedes conectar servicios/, 'and it says why nothing can be connected');
    panel.open = false; await tick();
    panel.open = true; await tick(); await tick();
    assert.match(panel.querySelector('[role=alert]').textContent, /permisos de dispositivos y acceso/, 'the refusal must not blame Seerr');

    // The Wrapped.
    withdrawn = undefined;
    const reopen = async () => { panel.open = false; await tick(); panel.open = true; await tick(); await tick(); };
    await reopen();
    const block = panel.querySelector('.ai-yearly');
    assert.ok(!block.open, 'folded at first');
    assert.match(block.textContent, /el administrador del servidor puede ver tu Wrapped/);
    assert.ok(!find('Borrar mis datos') && !block.querySelector('select'), 'nothing to erase, and no list of users');
    const mark = async on => { const box = block.querySelector('input[type=checkbox]'); box.focus(); box.checked = on; box.onchange(); await tick(); };
    await mark(true);
    assert.ok(yearly.Enabled);
    assert.equal(doc.activeElement, block.querySelector('input[type=checkbox]'), 'the box is drawn again, and the focus stays on it');
    // Jellyfin does not answer: the box goes back to what was saved, and can be tried again.
    down = true;
    await mark(false);
    const stuck = block.querySelector('input[type=checkbox]');
    assert.ok(stuck.checked && !stuck.disabled && yearly.Enabled, 'a change that was not saved is not shown, and the box still works');
    assert.match(block.querySelector('[role=status]').textContent, /No se pudo completar/);
    down = false;
    assert.match(block.textContent, /Todavía no hay nada que enseñar/);
    yearly.Years = [last - 2];
    await reopen();
    assert.ok(/Años anteriores/.test(block.textContent) && !/Todavía no hay nada/.test(block.textContent), 'an older year is something to show');
    yearly.Years = [last + 1];
    await reopen();
    assert.match(block.textContent, new RegExp('El Wrapped de ' + (last + 1) + ' se podrá ver cuando termine el año'));
    assert.ok(!find(String(last + 1)) && !block.textContent.includes('Años anteriores'));
    const opened = [], backs = [];
    window.PersonalAIWrapped = { open: async (data, options) => { backs.push(options.back); opened.push([data.Asked, options.first, options.url('Items/1'), options.token()]); } };
    yearly.Years = [last - 3, last - 1, last, last + 1];
    await reopen();
    await click('Ver mi Wrapped de ' + last);
    assert.deepEqual([...block.querySelectorAll('.ai-year details button')].map(b => b.textContent), [String(last - 1), String(last - 3)]);
    await click(String(last - 3));
    assert.deepEqual(opened, [['GET Wrapped/' + last, false, 'https://example.test/jellyfin/Items/1', 'mock'],
        ['GET Wrapped/' + (last - 3), true, 'https://example.test/jellyfin/Items/1', 'mock']]);
    assert.deepEqual(backs.map(b => b?.textContent), ['Ver mi Wrapped de ' + last, String(last - 3)], 'it knows which button gets the focus back');
    assert.ok(backs.every(b => b.isConnected && !b.disabled), 'and that button can take it');
    // Two years asked for before the screens have arrived load them once.
    const ready = window.PersonalAIWrapped;
    delete window.PersonalAIWrapped;
    const tags = () => [...doc.head.querySelectorAll('script')].filter(tag => tag.src.endsWith('/AI/Wrapped/wrapped.js'));
    find('Ver mi Wrapped de ' + last).click();
    find(String(last - 3)).click();
    await tick();
    assert.equal(tags().length, 1, 'one script, however many buttons');
    window.PersonalAIWrapped = ready;
    tags()[0].onload();
    await tick();
    assert.equal(opened.length, 4, 'and both go on when it arrives');
    // If it does not arrive, it can be asked for again.
    delete window.PersonalAIWrapped;
    tags()[0].remove();
    find('Ver mi Wrapped de ' + last).click();
    await tick();
    tags()[0].onerror();
    await tick();
    assert.match(block.querySelector('[role=status]').textContent, /No se pudo cargar el Wrapped/);
    assert.equal(tags().length, 0);
    find('Ver mi Wrapped de ' + last).click();
    await tick();
    assert.equal(tags().length, 1, 'a second try loads it again');
    window.PersonalAIWrapped = ready;
    tags()[0].onload();
    await tick();
    assert.equal(opened.length, 5);
    yearly = {...yearly, Administrator:true, Years:[last - 1]};
    people = [{Id:'abc',Name:'Yo',Years:[last]},{Id:'def',Name:'<img src=x>',Years:[last]},{Id:'gone',Name:'Borrada',Years:[last]},{Id:'new',Name:'Nueva',Years:[]},{Id:'busy',Name:'Ocupada',Years:null}];
    guests = [{Id:'g1',Name:'Ana',Years:[last]}];
    await reopen();
    // The lists of the others can take long, and its own Wrapped does not wait for them.
    let arrive;
    slowList = new Promise(done => { arrive = done; });
    await reopen();
    const own = block.querySelector('input[type=checkbox]');
    assert.ok(own.checked && find('Borrar mis datos') && !block.querySelector('select'), 'its own Wrapped is there before the lists');
    assert.match(block.textContent, /Cargando la lista de otras personas/);
    own.focus();
    arrive(); await tick(); await tick();
    assert.ok(own.isConnected && doc.activeElement === own, 'and is not drawn again when they arrive');
    assert.doesNotMatch(block.textContent, /Cargando la lista/);
    // Drawn again before they arrive: the answer of the older one adds nothing.
    slowList = new Promise(done => { arrive = done; });
    await reopen(); await reopen();
    arrive(); await tick(); await tick();
    assert.equal(block.querySelectorAll('select').length, 1, 'the list is there once');
    slowList = undefined;
    // A link is created from the screens, and its list is drawn again on its own.
    let offered, filmed;
    window.PersonalAIWrapped = { open: async (data, options) => { opened.push([data.Asked]); offered = options.link; filmed = options.video; } };
    yearly.Years = [last];
    await reopen();
    await click('Ver mi Wrapped de ' + last);
    assert.match(offered.ask, /sin cuenta.*tu nombre.*30 días/);
    assert.match(offered.ask, /vídeo con su música/);
    const made = await offered.create([{Key:'intro'}], ['t1']);
    await tick();
    assert.equal(made.address, 'https://example.test/jellyfin/AI/Wrapped/Shared#' + 'a'.repeat(32), 'the secret goes where no log has it');
    assert.equal(made.about, 'Caduca el 24 de enero de 2027.');
    assert.match(block.textContent, new RegExp('Wrapped de ' + last + ' de <img src=x>\\. Caduca el 24 de enero de 2027'));
    assert.equal(block.querySelector('img'), null);
    let copied;
    Object.defineProperty(window.navigator, 'clipboard', { configurable: true, value: { writeText: async text => { copied = text; } } });
    await click('Copiar enlace');
    assert.equal(copied, made.address);
    // Without HTTPS there is no clipboard, and the address is shown to be copied by hand.
    delete window.navigator.clipboard;
    window.prompt = (_, text) => { copied = 'shown ' + text; };
    await click('Copiar enlace');
    assert.equal(copied, 'shown ' + made.address);
    approved = false;
    await click('Anular enlace');
    assert.equal(links.length, 1, 'withdrawing asks first');
    approved = true;
    await click('Anular enlace');
    assert.ok(!links.length && !find('Anular enlace') && !/Enlaces compartidos/.test(block.textContent));
    assert.match(block.querySelector('[role=status]').textContent, /Enlace anulado/);
    tooBig = true;
    await assert.rejects(offered.create([{Key:'intro'}]), /proxy.*20 MB/);
    tooBig = false;
    links = null;
    await reopen();
    assert.match(block.textContent, /No se pudieron leer los enlaces/);
    links = [];
    // A video for the apps: the server takes a while, and the list says when it is there.
    const timers = [], later = window.setTimeout;
    window.setTimeout = (run, ms, ...more) => ms === 4000 ? timers.push(run) : later(run, ms, ...more);
    await reopen();
    assert.ok(!/Vídeos para tus aplicaciones/.test(block.textContent) && !timers.length, 'nothing to say without videos');
    assert.equal(filmed.text, 'Vídeo para mis apps');
    assert.match(filmed.ask, /Moonfin.*Los otros usuarios no la verán/);
    assert.match(await filmed.create([{Key:'intro'}], ['t1']), /puedes cerrar esto/);
    await tick();
    assert.match(block.textContent, new RegExp('Vídeos para tus aplicaciones.*Wrapped de ' + last + '\\. Preparando el vídeo…Cancelar'));
    assert.equal(timers.length, 1);
    timers.pop()(); await tick();
    assert.equal(timers.length, 1, 'it asks again while it is not ready');
    videos = [{Year:last,State:'Ready'}];
    timers.pop()(); await tick();
    assert.match(block.textContent, /Listo\..*pantalla de inicio de tus aplicaciones, dentro de «Wrapped de <img src=x>»/);
    assert.equal(timers.length, 0, 'and then no more');
    assert.equal(block.querySelector('img'), null);
    busy = true;
    await assert.rejects(filmed.create([{Key:'intro'}], ['t1']), /Ya se está preparando/);
    busy = false;
    tooBig = false;
    for (const [state, text] of [[{Restart:true}, /cuando se reinicie Jellyfin/], [{Hidden:true,Restart:true}, /no tiene acceso a los canales/]]) {
        channel = state;
        await reopen();
        assert.match(block.textContent, text);
    }
    channel = {};
    approved = false;
    await click('Quitar vídeo');
    assert.equal(videos.length, 1, 'removing asks first');
    approved = true;
    await click('Quitar vídeo');
    assert.ok(!videos.length && !find('Quitar vídeo') && !/Vídeos para tus/.test(block.textContent));
    assert.match(block.querySelector('[role=status]').textContent, /Vídeo quitado/);
    videos = [{Year:last,State:'Failed'}];
    await reopen();
    assert.match(block.textContent, /No se pudo crear\. Vuelve a intentarlo/);
    videos = null;
    await reopen();
    assert.match(block.textContent, /No se pudieron leer los vídeos/);
    videos = [];
    window.setTimeout = later;
    yearly.Years = [last - 1];
    await reopen();
    let pick = block.querySelector('select');
    assert.deepEqual([...pick.options].map(o => o.value), ['', '/Users/def', '/Users/gone', '/Users/new', '/Users/busy', '/Guests/g1'], 'an administrator can choose another user');
    assert.equal(block.querySelector('img'), null);
    const choose = async value => { pick.value = value; pick.onchange(); await tick(); };
    assert.equal(pick.options[5].textContent, 'Ana (sin cuenta)');
    await choose('/Users/busy');
    assert.match(block.textContent, /no se puede leer ahora/, 'it does not look like an empty history');
    assert.ok(!find('Ver el Wrapped de ' + last));
    await choose('/Guests/g1');
    await click('Ver el Wrapped de ' + last);
    assert.equal(opened.at(-1)[0], 'GET Wrapped/Guests/g1/' + last);
    assert.match(offered.ask, /con su nombre/);
    assert.equal(filmed, null, 'there is no account to show the video to');
    await offered.create([{Key:'intro'}], ['t1']); await tick();
    assert.match(block.textContent, /\(sin cuenta\)\. Caduca/, 'the ones of somebody without an account say so');
    await choose('/Users/def');
    await click('Ver el Wrapped de ' + last);
    assert.equal(opened.at(-1)[0], 'GET Wrapped/Users/def/' + last);
    assert.equal(offered, null, 'nobody shares the Wrapped of another account');
    // But an administrator can make its video, which goes to the account of that person.
    {
    const settle = async () => { for (let i = 0; i < 12; i++) await tick(); };
    theirs = [{Id:'abc',Name:'Yo',Videos:[{Year:last,State:'Ready'}]},{Id:'def',Name:'<img src=x>',Videos:[]},{Id:'gone',Name:'Borrada',Videos:[]},{Id:'new',Name:'Nueva',Videos:[]},{Id:'busy',Name:'Ocupada',Videos:[]}];
    const waits = [], usual = window.setTimeout;
    window.setTimeout = (run, ms, ...more) => ms === 4000 ? waits.push(run) : usual(run, ms, ...more);
    assert.equal(filmed.text, 'Vídeo para sus apps');
    assert.match(filmed.ask, /para <img src=x>\?.*su cuenta.*podrá quitarlo/);
    const mine = JSON.stringify(videos);
    assert.match(await filmed.create([{Key:'intro'}], ['t1']), /puedes cerrar esto/);
    await tick();
    assert.equal(JSON.stringify(videos), mine, 'and not to its own');
    assert.match(block.textContent, new RegExp('Vídeos de otras personasWrapped de ' + last + '\\. Preparándose: <img src=x>\\.'));
    assert.equal(waits.length, 1);
    theirs[1].Videos = [{Year:last,State:'Ready'}];
    Object.assign(theirs[3], {Hidden:true,Videos:[{Year:last,State:'Ready'}]});
    Object.assign(theirs[4], {Restart:true,Videos:[{Year:last,State:'Ready'},{Year:last - 1,State:'Failed'}]});
    waits.pop()(); await tick();
    assert.match(block.textContent, new RegExp('Wrapped de ' + last + '\\. Listos: <img src=x>, Nueva, Ocupada\\.Wrapped de ' + (last - 1) + '\\. No se pudieron crear: Ocupada\\.'));
    assert.match(block.textContent, /no tiene acceso a los canales de Jellyfin: Nueva\.Dar accesoLo verán cuando se reinicie Jellyfin: Ocupada\./);
    assert.ok(!waits.length && !/Yo/.test(block.textContent), 'the own one has its own list');
    // The dashboard only lists the channels of the administrator, so the access is given here.
    {
    const told = () => block.querySelector('[role=status]').textContent;
    Object.assign(theirs[1], {Hidden:true});
    Object.assign(theirs[2], {Hidden:true});
    await reopen();
    approved = false;
    await click('Dar acceso'); await settle();
    assert.match(prompt, /acceso a <img src=x> y Nueva\?.*solo su Wrapped/);
    assert.deepEqual(admitted, [], 'it asks first, and only for who has a video');
    approved = true;
    shutOut = 'def';
    await click('Dar acceso'); await settle();
    assert.deepEqual(admitted, ['new'], 'one that fails does not stop the rest');
    assert.match(told(), /^No se pudo dar acceso a <img src=x>\. /);
    assert.match(block.textContent, /no tiene acceso a los canales de Jellyfin: <img src=x>\./);
    shutOut = '';
    await click('Dar acceso'); await settle();
    assert.deepEqual(admitted, ['new', 'def']);
    assert.match(told(), /^Ya tienen acceso\./);
    assert.ok(!find('Dar acceso') && !/no tiene acceso a los canales/.test(block.textContent), 'and nothing is left to give');
    assert.equal(block.querySelector('img'), null);
    }
    // All of them at once. Whoever has one, or nothing in that year, is left out.
    const made = [], everyone = 'Crear el vídeo de ' + last + ' para los demás';
    window.PersonalAIWrapped.film = async (data, options) => { made.push([data.Asked, options.first, options.url('Items/1')]); return { pages: [{Key:'intro'}], tracks: ['t1'] }; };
    people = [{Id:'abc',Name:'Yo',Years:[last]},{Id:'def',Name:'<img src=x>',Years:[last]},{Id:'gone',Name:'Borrada',Years:[last]},{Id:'two',Name:'Eva',Years:[last - 1,last]},
        {Id:'new',Name:'Nueva',Years:[]},{Id:'busy',Name:'Ocupada',Years:null},{Id:'has',Name:'Hecha',Years:[last]}];
    theirs = people.map(one => ({Id:one.Id,Name:one.Name,Videos:one.Id === 'has' ? [{Year:last,State:'Ready'}] : one.Id === 'def' ? [{Year:last,State:'Failed'}] : []}));
    await reopen();
    approved = false;
    await click(everyone); await settle();
    assert.match(prompt, /para <img src=x>, Borrada y Eva\?.*solo el suyo/);
    assert.ok(!made.length, 'it asks first');
    approved = true;
    await click(everyone); await settle();
    const said = () => block.querySelector('[role=status]').textContent;
    assert.deepEqual(made, [['GET Wrapped/Users/def/' + last, true, 'https://example.test/jellyfin/Items/1'], ['GET Wrapped/Users/two/' + last, false, 'https://example.test/jellyfin/Items/1']]);
    assert.match(said(), /montando 2 vídeos, de uno en uno\. Ya puedes cerrar el perfil\. No se pudo con Borrada\./, 'one that fails does not stop the rest');
    assert.match(block.textContent, new RegExp('Listos: Hecha\\. Preparándose: <img src=x>, Eva\\.'));
    assert.equal(block.querySelector('img'), null);
    // Too large for the proxy.
    theirs = theirs.map(one => ({...one, Videos:one.Id === 'two' ? [] : [{Year:last,State:'Ready'}]}));
    tooLarge = 'two';
    await click(everyone); await settle();
    assert.match(said(), /^No se pudo con Eva\. .*20 MB/);
    tooLarge = '';
    await click(everyone); await settle();
    assert.match(said(), /^El servidor está montando el vídeo\. Ya/);
    theirs = theirs.map(one => ({...one, Videos:[{Year:last,State:'Ready'}]}));
    waits.pop()(); await settle();
    assert.equal(said(), '', 'it is not said when it is over');
    await click(everyone); await settle();
    assert.match(said(), new RegExp('No falta ningún vídeo de ' + last));
    theirs = null;
    await reopen();
    assert.match(block.textContent, /No se pudieron leer los vídeos de otras personas/);
    theirs = [];
    people = [{Id:'abc',Name:'Yo',Years:[last]},{Id:'def',Name:'<img src=x>',Years:[last]},{Id:'gone',Name:'Borrada',Years:[last]},{Id:'new',Name:'Nueva',Years:[]},{Id:'busy',Name:'Ocupada',Years:null}];
    window.setTimeout = usual;
    await reopen();
    pick = block.querySelector('select');
    }
    await choose('/Users/gone');
    await click('Ver el Wrapped de ' + last);
    assert.match(block.querySelector('[role=status]').textContent, /No se pudo completar/, 'a deleted account is only an error');
    // An import file that cannot be read now leaves the administrator with everything else.
    guests = null;
    await reopen();
    assert.ok(block.querySelector('input[type=checkbox]').checked && find('Borrar mis datos'), 'its own Wrapped does not depend on the others');
    assert.deepEqual([...block.querySelector('select').options].map(o => o.value), ['', '/Users/def', '/Users/gone', '/Users/new', '/Users/busy']);
    assert.match(block.textContent, /No se pudo leer la lista de otras personas/);
    guests = [];
    await reopen();
    assert.ok(!/No se pudo leer/.test(block.textContent));
    approved = false;
    await click('Borrar mis datos');
    assert.match(prompt, /tus enlaces y tus vídeos, y no se podrán recuperar\. Se dejará de apuntar/);
    assert.ok(yearly.Years.length, 'erasing asks first');
    approved = halfErased = true;
    await click('Borrar mis datos');
    assert.match(block.querySelector('[role=status]').textContent, /No se pudo completar/);
    assert.ok(!block.querySelector('input[type=checkbox]').checked, 'an erasure that stops halfway shows what was left');
    halfErased = false;
    find('Borrar mis datos').focus();
    await click('Borrar mis datos');
    assert.match(block.textContent, /Datos borrados/);
    assert.ok(!block.querySelector('input[type=checkbox]').checked && !find('Borrar mis datos'));
    assert.equal(doc.activeElement, block.querySelector('input[type=checkbox]'), 'the button is gone, and the focus goes to the box');
    yearly = {...yearly, RecoveryRequired:true};
    await reopen();
    assert.ok(block.querySelector('input[type=checkbox]').disabled && find('Borrar mis datos'), 'damaged preferences can be erased');

    // The rest of the block, after errors and answers that come late.
    yearly = {...yearly, RecoveryRequired:false};
    seerr = true; ticket = 'Pending'; quotaFull = false; elsewhere = true; importsFail = false; status = 'Pending'; approved = true;
    await reopen();
    // A button is off while it works, and then has the focus again unless something else took it.
    find('Actualizar peticiones').focus();
    await click('Actualizar peticiones');
    assert.equal(doc.activeElement, find('Actualizar peticiones'), 'the focus stays on the button');
    // The keys cannot be read, and everything else still works.
    keysFail = true;
    await reopen();
    assert.match(panel.textContent, /No se han podido leer tus claves/);
    assert.ok(block.querySelector('input[type=checkbox]') && !panel.querySelector('.ai-sync').hidden
        && find('Enviar a Seerr'), 'the rest does not depend on the keys');
    keysFail = false;
    await reopen();
    // The quota can be looked at without losing the offer to ask anyway.
    await click('Enviar a Seerr');
    assert.ok(find('Pedir igualmente'));
    await click('Consultar cuota');
    assert.ok(find('Pedir igualmente'), 'looking at the quota keeps the offer');
    assert.match(panel.querySelector('.ai-quota-info').textContent, /Películas/);
    quotaFail = true;
    await click('Consultar cuota');
    quotaFail = false;
    assert.ok(find('Pedir igualmente') && /Comprueba la conexión/.test(panel.querySelector('.ai-quota-info').textContent),
        'a quota that cannot be read says so beside the offer, not in its place');
    // A list that is read again without error takes the old error away.
    requestsFail = true;
    await click('Actualizar peticiones');
    assert.match(panel.querySelector('[role=alert]').textContent, /Comprueba la conexión/);
    requestsFail = false;
    await click('Actualizar peticiones');
    assert.equal(panel.querySelector('[role=alert]').textContent, '');
    importsFail = true;
    panel.querySelector('.ai-reload').click(); await tick();
    assert.match(panel.querySelector('[role=alert]').textContent, /No se pudo completar/);
    importsFail = false;
    panel.querySelector('.ai-reload').click(); await tick();
    assert.equal(panel.querySelector('[role=alert]').textContent, '');
    // A proposal that another tab applied meanwhile is not erased as if it were still pending.
    assert.ok(find('Rechazar'));
    status = 'Applied';
    await click('Rechazar');
    assert.ok(!removed, 'what was applied elsewhere is not erased');
    assert.match(panel.querySelector('.ai-feedback').textContent, /ha cambiado/);
    assert.ok(find('Borrar registro') && !find('Rechazar'), 'and the list shows it as it is now');
    await click('Borrar registro');
    assert.ok(removed);
    // Ten pending imports are the limit, and the message says so.
    panel.querySelector('.letterboxd-page').value = 1;
    panel.querySelector('.letterboxd-kind').value = 'ratings';
    full = true;
    file.text = async () => 'imdbID,Rating\ntt0133093,5\n';
    await click('Preparar CSV');
    assert.match(panel.querySelector('.letterboxd-status').textContent, /importaciones pendientes/);
    full = false;
    // A page without valid rows still says that there are more.
    file.text = async () => 'Name,Year,Rating\n' + 'Film,2001,\n'.repeat(200) + 'Good,2001,4\n';
    await click('Preparar CSV');
    assert.equal(panel.querySelector('.letterboxd-status').textContent, 'No hay filas válidas en esta página. Continúa con la página 2.');
    // An answer that arrives after the panel was drawn again still shows its error, and says what it is about.
    let release;
    hold = new Promise(done => { release = done; });
    find('Conectar con D').click();
    await tick();
    await click('Actualizar conexiones');
    release();
    await tick(); await tick();
    hold = undefined;
    assert.match(panel.querySelector('[role=alert]').textContent, /otro Jellyfin/);
    assert.equal(panel.querySelector('.sync-code').maxLength, 64, 'a code pasted with a space before it still fits');
    // An invitation redeemed with another scope than the one it was made with says what to look at.
    mismatch = true;
    panel.querySelector('.sync-code').value = 'x'.repeat(43);
    await click('Canjear invitación');
    mismatch = false;
    assert.match(panel.querySelector('.sync-panel').textContent, /alcance distinto del que se eligió al crearlo/);
    // A new key to take the place of an old one: revoking the old one leaves the new one on the screen.
    keys = [{ Id: 'old-key', Name: 'Vieja', Created: new Date().toISOString(), Permissions: { History: true } }];
    listed = true;
    await reopen();
    form.elements.agent.value = 'Nueva';
    form.elements.History.checked = true;
    form.requestSubmit();
    await tick();
    const shown = panel.querySelector('.ai-key textarea');
    assert.match(shown.value, /X-AI-Key: fixture/);
    await click('Revocar');
    assert.deepEqual(keys.map(key => key.Id), ['new-key']);
    assert.match(shown.value, /X-AI-Key: fixture/, 'the key that was just made is still there to be copied');
    await click('Revocar');
    assert.ok(keys.length === 0 && shown.value === '' && panel.querySelector('.ai-key').hidden, 'and it goes when it is the one revoked');
    // A key that another tab had already revoked leaves the list, with the error.
    keys = [{ Id: 'gone-key', Name: 'Otra', Created: new Date().toISOString(), Permissions: { History: true } }];
    await reopen();
    assert.ok(find('Revocar'));
    keys = [];
    revokeFail = true;
    await click('Revocar');
    revokeFail = false;
    assert.ok(!find('Revocar') && /No se pudo completar/.test(panel.querySelector('[role=alert]').textContent), 'the list is read again after a revocation that fails');

    // Answers that take long, or are refused.
    const answer = window.fetch, late = {}, refused = {};
    window.fetch = async (url, opts) => {
        const path = opts.method + ' ' + url.pathname.replace('/jellyfin/AI/', ''), wait = late[path];
        delete late[path];
        if (refused[path]) return {ok:false,status:refused[path]};
        const result = await answer(url, opts);
        await wait;
        return result;
    };
    const slow = path => { let go; late[path] = new Promise(done => { go = done; }); return async () => { go(); await tick(); }; };
    const sync = () => panel.querySelector('.sync-panel');
    const focused = async text => { find(text).focus(); await click(text); return doc.activeElement; };
    [linked, keepLocal, remote, remoteRules] = [true, true, true, {Send:15,Receive:15}];
    choices = [{Id:'o1',Position:6e8,At:'1970-01-01T00:00:00+00:00'}, {Id:'o2',Played:true,At:'2024-05-05T12:00:00+00:00'}];
    let go = slow('GET Requests');
    await reopen();
    assert.ok(find('Sincronizar ahora') && find('Actualizar conexiones') && panel.querySelector('.ai-batches article') && panel.querySelector('.ai-year input'),
        'a part that takes long does not hold back the others');
    assert.ok(!panel.querySelector('.ai-tickets article'));
    await go();
    assert.ok(panel.querySelector('.ai-tickets article'));
    assert.ok(find('1 min 0 s · sin fecha') && !find('Visto · sin fecha'), 'an option without a date says so');

    // Two reads of the same list.
    go = slow('GET Sync');
    find('Actualizar conexiones').click();
    await tick();
    linked = false;
    await click('Sincronizar ahora');
    assert.ok(!find('Desvincular'));
    await go();
    assert.ok(!find('Desvincular'), 'an older answer does not take the place of a newer one');
    linked = true;
    go = slow('GET Sync');
    panel.open = false;
    await tick();
    panel.open = true;
    await tick();
    refused['GET Sync'] = 500;
    form.elements.agent.value = 'Demo';
    form.elements.History.checked = true;
    form.requestSubmit();
    await tick();
    delete refused['GET Sync'];
    assert.ok(!find('Desvincular'));
    await go();
    assert.ok(find('Desvincular'), 'unless the newer one has failed');
    for (const [path, reload, area] of [['GET Imports','Actualizar','.ai-batches'], ['GET Requests','Actualizar peticiones','.ai-tickets']]) {
        go = slow(path);
        const button = area === '.ai-batches' ? panel.querySelector('.ai-reload') : find(reload);
        button.click();
        await tick();
        button.click();
        await tick();
        const drawn = panel.querySelector(area + ' article');
        await go();
        assert.ok(drawn && drawn.isConnected, 'nor in ' + area);
    }

    // What was saved is said, although the other server cannot be asked yet.
    approved = true;
    await reopen();
    refused['POST Sync/Now'] = 429;
    await click('Guardar permisos de D');
    delete refused['POST Sync/Now'];
    assert.match(sync().querySelector('[role=status]').textContent, /^Permisos guardados\. Espera tres segundos/);

    // Whoever uses the keyboard stays in the same place.
    assert.ok((await focused('Actualizar conexiones')) === find('Actualizar conexiones'), 'the focus goes to the same button of the new list');
    const editor = await focused('Guardar vínculo');
    assert.ok(editor.tagName === 'SUMMARY' && editor.textContent === 'Permisos del vínculo' && sync().contains(editor), 'or to what hides it');
    assert.ok((await focused('Desvincular')) === sync(), 'or to the list, when it is gone');
    keys = ['one', 'two'].map(id => ({ Id: id, Name: id, Created: new Date().toISOString(), Permissions: { History: true } }));
    await reopen();
    go = slow('DELETE Keys/one');
    find('Revocar').focus();
    find('Revocar').click();
    await tick();
    assert.ok(find('Revocar').disabled, 'a key is revoked once');
    await go();
    assert.ok(keys.length === 1 && doc.activeElement === panel.querySelector('.ai-saved'), 'and the focus does not go to another key');
    refused['GET Sync'] = 500;
    go = slow('GET Keys');
    find('Revocar').focus();
    find('Revocar').click();
    await tick();
    assert.ok(find('Revocar').disabled, 'nor can it be pressed again until the list arrives, although something else has failed');
    await go();
    delete refused['GET Sync'];
    assert.ok(keys.length === 0 && doc.activeElement === panel.querySelector('.ai-saved'));
    assert.match(panel.querySelector('[role=alert]').textContent, /^Clave revocada\. ./, 'and it says both things');
    for (const part of ['Keys', 'Imports', 'Requests']) {
        delete refused['GET Keys'];
        keys = [{ Id: 'k9', Name: 'Otra', Created: '2025-01-01T00:00:00Z', Permissions: {} }];
        panel.open = false; panel.ontoggle(); panel.open = true; panel.ontoggle(); await tick();
        refused['GET ' + part] = 500;
        find('Revocar').click();
        await tick(); await tick();
        delete refused['GET ' + part];
        assert.match(panel.querySelector('[role=alert]').textContent, /^Clave revocada\. ./, 'also when it is this part that fails: ' + part);
    }

    // Folded sections. Each one says what it has, and unfolds by itself only when something waits for an answer.
    const part = name => panel.querySelector('.ai-card>.ai-' + name), state = name => part(name).querySelector('.ai-state').textContent;
    const ticketOf = (id, state) => ({ Id: id, Status: state, Agent: 'nest', Created: '2026-12-25T17:54:39Z', SeerrId: state === 'Submitted' ? 36 : null,
        Media: { Title: 'Show ' + id, Year: 2027, Type: 'Tv', Tmdb: 234591, Seasons: [1] } });
    let requests = [ticketOf('a', 'Submitted'), ticketOf('b', 'Submitted')], batches = [];
    const sections = { 'GET Requests': () => ({ Enabled: true, Items: requests }), 'GET Imports': () => batches,
        'GET Sync': () => ({ Enabled: true, Name: 'A', Peers: [], Links: [], Conflicts: [], Offline: [], Folders: [], Jellyfin: { Servers: [], Links: [] },
            Services: { Trakt: true, AniList: '123', Mal: true, Connections: [] } }) };
    const usual = window.fetch;
    window.fetch = async (url, opts) => {
        const own = sections[opts.method + ' ' + url.pathname.replace('/jellyfin/AI/', '')];
        return own ? { ok: true, status: 200, json: async () => own(opts.body && JSON.parse(opts.body)) } : usual(url, opts);
    };
    keys = [];
    await reopen();
    assert.deepEqual([...panel.querySelectorAll('.ai-card>details')].filter(d => d.open).length, 0, 'nothing waits, so everything is folded');
    assert.ok(part('sync').hidden, 'there is no other server to link');
    assert.equal(state('services'), ' · Sin conectar');
    assert.deepEqual([...part('services').querySelectorAll('.sync-service>summary')].map(x => x.textContent.split(' ·')[0]), ['Trakt','AniList','MyAnimeList']);
    assert.ok(part('services').querySelector('.letterboxd-file') && state('keys') === ' · Ninguna' && !state('requests'));
    const history = () => part('requests').querySelector('.ai-history');
    assert.ok(history().querySelector('summary').textContent === 'Historial · 2' && !history().open && history().querySelectorAll('article').length === 2);
    assert.match(history().querySelector('article').textContent, /^Show a · 2027 · Temporada 1Enviada a Seerr · .* · nest · #36 · TMDB 234591Ocultar$/);
    history().open = true;
    requests = [ticketOf('a', 'Submitted'), ticketOf('c', 'Pending'), ticketOf('b', 'Submitted'), ticketOf('d', 'Uncertain')];
    await click('Actualizar peticiones');
    assert.ok(part('requests').open && state('requests') === ' · 2 por revisar', 'what waits is shown');
    assert.deepEqual([...part('requests').querySelectorAll('.ai-tickets>article>strong')].map(x => x.textContent.slice(0, 6)), ['Show c','Show d']);
    assert.ok(history().open && history() === part('requests').querySelector('.ai-tickets').lastElementChild, 'the history stays open, after what waits');
    // Each one hides what they no longer want to see, and it can be shown again.
    const asks = [], rowsOf = area => [...area.children].filter(x => x.tagName === 'ARTICLE').map(x => x.firstChild.textContent.slice(0, 6));
    sections['POST Requests/Hide'] = body => { asks.push(body); requests = requests.map(r => body.Ids.includes(r.Id) ? { ...r, Hidden: body.Hidden } : r); };
    assert.equal([...part('requests').querySelectorAll('.ai-tickets>article button')].filter(b => b.textContent === 'Ocultar').length, 0, 'what waits needs an answer');
    await click('Ocultar');
    assert.deepEqual(asks, [{ Ids: ['a'], Hidden: true }]);
    const away = () => history().querySelector('.ai-hidden');
    assert.ok(history().open && !away().open && history().firstChild.textContent === 'Historial · 1' && away().firstChild.textContent === 'Ocultas · 1');
    assert.deepEqual([rowsOf(history()), rowsOf(away())], [['Show b'], ['Show a']]);
    away().open = true;
    await click('Volver a mostrar');
    assert.ok(!away() && rowsOf(history()).length === 2 && asks[1].Hidden === false);
    await click('Ocultar todo');
    assert.deepEqual(asks[2], { Ids: ['a','b'], Hidden: true });
    assert.ok(history().firstChild.textContent === 'Historial' && rowsOf(away()).length === 2 && state('requests') === ' · 2 por revisar');
    part('requests').open = false;
    await click('Actualizar peticiones');
    assert.ok(!part('requests').open, 'and it is not unfolded again for the same');
    batches = [{ ...batch, Status: 'Applied' }, { ...batch, Id: '124', Status: 'Pending' }];
    panel.querySelector('.ai-reload').click(); await tick();
    assert.ok(part('incoming').open && state('incoming') === ' · 1 por revisar');
    assert.ok(part('incoming').querySelector('.ai-batches>article') && part('incoming').querySelectorAll('.ai-history article').length === 1);
    assert.equal(panel.querySelector('[role=alert]').parentElement, panel.querySelector('.ai-card'), 'an error is seen whatever is folded');
    // The same Trakt on both servers.
    let known = { Trakt: null, Only: false, Ready: false, Peers: [{ Name: 'B <img src=x>', State: null }] }, joined = [], left = [];
    const calls = [];
    sections['GET Sync'] = () => ({ Enabled: true, Name: 'A', Administrator: false, Peers: ['B <img src=x>'], Links: joined, Conflicts: [], Offline: [], Folders: [], Pending: 0, Match: known, Refused: left,
        Jellyfin: { Servers: [], Links: [] }, Services: { Trakt: false, AniList: null, Mal: false, Connections: [] } });
    for (const action of ['Services/Identify', 'Services/Identified', 'Services/Forget', 'Rematch', 'Unlink'])
        sections['POST Sync/' + action] = body => { calls.push([action, body]); return { Url: 'https://trakt.tv/activate', UserCode: 'CODE-1', Connected: true }; };
    const card = () => part('sync').querySelector('.sync-match');
    approved = true;
    await click('Actualizar conexiones');
    assert.ok(/no ha configurado Trakt/.test(card().textContent) && !find('Identificarme con Trakt'));
    known.Ready = true;
    await click('Actualizar conexiones');
    assert.match(card().textContent, /tus cuentas se vinculan solas.*No necesita el plugin de Trakt/);
    await click('Identificarme con Trakt');
    assert.match(card().textContent, /CODE-1/);
    known = { ...known, Trakt: 'Someone <b>', Only: true };
    await click('Comprobar autorización');
    assert.deepEqual(calls.map(c => c[0]), ['Services/Identify', 'Services/Identified']);
    assert.match(card().textContent, /Aquí eres Someone <b> en Trakt.*B <img src=x> · Se buscará tu cuenta/);
    known.Peers[0].State = 'Off';
    await click('Actualizar conexiones');
    assert.match(card().textContent, /Falta que su administrador active/);
    known.Peers[0].State = 'Refused';
    await click('Actualizar conexiones');
    await click('Volver a vincular sola con B <img src=x>');
    assert.deepEqual(calls.at(-1), ['Rematch', { Peer: 'B <img src=x>' }]);
    joined = [{ Peer: 'B <img src=x>', Id: '9', Auto: true, Rules: {} }];
    await click('Actualizar conexiones');
    assert.ok(!/Refused|Te desvinculaste/.test(card().textContent) && /Vinculada sola porque usas el mismo Trakt/.test(part('sync').querySelector('.sync-auto').textContent));
    await click('Desvincular');
    assert.ok(/No volverá a vincularse sola/.test(prompt) && calls.at(-1)[0] === 'Unlink');
    joined = [{ Peer: 'B <img src=x>', Id: '9', Auto: true, Admin: 'maria <b>', Rules: {} }];
    await click('Actualizar conexiones');
    assert.match(part('sync').querySelector('.sync-auto').textContent, /Vinculada por los administradores con la cuenta «maria <b>» de B <img src=x>/);
    await click('Desvincular');
    assert.ok(/no podrán volver a vincularla sin tu permiso/.test(prompt) && calls.at(-1)[0] === 'Unlink');
    [joined, left] = [[], ['B <img src=x>']];
    await click('Actualizar conexiones');
    await click('Permitir que me vinculen con B <img src=x>');
    assert.deepEqual(calls.at(-1), ['Rematch', { Peer: 'B <img src=x>' }]);
    left = [];
    await click('Olvidar mi Trakt');
    assert.equal(calls.at(-1)[0], 'Services/Forget');
    assert.ok(!part('sync').querySelector('img,b'), 'what a server says is text');
    known = { ...known, Peers: [] };
    await click('Actualizar conexiones');
    assert.equal(card(), null, 'nothing about it until an administrator allows it');
    dom.window.close();
    console.log('PASS - profile scopes, review, cancellation, confirmation, undo and text escaping');
}
run().catch(e => { console.error(e); process.exitCode = 1; });
