export const timeZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone;

export const close = menu => { menu.open = false; };

export const show = id => document.getElementById(id)?.scrollIntoView({ block: 'nearest' });

export function start() {
    // A menu closes when something else is clicked, or with Escape
    const closeMenus = except => document.querySelectorAll('details.menu[open]').forEach(m => { if (!m.contains(except)) m.open = false; });
    document.addEventListener('click', e => closeMenus(e.target));
    // What was chosen in it, or what is wrong with it, is behind it.  Unless it says what is wrong itself, and closes when nothing is
    document.addEventListener('submit', e => closeMenus('closesItself' in e.target.dataset ? e.target : null));
    document.addEventListener('keydown', e => {
        if (e.key === 'Escape') closeMenus(null);
        // The arrow keys move through the tree, so they shouldn't scroll it too
        if (e.target.classList?.contains('tree') && ['ArrowUp', 'ArrowDown', 'Home', 'End'].includes(e.key)) e.preventDefault();
    });

    startTooltips();

    // The bar between the tree and the tabs
    const bar = document.querySelector('.splitter');
    const tree = document.querySelector('.tree-pane');
    bar?.addEventListener('pointerdown', e => {
        bar.setPointerCapture(e.pointerId);
        const move = m => { tree.style.width = Math.min(Math.max(m.clientX, 160), window.innerWidth - 240) + 'px'; };
        bar.addEventListener('pointermove', move);
        bar.addEventListener('lostpointercapture', () => bar.removeEventListener('pointermove', move), { once: true });
    });
}

// The browser keeps the focus in a modal dialog, and puts it back where it was when that is closed.  Not if it was taken off the page first
export function openDialog(dialog) {
    const from = document.activeElement;
    dialog.addEventListener('cancel', e => e.preventDefault()); // Escape: the page takes it off
    dialog.showModal();
    return {
        close: () => {
            if (dialog.isConnected) dialog.close();
            else if (from?.isConnected && document.activeElement === document.body) from.focus();
        }
    };
}

// The browser closes a popover when something else is clicked or with Escape, and puts the focus back where it was
export function openPopup(popup, menu, under, x, y) {
    if (!popup?.isConnected) return;
    popup.addEventListener('toggle', e => { if (e.newState === 'closed') menu.invokeMethodAsync('ClosedAsync').catch(() => { /* It is off the page already */ }); });
    popup.showPopover();
    const button = under && document.getElementById(under)?.getBoundingClientRect();
    const size = popup.getBoundingClientRect();
    const within = (at, length, space) => Math.max(4, Math.min(at, space - length - 4)) + 'px';
    popup.style.left = within(button ? button.left : x, size.width, window.innerWidth);
    // Above the button if there is only room there
    const isAbove = button && button.bottom + size.height > window.innerHeight - 4 && button.top - size.height >= 4;
    popup.style.top = within(isAbove ? button.top - size.height : button ? button.bottom : y, size.height, window.innerHeight);
    popup.querySelector('input:not([type=checkbox]), button')?.focus();
}

export const closePopup = popup => { if (popup?.matches(':popover-open')) popup.hidePopover(); };

// Right-click filters by a cell.  The browser's own menu is still there with Shift, or for text that is selected
export function watchCells(element, grid) {
    watchHeadings(element, grid);
    element.addEventListener('contextmenu', e => {
        const cell = e.target.closest('tbody[data-view] > tr > td');
        if (!cell || e.shiftKey || !getSelection().isCollapsed) return;
        const row = cell.parentElement;
        if (!cell.closest('table').tHead.rows[0].cells[cell.cellIndex]?.querySelector('.filter')) return;
        e.preventDefault();
        grid.invokeMethodAsync('OpenCellMenu', row.parentElement.dataset.view, row.sectionRowIndex, cell.cellIndex, e.clientX, e.clientY).catch(() => { /* It was closed */ });
    });
}

// The widths of a grid's columns and which are frozen.  They are rules in a style sheet, so that they are right for rows that are added later
const gridSheets = new WeakMap();
let gridCount = 0;

export function layOut(element, widths, frozen) {
    if (!element?.isConnected) return;
    let grid = gridSheets.get(element);
    if (!grid) {
        gridSheets.set(element, grid = { id: `g${++gridCount}`, sheet: new CSSStyleSheet(), observer: new ResizeObserver(() => { if (element.isConnected) draw(element); }) });
        element.dataset.grid = grid.id;
    }
    grid.widths = widths;
    grid.frozen = frozen;
    draw(element);
    // What is frozen starts where the ones before it end, and that depends on what is in them
    grid.observer.disconnect();
    const headings = frozen > 0 ? element.querySelectorAll(':scope > .table > table > thead > tr > th') : [];
    for (let i = 0; i < frozen && i < headings.length; i++) grid.observer.observe(headings[i]);
    const box = element.querySelector(':scope > .table');
    if (box && frozen > 0) grid.observer.observe(box);
}

