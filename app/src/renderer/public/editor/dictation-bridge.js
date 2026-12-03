'use strict';

// A live Range follows ordinary edits, but is invalidated when the host loads
// another scene. Layout and proofing must preserve it separately from the
// visible selection: moving a paragraph collapses its live Ranges to the parent.
let dictationAnchor = null;

function fallbackWritingSceneRoot() {
    const doc = window.NovalistWritingDocument;
    if (!doc?.enabled) return null;
    const preferred = window.getWritingSceneRoot?.();
    if (preferred?.isConnected) return preferred;
    for (const id of doc.order || []) {
        const root = doc.scenes?.get(id)?.root;
        if (root?.isConnected) return root;
    }
    if (doc.scenes) {
        for (const entry of doc.scenes.values()) {
            if (entry?.root?.isConnected) return entry.root;
        }
    }
    return null;
}

function endOfSceneRange(root) {
    const range = document.createRange();
    const target = root.lastElementChild || root;
    if (target !== root && target.childNodes.length === 1 && target.firstChild?.nodeName === 'BR') {
        range.setStart(target, 0);
        range.collapse(true);
    } else {
        range.selectNodeContents(target);
        range.collapse(false);
    }
    return range;
}

window.captureDictationAnchor = function (id) {
    const sel = window.getSelection();
    const writing = !!window.NovalistWritingDocument?.enabled;
    let range = sel && sel.rangeCount ? sel.getRangeAt(0).cloneRange() : null;
    let root = null;
    if (range && window.NovalistEditorState.editor.contains(range.startContainer)) {
        range.collapse(false);
        root = writing ? window.writingSceneOf(range.startContainer) : null;
    } else {
        range = null;
    }
    if (writing) {
        if (!root) {
            dictationAnchor = null;
            return false;
        }
    } else if (!range) {
        range = document.createRange();
        range.selectNodeContents(window.NovalistEditorState.editor);
        range.collapse(false);
    }
    dictationAnchor = { id, range, root, node: range.startContainer, offset: range.startOffset };
    return true;
};

window.focusDictationCaret = function () {
    // Focus preserves the editor's DOM selection while controls outside the
    // iframe are used. Collapse a selection after it, as local dictation does.
    window.NovalistEditorState.editor.focus({ preventScroll: true });
    const sel = window.getSelection();
    if (sel && sel.rangeCount && window.NovalistEditorState.editor.contains(sel.getRangeAt(0).startContainer)) {
        const writing = !!window.NovalistWritingDocument?.enabled;
        if (!writing || window.writingSceneOf(sel.getRangeAt(0).startContainer)) {
            sel.collapseToEnd();
            return true;
        }
    }
    const fallbackRoot = fallbackWritingSceneRoot();
    if (fallbackRoot && sel) {
        const range = endOfSceneRange(fallbackRoot);
        sel.removeAllRanges();
        sel.addRange(range);
        return true;
    }
    return false;
};

