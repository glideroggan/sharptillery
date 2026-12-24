// Inline SVG charts and helpers for the report and the compare page. Every element is made with
// createElement(NS) and every text goes in with textContent, so no value from a run is read as markup.
// Each chart is drawn at its card's width in pixels (see chart()), with a narrow layout for small
// cards, so a phone gets its own labels instead of a shrunken wide chart.

const SVG_NS = 'http://www.w3.org/2000/svg';

function svgEl(tag, attrs, text) {
  const e = document.createElementNS(SVG_NS, tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v !== undefined && v !== null) e.setAttribute(k, String(v));
  }
  if (text !== undefined) e.textContent = text;
  return e;
}

function htmlEl(tag, cls, text) {
  const e = document.createElement(tag);
  if (cls) e.className = cls;
  if (text !== undefined) e.textContent = text;
  return e;
}

const readJson = (id) => JSON.parse(document.getElementById(id).textContent);

// Numbers are written the same way on every machine (12,450 and 95.9), as the terminal table writes them.
const intFormat = new Intl.NumberFormat('en-US');
const oneFormat = new Intl.NumberFormat('en-US', { minimumFractionDigits: 1, maximumFractionDigits: 1 });
const fmt = {
  int: (v) => intFormat.format(Math.round(v)),
  one: (v) => oneFormat.format(v),
  ms: (v) => oneFormat.format(v) + ' ms',
  pct: (ratio) => (ratio * 100).toFixed(2) + '%',
  // A limit as the user wrote it: 250, 12.5, 0.5
  plain: (v) => String(Number(v.toFixed(2))),
  seconds: (s) => (s >= 60 && s % 60 === 0 ? (s / 60) + ' min' : s + ' s'),
  duration: (s) => (s < 10 ? s.toFixed(1) : String(Math.round(s))) + ' s'
};

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const two = (n) => String(n).padStart(2, '0');
// The run's start in the reader's own time zone: "22 Dec 2026 14:02".
function formatStart(iso, withYear) {
  if (!iso) return '';
  const d = new Date(iso);
  if (isNaN(d)) return '';
  const day = d.getDate() + ' ' + MONTHS[d.getMonth()] + (withYear ? ' ' + d.getFullYear() : '');
  return day + ' ' + two(d.getHours()) + ':' + two(d.getMinutes());
}

// The threshold names and how their values and limits are written.
const METRIC = {
  p99: { label: 'p99', value: (v) => fmt.ms(v), limit: (l) => fmt.plain(l) + ' ms' },
  p90: { label: 'p90', value: (v) => fmt.ms(v), limit: (l) => fmt.plain(l) + ' ms' },
  errors: { label: 'errors', value: (v) => fmt.pct(v), limit: (l) => fmt.plain(l * 100) + '%' },
  avgRps: { label: 'avg rps', value: (v) => fmt.one(v), limit: (l) => fmt.plain(l) }
};
const opSign = (op) => (op === 'atLeast' ? '≥' : '≤');
const metricLabel = (m) => (METRIC[m] ? METRIC[m].label : m);
const checkValue = (c) => (c.value === null || c.value === undefined ? '—' : METRIC[c.metric].value(c.value));
const checkLimit = (c) => opSign(c.op) + ' ' + METRIC[c.metric].limit(c.limit);

// The end of a value-against-limit scale: the limit sits at 80% unless a value is further out.
const meterTop = (limit, values) => Math.max(limit / 0.8, ...values.map((v) => (v || 0) * 1.08)) || 1;

// A value-against-limit meter. Rows compared with each other pass one shared `top`, so their limit ticks
// line up and their fills can be compared; without it the meter has its own scale.
function meter(value, limit, ok, top) {
  const m = htmlEl('span', 'meter ' + (ok ? 'ok' : 'bad'));
  m.setAttribute('aria-hidden', 'true');
  const v = value || 0;
  top = top || meterTop(limit, [v]);
  const fill = htmlEl('i');
  fill.style.width = Math.min(100, (v / top) * 100).toFixed(1) + '%';
  const tick = htmlEl('b');
  tick.style.left = 'calc(' + ((limit / top) * 100).toFixed(1) + '% - 1px)';
  m.append(fill, tick);
  return m;
}

