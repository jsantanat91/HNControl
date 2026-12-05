(() => {
    const panel = document.querySelector('[data-support-portal]');
    if (!panel) return;

    const base = new URL(panel.dataset.supportPortal, location.origin);
    const content = panel.querySelector('[data-support-content]');
    const progress = panel.querySelector('[data-support-progress]');
    const tab = document.getElementById('client-support-tab');
    let busy = false;
    let loaded = false;

    function matches(url) {
        return url.origin === base.origin && url.pathname.toLowerCase() === base.pathname.toLowerCase();
    }

    async function load(url, body = null, focus = true) {
        if (busy || !matches(url)) return;
        busy = true;
        panel.setAttribute('aria-busy', 'true');
        progress.hidden = false;
        progress.textContent = body ? 'Registrando en Support…' : 'Consultando HN Support…';
        url.searchParams.set('fragment', 'true');
        try {
            const response = await fetch(url, { method: body ? 'POST' : 'GET', body, credentials: 'same-origin', cache: 'no-store' });
            if (!response.ok || !matches(new URL(response.url)) || response.headers.get('X-HN-Support-Fragment') !== '1')
                throw new Error('Respuesta inesperada de Control.');
            content.innerHTML = await response.text();
            loaded = true;
            progress.hidden = true;
            if (focus) {
                const target = content.querySelector('[role="alert"]:not(:empty)') ?? content.querySelector('h2');
                target?.setAttribute('tabindex', '-1');
                target?.focus({ preventScroll: true });
            }
        } catch {
            progress.textContent = body
                ? 'El registro no se confirmó. Vuelve a enviar este formulario para consultar la misma solicitud.'
                : 'No se pudo cargar la consulta. Abre el enlace o vuelve a intentar.';
        } finally {
            busy = false;
            panel.removeAttribute('aria-busy');
        }
    }

    panel.addEventListener('click', event => {
        const link = event.target.closest('a[data-support-nav]');
        if (!link || event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
        event.preventDefault();
        void load(new URL(link.href));
    });

    panel.addEventListener('submit', event => {
        const form = event.target;
        if (!form.matches('form[data-support-post], form[data-support-filter]')) return;
        const url = new URL(form.action);
        if (!matches(url)) return;
        event.preventDefault();
        if (busy) return;
        const values = new FormData(form);
        if (form.matches('[data-support-post]')) {
            void load(url, values);
        } else {
            for (const [key, value] of values) if (typeof value === 'string' && value) url.searchParams.set(key, value);
            void load(url);
        }
    });

    function openTab() {
        if (!loaded) void load(new URL(base), null, false);
    }
    tab?.addEventListener('shown.bs.tab', openTab);
    if (tab?.classList.contains('active')) openTab();
})();
