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

    // Only bind literal file-like text after streaming stops. The server validates the exact path on click.
    function citations(prose) {
        const inline = /^(?:(?:[\p{L}\p{N}_ .+-]+\/)*[\p{L}\p{N}_ .+-]+\.[a-z][a-z0-9+_-]{0,15}|[^\\:*?"<>|\r\n]+(?::\d+(?:-\d+)?|#L\d+(?:-L?\d+)?))$/u;
        const plain = /(?<![\p{L}\p{N}_.:/\\-])(?:[\p{L}\p{N}_.+-]+\/)*[\p{L}\p{N}_.+-]+\.[a-zA-Z0-9]+(?::\d+(?:-\d+)?|#L\d+(?:-L?\d+)?)(?![\w/-])/gu;
        const walker = document.createTreeWalker(prose, NodeFilter.SHOW_TEXT);
        const nodes = [];
        while (walker.nextNode()) {
            const node = walker.currentNode;
            if (!node.parentElement.closest('pre,a,button')) nodes.push(node);
        }
        let remaining = 150;
        for (const node of nodes) {
            const text = node.data;
            const code = node.parentElement.matches('code');
            if (code && (text.length > 1024 || !inline.test(text))) continue;
            let start = 0;
            const result = document.createDocumentFragment();
            for (const match of code ? [{index: 0, 0: text}] : text.matchAll(plain)) {
                const path = match[0];
                if (path.startsWith('/') || path.split('/').includes('..')) continue;
                const link = document.createElement('button');
                link.type = 'button';
                link.dataset.source = path;
                link.textContent = path;
                link.title = '查看当前源码';
                result.append(text.slice(start, match.index), link);
                start = match.index + path.length;
                if (--remaining === 0) break;
            }
            if (start) {
                result.append(text.slice(start));
                node.replaceWith(result);
            }
            if (!remaining) return;
        }
    }

    customElements.define('formlight-prose', class extends HTMLElement {
        connectedCallback() {
            // Let Blazor finish inserting this one message before scanning its code blocks.
            queueMicrotask(() => {
                this.querySelectorAll('pre > code[data-language]').forEach(highlight);
                citations(this);
            });
        }
    });

    customElements.define('formlight-source', class extends HTMLElement {
        connectedCallback() {
            queueMicrotask(() => {
                const pre = this.querySelector('pre.source-lines[data-language]');
                const language = pre?.dataset.language;
                if (!language || !window.hljs?.getLanguage(language)) return;
                for (const line of pre.querySelectorAll('span[data-line]')) {
                    const text = line.textContent;
                    if (!text || text.length > 4096) continue;
                    try {
                        line.innerHTML = hljs.highlight(text, { language, ignoreIllegals: true }).value;
                        if (line.textContent !== text) line.textContent = text;
                    } catch {
                        line.textContent = text;
                    }
                }
            });
        }
    });
})();
