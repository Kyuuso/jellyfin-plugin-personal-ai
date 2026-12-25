// The page of a link. Its secret goes after the "#", which a browser never sends with the address, so no log has it.
(async () => {
    'use strict';
    const say = document.querySelector('p');
    // Another link in the same tab only changes that part.
    addEventListener('hashchange', () => location.reload());
    const secret = /^#([0-9a-f]{32})/.exec(location.hash)?.[1];
    const gone = 'Este enlace no es válido, ha caducado o se ha anulado. Pide otro a quien te lo envió.';
    async function ask(what) {
        const response = await fetch(new URL('Shared/' + what, location.href), {
            headers: { 'X-Wrapped-Link': secret }, cache: 'no-store', credentials: 'omit', redirect: 'error'
        });
        if (!response.ok) throw Error(response.status === 404 ? gone : 'Ahora no se puede abrir. Vuelve a intentarlo más tarde.');
        return response;
    }
    try {
        if (!secret) throw Error(gone);
        const data = await (await ask('Data')).json();
        await window.PersonalAIWrapped.shared(data, async page => (await ask(page)).blob());
        document.title = `Wrapped ${data.Year ?? data.year} de ${data.Name ?? data.name}`;
        say.remove();
    } catch (error) {
        say.textContent = error instanceof TypeError ? 'No se pudo conectar con el servidor. Vuelve a intentarlo más tarde.' : error.message;
    }
})();
