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
        AllRatings: 'Lista completa de mis valoraciones, incluso de títulos que figuran como no vistos',
        WriteRatings: 'Proponer notas, votos o quitar valoraciones',
        WriteFavorites: 'Proponer añadir o quitar favoritos',
        WritePlayed: 'Proponer marcar películas y episodios como vistos o no vistos'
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
          .personal-ai button[type=submit],.personal-ai .ai-approve{background:#006c98;color:white}
          .personal-ai .ai-imports{margin-bottom:1.2em;overflow-wrap:anywhere}
          .personal-ai .ai-imports article{padding:.8em 0;border-bottom:1px solid #8886}
          .personal-ai .ai-imports small{display:block;opacity:.85}
          .personal-ai .ai-preview{margin:.65em 0;max-height:22em;overflow:auto}
          .personal-ai .ai-preview div{padding:.45em 0}
          .personal-ai .ai-proposals{border:1px solid #8886;border-radius:.5em;padding:.6em .8em;margin-top:.7em}
          .personal-ai .sync-panel{margin-bottom:1.2em;border-bottom:1px solid #8886;padding-bottom:.8em;overflow-wrap:anywhere}
          .personal-ai .sync-panel select{display:block;width:100%;margin:.3em 0;padding:.6em;font:inherit;border:1px solid #888;border-radius:.35em;color:inherit;background:#26282b}
          .personal-ai .sync-panel small{display:block;opacity:.85}
          .personal-ai .sync-panel article{margin:.75em 0;padding:.6em;border-left:3px solid #00a4dc}
          .personal-ai button:disabled{opacity:.55;cursor:default}
          .personal-ai .ai-saved,.personal-ai .ai-key{border-top:1px solid rgba(127,127,127,.5);margin-top:1em;padding-top:1em;overflow-wrap:anywhere}
          .personal-ai .ai-saved small{display:block;opacity:.8}
          .personal-ai [role=alert]:not(:empty){padding:.55em 0;font-weight:600}
        </style>
        <summary>Jellyfin Personal Sync &amp; AI</summary>
        <div class="ai-card">
          <div class="sync-panel" hidden></div>
          <p class="ai-note">Cada clave permite consultar solo lo que marques. Si autorizas propuestas, tendrás que revisar y confirmar los cambios aquí. Ninguna clave permite reproducir contenido.</p>
          <div class="ai-imports">
            <strong>Importaciones e historial</strong>
            <button type="button" class="ai-reload">Actualizar</button>
            <small>Las propuestas caducan a los 7 días. Se guardan los últimos 30 lotes revisados.</small>
            <div class="ai-feedback" role="status" aria-live="polite"></div>
            <div class="ai-batches"></div>
          </div>
          <form>
            <label>Nombre del agente<input type="text" name="agent" maxlength="60" required autocomplete="off" placeholder="Ej. Sumomo"></label>
            <div class="ai-choices"></div>
            <div class="ai-proposals">
              <strong>Propuestas de cambios · Opcional</strong>
              <small>Requieren catálogo. El agente no puede confirmar ni deshacer cambios.</small>
            </div>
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
            get(key.startsWith('Write') ? '.ai-proposals' : '.ai-choices').append(label);
        }

        async function request(method, suffix = '', body, section = 'Keys') {
            if (normalized(client.getCurrentUserId()) !== id || root.origin !== location.origin ||
                new URL(client.getUrl('AI/Keys'), location.href).href !== new URL('Keys', root).href)
                throw Error('Abre el perfil en la web del propio servidor Jellyfin.');
            const response = await fetch(new URL(section + suffix, root), {
                method, cache: 'no-store', redirect: 'error',
                headers: {
                    Authorization: 'MediaBrowser Token="' + client.accessToken() + '"',
                    'Content-Type': 'application/json'
                },
                body: body && JSON.stringify(body)
            });
            if (!response.ok && section === 'Sync') throw Error(response.status === 409
                ? 'Código caducado o ya utilizado, servidor desconectado o datos modificados. Actualiza la vista previa con una invitación nueva.'
                : 'No se pudo acceder a la sincronización. Comprueba los permisos y la conexión.');
            if (!response.ok) throw Error(response.status === 403 ?
                'Tu cuenta no admite claves de agente. Comprueba los permisos de dispositivos y acceso.' :
                response.status === 409 ? 'El lote, la biblioteca o tus datos han cambiado. Actualiza la lista y revisa los cambios.' :
                response.status === 400 ? 'Revisa el nombre, los permisos y el límite de diez claves.' :
                'No se pudo completar la operación. Comprueba la sesión y vuelve a intentarlo.');
            return response.status === 204 ? null : response.json();
        }
        const report = error => { status.textContent = error.message; };
        const imports = (method, suffix = '') => request(method, suffix, null, 'Imports');
        const feedback = get('.ai-feedback');
        const states = { Pending: 'Pendiente', Applied: 'Aplicado', Undone: 'Deshecho',
            Applying: 'Aplicación interrumpida', Undoing: 'Deshacer interrumpido' };
        function line(parent, tag, value) {
            const el = document.createElement(tag);
            el.textContent = value;
            parent.append(el);
            return el;
        }
        function button(parent, text, run, errors = feedback) {
            const el = line(parent, 'button', text);
            el.type = 'button';
            el.onclick = async () => {
                el.disabled = true;
                status.textContent = '';
                errors.textContent = '';
                try { await run(); } catch (error) { errors.textContent = error.message; }
                finally { el.disabled = false; }
            };
            return el;
        }
        const syncPanel = get('.sync-panel');
        const syncPost = (action, data) => request('POST', '/' + action, data, 'Sync');
        async function refreshSync() {
            const info = await request('GET', '', null, 'Sync');
            syncPanel.replaceChildren();
            syncPanel.hidden = !t(info, 'Enabled') || !node.open;
            if (syncPanel.hidden) return;
            line(syncPanel, 'strong', 'Sincronización entre cuentas · ' + t(info, 'Name'));
            line(syncPanel, 'small', 'Solo para tus cuentas. Los servidores vinculados pueden reenviar tu progreso, incluso si no tienen el título. No compartas códigos ni uses claves de IA.');
            const errors = line(syncPanel, 'div', '');
            errors.setAttribute('role', 'status');
            const control = (parent, label, run) => button(parent, label, run, errors);
            const links = t(info, 'Links');
            const offline = t(info, 'Offline');
            if (offline.length) line(syncPanel, 'p', 'Sin conexión · ' + offline.join(', '));
            if (links.length) {
                const last = t(info, 'LastSync');
                line(syncPanel, 'small', (last ? 'Última comprobación · ' + new Date(last).toLocaleString() : 'Pendiente de sincronizar')
                    + ' · Sin coincidencia local: ' + t(info, 'Pending'));
                for (const link of links) {
                    const row = line(syncPanel, 'article', t(link, 'Peer') + ' ');
                    control(row, 'Desvincular', async () => {
                        if (!confirm('¿Interrumpir el intercambio por este enlace? Se conservará lo ya aplicado.')) return;
                        await syncPost('Unlink', { Id: t(link, 'Id') });
                        await refreshSync();
                    });
                }
                control(syncPanel, 'Sincronizar ahora', async () => { await syncPost('Now', {}); await refreshSync(); });
            }
            control(syncPanel, 'Actualizar conexiones', refreshSync);
            for (const conflict of t(info, 'Conflicts')) {
                const row = line(syncPanel, 'article', 'Revisar · ' + t(conflict, 'Title'));
                for (const option of t(conflict, 'Options')) {
                    const secs = Math.floor(t(option, 'Position') / 10000000);
                    const at = Math.floor(secs / 60) + ' min ' + (secs % 60) + ' s';
                    const label = (t(option, 'Played') ? 'Visto' : at) + ' · ' + new Date(t(option, 'At')).toLocaleString();
                    control(row, label, async () => {
                        if (!confirm('¿Usar esta posición en tus cuentas vinculadas?')) return;
                        await syncPost('Resolve', { Item: t(conflict, 'Item'), Choice: t(option, 'Id'), Version: t(conflict, 'Version') });
                        await refreshSync();
                    });
                }
            }
            const available = t(info, 'Peers').filter(peer => !links.some(l => t(l, 'Peer') === peer));
            if (!available.length) return;
            const peer = line(line(syncPanel, 'label', 'Otro servidor'), 'select', '');
            for (const name of available) line(peer, 'option', name).value = name;
            const mode = line(line(syncPanel, 'label', 'Alcance · elige la misma opción en ambos servidores'), 'select', '');
            line(mode, 'option', 'Solo desde ahora').value = 'Future';
            line(mode, 'option', 'Combinar el historial existente').value = 'Merge';
            const hint = line(syncPanel, 'small', 'Crea el código aquí y úsalo en tu perfil del otro servidor. Si ya tienes un código, pégalo abajo.');
            const code = line(line(syncPanel, 'label', 'Código de un solo uso'), 'input', '');
            code.type = 'text';
            code.className = 'sync-code';
            code.autocomplete = 'off';
            code.maxLength = 43;
            const preview = document.createElement('article');
            preview.hidden = true;
            control(syncPanel, 'Crear invitación', async () => {
                const scope = mode.value === 'Merge' ? 'comparar tu historial y el de tus cuentas vinculadas' : 'compartir solo cambios futuros';
                if (!confirm('¿Autorizar a ' + peer.value + ' a ' + scope + ' al canjear el código?')) return;
                const result = await syncPost('Invite', { Peer: peer.value, Mode: mode.value });
                code.value = t(result, 'Code');
                code.select();
                hint.textContent = 'Copia este código en tu otra cuenta. Caduca en 10 minutos.';
            });
            control(syncPanel, 'Vista previa', async () => {
                const scope = mode.value === 'Merge' ? 'comparar el historial de las redes de ambas cuentas' : 'vincular solo desde ahora';
                if (!confirm('¿Autorizar a ' + peer.value + ' a ' + scope + '?')) return;
                const plan = await syncPost('Preview', { Peer: peer.value, Mode: mode.value, Code: code.value.trim() });
                code.value = '';
                preview.hidden = false;
                preview.replaceChildren();
                line(preview, 'strong', t(plan, 'Mode') === 'Merge' ? 'Combinar historial' : 'Solo desde ahora');
                for (const result of t(plan, 'Counts')) {
                    line(preview, 'div', t(result, 'Server') + ' · ' + t(result, 'Changes') + ' cambios · ' +
                        t(result, 'Missing') + ' sin copia · ' + t(result, 'Conflicts') + ' conflictos · ' +
                        t(result, 'Ambiguous') + ' dudosos');
                }
                control(preview, 'Confirmar y vincular', async () => {
                    if (!confirm('¿Vincular las cuentas y compartir el progreso con toda la red indicada?')) return;
                    await syncPost('Confirm', { Id: t(plan, 'Id') });
                    await refreshSync();
                }).className = 'ai-approve';
                control(preview, 'Cancelar', async () => {
                    await syncPost('Unlink', { Id: t(plan, 'Id') });
                    await refreshSync();
                });
            });
            syncPanel.append(preview);
        }
        function describe(row) {
            const before = t(row, 'Before'), after = t(row, 'After');
            const changes = [];
            const diff = (key, name, format) => {
                const a = t(before, key), b = t(after, key);
                if (a !== b) changes.push(name + ' ' + format(a) + ' → ' + format(b));
            };
            diff('Rating', 'Nota', v => v ?? 'sin nota');
            diff('Favorite', 'Favorito', v => v ? 'sí' : 'no');
            diff('Played', 'Visto', v => v ? 'sí' : 'no');
            diff('PlayCount', 'Reproducciones', v => v);
            diff('Position', 'Posición', v => Math.floor(v / 10000000) + ' s');
            diff('LastPlayed', 'Última reproducción', v => v ? new Date(v).toLocaleString() : 'sin fecha');
            return changes.join(' · ') || 'Sin cambios';
        }
        async function refreshImports() {
            const batches = await imports('GET');
            const area = get('.ai-batches');
            area.replaceChildren();
            if (!batches.length) line(area, 'small', 'Sin importaciones.');
            for (const batch of batches) {
                const path = '/' + t(batch, 'Id');
                const state = t(batch, 'Status'), pending = state === 'Pending';
                const interrupted = state === 'Applying' || state === 'Undoing';
                const card = document.createElement('article');
                area.append(card);
                line(card, 'strong', states[state] + ' · ' + t(batch, 'Agent'));
                line(card, 'small', [t(batch, 'Source'), new Date(t(batch, 'Reviewed') || t(batch, 'Created')).toLocaleString(),
                    t(batch, 'Changes') + ' cambios', t(batch, 'Skipped') + ' omitidos'].filter(Boolean).join(' · '));
                const details = document.createElement('div');
                button(card, pending ? 'Revisar' : 'Ver cambios', async () => {
                    if (details.childElementCount) { details.replaceChildren(); return; }
                    const preview = await imports('GET', path);
                    if (t(preview, 'Status') !== state) return refreshImports();
                    const rows = line(details, 'div', '');
                    rows.className = 'ai-preview';
                    for (const row of t(preview, 'Rows')) {
                        const item = line(rows, 'div', t(row, 'Title'));
                        line(item, 'small', describe(row));
                    }
                    if (state === 'Undone') return;
                    const label = pending ? 'Confirmar cambios' : 'Deshacer cambios';
                    if (interrupted) line(details, 'small', 'Se restaurarán los cambios que llegaron a aplicarse.');
                    button(details, label, async () => {
                        if (!confirm('¿' + label + ' de ' + t(batch, 'Agent') + ' en tu cuenta?')) return;
                        await imports('POST', path + (pending ? '/Confirm' : '/Undo'));
                        await refreshImports();
                        feedback.textContent = pending ? 'Importación aplicada.' : 'Cambios deshechos.';
                    }).className = 'ai-approve';
                });
                if (!interrupted) button(card, pending ? 'Rechazar' : 'Borrar registro', async () => {
                    if (!confirm(pending ? '¿Descartar esta propuesta?' : '¿Borrar el registro? Ya no podrás deshacerlo.')) return;
                    await imports('DELETE', path);
                    await refreshImports();
                });
                card.append(details);
            }
        }
        get('.ai-reload').onclick = () => refreshImports().catch(report);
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
            await refreshImports();
            await refreshSync();
        }
        node.ontoggle = () => {
            clear();
            syncPanel.replaceChildren();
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
            if (!permissions.Library && (permissions.WriteRatings || permissions.WriteFavorites || permissions.WritePlayed)) {
                status.textContent = 'Para que el agente identifique los títulos de una propuesta, marca también Catálogo.';
                return;
            }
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
