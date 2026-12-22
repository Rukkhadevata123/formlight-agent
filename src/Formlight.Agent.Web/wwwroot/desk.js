const page = document.documentElement;
try { page.dataset.theme = localStorage.getItem('formlight.theme') || 'system'; } catch {}

async function copyText(button) {
    const text = button.matches('.copy-code')
        ? button.nextElementSibling.textContent
        : Array.from(button.closest('.turn').querySelectorAll('.prose'), el => el.innerText).join('\n\n');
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

document.addEventListener('click', event => {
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
    if (button.matches('.suggestions button'))
        document.querySelector('.composer textarea')?.focus();
    if (button.matches('.copy-code, .copy-answer')) copyText(button);
    if (button.dataset.reveal) showEvidence(button.dataset.reveal);
    if (button.matches('.jump')) {
        viewport.scrollTop = viewport.scrollHeight;
        trackReader();
    }
});

document.addEventListener('keydown', event => {
    if (event.isComposing || !document.querySelector('.shell')) return;
    if (event.key === 'Escape') {
        const overlay = document.querySelector('.shade, .expanded .curtain, .inspecting .curtain');
        if (overlay && !event.target.closest('.panel:not(.confirm)')) overlay.click();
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
        if (!event.repeat) event.target.closest('.composer').querySelector('.send').click();
    }
});

// A missing position means the reader was following the stream. Never persist conversation data.
const positions = new Map();
let viewport, thread;
function trackReader() {
    const pinned = viewport.scrollHeight - viewport.scrollTop - viewport.clientHeight <= 2;
    if (pinned) positions.delete(thread);
    else positions.set(thread, viewport.scrollTop);
    const jump = document.querySelector('.jump');
    if (jump) jump.hidden = pinned;
}

function followStream() {
    if (viewport && !positions.has(thread)) viewport.scrollTop = viewport.scrollHeight;
}

const sizeObserver = new ResizeObserver(followStream);
new MutationObserver(records => {
    const next = document.querySelector('.scroll');
    const changed = next !== viewport || next?.dataset.thread !== thread;
    if (next !== viewport) {
        viewport?.removeEventListener('scroll', trackReader);
        sizeObserver.disconnect();
        viewport = next;
        if (viewport) {
            viewport.addEventListener('scroll', trackReader);
            sizeObserver.observe(viewport);
        }
    }
    if (!viewport) return;
    if (changed) {
        thread = viewport.dataset.thread;
        viewport.scrollTop = positions.get(thread) ?? viewport.scrollHeight;
        trackReader();
    } else if (records.some(record => viewport.contains(record.target))) {
        followStream();
    }
}).observe(page, { subtree: true, childList: true, characterData: true, attributeFilter: ['data-thread'] });
