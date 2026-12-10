function createHighlights(term, save) {
    const editor = document.getElementById("highlight-editor");
    const rows = document.getElementById("highlight-rows");
    const error = document.getElementById("highlight-error");
    const add = document.getElementById("highlight-add");
    const maximumRules = 16;
    const maximumDecorations = 500;
    let rules = [];
    let patterns = [];
    let scheduled = false;
    const markers = [];

    function compile(rule) {
        const source = rule.regex ? rule.pattern : rule.pattern.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
        return new RegExp(source, rule.caseSensitive ? "gu" : "giu");
    }

    function clear() {
        for (const marker of markers) marker.dispose();
        markers.length = 0;
    }

    function paint() {
        scheduled = false;
        clear();
        const buffer = term.buffer.active;
        if (!patterns.length || buffer.type !== "normal") return;
        const cursor = buffer.baseY + buffer.cursorY;
        const end = Math.min(buffer.length, buffer.viewportY + term.rows);
        let remaining = maximumDecorations;
        for (let row = buffer.viewportY; row < end && remaining > 0; row++) {
            const line = buffer.getLine(row);
            if (!line) continue;
            // Map UTF-16 offsets back to terminal columns, including wide and combining cells.
            const columns = [];
            let content = "";
            let endColumn = 0;
            for (let index = 0; index < line.length; index++) {
                const cell = line.getCell(index);
                const width = cell.getWidth();
                if (!width) continue;
                const chars = cell.getChars() || " ";
                for (let offset = 0; offset < chars.length; offset++) columns.push(index);
                content += chars;
                endColumn = index + width;
            }
            content = content.trimEnd();
            let marker;
            for (const { rule, expression } of patterns) {
                for (const match of content.matchAll(expression)) {
                    if (!match[0].length) continue;
                    marker ??= term.registerMarker(row - cursor);
                    if (!marker) break;
                    const start = columns[match.index];
                    const endIndex = match.index + match[0].length;
                    const last = columns[endIndex - 1];
                    const width = Math.min(endColumn, last + line.getCell(last).getWidth()) - start;
                    term.registerDecoration({
                        marker, x: start, width, foregroundColor: rule.color,
                        backgroundColor: rule.background || undefined, layer: "bottom"
                    });
                    if (--remaining === 0) break;
                }
                if (!remaining) break;
            }
            if (marker) markers.push(marker);
        }
    }

    function schedule() {
        if (!scheduled && (patterns.length || markers.length)) {
            scheduled = true;
            requestAnimationFrame(paint);
        }
    }

    term.onWriteParsed(schedule);
    term.onScroll(schedule);
    term.onResize(schedule);
    term.buffer.onBufferChange(schedule);

    function field(type, label) {
        const input = document.createElement("input");
        input.type = type;
        input.setAttribute("aria-label", label);
        return input;
    }

    function addRow(rule = { pattern: "", regex: false, caseSensitive: false, color: "#141000", background: "#FFD65C" }) {
        if (rows.children.length >= maximumRules) return;
        const row = document.createElement("div");
        const pattern = field("text", "关键词");
        pattern.placeholder = "关键词或正则表达式";
        pattern.maxLength = 128;
        pattern.value = rule.pattern;
        const regex = field("checkbox", "正则");
        regex.checked = rule.regex;
        const exact = field("checkbox", "区分大小写");
        exact.checked = rule.caseSensitive;
        const color = field("color", "文字颜色");
        color.value = rule.color;
        color.title = "文字颜色";
        const background = field("color", "背景颜色");
        background.value = rule.background || "#ffd65c";
        const useBackground = field("checkbox", "使用背景色");
        useBackground.checked = Boolean(rule.background);
        background.disabled = !useBackground.checked;
        background.title = "背景颜色";
        useBackground.onchange = () => { background.disabled = !useBackground.checked; };
        const regexLabel = document.createElement("label");
        regexLabel.append(regex, "正则");
        const caseLabel = document.createElement("label");
        caseLabel.append(exact, "区分大小写");
        const backgroundLabel = document.createElement("label");
        backgroundLabel.append(useBackground, "背景", background);
        const remove = document.createElement("button");
        remove.type = "button";
        remove.textContent = "×";
        remove.setAttribute("aria-label", "删除规则");
        remove.onclick = () => {
            row.remove();
            add.disabled = false;
        };
        row.append(pattern, regexLabel, caseLabel, color, backgroundLabel, remove);
        rows.append(row);
        add.disabled = rows.children.length >= maximumRules;
    }

    add.onclick = () => addRow();
    document.getElementById("highlight-cancel").onclick = () => editor.close();
    editor.addEventListener("close", () => term.focus());
    editor.querySelector("form").addEventListener("submit", event => {
        event.preventDefault();
        const updated = [];
        for (const row of rows.children) {
            const [pattern, regex, exact, color, useBackground, background] = row.querySelectorAll("input");
            if (!pattern.value.trim()) continue;
            const rule = {
                pattern: pattern.value, regex: regex.checked, caseSensitive: exact.checked,
                color: color.value, background: useBackground.checked ? background.value : null
            };
            try { compile(rule); }
            catch {
                error.textContent = "正则表达式无效";
                pattern.focus();
                return;
            }
            updated.push(rule);
        }
        save(updated);
        editor.close();
    });

    return {
        get editing() { return editor.open; },
        edit() {
            if (editor.open) return;
            rows.replaceChildren();
            error.textContent = "";
            add.disabled = false;
            if (rules.length) rules.forEach(addRow);
            else addRow();
            editor.showModal();
        },
        apply(updated) {
            rules = [];
            patterns = [];
            for (const rule of updated.slice(0, maximumRules)) {
                if (!rule.pattern || rule.pattern.length > 128 || !/^#[0-9a-f]{6}$/i.test(rule.color)) continue;
                if (rule.background && !/^#[0-9a-f]{6}$/i.test(rule.background)) continue;
                try {
                    patterns.push({ rule, expression: compile(rule) });
                    rules.push(rule);
                } catch { /* Keep invalid saved expressions inactive. */ }
            }
            schedule();
        }
    };
}
