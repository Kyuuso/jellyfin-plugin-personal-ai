// The page of the dashboard. Everything that comes from a server is written as text, never as HTML.
const t = (obj, key) => obj?.[key] ?? obj?.[key[0].toLowerCase() + key.slice(1)];

const errors = {
    Address: 'Esa dirección no es válida. Cópiala de la barra del navegador, por ejemplo https://jellyfin.ejemplo.com.',
    Http: 'La dirección tiene que empezar por https:// y tener un certificado válido.',
    CodeHttp: 'El servidor de ese código no tiene https.',
    Self: 'Esa es la dirección de este mismo servidor. Escribe la del otro.',
    Name: 'Usa un nombre de hasta 64 letras o números, sin tildes, eñes ni comas.',
    NameTaken: 'Ya hay un servidor con ese nombre. Elige otro. Si es el mismo servidor con otra dirección, usa «Cambiar dirección».',
    AddressTaken: 'Ese servidor ya está en la lista.',
    Full: 'Has llegado al máximo de 16 servidores.',
    Code: 'El código no está completo o no es de Personal Sync & AI. Cópialo entero, desde PSYNC2- hasta el final.',
    CodeOld: 'Ese código es de una versión anterior. Los dos servidores necesitan la 2.7. Actualizadlos y pide otro código.',
    Spent: 'Ese código ya se ha usado, ha caducado o hay otro más nuevo. Pide otro.',
    NoAnswer: 'El servidor que creó el código no responde. Comprueba que está encendido y que se puede abrir desde aquí, e inténtalo de nuevo.',
    Old: 'Ese servidor tiene una versión anterior a la 2.7 y no puede usar los códigos nuevos. Su administrador tiene que actualizar el plugin antes. La conexión actual sigue funcionando.',
    CodeOwn: 'Ese código lo has creado en este servidor. Tiene que pegarlo el administrador del otro.',
    Service: 'Comprueba el identificador. No puede llevar espacios, y el de AniList son solo números.',
    Gone: 'Ese servidor ya no está en la lista. Actualiza la página.',
    Broken: 'El archivo sync.json tiene un error. Corrígelo y actualiza la página.',
    Invalid: 'El archivo sync.json contiene datos que no son válidos. Corrígelo a mano y actualiza la página.',
    Empty: 'Añade antes un servidor o un servicio.',
    Unable: 'Esa cuenta no puede sincronizarse ahora: está desactivada, fuera de su horario o sin acceso remoto o a todos los dispositivos.',
    Many: 'Puedes proponer hasta 100 personas a la vez.',
    LinkedHere: 'Esa cuenta tuya ya está vinculada con ese servidor.',
    LinkedThere: 'Esa persona ya está vinculada con otra cuenta de aquí.',
    RefusedHere: 'Esa persona se desvinculó. Solo ella puede permitirlo otra vez, desde su perfil.',
    RefusedThere: 'Esa persona se desvinculó en el otro servidor. Solo ella puede permitirlo otra vez, desde su perfil.',
    Busy: 'Esa cuenta tiene otra vinculación a medias. Inténtalo dentro de 10 minutos.',
    Withdrawn: 'El otro administrador ha retirado esa propuesta o ha caducado. Pulsa «Comprobar» para ver las que quedan.',
    OldLink: 'El otro servidor necesita la versión 2.8 para vincular cuentas desde aquí.',
    TooLarge: 'El historial de esa persona no cabe en un solo intercambio, así que no se puede combinar.',
    NoLink: 'No se ha podido comparar el historial porque algún servidor no responde. No se ha vinculado nada. Inténtalo de nuevo.',
    Retry: 'Algo ha cambiado mientras tanto, por ejemplo porque esa persona está viendo algo. No se ha vinculado. Vuelve a pulsar «Ver cambios».',
    Watching: 'Esa persona está viendo algo ahora. Espera a que termine e inténtalo de nuevo. No ha cambiado nada.',
    Others: 'Esa cuenta también está vinculada con otros servidores, que le devolverían lo mismo. Tiene que desvincularlos antes desde su perfil.',
    Lost: 'Ya no se guarda lo que había antes de ese vínculo, o su archivo está dañado.',
    Linking: 'El otro servidor no ha confirmado todavía. Se terminará solo en unos minutos.',
    Disk: 'Jellyfin no ha podido guardar el cambio. Comprueba el espacio y los permisos de su carpeta de datos.'
};

// What the other server says about linking accounts by themselves.
const matches = {
    Ready: name => ['good', 'Activado en los dos servidores. Cada persona se identifica con su Trakt una vez en cada uno, desde su perfil, en Personal Sync & AI → Sincronización entre cuentas.'],
    Off: name => ['wait', 'Falta que el administrador de ' + name + ' lo active también en su servidor.'],
    Old: name => ['wait', name + ' necesita actualizar el plugin a la versión 2.6 o posterior.'],
};

