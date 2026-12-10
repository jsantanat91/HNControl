(() => {
    const picker = document.querySelector('[data-sgsi-folios]');
    const loadButton = picker?.querySelector('[data-sgsi-load]');
    if (!loadButton || !picker.dataset.endpoint) return;

    const client = picker.querySelector('[data-sgsi-client]');
    const ticket = picker.querySelector('[data-sgsi-ticket]');
    const submittedPage = picker.querySelector('[data-sgsi-page]');
    const previous = picker.querySelector('[data-sgsi-previous]');
    const next = picker.querySelector('[data-sgsi-next]');
    const status = picker.querySelector('[data-sgsi-status]');
    const optionPages = new Map();
    let currentPage = 1;
    let request;

    if (ticket.value) optionPages.set(ticket.value, submittedPage.value || '1');
    loadButton.disabled = !client.value;

    client.addEventListener('change', () => {
        request?.abort();
        request = undefined;
        currentPage = 1;
        optionPages.clear();
        ticket.replaceChildren(new Option('Sin folio vinculado', ''));
        submittedPage.value = '1';
        loadButton.disabled = !client.value;
        previous.hidden = true;
        next.hidden = true;
        status.textContent = '';
    });

    ticket.addEventListener('change', () => {
        submittedPage.value = optionPages.get(ticket.value) || '1';
    });

    async function fetchFolios(page) {
        if (!client.value) return;
        request?.abort();
        const pending = new AbortController();
        request = pending;
        const url = new URL(picker.dataset.endpoint, location.href);
        url.searchParams.set('clientId', client.value);
        url.searchParams.set('pageNumber', String(page));
        loadButton.disabled = previous.disabled = next.disabled = true;
        status.textContent = 'Consultando folios…';

        try {
            const response = await fetch(url, { signal: pending.signal, headers: { Accept: 'application/json' }, cache: 'no-store' });
            if (!response.headers.get('content-type')?.includes('application/json')) throw new Error('No fue posible consultar los folios.');
            const data = await response.json();
            if (request !== pending) return;
            if (!response.ok) throw new Error(data.error || 'No fue posible consultar los folios.');

            const selected = ticket.selectedOptions[0];
            const selectedPage = optionPages.get(ticket.value);
            const options = [new Option('Sin folio vinculado', '')];
            currentPage = data.page;
            optionPages.clear();
            if (selected?.value && !data.folios.some(folio => folio.id === selected.value)) {
                options.push(new Option(selected.text, selected.value, false, true));
                optionPages.set(selected.value, selectedPage || '1');
            }
            for (const folio of data.folios) {
                options.push(new Option(folio.number, folio.id, false, folio.id === selected?.value));
                optionPages.set(folio.id, String(currentPage));
            }
            ticket.replaceChildren(...options);
            submittedPage.value = optionPages.get(ticket.value) || '1';
            previous.hidden = currentPage <= 1;
            next.hidden = currentPage >= data.pages;
            status.textContent = data.folios.length ? `Página ${currentPage} de ${data.pages}` : 'Sin folios para este cliente.';
        } catch (error) {
            if (request === pending && error.name !== 'AbortError') status.textContent = error.message;
        } finally {
            if (request === pending) {
                loadButton.disabled = previous.disabled = next.disabled = false;
            }
        }
    }

    loadButton.addEventListener('click', () => fetchFolios(1));
    previous.addEventListener('click', () => fetchFolios(currentPage - 1));
    next.addEventListener('click', () => fetchFolios(currentPage + 1));
})();