function draw(element) {
    const { id, sheet, widths, frozen } = gridSheets.get(element);
    // Only while it is on the page
    document.adoptedStyleSheets = [...document.adoptedStyleSheets.filter(s => s !== sheet && !(s.owner && !s.owner.deref()?.isConnected)), sheet];
    sheet.owner = new WeakRef(element);
    const table = `.grid[data-grid=${id}] > .table > table`;
    const cells = i => `${table} > * > tr > :nth-child(${i + 1})`;
    const rules = widths.flatMap((w, i) => w ? [`${cells(i)} { box-sizing: border-box; width: ${w}px; min-width: ${w}px; max-width: ${w}px; }`] : []);
    sheet.replaceSync(rules.join('\n'));
    const box = element.querySelector(':scope > .table');
    const headings = box ? [...box.querySelectorAll(':scope > table > thead > tr > th')].slice(0, frozen) : [];
    const sizes = headings.map(h => h.getBoundingClientRect().width);
    // There has to be room left to see the others
    if (sizes.reduce((a, b) => a + b, 0) > box?.clientWidth * .75) return;
    let left = 0;
    sizes.forEach((size, i) => {
        rules.push(`${cells(i)} { position: sticky; left: ${left}px; z-index: 1; }`, `${table} > thead > tr > :nth-child(${i + 1}) { z-index: 3; }`,
            // Under the colour of a cell that has one
            `:where(${cells(i)}) { background-color: var(--grid-back); }`);
        left += size;
    });
    if (sizes.length) rules.push(`${cells(sizes.length - 1)} { border-right: 2px solid var(--fore); }`);
    sheet.replaceSync(rules.join('\n'));
}

// Dragging the edge of a heading makes its column wider or narrower, and dragging the heading moves it
function watchHeadings(element, grid) {
    const call = (...args) => grid.invokeMethodAsync(...args).catch(() => { /* It was closed */ });
    const headingOf = e => {
        const th = e.target.closest('thead > tr[data-view] > th');
        return th?.closest('.grid') === element ? th : null;
    };
    const widthsOf = th => gridSheets.get(element)?.widths ?? Array(th.parentElement.cells.length).fill(null);

    element.addEventListener('dblclick', e => {
        const th = headingOf(e);
        if (th && e.target.closest('.resize')) call('ResizeColumn', th.parentElement.dataset.view, th.cellIndex, 0);
    });

    element.addEventListener('pointerdown', e => {
        const th = headingOf(e);
        if (!th || e.button !== 0) return;
        const handle = e.target.closest('.resize');
        const sort = e.target.closest('.sort');
        if (handle) {
            e.preventDefault();
            const view = th.parentElement.dataset.view;
            const column = th.cellIndex;
            const before = widthsOf(th);
            const start = th.getBoundingClientRect().width;
            let width = 0;
            follow(handle, e, m => {
                width = Math.round(Math.min(Math.max(start + m.clientX - e.clientX, 30), 2000));
                layOut(element, before.map((w, i) => i === column ? width : w), gridSheets.get(element)?.frozen ?? 0);
            }, done => {
                if (!width) return;
                if (done) call('ResizeColumn', view, column, width);
                else layOut(element, before, gridSheets.get(element).frozen);
            });
        } else if (sort && e.pointerType !== 'touch') { // A touch scrolls the grid
            const row = th.parentElement;
            const view = row.dataset.view;
            const from = th.cellIndex;
            let over = null;
            let isDragging = false;
            const mark = to => {
                over?.classList.remove('drop-before', 'drop-after');
                over = to;
                over?.classList.add(over.cellIndex < from ? 'drop-before' : 'drop-after');
            };
            follow(sort, e, m => {
                if (!isDragging && Math.abs(m.clientX - e.clientX) < 8) return;
                isDragging = true;
                th.classList.add('dragging');
                const to = [...row.cells].find(c => { const box = c.getBoundingClientRect(); return m.clientX >= box.left && m.clientX < box.right; });
                mark(to && to !== th ? to : null);
            }, done => {
                const to = over?.cellIndex;
                mark(null);
                th.classList.remove('dragging');
                if (!isDragging) return;
                // It isn't a click on the heading, which would sort by it
                const stop = c => { c.stopPropagation(); c.preventDefault(); };
                const allow = () => window.removeEventListener('click', stop, { capture: true });
                window.addEventListener('click', stop, { capture: true, once: true });
                if (done) setTimeout(allow);
                else {
                    // With Escape the button is still down, and the click comes when it is let go
                    window.addEventListener('pointerup', () => setTimeout(allow), { capture: true, once: true });
                    window.addEventListener('pointerdown', allow, { capture: true, once: true });
                }
                if (done && to !== undefined) call('MoveColumn', view, from, to);
            });
        }
    });
}

