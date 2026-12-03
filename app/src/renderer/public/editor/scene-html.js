const { sanitizeSceneHtml, sanitizeSceneFragment } = window.NovalistSceneSanitizer.createSceneSanitizer(window, window.DOMPurify);
window.sanitizeSceneHtml = sanitizeSceneHtml;
window.sanitizeSceneFragment = sanitizeSceneFragment;

function sceneContentFragment(html) {
    const fragment = sanitizeSceneFragment(html);
    // Scene files may be formatted with newlines between HTML blocks. The
    // editors use pre-wrap for prose, which would paint each of those source
    // separators as an extra blank line. Only remove whitespace bounded by
    // blocks (or the container edge); inline spaces, verse, plain text and
    // explicit empty paragraphs remain author content.
    const blocks = new Set([
        'ADDRESS', 'ARTICLE', 'ASIDE', 'BLOCKQUOTE', 'DIV', 'DL', 'DT', 'DD',
        'FIGURE', 'FIGCAPTION', 'FOOTER', 'HEADER', 'H1', 'H2', 'H3', 'H4',
        'H5', 'H6', 'HR', 'LI', 'MAIN', 'NAV', 'OL', 'P', 'PRE', 'SECTION',
        'TABLE', 'THEAD', 'TBODY', 'TFOOT', 'TR', 'TD', 'TH', 'UL'
    ]);
    const walker = document.createTreeWalker(fragment, NodeFilter.SHOW_TEXT);
    const separators = [];
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
        if (!/^[\t\r\n ]+$/.test(node.data) || node.parentElement?.closest('pre, .nv-style-poetry')) continue;
        const before = node.previousSibling;
        const after = node.nextSibling;
        const beforeBlock = before && blocks.has(before.nodeName);
        const afterBlock = after && blocks.has(after.nodeName);
        if ((!before || beforeBlock) && (!after || afterBlock) && (beforeBlock || afterBlock)) {
            separators.push(node);
        }
    }
    separators.forEach(node => node.remove());
    window.applyProseDirection?.(fragment);
    return fragment;
}

window.sceneContentFragment = sceneContentFragment;

// Leads the HTML the writing editor copies. Its prose comes out of pre-wrap
// with no style to say so, and a line break typed there has to survive the
// trip through the clipboard.
const novalistClipboardMark = '<meta name="generator" content="Novalist">';
const clipboardSpace = /[\t\n\f\r ]+/g;
// The blocks a paste keeps. Anything else is unwrapped into the line around
// it, where the space between two table cells is what keeps their words apart.
const clipboardLineBreaks = new Set(['BLOCKQUOTE', 'BR', 'DIV', 'H1', 'H2', 'H3', 'H4', 'H5', 'H6', 'LI', 'OL', 'P', 'UL']);

// Windows hands a paste the whole CF_HTML document: the copied fragment
// between two comments, inside the tags that enclosed it at the source. The
// line breaks that format that envelope are not part of what was copied.
function clipboardFragmentSource(html) {
    const start = /<!--\s*StartFragment\s*-->/i.exec(html);
    const end = start && Array.from(html.matchAll(/<!--\s*EndFragment\s*-->/gi)).pop();
    if (!end || end.index < start.index + start[0].length) return html;
    return html.slice(0, start.index).replace(/[\t\n\f\r ]+$/, '') +
        html.slice(start.index + start[0].length, end.index) +
        html.slice(end.index + end[0].length).replace(clipboardSpace, '');
}

function keepsClipboardSpace(element, inherited) {
    const declared = element.style?.whiteSpaceCollapse || element.style?.whiteSpace;
    if (/^(collapse|normal|nowrap|initial)$/.test(declared)) return false;
    return /^(pre|break-spaces)/.test(declared) || inherited || element.nodeName === 'PRE';
}

