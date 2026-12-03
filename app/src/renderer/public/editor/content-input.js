'use strict';

let sceneIdentity = '';

function setSceneContext(id) {
    if (id === sceneIdentity) return;
    sceneIdentity = id;
    window.NovalistEditorState.dismissedGrammarIssues.clear();
    if (!window.NovalistWritingDocument?.enabled) window.NovalistEditorState.imageTargetBlock = null;
    if (!window.NovalistWritingDocument?.enabled) window.NovalistEditorState.pendingInlineAction = null;
    // Two scenes can have identical HTML, in which case the host does not call
    // setContent. Invalidate the old result and counts on identity alone too.
    window.NovalistEditorState.grammarIssues = [];
    window.NovalistEditorState.grammarChecking = false;
    window.NovalistEditorState.pendingGrammarRequest = null;
    if (window.NovalistEditorState.grammarCheckTimer) clearTimeout(window.NovalistEditorState.grammarCheckTimer);
    window.NovalistEditorState.grammarCheckTimer = null;
    window.applyGrammarHighlights();
    window.hideGrammarPopup();
    window.requestGrammarCheck();
    window.updateGrammarStatusBar();
}

function imageBlocks() {
    return Array.from(window.getWritingServiceRoot().querySelectorAll('p, h1, h2, h3, h4, h5, h6, li, blockquote'));
}

function captureImageTarget(block = window.caretBlock()) {
    return block ? {
        block, index: imageBlocks().indexOf(block), tag: block.tagName, text: block.textContent,
        scene: window.writingSceneOf?.(block)?.dataset.writingScene || sceneIdentity
    } : null;
}

function rememberImageTarget() {
    window.NovalistEditorState.imageTargetBlock = captureImageTarget();
}

function imageTarget() {
    const remembered = window.NovalistEditorState.imageTargetBlock;
    window.NovalistEditorState.imageTargetBlock = null;
    if (!remembered) return window.caretBlock();
    if (window.NovalistWritingDocument?.enabled) {
        const root = window.getWritingSceneRoot(remembered.scene);
        return root?.isConnected && root.contains(remembered.block) ? remembered.block : null;
    }
    if (remembered.scene !== sceneIdentity) return null;
    if (window.NovalistEditorState.editor.contains(remembered.block)) return remembered.block;
    const blocks = imageBlocks();
    const matches = (block) => block && block.tagName === remembered.tag && block.textContent === remembered.text;
    if (matches(blocks[remembered.index])) return blocks[remembered.index];
    const candidates = blocks.filter(matches);
    return candidates.length === 1 ? candidates[0] : null;
}

function setImageBase(base) {
    window.NovalistEditorState.imageBaseUrl = base || '';
    toDisplayImages(window.NovalistEditorState.editor);
}

/** Rewrites stored paths to display URLs, keeping the stored one on the node. */
function toDisplayImages(root) {
    if (!window.NovalistEditorState.imageBaseUrl) return;
    root.querySelectorAll('img').forEach(function (img) {
        const stored = img.getAttribute('data-nv-src') || img.getAttribute('src') || '';
        if (!stored || stored.indexOf('://') >= 0) return;
        img.setAttribute('data-nv-src', stored);
        img.setAttribute('src', window.NovalistEditorState.imageBaseUrl + stored.split('/').map(encodeURIComponent).join('/'));
    });
}

/**
 * Inserts an image at the caret, on a line of its own. The alt text is what a
 * reader who cannot see it gets, and it travels into every export.
 */
function insertImageAtCaret(storedPath, alt) {
    const paragraph = document.createElement('p');
    paragraph.className = 'nv-image';
    const img = document.createElement('img');
    img.setAttribute('data-nv-src', storedPath);
    img.setAttribute('alt', alt || '');
    img.setAttribute('src', window.NovalistEditorState.imageBaseUrl + storedPath.split('/').map(encodeURIComponent).join('/'));
    paragraph.appendChild(img);

    // The remembered paragraph, unless the scene has been rebuilt under it -
    // switching scene mid-dialog detaches it, and putting the picture into the
    // scene that happens to be open now is worse than putting it at the end.
    const remembered = window.NovalistEditorState.imageTargetBlock;
    const block = imageTarget();
    if (remembered && !block) return;
    // Into whatever holds the paragraph, which in page view is the .nv-page
    // rather than the editor: testing for the editor put every image in page
    // view at the end of the scene, and outside the paper surface at that.
    if (block && block.parentNode && window.NovalistEditorState.editor.contains(block)) {
        block.parentNode.insertBefore(paragraph, block.nextSibling);
    } else {
        window.NovalistEditorState.editor.appendChild(paragraph);
    }
    // Inserting is a content change the input listener never sees, because
    // nothing was typed.
    window.NovalistEditorState.editor.dispatchEvent(new Event('input'));
}

function getCleanContentHtml() {
    const root = window.NovalistWritingDocument?.enabled
        ? window.getWritingSceneRoot() : window.NovalistEditorState.editor;
    return root ? cleanContentRoot(root) : '';
}

function cleanContentRoot(root) {
    const clone = root.cloneNode(true);
    window.stripRuntimeProseDirection?.(clone);
    clone.querySelectorAll('[data-editor-chrome]').forEach(node => node.remove());
    window.clearGrammarHighlights(clone);
    // These are display decorations, not edits to the stored prose.
    clone.querySelectorAll('.nv-focus-block, .nv-scene-break').forEach(block => {
        block.classList.remove('nv-focus-block', 'nv-scene-break');
    });
    clone.querySelectorAll('[class=""]').forEach(block => block.removeAttribute('class'));
    clone.querySelectorAll('sup.nv-fn[title]').forEach(note => note.removeAttribute('title'));
    if (window.NovalistEditorState.pageViewEnabled) {
        clone.querySelectorAll('.nv-page').forEach(p => {
            const parent = p.parentNode;
            while (p.firstChild) parent.insertBefore(p.firstChild, p);
            parent.removeChild(p);
        });
    }
    // Images go back to the path the project stores. The display URL points at
    // this machine's copy of the project and would be meaningless in anyone
    // else's, including this writer's after a move.
    clone.querySelectorAll('img[data-nv-src]').forEach(function (img) {
        img.setAttribute('src', img.getAttribute('data-nv-src'));
        img.removeAttribute('data-nv-src');
    });
    return clone.innerHTML;
}

