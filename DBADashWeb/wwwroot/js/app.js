export const timeZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone;

export const close = menu => { menu.open = false; };

export const show = id => document.getElementById(id)?.scrollIntoView({ block: 'nearest' });

export function start() {
    // A menu closes when something else is clicked, or with Escape
    const closeMenus = except => document.querySelectorAll('details.menu[open]').forEach(m => { if (!m.contains(except)) m.open = false; });
    document.addEventListener('click', e => closeMenus(e.target));
    document.addEventListener('keydown', e => {
        if (e.key === 'Escape') closeMenus(null);
        // The arrow keys move through the tree, so they shouldn't scroll it too
        if (e.target.classList?.contains('tree') && ['ArrowUp', 'ArrowDown', 'Home', 'End'].includes(e.key)) e.preventDefault();
    });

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
