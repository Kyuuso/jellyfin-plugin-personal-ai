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
        Availability: 'Consultar por identificador dónde hay copias, calidades y episodios en este Jellyfin y los vínculos autorizados',
        Wrapped: 'Ver y descargar los vídeos de mi Wrapped. Muestran también mi puesto en la clasificación, las horas de los demás sin nombres y la hora más tardía',
        Stats: 'Totales vistos. Con historial, también los 10 títulos más reproducidos',
        Ratings: 'Notas y «me gusta» solo en el historial, favoritos o contenido en curso que autorice',
        AllRatings: 'Lista completa de mis valoraciones, incluso de títulos que figuran como no vistos',
        WriteRatings: 'Proponer notas, votos o quitar valoraciones',
        WriteFavorites: 'Proponer añadir o quitar favoritos',
        WritePlayed: 'Proponer marcar películas y episodios como vistos o no vistos',
        WriteDirectly: 'Aplicar esos cambios directamente, sin esperar a que yo los confirme',
        ProposeRequests: 'Proponer peticiones para que yo las revise',
        SendRequests: 'Enviar peticiones directamente a Seerr en mi nombre',
        TrackRequests: 'Consultar el estado de las peticiones hechas desde aquí, también las de otros agentes'
    };
    const t = (obj, key) => obj[key] ?? obj[key[0].toLowerCase() + key.slice(1)];
    const normalized = value => String(value || '').replaceAll('-', '').toLowerCase();
    // Keep private diary text in the browser. Only send the selected movie fields.
    function filePage(text, watched, page) {
        let fields = [], value = '', quoted = false, header, seen = 0, skipped = 0;
        const items = [];
        text = text.replace(/^\uFEFF/, '') + '\n';
        for (let i = 0; i < text.length; i++) {
            const ch = text[i];
            if (ch === '"') {
                if (quoted && text[i + 1] === '"') { value += '"'; i++; }
                else quoted = !quoted;
            } else if (!quoted && (ch === ',' || ch === '\n' || ch === '\r')) {
                fields.push(value.trim()); value = '';
                if (ch === ',') continue;
                if (ch === '\r' && text[i + 1] === '\n') i++;
                const row = fields; fields = [];
                if (!row.some(Boolean)) continue;
                if (!header) {
                    header = row.map(col => col.toLowerCase());
                    if (!header.some(h => ['title','name','tmdbid','imdbid'].includes(h)) ||
                        (!watched && !header.some(h => h === 'rating' || h === 'rating10')))
                        throw Error('Comprueba el archivo y la opción elegida. Usa ratings.csv para notas y watched.csv para vistos.');
                    continue;
                }
                if (++seen <= (page - 1) * 200) continue;
                if (seen > page * 200) return { items, skipped, more: true };
                const col = name => row[header.indexOf(name)] || '';
                const title = (col('name') || col('title')).replace(/[\s\x00-\x1f\x7f-\x9f]+/g, ' ').trim(), year = Number(col('year'));
                const tmdb = col('tmdbid'), imdb = col('imdbid');
                const rating = Number(col('rating10') || Number(col('rating')) * 2);
                if (row.length !== header.length || (!watched && (!Number.isInteger(rating) || rating < 1 || rating > 10))) {
                    skipped++; continue;
                }
                const item = watched ? {} : { Rating: rating };
                if (/^[1-9]\d{0,14}$/.test(tmdb)) item.ProviderIds = { Tmdb: tmdb };
                else if (/^tt(?!0+$)\d{7,14}$/.test(imdb)) item.ProviderIds = { Imdb: imdb };
                else if (!tmdb && !imdb && title && title.length <= 300 && Number.isInteger(year) && year >= 1870 && year <= 2200) {
                    item.Title = title; item.Year = year;
                } else { skipped++; continue; }
                items.push(item);
            } else value += ch;
        }
        if (quoted) throw Error('El CSV contiene una comilla sin cerrar.');
        return { items, skipped, more: false };
    }

    function csvCell(value) {
        let s = String(value ?? '').replace(/[\r\n]/g,' ');
        if (/^\s*[=+\-@\t]/.test(s)) s = "'" + s;
        return '"' + s.replaceAll('"','""') + '"';
    }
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
          .personal-ai details summary{font-size:1em}
          .personal-ai a{color:#52c7fd}
          .personal-ai .ai-card{padding:.35em 1.1em;background:rgba(127,127,127,.1);border:1px solid rgba(127,127,127,.3);border-radius:.7em}
          .personal-ai .ai-card>details+details{border-top:1px solid #8885}
          .personal-ai .ai-card>details>summary{padding:.85em 0}
          .personal-ai .ai-card>details[open]{padding-bottom:1em}
          .personal-ai .ai-state{font-weight:400;font-size:.92em;opacity:.8}
          .personal-ai :is(.sync-service,.ai-history,.ai-services .ai-files)[open]{padding-left:1.15em}
          .personal-ai :is(.sync-service,.ai-history,.ai-services .ai-files)[open]>summary{margin-left:-1.15em}
          .personal-ai .ai-services .ai-files{border-top:1px solid #8885;margin-top:.6em}
          .personal-ai .ai-history article{padding:.5em 0}
          .personal-ai .ai-history button{font-size:.88em;padding:.3em .8em;margin:.4em .5em .2em 0}
          .personal-ai .ai-hidden{margin-top:.6em}
          .personal-ai .ai-history article strong{font-weight:500}
          .personal-ai .ai-note{opacity:.83;font-size:.92em;margin:0 0 1em}
          .personal-ai label{display:block;padding:.28em 0;cursor:pointer}
          .personal-ai input[type=checkbox]{width:1.15em;height:1.15em;vertical-align:middle;accent-color:#00a4dc;margin-right:.65em}
          .personal-ai input[type=text],.personal-ai textarea{display:block;box-sizing:border-box;width:100%;margin:.35em 0 .85em;padding:.7em;border:1px solid #888;border-radius:.35em;color:inherit;background:rgba(127,127,127,.1);font:inherit}
          .personal-ai textarea{font: .9em/1.6 monospace;resize:vertical;min-height:6em}
          .personal-ai button{font:inherit;color:inherit;border:0;border-radius:.35em;background:rgba(127,127,127,.25);padding:.55em 1em;cursor:pointer;margin:.65em .5em .2em 0}
          .personal-ai button:focus-visible,.personal-ai button:hover{outline:2px solid #00a4dc}
          .personal-ai button[type=submit],.personal-ai .ai-approve{background:#006c98;color:white}
          .personal-ai .ai-imports{overflow-wrap:anywhere}
          .personal-ai .ai-imports article{padding:.8em 0;border-bottom:1px solid #8886}
          .personal-ai .ai-imports small{display:block;opacity:.85}
          .personal-ai .ai-preview{margin:.65em 0;max-height:22em;overflow:auto}
          .personal-ai .ai-preview div{padding:.45em 0}
          .personal-ai .ai-proposals{border:1px solid #8886;border-radius:.5em;padding:.6em .8em;margin-top:.7em}
          .personal-ai :is(.sync-panel,.sync-services){overflow-wrap:anywhere}
          .personal-ai :is(.sync-panel,.sync-services) select{display:block;width:100%;margin:.3em 0;padding:.6em;font:inherit;border:1px solid #888;border-radius:.35em;color:inherit;background:#26282b}
          .personal-ai :is(.sync-panel,.sync-services) small{display:block;opacity:.85}
          .personal-ai :is(.sync-panel,.sync-services) article{margin:.75em 0;padding:.6em;border-left:3px solid #00a4dc}
          .personal-ai :is(.sync-panel,.sync-services) details{padding:.35em 0;border-bottom:1px solid #8885}
          .personal-ai :is(.sync-panel,.sync-services) select,.personal-ai :is(.sync-panel,.sync-services) input[type=password],.personal-ai :is(.sync-panel,.sync-services) input[type=text]{box-sizing:border-box;width:100%;max-width:100%}
          .personal-ai :is(.sync-panel,.sync-services) input[type=password],.personal-ai :is(.sync-panel,.sync-services) input[type=text],.personal-ai :is(.sync-panel,.sync-services) input[type=number]{background:#222;color:white;border:1px solid #888;border-radius:.35em;padding:.6em}
          .personal-ai :is(.sync-panel,.sync-services) fieldset{margin:.55em 0;padding:.55em .75em;min-width:0;border:1px solid #8886;border-radius:.4em}
          .personal-ai .sync-masks{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(14em,100%),1fr));gap:.5em}
          .personal-ai :is(.sync-panel,.sync-services) [role=status]{overflow-wrap:anywhere}
          .personal-ai .ai-files input,.personal-ai .ai-files select{max-width:100%;margin:.3em 0;font:inherit}
          .personal-ai .ai-files input[type=checkbox]{margin-right:.65em}
          .personal-ai .ai-year small{display:block;opacity:.85;margin-bottom:.6em}
          .personal-ai button:disabled{opacity:.55;cursor:default}
          .personal-ai .ai-saved{margin-bottom:1em;overflow-wrap:anywhere}
          .personal-ai .ai-saved .ai-saved,.personal-ai .ai-key{border-top:1px solid rgba(127,127,127,.5);margin:.7em 0 0;padding-top:.7em;overflow-wrap:anywhere}
          .personal-ai .ai-saved small{display:block;opacity:.8}
          .personal-ai [role=alert]:not(:empty){padding:.55em 0;font-weight:600}
        </style>
        <summary>Jellyfin Personal Sync &amp; AI</summary>
        <div class="ai-card">
          <details class="ai-services">
            <summary>Servicios externos<span class="ai-state"></span></summary>
            <div class="sync-services"></div>
            <details class="ai-files">
              <summary>Letterboxd · Importar o exportar CSV</summary>
              <p>Selecciona ratings.csv o watched.csv. Solo se envían a Jellyfin los títulos, años o identificadores y las notas elegidas. Cada página contiene hasta 200 filas.</p>
              <input class="letterboxd-file" type="file" accept=".csv,text/csv" aria-label="Archivo de Letterboxd">
              <label>Importar <select class="letterboxd-kind"><option value="ratings">Solo notas</option><option value="watched">Solo vistos</option></select></label>
              <label>Página <input class="letterboxd-page" type="number" value="1" min="1" max="10000"></label>
              <div class="letterboxd-import"></div>
              <hr>
              <label><input type="checkbox" class="letterboxd-ratings">Incluir mis notas al exportar películas vistas</label>
              <div class="letterboxd-export"></div>
              <div class="letterboxd-status" role="status"></div>
            </details>
          </details>
          <details class="ai-sync" hidden>
            <summary>Sincronización entre cuentas<span class="ai-state"></span></summary>
            <div class="sync-panel"></div>
          </details>
          <details class="ai-files ai-yearly">
            <summary>Wrapped · Tu resumen del año</summary>
            <div class="ai-year"></div>
            <div class="ai-year-status" role="status"></div>
          </details>
          <details class="ai-imports ai-requests" hidden>
            <summary>Peticiones de películas y series · Seerr<span class="ai-state"></span></summary>
            <small class="ai-quota-info" role="status"></small>
            <div class="ai-request-feedback" role="status" aria-live="polite"></div>
            <div class="ai-tickets"></div>
            <button type="button" class="ai-request-reload">Actualizar peticiones</button>
            <button type="button" class="ai-quota">Consultar cuota</button>
            <small>Las propuestas sin confirmar caducan a los 7 días. Lo ya enviado a Seerr no caduca. Si ya hay una copia o no podemos comprobar un servidor autorizado, incluso los envíos directos se quedan aquí para que decidas.</small>
          </details>
          <details class="ai-imports ai-incoming">
            <summary>Importaciones e historial<span class="ai-state"></span></summary>
            <div class="ai-feedback" role="status" aria-live="polite"></div>
            <div class="ai-batches"></div>
            <button type="button" class="ai-reload">Actualizar</button>
            <small>Las propuestas sin confirmar caducan a los 7 días. Se guardan los últimos 30 lotes revisados.</small>
          </details>
          <details class="ai-keys">
            <summary>Claves para agentes de IA<span class="ai-state"></span></summary>
            <p class="ai-note">Cada clave permite consultar solo lo que marques. Si autorizas propuestas, tendrás que revisar y confirmar los cambios aquí, salvo que permitas aplicarlos directamente. Ninguna clave permite reproducir contenido.</p>
            <div class="ai-saved"></div>
            <form>
              <label>Nombre del agente<input type="text" name="agent" maxlength="60" required autocomplete="off" placeholder="Ej. Sumomo"></label>
              <div class="ai-choices"></div>
              <div class="ai-proposals">
                <strong>Propuestas de cambios · Opcional</strong>
                <small>Requieren catálogo. Solo tú puedes deshacer los cambios, también los que se apliquen directamente.</small>
              </div>
              <div class="ai-proposals ai-request-options" hidden>
                <strong>Peticiones en Seerr · Opcional</strong>
                <small>Proponer y enviar permiten buscar en Seerr y consultar tu cuota de películas y temporadas. El envío directo puede consumir cuota e iniciar descargas sin pedirte confirmación.</small>
              </div>
              <button type="submit">Crear clave</button>
            </form>
            <div class="ai-key" hidden>
              <strong>Guarda la clave ahora. Solo se muestra una vez.</strong>
              <textarea aria-label="URL y cabecera para el agente" readonly spellcheck="false"></textarea>
              <button type="button" class="ai-copy">Copiar conexión</button>
              <button type="button" class="ai-done">Ocultar clave</button>
            </div>
          </details>
          <div role="alert"></div>
        </div>`;
        active = { profile, node, id };
        profile.after(node);
        const get = selector => node.querySelector(selector);
        const form = get('form');
        const status = get('[role=alert]');
        const secret = get('textarea');
        const box = get('.ai-key');
        const list = get('.ai-saved');
        // The key that is on the screen now, shown only once.
        let shown;
        const clear = () => {
            shown = undefined;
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
            get(key.endsWith('Requests') ? '.ai-request-options' : key.startsWith('Write') ? '.ai-proposals' : '.ai-choices').append(label);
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
            // A refused list means that the account cannot use the plugin now. Seerr has not been asked.
            if (!response.ok && section === 'Requests' && (suffix || response.status !== 403)) throw Error(response.status === 403 ?
                'Seerr ha denegado la petición o se revocó la clave. Comprueba los permisos y la cuota.' :
                'Comprueba la conexión, la cuenta vinculada en Seerr y el estado de la petición.');
            if (!response.ok && section === 'Sync/Services') throw Error(response.status === 429
                ? 'Límite alcanzado. Revisa las importaciones pendientes o inténtalo más tarde.'
                : response.status === 424 ? 'Trakt no ha admitido esta cuenta. Si has aceptado el permiso, pide al administrador que la invite en su aplicación de Trakt y solicita otro código.'
                : response.status === 404 ? 'Esa ficha no existe o tiene menos episodios. Comprueba el enlace y los números.'
                : response.status === 422 ? 'Esa es otra cuenta. Entra con la que ya está conectada o desconéctala antes.'
                : 'No se pudo completar la conexión. Comprueba los permisos, el código y la configuración del servicio.');
            if (section === 'Wrapped' && response.status === 413) throw Error('El proxy del servidor no admite un envío tan grande. ' +
                'El administrador puede subir su límite a 20 MB.');
            if (section === 'Wrapped' && response.status === 409 && suffix.endsWith('/Video')) throw Error('Ya se está preparando un vídeo. Espera a que termine.');
            if (!response.ok && section === 'Wrapped') throw Error('No se pudo completar la operación del Wrapped. Vuelve a intentarlo.');
            if (section === 'Letterboxd' && response.status === 429)
                throw Error('Hay demasiadas importaciones pendientes. Confirma o rechaza alguna antes de preparar más páginas.');
            if (section === 'Sync' && response.status === 429) throw Error('Espera tres segundos antes de volver a sincronizar.');
            if (section === 'Sync' && suffix === '/Review' && response.status === 409)
                throw Error('Comprueba que has reconocido la cuenta en el otro servidor. Si la invitación caducó o los datos cambiaron, cancela el vínculo pendiente y crea otra invitación.');
            if (section === 'Sync' && suffix === '/Resolve' && response.status === 409)
                throw Error('El conflicto ha cambiado o el título se está reproduciendo. Sincroniza y vuelve a elegir.');
            if (section === 'Sync' && suffix.startsWith('/Jellyfin/') && response.status === 409)
                throw Error('La conexión con el otro Jellyfin ha caducado, ha cambiado o no responde. Pulsa Actualizar conexiones y vuelve a intentarlo.');
            if (section === 'Sync' && suffix === '/Preview' && response.status === 409)
                throw Error('Código caducado o ya utilizado, alcance distinto del que se eligió al crearlo, o servidor desconectado. Comprueba el alcance y, si sigue fallando, crea otra invitación.');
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
        // Where the focus goes after pressing a button, since its list may be drawn again meanwhile.
        function place(el) {
            const area = el.closest('.sync-panel,.sync-services,.ai-batches,.ai-tickets,.ai-request-feedback,.ai-year') || (list.contains(el) ? list : null);
            const alike = () => [...(area?.querySelectorAll('button') || [])].filter(other => other.textContent === el.textContent);
            const before = alike();
            return () => {
                if (el.isConnected || !area) return el;
                const after = alike();
                // With another number of them, the one in its place can be about something else.
                let to = after.length === before.length ? after[before.indexOf(el)] : area;
                for (let up = to; up !== area; up = up.parentElement) if (up.tagName === 'DETAILS' && !up.open) to = up.querySelector('summary');
                if (to === area) area.tabIndex = -1;
                return to;
            };
        }
        // A button that is off loses the focus, and whoever uses the keyboard would not know where they are.
        const lost = () => !document.activeElement || document.activeElement === document.body;
        function ready(el, back = () => el) {
            el.disabled = false;
            if (lost()) back().focus({ preventScroll: true });
            // The whole panel can be hidden now.
            if (lost()) node.querySelector('summary').focus({ preventScroll: true });
        }
        // The answer of an older read of a list can arrive later, and it does not take the place of a newer one. One that
        // fails is not drawn, and then the older one is better than nothing.
        const turns = {}, drawn = {};
        function turn(name) {
            const mine = turns[name] = (turns[name] || 0) + 1;
            return () => mine > (drawn[name] || 0) && !!(drawn[name] = mine);
        }
        function button(parent, text, run, errors = feedback) {
            const el = line(parent, 'button', text);
            el.type = 'button';
            el.onclick = async () => {
                const back = place(el);
                el.disabled = true;
                status.textContent = '';
                errors.textContent = '';
                // What it wrote to may have been drawn again meanwhile, and nobody would see it there.
                try { await run(); } catch (error) { (errors.isConnected ? errors : status).textContent = error.message; }
                finally { ready(el, back); }
            };
            return el;
        }
        const syncPanel = get('.sync-panel'), servicesPanel = get('.sync-services');
        // What a folded section says of itself. It only unfolds by itself when something else is waiting for an answer.
        const asked = new Map();
        function summarize(section, text, waiting = 0) {
            section.querySelector('.ai-state').textContent = [waiting && waiting + ' por revisar', text].filter(Boolean).map(part => ' · ' + part).join('');
            if (waiting > (asked.get(section) || 0)) section.open = true;
            asked.set(section, waiting);
        }
        // What needs nothing else is kept apart, folded, and stays open when its list is drawn again.
        function past(area, count, open) {
            const folded = fold(area, 'Historial' + (count ? ' · ' + count : ''), 'ai-history');
            folded.open = open;
            return folded;
        }
        const yearly = get('.ai-year');
        const yearlyStatus = get('.ai-year-status');
        const wrapped = (method, suffix = '', body) => request(method, suffix, body, 'Wrapped');
        // Loaded only when it is opened, and once, however many years are asked for before it arrives.
        let arriving;
        const wrappedScript = () => window.PersonalAIWrapped ? Promise.resolve() : (arriving ||= new Promise((done, fail) => {
            const script = document.createElement('script');
            script.src = new URL('Wrapped/wrapped.js', root).href;
            script.onload = () => { arriving = undefined; done(); };
            script.onerror = () => { script.remove(); arriving = undefined; fail(Error('No se pudo cargar el Wrapped. Vuelve a intentarlo.')); };
            document.head.append(script);
        }));
        const inJellyfin = path => new URL('../' + path, root).href;
        const apps = 'en Moonfin y en las demás aplicaciones que muestren los canales de Jellyfin';
        // "opener" is off while this loads, so it has lost the focus, and gets it back when the Wrapped closes.
        async function openWrapped(opener, year, years, who) {
            const [data] = await Promise.all([wrapped('GET', who + '/' + year), wrappedScript()]);
            if (!node.isConnected || normalized(client.getCurrentUserId()) !== id) return;
            await window.PersonalAIWrapped.open(data, { first: year === Math.min(...years), token: () => client.accessToken(),
                url: inJellyfin, back: opener, link: who.startsWith('/Users/') ? null : {
                    ask: '¿Crear un enlace para compartir? Quien lo tenga podrá ver estas pantallas sin cuenta, con ' + (who ? 'su' : 'tu') +
                        ' nombre, los títulos y las horas vistas, y descargarlas en un vídeo con su música. No incluye la clasificación. ' +
                        'Caduca a los 30 días y puedes anularlo antes en tu perfil.',
                    create: async (pages, tracks) => {
                        const made = await wrapped('POST', who + '/' + year + '/Link', { Pages: pages, Tracks: tracks });
                        showLinks();
                        return { address: linkAddress(made), about: linkUntil(made) + (local ? ' Has abierto Jellyfin con una dirección de tu red, ' +
                            'así que solo funcionará en ella. Para compartirlo fuera, créalo desde la dirección pública.' : '') };
                    }
                }, video: who.startsWith('/Guests/') ? null : {
                    text: who ? 'Vídeo para sus apps' : 'Vídeo para mis apps',
                    ask: '¿Crear un vídeo con estas pantallas' + (who ? ' para ' + t(data,'Name') : '') + '? Aparecerá ' + apps + ', como una biblioteca más de ' +
                        (who ? 'su' : 'tu') + ' cuenta. Los otros usuarios no la verán' + (who ? ', y podrá quitarlo en su perfil.' : '.'),
                    create: async (pages, tracks) => {
                        await wrapped('POST', who + '/' + year + '/Video', { Pages: pages, Tracks: tracks });
                        if (who) showTheirs(); else showVideos();
                        return 'El servidor está montando el vídeo. Puede tardar unos minutos, y puedes cerrar esto. En tu perfil verás cuándo está listo.';
                    }
                } });
        }
        // The secret goes after the "#", so that no log has it.
        const linkAddress = link => new URL('Wrapped/Shared', root).href + '#' + t(link,'Token');
        const linkUntil = link => 'Caduca el ' + new Date(t(link,'Expires')).toLocaleDateString('es', { day: 'numeric', month: 'long', year: 'numeric' }) + '.';
        const local = /^(localhost|.*\.(local|lan|home|internal)|[^.:]+|127\..*|10\..*|192\.168\..*|172\.(1[6-9]|2\d|3[01])\..*|\[(::1|f[cd].*|fe80.*)\])$/i.test(root.hostname);
        // Drawn again on its own, when one is created or withdrawn.
        let linksArea;
        async function showLinks() {
            const fresh = turn('Links'), area = linksArea;
            const links = await wrapped('GET', '/Links').catch(() => null);
            if (!fresh()) return;
            area.replaceChildren();
            if (!links) return line(area, 'p', 'No se pudieron leer los enlaces compartidos. Vuelve a intentarlo más tarde.');
            if (links.length) line(line(area, 'p', ''), 'strong', 'Enlaces compartidos');
            for (const link of links) {
                const row = line(area, 'div', '');
                line(row, 'p', 'Wrapped de ' + t(link,'Year') + ' de ' + t(link,'Name') + (t(link,'Guest') ? ' (sin cuenta)' : '') + '. ' + linkUntil(link));
                button(row, 'Copiar enlace', async () => {
                    // Without HTTPS there is no clipboard.
                    if (await navigator.clipboard?.writeText(linkAddress(link)).then(() => true, () => false)) yearlyStatus.textContent = 'Enlace copiado.';
                    else window.prompt('Copia el enlace:', linkAddress(link));
                }, yearlyStatus);
                button(row, 'Anular enlace', async () => {
                    if (!confirm('¿Anular este enlace? Quien lo tenga ya no podrá abrirlo.')) return;
                    await wrapped('DELETE', '/Links/' + t(link,'Id'));
                    await showLinks();
                    yearlyStatus.textContent = 'Enlace anulado.';
                    refocus();
                }, yearlyStatus);
            }
        }
        // Drawn again until the server has made the last one.
        let videosArea, again;
        async function showVideos() {
            const fresh = turn('Videos'), area = videosArea;
            const info = await wrapped('GET', '/Videos').catch(() => null);
            if (!fresh()) return;
            const focused = area.contains(document.activeElement);
            area.replaceChildren();
            if (!info) return line(area, 'p', 'No se pudieron leer los vídeos. Vuelve a intentarlo más tarde.');
            const videos = t(info,'Videos'), name = '«' + t(info,'Channel') + '»';
            const working = videos.some(video => t(video,'State') === 'Working');
            if (videos.length) line(line(area, 'p', ''), 'strong', 'Vídeos para tus aplicaciones');
            for (const video of videos) {
                const year = t(video,'Year'), state = t(video,'State');
                const row = line(area, 'div', '');
                line(row, 'p', 'Wrapped de ' + year + '. ' + (state === 'Working' ? 'Preparando el vídeo…'
                    : state === 'Failed' ? 'No se pudo crear. Vuelve a intentarlo desde el Wrapped. Si se repite, el administrador puede mirar el registro de Jellyfin.'
                    : 'Listo.'));
                button(row, state === 'Working' ? 'Cancelar' : 'Quitar vídeo', async () => {
                    if (state === 'Ready' && !confirm('¿Quitar este vídeo de tus aplicaciones? Puedes volver a crearlo desde el Wrapped.')) return;
                    await wrapped('DELETE', '/Videos/' + year);
                    await showVideos();
                    yearlyStatus.textContent = state === 'Working' ? 'Vídeo cancelado.' : 'Vídeo quitado.';
                    refocus();
                }, yearlyStatus);
            }
            if (videos.some(video => t(video,'State') === 'Ready')) line(area, 'small', t(info,'Hidden')
                ? 'Tu cuenta no tiene acceso a los canales de Jellyfin. Pide al administrador que te dé acceso a ' + name + '.'
                : t(info,'Restart') ? 'Aparecerá en tus aplicaciones, dentro de ' + name + ', cuando se reinicie Jellyfin.'
                : 'Está en la pantalla de inicio de tus aplicaciones, dentro de ' + name + '. Si no aparece, vuelve a abrir la aplicación.');
            if (focused && lost()) area.querySelector('button')?.focus();
            clearTimeout(again);
            if (working) again = setTimeout(() => { if (area.isConnected) showVideos(); }, 4000);
        }
        // The ones of the others, for an administrator, who can make them but not withdraw them.
        const theirs = async () => (await wrapped('GET', '/Users/Videos')).filter(person => normalized(t(person,'Id')) !== id);
        const named = names => new Intl.ListFormat('es').format(names.length > 10 ? [...names.slice(0, 9), names.length - 9 + ' más'] : names);
        // "told" is what was said while the server makes them, and goes when they are ready.
        let theirsArea, later, told;
        async function showTheirs() {
            const fresh = turn('Theirs'), area = theirsArea;
            const people = await theirs().catch(() => null);
            if (!fresh()) return;
            area.replaceChildren();
            if (!people) return line(area, 'p', 'No se pudieron leer los vídeos de otras personas. Vuelve a intentarlo más tarde.');
            const videos = people.flatMap(person => t(person,'Videos').map(video => ({ person, year: t(video,'Year'), state: t(video,'State') })));
            const names = some => [...new Set(videos.filter(some).map(video => t(video.person,'Name')))].join(', ');
            if (videos.length) line(line(area, 'p', ''), 'strong', 'Vídeos de otras personas');
            for (const year of [...new Set(videos.map(video => video.year))].sort((a, b) => b - a)) {
                const said = [['Ready', 'Listos'], ['Working', 'Preparándose'], ['Failed', 'No se pudieron crear']]
                    .map(([state, text]) => [text, names(video => video.year === year && video.state === state)]).filter(([, who]) => who);
                line(area, 'p', 'Wrapped de ' + year + '. ' + said.map(([text, who]) => text + ': ' + who + '.').join(' '));
            }
            const shut = people.filter(person => t(person,'Hidden') && t(person,'Videos').some(video => t(video,'State') === 'Ready'));
            const waiting = names(video => video.state === 'Ready' && !t(video.person,'Hidden') && t(video.person,'Restart'));
            if (shut.length) {
                line(area, 'small', 'No pueden verlo, porque su cuenta no tiene acceso a los canales de Jellyfin: ' + shut.map(person => t(person,'Name')).join(', ') + '.');
                button(area, 'Dar acceso', () => admit(shut), yearlyStatus);
            }
            if (waiting) line(area, 'small', 'Lo verán cuando se reinicie Jellyfin: ' + waiting + '.');
            clearTimeout(later);
            if (videos.some(video => video.state === 'Working')) later = setTimeout(() => { if (area.isConnected) showTheirs(); }, 4000);
            else if (told && yearlyStatus.textContent === told) yearlyStatus.textContent = told = '';
        }
        // Each one to its own channel. The dashboard does not list them, because only their owner sees them.
        async function admit(people) {
            if (!confirm('¿Dar acceso a ' + named(people.map(person => t(person,'Name'))) + '? Cada persona verá solo su Wrapped. El resto de sus permisos no cambia.')) return;
            const failed = [];
            let reason;
            for (const person of people) {
                try { await wrapped('POST', '/Users/' + t(person,'Id') + '/Channel'); }
                catch (error) { failed.push(t(person,'Name')); reason = error.message; }
            }
            await showTheirs();
            yearlyStatus.textContent = failed.length ? 'No se pudo dar acceso a ' + named(failed) + '. ' + reason
                : 'Ya tienen acceso. Si no les aparece, tienen que volver a abrir la aplicación.';
        }
        // This browser draws the screens of each one, and the server makes the videos later, one by one.
        async function filmOthers(year) {
            const [people, have] = await Promise.all([wrapped('GET', '/Users'), theirs(), wrappedScript()]);
            const lacking = new Set(have.filter(person => !t(person,'Videos').some(video => t(video,'Year') === year && t(video,'State') !== 'Failed'))
                .map(person => t(person,'Id')));
            const chosen = people.filter(person => lacking.has(t(person,'Id')) && t(person,'Years')?.includes(year));
            if (!chosen.length) { yearlyStatus.textContent = 'No falta ningún vídeo de ' + year + '.'; return; }
            const names = chosen.map(person => t(person,'Name'));
            if (!confirm('¿Crear el vídeo del Wrapped de ' + year + ' para ' + named(names) + '? Aparecerá ' + apps + '. Cada persona verá solo el suyo, y podrá quitarlo en su perfil.')) return;
            const failed = [];
            let reason;
            for (const [i, person] of chosen.entries()) {
                yearlyStatus.textContent = 'Preparando las pantallas de ' + names[i] + ' (' + (i + 1) + ' de ' + chosen.length + '). No cierres el perfil…';
                const who = '/Users/' + t(person,'Id') + '/' + year;
                try {
                    const { pages, tracks } = await window.PersonalAIWrapped.film(await wrapped('GET', who),
                        { url: inJellyfin, first: year === Math.min(...t(person,'Years')) });
                    if (!node.isConnected) return;
                    await wrapped('POST', who + '/Video', { Pages: pages, Tracks: tracks });
                } catch (error) { failed.push(names[i]); reason = error.message; }
            }
            const sent = chosen.length - failed.length;
            yearlyStatus.textContent = [sent && 'El servidor está montando ' + (sent > 1 ? sent + ' vídeos, de uno en uno' : 'el vídeo') + '. Ya puedes cerrar el perfil.',
                failed.length && 'No se pudo con ' + named(failed) + '. ' + reason].filter(Boolean).join(' ');
            told = failed.length ? '' : yearlyStatus.textContent;
            await showTheirs();
        }
        // A year appears when it has ended.
        function yearButtons(parent, years, user) {
            if (!years) return line(parent, 'p', 'Su historial no se puede leer ahora. Vuelve a intentarlo más tarde.');
            const last = new Date().getFullYear() - 1;
            const old = years.filter(year => year < last).sort((a, b) => b - a);
            const view = (where, text, year) => {
                const opener = button(where, text, () => openWrapped(opener, year, years, user), yearlyStatus);
                return opener;
            };
            if (years.includes(last)) view(parent, user ? 'Ver el Wrapped de ' + last : 'Ver mi Wrapped de ' + last, last).className = 'ai-approve';
            else if (years.includes(last + 1)) line(parent, 'p', 'El Wrapped de ' + (last + 1) + ' se podrá ver cuando termine el año.');
            else if (!old.length) line(parent, 'p', 'Todavía no hay nada que enseñar.');
            if (!old.length) return;
            const more = fold(parent, 'Años anteriores', 'ai-files');
            for (const year of old) view(more, String(year), year);
        }
        // The block is drawn again after a change, and what had the focus is no longer there.
        const refocus = () => { if (lost()) yearly.querySelector('input')?.focus(); };
        async function refreshWrapped() {
            const fresh = turn('Wrapped');
            const info = await wrapped('GET');
            if (!fresh()) return;
            yearly.replaceChildren();
            const on = toggle(yearly, 'Apuntar lo que veo y escucho', t(info,'Enabled'));
            on.disabled = t(info,'RecoveryRequired');
            on.onchange = async () => {
                on.disabled = true;
                yearlyStatus.textContent = '';
                let saved = true;
                try { await wrapped('POST', '', { Enabled: on.checked }); }
                catch (error) { saved = false; yearlyStatus.textContent = error.message; }
                await refreshWrapped().catch(error => { yearlyStatus.textContent = error.message; });
                // Still here when the block could not be drawn again. It shows what was saved, and can be tried again.
                if (on.isConnected) { on.disabled = false; if (!saved) on.checked = !on.checked; }
                refocus();
            };
            line(yearly, 'small', 'Mientras esté marcado, el administrador del servidor puede ver tu Wrapped y crear su vídeo para tu cuenta. Si lo usan tres personas o más, tus horas de vídeo ' +
                'salen sin tu nombre en la clasificación de los demás. Cuando termine cada año, su vídeo aparecerá solo en tus aplicaciones. Al desmarcarlo se conserva lo apuntado, se anulan tus enlaces y se quitan tus vídeos.');
            if (t(info,'RecoveryRequired')) line(yearly, 'p', 'No se pueden leer tus preferencias. Para volver a usarlo, borra tus datos.');
            const years = t(info,'Years');
            if (t(info,'Enabled')) yearButtons(yearly, years, '');
            if (t(info,'Enabled') || years.length || t(info,'RecoveryRequired')) button(yearly, 'Borrar mis datos', async () => {
                if (!confirm('¿Borrar todo lo que guarda tu Wrapped? También se borran el historial antiguo, tus enlaces y tus vídeos, y no se podrán recuperar. ' +
                    'Se dejará de apuntar hasta que lo vuelvas a marcar.')) return;
                // It may have stopped halfway, and then the box is no longer what the server has.
                try { await wrapped('DELETE'); } catch (error) { await refreshWrapped().catch(() => {}); refocus(); throw error; }
                await refreshWrapped();
                yearlyStatus.textContent = 'Datos borrados.';
                refocus();
            }, yearlyStatus);
            // Nobody waits for these, not even the button that drew the block again.
            linksArea = line(yearly, 'div', '');
            if (t(info,'Enabled') || t(info,'Administrator')) showLinks();
            videosArea = line(yearly, 'div', '');
            if (t(info,'Enabled')) showVideos();
            if (t(info,'Administrator')) showOthers(line(yearly, 'div', ''));
        }
        // Its own Wrapped does not depend on the lists of the others, which can take long, or fail when the import file cannot be read.
        async function showOthers(area) {
            line(area, 'small', 'Cargando la lista de otras personas…');
            const lists = await Promise.all(['/Users', '/Guests'].map(list => wrapped('GET', list).catch(() => null)));
            // The block was drawn again meanwhile, with another area for these.
            if (!area.isConnected) return;
            area.replaceChildren();
            const [people, guests] = lists.map(list => list || []);
            const others = [...people.filter(person => normalized(t(person,'Id')) !== id).map(p => ['/Users/' + t(p,'Id'), t(p,'Name'), t(p,'Years')]),
                ...guests.map(p => ['/Guests/' + t(p,'Id'), t(p,'Name') + ' (sin cuenta)', t(p,'Years')])];
            if (lists.includes(null)) line(area, 'p', 'No se pudo leer la lista de otras personas. Vuelve a intentarlo más tarde.');
            if (!others.length) return;
            const pick = choose(area, 'Ver el Wrapped de otra persona', [['', 'Elige a alguien'], ...others], '');
            const choices = line(area, 'div', '');
            pick.onchange = () => {
                choices.replaceChildren();
                const person = others.find(([value]) => value === pick.value);
                if (person) yearButtons(choices, person[2], pick.value);
            };
            const last = new Date().getFullYear() - 1;
            theirsArea = line(area, 'div', '');
            if (others.some(([who, , years]) => who.startsWith('/Users/') && years?.includes(last)))
                area.insertBefore(button(area, 'Crear el vídeo de ' + last + ' para los demás', () => filmOthers(last), yearlyStatus), theirsArea);
            showTheirs();
        }
        const fileMessage = get('.letterboxd-status');
        button(get('.letterboxd-import'), 'Preparar CSV', async () => {
            const file = get('.letterboxd-file').files[0];
            const page = get('.letterboxd-page').valueAsNumber;
            const watched = get('.letterboxd-kind').value === 'watched';
            if (!file || file.size > 16 * 1024 * 1024 || !Number.isInteger(page) || page < 1 || page > 10000)
                throw Error('Selecciona un CSV de hasta 16 MiB y una página válida.');
            const part = filePage(await file.text(), watched, page);
            if (!part.items.length) throw Error('No hay filas válidas en esta página.' + (part.more ? ' Continúa con la página ' + (page + 1) + '.' : ''));
            const result = await request('POST', '/Import', { Items: part.items, Watched: watched }, 'Letterboxd');
            fileMessage.textContent = t(result,'Matched') + ' cambios para revisar · ' + (t(result,'Skipped') + part.skipped) +
                ' omitidos, incluidos ' + t(result,'Ambiguous') + ' dudosos.' + (part.more ? ' Continúa con la página ' + (page + 1) + '.' : '');
            await refreshImports();
        }, fileMessage);
        button(get('.letterboxd-export'), 'Descargar películas vistas', async () => {
            const ratings = get('.letterboxd-ratings').checked;
            const lines = ['Title,Year,imdbID,tmdbID' + (ratings ? ',Rating10' : '')];
            for (let page = 1; page <= 10000; page++) {
                const data = await request('POST', '/Export', { Page: page, Ratings: ratings }, 'Letterboxd');
                for (const movie of t(data,'Items')) {
                    const row = ['Title','Year','Imdb','Tmdb'].map(k => t(movie,k));
                    const rating = t(movie,'Rating');
                    if (ratings) row.push(rating >= 1 && rating <= 10 ? Math.round(rating) : '');
                    lines.push(row.map(csvCell).join(','));
                }
                if (!t(data,'More')) break;
            }
            if (lines.length < 2) throw Error('No se han encontrado películas vistas.');
            if (!node.isConnected || normalized(client.getCurrentUserId()) !== id) return;
            const url = URL.createObjectURL(new Blob([lines.join('\r\n')], {type:'text/csv;charset=utf-8'}));
            const link = document.createElement('a');
            link.href = url; link.download = 'jellyfin-letterboxd.csv'; link.click();
            setTimeout(() => URL.revokeObjectURL(url), 10000);
            fileMessage.textContent = (lines.length - 1) + ' películas vistas. Revisa las coincidencias al importar en Letterboxd.';
        }, fileMessage);
        const syncPost = (action, data) => request('POST', '/' + action, data, 'Sync');
        const servicePost = (action, data) => request('POST', '/' + action, data, 'Sync/Services');
        function toggle(parent, title, checked, style = '') {
            const label = line(parent, 'label', '');
            const box = line(label, 'input', '');
            box.type = 'checkbox';
            box.checked = checked;
            box.className = style;
            label.append(title);
            return box;
        }
        function fold(parent, heading, css) {
            const panel = line(parent, 'details', '');
            panel.className = css;
            line(panel, 'summary', heading);
            return panel;
        }
        function choose(parent, title, choices, selected) {
            const field = line(line(parent, 'label', title), 'select', '');
            for (const [value, name] of choices) line(field, 'option', name).value = value;
            field.value = selected;
            return field;
        }
        function maskPicker(parent, heading, selected, supported = 15) {
            const group = line(parent, 'fieldset', '');
            line(group, 'legend', heading);
            const boxes = [[1,'Películas vistas'],[2,'Progreso de películas'],[4,'Episodios vistos'],[8,'Progreso de episodios']]
                .filter(([bit]) => supported & bit).map(([bit, name]) => [bit, toggle(group, name, !!(selected & bit))]);
            return () => boxes.reduce((mask, [bit, box]) => mask | (box.checked ? bit : 0), 0);
        }
        function folderPicker(parent, folders, excluded) {
            const group = fold(parent, 'Excluir bibliotecas', 'sync-folders');
            const unseen = excluded.filter(id => !folders.some(f => t(f, 'Id') === id)).length;
            group.hidden = !folders.length && !unseen;
            const boxes = folders.map(f => [t(f, 'Id'), toggle(group, t(f, 'Name'), excluded.includes(t(f, 'Id')), 'sync-folder')]);
            if (unseen) line(group, 'small', 'Bibliotecas que ahora no ves y siguen excluidas: ' + unseen + '.');
            return () => boxes.filter(([, box]) => box.checked).map(([id]) => id);
        }
        function linkPicker(parent, rules, folders, plain = false) {
            const send = t(rules, 'Send') ?? 15, receive = t(rules, 'Receive') ?? 15;
            const direction = choose(parent, 'Dirección desde este servidor', [['both','Bidireccional'],['in','Solo recibir'],
                ['out','Solo enviar'],['none','En pausa']], send ? (receive ? 'both' : 'out') : (receive ? 'in' : 'none'));
            direction.className = 'sync-direction';
            const masks = line(parent, 'div', '');
            masks.className = 'sync-masks';
            const incoming = maskPicker(masks, 'Recibir', receive || t(rules, 'LastReceive') || 15);
            const outgoing = maskPicker(masks, 'Enviar', send || t(rules, 'LastSend') || 15);
            direction.onchange = () => {
                masks.children[0].hidden = ['out','none'].includes(direction.value);
                masks.children[1].hidden = ['in','none'].includes(direction.value);
            };
            direction.onchange();
            const excluded = folderPicker(parent, folders, t(rules, 'Exclude') || []);
            const relay = toggle(parent, 'Reenviar actividad de otros Jellyfin', t(rules, 'Relay') ?? true);
            const forward = toggle(parent, plain ? 'Reenviar lo recibido a mis otros Jellyfin' :
                'Permitir que el otro servidor siga reenviando', t(rules, 'Forward') ?? true);
            const availability = toggle(parent, plain ? 'Consultar disponibilidad con mi sesión de este servidor' :
                'Permitir consultas de disponibilidad por este vínculo', !!t(rules, 'Availability'));
            line(parent, 'small', plain ? 'Consulta las películas y episodios visibles con tu sesión de Conexión rápida.' :
                'Actívalo en ambos extremos. Al enviar compartes disponibilidad y calidad. Al recibir puedes consultar al otro servidor. Se aplican las categorías y el reenvío del vínculo.');
            if (plain) return () => ({ Send: ['out','both'].includes(direction.value) ? outgoing() : 0,
                Receive: ['in','both'].includes(direction.value) ? incoming() : 0,
                Availability: availability.checked,
                Relay: relay.checked, Forward: forward.checked, Exclude: excluded(), Services: 0 });
            const clears = toggle(parent, 'Sincronizar al quitar de vistos o borrar el progreso', !!t(rules, 'Clears'));
            line(parent, 'small', 'Para enviar reproducciones a un servicio, permite el paso en cada enlace. Solo el servidor donde lo conectaste puede usar su cuenta.');
            const trakt = toggle(parent, 'Permitir enviar actividad a Trakt por este vínculo', !!(t(rules, 'Services') & 1));
            const mal = toggle(parent, 'Permitir enviar actividad a MyAnimeList por este vínculo', !!(t(rules, 'Services') & 4));
            const ani = toggle(parent, 'Permitir enviar actividad a AniList por este vínculo', !!(t(rules, 'Services') & 2));
            return () => ({ Send: ['out','both'].includes(direction.value) ? outgoing() : 0,
                Receive: ['in','both'].includes(direction.value) ? incoming() : 0,
                Relay: relay.checked, Forward: forward.checked, Exclude: excluded(), Clears: clears.checked,
                // Without categories nothing passes, so a paused link keeps these permissions.
                Availability: availability.checked,
                Services: (trakt.checked ? 1 : 0) | (ani.checked ? 2 : 0) | (mal.checked ? 4 : 0) });
        }
        const signIn = (panel, control, errors, provider, name, enabled, post, verb) => {
            if (location.protocol !== 'https:' && !['localhost','127.0.0.1','[::1]'].includes(location.hostname)) {
                line(panel,'small','Entra en Jellyfin por HTTPS para autorizar tu cuenta.');
                return;
            }
            if (provider === 4) {
                const authorization = line(panel,'div','');
                control(panel, verb + name,async () => {
                    const ticket = await post('Start');
                    const url = new URL(t(ticket,'Url'));
                    if (url.origin !== 'https://myanimelist.net' || url.pathname !== '/v1/oauth2/authorize') throw Error('URL inválida');
                    authorization.replaceChildren();
                    const link = line(authorization,'a','Autorizar en MyAnimeList');
                    link.href = url.href; link.target = '_blank'; link.rel = 'noopener noreferrer';
                    line(authorization,'p','Tras autorizar, copia la URL completa de la barra de direcciones, aunque localhost no responda. Es privada y caduca en 10 minutos.');
                    const value = line(line(authorization,'label','URL de respuesta de MyAnimeList'),'input','');
                    value.type = 'password'; value.autocomplete = 'off'; value.maxLength = 8192;
                    control(authorization,'Validar MyAnimeList',async () => {
                        const token = value.value.trim(); value.value = '';
                        await post('Connect',{ Token: token }); await refreshSync();
                    });
                });
            } else if (provider === 1) {
                const authorization = line(panel, 'div', '');
                control(panel, verb + name, async () => {
                    const ticket = await post('Start');
                    authorization.replaceChildren();
                    const link = line(authorization,'a','Autorizar en Trakt');
                    link.href = t(ticket,'Url'); link.target = '_blank'; link.rel = 'noopener noreferrer';
                    line(authorization,'p','Código privado · ' + t(ticket,'UserCode'));
                    control(authorization,'Comprobar autorización', async () => {
                        if (t(await post('Poll'),'Connected')) await refreshSync();
                        else errors.textContent = 'Autorización pendiente. Comprueba el código y espera unos segundos.';
                    });
                });
            } else {
                const link = line(panel,'a','Autorizar en AniList');
                link.href = 'https://anilist.co/api/v2/oauth/authorize?client_id=' + encodeURIComponent(enabled) + '&response_type=token';
                link.target = '_blank'; link.rel = 'noopener noreferrer';
                const value = line(line(panel, 'label','Token privado de AniList'), 'input', '');
                value.type = 'password'; value.autocomplete = 'off'; value.maxLength = 8192;
                control(panel, verb + name, async () => {
                    const token = value.value.trim(); value.value = '';
                    await post('Connect', { Token: token }); await refreshSync();
                });
            }
        };
        // Only an administrator can open that page.
        function toSetup(root, text) {
            const link = line(root, 'a', text);
            link.href = '#/configurationpage?name=PersonalSync';
        }
        // Without this, whoever looks for their accounts here finds nothing and does not know why.
        const missing = (root, names, administrator) => {
            const box = line(root, 'small', 'Sin configurar en este servidor: ' + names.join(', ') + '. ' + (administrator
                ? 'Como administrador, añade las claves de cada servicio y después cada persona enlaza su propia cuenta desde aquí. '
                : 'Cuando el administrador lo configure, podrás enlazar aquí tu propia cuenta.'));
            box.className = 'sync-missing';
            if (administrator) toSetup(box, 'Configurar los servicios');
        };
        const entryPages = { 2: ['anilist.co', 'https://anilist.co/anime/'], 4: ['myanimelist.net', 'https://myanimelist.net/anime/'] };
        // The number of an entry, or its address in the same service.
        function entryOf(provider, text) {
            const [host, page] = entryPages[provider];
            const value = text.trim();
            const id = /^\d{1,9}$/.test(value) ? value : new RegExp('^(?:https?://)?(?:www\\.)?' + host.replace('.', '\\.') + '/anime/(\\d{1,9})(?:[/?#]|$)', 'i').exec(value)?.[1];
            if (!Number(id)) throw Error('Pega el enlace de la ficha, como ' + page + '1, o su número.');
            return Number(id);
        }
        function renderEntries(panel, provider, name, control, post) {
            const root = fold(panel, 'Fichas de lo que has visto', 'sync-entries');
            line(root, 'small', 'Cada temporada, película y especial va a su propia ficha de ' + name + '. Si alguna no es la correcta, indícala aquí. Lo que ya se envió a otra ficha no se borra de ella.');
            const found = line(root, 'div', '');
            const number = (parent, label) => {
                const field = line(line(parent, 'label', label + ' '), 'input', '');
                field.type = 'number'; field.min = '1'; field.max = '100000'; field.value = '1';
                return () => {
                    if (!Number.isInteger(Number(field.value)) || !field.checkValidity() || !field.value) throw Error('Revisa los números de episodio.');
                    return Number(field.value);
                };
            };
            const link = (parent, id, text) => {
                const a = line(parent, 'a', text);
                a.href = entryPages[provider][1] + Number(id); a.target = '_blank'; a.rel = 'noopener noreferrer';
            };
            async function load() {
                const fresh = turn('Entries' + provider);
                const titles = await post('Titles');
                if (!fresh()) return;
                found.replaceChildren();
                if (!titles.length) line(found, 'p', 'Todavía no hay nada que enviar a ' + name + '.');
                const others = titles.filter(x => !t(x, 'Anime'));
                const draw = (parent, title) => {
                    const series = t(title, 'Kind') === 'Episode', season = t(title, 'Season');
                    const row = line(parent, 'article', t(title, 'Name') + (!series ? '' : season === 0 ? ' · Especiales' : ' · Temporada ' + season));
                    const entries = t(title, 'Entries'), fixes = t(title, 'Fixes');
                    for (const e of entries) {
                        const text = line(row, 'small', '');
                        link(text, t(e, 'Id'), 'Ficha ' + t(e, 'Id'));
                        if (series) text.append(' · vista desde el episodio ' + t(e, 'From'));
                    }
                    if (t(title, 'Missing')) line(row, 'small', series ? t(title, 'Missing') + ' episodios vistos sin ficha' : 'Sin ficha');
                    for (const f of fixes) line(row, 'small', 'Corregido por ti · ' + (series ? 'desde el episodio ' + t(f, 'From') + ' · ' : '')
                        + (t(f, 'Entry') ? (t(f, 'Title') || 'Ficha ' + t(f, 'Entry')) + (series ? ', a partir de su episodio ' + t(f, 'Start') : '') : 'no se envía'));
                    const item = { Item: t(title, 'Item') };
                    const editor = fold(row, 'Corregir', 'sync-entry');
                    // There can be many, and almost none is opened.
                    editor.ontoggle = () => {
                        if (!editor.open || editor.children.length > 1) return;
                        const entry = line(line(editor, 'label', 'Enlace o número de la ficha en ' + name), 'input', '');
                        entry.type = 'text'; entry.autocomplete = 'off'; entry.maxLength = 300;
                        const from = series ? number(editor, 'Desde el episodio de esta temporada') : () => 1;
                        const start = series ? number(editor, 'Que en la ficha es el episodio') : () => 1;
                        control(editor, 'Guardar ficha', async () => {
                            await post('Match', { ...item, Entry: entryOf(provider, entry.value), From: from(), Start: start() });
                            await load();
                        });
                        control(editor, 'No enviar', async () => {
                            await post('Match', { ...item, Entry: 0, From: from(), Start: 1 });
                            await load();
                        });
                        if (fixes.length) control(editor, 'Quitar correcciones', async () => { await post('Unmatch', item); await load(); });
                    };
                };
                for (const title of titles.filter(x => t(x, 'Anime'))) draw(found, title);
                if (others.length) {
                    const rest = fold(found, 'Sin ficha de anime · ' + others.length, 'sync-others');
                    line(rest, 'small', 'Lo que no es anime no se envía. Si aquí hay alguno que sí lo es, indica su ficha.');
                    for (const title of others) draw(rest, title);
                }
                if (titles.length === 200) line(found, 'small', 'Se muestran los 200 más recientes.');
            }
            control(root, 'Ver fichas', load);
        }
        function renderServices(info, control, errors, folders) {
            const data = t(info, 'Services');
            if (!data) return;
            const list = t(data, 'Connections');
            const root = line(servicesPanel, 'section', '');
            const off = ['Trakt','AniList','MyAnimeList'].filter(name => !t(data, name === 'MyAnimeList' ? 'Mal' : name));
            if (off.length < 3 || list.length)
                line(root, 'small', 'Solo tú decides qué sale. Las importaciones requieren revisión. Los envíos automáticos solo incluyen actividad nueva.');
            if (off.length) missing(root, off, t(info, 'Administrator'));
            for (const p of list) for (const again of t(p, 'Again') || []) {
                const provider = t(p, 'Provider'), name = provider === 2 ? 'AniList' : 'MyAnimeList';
                const row = line(root, 'article', '¿Estás volviendo a ver «' + t(again, 'Title') + '»? En ' + name + ' ya consta como terminada. ');
                row.className = 'sync-again';
                const answer = yes => async () => {
                    await servicePost('Again', { Provider: provider, Session: t(p, 'Session'), Entry: t(again, 'Entry'), Yes: yes });
                    await refreshSync();
                };
                control(row, 'Sí, empezar otra vuelta', answer(true));
                control(row, 'No, dejarla como está', answer(false));
            }
            for (const [provider, name] of [[1,'Trakt'],[2,'AniList'],[4,'MyAnimeList']]) {
                const p = list.find(x => t(x, 'Provider') === provider);
                const enabled = t(data, provider === 4 ? 'Mal' : name);
                if (!p && !enabled) continue;
                const panel = fold(root, name + (p ? ' · ' + t(p, 'Name') + (t(p, 'Error') ? ' · Con un aviso' : '') : ' · Sin conectar'), 'sync-service');
                const post = (action, params = {}) => servicePost(action, { Provider: provider,
                    Session: p ? t(p,'Session') : undefined, ...params });
                if (p) {
                    line(panel, 'small', 'Confirmados ' + t(p,'Confirmed') + ' · Por comprobar ' + t(p,'Uncertain') + ' · Omitidos ' + t(p,'Skipped'));
                    if (t(p,'Error')) line(panel, 'p', t(p,'Error'));
                    if (t(p,'Ready')) {
                        const mask = maskPicker(panel, 'Enviar a ' + name, t(p, 'Mask'), provider === 1 ? 15 : 5);
                        if (provider !== 1) line(panel, 'small', t(data, 'Lists')
                            ? 'Correspondencias de anime actualizadas el ' + new Date(t(data, 'Lists')).toLocaleDateString() + '.'
                            : 'Aún no se han descargado las correspondencias de anime. Hasta entonces solo se envía la primera temporada de lo que ya trae su ficha.');
                        const freq = choose(panel, 'Frecuencia', [[0,'Manual'],[1,'Cada minuto'],[15,'Cada 15 minutos'],
                            [60,'Cada hora'],[1440,'Cada día']], t(p, 'Minutes'));
                        const excluded = folderPicker(panel, folders, t(p, 'Exclude') || []);
                        const linked = toggle(panel, 'Enviar también lo que vea en mis Jellyfin vinculados', t(p, 'IncludeLinked'));
                        line(panel, 'small', 'La credencial se queda aquí. Cambiar el alcance inicia un periodo nuevo. Los envíos ya hechos se conservan.');
                        control(panel, 'Guardar ' + name, async () => {
                            if (!confirm('¿Aplicar estos permisos de envío para ' + name + '?')) return;
                            await post('Settings', { Mask: mask(), Minutes: Number(freq.value), Exclude: excluded(), IncludeLinked: linked.checked });
                            await refreshSync();
                        });
                        const batch = fold(panel, 'Traer datos para revisar', 'sync-provider-import');
                        const kind = choose(batch, 'Datos', [['Watched','Vistos'],['Ratings','Valoraciones']], 'Watched');
                        const page = line(line(batch, 'label', 'Página '), 'input', '');
                        page.type = 'number'; page.min = '1'; page.max = '10000'; page.value = '1';
                        control(batch, 'Preparar importación', async () => {
                            const result = await post('Import', { Kind: kind.value, Page: Number(page.value) });
                            errors.textContent = t(result,'Matched') + ' cambios para revisar · ' + t(result,'Skipped') + ' omitidos. Consulta Importaciones e historial.';
                            await refreshImports();
                        });
                        if (provider !== 1) renderEntries(panel, provider, name, control, post);
                        const again = fold(panel, 'Volver a autorizar', 'sync-provider-again');
                        line(again, 'small', 'Úsalo si el acceso ha caducado, con la misma cuenta. Se conservan los ajustes y lo que falta por enviar.');
                        signIn(again, control, errors, provider, name, enabled, post, 'Volver a autorizar ');
                    } else line(panel, 'small', 'El administrador ha desactivado esta conexión.');
                    control(panel, 'Desconectar ' + name, async () => {
                        if (!confirm('¿Retirar el acceso a ' + name + ' en este servidor?')) return;
                        const result = await post('Disconnect');
                        await refreshSync();
                        if (!t(result,'Revoked')) status.textContent = 'Acceso local retirado. Revoca también la autorización en ' + name + '.';
                    });
                    continue;
                }
                signIn(panel, control, errors, provider, name, enabled, post, 'Conectar ');
            }
            if (list.length) control(root, 'Sincronizar ahora', syncNow);
            control(root, 'Actualizar conexiones', refreshSync);
            const names = { 1:'Trakt', 2:'AniList', 4:'MyAnimeList' };
            summarize(get('.ai-services'), list.map(p => names[t(p, 'Provider')] + (t(p, 'Error') ? ' (con un aviso)' : '')).join(', ') || 'Sin conectar',
                list.reduce((count, p) => count + (t(p, 'Again') || []).length, 0));
        }
        const matchStates = {
            Unknown: 'Todavía no hay nadie allí con tu Trakt. Identifícate también en tu perfil de ese servidor, en Personal Sync & AI → Sincronización entre cuentas.',
            Off: 'Falta que su administrador active allí los vínculos por Trakt.',
            Old: 'Ese servidor necesita una versión más nueva del plugin.',
            Offline: 'No responde. Se volverá a intentar.',
            Ambiguous: 'En uno de los servidores hay dos usuarios con el mismo Trakt y no se sabe cuál es cuál. Vincula las cuentas con un código.',
            Declined: 'Te desvinculaste desde ese servidor. Para volver, pulsa allí «Volver a vincular sola».',
            Refused: 'Te desvinculaste, así que no se vincula sola.',
            Linked: 'Tu cuenta de ese servidor ya está vinculada con otra de aquí.',
            TooLarge: 'Tu historial no cabe en un solo intercambio, así que no se puede combinar.',
            Busy: 'Hay otra vinculación en curso.',
            Failed: 'No se ha podido vincular. Se volverá a intentar en un minuto.'
        };
        // The same Trakt account on two servers is the same person.
        function renderMatch(info, control, errors, links) {
            const match = t(info, 'Match') || {}, peers = t(match, 'Peers') || [];
            if (!peers.length) return;
            const open = peers.filter(p => !links.some(l => t(l, 'Peer') === t(p, 'Name')));
            const who = t(match, 'Trakt');
            const root = line(syncPanel, 'article', '');
            root.className = 'sync-match';
            line(root, 'strong', 'Vincular sola por Trakt');
            const post = action => servicePost({ Start: 'Identify', Poll: 'Identified' }[action] || action, { Provider: 1 });
            if (!who) {
                line(root, 'p', 'Si usas el mismo Trakt aquí y en ' + peers.map(p => t(p, 'Name')).join(', ') + ', tus cuentas se vinculan solas y se combina todo lo que has visto. Identifícate una vez en cada servidor.');
                if (t(match, 'Ready')) signIn(root, control, errors, 1, 'Trakt', true, post, 'Identificarme con ');
                else {
                    const box = line(root, 'small', 'El administrador todavía no ha configurado Trakt en este servidor. ');
                    if (t(info, 'Administrator')) toSetup(box, 'Configurar Trakt');
                }
                line(root, 'small', 'Solo se mira qué cuenta es: no se guarda el acceso ni se envía nada a Trakt. No necesita el plugin de Trakt para Jellyfin, que es otro.');
                return;
            }
            line(root, 'small', 'Aquí eres ' + who + ' en Trakt.');
            for (const peer of open) {
                const name = t(peer, 'Name'), state = t(peer, 'State');
                const row = line(root, 'p', name + ' · ' + (matchStates[state] || 'Se buscará tu cuenta en menos de un minuto. Después pulsa Actualizar conexiones.'));
                if (state === 'Refused') control(row, 'Volver a vincular sola con ' + name, async () => {
                    if (!confirm('¿Vincular otra vez tu cuenta con ' + name + '? Se combinará todo lo que hayas visto en los dos.')) return;
                    await syncPost('Rematch', { Peer: name });
                    await refreshSync();
                });
            }
            if (t(match, 'Only')) control(root, 'Olvidar mi Trakt', async () => {
                if (!confirm('¿Olvidar quién eres en Trakt? Los vínculos que ya tienes se conservan, pero no se harán más por sí solos.')) return;
                await post('Forget');
                await refreshSync();
            });
        }
        const syncNow = async () => { await syncPost('Now', {}); await refreshSync(); };
        function renderJellyfin(info, control, errors, folders) {
            const compatible = t(info, 'Jellyfin') || {};
            const servers = t(compatible, 'Servers') || [], links = t(compatible, 'Links') || [];
            if (!servers.length && !links.length) return;
            const section = fold(syncPanel,'Jellyfin sin plugin','sync-compat');
            line(section,'small','Usa Conexión rápida con tu propia cuenta. Este servidor guardará una sesión normal cifrada con los permisos de esa cuenta. El intercambio viaja por HTTPS. Comprueba el nombre antes de activarlo.');
            for (const server of new Set(servers.concat(links.map(c => t(c,'Server'))))) {
                const c = links.find(c => t(c,'Server') === server);
                const label = c ? server + ' · ' + t(c,'Name') : server;
                const row = fold(section,label,'sync-compat-server');
                const post = (op, data = {}) => syncPost('Jellyfin/' + op,{ Server:server, Session:c ? t(c,'Session') : undefined, ...data });
                if (!c) {
                    if (location.protocol !== 'https:' && !['localhost','127.0.0.1','[::1]'].includes(location.hostname)) {
                        line(row,'small','Entra en Jellyfin por HTTPS para conectar tu cuenta.');
                        continue;
                    }
                    const mode = choose(row,'Historial',[['Future','Solo desde ahora'],['Merge','Combinar historial']],'Future');
                    const ticket = line(row,'div','');
                    control(row,'Conectar con ' + server, async () => {
                        const result = await post('Start',{ Mode:mode.value });
                        ticket.replaceChildren();
                        line(ticket,'p','En ' + server + ', entra en Perfil → Conexión rápida e introduce el código privado ' + t(result,'Code') + '. Caduca en cinco minutos.');
                        control(ticket,'Comprobar ' + server,async () => {
                            if (t(await post('Poll'),'Connected')) await refreshSync();
                            else errors.textContent = 'Pendiente de autorización en ' + server;
                        });
                    });
                    continue;
                }
                const last = t(c,'LastSync');
                line(row,'small',(t(c,'Mode') === 'Merge' ? 'Combinar historial' : 'Solo desde ahora') + ' · ' +
                    (last ? new Date(last).toLocaleString() : 'Sin sincronizar') + ' · Envíos ' + t(c,'Sent') +
                    ' · Recibidos ' + t(c,'Received') + ' · Conflictos sin sobrescribir ' + t(c,'Conflicts'));
                if (t(c,'Error')) line(row,'p',t(c,'Error') === 'Authorization' ? 'Autorización caducada. Desconecta y vuelve a conectar.' :
                    t(c,'Error') === 'Disabled' ? 'Servidor desactivado o modificado por el administrador.' :
                    t(c,'Error') === 'Elsewhere' ? 'En espera. Otro de tus servidores vinculados ya está conectado con esta cuenta de ' + server + ', y usar los dos crearía conflictos. Desconéctala en uno de ellos.' : 'Sin conexión. Se volverá a intentar.');
                if (servers.includes(server) && t(c,'Error') !== 'Disabled') {
                    const current = linkPicker(row,t(c,'Rules'),folders,true);
                    control(row,'Guardar permisos de ' + server,async () => {
                        const rules = current();
                        const counts = (rules.Send || rules.Receive) ? await post('Preview',{Rules:rules}) : [];
                        const preview = counts.map(c => t(c,'Offline') ? t(c,'Server') + ' · sin respuesta, no se pueden calcular sus cambios' :
                            t(c,'Server') + ' · ' + t(c,'Changes') + ' cambios · ' +
                            t(c,'Missing') + ' sin copia · ' + t(c,'Conflicts') + ' conflictos · ' + t(c,'Ambiguous') + ' dudosos');
                        if (!confirm(['¿Aplicar estos permisos a ' + label + '? Las invitaciones pendientes se cancelarán.',
                            counts.length ? 'Cambios previstos con el historial actual' : 'Se pausará el intercambio.',...preview].join('\n'))) return;
                        await post('Settings',{Rules:rules});
                        // They are saved, whether or not it can synchronize at once.
                        let later = '';
                        if (rules.Send || rules.Receive) await syncPost('Now',{}).catch(error => { later = 'Permisos guardados. ' + error.message; });
                        await refreshSync(later);
                    });
                }
                control(row,'Desconectar de ' + server,async () => {
                    if (!confirm('¿Retirar el acceso a ' + label + '?')) return;
                    const result = await post('Disconnect');
                    await refreshSync();
                    if (!t(result,'Revoked')) status.textContent = 'Acceso retirado aquí. Cierra la sesión Personal Sync también en ' + server + '.';
                });
            }
        }
        async function refreshSync(message = '') {
            const fresh = turn('Sync');
            const info = await request('GET', '', null, 'Sync');
            if (!fresh()) return;
            const section = get('.ai-sync'), services = get('.ai-services');
            syncPanel.replaceChildren();
            servicesPanel.replaceChildren();
            section.hidden = true;
            if (!node.open) return;
            if (t(info,'RecoveryRequired')) {
                section.hidden = false;
                line(syncPanel,'p','La sincronización está pausada. Pide al administrador que restaure los datos de sincronización de tu cuenta desde una copia de seguridad.');
                summarize(section, 'En pausa', 1);
                summarize(services, 'En pausa');
                return;
            }
            // Without this, an administrator does not find where the other servers are configured.
            const invite = () => {
                section.hidden = false;
                toSetup(line(syncPanel, 'p', 'Para vincular cuentas con otro Jellyfin, añádelo antes en el panel de control. '), 'Añadir un servidor');
            };
            if (!t(info, 'Enabled')) {
                if (t(info, 'Administrator')) { invite(); summarize(section, 'Sin configurar'); }
                missing(servicesPanel, ['Trakt','AniList','MyAnimeList'], t(info, 'Administrator'));
                summarize(services, 'Sin configurar');
                return;
            }
            line(syncPanel, 'small', 'Solo para tus cuentas. Los servidores vinculados pueden reenviar tu progreso, incluso si no tienen el título. No compartas códigos ni uses claves de IA.');
            const errors = line(syncPanel, 'div', message);
            errors.setAttribute('role', 'status');
            const control = (parent, label, run) => button(parent, label, run, errors);
            const confirmDraft = async id => {
                try { await syncPost('Confirm', { Id: id }); }
                catch (error) { return refreshSync(error.message); }
                await refreshSync();
            };
            const links = t(info, 'Links');
            if (t(info, 'Restricted')) {
                const names = { 1:'Trakt', 2:'AniList', 4:'MyAnimeList' };
                const rows = [...links.map(l => [t(l,'Peer'), 'Unlink', { Id:t(l,'Id') }]),
                    ...t(t(info,'Jellyfin'),'Links').map(c => [t(c,'Server'), 'Jellyfin/Disconnect', { Server:t(c,'Server'), Session:t(c,'Session') }]),
                    ...t(t(info,'Services'),'Connections').map(p => [names[t(p,'Provider')], 'Services/Disconnect',
                        { Provider:t(p,'Provider'), Session:t(p,'Session') }])];
                section.hidden = !rows.length;
                summarize(section, 'Limitada', rows.length ? 1 : 0);
                line(servicesPanel, 'small', 'El administrador ha limitado el acceso remoto o los dispositivos de tu cuenta, así que no puedes conectar servicios.');
                summarize(services, 'No disponible');
                line(syncPanel, 'p', 'El administrador ha limitado el acceso remoto o los dispositivos de tu cuenta, así que no se sincroniza. Aún puedes retirar tus conexiones.');
                for (const [name, action, data] of rows) control(syncPanel, 'Desconectar ' + name, async () => {
                    if (!confirm('¿Retirar el acceso a ' + name + '? Se conservará lo ya aplicado.')) return;
                    const result = await syncPost(action, data);
                    await refreshSync();
                    if (result && !t(result,'Revoked')) status.textContent = 'Acceso retirado aquí. Revoca también la autorización en ' + name + '.';
                });
                return;
            }
            const folders = t(info, 'Folders') || [];
            const activating = t(info,'Activating') || [];
            for (const draft of activating) {
                const row = line(syncPanel,'article','Confirmación pendiente con ' + t(draft,'Peer') +
                    '. Se reintentará automáticamente hasta ' + new Date(t(draft,'Expires')).toLocaleTimeString() + '.');
                control(row,'Reintentar confirmación',() => confirmDraft(t(draft,'Id')));
                control(row,'Cancelar vinculación pendiente',async () => {
                    await syncPost('Unlink',{Id:t(draft,'Id')}); await refreshSync();
                });
            }
            const notices = document.createElement('div');
            notices.setAttribute('role', 'status');
            renderServices(info, (parent, label, run) => button(parent, label, run, notices), notices, folders);
            servicesPanel.append(notices);
            renderJellyfin(info, control, errors, folders);
            renderMatch(info, control, errors, links);
            for (const name of t(info, 'Refused') || []) {
                const row = line(syncPanel, 'p', 'Te desvinculaste de ' + name + ', así que los administradores no pueden vincularte. ');
                control(row, 'Permitir que me vinculen con ' + name, async () => {
                    if (!confirm('¿Permitir que los administradores vuelvan a vincular tu cuenta con ' + name + '? Se combinará todo lo que hayas visto en los dos.')) return;
                    await syncPost('Rematch', { Peer: name });
                    await refreshSync();
                });
            }
            const offline = t(info, 'Offline');
            if (offline.length) line(syncPanel, 'p', 'Sin sincronizar · ' + offline.join(', '));
            if (links.length) {
                const last = t(info, 'LastSync');
                line(syncPanel, 'small', (last ? 'Última comprobación · ' + new Date(last).toLocaleString() : 'Pendiente de sincronizar')
                    + ' · Sin coincidencia local: ' + t(info, 'Pending'));
                for (const link of links) {
                    const row = line(syncPanel, 'article', t(link, 'Peer') + ' ');
                    const chosen = t(link, 'Admin');
                    if (chosen) line(row, 'p', 'Vinculada por los administradores con la cuenta «' + chosen + '» de ' + t(link, 'Peer') + '. Si no es tuya, desvincúlala y avísales: pueden devolverte lo que tenías visto.').className = 'sync-auto';
                    else if (t(link, 'Auto')) line(row, 'p', 'Vinculada sola porque usas el mismo Trakt en los dos servidores.').className = 'sync-auto';
                    const editor = fold(row, 'Permisos del vínculo', 'sync-link');
                    const current = linkPicker(editor, t(link, 'Rules') || {}, folders);
                    control(editor, 'Guardar vínculo', async () => {
                        if (!confirm('¿Aplicar estos permisos a este vínculo? Si amplías lo que se comparte, también pasará la actividad retenida desde que se vinculó, pero no el historial anterior que quedó fuera de la vista previa. Las invitaciones pendientes se cancelarán.')) return;
                        await syncPost('Rules', { Id: t(link, 'Id'), Rules: current() });
                        await refreshSync();
                    });
                    control(row, 'Desvincular', async () => {
                        if (!confirm('¿Interrumpir el intercambio por este enlace? Se conservará lo ya aplicado.' + (chosen ? ' Los administradores no podrán volver a vincularla sin tu permiso.' : t(link, 'Auto') ? ' No volverá a vincularse sola.' : ''))) return;
                        await syncPost('Unlink', { Id: t(link, 'Id') });
                        await refreshSync();
                    });
                }
            }
            const compatible = t(info, 'Jellyfin') || {}, direct = t(compatible, 'Links') || [];
            const conflicts = t(info, 'Conflicts'), claims = t(info, 'Claims') || [], waiting = t(info, 'Waiting') || [], reviewed = t(info, 'Reviewed') || [];
            section.hidden = ![links, direct, t(compatible, 'Servers') || [], t(info, 'Peers'), conflicts, claims, activating, waiting, reviewed].some(part => part.length);
            if (section.hidden && t(info, 'Administrator')) invite();
            const partners = [...links.map(l => t(l, 'Peer')), ...direct.map(c => t(c, 'Server'))];
            summarize(section, partners.join(', ') || 'Sin vincular', conflicts.length + claims.length + activating.length + waiting.length + reviewed.length);
            if (partners.length) control(syncPanel, 'Sincronizar ahora', syncNow);
            control(syncPanel, 'Actualizar conexiones', refreshSync);
            for (const conflict of conflicts) {
                const row = line(syncPanel, 'article', 'Revisar · ' + t(conflict, 'Title'));
                const local = t(conflict, 'Local');
                if (local) {
                    const seconds = Math.floor(t(local, 'Position') / 10000000);
                    const state = t(local, 'Played') ? 'Visto' : Math.floor(seconds / 60) + ' min ' + (seconds % 60) + ' s';
                    control(row, 'Conservar en este servidor · ' + state, async () => {
                        if (!confirm('¿Conservar el estado local sin enviar este historial a otras cuentas?')) return;
                        await syncPost('Resolve', { Item: t(conflict, 'Item'), Choice: '00000000-0000-0000-0000-000000000000', Version: t(conflict, 'Version') });
                        await refreshSync();
                    });
                }
                for (const option of t(conflict, 'Options')) {
                    const secs = Math.floor(t(option, 'Position') / 10000000);
                    const at = Math.floor(secs / 60) + ' min ' + (secs % 60) + ' s';
                    const label = (t(option, 'Cleared') ? 'Quitar de vistos y borrar progreso' : t(option, 'Played') ? 'Visto' : at) + ' · ' +
                        (Date.parse(t(option, 'At')) > 0 ? new Date(t(option, 'At')).toLocaleString() : 'sin fecha');
                    control(row, label, async () => {
                        if (!confirm('¿Usar esta posición en tus cuentas vinculadas?')) return;
                        await syncPost('Resolve', { Item: t(conflict, 'Item'), Choice: t(option, 'Id'), Version: t(conflict, 'Version') });
                        await refreshSync();
                    });
                }
            }
            const historyScope = mode => mode === 'Merge'
                ? 'Se combinará el historial de las cuentas ya vinculadas y de las que se vinculen más adelante, según los permisos de cada vínculo. Los títulos vistos y el progreso previo pueden compartirse a través de servidores que no tengan esos títulos. Se excluyen los borrados anteriores.'
                : 'Solo se compartirán cambios futuros.';
            for (const claim of claims) {
                const name = t(claim, 'Claimant') + ' en ' + t(claim, 'Peer');
                const row = line(syncPanel, 'article', 'Ha canjeado tu código · ' + name);
                const scope = historyScope(t(claim, 'Mode'));
                line(row, 'p', scope);
                control(row, 'Reconozco esta cuenta', async () => {
                    if (!confirm('¿Reconoces tu cuenta ' + name + ' y autorizas el intercambio cuando confirmes el vínculo allí?\n' + scope)) return;
                    await syncPost('Approve', { Id: t(claim,'Id') });
                    await refreshSync();
                });
                control(row, 'Rechazar cuenta', async () => {
                    await syncPost('Decline', { Id: t(claim,'Id') });
                    await refreshSync();
                });
            }
            for (const draft of waiting.concat(reviewed)) {
                const row = line(syncPanel, 'article', '');
                const peer = t(draft, 'Peer');
                const ready = 'Pendiente de confirmar con ' + peer + ' hasta ' + new Date(t(draft, 'Expires')).toLocaleTimeString() + '.';
                const title = line(row, 'span', reviewed.includes(draft) ? ready :
                    'En ' + peer + ', pulsa Actualizar conexiones y reconoce tu cuenta. Después vuelve aquí.');
                line(row, 'p', historyScope(t(draft, 'Mode')));
                const preview = line(row, 'div', '');
                control(row, 'Vista previa', async () => {
                    preview.replaceChildren();
                    const plan = await syncPost('Review', { Id:t(draft, 'Id') });
                    for (const result of t(plan, 'Counts')) {
                        line(preview, 'div', t(result, 'Server') + ' · ' + t(result, 'Changes') + ' cambios · ' +
                            t(result, 'Missing') + ' sin copia · ' + t(result, 'Conflicts') + ' conflictos · ' +
                            t(result, 'Ambiguous') + ' dudosos');
                    }
                    if (t(plan, 'Partial')) {
                        line(preview, 'p', 'Vista parcial. No se ha podido comparar con ' + t(plan, 'Offline').join(', ') + '. Vuelve a intentarlo más tarde.');
                        return;
                    }
                    title.textContent = ready;
                    control(preview, 'Confirmar y vincular', async () => {
                        if (!confirm('¿Vincular las cuentas y compartir el progreso con la red indicada?\n' + historyScope(t(plan, 'Mode')))) return;
                        preview.replaceChildren();
                        await confirmDraft(t(plan, 'Id'));
                    }).className = 'ai-approve';
                });
                control(row, 'Cancelar', async () => {
                    await syncPost('Unlink', { Id: t(draft, 'Id') });
                    await refreshSync();
                });
            }
            const available = t(info, 'Peers').filter(peer => !links.concat(activating, waiting, reviewed).some(l => t(l, 'Peer') === peer));
            if (!available.length) return;
            const peer = line(line(syncPanel, 'label', 'Otro servidor'), 'select', '');
            for (const name of available) line(peer, 'option', name).value = name;
            const mode = line(line(syncPanel, 'label', 'Alcance · elige la misma opción en ambos servidores'), 'select', '');
            line(mode, 'option', 'Solo desde ahora').value = 'Future';
            line(mode, 'option', 'Combinar el historial existente').value = 'Merge';
            const scopeNote = line(syncPanel, 'small', historyScope(mode.value));
            mode.onchange = () => { scopeNote.textContent = historyScope(mode.value); };
            const setup = fold(syncPanel, 'Permisos del nuevo vínculo', 'sync-invite');
            const getRules = linkPicker(setup, {}, folders);
            const hint = line(syncPanel, 'small', 'Crea el código aquí y úsalo en tu perfil del otro servidor. Si ya tienes un código, pégalo abajo.');
            const code = line(line(syncPanel, 'label', 'Código de un solo uso'), 'input', '');
            code.type = 'text';
            code.className = 'sync-code';
            code.autocomplete = 'off';
            code.maxLength = 64;
            control(syncPanel, 'Crear invitación', async () => {
                const scope = mode.value === 'Merge' ? 'comparar tu historial y el de tus cuentas vinculadas' : 'compartir solo cambios futuros';
                if (!confirm('¿Crear una invitación para ' + scope + ' con ' + peer.value + '? Tendrás que reconocer la cuenta.')) return;
                const result = await syncPost('Invite', { Peer: peer.value, Mode: mode.value, Rules: getRules() });
                code.value = t(result, 'Code');
                code.select();
                hint.textContent = 'Caduca en 10 minutos. Cuando lo canjees en tu otra cuenta, pulsa Actualizar conexiones aquí y confirma el usuario.';
            });
            control(syncPanel, 'Canjear invitación', async () => {
                if (!confirm('¿Mostrar tu nombre de usuario en ' + peer.value + ' para que reconozcas esta cuenta?')) return;
                await syncPost('Preview', { Peer: peer.value, Mode: mode.value, Code: code.value.trim(), Rules: getRules() });
                code.value = '';
                await refreshSync();
            });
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
        const tickets = get('.ai-tickets'), ticketFeedback = get('.ai-request-feedback');
        const quotaInfo = get('.ai-quota-info');
        function showQuota(quota) {
            const describe = (name, value) => {
                const limit = t(value, 'Limit'), days = t(value, 'Days');
                if (t(value, 'Restricted') && !limit) return name + ' · Sin cuota disponible';
                if (!limit) return name + ' · sin límite';
                return name + ' · quedan ' + t(value, 'Remaining') + ' de ' + limit +
                    (days ? ' en ' + days + (days === 1 ? ' día' : ' días') : '');
            };
            quotaInfo.textContent = describe('Películas', t(quota, 'Movie')) + '  |  ' + describe('Temporadas', t(quota, 'Tv'));
        }
        get('.ai-quota').onclick = async event => {
            const el = event.currentTarget;
            el.disabled = true;
            // An offer to ask anyway stays: the quota is what helps to decide.
            const offer = ticketFeedback.querySelector('button');
            quotaInfo.textContent = '';
            if (!offer) ticketFeedback.textContent = '';
            try {
                const quota = await request('GET', '/Quota', null, 'Requests');
                if (node.open && node.isConnected && normalized(client.getCurrentUserId()) === id) showQuota(quota);
            } catch (error) { (offer ? quotaInfo : ticketFeedback).textContent = error.message; }
            finally { ready(el); }
        };
        const ticketStates = { Pending: 'Pendiente de tu confirmación', Rejected: 'Rechazada', Submitted: 'Enviada a Seerr',
            Revoked: 'Clave revocada', Expired: 'Caducada', Unavailable: 'Ya disponible, solicitada o bloqueada',
            Mismatch: 'La ficha ha cambiado', InvalidSeasons: 'Revisa las temporadas', SeerrDenied: 'Denegada por Seerr',
            RateLimited: 'Límite de Seerr alcanzado', SeerrRejected: 'Rechazada por Seerr', Dismissed: 'Archivada',
            Uncertain: 'Envío sin confirmar. Comprueba en Seerr si llegó antes de volver a pedirlo.' };
        const clearRequestOptions = () => {
            for (const option of get('.ai-request-options').querySelectorAll('input')) option.checked = false;
        };
        async function refreshRequests() {
            const fresh = turn('Requests');
            const data = await request('GET', '', null, 'Requests');
            if (!fresh() || !node.isConnected || !node.open || normalized(client.getCurrentUserId()) !== id) return;
            const enabled = t(data, 'Enabled'), items = t(data, 'Items');
            get('.ai-request-options').hidden = !enabled;
            get('.ai-quota').hidden = !enabled;
            quotaInfo.textContent = '';
            get('.ai-requests').hidden = !enabled && !items.length;
            if (!enabled) clearRequestOptions();
            const open = !!tickets.querySelector('.ai-history')?.open, unfolded = !!tickets.querySelector('.ai-hidden')?.open;
            const mine = items.filter(item => ['Pending', 'Uncertain'].includes(t(item, 'Status')));
            tickets.replaceChildren();
            if (!mine.length) line(tickets, 'small', items.length ? 'No hay peticiones pendientes.' : 'Sin peticiones.');
            summarize(get('.ai-requests'), '', mine.length);
            const done = items.filter(item => !mine.includes(item)), hidden = done.filter(item => t(item, 'Hidden'));
            const hide = (parent, text, which, value) => button(parent, text, async () => {
                await request('POST', '/Hide', { Ids: which.map(item => t(item, 'Id')), Hidden: value }, 'Requests');
                await refreshRequests();
            }, ticketFeedback);
            const seen = done.filter(item => !hidden.includes(item));
            const old = done.length && past(tickets, seen.length, open);
            if (seen.length > 1) hide(old, 'Ocultar todo', seen, true);
            const away = hidden.length && fold(old, 'Ocultas · ' + hidden.length, 'ai-hidden');
            if (away) away.open = unfolded;
            for (const item of items) {
                const state = t(item, 'Status'), media = t(item, 'Media'), seasons = t(media, 'Seasons') || [];
                const title = [t(media, 'Title'), t(media, 'Year'), seasons.length ? (seasons.length > 1 ? 'Temporadas ' : 'Temporada ') + seasons.join(', ') : 'Película']
                    .filter(Boolean).join(' · ');
                const card = document.createElement('article');
                if (mine.includes(item)) tickets.insertBefore(card, old || null);
                else if (hidden.includes(item)) away.append(card);
                else old.insertBefore(card, away || null);
                line(card, 'strong', title);
                const about = line(card, 'small', [ticketStates[state] || state, new Date(t(item, 'Created')).toLocaleString(), t(item, 'Agent'),
                    t(item, 'SeerrId') && '#' + t(item, 'SeerrId')].filter(Boolean).join(' · '));
                const tmdb = t(media, 'Tmdb');
                if (Number.isSafeInteger(tmdb) && tmdb > 0) {
                    about.append(' · ');
                    const link = line(about, 'a', 'TMDB ' + tmdb);
                    link.href = 'https://www.themoviedb.org/' + (t(media, 'Type') === 'Movie' ? 'movie/' : 'tv/') + tmdb;
                    link.target = '_blank';
                    link.rel = 'noopener noreferrer';
                }
                if (!mine.includes(item)) {
                    const now = hidden.includes(item);
                    hide(card, now ? 'Volver a mostrar' : 'Ocultar', [item], !now);
                }
                const review = async (decision, body = {}) => {
                    let result;
                    try { result = await request('POST', '/' + t(item, 'Id') + '/' + decision, body, 'Requests'); }
                    finally { await refreshRequests(); }
                    if (!node.isConnected || !node.open || normalized(client.getCurrentUserId()) !== id) return;
                    ticketFeedback.replaceChildren();
                    if (result && t(result, 'Review') && t(result, 'Availability')) {
                        line(ticketFeedback, 'strong', title + ' · Aún no se ha enviado');
                        for (const site of t(t(result, 'Availability'), 'Servers')) {
                            const state = t(site,'Status');
                            if (state === 'NotFound') continue;
                            const details = [t(site,'Server'), state === 'Unknown' ? 'Disponibilidad desconocida' :
                                state === 'EpisodesAvailable' ? 'Episodios disponibles' : 'Disponible',
                                ...(t(site,'Qualities') || [])];
                            for (const season of t(site,'Seasons') || [])
                                details.push('T' + t(season,'Season') + ' · Episodios ' + t(season,'Episodes').join(', '));
                            line(ticketFeedback, 'div', details.join(' · '));
                        }
                        line(ticketFeedback, 'small', 'La petición se enviará solo al Seerr de este servidor y podrá consumir tu cuota.');
                        const errors = line(ticketFeedback, 'div', '');
                        button(ticketFeedback, 'Pedir igualmente', async () => {
                            if (confirm('¿Solicitar igualmente en este servidor?\n' + title))
                                await review('ConfirmAnyway', { Review: t(result,'Review') });
                        }, errors);
                    }
                    if (result && t(result, 'Status') === 'QuotaExceeded') {
                        showQuota(t(result, 'Quota'));
                        ticketFeedback.textContent = 'Cuota insuficiente. La propuesta sigue pendiente. Necesitas ' +
                            t(result, 'Required') + (seasons.length ? ' de la cuota de temporadas.' : ' de la cuota de películas.');
                    }
                };
                if (state === 'Pending' && enabled) button(card, 'Enviar a Seerr', async () => {
                    if (confirm('¿Enviar a Seerr en tu nombre?\n' + title)) await review('Confirm');
                }, ticketFeedback);
                if (state === 'Pending') button(card, 'Rechazar petición', () => review('Reject'), ticketFeedback);
                if (state === 'Uncertain') button(card, 'Archivar tras comprobar', async () => {
                    if (confirm('¿Has comprobado en Seerr si llegó? Archivar permitirá volver a pedirlo.')) await review('Reject');
                }, ticketFeedback);
            }
        }
        get('.ai-request-reload').onclick = () => { status.textContent = ''; return refreshRequests().catch(report); };
        async function refreshImports() {
            const fresh = turn('Imports');
            const batches = await imports('GET');
            if (!fresh()) return;
            const area = get('.ai-batches');
            const open = !!area.querySelector('.ai-history')?.open;
            const mine = batches.filter(batch => ['Pending', 'Applying', 'Undoing'].includes(t(batch, 'Status')));
            area.replaceChildren();
            if (!mine.length) line(area, 'small', batches.length ? 'No hay importaciones pendientes.' : 'Sin importaciones.');
            summarize(get('.ai-incoming'), '', mine.length);
            const old = mine.length < batches.length && past(area, batches.length - mine.length, open);
            for (const batch of batches) {
                const path = '/' + t(batch, 'Id');
                const state = t(batch, 'Status'), pending = state === 'Pending';
                const interrupted = state === 'Applying' || state === 'Undoing';
                const card = document.createElement('article');
                if (mine.includes(batch)) area.insertBefore(card, old || null); else old.append(card);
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
                    const kept = t(preview, 'Kept');
                    const hidden = t(preview, 'Hidden');
                    const titles = count => count + (count === 1 ? ' título' : ' títulos');
                    const left = [
                        interrupted && 'Se restaurarán los cambios que llegaron a aplicarse.',
                        kept && 'No se tocará lo que se eliminó o modificó después: ' + titles(kept) + '.',
                        hidden && 'Ahora no tienes acceso a ' + titles(hidden) + '. Se podrá deshacer más adelante desde este historial.'
                    ].filter(Boolean).join(' ');
                    if (left) line(details, 'small', left);
                    if (state === 'Applied' && !t(preview, 'Rows').length) return;
                    button(details, label, async () => {
                        if (!confirm('¿' + label + ' de ' + t(batch, 'Agent') + ' en tu cuenta?')) return;
                        await imports('POST', path + (pending ? '/Confirm' : '/Undo'));
                        await refreshImports();
                        feedback.textContent = pending ? 'Importación aplicada.' : 'Cambios deshechos.';
                    }).className = 'ai-approve';
                });
                if (!interrupted) button(card, pending ? 'Rechazar' : 'Borrar registro', async () => {
                    // Another tab may have applied it meanwhile, and erasing it then would leave no way to undo it.
                    const now = (await imports('GET')).find(other => t(other, 'Id') === t(batch, 'Id'));
                    if (!now || t(now, 'Status') !== state) {
                        await refreshImports();
                        throw Error('La importación ha cambiado. Revisa la lista antes de seguir.');
                    }
                    if (!confirm(pending ? '¿Descartar esta propuesta?' : '¿Borrar el registro? Ya no podrás deshacerlo.')) return;
                    await imports('DELETE', path);
                    await refreshImports();
                });
                card.append(details);
            }
        }
        get('.ai-reload').onclick = () => { status.textContent = ''; return refreshImports().catch(report); };
        async function refresh() {
            // Seerr or another server can take long, and none of these depends on the others.
            const parts = await Promise.allSettled([refreshKeys(), refreshImports(), refreshRequests(),
                refreshWrapped().catch(error => { yearlyStatus.textContent = error.message; }), refreshSync()]);
            const failed = parts.find(part => part.status === 'rejected');
            if (failed) throw failed.reason;
        }
        async function refreshKeys() {
            const fresh = turn('Keys');
            let problem;
            const entries = await request('GET').catch(error => { problem = error; });
            if (!fresh()) return;
            list.replaceChildren();
            const heading = document.createElement('strong');
            heading.textContent = !entries ? 'No se han podido leer tus claves.' : entries.length ? 'Claves activas (' + entries.length + '/10)' : 'Sin claves activas';
            list.append(heading);
            summarize(get('.ai-keys'), !entries ? '' : entries.length ? entries.length + (entries.length === 1 ? ' activa' : ' activas') : 'Ninguna');
            for (const entry of entries || []) {
                const row = document.createElement('div');
                row.className = 'ai-saved';
                const name = document.createElement('strong');
                name.textContent = t(entry, 'Name');
                const info = document.createElement('small');
                info.textContent = new Date(t(entry, 'Created')).toLocaleDateString() + ' · ' +
                    Object.keys(labels).filter(k => t(t(entry, 'Permissions'), k)).map(k => labels[k]).join(', ');
                row.append(name, info);
                list.append(row);
                button(row, 'Revocar', async () => {
                    if (!confirm('¿Revocar el acceso de ' + name.textContent + '?')) return;
                    // It may be gone already, revoked from another tab.
                    try { await request('DELETE', '/' + t(entry, 'Id')); }
                    catch (error) { await refresh().catch(() => {}); throw error; }
                    // A key that was just made to take the place of this one stays, to be copied.
                    if (!shown || shown === normalized(t(entry, 'Id'))) clear();
                    status.textContent = 'Clave revocada.';
                    await refresh().catch(error => { status.textContent = 'Clave revocada. ' + error.message; });
                }, status);
            }
            if (problem) throw problem;
        }
        node.ontoggle = () => {
            clear();
            get('.letterboxd-file').value = '';
            fileMessage.textContent = '';
            syncPanel.replaceChildren();
            servicesPanel.replaceChildren();
            get('.ai-sync').hidden = true;
            asked.clear();
            for (const part of node.querySelectorAll('.ai-card>details')) part.open = false;
            yearly.replaceChildren();
            yearlyStatus.textContent = '';
            status.textContent = '';
            tickets.replaceChildren();
            ticketFeedback.textContent = '';
            quotaInfo.textContent = '';
            get('.ai-request-options').hidden = get('.ai-requests').hidden = true;
            clearRequestOptions();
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
            if (permissions.WriteDirectly && !permissions.WriteRatings && !permissions.WriteFavorites && !permissions.WritePlayed) {
                status.textContent = 'Para aplicar cambios directamente, marca también notas, favoritos o vistos.';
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
            if (permissions.SendRequests && !confirm('¿Permitir que este agente envíe peticiones a Seerr sin tu confirmación? Puede consumir tu cuota e iniciar descargas.')) return;
            if (permissions.WriteDirectly && !confirm('¿Permitir que este agente cambie tus notas, favoritos o vistos, según lo que hayas marcado, sin tu confirmación? Podrás deshacer cada cambio en Importaciones e historial mientras siga entre los últimos 30.')) return;
            const submit = get('button[type=submit]');
            submit.disabled = true;
            try {
                const issued = await request('POST', '', { Name: form.elements.agent.value.trim(), Permissions: permissions });
                form.reset();
                clear();
                if (node.open && node.isConnected && normalized(client.getCurrentUserId()) === id) {
                    const endpoints = [];
                    if (['History','Favorites','Progress','Stats','Library','AllRatings'].some(k => permissions[k]))
                        endpoints.push('GET ' + new URL('Context', root).href);
                    if (permissions.Wrapped) endpoints.push('GET ' + new URL('WrappedVideos', root).href);
                    if (permissions.Availability)
                        endpoints.push('POST ' + new URL('Availability', root).href + ' {"Type":"Movie","ProviderIds":{"Tmdb":"157336"}}');
                    if (permissions.ProposeRequests || permissions.SendRequests) {
                        endpoints.push('GET ' + new URL('Requests/Quota', root).href);
                        endpoints.push('POST ' + new URL('Requests/Search', root).href + ' {"Type":"Movie","Title":"Dune","Year":2021}');
                    }
                    if (permissions.ProposeRequests) endpoints.push('POST ' + new URL('Requests/Propose', root).href);
                    if (permissions.SendRequests) endpoints.push('POST ' + new URL('Requests/Send', root).href);
                    if (permissions.TrackRequests) endpoints.push('GET ' + new URL('Requests/Status', root).href);
                    secret.value = endpoints.join('\n') + '\nX-AI-Key: ' + t(issued, 'Key');
                    box.hidden = false;
                    shown = normalized(t(issued, 'Id'));
                    secret.focus();
                    secret.select();
                    if (root.protocol !== 'https:') status.textContent = 'Para un agente externo, usa la URL HTTPS pública de Jellyfin. Nunca envíes la clave por HTTP a través de Internet.';
                }
                await refresh();
            } catch (error) { report(error); }
            finally { ready(submit); }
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
    window.addEventListener('pageshow', schedule);
    window.addEventListener('pagehide', () => { active?.node.remove(); active = undefined; });
    schedule();
})();
