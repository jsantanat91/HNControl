// HN Control - Chart.js theme helpers (2026 refresh)
(function () {
  if (!window.Chart) return;

  function cssVar(name, fallback) {
    try {
      const v = getComputedStyle(document.documentElement).getPropertyValue(name).trim();
      return v || fallback;
    } catch { return fallback; }
  }

  function hexToRgba(hex, alpha) {
    const h = (hex || "").trim();
    if (!h) return `rgba(37,99,235,${alpha})`;
    // supports #rgb or #rrggbb
    const raw = h.startsWith("#") ? h.slice(1) : h;
    const full = raw.length === 3 ? raw.split("").map(c => c + c).join("") : raw;
    const int = parseInt(full, 16);
    const r = (int >> 16) & 255;
    const g = (int >> 8) & 255;
    const b = int & 255;
    return `rgba(${r},${g},${b},${alpha})`;
  }

  const palette = [
    cssVar("--hn-blue", "#2563eb"),
    cssVar("--hn-cyan", "#06b6d4"),
    cssVar("--hn-purple", "#7c3aed"),
    cssVar("--hn-green", "#22c55e"),
    cssVar("--hn-amber", "#f59e0b"),
  ];

  const primary = palette[0];
  const grid = "rgba(30,41,51,.10)";

  Chart.defaults.font.family = '"Barlow", system-ui, -apple-system, "Segoe UI", Roboto, Arial, sans-serif';
  Chart.defaults.color = cssVar("--hn-muted", "#64748b");
  Chart.defaults.borderColor = grid;

  Chart.defaults.interaction.mode = "index";
  Chart.defaults.interaction.intersect = false;

  Chart.defaults.plugins.legend.position = "bottom";
  Chart.defaults.plugins.legend.labels.usePointStyle = true;
  Chart.defaults.plugins.legend.labels.boxWidth = 8;
  Chart.defaults.plugins.legend.labels.boxHeight = 8;
  Chart.defaults.plugins.tooltip.padding = 10;

  // Movimiento: Chart.js trae 1 s de entrada y 400 ms en tooltips y resaltado.
  // La entrada se dibuja en el hilo principal justo mientras la página termina de cargar y crea las demás
  // gráficas: ahí es donde se pierden cuadros. Además son datos para leer, así que aparecen ya dibujados.
  // El tooltip y el resaltado se animan solo al pasar el ratón, con la página en reposo.
  Chart.defaults.animation.duration = 0;
  const tooltip = Chart.defaults.plugins.tooltip;
  if (tooltip.animation) tooltip.animation.duration = 120;
  if (tooltip.animations && tooltip.animations.opacity) tooltip.animations.opacity.duration = 120;
  if (Chart.defaults.transitions.active) Chart.defaults.transitions.active.animation.duration = 120;
  if (window.matchMedia && window.matchMedia("(prefers-reduced-motion: reduce)").matches) {
    Chart.defaults.animation = false;
  }

  // line defaults
  Chart.defaults.elements.line.borderWidth = 2;
  Chart.defaults.elements.line.tension = 0.35;
  Chart.defaults.elements.line.borderColor = primary;
  Chart.defaults.elements.line.backgroundColor = hexToRgba(primary, 0.12);
  Chart.defaults.elements.point.radius = 0;
  Chart.defaults.elements.point.hoverRadius = 4;

  // bar defaults
  Chart.defaults.datasets.bar.borderRadius = 2;
  Chart.defaults.datasets.bar.borderSkipped = false;

  // doughnut defaults
  Chart.defaults.datasets.doughnut.borderWidth = 0;
  Chart.defaults.datasets.pie.borderWidth = 0;

  function decorate(config) {
    if (!config) return config;

    config.options = config.options || {};
    // IMPORTANT: no forzamos maintainAspectRatio=false porque puede provocar un loop de ResizeObserver
    // (canvas creciendo “al infinito”) cuando el contenedor no tiene altura fija.
    // Dejamos el default de Chart.js (true) y solo aplicamos un aspectRatio razonable si no existe.
    config.options.responsive = config.options.responsive ?? true;
    config.options.maintainAspectRatio = config.options.maintainAspectRatio ?? true;

    if (config.options.aspectRatio == null) {
      // Un poco más “wide” para que no se vea gigante en pantallas grandes.
      // (más ratio = menos altura)
      if (config.type === 'line') config.options.aspectRatio = 2.8;
      else if (config.type === 'bar') config.options.aspectRatio = 2.4;
      else if (config.type === 'doughnut' || config.type === 'pie') config.options.aspectRatio = 1.9;
      else config.options.aspectRatio = 2.2;
    }

    // tidy scales
    const scales = (config.options.scales = config.options.scales || {});
    for (const k of Object.keys(scales)) {
      const s = scales[k] || (scales[k] = {});
      s.grid = s.grid || {};
      s.grid.color = s.grid.color || grid;
      s.ticks = s.ticks || {};
      s.ticks.maxTicksLimit = s.ticks.maxTicksLimit || 8;
    }

    // dataset colors
    if (config.data && Array.isArray(config.data.datasets)) {
      config.data.datasets.forEach((ds, i) => {
        const c = palette[i % palette.length];
        if (!ds.borderColor) ds.borderColor = c;
        if (!ds.backgroundColor) {
          ds.backgroundColor = (config.type === "line")
            ? hexToRgba(c, 0.12)
            : hexToRgba(c, 0.18);
        }
        if (config.type === "line") {
          ds.fill = ds.fill ?? true;
          ds.pointRadius = ds.pointRadius ?? 0;
          ds.pointHoverRadius = ds.pointHoverRadius ?? 4;
          ds.borderWidth = ds.borderWidth ?? 2;
        }
      });
    }

    return config;
  }

  window.hnCharts = { decorate, palette, hexToRgba };
})();