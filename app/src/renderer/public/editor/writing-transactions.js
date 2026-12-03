'use strict';

function queueWritingChanges() {
    const state = window.NovalistWritingDocument;
    if (!state.enabled || window.NovalistEditorState.isComposing) return;
    window.collectWritingMutations(state.observer?.takeRecords() || []);
    const changes = [];
    for (const id of state.dirty) {
        const entry = state.scenes.get(id);
        if (!entry) continue;
        const afterHtml = window.serializeWritingScene(id);
        if (afterHtml === entry.snapshot.html) continue;
        const { bookId, draftId, chapterGuid, sceneId, html, hash, revision } = entry.snapshot;
        changes.push({ ref: { bookId, draftId, chapterGuid, sceneId }, expectedRevision: revision,
            expectedHash: hash, beforeHtml: html, afterHtml });
        entry.snapshot = { ...entry.snapshot, html: afterHtml, revision: revision + 1 };
        entry.pendingProseRevision = revision + 1;
        entry.normalized = window.cleanContentRoot(entry.root);
    }
    state.dirty.clear();
    // An edit begins where its first input found the caret, so undo returns
    // there. Only an edit no input announced still begins where the previous
    // one ended. The next edit records its own start: carried over, this one
    // would send its undo to wherever the writer last worked.
    const beforeSelection = state.beforeSelection || state.endSelection || null;
    state.beforeSelection = null;
    if (!changes.length) return;
    const annotationTransfers = state.annotationTransfers?.splice(0) || [];
    state.endSelection = window.getWritingSelection();
    state.pending.push({ id: crypto.randomUUID(), context: state.context, origin: state.origin,
        kind: state.kind || 'input', changes, annotationChanges: [],
        ...(annotationTransfers.length ? { annotationTransfers } : {}),
        beforeSelection, afterSelection: state.endSelection });
    state.kind = 'input';
}

function captureWritingChanges() {
    queueWritingChanges();
    return window.NovalistWritingDocument.pending.splice(0);
}

function writingSelectedRanges() {
    const selection = window.getSelection();
    if (!selection?.rangeCount) return [];
    const selected = selection.getRangeAt(0);
    const state = window.NovalistWritingDocument;
    const first = window.writingPointFromDom(selected.startContainer, selected.startOffset)?.sceneId;
    const last = window.writingPointFromDom(selected.endContainer, selected.endOffset)?.sceneId;
    const start = state.order.indexOf(first), end = state.order.indexOf(last);
    if (start < 0 || end < 0) return [];
    const ids = state.order.slice(start, end + 1).filter(id => selected.collapsed || selected.intersectsNode(state.scenes.get(id).root));
    return ids.map(id => {
        const root = state.scenes.get(id).root;
        const range = document.createRange();
        range.selectNodeContents(root);
        if (id === first && root.contains(selected.startContainer)) range.setStart(selected.startContainer, selected.startOffset);
        if (id === last && root.contains(selected.endContainer)) range.setEnd(selected.endContainer, selected.endOffset);
        return { id, root, range };
    });
}

function deleteWritingSelection() {
    const ranges = writingSelectedRanges();
    if (ranges.length < 2) return false;
    const state = window.NovalistWritingDocument;
    state.beforeSelection ||= window.getWritingSelection();
    for (const { id, root, range } of ranges) {
        state.dirty.add(id);
        range.deleteContents();
        if (!root.firstChild) root.replaceChildren(window.sceneContentFragment('<p><br></p>'));
    }
    const selection = window.getSelection();
    ranges[0].range.collapse(true);
    ensureWritingCaret(ranges[0].range);
    selection.removeAllRanges();
    selection.addRange(ranges[0].range);
    return true;
}

function ensureWritingCaret(range) {
    const root = window.writingSceneOf(range.startContainer);
    if (!root || !range.collapsed) return;
    const blocks = 'p,div,h1,h2,h3,h4,h5,h6,blockquote,li';
    if (range.startContainer === root) {
        const next = root.childNodes[range.startOffset];
        const child = next || root.lastChild;
        const block = child?.matches?.(blocks) ? child : child?.querySelector?.(blocks);
        if (block) range.setStart(block, next ? 0 : block.childNodes.length);
        range.collapse(true);
    }
    const element = range.startContainer.nodeType === Node.TEXT_NODE ? range.startContainer.parentElement : range.startContainer;
    const block = element.closest?.(blocks);
    if (!block || !root.contains(block) || block.textContent || block.children.length) return;
    block.appendChild(document.createElement('br'));
    range.setStart(block, 0);
    range.collapse(true);
}

