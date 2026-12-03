'use strict';

function newChangeId() {
    // Unique within the scene, which is all an id has to be: it names one edit
    // out of the ones in front of the author.
    return 'c' + Math.random().toString(36).slice(2, 10);
}

function suggestionAttributes(el) {
    el.setAttribute('data-nl-change', newChangeId());
    el.setAttribute('data-nl-author', window.NovalistEditorState.suggestionAuthor);
    el.setAttribute('data-nl-at', new Date().toISOString());
}

/** The <ins> the caret is already inside, if it belongs to this author. */
function currentInsertion() {
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0) return null;
    let node = sel.getRangeAt(0).startContainer;
    if (node.nodeType === 3) node = node.parentNode;
    const ins = node && node.closest ? node.closest('ins[data-nl-change]') : null;
    if (!ins) return null;
    return ins.getAttribute('data-nl-author') === window.NovalistEditorState.suggestionAuthor ? ins : null;
}

/** Types text as a suggestion, continuing the current run where there is one. */
function insertSuggested(text) {
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0) return;
    const range = sel.getRangeAt(0);

    // Typing over a selection is a replacement: the old words are proposed for
    // deletion rather than thrown away.
    if (!range.collapsed) markSelectionDeleted();

    const open = currentInsertion();
    if (open) {
        document.execCommand('insertText', false, text);
        return;
    }

    const ins = document.createElement('ins');
    suggestionAttributes(ins);
    ins.textContent = text;
    const at = window.getSelection().getRangeAt(0);
    at.insertNode(ins);

    const after = document.createRange();
    after.setStart(ins.firstChild, ins.firstChild.length);
    after.collapse(true);
    window.getSelection().removeAllRanges();
    window.getSelection().addRange(after);
}

/**
 * Marks whatever is selected as deleted, leaving the words in place.
 *
 * Text this author just suggested is taken back out instead of being marked:
 * proposing to delete your own unaccepted insertion is a round trip nobody
 * wants to read.
 */
function markSelectionDeleted() {
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0 || sel.getRangeAt(0).collapsed) return false;

    const scenes = window.NovalistWritingDocument?.enabled ? window.writingSelectedRanges() : [];
    if (scenes.length > 1) {
        let caret = null;
        for (const { range } of scenes) {
            sel.removeAllRanges();
            sel.addRange(range);
            if (markSelectionDeleted() && !caret) caret = sel.getRangeAt(0).cloneRange();
        }
        if (caret) { sel.removeAllRanges(); sel.addRange(caret); }
        return !!caret;
    }

    const range = sel.getRangeAt(0);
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
    if (slices.length === 0) return false;

    const author = window.NovalistEditorState.suggestionAuthor;
    const changeId = newChangeId();
    const at = new Date().toISOString();
    let changed = false;
    let caretNode = null;
    let caretOffset = 0;

    // Walk in reverse so splitting/removing later text nodes never invalidates earlier slices.
    for (let i = slices.length - 1; i >= 0; i--) {
        const { node: tn, start, end } = slices[i];
        const ownIns = tn.parentElement?.closest('ins[data-nl-change]');
        if (ownIns && ownIns.getAttribute('data-nl-author') === author) {
            // Drop this author's own pending insertion directly instead of wrapping it in <del>.
            tn.data = tn.data.slice(0, start) + tn.data.slice(end);
            changed = true;
            if (!ownIns.textContent && !ownIns.querySelector('img,hr,br')) {
                const parent = ownIns.parentNode;
                const index = Array.prototype.indexOf.call(parent.childNodes, ownIns);
                parent.removeChild(ownIns);
                if (!caretNode) { caretNode = parent; caretOffset = index; }
            } else if (!caretNode) {
                caretNode = tn;
                caretOffset = start;
            }
            continue;
        }
        const existingDel = tn.parentElement?.closest('del[data-nl-change]');
        if (existingDel) {
            if (!caretNode) {
                const parent = existingDel.parentNode;
                caretNode = parent;
                caretOffset = Array.prototype.indexOf.call(parent.childNodes, existingDel) + 1;
            }
            continue;
        }
        let target = tn;
        if (end < target.data.length) target.splitText(end);
        if (start > 0) target = target.splitText(start);
        const del = document.createElement('del');
        del.setAttribute('data-nl-change', changeId);
        del.setAttribute('data-nl-author', author);
        del.setAttribute('data-nl-at', at);
        target.parentNode.insertBefore(del, target);
        del.appendChild(target);
        changed = true;
        if (!caretNode) {
            const parent = del.parentNode;
            caretNode = parent;
            caretOffset = Array.prototype.indexOf.call(parent.childNodes, del) + 1;
        }
    }

    if (caretNode && caretNode.isConnected) {
        const after = document.createRange();
        after.setStart(caretNode, Math.min(caretOffset, caretNode.nodeType === Node.TEXT_NODE ? caretNode.data.length : caretNode.childNodes.length));
        after.collapse(true);
        sel.removeAllRanges();
        sel.addRange(after);
    }
    return changed;
}

/** Selects the text the native deletion would remove so it can be marked. */
function selectDeletionTarget(event) {
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0) return false;
    if (!sel.getRangeAt(0).collapsed) return true;
    const target = event.getTargetRanges?.()[0];
    if (target) {
        sel.setBaseAndExtent(target.startContainer, target.startOffset, target.endContainer, target.endOffset);
    } else {
        sel.modify('extend', event.inputType.endsWith('Backward') ? 'backward' : 'forward',
            event.inputType.startsWith('deleteWord') ? 'word' : 'character');
    }
    return !sel.getRangeAt(0).collapsed;
}

Object.assign(window, {
    newChangeId,
    suggestionAttributes,
    currentInsertion,
    insertSuggested,
    markSelectionDeleted,
    selectDeletionTarget
});