function legendItem(label, swatchClass, colour, dashed) {
  const li = htmlEl('li');
  const sw = htmlEl('span', 'sw' + (swatchClass ? ' ' + swatchClass : '') + (dashed ? ' dash' : ''));
  if (swatchClass === 'box') sw.style.background = colour; else sw.style.borderColor = colour;
  li.append(sw, document.createTextNode(label));
  return li;
}

// ---- axes and frames ----

// The axis top: the smallest 1, 2, 2.5 or 5 step that splits max into at most `ticks` parts.
function niceAxis(max, ticks) {
  if (!(max > 0)) max = 1;
  const raw = max / ticks;
  const mag = Math.pow(10, Math.floor(Math.log10(raw)));
  const step = [1, 2, 2.5, 5, 10].map((m) => m * mag).find((s) => s >= raw - 1e-12);
  return { step, top: Math.ceil(max / step - 1e-9) * step };
}

// The values 0, step, 2 step ... up to top. Each is worked out from its index and rounded, as adding the
// step up drifts (0.1 + 0.2 + 0.3 gives a 0.6000000000000001 s tick).
function steps(top, step) {
  const values = [];
  for (let i = 0; ; i++) {
    const v = Math.round(i * step * 1e6) / 1e6;
    if (v > top + step / 1000) return values;
    values.push(v);
  }
}

// Chart layouts. A chart is drawn at its card's width in pixels, one SVG unit to one pixel, so its text is
// the stylesheet's size on every screen; a fixed viewBox scaled with the card made it 5 px on a tablet and
// 20 px on a small laptop. The plot runs from l to the width less `right` (room for end labels), and from
// t (top) to b (baseline). A chart under NARROW_BELOW pixels gets the narrow layout: fewer ticks, short
// labels, fewer histogram bins.
const NARROW_BELOW = 480;
const LAYOUT = {
  latency: {
    wide: { h: 340, l: 52, right: 92, t: 30, b: 310, yTicks: 5, xTicks: 6 },
    narrow: { h: 260, l: 40, right: 46, t: 30, b: 230, yTicks: 4, xTicks: 3 }
  },
  compare: {
    wide: { h: 300, l: 52, right: 92, t: 30, b: 270, yTicks: 5, xTicks: 6 },
    narrow: { h: 240, l: 40, right: 46, t: 30, b: 210, yTicks: 4, xTicks: 3 }
  },
  histogram: {
    wide: { h: 288, l: 52, right: 12, t: 62, b: 258, yTicks: 4, rows: [14, 28, 42, 56], bins: 41, every: 5 },
    narrow: { h: 268, l: 40, right: 12, t: 72, b: 238, yTicks: 4, rows: [14, 29, 44, 59], bins: 31, every: 10 }
  },
  rps: {
    wide: { h: 220, l: 52, right: 14, t: 30, b: 190, yTicks: 4, xTicks: 6 },
    narrow: { h: 200, l: 40, right: 14, t: 30, b: 170, yTicks: 4, xTicks: 3 }
  },
  errors: {
    wide: { h: 220, l: 52, right: 84, t: 30, b: 190, yTicks: 4, xTicks: 6 },
    narrow: { h: 200, l: 40, right: 74, t: 30, b: 170, yTicks: 4, xTicks: 3 }
  }
};

// Draws a chart into `container` at the width it has, and again whenever that width changes. `draw` gets
// the empty SVG and the geometry: the layout plus w (the width), r (the plot's right edge) and narrow.
function chart(container, kind, label, draw) {
  const holder = htmlEl('div', 'plot');
  container.append(holder);
  let drawn = 0;
  const render = () => {
    const w = Math.floor(holder.clientWidth);
    if (w <= 0 || w === drawn) return;
    drawn = w;
    const narrow = w < NARROW_BELOW;
    const layout = LAYOUT[kind][narrow ? 'narrow' : 'wide'];
    const g = { ...layout, w, r: w - layout.right, narrow };
    const svg = svgEl('svg', { viewBox: `0 0 ${g.w} ${g.h}`, role: 'img', 'aria-label': label });
    draw(svg, g);
    holder.replaceChildren(svg);
  };
  render();
  if (window.ResizeObserver) new ResizeObserver(render).observe(holder);
}

