const bridge = window.chrome.webview;
const term = new Terminal({
    theme: {
        background: "#000000", foreground: "#E5E5E5", cursor: "#E5E5E5", cursorAccent: "#000000",
        selectionBackground: "#FFFFFF", selectionInactiveBackground: "#FFFFFF", selectionForeground: "#000000",
        scrollbarSliderBackground: "#719BAC", scrollbarSliderHoverBackground: "#A3D5E8", scrollbarSliderActiveBackground: "#C0E9F5",
        black: "#000000", red: "#BB0000", green: "#006400", yellow: "#C8AF00",
        blue: "#1E90F5", magenta: "#BB00BB", cyan: "#00CDCD", white: "#EBEBEB",
        brightBlack: "#555555", brightRed: "#FF5555", brightGreen: "#55FF55", brightYellow: "#FFF555",
        brightBlue: "#50BEFF", brightMagenta: "#FF55FF", brightCyan: "#55FFFF", brightWhite: "#FFFFFF"
    },
    fontFamily: '"MyShell Mono", "DejaVu Sans Mono", Consolas, "Microsoft YaHei UI", monospace',
    fontSize: 40 / 3, lineHeight: 1, fontWeight: 400, fontWeightBold: 400,
    minimumContrastRatio: 1, scrollback: 20000, overviewRuler: { width: 6 }, cursorBlink: true, allowProposedApi: true
});
const fit = new FitAddon.FitAddon();
const search = new SearchAddon.SearchAddon();
term.loadAddon(fit);
term.loadAddon(search);
const send = (type, payload = {}) => bridge.postMessage({type, ...payload});
const highlights = createHighlights(term, rules => send("highlight-rules", {rules}));
const resize = () => {
    const element = document.getElementById("terminal");
    if (element.clientWidth > 30 && element.clientHeight > 30) fit.fit();
};
const backdropLayer = document.getElementById("workspace-backdrop");
function setBackdrop(data) {
    const visible = Boolean(data.url && data.opacity > 0);
    document.body.classList.toggle("with-backdrop", visible);
    if (visible) {
        backdropLayer.style.backgroundImage = `url("${data.url}")`;
        backdropLayer.style.backgroundSize = `${data.width}px ${data.height}px`;
        backdropLayer.style.backgroundPosition = `${data.x}px ${data.y}px`;
        backdropLayer.style.opacity = data.opacity;
    } else {
        backdropLayer.style.removeProperty("background-image");
    }
}
new ResizeObserver(resize).observe(document.getElementById("terminal"));
term.onResize(({cols, rows}) => send("resize", {cols, rows}));
term.onData(data => send("input", {data}));
term.onBinary(data => send("binary", {data}));
const terminal = document.getElementById("terminal");
const menu = document.getElementById("terminal-menu");
const copyButton = menu.querySelector('[data-action="copy"]');
const pasteButton = menu.querySelector('[data-action="paste"]');
const clearButton = menu.querySelector('[data-action="clear"]');
const searchBar = document.getElementById("terminal-search");
const searchQuery = document.getElementById("search-query");
const searchResult = document.getElementById("search-result");
const searchOptions = {
    decorations: {
        matchBackground: "#C48A18",
        matchBorder: "#F4BC40",
        matchOverviewRuler: "#F4BC40",
        activeMatchBackground: "#FFD65C",
        activeMatchBorder: "#FFF1A5",
        activeMatchColorOverviewRuler: "#FFD65C"
    }
};
search.onDidChangeResults(({resultIndex, resultCount}) => {
    terminal.classList.toggle("search-selection", resultCount > 0 && term.hasSelection());
    searchResult.textContent = resultCount === 0 ? "无匹配"
        : resultIndex < 0 ? String(resultCount) : `${resultIndex + 1} / ${resultCount}`;
});
function findMatch(previous = false, incremental = false) {
    if (!searchQuery.value) {
        terminal.classList.remove("search-selection");
        search.clearDecorations();
        term.clearSelection();
        searchResult.textContent = "";
        return;
    }
    const options = {...searchOptions, incremental};
    if (previous) search.findPrevious(searchQuery.value, options);
    else search.findNext(searchQuery.value, options);
}
function openSearch() {
    closeMenu();
    searchBar.hidden = false;
    searchQuery.focus();
    searchQuery.select();
}
function closeSearch() {
    searchBar.hidden = true;
    searchQuery.value = "";
    findMatch();
    term.focus();
}
function clearScreen() {
    terminal.classList.remove("search-selection");
    clearTimeout(selectionTimer);
    search.clearDecorations();
    term.clearSelection();
    if (searchQuery.value) searchResult.textContent = "无匹配";
    // Erase the display and scrollback without resetting the terminal modes.
    term.write("\x1b[2J\x1b[3J\x1b[H", () => {
        if (!searchBar.hidden) findMatch(false, true);
    });
    term.focus();
}
searchQuery.addEventListener("input", () => findMatch(false, true));
searchBar.addEventListener("keydown", event => {
    if (event.key === "Escape") {
        event.preventDefault();
        closeSearch();
    } else if (event.key === "Enter" && event.target === searchQuery && !event.isComposing) {
        event.preventDefault();
        findMatch(event.shiftKey);
    }
});
document.getElementById("search-prev").onclick = () => findMatch(true);
document.getElementById("search-next").onclick = () => findMatch();
document.getElementById("search-close").onclick = closeSearch;
let dragging = false;
let selectionTimer;
let menuSelection = "";
let connected = false;
const copy = (data = term.getSelection()) => {
    if (data) send("copy", {data});
};
function scheduleCopy() {
    clearTimeout(selectionTimer);
    if (!dragging) selectionTimer = setTimeout(() => copy(), 60);
}
terminal.addEventListener("pointerdown", event => {
    send("focused");
    if (event.button === 0) {
        terminal.classList.remove("search-selection");
        dragging = true;
        clearTimeout(selectionTimer);
    }
}, true);
window.addEventListener("pointerup", event => {
    if (event.button === 0 && dragging) {
        dragging = false;
        scheduleCopy();
    }
});
window.addEventListener("pointercancel", () => { dragging = false; });

