'use strict';

function currentDictationRange() {
    const anchor = window.NovalistEditorState.dictationAnchor;
    if (!anchor) return null;
    const { range, root, node, offset } = anchor;
    if (root) {
        if (!root.isConnected || !root.contains(node)) return null;
        // Moving an intact paragraph can strand the live range on its page
        // wrapper. Recover before proofing saves that position as the new caret.
        // Keep live offsets for ordinary edits inside the original text node.
        const container = range.startContainer;
        if (container !== node && (container.contains(node) || container.classList?.contains('nv-page'))) {
            if (offset > (node.nodeType === Node.TEXT_NODE ? node.length : node.childNodes.length)) return null;
            range.setStart(node, offset);
            range.collapse(true);
        }
        if (!root.contains(range.startContainer)) return null;
    }
    return range;
}

function captureDictationPosition() {
    const range = currentDictationRange();
    if (!range) return null;
    const node = range.startContainer;
    if (!window.NovalistEditorState.editor.contains(node)) return null;
    const block = window.getContainingBlock(node) || window.NovalistEditorState.editor;
    const before = document.createRange();
    before.selectNodeContents(block);
    before.setEnd(node, range.startOffset);
    return { anchor: window.NovalistEditorState.dictationAnchor, node, offset: range.startOffset,
        block, textOffset: before.toString().length };
}

function restoreDictationPosition(saved, textNodesChanged = false) {
    if (!saved || window.NovalistEditorState.dictationAnchor !== saved.anchor) return;
    // Pagination moves intact nodes; proofing splits and merges text nodes.
    // A block-relative text offset also distinguishes empty paragraphs.
    const point = textNodesChanged && window.NovalistEditorState.editor.contains(saved.block)
        ? window.textPointInElement(saved.block, saved.textOffset) : saved;
    if (!window.NovalistEditorState.editor.contains(point.node) ||
        (saved.anchor.root && (!saved.anchor.root.isConnected || !saved.anchor.root.contains(point.node)))) {
        window.NovalistEditorState.dictationAnchor = null;
        return;
    }
    try {
        window.NovalistEditorState.dictationAnchor.range.setStart(point.node, point.offset);
        window.NovalistEditorState.dictationAnchor.range.collapse(true);
        window.NovalistEditorState.dictationAnchor.node = point.node;
        window.NovalistEditorState.dictationAnchor.offset = point.offset;
    } catch { window.NovalistEditorState.dictationAnchor = null; }
}

Object.assign(window, {
    currentDictationRange,
    captureDictationPosition,
    restoreDictationPosition
});
