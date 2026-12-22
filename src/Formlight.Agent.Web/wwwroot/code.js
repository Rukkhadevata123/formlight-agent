// Only decorate completed Markdig fragments. Blazor replaces the streaming draft as a whole.
(() => {
    function highlight(code) {
        const label = code.dataset.language.toLowerCase();
        const language = label === 'shell' ? 'bash' : label;
        const text = code.textContent;
        if (!text || text.length > 65536 || !window.hljs?.getLanguage(language)) return;
        try {
            // Use literal code as input, never model-provided HTML or automatic language detection.
            code.innerHTML = hljs.highlight(text, { language, ignoreIllegals: true }).value;
            if (code.textContent !== text) code.textContent = text;
        } catch {
            code.textContent = text;
        }
    }

    customElements.define('formlight-prose', class extends HTMLElement {
        connectedCallback() {
            // Let Blazor finish inserting this one message before scanning its code blocks.
            queueMicrotask(() => this.querySelectorAll('pre > code[data-language]').forEach(highlight));
        }
    });
})();