function writingParagraphPoint(node, offset) {
    while (node.nodeType === Node.ELEMENT_NODE && (node.hasAttribute('data-writing-scene') || node.classList.contains('nv-page'))) {
        const child = node.childNodes[offset] || node.lastChild;
        if (!child || child.nodeType === Node.ELEMENT_NODE && !child.firstChild) break;
        const atStart = offset < node.childNodes.length;
        node = child;
        offset = atStart ? 0 : node.nodeType === Node.TEXT_NODE ? node.data.length : node.childNodes.length;
    }
    return [node, offset];
}

function ensureWritingParagraph() {
    const selection = window.getSelection();
    if (!selection?.rangeCount) return;
    const root = window.writingSceneOf(selection.getRangeAt(0).startContainer);
    if (!root) return;
    const anchor = writingParagraphPoint(selection.anchorNode, selection.anchorOffset);
    const focus = writingParagraphPoint(selection.focusNode, selection.focusOffset);
    if (anchor[0] !== selection.anchorNode || focus[0] !== selection.focusNode) {
        selection.setBaseAndExtent(...anchor, ...focus);
    }
    const range = selection.getRangeAt(0);
    const blocks = 'address,article,aside,blockquote,div,dl,dt,dd,figure,figcaption,footer,header,' +
        'h1,h2,h3,h4,h5,h6,hr,li,main,nav,ol,p,pre,section,table,thead,tbody,tfoot,tr,td,th,ul';
    const isBlock = node => node.nodeType === Node.ELEMENT_NODE && (node.matches(blocks) || node.querySelector(blocks) !== null);
    let node = range.startContainer;
    if (node === root || node.nodeType === Node.ELEMENT_NODE && node.classList.contains('nv-page')) {
        node = node.childNodes[range.startOffset] || node.lastChild;
    }
    if (!node) return;
    while (node.parentNode !== root && !node.parentElement?.classList.contains('nv-page')) {
        if (isBlock(node) || !node.parentNode) return;
        node = node.parentNode;
    }
    if (isBlock(node)) return;
    const parent = node.parentNode;
    let first = node, after = node.nextSibling;
    while (first.previousSibling && !isBlock(first.previousSibling)) first = first.previousSibling;
    while (after && !isBlock(after)) after = after.nextSibling;
    const children = Array.from(parent.childNodes);
    const start = children.indexOf(first), end = after ? children.indexOf(after) : children.length;
    const paragraph = document.createElement('p');
    parent.insertBefore(paragraph, first);
    for (const child of children.slice(start, end)) paragraph.appendChild(child);
    const remap = ([node, offset]) => {
        if (node !== parent) return [node, offset];
        if (offset >= start && offset <= end) return [paragraph, offset - start];
        return [parent, offset < start ? offset : offset - (end - start) + 1];
    };
    selection.setBaseAndExtent(...remap(anchor), ...remap(focus));
}

function restoreWritingRootCaret() {
    const nativeSelection = window.getSelection();
    if (nativeSelection?.isCollapsed && nativeSelection.anchorNode === window.NovalistEditorState.editor) {
        window.restoreWritingSelection(window.getWritingSelection());
    }
}

function confineWritingSelection({ root, range }) {
    const selection = window.getSelection();
    if (root.contains(selection.anchorNode) && root.contains(selection.focusNode)) return;
    selection.removeAllRanges();
    selection.addRange(range);
}

function isDeletableNode(node, backwards) {
    if (!node) return false;
    if (node.nodeType === Node.TEXT_NODE) return node.data.length > 0;
    if (node.nodeType !== Node.ELEMENT_NODE || node.hasAttribute('data-editor-chrome')) return false;
    if (node.nodeName === 'BR') {
        if (!node.previousSibling && !node.nextSibling) return false;
        if (!backwards && !node.nextSibling) return false;
        return true;
    }
    if (node.matches('img,hr,table,sup')) return true;
    if (node.classList.contains('nv-page')) return node.childNodes.length > 0;
    if (node.matches('p,div,h1,h2,h3,h4,h5,h6,blockquote,ul,ol,li,pre,section')) return true;
    return node.textContent.length > 0 || node.querySelector('img,hr,br,table,sup') !== null;
}

