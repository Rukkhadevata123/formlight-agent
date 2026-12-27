const page = document.documentElement;
try { page.dataset.theme = localStorage.getItem('formlight.theme') || 'system'; } catch {}

async function copyText(button) {
    const text = button.matches('.copy-code')
        ? button.nextElementSibling.textContent
        : Array.from(button.closest('.turn').querySelectorAll('.prose:not(.inline-checkpoint .prose)'), el => el.innerText).join('\n\n');
    try {
        await navigator.clipboard.writeText(text);
        button.dataset.feedback = '已复制';
    } catch {
        button.dataset.feedback = '复制失败';
    }
    setTimeout(() => delete button.dataset.feedback, 1600);
}

function showEvidence(anchor) {
    const item = document.getElementById(anchor);
    if (!item) return;
    document.querySelector('.inspecting .curtain')?.click();
    const group = item.closest('.tool-group');
    if (group) group.open = true;
    if (item.matches('details')) item.open = true;
    item.scrollIntoView({block: 'center'});
    trackReader();
}

// Paste/drop uses the same bounded InputFile pipeline as the file chooser.
function acceptImages(event, files) {
    const input = event.target.closest('.composer')?.querySelector('.image-input');
    if (!input || !files?.length) return;
    event.preventDefault();
    if (input.disabled) return;
    input.files = files;
    input.dispatchEvent(new Event('change', { bubbles: true }));
}

document.addEventListener('paste', event => acceptImages(event, event.clipboardData?.files));
document.addEventListener('dragover', event => {
    if (event.target.closest('.composer') && event.dataTransfer.types.includes('Files')) event.preventDefault();
});
document.addEventListener('drop', event => acceptImages(event, event.dataTransfer?.files));

document.addEventListener('beforeinput', event => {
    const text = event.target;
    if (event.isComposing || event.data !== '@' || !text.matches('.composer textarea') ||
        /[a-z0-9_.-]$/i.test(text.value.slice(0, text.selectionStart))) return;
    const picker = text.closest('.composer').querySelector('.attach-file');
    if (picker && !text.closest('.composer').querySelector('.attach').disabled) {
        event.preventDefault();
        picker.click();
    }
});

document.addEventListener('click', event => {
    const citation = event.target.closest('[data-source]');
    if (citation) {
        event.preventDefault();
        const target = document.querySelector('.source-target');
        if (target) {
            target.value = JSON.stringify({ path: citation.dataset.source, turn: citation.dataset.turn || citation.closest('article[data-turn]')?.dataset.turn || null });
            target.dispatchEvent(new Event('change', { bubbles: true }));
        }
        return;
    }
    if (event.target.closest('.attach-image')) document.querySelector('.image-input')?.click();
    if (event.target.closest('.scroll summary')) {
        // Expanding evidence can leave the reader above the end without a scroll event.
        requestAnimationFrame(() => { if (viewport) trackReader(); });
    }
    const button = event.target.closest('button');
    if (!button) return;
    if (button.matches('.theme')) {
        const dark = page.dataset.theme === 'dark' ||
            (page.dataset.theme === 'system' && matchMedia('(prefers-color-scheme: dark)').matches);
        page.dataset.theme = dark ? 'light' : 'dark';
        try { localStorage.setItem('formlight.theme', page.dataset.theme); } catch {}
    }
    if (button.matches('.suggestions button, .withdraw, .restore, .start-aside'))
        document.querySelector('.composer textarea')?.focus();
    if (button.matches('.copy-code, .copy-answer')) copyText(button);
    if (button.dataset.reveal) showEvidence(button.dataset.reveal);
    if (button.matches('.jump')) {
        viewport.scrollTop = viewport.scrollHeight;
        trackReader();
    }
});

function placeMenu(menu) {
    const anchor = menu.previousElementSibling.getBoundingClientRect();
    const isOptions = menu.classList.contains('options-popover');
    const width = Math.min(innerWidth - 24, isOptions ? 344 : menu.classList.contains('model-picker') || menu.classList.contains('role-model') ? 314 : 246);
    const above = anchor.top > innerHeight - anchor.bottom;
    const rawLeft = isOptions ? anchor.right - width : anchor.left;
    menu.style.width = width + 'px';
    menu.style.left = Math.max(12, Math.min(innerWidth - width - 12, rawLeft)) + 'px';
    menu.style.maxHeight = Math.max(96, (above ? anchor.top : innerHeight - anchor.bottom) - 20) + 'px';
    menu.style.top = above ? 'auto' : anchor.bottom + 7 + 'px';
    menu.style.bottom = above ? innerHeight - anchor.top + 7 + 'px' : 'auto';
}

document.addEventListener('beforetoggle', event => {
    const menu = event.target;
    if (!menu.matches('.choice-menu, .options-popover') || event.newState !== 'open') return;
    placeMenu(menu);
    if (!menu.matches('.choice-menu')) return;
    queueMicrotask(() => {
        if (menu.matches(':popover-open'))
            (menu.querySelector('[aria-checked=true]') || menu.querySelector('button'))?.focus({preventScroll: true});
    });
}, true);

window.addEventListener('resize', () => {
    const menu = document.querySelector('.choice-menu:popover-open, .options-popover:popover-open');
    if (menu) placeMenu(menu);
});

