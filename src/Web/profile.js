(() => {
    'use strict';
    if (window.personalAIProfile) return;
    window.personalAIProfile = true;

    const root = new URL('./', document.currentScript.src);
    const labels = {
        History: 'Historial, recuento y fecha de última reproducción',
        Favorites: 'Favoritos',
        Progress: 'Contenido en curso y porcentaje visto. Con historial, también última reproducción, avance de series y siguiente episodio',
        Library: 'Catálogo, fechas de incorporación y novedades de mis bibliotecas',
        Stats: 'Totales vistos. Con historial, también los 10 títulos más reproducidos',
        Ratings: 'Notas y «me gusta» solo en el historial, favoritos o contenido en curso que autorice',
        AllRatings: 'Lista completa de mis valoraciones, incluso de títulos que figuran como no vistos'
    };
    const t = (obj, key) => obj[key] ?? obj[key[0].toLowerCase() + key.slice(1)];
    const normalized = value => String(value || '').replaceAll('-', '').toLowerCase();
    let active;

    function attach() {
        const page = document.querySelector('#userProfilePage:not(.hide)');
        const profile = page?.querySelector('.readOnlyContent');
        const client = window.ApiClient;
        const id = normalized(client?.getCurrentUserId?.());
        const target = normalized(new URLSearchParams(location.hash.split('?')[1] || location.search).get('userId'));
        if (active && (active.profile !== profile || active.id !== id || !active.node.isConnected ||
            (target && target !== id))) {
            active.node.remove();
            active = undefined;
        }
        if (!profile || !id || active || (target && target !== id)) return;
        const node = document.createElement('details');
        node.className = 'personal-ai';
        node.innerHTML = `
        <style>
          .personal-ai{margin:1.6em 0;max-width:42em;line-height:1.5;color:inherit}
          .personal-ai summary{font-size:1.3em;font-weight:600;cursor:pointer;padding:.6em 0}
          .personal-ai .ai-card{padding:1.1em;background:rgba(127,127,127,.1);border:1px solid rgba(127,127,127,.3);border-radius:.7em}
          .personal-ai .ai-note{opacity:.83;font-size:.92em;margin:0 0 1em}
          .personal-ai label{display:block;padding:.28em 0;cursor:pointer}
          .personal-ai input[type=checkbox]{width:1.15em;height:1.15em;vertical-align:middle;accent-color:#00a4dc;margin-right:.65em}
          .personal-ai input[type=text],.personal-ai textarea{display:block;box-sizing:border-box;width:100%;margin:.35em 0 .85em;padding:.7em;border:1px solid #888;border-radius:.35em;color:inherit;background:rgba(127,127,127,.1);font:inherit}
          .personal-ai textarea{font: .9em/1.6 monospace;resize:vertical;min-height:6em}
          .personal-ai button{font:inherit;color:inherit;border:0;border-radius:.35em;background:rgba(127,127,127,.25);padding:.55em 1em;cursor:pointer;margin:.65em .5em .2em 0}
          .personal-ai button:focus-visible,.personal-ai button:hover{outline:2px solid #00a4dc}
          .personal-ai button[type=submit]{background:#006c98;color:white}
          .personal-ai button:disabled{opacity:.55;cursor:default}
          .personal-ai .ai-saved,.personal-ai .ai-key{border-top:1px solid rgba(127,127,127,.5);margin-top:1em;padding-top:1em;overflow-wrap:anywhere}
          .personal-ai .ai-saved small{display:block;opacity:.8}
          .personal-ai [role=alert]:not(:empty){padding:.55em 0;font-weight:600}
        </style>
        <summary>Integraciones de IA</summary>
        <div class="ai-card">
          <p class="ai-note">Cada clave permite a un agente consultar solo lo que marques. No permite reproducir ni modificar contenido. Comparte la clave únicamente con servicios de confianza.</p>
          <form>
            <label>Nombre del agente<input type="text" name="agent" maxlength="60" required autocomplete="off" placeholder="Ej. Sumomo"></label>
            <div class="ai-choices"></div>
            <button type="submit">Crear clave</button>
          </form>
          <div class="ai-key" hidden>
            <strong>Guarda la clave ahora. Solo se muestra una vez.</strong>
            <textarea aria-label="URL y cabecera para el agente" readonly spellcheck="false"></textarea>
            <button type="button" class="ai-copy">Copiar conexión</button>
            <button type="button" class="ai-done">Ocultar clave</button>
          </div>
          <div role="alert"></div>
          <div class="ai-saved"></div>
        </div>`;
        active = { profile, node, id };
        profile.after(node);
        const get = selector => node.querySelector(selector);
        const form = get('form');
        const status = get('[role=alert]');
        const secret = get('textarea');
        const box = get('.ai-key');
        const list = get('.ai-saved');
        const clear = () => {
            secret.value = '';
            box.hidden = true;
            get('.ai-copy').textContent = 'Copiar conexión';
        };
        for (const [key, text] of Object.entries(labels)) {
            const label = document.createElement('label');
            const input = document.createElement('input');
            input.type = 'checkbox';
            input.name = key;
            label.append(input, text);
            get('.ai-choices').append(label);
        }

        async function request(method, suffix = '', body) {
            if (normalized(client.getCurrentUserId()) !== id || root.origin !== location.origin ||
                new URL(client.getUrl('AI/Keys'), location.href).href !== new URL('Keys', root).href)
                throw Error('Abre el perfil en la web del propio servidor Jellyfin.');
            const response = await fetch(new URL('Keys' + suffix, root), {
                method, cache: 'no-store', redirect: 'error',
                headers: {
                    Authorization: 'MediaBrowser Token="' + client.accessToken() + '"',
                    'Content-Type': 'application/json'
                },
                body: body && JSON.stringify(body)
            });
            if (!response.ok) throw Error(response.status === 403 ?
                'Tu cuenta no admite claves de agente. Comprueba los permisos de dispositivos y acceso.' :
                response.status === 400 ? 'Revisa el nombre, los permisos y el límite de diez claves.' :
                'No se pudo completar la operación. Comprueba la sesión y vuelve a intentarlo.');
            return response.status === 204 ? null : response.json();
        }
        const report = error => { status.textContent = error.message; };
        async function refresh() {
            const entries = await request('GET');
            list.replaceChildren();
            const heading = document.createElement('strong');
            heading.textContent = entries.length ? 'Claves activas (' + entries.length + '/10)' : 'Sin claves activas';
            list.append(heading);
            for (const entry of entries) {
                const row = document.createElement('div');
                row.className = 'ai-saved';
                const name = document.createElement('strong');
                name.textContent = t(entry, 'Name');
                const info = document.createElement('small');
                info.textContent = new Date(t(entry, 'Created')).toLocaleDateString() + ' · ' +
                    Object.keys(labels).filter(k => t(t(entry, 'Permissions'), k)).map(k => labels[k]).join(', ');
                const revoke = document.createElement('button');
                revoke.type = 'button';
                revoke.textContent = 'Revocar';
                revoke.onclick = async () => {
                    if (!confirm('¿Revocar el acceso de ' + name.textContent + '?')) return;
                    try {
                        await request('DELETE', '/' + t(entry, 'Id'));
                        clear();
                        status.textContent = 'Clave revocada.';
                        await refresh();
                    } catch (error) { report(error); }
                };
                row.append(name, info, revoke);
                list.append(row);
            }
        }
        node.ontoggle = () => {
            clear();
            status.textContent = '';
            if (node.open) refresh().catch(report);
        };
        get('.ai-done').onclick = clear;
        get('.ai-copy').onclick = async event => {
            const button = event.currentTarget;
            try {
                await navigator.clipboard.writeText(secret.value);
                button.textContent = 'Copiado';
            } catch {
                secret.select();
                status.textContent = 'Copia el texto seleccionado manualmente.';
            }
        };
        form.onsubmit = async event => {
            event.preventDefault();
            status.textContent = '';
            const permissions = Object.fromEntries(Object.keys(labels).map(k => [k, form.elements[k].checked]));
            if (permissions.Ratings && !permissions.History && !permissions.Favorites && !permissions.Progress) {
                status.textContent = 'Para compartir valoraciones selecciona también historial, favoritos o contenido en curso.';
                return;
            }
            if (!Object.values(permissions).some(Boolean)) {
                status.textContent = 'Selecciona al menos un permiso.';
                return;
            }
            const submit = get('button[type=submit]');
            submit.disabled = true;
            try {
                const issued = await request('POST', '', { Name: form.elements.agent.value.trim(), Permissions: permissions });
                form.reset();
                clear();
                if (node.open && node.isConnected && normalized(client.getCurrentUserId()) === id) {
                    secret.value = 'GET ' + new URL('Context', root).href + '\nX-AI-Key: ' + t(issued, 'Key');
                    box.hidden = false;
                    secret.focus();
                    secret.select();
                    if (root.protocol !== 'https:') status.textContent = 'Para un agente externo, usa la URL HTTPS pública de Jellyfin. Nunca envíes la clave por HTTP a través de Internet.';
                }
                await refresh();
            } catch (error) { report(error); }
            finally { submit.disabled = false; }
        };
    }

    let scheduled = false;
    function schedule() {
        if (scheduled) return;
        scheduled = true;
        requestAnimationFrame(() => { scheduled = false; attach(); });
    }
    new MutationObserver(schedule).observe(document.documentElement, { childList: true, subtree: true });
    window.addEventListener('hashchange', schedule);
    document.addEventListener('pageshow', schedule);
    window.addEventListener('pagehide', () => { active?.node.remove(); active = undefined; });
    schedule();
})();