// Runs of seconds that belong to one phase, in time order. A run without phases has none.
function phaseSpans(series) {
  const spans = [];
  for (const s of series) {
    const last = spans[spans.length - 1];
    if (last && last.name === s.phase) last.to = s.time + 1;
    else spans.push({ name: s.phase, from: s.time, to: s.time + 1 });
  }
  return spans.length === 1 && spans[0].name === 'default' ? [] : spans;
}

// The seconds the time charts draw. A run stops part way through its last second, so that second holds a
// fraction of the requests and looks like a collapse at the end; it is left out when it has under half the
// median second's requests. The tiles and the verdict still count it.
function chartSeconds(series) {
  if (series.length < 3) return series;
  const counts = series.map((s) => s.rps || 0).sort((a, b) => a - b);
  const median = counts[Math.floor(counts.length / 2)];
  return (series[series.length - 1].rps || 0) < median / 2 ? series.slice(0, -1) : series;
}

// Phase bands, the y grid and the time axis. Returns the scales.
function timeFrame(svg, g, span, axis, yFormat, phases, separators) {
  const x = (t) => g.l + (t / span) * (g.r - g.l);
  const y = (v) => g.b - (Math.min(v, axis.top) / axis.top) * (g.b - g.t);

  phases.forEach((p, i) => {
    const x0 = x(p.from);
    const width = Math.max(0, x(p.to) - x0 - 2);
    svg.append(svgEl('rect', { class: 'phase', x: x0, y: 4, width, height: 18, rx: 4 }));
    if (p.name.length * 6.8 + 16 <= width) {
      svg.append(svgEl('text', { class: 't-sm', x: x0 + 8, y: 17 }, p.name));
    } else if (width >= 14) {
      svg.append(svgEl('text', { class: 't-sm', x: x0 + width / 2, y: 17, 'text-anchor': 'middle' }, p.name.charAt(0)));
    }
    if (separators && i > 0) svg.append(svgEl('line', { class: 'phase-sep', x1: x0, x2: x0, y1: g.t, y2: g.b }));
  });

  for (const v of steps(axis.top, axis.step)) {
    const yy = y(v);
    svg.append(svgEl('line', { class: v === 0 ? 'base' : 'grid', x1: g.l, x2: g.r, y1: yy, y2: yy }));
    svg.append(svgEl('text', { x: g.l - 8, y: yy + 4, 'text-anchor': 'end' }, yFormat(v)));
  }

  const ticks = niceAxis(span, g.xTicks);
  for (const t of steps(span, ticks.step)) {
    svg.append(svgEl('text', { x: x(t), y: g.b + 18, 'text-anchor': 'middle' }, t === 0 ? '0' : fmt.seconds(t)));
  }
  return { x, y };
}

function polyline(svg, points, colour, extraClass) {
  if (points.length === 0) return;
  svg.append(svgEl('polyline', {
    class: 'line' + (extraClass ? ' ' + extraClass : ''),
    points: points.map(([px, py]) => px.toFixed(1) + ',' + py.toFixed(1)).join(' '),
    style: 'stroke:' + colour
  }));
}

