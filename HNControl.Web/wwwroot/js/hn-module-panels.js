(() => {
    'use strict';
    const modalElement = document.getElementById('hnModulePanel');
    if (!modalElement || !window.bootstrap) return;
    const frame = document.getElementById('hnModulePanelFrame');
    const title = document.getElementById('hnModulePanelTitle');
    const open = document.getElementById('hnModulePanelOpen');
    const modal = bootstrap.Modal.getOrCreateInstance(modalElement);
    let changed = false;
    let trigger = null;
    let profileResizeObserver = null;
    const resetProfileSize = () => {
        profileResizeObserver?.disconnect();
        profileResizeObserver = null;
        modalElement.style.removeProperty('--hn-client-panel-height');
    };
    // Presentación de la carga: una línea mientras llega la página y un fundido al abrir.
    // Solo agrega y quita clases; la navegación dentro del panel no cambia.
    let loadingTimer = 0;
    const stopLoading = () => {
        clearTimeout(loadingTimer);
        modalElement.classList.remove('is-loading', 'is-opening');
    };
    const startLoading = opening => {
        modalElement.classList.add('is-loading');
        if (opening) modalElement.classList.add('is-opening');
        clearTimeout(loadingTimer);
        // Una descarga no dispara "load": la línea se retira sola.
        loadingTimer = setTimeout(stopLoading, 10000);
    };
    const panelUrl = value => {
        const url = new URL(value, window.location.href);
        if (url.origin !== window.location.origin || !/^https?:$/.test(url.protocol)) return null;
        url.searchParams.set('panel', '1');
        return url;
    };
    document.addEventListener('click', event => {
        const link = event.target instanceof Element ? event.target.closest('a[data-module-panel]') : null;
        if (!link || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey || event.button !== 0) return;
        const url = panelUrl(link.href);
        if (!url) return;
        event.preventDefault();
        trigger = link;
        modalElement.dataset.modulePanelKind = link.dataset.modulePanelKind || '';
        if (modalElement.dataset.modulePanelKind === 'client')
            modalElement.style.setProperty('--hn-client-panel-height', '400px');
        title.textContent = link.dataset.modulePanel || link.textContent.trim();
        frame.title = title.textContent;
        open.href = link.href;
        changed = false;
        frame.src = url.href;
        startLoading(true);
        modal.show();
    });
    frame.addEventListener('load', () => {
        resetProfileSize();
        if (frame.getAttribute('src') === 'about:blank') return;
        try {
            const doc = frame.contentDocument;
            if (!doc?.body) return;
            doc.body.classList.add('hn-panel-view');
            // Cualquier navegación dentro del panel (enlace o formulario) muestra la línea de carga.
            // Al cerrar, el panel se vacía (about:blank): eso no es una navegación del usuario.
            frame.contentWindow.addEventListener('beforeunload', () => {
                if (modalElement.classList.contains('show')) startLoading(false);
            });
            const current = new URL(frame.contentWindow.location.href);
            current.searchParams.delete('panel');
            open.href = current.href;
            if (modalElement.dataset.modulePanelKind === 'client') {
                const profile = doc.querySelector('.hn-client-profile');
                const main = profile?.closest('.hn-main');
                const heading = profile?.querySelector('h1');
                const clientName = heading?.textContent.trim();
                if (clientName) title.textContent = frame.title = clientName;
                if (main) {
                    // A POST can redirect to the ficha without preserving its query string.
                    profile.classList.add('is-embedded');
                    heading?.classList.add('visually-hidden');
                    // Measure the ficha itself. The iframe document is always at least as tall as its viewport.
                    const fitProfile = () => {
                        const padding = doc.defaultView.getComputedStyle(main);
                        const height = Math.ceil(profile.getBoundingClientRect().height
                            + parseFloat(padding.paddingTop) + parseFloat(padding.paddingBottom));
                        modalElement.style.setProperty('--hn-client-panel-height', height + 'px');
                    };
                    fitProfile();
                    if (window.ResizeObserver) {
                        profileResizeObserver = new ResizeObserver(fitProfile);
                        profileResizeObserver.observe(profile);
                    }
                }
                doc.addEventListener('keydown', event => {
                    if (event.key !== 'Escape' || event.defaultPrevented
                        || doc.querySelector('.modal.show, .dropdown-menu.show, .offcanvas.show')) return;
                    event.preventDefault();
                    modal.hide();
                });
            }
            // Keep the existing links, POST forms, anti-forgery tokens and redirects working inside the panel.
            doc.addEventListener('click', event => {
                const anchor = event.target instanceof frame.contentWindow.Element ? event.target.closest('a[href]') : null;
                if (anchor?.hasAttribute('data-module-panel-close')) { event.preventDefault(); modal.hide(); return; }
                if (!anchor || anchor.target === '_blank' || anchor.hasAttribute('download') || anchor.getAttribute('href').startsWith('#')) return;
                const url = panelUrl(anchor.href);
                if (url) anchor.href = url.href;
            }, true);
            doc.addEventListener('submit', event => {
                const form = event.target;
                if (form.method.toLowerCase() === 'post') changed = true;
                const url = panelUrl(form.action || frame.contentWindow.location.href);
                if (url) form.action = url.href;
            }, true);
        } catch { /* External pages keep their own navigation; never inspect cross-origin content. */ }
    });
    frame.addEventListener('load', () => {
        if (frame.getAttribute('src') === 'about:blank') return;
        // Después de ajustar la altura de la ficha, para que el fundido no muestre el salto.
        requestAnimationFrame(stopLoading);
    });
    modalElement.addEventListener('hide.bs.modal', event => {
        try {
            const doc = frame.contentDocument;
            if (doc && !doc.dispatchEvent(new frame.contentWindow.CustomEvent('hn:panel-closing', { cancelable: true }))) event.preventDefault();
        } catch { /* A cross-origin page cannot participate in the local close guard. */ }
    });
    modalElement.addEventListener('hidden.bs.modal', () => {
        stopLoading();
        resetProfileSize();
        delete modalElement.dataset.modulePanelKind;
        frame.src = 'about:blank';
        if (changed) window.location.reload();
        else trigger?.focus();
    });
})();