// White space alone between two blocks was never text. At the end of a line
// only a run that held a line break goes: a plain space there may be one the
// writer selected, and it keeps a pasted word apart from the one after it.
function endClipboardLine(line) {
    if (!line.content) line.nodes.forEach(node => node.remove());
    else if (line.wrapped) {
        const last = line.nodes.at(-1);
        last.data = last.data.slice(0, -1);
        if (!last.data) last.remove();
    }
    Object.assign(line, { nodes: [], content: false, spaced: false, wrapped: false, broken: true });
}

// Lays the fragment's white space out the way its source did. A run collapses
// to one space, and a run with a line break in it is source formatting, which
// leaves nothing at either end of a line.
function collapseClipboardSpace(parent, line, kept) {
    for (const node of Array.from(parent.childNodes)) {
        if (node.nodeType === Node.ELEMENT_NODE) {
            const breaks = clipboardLineBreaks.has(node.nodeName);
            if (breaks) endClipboardLine(line);
            collapseClipboardSpace(node, line, keepsClipboardSpace(node, kept));
            if (breaks) endClipboardLine(line);
        } else if (node.nodeType === Node.TEXT_NODE && kept) {
            Object.assign(line, { content: true, spaced: false, wrapped: false });
        } else if (node.nodeType === Node.TEXT_NODE) {
            const text = node.data.replace(clipboardSpace, run => /[\n\f\r]/.test(run) ? '\n' : ' ');
            const leads = text[0] === '\n' ? line.spaced || !line.content : text[0] === ' ' && line.spaced;
            node.data = (leads ? text.slice(1) : text).replace(/\n/g, ' ');
            if (!node.data) { node.remove(); continue; }
            line.nodes.push(node);
            line.content ||= /[^ ]/.test(node.data);
            line.spaced = node.data.endsWith(' ');
            line.wrapped = text.endsWith('\n');
        }
    }
}

// Clipboard HTML is written for a renderer that collapses white space: a word
// processor wraps its source lines and sets its paragraphs apart with blank
// ones. The editors lay prose out with pre-wrap, where each of those would
// paint as a line break the writer never typed.
function pastedSceneFragment(html) {
    const fragment = sanitizeSceneFragment(clipboardFragmentSource(html));
    if (html.includes(novalistClipboardMark)) return fragment;
    const line = { nodes: [], content: false, spaced: false, wrapped: false, broken: false };
    collapseClipboardSpace(fragment, line, false);
    // Words copied from inside a paragraph end mid-line and keep their last space.
    if (line.content || line.broken) endClipboardLine(line);
    return fragment;
}

/** One declaration of an inline style, by its exact name: Word's mso-bidi-font-weight is not font-weight. */
function pastedStyleValue(style, property) {
    const declaration = style.split(';').map(part => part.split(':')).find(([name]) => name.trim().toLowerCase() === property);
    return declaration ? declaration.slice(1).join(':').trim().toLowerCase() : '';
}

Object.assign(window, { novalistClipboardMark, pastedSceneFragment, pastedStyleValue });

window.applyFrameTheme = function (colors, properties) {
    properties.forEach((property, index) => {
        if (index < 2 || colors[index]) {
            document.documentElement.style.setProperty(property, colors[index]);
        }
    });
};

// Native rich-text drops bypass the paste handler. Keep in-editor moves native
// (including their undo history), but sanitize HTML arriving from other pages.
let sceneHtmlInternalDrag = false;
document.addEventListener('dragstart', () => { sceneHtmlInternalDrag = true; });
document.addEventListener('dragend', () => { sceneHtmlInternalDrag = false; });
document.addEventListener('drop', (event) => {
    if (sceneHtmlInternalDrag) return;
    const html = event.dataTransfer?.getData('text/html');
    const target = event.target instanceof Element
        ? event.target.closest('[contenteditable="true"]') : null;
    if (!html || !target) return;
    event.preventDefault();
    const range = document.caretRangeFromPoint(event.clientX, event.clientY);
    if (!range || !target.contains(range.startContainer)) return;
    const selection = window.getSelection();
    if (!selection) return;
    target.focus({ preventScroll: true });
    selection.removeAllRanges();
    selection.addRange(range);
    document.execCommand('insertHTML', false, sanitizeSceneHtml(html));
});
