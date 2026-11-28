(() => {
  const installed = Symbol.for("FocusHelper.Web.installed");
  if (globalThis[installed]) return;
  globalThis[installed] = true;

  window.addEventListener("keydown", event => {
    const isF = event.code === "KeyF" || (!event.code && event.key.toLowerCase() === "f");
    if (!isF || !event.ctrlKey || !event.altKey ||
        event.shiftKey || event.metaKey || event.isComposing || event.getModifierState("AltGraph")) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    if (!event.repeat) toggleFocus();
  }, true);
  chrome.runtime.onMessage.addListener(message => {
    if (message === "focushelper-toggle") toggleFocus();
  });

  function toggleFocus() {
    const stateKey = Symbol.for("FocusHelper.Web");
    if (globalThis[stateKey]) {
      globalThis[stateKey]();
      return;
    }
    if (!document.body) return;

    const svgNS = "http://www.w3.org/2000/svg";
    const segmenter = new Intl.Segmenter(undefined, { granularity: "sentence" });
    const ignored = "script, style, noscript, template, textarea, input, select, button, [contenteditable]:not([contenteditable='false']), [role='textbox'], [inert]";
    const box = document.createElement("div");
    box.style.cssText = "all:initial!important;position:fixed!important;inset:0!important;display:block!important;pointer-events:none!important;z-index:2147483647!important";
    box.setAttribute("aria-hidden", "true");
    const shadow = box.attachShadow({ mode: "open" });
    const svg = document.createElementNS(svgNS, "svg");
    svg.style.cssText = "display:block;width:100%;height:100%";
    const mask = document.createElementNS(svgNS, "mask");
    mask.id = "sentence-mask";
    mask.append(rectangle("white", 0, 0, "100%", "100%"));
    const shade = rectangle("black", 0, 0, "100%", "100%");
    shade.setAttribute("opacity", "0.58");
    shade.setAttribute("mask", "url(#sentence-mask)");
    svg.append(mask, shade);
    shadow.append(svg);
    document.documentElement.append(box);

    const listeners = new AbortController();
    let selected = null;
    let frame = 0;
    let acceptedPress = null;
    const observer = new MutationObserver(changes => {
      if (changes.some(change => change.target !== box)) schedulePaint();
    });
    observer.observe(document.body, { subtree: true, childList: true, characterData: true, attributes: true });
    globalThis[stateKey] = stop;

    function rectangle(fill, x, y, width, height) {
      const rect = document.createElementNS(svgNS, "rect");
      for (const [name, value] of Object.entries({ fill, x, y, width, height })) rect.setAttribute(name, value);
      return rect;
    }

    function stop() {
      listeners.abort();
      observer.disconnect();
      cancelAnimationFrame(frame);
      box.remove();
      delete globalThis[stateKey];
    }

    function visualBlock(element) {
      for (; element && element !== document.body; element = element.parentElement) {
        const display = getComputedStyle(element).display;
        if (!display.startsWith("inline") && display !== "contents") return element;
      }
      return document.body;
    }

    function sentences() {
      const result = [];
      const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
      let block = null;
      let text = "";
      let pieces = [];
      let language = null;

      function appendSentences() {
        for (const { segment, index } of language.segment(text)) {
          const phrase = segment.trim();
          if (!phrase) continue;
          const start = index + segment.indexOf(phrase);
          const end = start + phrase.length;
          const first = pieces.find(piece => piece.end > start);
          const last = pieces.find(piece => piece.end >= end);
          const range = new Range();
          range.setStart(first.node, start - first.start);
          range.setEnd(last.node, end - last.start);
          result.push(range);
        }
      }

      for (let node = walker.nextNode(); node; node = walker.nextNode()) {
        const parent = node.parentElement;
        if (!parent || !node.length || parent.closest(ignored) || getComputedStyle(parent).visibility !== "visible") continue;
        const geometry = new Range();
        geometry.selectNodeContents(node);
        if (!geometry.getClientRects().length) continue;
        const next = visualBlock(parent);
        if (block !== next) {
          if (block) appendSentences();
          block = next;
          text = "";
          pieces = [];
          language = segmenter;
          const lang = block.closest("[lang]")?.lang;
          if (lang) {
            try { language = new Intl.Segmenter(lang, { granularity: "sentence" }); } catch { /* Page language is malformed. */ }
          }
        }
        pieces.push({ node, start: text.length, end: text.length + node.length });
        text += node.data;
      }
      if (block) appendSentences();
      return result;
    }

    function textAt(event) {
      if (!(event.target instanceof Element) || event.target.closest(ignored)) return null;
      const caret = document.caretRangeFromPoint(event.clientX, event.clientY);
      if (!caret || caret.startContainer.nodeType !== Node.TEXT_NODE) return null;
      const candidates = sentences().filter(range => range.isPointInRange(caret.startContainer, caret.startOffset));
      return candidates.find(range => textRects(range).some(rect =>
        event.clientX >= rect.left && event.clientX < rect.right &&
        event.clientY >= rect.top && event.clientY < rect.bottom)) ?? null;
    }

    function textRects(range) {
      const root = range.commonAncestorContainer;
      const slice = new Range();
      if (root.nodeType === Node.TEXT_NODE) return [...range.getClientRects()];
      const rects = [];
      const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
      for (let node = walker.nextNode(); node; node = walker.nextNode()) {
        if (!range.intersectsNode(node)) continue;
        slice.setStart(node, node === range.startContainer ? range.startOffset : 0);
        slice.setEnd(node, node === range.endContainer ? range.endOffset : node.length);
        if (!slice.collapsed) rects.push(...slice.getClientRects());
      }
      return rects;
    }

    function overflowAncestors(range) {
      const containers = [];
      for (let element = range.commonAncestorContainer; element && element !== document.body; element = element.parentElement) {
        if (!(element instanceof Element)) continue;
        const style = getComputedStyle(element);
        const clipsX = /auto|scroll|hidden|clip|overlay/.test(style.overflowX);
        const clipsY = /auto|scroll|hidden|clip|overlay/.test(style.overflowY);
        if (clipsX || clipsY) containers.push({ element, clipsX, clipsY, scrolls: /auto|scroll|hidden|overlay/.test(style.overflowY) });
      }
      return containers;
    }

    function innerBounds(element) {
      const rect = element.getBoundingClientRect();
      const x = rect.left + element.clientLeft;
      const y = rect.top + element.clientTop;
      return { left: x, top: y, right: x + element.clientWidth, bottom: y + element.clientHeight };
    }

    function paint() {
      frame = 0;
      while (mask.children.length > 1) mask.lastElementChild.remove();
      if (!selected || !selected.startContainer.isConnected) return;
      const containers = overflowAncestors(selected);
      for (const rect of textRects(selected)) {
        let { left, top, right, bottom } = rect;
        for (const { element, clipsX, clipsY } of containers) {
          const bounds = innerBounds(element);
          if (clipsX) { left = Math.max(left, bounds.left); right = Math.min(right, bounds.right); }
          if (clipsY) { top = Math.max(top, bounds.top); bottom = Math.min(bottom, bounds.bottom); }
        }
        if (right > left && bottom > top) mask.append(rectangle("black", left, top, right - left, bottom - top));
      }
    }

    function schedulePaint() {
      if (!frame) frame = requestAnimationFrame(paint);
    }

    function center(range) {
      const containers = overflowAncestors(range);
      for (const { element, scrolls } of containers) {
        if (!scrolls || element.scrollHeight <= element.clientHeight) continue;
        const text = range.getBoundingClientRect();
        const bounds = innerBounds(element);
        element.scrollBy({ top: (text.top + text.bottom - bounds.top - bounds.bottom) / 2, behavior: "instant" });
      }
      const text = range.getBoundingClientRect();
      window.scrollBy({ top: (text.top + text.bottom - document.documentElement.clientHeight) / 2, behavior: "instant" });
    }

    const options = { capture: true, signal: listeners.signal };
    window.addEventListener("pointerdown", event => {
      acceptedPress = null;
      if (event.button !== 0 || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
      const candidate = textAt(event);
      if (!candidate) return;
      acceptedPress = { candidate, x: event.clientX, y: event.clientY };
      event.preventDefault();
      event.stopImmediatePropagation();
    }, options);
    window.addEventListener("click", event => {
      const press = acceptedPress;
      acceptedPress = null;
      if (!press || event.button !== 0 || Math.hypot(event.clientX - press.x, event.clientY - press.y) > 4) return;
      event.preventDefault();
      event.stopImmediatePropagation();
      selected = press.candidate;
      paint();
    }, options);
    window.addEventListener("keydown", event => {
      if (event.isComposing || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
      if (event.key === "Escape") {
        stop();
      } else {
        if (!selected || event.target instanceof Element && event.target.closest(ignored)) return;
        const delta = event.key === "ArrowDown" ? 1 : event.key === "ArrowUp" ? -1 : 0;
        if (!delta) return;
        const list = sentences();
        const index = list.findIndex(range =>
          range.compareBoundaryPoints(Range.START_TO_START, selected) === 0);
        const next = index >= 0 ? list[index + delta] : null;
        if (next) {
          selected = next;
          center(selected);
          paint();
        }
      }
      event.preventDefault();
      event.stopImmediatePropagation();
    }, options);
    window.addEventListener("scroll", schedulePaint, options);
    window.addEventListener("resize", schedulePaint, options);
    paint();
  }
})();