// What to say, how it looks and what to do about it.
const states = {
    Ready: ['good', 'Conectado'],
    Waiting: ['wait', 'Falta el otro servidor', 'Su administrador tiene que pegar allí el código, en Panel de control → Personal Sync & AI → Tengo un código. Sirve una vez y caduca en 24 horas. Si hace falta, crea otro.'],
    Old: ['wait', 'Hay que actualizarlo', 'Ese servidor tiene una versión del plugin anterior a la 2.7. Cuando su administrador lo actualice, crea otro código.'],
    Offline: ['bad', 'No responde', 'Comprueba que está encendido y que se puede abrir desde Internet.'],
    Unknown: ['bad', 'Dirección no encontrada', 'Ese dominio no existe o no se puede consultar ahora. Revisa que esté bien escrito.'],
    Certificate: ['bad', 'Certificado no válido', 'El certificado HTTPS de ese servidor ha caducado o no es de confianza. Su administrador tiene que renovarlo.'],
    NotJellyfin: ['bad', 'No es un Jellyfin', 'En esa dirección responde otra cosa. Si Jellyfin está en una subcarpeta, inclúyela, por ejemplo https://ejemplo.com/jellyfin.'],
    NoPlugin: ['wait', 'Le falta el plugin', 'Ese Jellyfin responde, pero no tiene Personal Sync & AI o está desactivado.'],
    NoQuickConnect: ['wait', 'Sin Conexión rápida', 'Su administrador tiene que activar Conexión rápida en Panel de control → General.'],
    Failed: ['bad', 'Sin comprobar', 'No se ha podido comprobar. Inténtalo de nuevo.']
};

const guides = {
    Trakt: {
        page: 'https://trakt.tv/oauth/applications/new', where: 'Crea una aplicación en Trakt',
        id: 'Client ID', secret: 'Client Secret (solo si Trakt te lo da)',
        extra: 'Mientras la aplicación esté en modo Development, solo sirve para tu cuenta y las que invites desde Trakt.'
    },
    AniList: { page: 'https://anilist.co/settings/developer', where: 'Crea un cliente en AniList', id: 'ID del cliente' },
    MyAnimeList: {
        page: 'https://myanimelist.net/apiconfig/create', where: 'Crea una aplicación en MyAnimeList, de tipo «other»',
        id: 'Client ID', secret: 'Client Secret (solo si lo tiene)'
    }
};

const insecure = url => /^\s*http:\/\//i.test(url || '');
const accepting = 'Lo que se envían los dos plugins va cifrado con su propia clave, así que nadie puede leer ni cambiar el historial. Quien esté en medio sí puede ver los nombres de los servidores y cuándo se conectan.\nSi se puede, es mejor que su administrador active https.';