// Labels at the right end of the plot, pushed apart so none overlaps the next, and pushed back up
// where the bottom ones would fall below the baseline. Lines that end within one label height of each
// other would get their labels in whatever order their last values fell; labels with a rank (p99 3, p90 2,
// p50 1) are put in rank order there instead, highest on top, as the percentiles run.
function endLabels(svg, g, labels) {
  const sorted = labels.filter((l) => isFinite(l.y)).sort((a, b) => a.y - b.y);
  for (let i = 0; i < sorted.length;) {
    let j = i + 1;
    while (j < sorted.length && sorted[j].y - sorted[j - 1].y < 15) j++;
    const slots = [];
    for (let k = i; k < j; k++) if (sorted[k].rank) slots.push(k);
    const ranked = slots.map((k) => sorted[k]).sort((a, b) => b.rank - a.rank);
    const ys = slots.map((k) => sorted[k].y);
    ranked.forEach((l, n) => {
      l.y = ys[n];
      sorted[slots[n]] = l;
    });
    i = j;
  }
  let previous = -Infinity;
  for (const l of sorted) {
    l.y = Math.max(l.y, previous + 15);
    previous = l.y;
  }
  let floor = g.b;
  for (let i = sorted.length - 1; i >= 0; i--) {
    sorted[i].y = Math.min(sorted[i].y, floor);
    floor = sorted[i].y - 15;
  }
  for (const l of sorted) svg.append(svgEl('text', { x: g.r + 8, y: l.y + 4, class: l.cls }, l.text));
}

// The last value of a series, for its end label.
function lastValue(series, key) {
  for (let i = series.length - 1; i >= 0; i--) {
    const v = series[i][key];
    if (v !== null && v !== undefined) return v;
  }
  return null;
}

function seriesMax(series, keys) {
  let max = 0;
  for (const s of series) for (const k of keys) if (s[k] > max) max = s[k];
  return max;
}

// Seconds whose own value is over the limit, merged into runs, for the "over limit" shading.
function overRuns(series, key, limit) {
  const runs = [];
  for (const s of series) {
    if (!(s[key] > limit)) continue;
    const last = runs[runs.length - 1];
    if (last && last.to === s.time) last.to = s.time + 1;
    else runs.push({ from: s.time, to: s.time + 1 });
  }
  return runs;
}

function emptyNote(container, text) {
  container.append(htmlEl('p', 'empty', text));
}

// ---- charts ----

// Latency percentiles per second, one line per entry of `lines`. `check` is the latency threshold check
// whose limit the chart draws, or null; when it is broken, the seconds over the limit are shaded and the
// first one is marked.
function drawLatencyChart(container, series, phases, check, lines) {
  const span = series.length ? series[series.length - 1].time + 1 : 0;
  if (span === 0) return emptyNote(container, 'No results to draw.');
  const broken = check && !check.met;
  const key = check ? check.metric + 'LatencyMs' : null;

  chart(container, 'latency', 'Latency over time', (svg, g) => {
    const max = Math.max(seriesMax(series, lines.map((l) => l.key)), check ? check.limit * 1.15 : 0);
    const axis = niceAxis(max, g.yTicks);
    const { x, y } = timeFrame(svg, g, span, axis, (v) => fmt.plain(v), phases, true);

    if (broken) {
      for (const run of overRuns(series, key, check.limit)) {
        svg.append(svgEl('rect', { class: 'over', x: x(run.from), y: g.t, width: x(run.to) - x(run.from), height: y(check.limit) - g.t }));
      }
    }

    const labels = [];
    for (const line of lines) {
      const points = series.filter((s) => s[line.key] !== null && s[line.key] !== undefined)
        .map((s) => [x(s.time + 0.5), y(s[line.key])]);
      polyline(svg, points, line.colour);
      const last = lastValue(series, line.key);
      if (last !== null) labels.push({ y: y(last), text: line.label, cls: 't-ink', rank: line.rank });
    }

    if (check) {
      const ly = y(check.limit);
      svg.append(svgEl('line', { class: 'limit', x1: g.l, x2: g.r, y1: ly, y2: ly }));
      labels.push({ y: ly, text: !g.narrow ? 'limit ' + fmt.plain(check.limit) + ' ms' : fmt.plain(check.limit), cls: 't-fail' });
    }
    endLabels(svg, g, labels);

    if (broken && check.firstOverSecond !== null && check.firstOverSecond !== undefined && check.firstOverSecond < span) {
      const second = series.find((s) => s.time === check.firstOverSecond);
      const mx = x(check.firstOverSecond + 0.5);
      svg.append(svgEl('line', { class: 'marker-line', x1: mx, x2: mx, y1: g.t, y2: g.b }));
      const text = !g.narrow && second
        ? check.firstOverSecond + ' s · ' + metricLabel(check.metric) + ' ' + Math.round(second[key]) + ' ms'
        : check.firstOverSecond + ' s';
      const width = text.length * 6.8 + 18;
      const px = Math.min(Math.max(mx - width / 2, g.l), g.r - width);
      svg.append(svgEl('rect', { class: 'pin', x: px, y: g.t + 6, width, height: 22, rx: 11 }));
      svg.append(svgEl('text', { class: 't-on', x: px + width / 2, y: g.t + 21, 'text-anchor': 'middle' }, text));
      if (second) svg.append(svgEl('circle', { class: 'marker-ring', cx: mx, cy: y(second[key]), r: 6 }));
    }
  });
}

