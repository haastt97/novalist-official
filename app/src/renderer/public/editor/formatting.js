'use strict';

// ── Formatting Commands ─────────────────────────────────────────

function toggleBold() {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    document.execCommand('bold', false, null);
    notifyFormattingChanged();
}

function toggleItalic() {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    document.execCommand('italic', false, null);
    notifyFormattingChanged();
}

function toggleUnderline() {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    document.execCommand('underline', false, null);
    notifyFormattingChanged();
}

function toggleStrikethrough() {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    document.execCommand('strikeThrough', false, null);
    notifyFormattingChanged();
}

/**
 * Wraps each selected text run inside `range` using `createWrapper()` without
 * ever nesting block elements (such as `<p>`) inside an inline wrapper.
 */
function wrapRangeTextNodes(range, createWrapper) {
    const root = range.commonAncestorContainer;
    const slices = [];
    const collect = (tn) => {
        if (!tn.data || tn.parentElement?.closest('[data-editor-chrome]')) return;
        const start = tn === range.startContainer ? range.startOffset : 0;
        const end = tn === range.endContainer ? range.endOffset : tn.data.length;
        if (start < end) slices.push({ node: tn, start, end });
    };
    if (root.nodeType === Node.TEXT_NODE) {
        collect(root);
    } else {
        const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
        let tn;
        while ((tn = walker.nextNode())) {
            if (range.intersectsNode(tn)) collect(tn);
        }
    }
    const created = [];
    for (let i = slices.length - 1; i >= 0; i--) {
        const { node, start, end } = slices[i];
        let target = node;
        if (end < target.data.length) target.splitText(end);
        if (start > 0) target = target.splitText(start);
        const wrapper = createWrapper();
        target.parentNode.insertBefore(wrapper, target);
        wrapper.appendChild(target);
        created.unshift(wrapper);
    }
    return created;
}

/**
 * Marks a passage to come back to.
 *
 * A class rather than an inline colour, so a theme can restyle it and an
 * export can decide whether a highlight means anything in that format.
 */
function toggleHighlight() {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0 || sel.isCollapsed) return;

    const existing = highlightAncestor(sel.anchorNode);
    if (existing) {
        // Unwrap: the writer is done with that passage.
        const parent = existing.parentNode;
        while (existing.firstChild) parent.insertBefore(existing.firstChild, existing);
        parent.removeChild(existing);
        notifyFormattingChanged();
        window.NovalistEditorState.editor.dispatchEvent(new Event('input'));
        return;
    }

    const range = sel.getRangeAt(0);
    const created = wrapRangeTextNodes(range, () => {
        const mark = document.createElement('span');
        mark.className = 'nv-highlight';
        return mark;
    });
    if (created.length === 0) return;

    const next = document.createRange();
    next.setStartBefore(created[0]);
    next.setEndAfter(created[created.length - 1]);
    sel.removeAllRanges();
    sel.addRange(next);

    notifyFormattingChanged();
    window.NovalistEditorState.editor.dispatchEvent(new Event('input'));
}

function highlightAncestor(node) {
    while (node && node !== window.NovalistEditorState.editor) {
        if (node.nodeType === 1 && node.classList && node.classList.contains('nv-highlight'))
            return node;
        node = node.parentNode;
    }
    return null;
}

/** Turns the selection into a link, or removes the link it already is. */
function applyLink(href) {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    if (!href) {
        document.execCommand('unlink', false, null);
    } else {
        document.execCommand('createLink', false, href);
    }
    notifyFormattingChanged();
}

function alignLeft() {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    document.execCommand('justifyLeft', false, null);
    notifyFormattingChanged();
}

function alignCenter() {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    document.execCommand('justifyCenter', false, null);
    notifyFormattingChanged();
}

function alignRight() {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    document.execCommand('justifyRight', false, null);
    notifyFormattingChanged();
}

function alignJustify() {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    document.execCommand('justifyFull', false, null);
    notifyFormattingChanged();
}

/**
 * Sets the explicit text direction of the selected paragraphs, or with 'auto'
 * hands them back to their content. Alignment is left alone: its default
 * (start) follows the direction by itself.
 */
function setParagraphDirection(direction) {
    if (!['ltr', 'rtl', 'auto'].includes(direction)) return;
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    const blocks = selectedBlocks();
    if (blocks.length === 0) return;
    for (const block of blocks) {
        if (direction === 'auto') {
            block.style.removeProperty('direction');
            if (block.getAttribute('style') === '') block.removeAttribute('style');
            if (!block.hasAttribute('data-nv-auto-direction')) block.removeAttribute('dir');
            else block.setAttribute('dir', 'auto');
        } else {
            block.style.direction = direction;
            if (block.hasAttribute('dir') && !block.hasAttribute('data-nv-auto-direction')) block.setAttribute('dir', direction);
            releaseInnerDirection(block);
        }
        window.applyProseDirection(block);
    }
    window.refreshProseDirection();
    notifyFormattingChanged();
    window.NovalistEditorState.editor.dispatchEvent(new Event('input'));
}

// The items of a list each follow their own content until the list is given a
// direction; from then on they inherit it, as they do once the scene is reopened.
function releaseInnerDirection(block) {
    for (const inner of block.querySelectorAll('[data-nv-auto-direction]')) {
        if (inner.style.direction === 'ltr' || inner.style.direction === 'rtl') continue;
        inner.removeAttribute('data-nv-auto-direction');
        inner.removeAttribute('dir');
    }
}