export default function (view) {
    const body = view.querySelector('.ps-body');
    let info, showing = 0, open = new Set(), secret;

    async function call(operation, data) {
        const client = window.ApiClient;
        const response = await fetch(client.getUrl('AI/Setup' + (operation ? '/' + operation : '')), {
            method: operation ? 'POST' : 'GET', cache: 'no-store', redirect: 'error',
            headers: { Authorization: 'MediaBrowser Token="' + client.accessToken() + '"', 'Content-Type': 'application/json' },
            body: operation && JSON.stringify(data || {})
        });
        if (response.status === 409) {
            const code = t(await response.json(), 'Error');
            throw Object.assign(Error(errors[code] || 'No se ha podido guardar el cambio.'), { code });
        }
        if (response.status === 401 || response.status === 403) throw Error('Entra con una cuenta de administrador.');
        if (!response.ok) throw Error('Jellyfin no ha respondido como se esperaba. Actualiza la página e inténtalo de nuevo.');
        return response.status === 204 ? undefined : response.json();
    }

    function make(parent, tag, text, className) {
        const node = document.createElement(tag);
        if (text) node.textContent = text;
        if (className) node.className = className;
        parent?.append(node);
        return node;
    }

    function note(parent, kind, text) {
        const node = make(parent, 'div', text, 'ps-note');
        if (kind) node.dataset.kind = kind;
        node.setAttribute('role', kind === 'bad' ? 'alert' : 'status');
        return node;
    }

    // A button that cannot be pressed twice, with its error next to it.
    function button(parent, text, run, className = '') {
        const node = make(parent, 'button', text, className);
        node.type = 'button';
        node.addEventListener('click', async () => {
            const place = node.closest('.ps-panel,.ps-server,details,.ps-card') || body;
            place.querySelector(':scope > .ps-error')?.remove();
            node.disabled = true;
            node.setAttribute('aria-busy', 'true');
            try { await run(); }
            catch (error) {
                const shown = note(place, 'bad', error instanceof TypeError ? 'No hay conexión con Jellyfin. Inténtalo de nuevo.' : error.message);
                shown.classList.add('ps-error');
            }
            finally { node.disabled = false; node.removeAttribute('aria-busy'); }
        });
        return node;
    }

    function field(parent, text, value = '', hint = '', type = 'text') {
        const label = make(parent, 'label', text);
        const input = make(label, type === 'area' ? 'textarea' : 'input');
        if (type !== 'area') input.type = type;
        input.value = value;
        input.autocomplete = type === 'password' ? 'new-password' : 'off';
        input.spellcheck = false;
        input.setAttribute('autocapitalize', 'off');
        if (hint) make(label, 'small', hint);
        // Enter does the main thing of its panel.
        if (type !== 'area') input.addEventListener('keydown', event => {
            if (event.key !== 'Enter') return;
            event.preventDefault();
            [...(input.closest('.ps-panel,details,.ps-card')?.querySelectorAll('button.ps-main') || [])].pop()?.click();
        });
        return input;
    }

    async function copy(text, node) {
        try { await navigator.clipboard.writeText(text); }
        catch {
            // The clipboard needs HTTPS, and the dashboard is often opened from the local network.
            const area = make(view, 'textarea');
            area.value = text;
            area.select();
            const done = document.execCommand('copy');
            area.remove();
            if (!done) throw Error('El navegador no permite copiar. Selecciona el texto y cópialo a mano.');
        }
        const before = node.textContent;
        node.textContent = '✓ Copiado';
        setTimeout(() => { node.textContent = before; }, 2000);
    }

    function copyable(parent, text) {
        const row = make(parent, 'div', '', 'ps-copy');
        make(row, 'code', text);
        const node = button(row, 'Copiar', () => copy(text, node), 'ps-small');
    }

    function link(parent, text, href, outside = true) {
        const node = make(parent, 'a', text);
        node.href = href;
        if (outside) { node.target = '_blank'; node.rel = 'noopener noreferrer'; }
        return node;
    }

    // The address that the other server needs. The one that is open now works only if it is public.
    function own() {
        const here = window.ApiClient.serverAddress?.() || '';
        return t(info, 'Own') || (/^https:/.test(here) ? here : '');
    }

    // Undefined when the administrator does not want an address without HTTPS.
    function agree(which, ...urls) {
        if (!urls.some(insecure)) return false;
        return confirm('¿Usar ' + which + ' sin https?\n' + accepting) || undefined;
    }

    async function refresh(message) {
        const turn = ++showing;
        const fresh = await call();
        if (turn !== showing) return;
        info = fresh;
        draw(message);
    }

    function draw(message) {
        body.replaceChildren();
        if (t(info, 'Broken')) {
            note(body, 'bad', 'La sincronización está parada porque el archivo sync.json tiene un error. Está en la carpeta de datos de Jellyfin, dentro de personal-ai. '
                + 'Corrígelo y actualiza esta página. No se cambia desde aquí para no perder lo que contiene.');
            return;
        }
        if (message) note(body, 'good', message);
        if (!t(info, 'Empty')) power();
        servers();
        services();
        identity();
    }

    function power() {
        const on = t(info, 'Enabled');
        const label = make(body, 'label', '', 'ps-switch');
        const input = make(label, 'input');
        input.type = 'checkbox';
        input.checked = on;
        make(label, 'span', on ? 'Sincronización activada' : 'Sincronización desactivada');
        input.addEventListener('change', async () => {
            input.disabled = true;
            try {
                if (!input.checked && !confirm('¿Desactivar la sincronización de todas las cuentas?\nLo que se vea mientras tanto no se compartirá después. Los servidores y las cuentas vinculadas se conservan.')) {
                    input.checked = true;
                    return;
                }
                await call('Turn', { On: input.checked });
                await refresh();
            } catch (error) {
                input.checked = on;
                note(label.parentElement, 'bad', error.message);
            } finally { input.disabled = false; }
        });
    }

    function servers() {
        const card = make(body, 'section', '', 'ps-card');
        make(card, 'h2', 'Servidores');
        const peers = t(info, 'Peers'), plain = t(info, 'Plain');
        const list = make(card, 'div');
        const tools = make(card, 'div');
        const panel = make(card, 'div');
        const show = draw => {
            panel.replaceChildren();
            tools.hidden = true;
            const box = make(panel, 'div', '', 'ps-panel');
            draw(box, () => { panel.replaceChildren(); tools.hidden = false; tools.querySelector('button')?.focus(); });
            box.querySelector('input,textarea')?.focus();
            box.scrollIntoView?.({ block: 'nearest', behavior: 'smooth' });
        };
        if (!peers.length && !plain.length) make(list, 'p', 'Todavía no hay ninguno. Añade el Jellyfin de un amigo o tu otro servidor. Se comparte lo visto y por dónde va cada título, nunca los archivos ni las contraseñas.', 'ps-soft');
        // Once a server answers, what is missing is on the side of each person.
        const next = note(card, '', 'Siguiente paso: cada persona vincula su propia cuenta desde su perfil, en Personal Sync & AI → Sincronización entre cuentas. Si no lo van a hacer, usa «Vincular cuentas» y hazlo tú con el otro administrador. ');
        link(next, 'Abrir mi perfil', '#/userprofile?userId=' + window.ApiClient.getCurrentUserId(), false);
        next.hidden = true;
        list.after(next);
        const ready = item => { if (!t(item, 'Accounts')) next.hidden = false; };
        const checks = [...peers.map(p => server(list, p, true, show, ready)), ...plain.map(s => server(list, s, false, show, ready))];
        button(tools, 'Añadir un servidor', () => show(find), peers.length || plain.length ? '' : 'ps-main');
        button(tools, 'Tengo un código', () => show(accept));
        if (t(info, 'Enabled')) checks.forEach(check => check());
    }

    function server(list, item, plugin, show, ready) {
        const name = t(item, 'Name'), accounts = t(item, 'Accounts');
        const row = make(list, 'article', '', 'ps-server');
        const head = make(row, 'div', '', 'ps-head');
        make(head, 'strong', name);
        const pill = make(head, 'span', t(info, 'Enabled') ? 'Comprobando…' : 'En pausa', 'ps-pill');
        pill.setAttribute('role', 'status');
        make(row, 'div', t(item, 'Url') + ' · ' + (plugin ? 'con el plugin' : 'sin el plugin') + ' · '
            + (accounts === 0 ? 'ninguna cuenta vinculada' : accounts === 1 ? '1 cuenta vinculada' : accounts + ' cuentas vinculadas'), 'ps-soft');
        if (insecure(t(item, 'Url'))) make(row, 'div', 'Sin https. El historial va cifrado entre los dos plugins, pero se ve cuándo se conectan.', 'ps-soft');
        const help = make(row, 'p', '', 'ps-soft');
        help.hidden = true;
        const allowed = plugin && match(row, item) || make(null, 'div');
        const offer = make(row, 'div');
        let offers = [], links;
        let later;
        const check = async again => {
            clearTimeout(later);
            if (again !== true) {
                pill.textContent = 'Comprobando…';
                delete pill.dataset.kind;
            }
            let answer;
            try { answer = await call('Check', { Name: name }); } catch { answer = { State: 'Failed' }; }
            const state = t(answer, 'State');
            const [kind, text, advice] = states[state] || states.Failed;
            pill.dataset.kind = kind;
            pill.textContent = text;
            help.textContent = advice || '';
            help.hidden = !advice;
            const [look, told] = matches[t(answer, 'Match')]?.(name) || [];
            allowed.textContent = told || '';
            allowed.dataset.kind = look || '';
            allowed.hidden = !told;
            if (state === 'Ready') ready(item);
            [offers, links] = [t(answer, 'Proposed') || [], t(answer, 'Links')];
            offer.replaceChildren();
            if (offers.length) {
                note(offer, 'wait', name + ' propone vincular a ' + (offers.length > 3 ? offers.length + ' personas' : offers.map(o => t(o, 'Name')).join(', ')) + '. Tú dices quién es cada una aquí.');
                button(offer, 'Revisar propuesta', review, 'ps-small ps-main');
            }
            // The other administrator may be using the code now.
            if (state === 'Waiting') later = setTimeout(() => { if (row.isConnected && !view.classList.contains('hide')) check(true); }, 10000);
        };
        const review = () => people(name, () => offers, links, show);
        if (plugin && t(info, 'Enabled')) button(row, 'Vincular cuentas', review, 'ps-small');
        if (t(info, 'Enabled')) button(row, 'Comprobar', () => check(), 'ps-small');
        if (plugin) {
            button(row, 'Crear otro código', () => show((box, close) => renew(box, close, name)), 'ps-small');
            button(row, 'Cambiar dirección', () => show((box, close) => move(box, close, item)), 'ps-small');
        }
        button(row, 'Quitar', async () => {
            if (!confirm('¿Quitar ' + name + '?\n' + (accounts ? (accounts === 1 ? 'Una cuenta dejará' : accounts + ' cuentas dejarán') + ' de sincronizarse con él. ' : '')
                + 'Lo que ya se ha sincronizado se conserva.')) return;
            await call('Remove', { Name: name });
            await refresh('Has quitado ' + name + '.' + (plugin ? ' Su administrador también puede quitar este servidor del suyo.' : ''));
        }, 'ps-small');
        return check;
    }

    // For the people who will not link their accounts. Each administrator says who is who on their own server.
    async function people(name, offers, links, show) {
        const users = await call('People', { Name: name });
        const plain = text => text.normalize('NFD').replace(/[\u0300-\u036f]/g, '').trim().toLowerCase();
        show((box, close) => {
            make(box, 'h3', 'Vincular cuentas con ' + name);
            make(box, 'p', 'Para quien no vaya a hacerlo desde su perfil. Se combina todo lo que ha visto en los dos servidores. Avisa antes a cada persona. Si te equivocas, puedes volver atrás durante 90 días.', 'ps-soft');
            if (links === 'Old') note(box, 'wait', name + ' necesita la versión 2.8 del plugin. Puedes dejar preparada tu propuesta, y su administrador la verá cuando actualice.');
            const waiting = offers();
            if (waiting.length) {
                make(box, 'h3', 'Lo que propone ' + name);
                for (const offer of waiting) receive(box, name, offer, users, plain);
            }
            make(box, 'h3', waiting.length ? 'O propón tú a los tuyos' : 'Propón a los tuyos');
            make(box, 'p', 'Marca a quién quieres vincular. El administrador de ' + name + ' verá solo esos nombres y dirá quién es cada persona allí. Antes de aceptar verá también algunos títulos de ejemplo.', 'ps-soft');
            const list = make(box, 'div', '', 'ps-people'), picks = [];
            for (const user of users) {
                const state = t(user, 'State'), who = t(user, 'Who');
                const label = make(list, 'label', '', 'ps-switch');
                const input = make(label, 'input');
                input.type = 'checkbox';
                input.checked = state === 'Proposed';
                input.disabled = !!state && state !== 'Proposed';
                make(label, 'span', t(user, 'Name') + ({ Linked: who ? ' · vinculada con «' + who + '»' : ' · ya vinculada', Refused: ' · se desvinculó, solo ella puede volver',
                    Unable: ' · no puede sincronizarse ahora', Proposed: ' · propuesta, falta que la acepten' }[state] || ''));
                if (!input.disabled) picks.push([input, user]);
                if (t(user, 'Undo')) button(list, 'Deshacer el vínculo de ' + t(user, 'Name') + ' con «' + t(user, 'With') + '»', () => undo(name, user), 'ps-small');
            }
            const had = picks.filter(([input]) => input.checked).length;
            if (picks.length) button(box, 'Guardar propuesta', async () => {
                const chosen = picks.filter(([input]) => input.checked).map(([, user]) => user);
                if (!chosen.length && !had) throw Error('Marca al menos a una persona.');
                if (chosen.length && !confirm('¿Proponer a ' + name + ' que vincule a ' + chosen.map(u => t(u, 'Name')).join(', ') + '?\nSu administrador verá algunos títulos para comprobar quién es. Si acepta, lo que haya visto cada una pasará también a ese servidor. Avísales antes.')) return;
                await call('Propose', { Name: name, Users: chosen.map(u => t(u, 'Id')) });
                await refresh(chosen.length ? 'Propuesta guardada durante 30 días. El administrador de ' + name + ' la verá en su panel, en Personal Sync & AI, y elegirá quién es cada persona.' : 'Has retirado la propuesta.');
            }, 'ps-main');
            button(box, 'Cerrar', close);
        });
    }

    async function undo(name, user) {
        const who = t(user, 'Name'), other = t(user, 'With');
        if (!confirm('¿Deshacer el vínculo de «' + who + '» con «' + other + '» de ' + name + '?\nSe desvinculan, y «' + who + '» recupera lo que tenía visto aquí antes del ' + new Date(t(user, 'Since')).toLocaleString()
            + '. Lo que haya visto después por su cuenta se conserva.\nPara «' + other + '», su administrador tiene que hacer lo mismo en ' + name + '.')) return;
        const done = await call('Undo', { User: t(user, 'Id'), Link: t(user, 'Undo') });
        const back = t(done, 'Restored'), left = t(done, 'Left');
        await refresh('«' + who + '» ya no está vinculada con «' + other + '». ' + (back === 1 ? '1 título vuelve' : back + ' títulos vuelven') + ' a como estaba antes.'
            + (left ? ' ' + (left === 1 ? '1 se ha dejado' : left + ' se han dejado') + ' como está porque ha cambiado después.' : '') + ' Avisa al administrador de ' + name + ' para que haga lo mismo con «' + other + '».');
    }

    // A name that is the same is only a suggestion: it can be another person.
    function receive(box, name, offer, users, plain) {
        const who = t(offer, 'Name'), free = users.filter(u => !t(u, 'State') || t(u, 'State') === 'Proposed');
        const row = make(box, 'div', '', 'ps-panel');
        const label = make(row, 'label', '«' + who + '» de ' + name + ' es aquí:');
        const select = make(label, 'select');
        make(select, 'option', 'Elige a la persona…').value = '';
        for (const user of free) make(select, 'option', t(user, 'Name')).value = t(user, 'Id');
        const same = free.find(u => plain(t(u, 'Name')) === plain(who));
        if (same) {
            select.value = t(same, 'Id');
            make(label, 'small', 'Sugerida porque se llama igual. Comprueba que es la misma persona.');
        }
        const result = document.createElement('div');
        select.addEventListener('change', () => result.replaceChildren());
        button(row, 'Ver cambios', async () => {
            result.replaceChildren();
            if (!select.value) throw Error('Elige quién es «' + who + '» en este servidor.');
            const user = select.value, mine = select.selectedOptions[0].textContent;
            select.disabled = true;
            try {
                const plan = await call('Weigh', { Name: name, Proposal: t(offer, 'Id'), User: user });
                note(result, '', 'Se unirán «' + mine + '» de aquí y «' + t(plan, 'Who') + '» de ' + name + '.');
                for (const count of t(plan, 'Counts')) {
                    const titles = t(count, 'Changes') + t(count, 'Conflicts'), some = t(count, 'Titles') || [];
                    make(result, 'div', 'En ' + (t(count, 'Server') === t(info, 'Name') ? 'este servidor' : t(count, 'Server')) + (!titles ? ' no cambia nada.' : titles === 1 ? ' cambiará 1 título' : ' cambiarán hasta ' + titles + ' títulos')
                        + (!titles ? '' : some.length ? (some.length < titles ? ', entre ellos: ' : ': ') + some.join(', ') + '.' : '.'), 'ps-soft');
                }
                make(result, 'div', '¿Te cuadran los títulos? Si no, puede ser otra persona.', 'ps-soft');
                button(result, 'Vincular', async () => {
                    if (!confirm('¿Seguro que «' + mine + '» y «' + t(plan, 'Who') + '» son la misma persona?\nSe combinará todo lo que han visto. Si te equivocas, puedes deshacerlo durante 90 días en «Vincular cuentas».')) return;
                    await call('Bind', { User: user, Link: t(plan, 'Id') });
                    await refresh('«' + mine + '» ya está vinculada con «' + t(plan, 'Who') + '» de ' + name + '.');
                }, 'ps-main');
                button(result, 'No vincular', async () => {
                    await call('Drop', { User: user, Link: t(plan, 'Id') });
                    result.replaceChildren();
                });
            } finally { select.disabled = false; }
        });
        row.append(result);
    }

    // The accounts that have the same Trakt on both servers. Returns where to say what the other one answers.
    function match(row, item) {
        const name = t(item, 'Name'), on = t(item, 'Match');
        const label = make(make(row, 'div'), 'label', '', 'ps-switch');
        const input = make(label, 'input');
        input.type = 'checkbox';
        input.checked = on;
        make(label, 'span', 'Vincular solas las cuentas con el mismo Trakt');
        const told = make(row, 'div', '', 'ps-note');
        told.hidden = true;
        input.addEventListener('change', async () => {
            input.disabled = true;
            row.querySelector(':scope > .ps-error')?.remove();
            try {
                if (input.checked && !confirm('¿Vincular solas las cuentas con el mismo Trakt en ' + name + '?\nSe combinará todo lo que haya visto cada persona, sin preguntarle. Si después se desvincula, lo que ya se ha combinado no se deshace.\nActívalo solo si te fías de su administrador.')) {
                    input.checked = false;
                    return;
                }
                await call('Match', { Name: name, On: input.checked });
                await refresh();
            } catch (error) {
                input.checked = on;
                note(row, 'bad', error.message).classList.add('ps-error');
            } finally { input.disabled = false; }
        });
        if (on && !t(t(t(info, 'Services'), 'Trakt'), 'Ready')) note(row, 'wait', 'Falta configurar Trakt en este servidor, más abajo, en Servicios externos.');
        return told;
    }

    function find(box, close) {
        make(box, 'h3', 'Añadir un servidor');
        const url = field(box, 'Dirección del otro Jellyfin', '', 'Cópiala de la barra del navegador, tal cual.');
        url.placeholder = 'https://jellyfin.ejemplo.com';
        url.inputMode = 'url';
        const result = make(box, 'div');
        const search = button(box, 'Buscar', async () => {
            result.replaceChildren();
            const http = agree('ese servidor', url.value);
            if (http === undefined) return;
            const found = await call('Look', { Url: url.value, Http: http || undefined });
            const state = t(found, 'State');
            if (state !== 'Found') { const [, title, advice] = states[state]; note(result, 'bad', title + '. ' + advice); return; }
            url.value = t(found, 'Url');
            // Another address needs another search.
            url.addEventListener('input', () => { result.replaceChildren(); search.hidden = false; cancel.hidden = false; }, { once: true });
            search.hidden = cancel.hidden = true;
            const plugin = t(found, 'Plugin');
            if (!plugin && insecure(url.value)) {
                note(result, 'bad', 'Ese Jellyfin no tiene el plugin ni https. Sin el plugin, la sesión de cada persona viajaría sin cifrar, así que su administrador tiene que instalar el plugin o activar https.');
                button(result, 'Cancelar', close);
                return;
            }
            if (plugin && !t(found, 'Pairs')) {
                note(result, 'wait', 'Encontrado, pero su plugin es anterior a la 2.7. Su administrador tiene que actualizarlo. Después, vuelve a buscarlo.');
                button(result, 'Cancelar', close);
                return;
            }
            note(result, 'good', 'Encontrado: Jellyfin ' + t(found, 'Version') + (plugin ? ', con el plugin.' : ', sin el plugin.'));
            if (!plugin) make(result, 'p', 'También sirve así: cada persona entra con su cuenta de ese servidor mediante Conexión rápida. Si su administrador puede instalar el plugin, es mejor hacerlo antes, porque se sincroniza más rápido y pide elegir si hay cambios en los dos lados.', 'ps-soft');
            const name = field(result, 'Nombre para reconocerlo', t(found, 'Name'), 'Lo verán las personas de este servidor. Sin tildes ni comas.');
            const mine = plugin && field(result, 'Dirección de este servidor', own(), 'La que usa el otro servidor para llegar hasta aquí. Tiene que abrirse desde Internet, mejor con https.');
            if (plugin) button(result, 'Crear código', async () => {
                const bare = agree('este servidor', mine.value);
                if (bare === undefined) return;
                const made = await call('Add', { Name: name.value, Url: url.value, Own: mine.value, Http: http || bare || undefined });
                await refresh();
                code(t(made, 'Code'), name.value.trim());
            }, 'ps-main');
            else button(result, 'Añadir', async () => {
                await call('AddPlain', { Name: name.value, Url: url.value });
                await refresh('Has añadido ' + name.value.trim() + '. Cada persona conecta su cuenta desde su perfil, en Personal Sync & AI → Sincronización entre cuentas → Jellyfin sin plugin.');
            }, 'ps-main');
            if (!plugin && !t(info, 'Key')) key(result);
            button(result, 'Cancelar', close);
            name.focus();
        }, 'ps-main');
        const cancel = button(box, 'Cancelar', close);
    }

    // It is shown only once, since the server does not give it again.
    function code(text, name) {
        const box = document.createElement('div');
        box.className = 'ps-panel';
        make(box, 'h3', 'Envía este código al administrador de ' + name);
        const area = field(box, 'Código', text, 'Envíalo en privado. Sirve una sola vez y caduca en 24 horas. No lleva ninguna clave: la crean los dos servidores al conectarse.', 'area');
        area.readOnly = true;
        area.addEventListener('focus', () => area.select());
        const steps = make(box, 'ol');
        make(steps, 'li', 'En su Jellyfin, abre Panel de control → Personal Sync & AI.');
        make(steps, 'li', 'Pulsa «Tengo un código», lo pega y pulsa «Conectar».');
        make(steps, 'li', 'En unos segundos, aquí pondrá «Conectado».');
        const send = button(box, 'Copiar código', () => copy(text, send), 'ps-main');
        button(box, 'Hecho', () => box.remove());
        body.querySelector('.ps-card').append(box);
        box.scrollIntoView?.({ block: 'nearest', behavior: 'smooth' });
        send.focus();
    }

    function accept(box, close) {
        make(box, 'h3', 'Tengo un código');
        const text = field(box, 'Pega el código que te han enviado', '', 'Acéptalo solo si conoces a quien te lo ha dado: su servidor verá lo que compartan las cuentas que se vinculen.', 'area');
        text.placeholder = 'PSYNC2-…';
        button(box, 'Conectar', async () => {
            let added;
            try { added = await call('Accept', { Code: text.value }); }
            catch (error) {
                if (error.code !== 'CodeHttp') throw error;
                if (!agree('ese servidor', 'http://')) return;
                added = await call('Accept', { Code: text.value, Http: true });
            }
            await refresh('Has añadido ' + t(added, 'Name') + '.');
        }, 'ps-main');
        button(box, 'Cancelar', close);
    }

    function renew(box, close, name) {
        make(box, 'h3', 'Crear otro código para ' + name);
        make(box, 'p', 'El anterior deja de servir. Hasta que su administrador pegue el nuevo, los dos servidores no se sincronizan. Las cuentas vinculadas se conservan.', 'ps-soft');
        const mine = field(box, 'Dirección de este servidor', own(), 'La que usa el otro servidor para llegar hasta aquí.');
        button(box, 'Crear código', async () => {
            const http = agree('este servidor', mine.value);
            if (http === undefined) return;
            const made = await call('Renew', { Name: name, Own: mine.value, Http: http || undefined });
            await refresh();
            code(t(made, 'Code'), name);
        }, 'ps-main');
        button(box, 'Cancelar', close);
    }

    function move(box, close, item) {
        const name = t(item, 'Name');
        make(box, 'h3', 'Cambiar la dirección de ' + name);
        const url = field(box, 'Nueva dirección', t(item, 'Url'), 'Las cuentas vinculadas se conservan.');
        button(box, 'Guardar', async () => {
            const http = agree('ese servidor', url.value);
            if (http === undefined) return;
            await call('Move', { Name: name, Url: url.value, Http: http || undefined });
            await refresh('Dirección guardada.');
        }, 'ps-main');
        button(box, 'Cancelar', close);
    }

    function key(parent) {
        secret ??= btoa(String.fromCharCode(...crypto.getRandomValues(new Uint8Array(32))));
        const box = note(parent, 'wait', '');
        make(box, 'b', 'Falta una clave en este servidor');
        make(box, 'p', 'Sirve para guardar cifradas las sesiones de cada persona. Sin ella no se pueden conectar servicios ni servidores sin el plugin.');
        const steps = make(box, 'ol');
        const first = make(steps, 'li', 'Añade esta línea a las variables de entorno de Jellyfin. En Docker, en el apartado environment.');
        copyable(first, 'PERSONAL_SYNC_KEY=' + secret);
        make(steps, 'li', 'Reinicia Jellyfin y no la cambies. Si se pierde, cada persona tendrá que volver a conectar sus cuentas.');
    }

    function services() {
        const card = make(body, 'section', '', 'ps-card');
        make(card, 'h2', 'Servicios externos');
        make(card, 'p', 'Se configuran una vez. Después cada persona conecta su propia cuenta desde su perfil.', 'ps-soft');
        for (const [name, guide] of Object.entries(guides)) {
            const now = t(t(info, 'Services'), name);
            const box = make(card, 'details');
            box.open = open.has(name);
            box.addEventListener('toggle', () => box.open ? open.add(name) : open.delete(name));
            const title = make(box, 'summary');
            make(title, 'b', name);
            const works = t(now, 'Ready') && t(info, 'Key');
            // Saying who one is on Trakt needs no key.
            const only = name === 'Trakt' && !works && t(now, 'Ready') && (t(info, 'Peers') || []).some(p => t(p, 'Match'));
            const pill = make(title, 'span', works ? 'Configurado' : only ? 'Solo para vincular cuentas' : t(now, 'Ready') ? 'Falta la clave' : 'Sin configurar', 'ps-pill');
            if (t(now, 'Ready')) pill.dataset.kind = works || only ? 'good' : 'wait';
            if (!t(info, 'Key')) {
                key(box);
                if (name === 'Trakt') make(box, 'p', 'Para vincular cuentas por Trakt no hace falta esa clave, solo el Client ID. Pueden usar el mismo los dos servidores.', 'ps-soft');
            }
            const steps = make(box, 'ol');
            link(make(steps, 'li'), guide.where, guide.page);
            copyable(make(steps, 'li', 'Donde pida la dirección de retorno (Redirect URI), pega esta:'), t(now, 'Callback'));
            make(steps, 'li', 'Copia aquí lo que te da el servicio y guarda.');
            if (guide.extra) make(box, 'p', guide.extra, 'ps-soft');
            const id = field(box, guide.id, t(now, 'Id') || '', t(now, 'Id') ? 'Si lo cambias, cada persona tendrá que volver a conectar su cuenta.' : '');
            const hidden = guide.secret && field(box, guide.secret, '', t(now, 'Secret') ? 'Hay uno guardado. Escribe aquí solo si quieres cambiarlo.' : '', 'password');
            button(box, 'Guardar', async () => {
                if (!id.value.trim()) throw Error('Escribe el identificador que te ha dado ' + name + '.');
                await call('Service', { Service: name, Id: id.value, Secret: hidden?.value });
                open.delete(name);
                await refresh(!t(info, 'Key') ? name + ' está guardado, pero falta la clave del servidor.' : name + ' está configurado. Cada persona conecta su cuenta desde su perfil, en Personal Sync & AI → Servicios externos.');
            }, 'ps-main');
            if (t(now, 'Id')) button(box, 'Quitar', async () => {
                if (!confirm('¿Quitar ' + name + '?\nDejará de recibir lo que vea cada persona. Lo que ya se ha enviado se conserva.')) return;
                await call('Service', { Service: name });
                await refresh('Has quitado ' + name + '.');
            });
        }
    }

    function identity() {
        const card = make(body, 'section', '', 'ps-card');
        make(card, 'h2', 'Este servidor');
        const name = field(card, 'Nombre', t(info, 'Name'), 'El que verán los servidores que conectes a partir de ahora. Los que ya están siguen conectados.');
        button(card, 'Guardar nombre', async () => {
            await call('Rename', { Name: name.value });
            await refresh('Nombre guardado.');
        });
    }

    view.addEventListener('viewshow', async () => {
        open = new Set();
        body.replaceChildren();
        make(body, 'p', 'Cargando…', 'ps-soft');
        try { await refresh(); }
        catch (error) {
            body.replaceChildren();
            note(body, 'bad', error instanceof TypeError ? 'No hay conexión con Jellyfin.' : error.message);
            button(body, 'Reintentar', () => refresh(), 'ps-main');
        }
    });
}
