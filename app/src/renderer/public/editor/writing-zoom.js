'use strict';

(() => {
    const wrapper = document.querySelector('#editor-wrapper, #manuscript-wrapper');
    const content = document.querySelector('#editor, #manuscript-content');
    const surface = document.createElement('div');
    surface.className = 'writing-zoom-surface';
    content.before(surface);
    const canvas = document.createElement('div');
    canvas.className = 'writing-page-canvas';
    surface.append(canvas);
    canvas.append(content);
    let scale = 1;
    let requestedScale = 1;
    let layoutWidth = 0;
    let layoutKey = '';
    let scheduled = false;
    let typewriterAnchor = null;
    let caretAnchor = null;

    function caretPosition() {
        const selection = window.getSelection();
        if (!document.hasFocus() || !selection?.rangeCount || !selection.isCollapsed ||
            !content.contains(selection.focusNode) || !content.contains(document.activeElement)) return null;
        const range = selection.getRangeAt(0);
        let rect = range.getBoundingClientRect();
        if (!rect.height) {
            const node = selection.focusNode;
            const element = node.nodeType === Node.ELEMENT_NODE ? node : node.parentElement;
            rect = element.getBoundingClientRect();
        }
        if (!rect.height) return null;
        return { node: selection.focusNode, offset: selection.focusOffset, rect };
    }

    function captureCaretAnchor() {
        const caret = caretPosition();
        if (!caret) return null;
        // Repeated wheel steps must not accumulate scroll rounding error.
        if (caretAnchor?.node === caret.node && caretAnchor.offset === caret.offset) return caretAnchor;
        const viewport = wrapper.getBoundingClientRect();
        return { node: caret.node, offset: caret.offset, x: caret.rect.left - viewport.left, y: caret.rect.top - viewport.top };
    }

    function restoreCaretAnchor() {
        if (!caretAnchor) return;
        const caret = caretPosition();
        if (!caret || caret.node !== caretAnchor.node || caret.offset !== caretAnchor.offset) {
            caretAnchor = null;
            return;
        }
        const viewport = wrapper.getBoundingClientRect();
        const margin = 40;
        const x = Math.max(margin, Math.min(caretAnchor.x, wrapper.clientWidth - margin));
        const fraction = { top: 0.33, middle: 0.5, bottom: 0.66 }[typewriterAnchor];
        const y = fraction ? wrapper.clientHeight * fraction
            : Math.max(margin, Math.min(caretAnchor.y, wrapper.clientHeight - caret.rect.height - margin));
        window.setWritingScroll(wrapper.scrollTop + caret.rect.top - viewport.top - y,
            document.body.matches('.unified-writing-canvas:not(.page-view)') ? wrapper.scrollLeft
                : wrapper.scrollLeft + caret.rect.left - viewport.left - x);
    }

    function clearLayout() {
        content.style.removeProperty('transform');
        content.style.removeProperty('width');
        surface.style.removeProperty('width');
        surface.style.removeProperty('height');
        wrapper.style.removeProperty('max-width');
        wrapper.style.removeProperty('--writing-layout-width');
    }

    function resizeSurface() {
        if (document.body.matches('.unified-writing-canvas.page-view') ||
            (scale !== 1 && !document.body.classList.contains('unified-writing-canvas')))
            surface.style.height = content.getBoundingClientRect().height + 'px';
    }

    function measureLayoutWidth() {
        let width = wrapper.getBoundingClientRect().width - (wrapper.offsetWidth - wrapper.clientWidth);
        const page = content.querySelector('.nv-page');
        if (page && document.body.classList.contains('page-view')) {
            // Empty space beside a fixed-width paper is not part of the page
            // being magnified. Preserve its prose measure and a small surround.
            const gap = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--nl-space-xl'));
            const contentStyle = getComputedStyle(content);
            const inlinePadding = parseFloat(contentStyle.paddingLeft) + parseFloat(contentStyle.paddingRight);
            width = Math.min(width, page.offsetWidth + inlinePadding + 2 * gap);
        }
        return width;
    }

    function pageZoomLimit() {
        // The canvas stylesheet includes the fixed sheet, visible rail and gutters in this width.
        const width = parseFloat(getComputedStyle(content).maxWidth);
        return width > 0 && wrapper.clientWidth > 0 ? wrapper.clientWidth / width : Infinity;
    }

    window.getWritingZoomToFit = () => {
        if (document.body.classList.contains('unified-writing-canvas')) {
            if (document.body.classList.contains('page-view')) {
                const limit = pageZoomLimit();
                if (Number.isFinite(limit)) return limit;
            }
            const page = content.querySelector('.nv-page');
            const style = getComputedStyle(content);
            if (page && document.body.classList.contains('page-view')) {
                const insets = parseFloat(style.paddingLeft) + parseFloat(style.paddingRight);
                return wrapper.clientWidth / (page.offsetWidth + insets);
            }
            const margin = content.querySelector('.writing-scene-margin');
            // Spare space occupied by the panel remains available when fitting the page.
            const rail = margin && !document.body.classList.contains('writing-narrow')
                ? parseFloat(getComputedStyle(margin).minWidth) / scale : 0;
            const outer = parseFloat(style.paddingLeft) + parseFloat(style.paddingRight) - rail * scale;
            if (document.body.classList.contains('book-width')) {
                const width = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--writing-book-text-width'));
                const scene = content.querySelector('.writing-scene');
                const inset = scene ? parseFloat(getComputedStyle(scene).paddingInlineStart) + parseFloat(getComputedStyle(scene).borderInlineStartWidth) : 0;
                return (wrapper.clientWidth - outer - inset) / (width + rail);
            }
            return 1;
        }
        const style = getComputedStyle(document.body);
        const available = document.body.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight)
            - (wrapper.offsetWidth - wrapper.clientWidth);
        const width = layoutWidth || measureLayoutWidth();
        return width > 0 && available > 0 ? available / width : 0;
    };

    function refresh() {
        const unified = document.body.classList.contains('unified-writing-canvas');
        const paper = unified && document.body.classList.contains('page-view');
        const textZoom = unified && !paper;
        document.body.style.setProperty('--writing-text-scale', textZoom ? String(requestedScale) : '1');
        const previousScale = scale;
        scale = paper ? Math.min(requestedScale, pageZoomLimit()) : requestedScale;
        content.style.setProperty('--writing-zoom-scale', String(scale));
        document.body.style.setProperty('--writing-page-scale', paper ? String(scale) : '1');
        const root = getComputedStyle(document.documentElement);
        const key = ['--book-width', '--font-size', '--font-family'].map(name => root.getPropertyValue(name)).join('|') +
            ['page-view', 'has-comments', 'mobile'].map(name => document.body.classList.contains(name)).join('|');
        const scrollTop = wrapper.scrollTop;
        const scrollLeft = wrapper.scrollLeft;
        const ratio = scale / previousScale;
        if (scale === 1 || unified) {
            clearLayout();
            layoutWidth = 0;
        } else {
            // Keep the unzoomed measure while the zoomed viewport grows or shrinks.
            if (!layoutWidth || key !== layoutKey) {
                clearLayout();
                layoutWidth = measureLayoutWidth();
            }
            const scrollbar = wrapper.offsetWidth - wrapper.clientWidth;
            const rtl = content.querySelector(':dir(rtl)') !== null;
            const visibleWidth = document.body.clientWidth - scrollbar;
            const width = rtl ? Math.min(layoutWidth, visibleWidth / scale) : layoutWidth;
            wrapper.style.maxWidth = (width * scale + scrollbar) + 'px';
            wrapper.style.setProperty('--writing-layout-width', width + 'px');
            surface.style.width = (width * scale) + 'px';
            content.style.width = width + 'px';
            // CSS zoom reshapes glyphs at the scaled font size and can rewrap lines.
            content.style.transform = 'scale(' + scale + ')';
        }
        content.style.minHeight = (wrapper.clientHeight / (textZoom ? 1 : scale)) + 'px';
        resizeSurface();
        layoutKey = key;
        window.setWritingScroll(scrollTop * ratio, textZoom ? 0 : scrollLeft * ratio);
        restoreCaretAnchor();
        window.scheduleCommentRender?.();
        window.schedulePageViewRepaginate?.();
    }

    function scheduleRefresh() {
        if (scheduled) return;
        scheduled = true;
        requestAnimationFrame(() => {
            scheduled = false;
            refresh();
        });
    }

    window.setWritingZoom = (factor, anchor = typewriterAnchor) => {
        if (!Number.isFinite(factor) || factor <= 0) return;
        typewriterAnchor = anchor == null ? null : (anchor === 'top' || anchor === 'bottom' ? anchor : 'middle');
        if (factor !== scale) {
            caretAnchor = captureCaretAnchor();
            if (caretAnchor) window.NovalistEditorState?.cancelFocusScrollRestore?.();
        }
        requestedScale = factor;
        document.body.classList.toggle('zoom-typewriter', typewriterAnchor !== null);
        refresh();
        window.dispatchEvent(new Event('writingzoomchange'));
    };
    // Pagination and Focus Mode can finish resizing after the zoom message.
    // Keep the anchor until the writer scrolls, edits or moves the caret.
    window.restoreWritingZoomCaret = restoreCaretAnchor;
    const clearCaretAnchor = () => { caretAnchor = null; };
    for (const event of ['pointerdown', 'keydown', 'input']) {
        document.addEventListener(event, clearCaretAnchor, true);
    }
    document.addEventListener('wheel', event => {
        if (!event.ctrlKey) clearCaretAnchor();
    }, { passive: true, capture: true });
    const observer = new MutationObserver(scheduleRefresh);
    observer.observe(document.documentElement, { attributes: true, attributeFilter: ['style', 'dir'] });
    observer.observe(document.body, { attributes: true, attributeFilter: ['class'] });
    content.addEventListener('input', () => {
        if (scale !== 1 && !document.body.classList.contains('unified-writing-canvas')) scheduleRefresh();
    });
    new ResizeObserver(resizeSurface).observe(content);
    // The page zoom cap follows the view's width, which can change without the
    // window resizing, as while a rebuilt editor lays itself out.
    new ResizeObserver(() => {
        if (document.body.matches('.unified-writing-canvas.page-view') &&
            Math.min(requestedScale, pageZoomLimit()) !== scale) scheduleRefresh();
    }).observe(wrapper);
    window.addEventListener('resize', scheduleRefresh);
})();