// Places the histogram's mark labels on the rows above the plot. Each mark's line runs from just above its
// label's row down to the baseline, so a line crosses a label on its own row or any row below it. A label
// goes right of its line, else left of it, on the first of the top three rows where it touches no other
// label and no line; then the fourth row. A mark that still has no place shares one label with a mark
// under 8 units away ("p99 · limit"), both lines starting from that label's row. Marks on one spot (under
// 3 units) share a label before anything else is tried.
function placeMarkLabels(marks, g) {
  const placed = [];
  const clear = (group, row, from, to) => {
    if (from < 2 || to > g.w - 2) return false;
    for (const p of placed) {
      if (p.row === row && from < p.to + 6 && p.from < to + 6) return false;
      // A placed line on this row or above runs through this label's height.
      if (p.row <= row && p.group.some((m) => m.x >= from - 3 && m.x <= to + 3)) return false;
      // This group's lines run through a placed label on this row or below.
      if (p.row >= row && group.some((m) => m.x >= p.from - 3 && m.x <= p.to + 3)) return false;
    }
    return true;
  };
  const place = (group) => {
    const text = group.map((m) => m.text).join(' · ');
    const width = text.length * 7 + 4;
    const minX = Math.min(...group.map((m) => m.x));
    const maxX = Math.max(...group.map((m) => m.x));
    const last = g.rows.length - 1;
    const tries = [];
    for (let row = 0; row < last; row++) tries.push([row, false], [row, true]);
    tries.push([last, false], [last, true]);
    for (const [row, left] of tries) {
      const from = left ? minX - 4 - width : maxX + 4;
      if (clear(group, row, from, from + width)) {
        const label = { group, text, row, left, from, to: from + width, at: left ? minX - 4 : maxX + 4 };
        placed.push(label);
        return label;
      }
    }
    return null;
  };

  const handled = new Set();
  // Marks under 3 units apart draw as one line; labels on either side of it would read as two places
  // (p90 left of p50), so they share one label from the start.
  const sorted = [...marks].sort((a, b) => a.x - b.x);
  const same = [];
  for (const m of sorted) {
    const group = same[same.length - 1];
    if (group && m.x - group[group.length - 1].x < 3) group.push(m);
    else same.push([m]);
  }
  for (const group of same.filter((s) => s.length > 1)) {
    if (place(group)) group.forEach((m) => handled.add(m));
  }

  for (const m of sorted) {
    if (handled.has(m)) continue;
    if (place([m])) continue;
    const near = marks.filter((o) => o !== m && Math.abs(o.x - m.x) < 8)
      .sort((a, b) => Math.abs(a.x - m.x) - Math.abs(b.x - m.x))[0];
    if (near) {
      const own = placed.findIndex((p) => p.group.includes(near));
      const taken = own >= 0 ? placed.splice(own, 1)[0] : null;
      const group = (taken ? taken.group : [near]).concat(m).sort((a, b) => a.x - b.x);
      if (place(group)) {
        // The neighbour was not placed yet: it is now, inside this label.
        if (!taken) handled.add(near);
        continue;
      }
      if (taken) placed.push(taken);
    }
    // No clear place at all: the fourth row, right of the line. Only a run whose marks crowd every row
    // gets here.
    const width = m.text.length * 7 + 4;
    const row = g.rows.length - 1;
    placed.push({ group: [m], text: m.text, row, left: false, from: m.x + 4, to: m.x + 4 + width, at: m.x + 4 });
  }
  return placed;
}

