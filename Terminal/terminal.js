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
let backdropImage;
function setBackdrop(data) {
    if (data.url !== undefined) backdropImage = data.url;
    const visible = Boolean(backdropImage && data.opacity > 0);
    document.body.classList.toggle("with-backdrop", visible);
    if (visible) {
        if (data.url !== undefined || !backdropLayer.style.backgroundImage)
            backdropLayer.style.backgroundImage = `url("${backdropImage}")`;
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
const terminalWorkspace = document.getElementById("terminal-workspace");
const timestampGutter = document.getElementById("terminal-timestamps");
let lineTimestamps = [];
let timestampOffset = 0;
let timestampLines;
let timestampListeners = [];
let receivedAt;
let timestampFrame;
let columnSelection = false;

// xterm is pinned in package-lock.json. Subscribe once to the same buffer changes
// used by its markers instead of attaching three listeners to every recorded line.
function bindTimestampBuffer() {
    const lines = term._core?._bufferService?.buffers?.normal?.lines;
    if (lines === timestampLines) return;
    timestampListeners.forEach(listener => listener.dispose());
    timestampListeners = [];
    timestampLines = lines;
    lineTimestamps = [];
    timestampOffset = 0;
    if (!lines?.onTrim || !lines.onInsert || !lines.onDelete) return;
    timestampListeners = [
        lines.onTrim(count => {
            timestampOffset += count;
            if (timestampOffset >= 4096) {
                lineTimestamps = lineTimestamps.slice(timestampOffset);
                timestampOffset = 0;
            }
        }),
        lines.onInsert(({index, amount}) => {
            const start = timestampOffset + index;
            if (start >= lineTimestamps.length) return;
            const length = lineTimestamps.length;
            lineTimestamps.length += amount;
            lineTimestamps.copyWithin(start + amount, start, length);
            lineTimestamps.fill(undefined, start, start + amount);
        }),
        lines.onDelete(({index, amount}) => lineTimestamps.splice(timestampOffset + index, amount))
    ];
}
const timestampAt = row => lineTimestamps[timestampOffset + row];
function rememberTimestamp(rowOffset) {
    const buffer = term.buffer.active;
    if (!receivedAt || buffer.type !== "normal") return;
    bindTimestampBuffer();
    let row = buffer.baseY + buffer.cursorY + rowOffset;
    if (!buffer.getLine(row)?.translateToString(true)) return;
    while (row > 0 && buffer.getLine(row).isWrapped) row--;
    lineTimestamps[timestampOffset + row] ??= receivedAt;
}
const timestampPrefix = time => `[${time}] `;

function timestampSelection() {
    if (timestampGutter.hidden || columnSelection || term.buffer.active.type !== "normal" ||
        terminal.classList.contains("search-selection")) return undefined;
    return term.getSelectionPosition();
}
function timestampIsSelected(row, selection) {
    if (!selection) return false;
    const {start, end} = selection;
    return row >= start.y && row <= end.y && (row !== start.y || start.x === 0) &&
        (row !== end.y || end.x > 0);
}
function selectedTerminalText() {
    const text = term.getSelection();
    const selection = timestampSelection();
    if (!text || !selection) return text;

    const buffer = term.buffer.active;
    const lines = text.split("\n");
    let line = 0;
    for (let row = selection.start.y; row <= selection.end.y && line < lines.length; row++) {
        if (row !== selection.start.y && buffer.getLine(row)?.isWrapped) continue;
        const stamp = timestampAt(row);
        if (stamp && timestampIsSelected(row, selection))
            lines[line] = timestampPrefix(stamp) + lines[line];
        line++;
    }
    return lines.join("\n");
}
function redrawTimestamps() {
    if (timestampGutter.hidden || timestampFrame !== undefined) return;
    timestampFrame = requestAnimationFrame(() => {
        timestampFrame = undefined;
        const buffer = term.buffer.active;
        const entries = document.createDocumentFragment();
        const firstRow = terminal.querySelector(".xterm-rows > div");
        if (buffer.type === "normal" && firstRow) {
            const {top, height} = firstRow.getBoundingClientRect();
            const offset = top - timestampGutter.getBoundingClientRect().top;
            const start = buffer.viewportY;
            const selection = timestampSelection();
            for (let row = start; row < start + term.rows; row++) {
                const time = timestampAt(row);
                if (!time) continue;
                const label = document.createElement("span");
                label.style.top = `${offset + (row - start) * height}px`;
                label.style.lineHeight = `${height}px`;
                label.textContent = timestampPrefix(time);
                label.classList.toggle("selected", timestampIsSelected(row, selection));
                entries.append(label);
            }
        }
        timestampGutter.replaceChildren(entries);
    });
}
term.onLineFeed(() => rememberTimestamp(-1));
term.onWriteParsed(bindTimestampBuffer);
term.onScroll(redrawTimestamps);
term.onRender(redrawTimestamps);
term.onSelectionChange(redrawTimestamps);
term.buffer.onBufferChange(redrawTimestamps);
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
    columnSelection = false;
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
        lineTimestamps = [];
        timestampOffset = 0;
        redrawTimestamps();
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
const copy = (data = selectedTerminalText()) => {
    if (data) send("copy", {data});
};
function scheduleCopy() {
    clearTimeout(selectionTimer);
    if (!dragging) selectionTimer = setTimeout(() => copy(), 60);
}
terminalWorkspace.addEventListener("pointerdown", event => {
    send("focused");
    if (event.button === 0) {
        terminal.classList.remove("search-selection");
        dragging = true;
        clearTimeout(selectionTimer);
    }
}, true);
terminalWorkspace.addEventListener("mousedown", event => {
    if (event.button === 0 && (!event.shiftKey || term.modes.mouseTrackingMode !== "none"))
        columnSelection = event.detail === 1 && event.altKey;
    redrawTimestamps();
}, true);
timestampGutter.addEventListener("mousedown", event => {
    if (event.button !== 0 || !term.element || (term.modes.mouseTrackingMode !== "none" && !event.shiftKey)) return;
    event.preventDefault();
    term.focus();
    // Hand off to xterm's drag selection at column zero, using the same viewport row.
    term.element.dispatchEvent(new MouseEvent("mousedown", {
        cancelable: true, button: event.button, buttons: event.buttons, detail: event.detail,
        clientX: event.clientX, clientY: event.clientY, altKey: event.altKey, shiftKey: event.shiftKey
    }));
});
window.addEventListener("pointermove", () => {
    if (dragging) redrawTimestamps();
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
    menuSelection = selectedTerminalText();
    copyButton.disabled = !menuSelection;
    pasteButton.disabled = !connected;
    menu.hidden = false;
    menu.style.left = Math.max(0, Math.min(x, window.innerWidth - menu.offsetWidth - 4)) + "px";
    menu.style.top = Math.max(0, Math.min(y, window.innerHeight - menu.offsetHeight - 4)) + "px";
    [copyButton, pasteButton, clearButton].find(button => !button.disabled).focus();
}
terminalWorkspace.addEventListener("contextmenu", event => {
    event.preventDefault();
    openMenu(event.clientX, event.clientY);
});
terminalWorkspace.addEventListener("copy", event => {
    if (!timestampSelection() || !event.clipboardData) return;
    event.clipboardData.setData("text/plain", selectedTerminalText());
    event.preventDefault();
    event.stopImmediatePropagation();
}, true);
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
            let index = 0;
            function writeNext() {
                if (index === data.chunks.length) {
                    receivedAt = undefined;
                    redrawTimestamps();
                    send("written", {id: data.id});
                    return;
                }
                const chunk = data.chunks[index++];
                receivedAt = chunk.Timestamp;
                term.write(chunk.Text, () => {
                    rememberTimestamp(0);
                    writeNext();
                });
            }
            writeNext();
            break;
        }
        case "timestamps":
            timestampGutter.hidden = !data.enabled;
            resize();
            redrawTimestamps();
            break;
        case "focus":
            resize();
            if (!highlights.editing && searchBar.hidden) term.focus();
            break;
        case "backdrop": setBackdrop(data); break;
        case "connection": connected = data.connected; pasteButton.disabled = !connected; break;
        case "search": openSearch(); break;
        case "edit-highlights": closeMenu(); highlights.edit(); break;
        case "highlights": highlights.apply(data.rules); break;
        case "paste": term.paste(data.data); break;
        case "settings":
            term.options.convertEol = data.convertEol;
            term.options.scrollback = data.scrollback;
            break;
    }
});
function readLogSnapshot(includeTimestamps = false) {
    const buffer = term.buffer.normal;
    const cursorRow = buffer.baseY + buffer.cursorY;
    let last = buffer.length - 1;
    while (last > cursorRow && !buffer.getLine(last).translateToString(true)) last--;
    const parts = [];
    for (let row = 0; row <= last; row++) {
        const line = buffer.getLine(row);
        if (row > 0 && !line.isWrapped) parts.push("\r\n");
        const stamp = includeTimestamps && timestampAt(row);
        if (stamp) parts.push(timestampPrefix(stamp));
        const continues = row < last && buffer.getLine(row + 1).isWrapped;
        parts.push(line.translateToString(!continues));
    }
    return parts.join("");
}

// FitAddon measures the active font when the terminal opens.
document.fonts.load('13.333px "MyShell Mono"').catch(() => []).then(() => {
    term.open(terminal);
    bindTimestampBuffer();
    resize();
    send("ready", {cols: term.cols, rows: term.rows});
});