function hasDeletableBoundaryContent(root, range, backwards) {
    let node = backwards ? range.startContainer : range.endContainer;
    const offset = backwards ? range.startOffset : range.endOffset;
    if (node.nodeType === Node.TEXT_NODE) {
        if (backwards ? offset > 0 : offset < node.data.length) return true;
    } else if (node.nodeType === Node.ELEMENT_NODE) {
        if (backwards) {
            for (let i = offset - 1; i >= 0; i--) {
                if (isDeletableNode(node.childNodes[i], true)) return true;
            }
        } else {
            for (let i = offset; i < node.childNodes.length; i++) {
                if (isDeletableNode(node.childNodes[i], false)) return true;
            }
        }
    }
    while (node && node !== root) {
        let sibling = backwards ? node.previousSibling : node.nextSibling;
        while (sibling) {
            if (isDeletableNode(sibling, backwards)) return true;
            sibling = backwards ? sibling.previousSibling : sibling.nextSibling;
        }
        node = node.parentNode;
    }
    return false;
}

function writingBeforeInput(event) {
    const state = window.NovalistWritingDocument;
    if (!state.enabled || event.defaultPrevented || event.target.closest?.('[data-editor-chrome]')) return;
    const started = state.beforeSelection;
    state.beforeSelection ||= window.getWritingSelection();
    if (window.NovalistEditorState.isComposing) return;
    restoreWritingRootCaret();
    if (event.inputType === 'historyUndo' || event.inputType === 'historyRedo') {
        event.preventDefault();
        window.sendMessage({ type: 'writingHistoryRequested', direction: event.inputType === 'historyUndo' ? 'undo' : 'redo' });
        return;
    }
    const ranges = writingSelectedRanges();
    if (ranges.length === 1) confineWritingSelection(ranges[0]);
    if (event.inputType === 'insertParagraph') ensureWritingParagraph();
    const format = { formatBold: 'toggleBold', formatItalic: 'toggleItalic', formatUnderline: 'toggleUnderline' }[event.inputType];
    if (ranges.length > 1 && format) {
        event.preventDefault();
        window[format]();
        return;
    }
    if (ranges.length > 1 && !event.inputType.startsWith('format')) {
        if (window.NovalistEditorState.suggestionMode) return;
        deleteWritingSelection();
        if (event.inputType.startsWith('delete')) {
            event.preventDefault();
            window.NovalistEditorState.editor.dispatchEvent(new Event('input'));
        }
        return;
    }
    const current = ranges[0];
    if (!current || !current.range.collapsed || !event.inputType.startsWith('delete')) return;
    const backwards = event.inputType.endsWith('Backward');
    if (!hasDeletableBoundaryContent(current.root, current.range, backwards)) {
        event.preventDefault();
        // Nothing was deleted, so no edit begins at the edge of the scene.
        state.beforeSelection = started;
    }
}

function prepareWritingPaste() {
    restoreWritingRootCaret();
    const ranges = writingSelectedRanges();
    if (!ranges.length) return false;
    window.NovalistWritingDocument.beforeSelection ||= window.getWritingSelection();
    if (ranges.length > 1) {
        if (!window.NovalistEditorState.suggestionMode) deleteWritingSelection();
    } else confineWritingSelection(ranges[0]);
    ensureWritingParagraph();
    return true;
}

function writingSelectedContent(root, range) {
    const container = document.createElement('div');
    container.appendChild(range.cloneContents());
    let ancestor = range.commonAncestorContainer;
    if (ancestor.nodeType !== Node.ELEMENT_NODE) ancestor = ancestor.parentElement;
    while (ancestor && ancestor !== root && root.contains(ancestor) &&
        ancestor.matches('a,b,strong,i,em,u,s,strike,span,sup,sub,code,mark,del,ins,font') &&
        !ancestor.hasAttribute('data-editor-chrome')) {
        const wrapper = ancestor.cloneNode(false);
        wrapper.append(...container.childNodes);
        container.appendChild(wrapper);
        ancestor = ancestor.parentElement;
    }
    container.querySelectorAll('[data-editor-chrome]').forEach(node => node.remove());
    window.stripRuntimeProseDirection?.(container);
    return container;
}