// The latency histogram of the OK requests. The narrow layout folds 300 ms and up into its last bin.
function drawHistogram(container, histogram, summary, check) {
  const counts = histogram.counts;
  if (!counts.some((c) => c > 0)) return emptyNote(container, 'No OK requests to draw.');

  chart(container, 'histogram', 'Latency histogram', (svg, g) => {
    const bins = counts.slice(0, g.bins);
    for (let i = g.bins; i < counts.length; i++) bins[g.bins - 1] += counts[i];
    const axis = niceAxis(Math.max(...bins), g.yTicks);
    const step = (g.r - g.l) / bins.length;
    const y = (v) => g.b - (v / axis.top) * (g.b - g.t);
    const lastBin = bins.length - 1;
    // A latency's place on the axis; everything in the last bin sits at that bin's middle.
    const xOf = (ms) => g.l + (ms / histogram.binMs >= lastBin ? lastBin + 0.5 : ms / histogram.binMs) * step;

    for (const v of steps(axis.top, axis.step)) {
      const yy = y(v);
      svg.append(svgEl('line', { class: v === 0 ? 'base' : 'grid', x1: g.l, x2: g.r, y1: yy, y2: yy }));
      svg.append(svgEl('text', { x: g.l - 8, y: yy + 4, 'text-anchor': 'end' }, fmt.int(v)));
    }

    bins.forEach((count, i) => {
      if (count === 0) return;
      const height = Math.max(1.5, (count / axis.top) * (g.b - g.t));
      const over = check && i * histogram.binMs >= check.limit;
      svg.append(svgEl('rect', { class: over ? 'bar-over' : 'bar', x: g.l + i * step + 1, y: g.b - height, width: Math.max(1, step - 2), height, rx: 2 }));
    });

    for (let i = 0; i < lastBin; i += g.every) {
      svg.append(svgEl('text', { x: g.l + i * step, y: g.b + 18, 'text-anchor': 'middle' }, String(i * histogram.binMs)));
    }
    svg.append(svgEl('text', { x: g.l + (lastBin + 0.5) * step, y: g.b + 18, 'text-anchor': 'middle' }, lastBin * histogram.binMs + '+'));

    // Percentile marks and the limit.
    const marks = [
      { x: xOf(summary.p50LatencyMs), text: 'p50', cls: 'pmark', label: 't-ink' },
      { x: xOf(summary.p90LatencyMs), text: 'p90', cls: 'pmark', label: 't-ink' },
      { x: xOf(summary.p99LatencyMs), text: 'p99', cls: 'pmark', label: 't-ink' }
    ];
    if (check) marks.push({ x: xOf(check.limit), text: 'limit', cls: 'limit', label: 't-fail' });
    for (const label of placeMarkLabels(marks, g)) {
      const ly = g.rows[label.row];
      for (const m of label.group) svg.append(svgEl('line', { class: m.cls, x1: m.x, x2: m.x, y1: ly - 10, y2: g.b }));
      const cls = label.group.some((m) => m.label === 't-fail') ? 't-fail' : 't-ink';
      svg.append(svgEl('text', { class: cls, x: label.at, y: ly, 'text-anchor': label.left ? 'end' : 'start' }, label.text));
    }
  });
}

// Requests per second as bars.
function drawRpsChart(container, series, phases) {
  const span = series.length ? series[series.length - 1].time + 1 : 0;
  if (span === 0) return emptyNote(container, 'No results to draw.');
  chart(container, 'rps', 'Requests per second', (svg, g) => {
    const axis = niceAxis(seriesMax(series, ['rps']), g.yTicks);
    const { x, y } = timeFrame(svg, g, span, axis, fmt.int, phases, false);
    const step = (g.r - g.l) / span;
    const width = step > 4 ? step - 2 : step * 0.7;
    for (const s of series) {
      if (!(s.rps > 0)) continue;
      svg.append(svgEl('rect', { class: 'bar', x: x(s.time) + (step - width) / 2, y: y(s.rps), width, height: g.b - y(s.rps), rx: Math.min(2, width / 2) }));
    }
  });
}