// Calls move until the button is let go, and then end: with false if it was cancelled, or with Escape
function follow(element, from, move, end) {
    element.setPointerCapture(from.pointerId);
    const finish = done => {
        element.removeEventListener('pointermove', move);
        element.removeEventListener('pointerup', up);
        element.removeEventListener('pointercancel', cancel);
        document.removeEventListener('keydown', key, true);
        end(done);
    };
    const up = () => finish(true);
    const cancel = () => finish(false);
    const key = e => { if (e.key === 'Escape') { e.stopPropagation(); finish(false); } };
    element.addEventListener('pointermove', move);
    element.addEventListener('pointerup', up);
    element.addEventListener('pointercancel', cancel);
    document.addEventListener('keydown', key, true);
}

// What to call for each report on the page
const reports = new WeakMap();

// Charts are drawn on the server for the space there is and the screen's pixels: see ChartSpace
export function watchSize(element, report) {
    const read = () => ({ width: element.clientWidth, pixelRatio: window.devicePixelRatio, isNarrow: matchMedia('(max-width: 1300px)').matches });
    let last = read();
    let timer;
    reports.set(element, report);
    const observer = new ResizeObserver(() => {
        clearTimeout(timer);
        if (!element.isConnected) return observer.disconnect();
        timer = setTimeout(() => {
            const now = read();
            if (now.width === 0 || JSON.stringify(now) === JSON.stringify(last)) return;
            last = now;
            report.invokeMethodAsync('ResizedAsync', now).catch(() => observer.disconnect()); // The report was closed
        }, 250);
    });
    observer.observe(element);
    return last;
}

// The colours of a report's cells.  The page's security policy doesn't allow styles in it, only rules in a style sheet.
const sheet = new CSSStyleSheet();
document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];

export function addColors(colors) {
    for (const color of colors.filter(c => /^[0-9A-F]{6}$/.test(c))) {
        sheet.insertRule(`.b-${color} { background-color: #${color}; }`);
        sheet.insertRule(`.f-${color}, .f-${color} .link { color: #${color}; }`);
    }
}

// Settings of this browser.  It can be set not to keep any
export function remember(name, value) {
    try { localStorage.setItem(name, JSON.stringify(value)); } catch { /* Only for now, then */ }
}
export function recall(name) {
    try {
        const value = JSON.parse(localStorage.getItem(name));
        return Array.isArray(value) && value.every(Number.isInteger) ? value : null;
    } catch { return null; }
}

// The layouts of grids, with the one that was changed last at the end.  They are together so that the oldest can go
const layouts = 'grid-layouts';
const maxLayouts = 200;
const readLayouts = () => {
    try {
        const all = JSON.parse(localStorage.getItem(layouts));
        return all && typeof all === 'object' && !Array.isArray(all) ? all : {};
    } catch { return {}; }
};
export const recallLayouts = () => new TextEncoder().encode(JSON.stringify(readLayouts()));
export function rememberLayout(name, layout) {
    const all = readLayouts();
    delete all[name];
    if (layout) all[name] = JSON.parse(layout);
    let kept = Object.entries(all).slice(-maxLayouts);
    while (kept.length > 1 && JSON.stringify(kept).length > 500000) kept = kept.slice(1);
    try { localStorage.setItem(layouts, JSON.stringify(Object.fromEntries(kept))); } catch { /* Only for now, then */ }
}

export const back = () => { history.back(); };

export const openLink = address => { window.open(address, '_blank', 'noopener,noreferrer'); };

// Browsers allow it for a few seconds after a click
export async function copy(stream) {
    const text = new TextDecoder().decode(await stream.arrayBuffer());
    try {
        await navigator.clipboard.writeText(text);
        return true;
    } catch { return false; }
}

export async function download(name, stream) {
    const url = URL.createObjectURL(new Blob([await stream.arrayBuffer()]));
    const link = document.createElement('a');
    link.href = url;
    link.download = name;
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 10000);
}

// Charts are images.  What is at each place on one is in its data-points: see ReportChartPoints.
const maxRows = 20;
const pointsOf = new WeakMap();

