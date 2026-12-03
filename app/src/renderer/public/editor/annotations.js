'use strict';

// ── Inline Comments ─────────────────────────────────────────────

const COMMENT_BLOCK_SELECTOR = 'p,h1,h2,h3,h4,h5,h6,li,blockquote,pre,td,th';

function createCommentSpan(commentId) {
    const span = document.createElement('span');
    span.className = 'nv-comment';
    span.setAttribute('data-comment-id', commentId);
    return span;
}

function collectCommentTextSlices(range) {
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
    return slices;
}

function wrapSingleBlockComment(range, slices, commentId) {
    const block = slices[0].node.parentElement?.closest(COMMENT_BLOCK_SELECTOR) || null;
    if (!block) return null;
    for (let i = 1; i < slices.length; i++) {
        if ((slices[i].node.parentElement?.closest(COMMENT_BLOCK_SELECTOR) || null) !== block) {
            return null;
        }
    }

    const first = slices[0];
    const last = slices[slices.length - 1];
    const work = document.createRange();
    work.setStart(first.node, first.start);
    work.setEnd(last.node, last.end);

    const atNodeEnd = (node, offset) => node.nodeType === Node.TEXT_NODE
        ? offset === node.data.length
        : offset === node.childNodes.length;

    // Expand across any inline element (e.g. <b>scene.</b>) whose entire
    // contents fall within the selection, without lifting partially selected
    // inline ancestors (which would duplicate tags via extractContents).
    while (work.startContainer !== block || work.endContainer !== block) {
        const startParent = work.startContainer !== block ? work.startContainer.parentNode : null;
        const endParent = work.endContainer !== block ? work.endContainer.parentNode : null;
        if (startParent && startParent === endParent && startParent !== block
            && work.startOffset === 0 && startParent.firstChild === work.startContainer
            && atNodeEnd(work.endContainer, work.endOffset) && startParent.lastChild === work.endContainer) {
            work.setStartBefore(startParent);
            work.setEndAfter(startParent);
            continue;
        }
        let lifted = false;
        if (startParent && startParent !== block && !startParent.contains(work.endContainer)
            && work.startOffset === 0 && startParent.firstChild === work.startContainer) {
            work.setStartBefore(startParent);
            lifted = true;
        }
        if (endParent && endParent !== block && !endParent.contains(work.startContainer)
            && atNodeEnd(work.endContainer, work.endOffset) && endParent.lastChild === work.endContainer) {
            work.setEndAfter(endParent);
            lifted = true;
        }
        if (!lifted) break;
    }

    const span = createCommentSpan(commentId);
    try {
        work.surroundContents(span);
        return [span];
    } catch {
        try {
            const frag = work.extractContents();
            span.appendChild(frag);
            work.insertNode(span);
            return [span];
        } catch {
            return null;
        }
    }
}

function wrapCommentTextRuns(range, commentId) {
    const slices = collectCommentTextSlices(range);
    if (slices.length === 0) return [];

    const singleBlock = wrapSingleBlockComment(range, slices, commentId);
    if (singleBlock) return singleBlock;

    if (typeof window.wrapRangeTextNodes === 'function') {
        return window.wrapRangeTextNodes(range, () => createCommentSpan(commentId));
    }
    const created = [];
    for (let i = slices.length - 1; i >= 0; i--) {
        const { node, start, end } = slices[i];
        let target = node;
        if (end < target.data.length) target.splitText(end);
        if (start > 0) target = target.splitText(start);
        const span = createCommentSpan(commentId);
        target.parentNode.insertBefore(span, target);
        span.appendChild(target);
        created.unshift(span);
    }
    return created;
}

function wrapSelectionAsComment(commentId) {
    var sel = window.getSelection();
    if (!sel || sel.rangeCount === 0) return null;
    var range = sel.getRangeAt(0);
    if (range.collapsed) return null;
    var anchorText = sel.toString();
    if (!anchorText) return null;

    var created = wrapCommentTextRuns(range, commentId);
    if (created.length === 0) return null;

    sel.removeAllRanges();
    // Notify host that the editor HTML changed so the comment span persists.
    try { window.NovalistEditorState.editor.dispatchEvent(new Event('input', { bubbles: true })); } catch (error) { console.warn("editor: wrapSelectionAsComment failed", error instanceof Error ? error.name : typeof error); }
    return anchorText;
}

function clearCommentMark(span) {
    span.classList.remove('nv-comment', 'nv-comment-active');
    if (!span.className) span.removeAttribute('class');
    span.removeAttribute('data-comment-id');
}

function removeCommentSpan(commentId) {
    const root = window.NovalistWritingDocument?.enabled ? window.getWritingSceneRoot() : window.NovalistEditorState.editor;
    root.querySelectorAll('span.nv-comment[data-comment-id]').forEach(span => {
        if (span.getAttribute('data-comment-id') === commentId) clearCommentMark(span);
    });
    window.NovalistEditorState.commentsState.delete(commentId);
    try { window.NovalistEditorState.editor.dispatchEvent(new Event('input', { bubbles: true })); } catch (error) { console.warn("editor: removeCommentSpan failed", error instanceof Error ? error.name : typeof error); }
    window.scheduleCommentRender();
}

function scrollToComment(commentId, doScroll) {
    document.querySelectorAll('span.nv-comment.nv-comment-active').forEach(function (n) {
        n.classList.remove('nv-comment-active');
    });
    if (window.NovalistEditorState.commentGutterEl) {
        Array.from(window.NovalistEditorState.commentGutterEl.children).forEach(function (c) {
            c.classList.toggle('active', c.dataset.commentId === commentId);
        });
    }
    var root = window.NovalistWritingDocument?.enabled ? window.getWritingSceneRoot() : document;
    var node = Array.from(root.querySelectorAll('span.nv-comment[data-comment-id]')).find(span => span.dataset.commentId === commentId);
    if (!node) return;
    node.classList.add('nv-comment-active');
    if (doScroll !== false) {
        window.cancelWritingReveal?.();
        node.scrollIntoView({ behavior: 'smooth', block: 'center' });
    }
}

// ── Footnotes ──────────────────────────────────────────────────
//
// A footnote's number is not a property of the note: it is where its marker
// stands in the prose. Every message that changes the markers therefore carries
// the whole ordered list, because a note inserted ahead of an existing one
// changes that one's number too. Reporting only the new note's number is what
// put two footnotes on "1".
function renumberFootnotes() {
    var root = window.NovalistWritingDocument?.enabled ? window.getWritingSceneRoot() : window.NovalistEditorState.editor;
    var sups = root.querySelectorAll('sup.nv-fn[data-fn-id]');
    var i = 1;
    sups.forEach(function (sup) { sup.textContent = i; i++; });
    return Array.from(sups).map(function (s) { return s.getAttribute('data-fn-id'); });
}

Object.assign(window, {
    wrapSelectionAsComment,
    clearCommentMark,
    removeCommentSpan,
    scrollToComment,
    renumberFootnotes
});