// Errors per second as a share of that second's requests, a line for the whole run so far, and the
// error threshold when there is one.
function drawErrorChart(container, series, phases, check) {
  const span = series.length ? series[series.length - 1].time + 1 : 0;
  if (span === 0) return emptyNote(container, 'No results to draw.');
  let requests = 0;
  let errors = 0;
  const soFar = series.map((s) => {
    requests += s.rps;
    errors += s.rps * s.errorRatio;
    return { time: s.time, ratio: requests > 0 ? errors / requests : 0 };
  });

  chart(container, 'errors', 'Errors per second', (svg, g) => {
    const max = Math.max(seriesMax(series, ['errorRatio']), check ? check.limit * 1.5 : 0, 0.01);
    const axis = niceAxis(max, g.yTicks);
    const { x, y } = timeFrame(svg, g, span, axis, (v) => fmt.plain(v * 100) + '%', phases, false);
    const step = (g.r - g.l) / span;
    const width = step > 4 ? step - 2 : step * 0.7;
    for (const s of series) {
      if (!(s.errorRatio > 0)) continue;
      const over = check && s.errorRatio > check.limit;
      svg.append(svgEl('rect', { class: over ? 'bar-over' : 'bar-err', x: x(s.time) + (step - width) / 2, y: y(s.errorRatio), width, height: g.b - y(s.errorRatio), rx: Math.min(2, width / 2) }));
    }
    const labels = [];
    if (check) {
      const ly = y(check.limit);
      svg.append(svgEl('line', { class: 'limit', x1: g.l, x2: g.r, y1: ly, y2: ly }));
      labels.push({ y: ly, text: fmt.plain(check.limit * 100) + '% run', cls: 't-fail' });
    }
    polyline(svg, soFar.map((p) => [x(p.time + 0.5), y(p.ratio)]), 'var(--ink)');
    labels.push({ y: y(soFar[soFar.length - 1].ratio), text: 'whole run', cls: 't-ink' });
    endLabels(svg, g, labels);
  });
}

// p99 per second of two runs on one time axis, with b's p99 limit.
function drawCompareChart(container, a, b, check) {
  const span = Math.max(a.length ? a[a.length - 1].time + 1 : 0, b.length ? b[b.length - 1].time + 1 : 0);
  if (span === 0) return emptyNote(container, 'Neither run has results to draw.');
  chart(container, 'compare', 'p99 over time, a and b', (svg, g) => {
    const max = Math.max(seriesMax(a, ['p99LatencyMs']), seriesMax(b, ['p99LatencyMs']), check ? check.limit * 1.15 : 0);
    const axis = niceAxis(max, g.yTicks);
    const { x, y } = timeFrame(svg, g, span, axis, (v) => fmt.plain(v), [], false);
    const labels = [];
    for (const [name, run, colour] of [['a', a, 'var(--s-a)'], ['b', b, 'var(--s-b)']]) {
      polyline(svg, run.filter((s) => s.p99LatencyMs !== null && s.p99LatencyMs !== undefined)
        .map((s) => [x(s.time + 0.5), y(s.p99LatencyMs)]), colour);
      const last = lastValue(run, 'p99LatencyMs');
      if (last !== null) labels.push({ y: y(last), text: name, cls: 't-ink' });
    }
    if (check) {
      const ly = y(check.limit);
      svg.append(svgEl('line', { class: 'limit', x1: g.l, x2: g.r, y1: ly, y2: ly }));
      labels.push({ y: ly, text: !g.narrow ? 'limit ' + fmt.plain(check.limit) + ' ms' : fmt.plain(check.limit), cls: 't-fail' });
    }
    endLabels(svg, g, labels);
  });
}