function startTooltips() {
    const element = (parent, name, text) => {
        const e = parent.appendChild(document.createElement('div'));
        e.className = name;
        if (text !== undefined) e.textContent = text;
        return e;
    };
    const tip = element(document.body, 'tip');
    const line = element(document.body, 'tip-line');
    let pointed = null; // The image whose cursor says that what is pointed at can be opened
    const hide = () => {
        tip.hidden = line.hidden = true;
        pointed?.classList.remove('opens');
        pointed = null;
    };
    hide();

    const read = image => {
        const text = image.dataset.points;
        if (pointsOf.get(image)?.text !== text) {
            const points = JSON.parse(text);
            // The points that open something: those with an id.  y is their top
            const opens = points.pie
                ? points.pie.slices.flatMap((s, on) => {
                    if (s.id === undefined) return [];
                    const [angle, distance] = [(s.start + s.end) * Math.PI / 360, (points.pie.innerRadius + points.pie.radius) / 2];
                    return [{ rows: points.pie.slices, on, group: s, atX: points.pie.centerX + Math.cos(angle) * distance, top: points.pie.centerY + Math.sin(angle) * distance }];
                })
                : points.groups.flatMap(group => group.points
                    .flatMap((p, on) => p.id === undefined ? [] : [{ rows: group.points, on, group, label: group.label, x: group.x, atX: group.x, top: p.top, bottom: p.bottom }])
                    .sort((a, b) => a.top - b.top));
            pointsOf.set(image, { text, points, opens, at: -1 });
        }
        return pointsOf.get(image);
    };

    const away = (p, y) => y < p.top ? p.top - y : y > p.bottom ? y - p.bottom : 0;
    const near = 10;

    // The rows for a place on the chart, and which of them it is on
    const find = ({ points, opens }, x, y) => {
        if (points.pie) {
            const pie = points.pie;
            const [dx, dy] = [x - pie.centerX, y - pie.centerY];
            const distance = Math.hypot(dx, dy);
            if (distance > pie.radius || distance < pie.innerRadius) return null;
            const angle = (Math.atan2(dy, dx) * 180 / Math.PI + 360) % 360;
            const on = pie.slices.findIndex(s => angle >= s.start && angle < s.end);
            return on < 0 ? null : { rows: pie.slices, on };
        }
        // First, a point to open.  There can be others closer that don't, such as a line behind it
        let [best, least] = [null, near];
        for (const p of opens) {
            const distance = Math.hypot(p.atX - x, away(p, y));
            if (distance < least) [best, least] = [p, distance];
        }
        if (best) return best;
        if (points.groups.length === 0) return null;
        const group = points.groups.reduce((best, g) => Math.abs(g.x - x) < Math.abs(best.x - x) ? g : best);
        if (Math.abs(group.x - x) > points.width / 20) return null;
        const on = group.points.reduce((best, p, i) => away(p, y) < away(group.points[best], y) ? i : best, 0);
        return { rows: group.points, on, label: group.label, x: group.x };
    };

    // What is at the pointer, and the number of what it opens if it does
    const at = e => {
        const image = e.target.closest?.('img[data-points]');
        if (!image) return null;
        const all = read(image);
        const box = image.getBoundingClientRect();
        const scale = box.width / all.points.width;
        const y = (e.clientY - box.top) / scale;
        const found = find(all, (e.clientX - box.left) / scale, y);
        if (!found) return null;
        const row = found.rows[found.on];
        // The space above a bar isn't the bar.  A line can be pointed at from anywhere above or below it
        const id = !all.points.pie && row.top !== row.bottom && away(row, y) > near ? undefined : row.id;
        return { image, found, id };
    };
    const show = e => {
        const pointer = at(e);
        if (!pointer) return hide();
        tip.ariaLive = 'off';
        display(pointer, e.clientX, e.clientY);
    };
    const display = ({ image, found, id }, clientX, clientY) => {
        const points = read(image).points;
        const box = image.getBoundingClientRect();
        const scale = box.width / points.width;
        if (pointed !== image) pointed?.classList.remove('opens');
        pointed = image;
        image.classList.toggle('opens', id !== undefined);

        if (!tip.isConnected || tip.parentNode === document.body) document.querySelector('.app')?.append(tip, line); // It has the theme's colours
        tip.replaceChildren();
        if (found.label) element(tip, 'bold', found.label);
        // With a lot of series, the ones around the one pointed at
        const first = Math.max(0, Math.min(found.on - maxRows / 2, found.rows.length - maxRows));
        found.rows.slice(first, first + maxRows).forEach((r, i) => {
            const row = element(tip, 'tip-row' + (first + i === found.on ? ' on' : ''));
            element(row, 'key').style.backgroundColor = points.colors[r.series];
            element(row, 'name', points.names[r.series]);
            element(row, 'value', r.value);
        });
        if (found.rows.length > maxRows) element(tip, 'more', `${maxRows} of ${found.rows.length} shown`);
        if (id !== undefined) element(tip, 'more', tip.ariaLive === 'polite' ? 'Press Enter to open' : 'Click to open');
        tip.hidden = false;
        const { width, height } = tip.getBoundingClientRect();
        tip.style.left = (clientX + 15 + width > innerWidth ? Math.max(0, clientX - 15 - width) : clientX + 15) + 'px';
        tip.style.top = Math.max(0, Math.min(clientY + 15, innerHeight - height)) + 'px';

        line.hidden = found.x === undefined;
        if (!line.hidden) {
            line.style.left = box.left + found.x * scale + 'px';
            line.style.top = box.top + 'px';
            line.style.height = box.height + 'px';
        }
    };
    const open = (image, id) => {
        hide();
        reports.get(image.closest('.report'))?.invokeMethodAsync('OpenPointAsync', image.dataset.chart, id).catch(() => { }); // The page is closing
    };
    document.addEventListener('click', e => {
        const pointer = at(e);
        if (pointer?.id !== undefined) open(pointer.image, pointer.id);
    });
    // Left and right go through the times, and up and down through what there is at one
    document.addEventListener('keydown', e => {
        if (!e.target.matches?.('img[data-chart]') || e.ctrlKey || e.altKey || e.metaKey) return;
        const image = e.target;
        const all = read(image);
        const { opens } = all;
        const last = opens[all.at];
        if (e.key === 'Escape') {
            hide();
            return;
        }
        if (e.key === 'Enter' || e.key === ' ') {
            e.preventDefault();
            if (last) open(image, last.rows[last.on].id);
            return;
        }
        const [forward, back] = [e.key === 'ArrowRight' || e.key === 'ArrowDown', e.key === 'ArrowLeft' || e.key === 'ArrowUp'];
        if (!forward && !back) return;
        e.preventDefault();
        const withinGroup = !all.points.pie && (e.key === 'ArrowUp' || e.key === 'ArrowDown');
        if (!last) {
            all.at = forward ? 0 : opens.length - 1;
        } else {
            const step = forward ? 1 : -1;
            let next = all.at + step;
            if (withinGroup) {
                if (opens[next]?.group !== last.group) next = all.at;
            } else {
                while (opens[next]?.group === last.group) next += step;
                // The first of them, whichever way it was come to
                while (step < 0 && opens[next - 1] && opens[next - 1].group === opens[next]?.group) next--;
            }
            if (opens[next]) all.at = next;
        }
        const found = opens[all.at];
        const box = image.getBoundingClientRect();
        const scale = box.width / all.points.width;
        tip.ariaLive = 'polite';
        display({ image, found, id: found.rows[found.on].id }, box.left + found.atX * scale, box.top + found.top * scale);
    });
    document.addEventListener('focusout', e => { if (e.target.matches?.('img[data-chart]')) hide(); });
    document.addEventListener('pointermove', show);
    document.addEventListener('pointerdown', show);
    document.addEventListener('pointerleave', hide);
    document.addEventListener('scroll', hide, true);
    // The chart can go while it is pointed at
    new MutationObserver(() => { if (!tip.hidden && !document.querySelector('img[data-points]:is(:hover, :focus)')) hide(); }).observe(document.querySelector('main') ?? document.body, { childList: true, subtree: true });
}