/** Captures real edits synchronously, comparing browser-normalized prose. */
function capturePendingContentChange(lastReceivedHtml = window.NovalistEditorState.lastHtml) {
    if (window.NovalistWritingDocument?.enabled) return null;
    if (window.NovalistEditorState.isComposing || window.NovalistEditorState.isSettingContent) return null;
    window.refreshSceneBreakClasses(window.NovalistEditorState.editor);
    const html = getCleanContentHtml();
    if (html !== lastReceivedHtml) {
        window.NovalistEditorState.lastHtml = html;
        return {
            html: html,
            plainText: window.NovalistEditorState.editor.innerText || ''
        };
    }
    return null;
}

function reportContentChanged() {
    if (window.NovalistWritingDocument?.enabled) {
        window.queueWritingChanges();
        if (window.NovalistWritingDocument.pending.length) window.sendMessage({ type: 'writingChanged' });
        return;
    }
    const change = capturePendingContentChange();
    if (change) window.sendMessage({ type: 'contentChanged', ...change });
}

/** Flushes the iframe's short debounce before an application-level save. */
function flushPendingContentChange() {
    if (window.NovalistEditorState.contentChangeTimer) clearTimeout(window.NovalistEditorState.contentChangeTimer);
    window.NovalistEditorState.contentChangeTimer = null;
    if (!window.NovalistEditorState.isSettingContent) reportContentChanged();
}

// Chromium owns a live text range until composition ends. Moving paragraphs,
// wrapping grammar spans or replacing text during that interval commits the
// unfinished pinyin, leaving it beside the Chinese text chosen afterwards.
function isCompositionInput(event) {
    return window.NovalistEditorState.isComposing || !!(event && (event.isComposing || event.keyCode === 229));
}

function handleEditorInput(event) {
    if (window.NovalistEditorState.isSettingContent || isCompositionInput(event)) return;
    window.NovalistEditorState.dismissedGrammarIssues.clear();
    const inputRoot = window.NovalistWritingDocument?.enabled
        ? window.getWritingSceneRoot() : window.NovalistEditorState.editor;
    if (!inputRoot) return;
    window.refreshSceneBreakClasses(inputRoot);
    inputRoot.querySelectorAll('.proofing-dismissed')
        .forEach(mark => mark.removeAttribute('spellcheck'));
    if (event && event.inputType === 'insertParagraph') {
        // Chromium clones inline spans into the empty paragraph after Enter.
        // A comment belongs to its words, not to the new paragraph. Keep the
        // nodes (and any bold/italic children) so native undo/redo and the caret
        // still point to the browser's own nodes.
        inputRoot.querySelectorAll('span.nv-comment[data-comment-id]').forEach(span => {
            if (!span.textContent) window.clearCommentMark(span);
        });
    }
    if (event && (event.inputType === 'insertParagraph' || event.inputType === 'insertLineBreak')) {
        // Follow the new line after its paragraph has reached its final paper page.
        window.repaginatePageView(inputRoot);
    }
    window.scheduleTypewriterRecenter();
    // Typing over a passage being read back is the writer taking over.
    if (window.NovalistEditorState.readAloudActive) window.stopReadAloud();
    window.requestReadability();

    // Debounced dialogue correction — runs after typing pauses
    if (window.NovalistEditorState.dialogueCorrectionConfig && !window.NovalistEditorState.suggestionMode) {
        if (window.NovalistEditorState.dialogueCorrectionTimer) clearTimeout(window.NovalistEditorState.dialogueCorrectionTimer);
        window.NovalistEditorState.dialogueCorrectionTimer = setTimeout(() => {
            window.NovalistEditorState.dialogueCorrectionTimer = null;
            window.tryDialogueCorrection();
        }, 600);
    }

    const state = window.NovalistEditorState;
    const scene = window.NovalistWritingDocument?.scenes?.get(inputRoot.dataset.writingScene);
    // Keep the first report due so shared saves can progress during continuous typing.
    if (!state.contentChangeTimer || !scene?.snapshot.shared) {
        clearTimeout(state.contentChangeTimer);
        state.contentChangeTimer = setTimeout(() => {
            state.contentChangeTimer = null;
            reportContentChanged();
        }, 50);
    }

    // Request grammar check after typing pause
    window.requestGrammarCheck();
}

// Capture-phase keydown for mention picker navigation — runs before main keydown.
function forwardEditorHotkey(e) {
    window.sendMessage({
            type: 'hotkey',
            key: e.key,
            code: e.code,
            ctrlKey: e.ctrlKey,
            metaKey: e.metaKey,
            shiftKey: e.shiftKey,
            altKey: e.altKey,
            isComposing: e.isComposing,
            keyCode: e.keyCode,
            altGraph: e.getModifierState?.('AltGraph') === true
        });
}

Object.assign(window, {
    setImageBase,
    setSceneContext,
    captureImageTarget,
    rememberImageTarget,
    toDisplayImages,
    insertImageAtCaret,
    getCleanContentHtml,
    cleanContentRoot,
    reportContentChanged,
    capturePendingContentChange,
    flushPendingContentChange,
    isCompositionInput,
    handleEditorInput,
    forwardEditorHotkey
});
