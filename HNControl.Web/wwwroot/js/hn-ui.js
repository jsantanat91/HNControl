// HN Control - UI helpers
(function () {
  const KEY = 'hn.sidebar.collapsed';

  // Nombre visible de un enlace del menú, con su contador si lo tiene: "Factibilidad (3)".
  function sideLabel(link) {
    const text = (link.querySelector('.hn-side-text') || link).textContent.trim();
    const badge = link.querySelector('.badge, .hn-side-badge')?.textContent.trim();
    return badge ? `${text} (${badge})` : text;
  }

  function applySidebarState(collapsed) {
    document.body.classList.toggle('hn-sidebar-collapsed', collapsed);
    document.querySelectorAll('[data-hn-sidebar-toggle]').forEach(btn => {
      btn.setAttribute('aria-pressed', collapsed ? 'true' : 'false');
      btn.setAttribute('aria-label', collapsed ? 'Expandir menú' : 'Compactar menú');
      // El tooltip propio sustituye al nativo del navegador.
      btn.removeAttribute('title');
    });
    // En modo iconos el texto del enlace está oculto: el nombre accesible pasa a aria-label.
    document.querySelectorAll('.hn-sidebar .hn-side-link').forEach(link => {
      if (collapsed) link.setAttribute('aria-label', sideLabel(link));
      else link.removeAttribute('aria-label');
    });
  }

  function bootSidebarToggle() {
    const toggles = document.querySelectorAll('[data-hn-sidebar-toggle]');
    if (!toggles.length) return;

    const stored = localStorage.getItem(KEY);
    applySidebarState(stored === '1');

    toggles.forEach(btn => {
      btn.addEventListener('click', () => {
        const next = !document.body.classList.contains('hn-sidebar-collapsed');
        applySidebarState(next);
        localStorage.setItem(KEY, next ? '1' : '0');
      });
    });
  }

  // Tooltips del menú compacto y de los botones de compactar.
  // El primero espera OPEN_DELAY para no aparecer al cruzar el menú de camino a otra parte;
  // mientras recorres el menú, los siguientes salen al instante y sin animación.
  function bootTooltips() {
    const OPEN_DELAY = 400;
    const WARM_MS = 400;
    const TARGETS = '.hn-sidebar .hn-side-link, .hn-sidebar .hn-side-footer .btn, [data-hn-sidebar-toggle]';
    let tip = null;
    let current = null;
    let timer = 0;
    let warmUntil = 0;

    function textFor(target) {
      if (target.matches('[data-hn-sidebar-toggle]')) return target.getAttribute('aria-label') || '';
      // Con el menú expandido el texto ya está a la vista.
      if (!document.body.classList.contains('hn-sidebar-collapsed')) return '';
      return target.matches('.hn-side-link') ? sideLabel(target) : target.textContent.trim();
    }

    function tipElement() {
      if (!tip) {
        tip = document.createElement('div');
        tip.className = 'hn-tip';
        // El botón ya lleva el mismo texto como nombre accesible.
        tip.setAttribute('aria-hidden', 'true');
        document.body.appendChild(tip);
      }
      return tip;
    }

    function show(target, instant) {
      const text = textFor(target);
      if (!text) return;
      const el = tipElement();
      const r = target.getBoundingClientRect();
      const below = !!target.closest('.hn-topbar');
      el.textContent = text;
      el.dataset.side = below ? 'bottom' : 'right';
      el.style.left = Math.round(below ? r.left + r.width / 2 : r.right + 8) + 'px';
      el.style.top = Math.round(below ? r.bottom + 6 : r.top + r.height / 2) + 'px';
      el.classList.toggle('is-instant', instant);
      el.classList.add('is-open');
      current = target;
    }

    function hide() {
      clearTimeout(timer);
      if (!current) return;
      current = null;
      warmUntil = Date.now() + WARM_MS;
      tip?.classList.remove('is-open', 'is-instant');
    }

    document.addEventListener('pointerover', e => {
      if (e.pointerType === 'touch') return;
      const target = e.target instanceof Element ? e.target.closest(TARGETS) : null;
      if (!target || target === current) return;
      clearTimeout(timer);
      if (current || Date.now() < warmUntil) show(target, true);
      else timer = setTimeout(() => show(target, false), OPEN_DELAY);
    });
    document.addEventListener('pointerout', e => {
      const target = e.target instanceof Element ? e.target.closest(TARGETS) : null;
      if (!target || target.contains(e.relatedTarget)) return;
      hide();
    });
    // Con el teclado no hay espera ni animación.
    document.addEventListener('focusin', e => {
      const target = e.target instanceof Element ? e.target.closest(TARGETS) : null;
      if (target && target.matches(':focus-visible')) { clearTimeout(timer); show(target, true); }
    });
    document.addEventListener('focusout', hide);
    document.addEventListener('pointerdown', hide);
    document.addEventListener('keydown', e => { if (e.key === 'Escape') hide(); });
    window.addEventListener('scroll', hide, true);
  }

  // Envíos POST: si el servidor tarda, el botón presionado muestra un indicador de progreso.
  // Solo es visual: no cancela, no bloquea ni modifica el envío.
  function bootSubmitBusy() {
    const FILE_ACTION = /download|export|pdf|backup|excel|csv|xlsx|zip/i; // una descarga no cambia de página
    const SAFETY_MS = 12000;

    function clear(btn) {
      btn.classList.remove('is-busy');
      btn.removeAttribute('aria-busy');
    }

    document.addEventListener('submit', e => {
      const form = e.target;
      if (e.defaultPrevented || !(form instanceof HTMLFormElement)) return;
      const submitter = e.submitter || form.querySelector('button[type="submit"], button:not([type])');
      if (!submitter || submitter.tagName !== 'BUTTON' || !submitter.classList.contains('btn')) return;
      const method = (submitter.getAttribute('formmethod') || form.getAttribute('method') || 'get').toLowerCase();
      if (method !== 'post') return;
      const target = submitter.getAttribute('formtarget') || form.getAttribute('target');
      if (target && target !== '_self') return;
      if (FILE_ACTION.test(submitter.getAttribute('formaction') || form.getAttribute('action') || '')) return;
      submitter.classList.add('is-busy');
      submitter.setAttribute('aria-busy', 'true');
      setTimeout(() => clear(submitter), SAFETY_MS);
    });
    // Al volver con el botón Atrás la página puede restaurarse tal como quedó.
    window.addEventListener('pageshow', () => document.querySelectorAll('.btn.is-busy').forEach(clear));
  }

  function boot() {
    bootSidebarToggle();
    bootTooltips();
    bootSubmitBusy();
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', boot);
  } else {
    boot();
  }
})();
