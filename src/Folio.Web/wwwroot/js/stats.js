// Reading stats charts: minutes per day for the last 30 days (bars) and the whole year (calendar heatmap).
// One hue (blue), light to dark for more reading. Every value is also in the table view or the tooltip.
(() => {
    const data = JSON.parse(document.getElementById('stats-data').textContent);
    const NS = 'http://www.w3.org/2000/svg';
    const BAR = '#257de0', EMPTY = '#ebedf0';
    const RAMP = ['#b6d5f8', '#6aabf1', '#2370cd', '#0e3d7e'];   // sequential blue, light -> dark
    const INK = '#1f2a37', MUTED = '#6b7280', GRID = '#e5e7eb';

    const el = (name, attrs = {}, parent) => {
        const n = document.createElementNS(NS, name);
        for (const [k, v] of Object.entries(attrs)) n.setAttribute(k, v);
        parent?.appendChild(n);
        return n;
    };
    const parseDate = s => { const [y, m, d] = s.split('-').map(Number); return new Date(y, m - 1, d); };
    const key = d => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
    const fmtDate = (d, opts) => d.toLocaleDateString(undefined, opts ?? { weekday: 'short', month: 'short', day: 'numeric' });
    const duration = sec => {
        if (sec <= 0) return 'No reading';
        if (sec < 60) return 'Under a minute';
        const h = Math.floor(sec / 3600), m = Math.floor(sec % 3600 / 60);
        return h ? (m ? `${h} h ${m} min` : `${h} h`) : `${m} min`;
    };

    // ---- shared tooltip ----
    const tip = document.createElement('div');
    tip.className = 'chart-tip';
    tip.hidden = true;
    const tipValue = document.createElement('strong');
    const tipLabel = document.createElement('div');
    tip.append(tipValue, tipLabel);
    document.body.appendChild(tip);
    function showTip(target, value, label) {
        tipValue.textContent = value;
        tipLabel.textContent = label;
        tip.hidden = false;
        const r = target.getBoundingClientRect();
        const w = tip.offsetWidth, h = tip.offsetHeight;
        let left = r.left + r.width / 2 - w / 2 + scrollX;
        left = Math.max(scrollX + 8, Math.min(left, scrollX + document.documentElement.clientWidth - w - 8));
        tip.style.left = `${left}px`;
        tip.style.top = `${r.top + scrollY - h - 8}px`;
    }
    const hideTip = () => { tip.hidden = true; };
    function hover(node, value, label) {
        node.setAttribute('tabindex', '0');
        node.setAttribute('aria-label', `${label}: ${value}`);
        const on = () => { node.classList.add('hot'); showTip(node, value, label); };
        const off = () => { node.classList.remove('hot'); hideTip(); };
        node.addEventListener('pointerenter', on);
        node.addEventListener('pointerleave', off);
        node.addEventListener('focus', on);
        node.addEventListener('blur', off);
    }

    // ---- last 30 days ----
    function bars() {
        const host = document.getElementById('chart-30');
        if (!host) return;
        host.textContent = '';
        const days = data.last30Days;
        const W = Math.max(240, host.clientWidth), H = 190, left = 34, right = 6, top = 10, bottom = 24;
        const plotW = W - left - right, plotH = H - top - bottom;
        const maxMin = Math.max(...days.map(d => d.seconds / 60));
        // Round the axis up to a friendly number.
        const step = [5, 10, 15, 30, 60, 120, 240].find(s => s * 4 >= maxMin) ?? 480;
        const axisMax = Math.max(step, Math.ceil(maxMin / step) * step);
        const svg = el('svg', { viewBox: `0 0 ${W} ${H}`, width: W, height: H, role: 'img', 'aria-label': 'Minutes read per day, last 30 days' }, host);

        for (let v = 0; v <= axisMax; v += step) {
            const y = top + plotH - v / axisMax * plotH;
            el('line', { x1: left, x2: W - right, y1: y, y2: y, stroke: GRID, 'stroke-width': 1 }, svg);
            const t = el('text', { x: left - 6, y: y + 4, 'text-anchor': 'end', fill: MUTED, 'font-size': 11 }, svg);
            t.textContent = v >= 60 && v % 60 === 0 ? `${v / 60}h` : `${v}m`;
        }

        const slot = plotW / days.length;
        const bw = Math.max(3, Math.min(22, slot - 2));   // at least a 2px gap between bars
        days.forEach((d, i) => {
            const x = left + i * slot + (slot - bw) / 2;
            const minutes = d.seconds / 60;
            const h = minutes > 0 ? Math.max(2, minutes / axisMax * plotH) : 0;
            const g = el('g', { class: 'bar-hit' }, svg);
            el('rect', { x: left + i * slot, y: top, width: slot, height: plotH, fill: 'transparent' }, g); // hit area
            if (h > 0) {
                const r = Math.min(4, bw / 2, h);
                const y = top + plotH - h;
                // Rounded top, square base on the baseline.
                el('path', {
                    d: `M${x},${top + plotH} V${y + r} Q${x},${y} ${x + r},${y} H${x + bw - r} Q${x + bw},${y} ${x + bw},${y + r} V${top + plotH} Z`,
                    fill: BAR, class: 'bar',
                }, g);
            }
            const date = parseDate(d.date);
            hover(g, duration(d.seconds), fmtDate(date) + (d.pages ? ` · ${d.pages} page turns` : ''));
            if (i % 7 === (days.length - 1) % 7) {
                const last = i === days.length - 1;
                const t = el('text', { x: last ? W - right : left + i * slot + slot / 2, y: H - 6, 'text-anchor': last ? 'end' : 'middle', fill: MUTED, 'font-size': 11 }, svg);
                t.textContent = i === days.length - 1 ? 'Today' : fmtDate(date, { month: 'short', day: 'numeric' });
            }
        });
        el('line', { x1: left, x2: W - right, y1: top + plotH, y2: top + plotH, stroke: '#c9ccd1', 'stroke-width': 1 }, svg);
    }

    // ---- year heatmap ----
    function heatmap() {
        const host = document.getElementById('heatmap');
        if (!host) return;
        host.textContent = '';
        const seconds = Object.fromEntries(data.yearDays.map(d => [d.date, d]));
        const start = new Date(data.year, 0, 1), end = new Date(data.year, 11, 31);
        const today = parseDate(data.today);
        const first = new Date(start); first.setDate(first.getDate() - first.getDay()); // back to Sunday
        const gap = 2, leftPad = 28, topPad = 18;
        const weeks = Math.ceil(((end - first) / 86400000 + 1) / 7);
        // Fill the card's width, within readable limits; narrow screens scroll sideways instead.
        const cell = Math.max(10, Math.min(18, Math.floor((host.clientWidth - leftPad) / weeks) - gap));
        const W = leftPad + weeks * (cell + gap), H = topPad + 7 * (cell + gap) + 4;
        const level = min => min <= 0 ? -1 : min < 15 ? 0 : min < 30 ? 1 : min < 60 ? 2 : 3;
        const svg = el('svg', { viewBox: `0 0 ${W} ${H}`, width: W, height: H, role: 'img', 'aria-label': `Reading on each day of ${data.year}` }, host);

        ['Mon', 'Wed', 'Fri'].forEach((name, i) => {
            const t = el('text', { x: 0, y: topPad + (i * 2 + 1) * (cell + gap) + cell - 2, fill: MUTED, 'font-size': 10 }, svg);
            t.textContent = name;
        });
        let lastMonth = -1;
        for (let d = new Date(first), i = 0; d <= end; d.setDate(d.getDate() + 1), i++) {
            const week = Math.floor(i / 7), dow = d.getDay();
            if (d < start) continue;
            const x = leftPad + week * (cell + gap), y = topPad + dow * (cell + gap);
            if (d.getMonth() !== lastMonth && dow <= 6) {
                lastMonth = d.getMonth();
                const t = el('text', { x, y: 11, fill: MUTED, 'font-size': 10 }, svg);
                t.textContent = d.toLocaleDateString(undefined, { month: 'short' });
            }
            const k = key(d), entry = seconds[k];
            const lv = level((entry?.seconds ?? 0) / 60);
            const future = d > today;
            const rect = el('rect', {
                x, y, width: cell, height: cell, rx: 2,
                fill: future ? 'transparent' : lv < 0 ? EMPTY : RAMP[lv],
                stroke: future ? GRID : 'none', class: 'cell',
            }, svg);
            if (!future) hover(rect, duration(entry?.seconds ?? 0), fmtDate(new Date(d), { weekday: 'short', month: 'short', day: 'numeric', year: 'numeric' }));
        }

        const legend = document.createElement('div');
        legend.className = 'heat-legend';
        const less = document.createElement('span'); less.textContent = 'Less';
        legend.appendChild(less);
        [['None', EMPTY], ['Under 15 min', RAMP[0]], ['15–30 min', RAMP[1]], ['30–60 min', RAMP[2]], ['1 h or more', RAMP[3]]].forEach(([label, color]) => {
            const sw = document.createElement('i');
            sw.style.background = color;
            sw.title = label;
            legend.appendChild(sw);
        });
        const more = document.createElement('span'); more.textContent = 'More';
        legend.appendChild(more);
        host.parentElement.querySelector('.heat-legend')?.remove();
        host.after(legend);
        // Show the most recent weeks first on narrow screens.
        host.scrollLeft = host.scrollWidth;
    }

    bars();
    heatmap();
    let resizeTimer;
    addEventListener('resize', () => { clearTimeout(resizeTimer); resizeTimer = setTimeout(() => { bars(); heatmap(); }, 150); });

    document.getElementById('year-select')?.addEventListener('change', e => e.target.form.submit());

    document.getElementById('goal-form')?.addEventListener('submit', async e => {
        e.preventDefault();
        const value = parseInt(document.getElementById('goal-input').value, 10);
        const res = await folio.api('/api/stats/goal', {
            method: 'PUT', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ yearlyGoal: Number.isFinite(value) && value > 0 ? value : null }),
        });
        if (res.ok) location.reload();
        else alert((await res.json().catch(() => ({}))).error ?? 'Could not save the goal.');
    });
})();