function closeMenu(restoreFocus = false) {
    if (menu.hidden) return;
    menu.hidden = true;
    if (restoreFocus) term.focus();
}
function openMenu(x, y) {
    menuSelection = term.getSelection();
    copyButton.disabled = !menuSelection;
    pasteButton.disabled = !connected;
    menu.hidden = false;
    menu.style.left = Math.max(0, Math.min(x, window.innerWidth - menu.offsetWidth - 4)) + "px";
    menu.style.top = Math.max(0, Math.min(y, window.innerHeight - menu.offsetHeight - 4)) + "px";
    [copyButton, pasteButton, clearButton].find(button => !button.disabled).focus();
}
terminal.addEventListener("contextmenu", event => {
    event.preventDefault();
    openMenu(event.clientX, event.clientY);
});
menu.addEventListener("pointerdown", event => event.preventDefault());
menu.addEventListener("click", event => {
    const button = event.target.closest("button");
    if (!button || button.disabled) return;
    closeMenu(true);
    if (button === copyButton) copy(menuSelection);
    else if (button === pasteButton) send("paste");
    else clearScreen();
});
document.addEventListener("pointerdown", event => {
    if (!menu.contains(event.target)) closeMenu();
}, true);
document.addEventListener("keydown", event => {
    if (event.ctrlKey && !event.altKey && !event.shiftKey && event.key.toLowerCase() === "f") {
        if (!highlights.editing) {
            event.preventDefault();
            event.stopPropagation();
            openSearch();
        }
    }
}, true);
document.addEventListener("keydown", event => {
    if (menu.hidden) return;
    if (event.key === "Escape") {
        event.preventDefault();
        closeMenu(true);
    } else if (event.key === "ArrowDown" || event.key === "ArrowUp") {
        event.preventDefault();
        const buttons = [copyButton, pasteButton, clearButton].filter(button => !button.disabled);
        const index = buttons.indexOf(document.activeElement);
        buttons[(index + (event.key === "ArrowDown" ? 1 : -1) + buttons.length) % buttons.length].focus();
    }
}, true);
window.addEventListener("blur", () => { dragging = false; closeMenu(); });
document.addEventListener("keydown", event => {
    if (connected || !event.ctrlKey || event.shiftKey || event.altKey || event.metaKey || event.key.toLowerCase() !== "r") return;
    event.preventDefault();
    event.stopPropagation();
    if (!event.repeat) send("reconnect");
}, true);
term.attachCustomKeyEventHandler(event => {
    if (event.ctrlKey && event.shiftKey && ["C", "V"].includes(event.key.toUpperCase())) {
        if (event.type === "keydown") {
            event.preventDefault();
            if (event.key.toUpperCase() === "C") copy();
            else if (connected) send("paste");
        }
        return false;
    }
    return true;
});
bridge.addEventListener("message", ({data}) => {
    switch (data.type) {
        case "output": {
            const text = data.binary
                ? Uint8Array.from(atob(data.data), char => char.charCodeAt(0))
                : data.data;
            term.write(text, () => send("written", {id: data.id}));
            break;
        }
        case "focus":
            resize();
            if (!highlights.editing && searchBar.hidden) term.focus();
            break;
        case "backdrop": setBackdrop(data); break;
        case "connection": connected = data.connected; pasteButton.disabled = !connected; break;
        case "search": openSearch(); break;
        case "edit-highlights": closeMenu(); highlights.edit(); break;
        case "highlights": highlights.apply(data.rules); break;
        case "clear": clearScreen(); break;
        case "paste": term.paste(data.data); break;
        case "echo": term.write(data.data); break;
        case "settings":
            term.options.convertEol = data.convertEol;
            term.options.scrollback = data.scrollback;
            break;
    }
});
// FitAddon measures the active font when the terminal opens.
document.fonts.load('13.333px "MyShell Mono"').catch(() => []).then(() => {
    term.open(terminal);
    resize();
    send("ready", {cols: term.cols, rows: term.rows});
});