window.writingSelectedContent = writingSelectedContent;

function writingClipboard(event) {
    if (!window.NovalistWritingDocument.enabled || !event.clipboardData) return;
    const ranges = writingSelectedRanges();
    if (!ranges.length || window.getSelection().isCollapsed) return;
    const fragments = ranges.map(({ root, range }) => writingSelectedContent(root, range));
    event.preventDefault();
    event.clipboardData.setData('text/html', window.novalistClipboardMark + fragments.map(root => root.innerHTML).join(''));
    event.clipboardData.setData('text/plain', fragments.map(root => window.writingSceneText(root).replace(/\n$/, '')).join('\n'));
    if (event.type === 'cut') {
        if (window.NovalistEditorState.suggestionMode) window.markSelectionDeleted();
        else if (!deleteWritingSelection()) {
            const { root, range, id } = ranges[0];
            range.deleteContents();
            if (!root.textContent && !root.querySelector('img,hr,table')) {
                root.replaceChildren(window.sceneContentFragment('<p><br></p>'));
                const point = { sceneId: id, offset: 0, affinity: 'after' };
                window.restoreWritingSelection({ anchor: point, focus: point });
            }
        }
        window.NovalistEditorState.editor.dispatchEvent(new Event('input'));
    }
}

const writingRoot = window.NovalistEditorState.editor;
writingRoot.addEventListener('keydown', event => {
    if (!window.NovalistWritingDocument.enabled || window.NovalistEditorState.isComposing ||
        (!event.ctrlKey && !event.metaKey) || event.altKey) return;
    const key = window.NovalistShortcutKeys.key(event);
    if (key !== 'z' && key !== 'y') return;
    event.preventDefault();
    event.stopImmediatePropagation();
    window.sendMessage({ type: 'writingHistoryRequested', direction: key === 'y' || event.shiftKey ? 'redo' : 'undo' });
}, true);
writingRoot.addEventListener('beforeinput', writingBeforeInput, true);
writingRoot.addEventListener('copy', writingClipboard);
writingRoot.addEventListener('cut', writingClipboard);
Object.assign(window, { queueWritingChanges, captureWritingChanges, writingSelectedRanges, deleteWritingSelection, ensureWritingCaret, prepareWritingPaste });

function writingIsolatedCommand(root, range, command, args) {
    const editor = window.NovalistEditorState.editor;
    const attributes = [editor, root].map(node => node.getAttribute('contenteditable'));
    try {
        editor.contentEditable = 'false';
        root.contentEditable = 'true';
        root.focus({ preventScroll: true });
        window.getSelection().removeAllRanges();
        window.getSelection().addRange(range);
        command(...args);
    } finally {
        [editor, root].forEach((node, index) => {
            if (attributes[index] === null) node.removeAttribute('contenteditable');
            else node.setAttribute('contenteditable', attributes[index]);
        });
    }
}

function writingFormatCommand(command, args, isolate) {
    const state = window.NovalistWritingDocument;
    if (!state.enabled) return command(...args);
    const selection = window.getWritingSelection();
    state.beforeSelection ||= selection;
    state.kind = 'format';
    const ranges = writingSelectedRanges();
    if (ranges.length < 2 && !isolate) return command(...args);
    const nativeSelection = window.getSelection();
    try {
        for (const { id, root, range } of ranges) {
            nativeSelection.removeAllRanges();
            nativeSelection.addRange(range);
            state.dirty.add(id);
            if (isolate) writingIsolatedCommand(root, range, command, args);
            else command(...args);
        }
    } finally {
        window.NovalistEditorState.editor.focus({ preventScroll: true });
        window.restoreWritingSelection(selection);
    }
    window.NovalistEditorState.editor.dispatchEvent(new Event('input'));
}

for (const name of ['toggleBold', 'toggleItalic', 'toggleUnderline', 'toggleStrikethrough',
    'toggleHighlight', 'applyLink', 'alignLeft', 'alignCenter', 'alignRight', 'alignJustify',
    'setParagraphStyle', 'setParagraphDirection', 'toggleBulletList', 'toggleNumberList']) {
    const command = window[name];
    if (command) window[name] = (...args) => writingFormatCommand(command, args,
        name === 'toggleBulletList' || name === 'toggleNumberList');
}