/** Block elements (top-level children of the editor) touched by the selection. */
function selectedBlocks() {
    const selection = window.getSelection();
    if (!selection || selection.rangeCount === 0) return [];
    const range = selection.getRangeAt(0);
    const blocks = [];
    for (const block of window.proseBlocks()) {
        if (range.intersectsNode(block)) blocks.push(block);
    }
    // A collapsed caret inside a block still has to resolve to that block.
    if (blocks.length === 0) {
        const block = window.blockOf(range.startContainer);
        if (block) blocks.push(block);
    }
    return blocks;
}

/** The style id shared by the selected blocks, or '' for plain body text. */
function getParagraphStyle() {
    const blocks = selectedBlocks();
    if (blocks.length === 0) return '';
    const styleOf = (block) => {
        for (const cls of block.classList || []) {
            if (cls.startsWith(window.NovalistEditorState.PARAGRAPH_STYLE_PREFIX)) return cls.slice(window.NovalistEditorState.PARAGRAPH_STYLE_PREFIX.length);
        }
        return '';
    };
    const first = styleOf(blocks[0]);
    return blocks.every((b) => styleOf(b) === first) ? first : 'mixed';
}

/** Applies a named paragraph style to the selection; '' clears it. */
function setParagraphStyle(style) {
    if (!['', 'heading', 'subheading', 'blockquote', 'poetry'].includes(style)) return;
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    const blocks = selectedBlocks();
    if (blocks.length === 0) return;
    for (const block of blocks) {
        if (!block.classList) continue;
        const previousStyles = Array.from(block.classList).filter(cls => cls.startsWith(window.NovalistEditorState.PARAGRAPH_STYLE_PREFIX));
        block.classList.remove(...previousStyles);
        if (style) block.classList.add(window.NovalistEditorState.PARAGRAPH_STYLE_PREFIX + style);
        if (block.classList.length === 0) block.removeAttribute('class');
    }
    notifyFormattingChanged();
    // A class change is not typing, so no input event fires on its own — but
    // the host still has to hear about it or the style would never be saved.
    window.NovalistEditorState.editor.dispatchEvent(new Event('input'));
}

// Lists are real ul/ol structure rather than a paragraph style, because that is
// what every export format wants and what a pasted list already is.
function toggleBulletList() {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    document.execCommand('insertUnorderedList');
    notifyFormattingChanged();
    window.NovalistEditorState.editor.dispatchEvent(new Event('input'));
}

function toggleNumberList() {
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    document.execCommand('insertOrderedList');
    notifyFormattingChanged();
    window.NovalistEditorState.editor.dispatchEvent(new Event('input'));
}

// ── Formatting State ────────────────────────────────────────────

// What the writer sees: start and end resolve against the block's own direction.
function getAlignment() {
    const anchor = window.getSelection()?.anchorNode;
    const block = anchor && window.blockOf(anchor);
    if (!block) return 'left';
    const style = getComputedStyle(block);
    const rtl = style.direction === 'rtl';
    switch (style.textAlign) {
        case 'center': return 'center';
        case 'right': return 'right';
        case 'justify': return 'justify';
        case 'end': return rtl ? 'left' : 'right';
        case 'start': return rtl ? 'right' : 'left';
        default: return 'left';
    }
}

// The direction the caret's paragraph actually reads in, explicit or not. In a
// list that is the item the caret is in, which can differ from its neighbours.
function getDirection() {
    const anchor = window.getSelection()?.anchorNode;
    const block = anchor && window.blockOf(anchor);
    if (!block) return 'ltr';
    const element = anchor.nodeType === Node.ELEMENT_NODE ? anchor : anchor.parentElement;
    const item = element?.closest('li');
    const paragraph = item && block.contains(item) ? item : block;
    return getComputedStyle(paragraph).direction === 'rtl' ? 'rtl' : 'ltr';
}

function getFormattingState() {
    const selection = window.getSelection();
    const hasSelection = !!selection && !selection.isCollapsed && selection.toString().trim() !== '';
    let linkActive = false;
    let ancestor = selection && selection.anchorNode;
    while (ancestor && ancestor !== window.NovalistEditorState.editor) {
        if (ancestor.nodeType === Node.ELEMENT_NODE && ancestor.tagName === 'A') {
            linkActive = true;
            break;
        }
        ancestor = ancestor.parentNode;
    }
    const bold = document.queryCommandState('bold');
    const italic = document.queryCommandState('italic');
    const underline = document.queryCommandState('underline');
    const alignment = getAlignment();
    return {
        bold,
        italic,
        underline,
        hasSelection,
        linkActive,
        entityAtCaret: !hasSelection && !!window.findEntityAtCaret(),
        strikethrough: document.queryCommandState('strikeThrough'),
        highlight: !!highlightAncestor(window.getSelection() && window.getSelection().anchorNode),
        alignment,
        direction: getDirection(),
        paragraphStyle: getParagraphStyle(),
        bulletList: document.queryCommandState('insertUnorderedList'),
        numberList: document.queryCommandState('insertOrderedList')
    };
}

function notifyFormattingChanged() {
    const state = getFormattingState();
    window.sendMessage({ type: 'formattingChanged', ...state });
}

Object.assign(window, {
    toggleBold,
    toggleItalic,
    toggleUnderline,
    toggleStrikethrough,
    toggleHighlight,
    highlightAncestor,
    wrapRangeTextNodes,
    applyLink,
    alignLeft,
    alignCenter,
    alignRight,
    alignJustify,
    selectedBlocks,
    getParagraphStyle,
    setParagraphStyle,
    setParagraphDirection,
    toggleBulletList,
    toggleNumberList,
    getFormattingState,
    notifyFormattingChanged
});