window.insertDictationText = function (id, text, paragraph, mergeClose, mergeOpen, tag) {
    if (!dictationAnchor || dictationAnchor.id !== id || window.NovalistEditorState.isComposing) return false;
    const range = dictationAnchor.range;
    if (dictationAnchor.root) {
        if (!dictationAnchor.root.isConnected || !dictationAnchor.root.contains(dictationAnchor.node)) return false;
        if (range.startContainer === dictationAnchor.root && dictationAnchor.node !== dictationAnchor.root) {
            range.setStart(dictationAnchor.node, dictationAnchor.offset);
            range.collapse(true);
        }
    }
    if (!window.NovalistEditorState.editor.contains(range.startContainer)) return false;
    const sel = window.getSelection();
    const saved = sel && sel.rangeCount ? sel.getRangeAt(0).cloneRange() : null;
    const following = saved && saved.collapsed && saved.startContainer === range.startContainer
        && saved.startOffset === range.startOffset;
    const active = document.activeElement;
    const node = range.startContainer;
    let attachPunctuation = false;
    // A pause can separate dialogue from its speech tag. Repair only the
    // generated closing punctuation, without asking the model to rewrite it.
    if (tag && node.nodeType === 3) {
        const preceding = node.textContent.slice(0, range.startOffset);
        if (preceding.endsWith(tag.close)) {
            const speech = preceding.slice(0, -tag.close.length);
            const removePeriod = speech.endsWith('.');
            const removeComma = tag.language === 'de' && speech.endsWith(',');
            const count = tag.close.length + (removePeriod || removeComma ? 1 : 0);
            range.setStart(node, range.startOffset - count);
            text = (tag.language === 'de' ? tag.close + ',' : (removePeriod ? ',' : '') + tag.close) + ' ' + text;
            attachPunctuation = true;
        }
    }
    // Only remove a quote we just generated, still immediately at the anchor.
    if (mergeClose) {
        if (node.nodeType === 3 && node.textContent.slice(0, range.startOffset).endsWith(mergeClose)) {
            range.setStart(node, range.startOffset - mergeClose.length);
        } else {
            text = mergeOpen + text;
        }
    }
    const element = node.nodeType === 3 ? node.parentElement : node;
    const block = element.closest('p,div,li,h1,h2,h3,blockquote') || window.NovalistEditorState.editor;
    const before = document.createRange();
    before.selectNodeContents(block);
    before.setEnd(range.startContainer, range.startOffset);
    const prefix = before.toString();
    if (prefix.trim()) {
        text = (paragraph ? '\n' : attachPunctuation || /\s$/.test(prefix) || /^[,.;:!?]/.test(text) ? '' : ' ') + text;
    }
    window.NovalistEditorState.editor.focus();
    sel.removeAllRanges();
    sel.addRange(range);
    if (window.NovalistEditorState.suggestionMode) window.insertSuggested(text);
    else if (!document.execCommand('insertText', false, text)) return false;
    dictationAnchor.range = sel.getRangeAt(0).cloneRange();
    dictationAnchor.range.collapse(false);
    dictationAnchor.node = dictationAnchor.range.startContainer;
    dictationAnchor.offset = dictationAnchor.range.startOffset;
    if (saved && !following && window.NovalistEditorState.editor.contains(saved.startContainer)) {
        sel.removeAllRanges();
        sel.addRange(saved);
    }
    if (active && active !== window.NovalistEditorState.editor && active.focus) active.focus();
    window.NovalistEditorState.editor.dispatchEvent(new Event('input', { bubbles: true }));
    return true;
};

window.applyInlineActionResult = function (json) {
    try {
        var payload = typeof json === 'string' ? JSON.parse(json) : json;
        if (!payload || !window.NovalistEditorState.pendingInlineAction) return;
        const pending = window.NovalistEditorState.pendingInlineAction;
        if (payload.actionId !== pending.id || (payload.requestId !== undefined && payload.requestId !== pending.requestId)) return;
        if (payload.cancelled || payload.disposition === 'information') { window.NovalistEditorState.pendingInlineAction = null; return; }
        if (payload.error) { window.NovalistEditorState.pendingInlineAction = null; return; }

        const range = window.NovalistEditorState.pendingInlineAction.range;
        if (pending.endpoints?.some(({ root, node }) => !root?.isConnected || !root.contains(node)) ||
            !window.NovalistEditorState.editor.contains(range.startContainer) || range.toString() !== pending.originalText) {
            window.NovalistEditorState.pendingInlineAction = null;
            return;
        }
        const disposition = payload.disposition || 'replace';
        const text = payload.text || '';
        const insert = (value) => {
            if (payload.asSuggestion || window.NovalistEditorState.suggestionMode) {
                if (value) window.insertSuggested(value);
                else window.markSelectionDeleted();
            } else {
                if (window.NovalistWritingDocument?.enabled) window.deleteWritingSelection();
                document.execCommand('insertText', false, value);
            }
        };
        window.NovalistEditorState.editor.focus();

        const sel = window.getSelection();
        sel.removeAllRanges();
        sel.addRange(range);

        if (disposition === 'insertAtCaret') {
            // Replaces nothing. With a selection this collapses to its end,
            // which is what "carry on from here" means either way.
            range.collapse(false);
            insert(text);
        } else if (disposition === 'insertAfter') {
            range.collapse(false);
            insert('\n' + text);
        } else {
            insert(text);
        }

        window.NovalistEditorState.pendingInlineAction = null;
        try { window.NovalistEditorState.editor.dispatchEvent(new Event('input', { bubbles: true })); } catch (error) { console.warn("editor: operation failed", error instanceof Error ? error.name : typeof error); }
    } catch {
        window.NovalistEditorState.pendingInlineAction = null;
    }
};

Object.defineProperties(window.NovalistEditorState, {
    dictationAnchor: { get() { return dictationAnchor; }, set(value) { dictationAnchor = value; } }
});