// A query plan or a deadlock: an image of it, that is zoomed by changing its size, in an element that scrolls.  What is where is asked of view.
export function graph(container, view) {
    const element = container.querySelector('.graph');
    const slider = container.querySelector('input[type=range]');
    const percent = container.querySelector('output.zoom');
    const image = element.querySelector('img');
    const [minZoom, maxZoom, step] = [0.1, 8, 1.2];
    let size = { width: 1, height: 1 };
    let zoom = 1;
    let start = null; // How to begin, until there is room to
    const stopping = new AbortController();
    const on = (target, name, handler, options) => target.addEventListener(name, handler, { signal: stopping.signal, ...options });
    const call = (name, ...values) => view.invokeMethodAsync(name, ...values).catch(() => null); // The page is closing

    const setZoom = (value, x = element.clientWidth / 2, y = element.clientHeight / 2) => {
        value = Math.min(Math.max(value, minZoom), maxZoom);
        // What is at x, y stays there
        const [left, top] = [(element.scrollLeft + x) / zoom, (element.scrollTop + y) / zoom];
        zoom = value;
        image.width = Math.round(size.width * zoom);
        image.height = Math.round(size.height * zoom);
        element.scrollLeft = left * zoom - x;
        element.scrollTop = top * zoom - y;
        // As in the Windows app, each step multiplies the zoom.  Otherwise everything under 100% would be at the very start
        slider.value = Math.round(100 * Math.log(zoom / minZoom) / Math.log(maxZoom / minZoom));
        percent.value = slider.ariaValueText = Math.round(zoom * 100) + '%';
    };
    const fitting = most => Math.min(most, element.clientWidth / size.width, element.clientHeight / size.height);
    const centre = (x, y) => {
        // Only if it isn't in view already
        const [left, top] = [x * zoom - element.scrollLeft, y * zoom - element.scrollTop];
        if (left < 60 || left > element.clientWidth - 60) element.scrollLeft = x * zoom - element.clientWidth / 2;
        if (top < 40 || top > element.clientHeight - 40) element.scrollTop = y * zoom - element.clientHeight / 2;
    };
    const begin = () => {
        if (!start || element.clientWidth === 0) return;
        setZoom(start.fitAll ? fitting(1) : 1);
        element.scrollLeft = 0;
        element.scrollTop = start.centreY * zoom - element.clientHeight / 2;
        start = null;
    };
    const observer = new ResizeObserver(begin);
    observer.observe(element);

    // Where on the graph the pointer is
    const at = e => {
        const box = image.getBoundingClientRect();
        return [(e.clientX - box.left) / zoom, (e.clientY - box.top) / zoom];
    };

    const tip = document.createElement('div');
    tip.className = 'tip graph-tip';
    tip.hidden = true;
    element.append(tip);
    const add = (parent, tag, name, text) => {
        const e = parent.appendChild(document.createElement(tag));
        e.className = name;
        e.textContent = text;
    };
    let pointer = null; // The last place it was
    let bounds = null; // What the tooltip is about
    let asking = false;
    const hide = () => { tip.hidden = true; bounds = null; };
    const place = () => {
        const { width, height } = tip.getBoundingClientRect();
        tip.style.left = (pointer.clientX + 15 + width > innerWidth ? Math.max(0, pointer.clientX - 15 - width) : pointer.clientX + 15) + 'px';
        tip.style.top = Math.max(0, Math.min(pointer.clientY + 15, innerHeight - height)) + 'px';
    };
    const point = async () => {
        if (asking) return;
        asking = true;
        try {
            while (pointer) {
                const asked = pointer;
                const [x, y] = at(asked);
                if (bounds && x >= bounds[0] && y >= bounds[1] && x <= bounds[2] && y <= bounds[3]) return place();
                const found = await call('Tip', x, y);
                if (!pointer) return hide();
                if (found) {
                    bounds = found.bounds;
                    tip.replaceChildren();
                    add(tip, 'div', 'bold', found.title);
                    if (found.subtitle) add(tip, 'div', 'faint', found.subtitle);
                    if (found.description) add(tip, 'p', 'faint', found.description);
                    const table = tip.appendChild(document.createElement('table'));
                    for (const row of found.rows) {
                        const line = table.appendChild(document.createElement('tr'));
                        add(line, 'th', '', row.label);
                        add(line, 'td', row.level ?? '', row.value);
                    }
                    tip.hidden = false;
                    place();
                } else hide();
                if (pointer === asked) return;
            }
        } finally { asking = false; }
    };

    let drag = null;
    on(element, 'pointerdown', e => {
        // Not on the scroll bars
        const box = element.getBoundingClientRect();
        if (e.button !== 0 || e.clientX > box.left + element.clientWidth || e.clientY > box.top + element.clientHeight) return;
        drag = { x: e.clientX, y: e.clientY, left: element.scrollLeft, top: element.scrollTop, moved: false };
        element.setPointerCapture(e.pointerId);
    });
    on(element, 'pointermove', e => {
        if (drag) {
            const [dx, dy] = [e.clientX - drag.x, e.clientY - drag.y];
            if (!drag.moved && Math.hypot(dx, dy) < 5) return;
            drag.moved = true;
            pointer = null;
            hide();
            element.classList.add('moving');
            element.scrollLeft = drag.left - dx;
            element.scrollTop = drag.top - dy;
            return;
        }
        pointer = e;
        point();
    });
    on(element, 'pointerup', e => {
        if (drag && !drag.moved) call('ClickAsync', ...at(e));
        drag = null;
        element.classList.remove('moving');
    });
    on(element, 'pointercancel', () => { drag = null; element.classList.remove('moving'); });
    on(element, 'pointerleave', () => { pointer = null; hide(); });
    on(element, 'scroll', hide);
    on(element, 'wheel', e => {
        e.preventDefault();
        if (e.deltaY === 0) return;
        const box = element.getBoundingClientRect();
        setZoom(e.deltaY < 0 ? zoom * step : zoom / step, e.clientX - box.left, e.clientY - box.top);
    }, { passive: false });

    const actions = {
        in: () => setZoom(zoom * step),
        out: () => setZoom(zoom / step),
        fit: () => setZoom(fitting(1.25)),
        actual: () => setZoom(1)
    };
    const keys = { '+': 'in', '=': 'in', '-': 'out', '0': 'fit', '1': 'actual' };
    for (const button of container.querySelectorAll('[data-zoom]')) on(button, 'click', () => actions[button.dataset.zoom]());
    on(slider, 'input', () => {
        const wanted = slider.value;
        setZoom(minZoom * (maxZoom / minZoom) ** (wanted / 100));
        slider.value = wanted;
    });
    on(element, 'keydown', e => {
        if (e.ctrlKey || e.altKey || e.metaKey) return;
        if (keys[e.key]) actions[keys[e.key]]();
        else if (element.dataset.keys && ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Escape'].includes(e.key)) call('KeyAsync', e.key);
        else return;
        e.preventDefault();
    });

    const text = new TextDecoder();
    return {
        show(svg, width, height, starting, to) {
            hide();
            size = { width, height };
            image.src = 'data:image/svg+xml,' + encodeURIComponent(text.decode(svg));
            image.hidden = false;
            if (starting) {
                start = starting;
                begin();
            } else setZoom(zoom, 0, 0);
            if (to) requestAnimationFrame(() => centre(to[0], to[1])); // The tab it is on may only now be shown
        },
        stop() {
            stopping.abort();
            observer.disconnect();
        }
    };
}

// A timeline.  What is done to it is passed on, a batch at a time, and the pictures that come back are drawn.  What is pointed at is asked for and
// shown here, so that moving the pointer needs no new picture.
export function timeline(canvas, picture) {
    const context = canvas.getContext('2d', { alpha: false });
    const stopping = new AbortController();
    const on = (target, name, handler, options) => target.addEventListener(name, handler, { signal: stopping.signal, ...options });
    const call = (name, ...values) => picture.invokeMethodAsync(name, ...values).catch(() => null); // The page is closing
    const cursors = { hand: 'pointer', range: 'text', move: 'grabbing', shift: 'ew-resize', splitter: 'col-resize', default: 'default' };
    const setCursor = name => { if (name) canvas.style.cursor = cursors[name] ?? 'default'; };
    const at = e => {
        const box = canvas.getBoundingClientRect();
        return { x: e.clientX - box.left, y: e.clientY - box.top };
    };

    let waiting = [];
    let sending = false;
    const send = async (kind, e, more) => {
        const input = { kind, ...(e ? at(e) : { x: 0, y: 0 }), shift: !!e?.shiftKey, control: !!(e?.ctrlKey || e?.metaKey), amount: 0, key: null, ...more };
        // While it is busy, only the last place dragged to matters, and turns of the wheel add up
        const last = waiting.at(-1);
        if (last?.kind === kind && last.shift === input.shift && last.control === input.control && (kind === 'move' || kind === 'wheel')) {
            waiting[waiting.length - 1] = { ...input, amount: last.amount + input.amount };
        } else waiting.push(input);
        if (sending) return;
        sending = true;
        try {
            while (waiting.length > 0) {
                const inputs = waiting.splice(0, 100);
                setCursor(await call('InputAsync', inputs));
            }
        } finally { sending = false; }
    };

    const tip = document.createElement('div');
    tip.className = 'tip graph-tip';
    tip.hidden = true;
    const line = document.createElement('div');
    line.className = 'tip-line';
    line.hidden = true;
    canvas.parentElement.append(tip, line);
    const add = (parent, tag, name, text) => {
        const e = parent.appendChild(document.createElement(tag));
        e.className = name;
        e.textContent = text;
        return e;
    };
    let pointer = null; // The last place it was
    let asking = false;
    const hide = () => { tip.hidden = line.hidden = true; };
    const point = async () => {
        if (asking) return;
        asking = true;
        try {
            while (pointer) {
                const asked = pointer;
                const { x, y } = at(asked);
                const found = await call('Tip', x, y);
                if (!pointer) return hide();
                if (found) {
                    setCursor(found.cursor);
                    tip.replaceChildren();
                    if (found.title) {
                        const title = add(tip, 'div', 'bold', found.title);
                        if (found.color) {
                            const key = document.createElement('span');
                            key.className = 'key';
                            key.style.backgroundColor = found.color;
                            title.prepend(key);
                        }
                    }
                    if (found.rows.length > 0) {
                        const table = tip.appendChild(document.createElement('table'));
                        for (const row of found.rows) {
                            const tr = table.appendChild(document.createElement('tr'));
                            add(tr, 'th', '', row.label);
                            add(tr, 'td', '', row.value);
                        }
                    }
                    if (found.time) add(tip, 'div', 'faint', found.time);
                    if (found.hint) add(tip, 'div', 'faint', found.hint);
                    tip.hidden = !found.title && !found.time;
                    const box = canvas.getBoundingClientRect();
                    line.hidden = !found.time;
                    line.style.left = pointer.clientX + 'px';
                    line.style.top = box.top + 'px';
                    line.style.height = box.height + 'px';
                    const { width, height } = tip.getBoundingClientRect();
                    tip.style.left = (pointer.clientX + 15 + width > innerWidth ? Math.max(0, pointer.clientX - 15 - width) : pointer.clientX + 15) + 'px';
                    tip.style.top = Math.max(0, Math.min(pointer.clientY + 15, innerHeight - height)) + 'px';
                }
                if (pointer === asked) return;
            }
        } finally { asking = false; }
    };
    const leave = () => { pointer = null; hide(); };

    let dragging = false;
    on(canvas, 'pointerdown', e => {
        if (e.button !== 0) return;
        dragging = true;
        leave();
        canvas.setPointerCapture(e.pointerId);
        send('down', e);
    });
    on(canvas, 'pointermove', e => {
        if (dragging) return send('move', e);
        pointer = e;
        point();
    });
    const release = e => {
        if (!dragging) return;
        dragging = false;
        send('up', e);
    };
    on(canvas, 'pointerup', release);
    on(canvas, 'pointercancel', release);
    on(canvas, 'pointerleave', leave);
    on(canvas, 'dblclick', e => { if (e.button === 0) send('double', e); });
    on(canvas, 'wheel', e => {
        e.preventDefault();
        const turned = e.deltaY || e.deltaX; // Shift makes it sideways
        if (turned === 0) return;
        leave();
        // A notch is 100 pixels, 3 lines or a page
        send('wheel', e, { amount: -turned / [100, 3, 1][e.deltaMode] });
    }, { passive: false });
    const keys = {
        '+': 'ZoomIn', '=': 'ZoomIn', '-': 'ZoomOut', '0': 'ResetZoom', Home: 'ResetZoom', ArrowLeft: 'Left', ArrowRight: 'Right', ArrowUp: 'Up', ArrowDown: 'Down',
        PageUp: 'PageUp', PageDown: 'PageDown', ' ': 'Space', Enter: 'Enter', Escape: 'Escape'
    };
    on(canvas, 'keydown', e => {
        if (e.altKey || e.metaKey) return;
        const key = e.ctrlKey ? { ArrowLeft: 'PreviousBar', ArrowRight: 'NextBar' }[e.key] : keys[e.key];
        if (!key) return;
        e.preventDefault();
        leave();
        send('key', null, { key });
    });
    on(canvas, 'focus', () => send('focus'));
    on(canvas, 'blur', () => send('blur'));

    // Its size
    let size = '';
    let timer;
    const measure = () => {
        const now = [canvas.clientWidth, canvas.clientHeight, devicePixelRatio];
        if (now[0] === 0 || now[1] === 0 || size === String(now)) return;
        size = String(now);
        call('ResizeAsync', ...now);
    };
    const later = () => { clearTimeout(timer); timer = setTimeout(measure, 100); };
    const observer = new ResizeObserver(later);
    observer.observe(canvas);
    on(window, 'resize', later); // Zooming the page can leave it the same size
    measure();

    return {
        async show(image, width, height) {
            const bitmap = await createImageBitmap(new Blob([image], { type: 'image/png' }));
            if (canvas.width !== width || canvas.height !== height) [canvas.width, canvas.height] = [width, height];
            context.drawImage(bitmap, 0, 0);
            bitmap.close();
        },
        stop() {
            stopping.abort();
            observer.disconnect();
            clearTimeout(timer);
            tip.remove();
            line.remove();
        }
    };
}
