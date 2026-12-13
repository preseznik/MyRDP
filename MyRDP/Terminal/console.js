const term = new Terminal({
    fontFamily: '"Cascadia Mono", Consolas, monospace', fontSize: 15,
    scrollback: 5000, cursorBlink: true, theme: { background: '#101726' }
});
const fit = new FitAddon.FitAddon();
term.loadAddon(fit);
term.open(document.getElementById('console'));
const send = data => window.chrome.webview.postMessage(data);
term.onData(input => send({ input }));
term.onResize(({ cols, rows }) => send({ cols, rows }));

// Keep clipboard access in the Windows app. Only local gestures request a paste.
function requestPaste(event) {
    event.preventDefault();
    event.stopPropagation();
    if (event.isTrusted && !event.repeat) send({ paste: true });
}
term.attachCustomKeyEventHandler(event => {
    if (event.type !== 'keydown' || event.altKey || event.metaKey || event.isComposing) return true;
    if ((event.ctrlKey && event.key.toLowerCase() === 'v') ||
        (!event.ctrlKey && event.shiftKey && event.key === 'Insert')) {
        requestPaste(event);
        return false;
    }
    return true;
});
document.addEventListener('paste', requestPaste, true);
document.addEventListener('contextmenu', event => {
    if (!event.isTrusted || event.defaultPrevented) return;
    event.preventDefault();
    send({ menu: true, x: event.clientX, y: event.clientY });
});

// Read the same interpreted terminal as the owner, including full-screen programs.
function readTerminal() {
    const buffer = term.buffer.active;
    const start = Math.max(0, buffer.length - Math.max(term.rows, 200));
    const rows = [];
    for (let i = start; i < buffer.length; i++) {
        const line = buffer.getLine(i);
        if (i !== start && !line.isWrapped) rows.push('\n');
        rows.push(line.translateToString(true));
    }
    const text = rows.join('').trimEnd();
    const truncated = start > 0 || text.length > 32768;
    return (truncated ? '[Earlier output omitted]\n' : '') + text.slice(-32768);
}
window.chrome.webview.addEventListener('message', event => {
    if (typeof event.data === 'string') {
        term.write(Uint8Array.from(atob(event.data), c => c.charCodeAt(0)));
    } else if (typeof event.data?.paste === 'string') {
        term.focus();
        term.paste(event.data.paste);
    }
});
new ResizeObserver(() => fit.fit()).observe(document.body);
fit.fit();
term.focus();
send({ ready: true, cols: term.cols, rows: term.rows });