document.addEventListener('keydown', event => {
    if (event.isComposing || !document.querySelector('.shell')) return;
    const menu = document.querySelector('.choice-menu:popover-open');
    if (menu) {
        const options = Array.from(menu.querySelectorAll('button'));
        const i = options.indexOf(document.activeElement);
        const next = {ArrowDown: i + 1, ArrowUp: i - 1, Home: 0, End: options.length - 1}[event.key];
        if (next !== undefined) {
            event.preventDefault();
            options[(next + options.length) % options.length].focus();
        }
        if (event.key === 'Tab') menu.hidePopover();
        return;
    }
    if (event.key === 'Escape') {
        const popover = document.querySelector('.options-popover:popover-open');
        if (popover) {
            popover.hidePopover();
            return;
        }
        const overlay = document.querySelector('.shade:not(.source-shade)') ||
            document.querySelector('.expanded .curtain, .inspecting .curtain') ||
            document.querySelector('.source-panel.docked .source-close');
        overlay?.click();
        return;
    }
    const panel = document.querySelector('.panel');
    if (panel && event.key === 'Tab') {
        const controls = Array.from(panel.querySelectorAll('button:enabled,input:enabled,textarea:enabled,summary,a[href]')).filter(el => el.offsetWidth);
        if (event.shiftKey && (event.target === controls[0] || event.target === panel) ||
            !event.shiftKey && event.target === controls.at(-1)) {
            event.preventDefault();
            (event.shiftKey ? controls.at(-1) : controls[0])?.focus();
        }
    }
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k' && !document.querySelector('.panel')) {
        event.preventDefault();
        document.querySelector('.inspecting .curtain')?.click();
        const show = Array.from(document.querySelectorAll('.show-rail')).find(b => b.offsetWidth);
        const search = document.querySelector('.find input');
        if (show && !document.querySelector('.expanded')) {
            // Focus once Blazor has applied the open state, including with animations disabled.
            const opened = new MutationObserver(() => {
                if (!search.checkVisibility({visibilityProperty: true})) return;
                opened.disconnect();
                search.select();
            });
            opened.observe(document.querySelector('.shell'), { attributes: true, attributeFilter: ['class'] });
            show.click();
        } else {
            search.select();
        }
    }
    if (event.key === 'Enter' && !event.shiftKey && event.target.matches('.composer textarea')) {
        event.preventDefault();
        if (!event.repeat) event.target.closest('.composer').querySelector(event.altKey ? '.queue-shortcut' : '.send')?.click();
    }
});

// Advance monotonic server durations locally without a circuit round trip for every tick.
const elapsedClocks = new WeakMap();
let clockTimer;
function refreshClock() {
    const clock = document.querySelector('.status-line time[data-start]');
    const phases = document.querySelectorAll('.progress time[data-elapsed]');
    if (!clock && !phases.length) {
        clearInterval(clockTimer);
        clockTimer = undefined;
        return;
    }
    if (clock?.firstChild) {
        const elapsed = Math.max(0, Date.now() - Number(clock.dataset.start));
        clock.firstChild.nodeValue = (elapsed / 1000).toFixed(1) + ' s';
    }
    for (const phase of phases) {
        const value = Number(phase.dataset.elapsed);
        if (elapsedClocks.get(phase)?.value !== value)
            elapsedClocks.set(phase, {value, start: performance.now() - value});
        const elapsed = performance.now() - elapsedClocks.get(phase).start;
        if (phase.firstChild) phase.firstChild.nodeValue = (elapsed / 1000).toFixed(1) + ' s';
    }
    clockTimer ??= setInterval(refreshClock, 1000);
}

// A missing position means the reader was following the stream. Never persist conversation data.
const positions = new Map();
let viewport, thread;
function trackReader() {
    const top = viewport.scrollTop;
    const pinned = viewport.scrollHeight - top - viewport.clientHeight <= 2;
    if (pinned) positions.delete(thread);
    else positions.set(thread, top);
    const jump = document.querySelector('.jump');
    if (jump && jump.hidden !== pinned) jump.hidden = pinned;
}

// ResizeObserver runs after layout. A clock tick or a partial line of streamed
// text no longer forces a synchronous layout to check the transcript's height.
const sizeObserver = new ResizeObserver(() => {
    if (!viewport) return;
    if (!positions.has(thread)) viewport.scrollTop = viewport.scrollHeight;
    else trackReader();
});
new MutationObserver(() => {
    if (!clockTimer && document.querySelector('.status-line time[data-start], .progress time[data-elapsed]')) refreshClock();
    const next = document.querySelector('.scroll');
    const changed = next !== viewport || next?.dataset.thread !== thread;
    if (!changed) return;
    viewport?.removeEventListener('scroll', trackReader);
    sizeObserver.disconnect();
    viewport = next;
    thread = viewport?.dataset.thread;
    if (!viewport) return;
    viewport.addEventListener('scroll', trackReader, {passive: true});
    sizeObserver.observe(viewport);
    sizeObserver.observe(viewport.querySelector('.transcript'));
    viewport.scrollTop = positions.get(thread) ?? viewport.scrollHeight;
    trackReader();
}).observe(page, { subtree: true, childList: true, attributeFilter: ['data-thread'] });
