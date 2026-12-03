'use strict';

document.addEventListener('keydown', event => {
    if (event.key !== 'Tab' || event.defaultPrevented || event.shiftKey || event.ctrlKey ||
        event.altKey || event.metaKey || event.isComposing || event.keyCode === 229 ||
        window.NovalistEditorState?.isComposing) return;

    const editor = event.target;
    if (!editor.matches?.(':is(#editor, .scene-editor)[contenteditable="true"]')) return;
    const selection = window.getSelection();
    const node = selection?.anchorNode;
    const caret = node?.nodeType === Node.TEXT_NODE ? node.parentElement : node;
    if (!selection?.isCollapsed || caret?.closest?.('[contenteditable]') !== editor) return;

    event.preventDefault();
    const insertion = new InputEvent('beforeinput', {
        inputType: 'insertText', data: '\t', bubbles: true, cancelable: true
    });
    if (editor.dispatchEvent(insertion)) document.execCommand('insertText', false, '\t');
});
