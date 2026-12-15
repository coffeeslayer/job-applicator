// Content script running in ALL frames (outer page, icims_content_iframe, nested #icims_formFrame, Greenhouse, Ashby, Lever, Workday, Dropbox, etc.)
// Never clicks Submit/Next and never interacts with CAPTCHAs — fills fields cleanly and highlights remaining required fields.

(function () {
  const M = window.JobApplicatorMatcher;
  if (!M) return;

  const isTopFrame = window === window.top;
  const HIGHLIGHT_CLASS = "ja-autofill-missing-required";
  let isRunningExtensionFill = false;
  const watchedComboboxes = new WeakSet();
  const recentlyLearned = new Map();

  function tagWatchQuestion(el, question) {
    if (!el || !question) return;
    el.setAttribute("data-ja-watch-question", question);
    if (el.getAttribute("role") === "combobox" || el.getAttribute("aria-haspopup") === "listbox" || el.tagName === "A") {
      observeCustomCombobox(el, question);
    }
  }

  function sendLearnedAnswer(question, answer, sourceEl) {
    const q = clean(question);
    const a = clean(answer);
    if (!q || !a || M.isPlaceholderText(a)) return;
    const dedupKey = `${q.toLowerCase()}=>${a.toLowerCase()}`;
    const lastTs = recentlyLearned.get(dedupKey) || 0;
    if (Date.now() - lastTs < 15000) return;
    recentlyLearned.set(dedupKey, Date.now());

    if (sourceEl) {
      sourceEl.classList.remove(HIGHLIGHT_CLASS);
      sourceEl.closest?.(`.${HIGHLIGHT_CLASS}`)?.classList.remove(HIGHLIGHT_CLASS);
    }

    try {
      chrome.runtime.sendMessage({
        type: "JA_LEARN_ANSWER",
        question: q,
        answer: a,
        url: window.location.href
      });
    } catch {
      // Ignore messaging errors on unloading frames
    }
  }

  function observeCustomCombobox(el, question) {
    if (!el || watchedComboboxes.has(el)) return;
    watchedComboboxes.add(el);
    let lastVal = readCurrentValue(el) || "";

    const checkAndLearn = () => {
      if (isRunningExtensionFill) {
        lastVal = readCurrentValue(el) || "";
        return;
      }
      const nowVal = readCurrentValue(el) || "";
      if (nowVal && nowVal !== lastVal && !M.isPlaceholderText(nowVal)) {
        lastVal = nowVal;
        const q = el.getAttribute("data-ja-watch-question") || question || getFieldLabel(el);
        sendLearnedAnswer(q, nowVal, el);
      }
    };

    const obs = new MutationObserver(() => checkAndLearn());
    obs.observe(el, { childList: true, characterData: true, subtree: true, attributes: true, attributeFilter: ["value", "aria-label", "title"] });
    el.addEventListener("blur", () => setTimeout(checkAndLearn, 200), true);
  }

  function startManualAnswerLearner() {
    if (!isLikelyJobApplicationPage() && isTopFrame) return;

    const handleUserFieldCommit = (evt) => {
      if (isRunningExtensionFill) return;
      if (evt && evt.isTrusted === false) return;
      const target = evt?.target;
      if (!target || !(target instanceof Element) || isInChrome(target)) return;

      const tag = target.tagName;
      if (tag === "INPUT") {
        const type = (target.type || "text").toLowerCase();
        if (type === "password" || type === "hidden" || type === "file" || type === "submit" || type === "button" || type === "search") return;

        if (type === "checkbox") {
          if (!target.checked) return;
          const q = target.getAttribute("data-ja-watch-question") || getFieldLabel(target);
          if (target.hasAttribute("data-ja-watch-question") || target.classList.contains(HIGHLIGHT_CLASS)) {
            sendLearnedAnswer(q, "Yes", target);
          }
          return;
        }

        if (type === "radio") {
          if (!target.checked) return;
          const container = target.closest("fieldset, [role='radiogroup'], tr, .iCIMS_FieldRow, .form-group, div");
          const q = target.getAttribute("data-ja-watch-question") ||
            container?.getAttribute("data-ja-watch-question") ||
            clean(container?.querySelector("legend, .iCIMS_Label, label, p, h3, h4")?.innerText || "");
          const optLabel = getFieldLabel(target) || target.value;
          if (q && optLabel) {
            sendLearnedAnswer(q, optLabel, target);
          }
          return;
        }

        // Never learn partial filter keystrokes typed into a React-Select / combobox search input
        if (target.getAttribute("role") === "combobox" || target.closest(".select__control, [class*='select__control']")) {
          const ctrl = target.closest(".select__control, [class*='select__control']");
          const selectedText = clean(ctrl?.querySelector(".select__single-value, [class*='singleValue']")?.innerText || "");
          const q = target.getAttribute("data-ja-watch-question") || getFieldLabel(target);
          if (q && selectedText && !M.isPlaceholderText(selectedText)) {
            sendLearnedAnswer(q, selectedText, target);
          }
          return;
        }

        // Text / number / tel / email / url inputs
        const val = clean(target.value);
        if (!val) return;
        const q = target.getAttribute("data-ja-watch-question") || getFieldLabel(target);
        if (!q || /^(?:textbox|field[-_]\d+|[A-Za-z0-9_-]{6,14})$/.test(q) && !/\s/.test(q) && !/^(?:name|email|phone|city|state|zip|country|gpa|github|website|linkedin|school|degree|salary)$/i.test(q)) {
          return;
        }
        if (q && (target.hasAttribute("data-ja-watch-question") || target.classList.contains(HIGHLIGHT_CLASS) || isFieldRequired(target, q))) {
          sendLearnedAnswer(q, val, target);
        }
        return;
      }

      if (tag === "TEXTAREA") {
        const val = clean(target.value);
        if (!val) return;
        const q = target.getAttribute("data-ja-watch-question") || getFieldLabel(target);
        if (q && (target.hasAttribute("data-ja-watch-question") || target.classList.contains(HIGHLIGHT_CLASS) || isFieldRequired(target, q))) {
          sendLearnedAnswer(q, val, target);
        }
        return;
      }

      if (tag === "SELECT") {
        const selected = target.options?.[target.selectedIndex];
        const val = clean(selected?.text || target.value);
        if (!val || M.isPlaceholderText(val)) return;
        const q = target.getAttribute("data-ja-watch-question") || getFieldLabel(target);
        if (q) {
          sendLearnedAnswer(q, val, target);
        }
      }
    };

    document.addEventListener("change", handleUserFieldCommit, true);
    document.addEventListener("blur", (evt) => {
      const t = evt?.target;
      if (t && (t.tagName === "INPUT" || t.tagName === "TEXTAREA")) {
        handleUserFieldCommit(evt);
      }
    }, true);
    // Capture user clicks on watched segmented toggle buttons (e.g., Ashby Yes/No button groups) and ARIA role="radio"
    document.addEventListener("click", (evt) => {
      if (isRunningExtensionFill) return;
      if (evt && evt.isTrusted === false) return;
      const raw = evt?.target;
      if (!raw || !(raw instanceof Element) || isInChrome(raw)) return;
      const btn = raw.closest('button, [role="radio"]');
      if (!btn || isInChrome(btn)) return;
      const watchedHost = btn.hasAttribute("data-ja-watch-question")
        ? btn
        : btn.closest("[data-ja-watch-question]");
      if (!watchedHost) return;
      const q = watchedHost.getAttribute("data-ja-watch-question") || "";
      const choiceText = clean(btn.innerText || btn.getAttribute("aria-label") || "");
      if (q && choiceText && !M.isPlaceholderText(choiceText)) {
        sendLearnedAnswer(q, choiceText, watchedHost);
      }
    }, true);
  }

  // React / Vue / Angular compatible value setter
  function setNativeValue(el, value) {
    const proto = el.tagName === "TEXTAREA"
      ? window.HTMLTextAreaElement.prototype
      : window.HTMLInputElement.prototype;
    const setter = Object.getOwnPropertyDescriptor(proto, "value")?.set;
    if (setter) {
      setter.call(el, value);
    } else {
      el.value = value;
    }
    el.dispatchEvent(new Event("input", { bubbles: true }));
    el.dispatchEvent(new Event("change", { bubbles: true }));
    el.dispatchEvent(new Event("blur", { bubbles: true }));
  }

  function sleep(ms) {
    return new Promise(resolve => setTimeout(resolve, ms));
  }

  function isVisible(el) {
    if (!el || !el.isConnected) return false;
    if (el.closest('[aria-hidden="true"], [inert]')) return false;
    const s = window.getComputedStyle(el);
    if (s.display === "none" || s.visibility === "hidden" || Number(s.opacity) === 0) return false;
    const r = el.getBoundingClientRect();
    return r.width > 0 && r.height > 0;
  }

  function isInChrome(el) {
    return Boolean(el.closest('header, nav, footer, [role="search"], [class*="cookie" i], [id*="cookie" i], #ja-autofill-hud'));
  }

  function clean(text) {
    return (text || "").replace(/\s+/g, " ").trim();
  }

  function isShadowedByIcimsDropdown(selectEl) {
    if (!selectEl || selectEl.tagName !== "SELECT" || !selectEl.id) return false;
    const dd = document.getElementById(`${selectEl.id}_icimsDropdown`);
    return dd ? isVisible(dd) : false;
  }

  function getFieldLabel(el) {
    const parts = [];

    if (el.labels && el.labels.length > 0) {
      for (const lbl of el.labels) {
        const t = clean(lbl.innerText);
        if (t) parts.push(t);
      }
    }
    if (parts.length === 0 && el.id) {
      const baseId = el.id.replace(/_icimsDropdown$/i, "");
      const forLbl = document.querySelector(`label[for="${CSS.escape(el.id)}"]`) ||
        (baseId !== el.id ? document.querySelector(`label[for="${CSS.escape(baseId)}"]`) : null);
      if (forLbl) {
        const t = clean(forLbl.innerText);
        if (t) parts.push(t);
      }
    }
    if (parts.length === 0) {
      const parentLabel = el.closest("label");
      if (parentLabel) {
        const clone = parentLabel.cloneNode(true);
        clone.querySelectorAll("input, select, textarea").forEach(n => n.remove());
        const t = clean(clone.innerText);
        if (t) parts.push(t);
      }
    }
    if (parts.length === 0) {
      let aria = clean(el.getAttribute("aria-label"));
      // Workday dropdown buttons often put placeholder + required state inside aria-label,
      // e.g. "Phone Device Type Select One Required" or "Select One Required".
      aria = clean(aria.replace(/\b(?:select\s+one|please\s+select(?:\s+one)?|choose\s+one)\b(?:\s+required\b)?/gi, "")
        .replace(/\brequired\s*$/i, ""));
      if (aria && !M.isPlaceholderText(aria)) parts.push(aria);
    }
    if (parts.length === 0) {
      const labelledBy = el.getAttribute("aria-labelledby");
      if (labelledBy) {
        const txt = labelledBy.split(/\s+/).map(id => clean(document.getElementById(id)?.innerText)).filter(Boolean).join(" ");
        if (txt) parts.push(txt);
      }
    }
    if (parts.length === 0) {
      const container = el.closest('[data-automation-id^="formField-"], .iCIMS_FieldRow, .form-group, .field, .form-field, td, tr, li, fieldset, [class*="question" i]');
      if (container) {
        const richOrLabel = container.querySelector('[data-automation-id="richText"], label, legend, .iCIMS_Label, .field-label');
        if (richOrLabel && !richOrLabel.contains(el)) {
          const t = clean(richOrLabel.innerText);
          if (t && t.length <= 2000) parts.push(t);
        }
        if (parts.length === 0) {
          const paras = Array.from(container.querySelectorAll("p, span"))
            .filter(node => !node.contains(el) && !el.contains(node) && !node.closest("button, select, input, textarea"))
            .map(node => clean(node.innerText))
            .filter(t => t && t !== "*" && !M.isPlaceholderText(t));
          const combined = clean([...new Set(paras)].join(" "));
          if (combined && combined.length <= 2000) parts.push(combined);
        }
      }
    }
    if (parts.length === 0) {
      const ph = clean(el.getAttribute("placeholder"));
      if (ph && !M.isPlaceholderText(ph)) parts.push(ph);
    }

    return clean(parts[0] || el.name || el.id || "").replace(/\s*\*\s*$/, "").trim();
  }

  function isFieldRequired(el, labelText) {
    if (el.required || el.getAttribute("aria-required") === "true") return true;
    if (/\*/.test(labelText || "")) return true;
    if (el.id) {
      const baseId = el.id.replace(/_icimsDropdown$/i, "");
      const lbl = document.querySelector(`label[for="${CSS.escape(el.id)}"]`) ||
        document.querySelector(`label[for="${CSS.escape(baseId)}"]`);
      if (lbl && (/\*/.test(lbl.innerText) || lbl.querySelector(".iCIMS_Required, .required"))) return true;
    }
    const row = el.closest('[data-automation-id^="formField-"], .iCIMS_FieldRow, .form-group, .field, td');
    if (row && (row.querySelector("label .required, .iCIMS_Required, abbr") || /\*/.test(row.querySelector("label")?.innerText || ""))) return true;
    return false;
  }

  function readCurrentValue(el) {
    const tag = el.tagName;
    if (tag === "SELECT") {
      if (el.multiple) {
        return Array.from(el.selectedOptions || []).map(o => clean(o.text)).filter(t => t && !M.isPlaceholderText(t)).join(", ");
      }
      const opt = el.selectedIndex >= 0 ? el.options[el.selectedIndex] : null;
      if (!opt) return "";
      const val = (opt.value || "").trim();
      const txt = clean(opt.text);
      if (!val || val === "-1" || val === "-999" || M.isPlaceholderText(txt)) return "";
      return txt;
    }
    if (tag === "INPUT" || tag === "TEXTAREA") {
      const val = (el.value || "").trim();
      if (val) return val;
      if (el.getAttribute("role") === "combobox") {
        const ctrl = el.closest(".select__control, [class*='select__control']");
        const single = ctrl?.querySelector(".select__single-value, [class*='singleValue']");
        if (single) {
          const sv = clean(single.innerText);
          if (sv && !M.isPlaceholderText(sv)) return sv;
        }
      }
      return "";
    }
    const txt = clean(el.innerText);
    return M.isPlaceholderText(txt) ? "" : txt;
  }

  function findPhoneTypeFallbackOption(options, getText, question) {
    if (!/\b(?:phone\s*(?:device\s*)?type|device\s*type)\b/i.test(question || "")) return null;
    const priority = [
      "mobile",
      "mobile phone",
      "cell",
      "cell phone",
      "home cellular",
      "cellular",
      "home",
      "home phone",
      "personal"
    ];
    for (const candidate of priority) {
      const exact = options.find(opt => M.normalizeText(getText(opt)) === candidate);
      if (exact) return exact;
    }
    for (const candidate of priority) {
      const partial = options.find(opt => {
        const norm = M.normalizeText(getText(opt));
        if (!norm || /\b(?:work|office|business|fax|pager)\b/.test(norm)) return false;
        return norm.includes(candidate);
      });
      if (partial) return partial;
    }
    return null;
  }

  function findDeclineFallbackOption(options, getText, answer, question) {
    const a = M.normalizeText((answer || "").replace(/['’‘]/g, ""));
    const isDeclineAns =
      a.includes("dont wish") || a.includes("do not wish") || a.includes("decline") ||
      a.includes("prefer not") || a.includes("choose not");
    if (!isDeclineAns) return null;

    const declineRe = /\b(?:decline|do\s+not\s+wish|don'?t\s+wish|do\s+not\s+want|don'?t\s+want|prefer\s+not|choose\s+not|rather\s+not|not\s+wish\s+to|do\s+not\s+disclose|do\s+not\s+provide|undisclosed|opt\s+out)\b/i;
    const decl = options.find(opt => declineRe.test(getText(opt) || ""));
    if (decl) return decl;

    // If an EEO question (e.g. Hispanic/Latino or Transgender) is strictly Yes/No with no decline option, fall back to No.
    if (/\b(?:hispanic|latino|transgender|veteran|disability)\b/i.test(question || "")) {
      return options.find(opt => /^no(?:\b|$)/i.test(clean(getText(opt)))) || null;
    }
    return null;
  }

  function findLooseYesNoOption(options, getText, answer) {
    const a = M.normalizeText(answer);
    if (a !== "yes" && a !== "no") return null;
    if (a === "yes") {
      return options.find(opt => {
        const n = M.normalizeText(getText(opt));
        return n === "yes" || n.startsWith("yes ") || n.startsWith("i am ") || n.startsWith("i do ") || n.startsWith("i have ") ||
          n.startsWith("i consent") || n === "agree" || n === "i agree" ||
          n === "acknowledge" || n === "i acknowledge" || n === "acknowledged" || n.startsWith("acknowledge ") ||
          n === "accept" || n === "i accept" || n === "confirm" || n === "i confirm";
      }) || null;
    }
    return options.find(opt => {
      const n = M.normalizeText(getText(opt));
      if (n.includes("identify as a veteran")) return false;
      return n === "no" || n.startsWith("no ") || n.includes("i do not ") || n.includes("i don t ") || n.includes("i have not ") || n.includes("i am not ") || n.includes("none of the above");
    }) || null;
  }

  async function fillIcimsDropdown(triggerEl, answer, question) {
    const baseId = (triggerEl.id || "").replace(/_icimsDropdown$/i, "");
    triggerEl.scrollIntoView({ block: "center", behavior: "instant" });
    triggerEl.click();

    // Wait for dropdown options to render
    let options = [];
    for (let attempt = 0; attempt < 10; attempt++) {
      await sleep(150);
      const resultsEl =
        (baseId && document.getElementById(`${baseId}_dropdown-results`)) ||
        document.getElementById("dropdownResults") ||
        document.querySelector(".dropdown-results:not([style*='display: none'])");
      if (resultsEl && isVisible(resultsEl)) {
        const items = Array.from(resultsEl.querySelectorAll('li[role="option"], li.result-selectable, li.dropdown-result'))
          .filter(li => isVisible(li) && !M.isPlaceholderText(li.innerText || li.getAttribute("aria-label") || ""));
        if (items.length > 0) {
          options = items;
          break;
        }
      }
    }

    if (options.length === 0) {
      // Close dropdown cleanly
      document.body.click();
      return false;
    }

    // Fast-path for US phone country code (#dropdown -> li[dropdown-result="US"])
    if (triggerEl.id === "dropdown" && /united states/i.test(answer)) {
      const us = options.find(li => li.getAttribute("dropdown-result") === "US" || /\(\+1\)\s*united states/i.test(li.innerText || ""));
      if (us) {
        us.click();
        await sleep(150);
        return true;
      }
    }

    // Find best matching option
    let match = options.find(li => M.normalizeText(li.innerText || li.getAttribute("aria-label")) === M.normalizeText(answer));
    if (!match) {
      match = options.find(li => M.answersEqual(answer, li.innerText || li.getAttribute("aria-label") || "", question));
    }
    if (!match) {
      match = findPhoneTypeFallbackOption(options, li => li.innerText || li.getAttribute("aria-label") || "", question);
    }
    if (!match) {
      match = findDeclineFallbackOption(options, li => li.innerText || li.getAttribute("aria-label") || "", answer, question) ||
        findLooseYesNoOption(options, li => li.innerText || li.getAttribute("aria-label") || "", answer);
    }
    if (!match && /how did you hear|source/i.test(question)) {
      match = options.find(li => /linkedin/i.test(li.innerText || "")) ||
        options.find(li => /job board/i.test(li.innerText || "")) ||
        options[0];
    }

    if (match) {
      match.scrollIntoView({ block: "nearest", behavior: "instant" });
      match.click();
      await sleep(200);
      return true;
    }

    // Close dropdown if no match found
    triggerEl.click();
    return false;
  }

  async function fillGenericCombobox(el, answer, question) {
    const reactSelectCtrl = el.closest(".select__control, [class*='select__control']");
    const clickTarget = reactSelectCtrl || el;
    clickTarget.scrollIntoView({ block: "center", behavior: "instant" });

    const findVisibleMenuOptions = () => {
      const controlledId = (el.getAttribute("aria-controls") || el.getAttribute("aria-owns") || "").split(/\s+/)[0];
      let scope = controlledId ? document.getElementById(controlledId) : null;
      if (!scope || !isVisible(scope)) {
        const popups = Array.from(document.querySelectorAll('[role="listbox"], .select__menu, [class*="select__menu"], [data-automation-id="activeListContainer"]')).filter(isVisible);
        scope = popups[popups.length - 1] || null;
      }
      if (!scope) return [];
      return Array.from(scope.querySelectorAll('[role="option"]:not([data-automation-id="selectedItem"]), .select__option, div[class*="-option"], li'))
        .filter(opt => isVisible(opt) && !M.isPlaceholderText(opt.innerText));
    };

    if (clickTarget.tagName === "BUTTON") {
      clickTarget.focus();
      clickTarget.click();
    } else if (reactSelectCtrl && el.tagName === "INPUT") {
      // Greenhouse React-Select v5 opens cleanly on focus + ArrowDown without accidentally toggling closed
      el.focus();
      el.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowDown", code: "ArrowDown", keyCode: 40, which: 40, bubbles: true, cancelable: true }));
      await sleep(160);
      if (findVisibleMenuOptions().length === 0) {
        const toggleBtn = reactSelectCtrl.querySelector('button[aria-label*="Toggle" i], .select__dropdown-indicator, [class*="indicatorContainer"]');
        const openEl = toggleBtn || reactSelectCtrl;
        openEl.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true }));
        openEl.dispatchEvent(new MouseEvent("mouseup", { bubbles: true, cancelable: true }));
        openEl.click();
      }
    } else {
      clickTarget.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true }));
      clickTarget.click();
      if (el.tagName === "INPUT") {
        el.focus();
      }
    }

    let opts = findVisibleMenuOptions();
    for (let attempt = 0; attempt < 6 && opts.length === 0; attempt++) {
      await sleep(180);
      opts = findVisibleMenuOptions();
    }

    let match = opts.find(opt => M.normalizeText(opt.innerText) === M.normalizeText(answer));
    if (!match) match = opts.find(opt => M.answersEqual(answer, opt.innerText, question));
    if (!match) match = findPhoneTypeFallbackOption(opts, opt => opt.innerText || "", question);
    if (!match) match = findDeclineFallbackOption(opts, opt => opt.innerText || "", answer, question);
    if (!match) match = findLooseYesNoOption(opts, opt => opt.innerText || "", answer);
    if (match) {
      match.scrollIntoView({ block: "nearest", behavior: "instant" });
      match.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, cancelable: true }));
      match.click();
      await sleep(180);
      return true;
    }

    // Close menu cleanly if nothing matched
    el.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    return false;
  }

  function fillNativeSelect(selectEl, answer, question) {
    const opts = Array.from(selectEl.options).filter(o => !o.disabled);
    if (selectEl.multiple) {
      const tokens = String(answer).split(/[,;|]/).map(t => t.trim()).filter(t => t.length >= 2);
      let matched = 0;
      for (const opt of opts) {
        const txt = clean(opt.text);
        if (!opt.value || M.isPlaceholderText(txt)) continue;
        if (tokens.some(tok => M.answersEqual(tok, txt, question) || txt.toLowerCase().includes(tok.toLowerCase()))) {
          opt.selected = true;
          matched++;
        }
      }
      if (matched > 0) {
        selectEl.dispatchEvent(new Event("input", { bubbles: true }));
        selectEl.dispatchEvent(new Event("change", { bubbles: true }));
        return true;
      }
      return false;
    }

    let match = opts.find(o => o.value && !M.isPlaceholderText(o.text) && M.normalizeText(o.text) === M.normalizeText(answer));
    if (!match) {
      match = opts.find(o => o.value && !M.isPlaceholderText(o.text) && M.answersEqual(answer, o.text, question));
    }
    if (!match) {
      const selectable = opts.filter(o => o.value && !M.isPlaceholderText(o.text));
      match = findPhoneTypeFallbackOption(selectable, o => o.text || "", question) ||
        findDeclineFallbackOption(selectable, o => o.text || "", answer, question) ||
        findLooseYesNoOption(selectable, o => o.text || "", answer);
    }
    if (!match && /how did you hear|source/i.test(question)) {
      match = opts.find(o => /linkedin/i.test(o.text)) ||
        opts.find(o => /job board/i.test(o.text)) ||
        opts.find(o => o.value && o.value !== "-1" && o.value !== "-999" && !M.isPlaceholderText(o.text));
    }
    if (!match && /^please specify$/i.test(question)) {
      match = opts.find(o => /linkedin/i.test(o.text)) ||
        opts.find(o => /not applicable/i.test(o.text)) ||
        opts.find(o => o.value && o.value !== "-1" && o.value !== "-999" && !M.isPlaceholderText(o.text));
    }

    if (match) {
      selectEl.value = match.value;
      selectEl.dispatchEvent(new Event("input", { bubbles: true }));
      selectEl.dispatchEvent(new Event("change", { bubbles: true }));
      selectEl.dispatchEvent(new Event("blur", { bubbles: true }));
      return true;
    }
    return false;
  }

  async function fixParsedAddressIfWrong(profile) {
    let fixed = 0;
    const streetEl = document.querySelector('input[id$="AddressStreet1"], input[name$="AddressStreet1"]');
    if (streetEl && isVisible(streetEl) && profile.street && streetEl.value.trim().toLowerCase() !== profile.street.toLowerCase()) {
      setNativeValue(streetEl, profile.street);
      fixed++;
    }
    const cityEl = document.querySelector('input[id$="AddressCity"], input[name$="AddressCity"]');
    if (cityEl && isVisible(cityEl) && profile.city && cityEl.value.trim().toLowerCase() !== profile.city.toLowerCase()) {
      setNativeValue(cityEl, profile.city);
      fixed++;
    }
    const zipEl = document.querySelector('input[id$="AddressZip"], input[name$="AddressZip"]');
    if (zipEl && isVisible(zipEl) && profile.zip && zipEl.value.trim() !== profile.zip) {
      setNativeValue(zipEl, profile.zip);
      fixed++;
    }
    const countryDd = document.querySelector('a[id$="AddressCountry_icimsDropdown"][role="combobox"]');
    if (countryDd && isVisible(countryDd) && M.isPlaceholderText(countryDd.innerText)) {
      if (await fillIcimsDropdown(countryDd, profile.country, "Country")) {
        fixed++;
        await sleep(500);
      }
    }
    const stateDd = document.querySelector('a[id$="AddressState_icimsDropdown"][role="combobox"]');
    if (stateDd && isVisible(stateDd) && profile.state) {
      const cur = clean(stateDd.innerText);
      if (cur.toLowerCase() !== profile.state.toLowerCase() && !/please select a country/i.test(cur)) {
        if (await fillIcimsDropdown(stateDd, profile.state, "State")) fixed++;
      }
    }
    return fixed;
  }

  function findWorkdayExperiencePanels() {
    const titleSelector = '[data-automation-id="jobTitle"], input[name="jobTitle"], [data-automation-id="formField-jobTitle"] input';
    const companySelector = '[data-automation-id="company"], input[name="companyName"], input[name="company"], [data-automation-id="formField-company"] input, [data-automation-id="formField-companyName"] input';
    const titleInputs = Array.from(document.querySelectorAll(titleSelector)).filter(isVisible);
    const panels = [];
    const seen = new Set();

    for (const titleEl of titleInputs) {
      let cur = titleEl.parentElement;
      let best = null;
      for (let depth = 0; depth < 14 && cur && cur !== document.body; depth++, cur = cur.parentElement) {
        const titlesInNode = cur.querySelectorAll(titleSelector).length;
        if (titlesInNode !== 1) {
          if (best) break;
          continue;
        }
        const hasCompany = Boolean(cur.querySelector(companySelector));
        if (!hasCompany) continue;
        best = cur;
        if (cur.querySelector('[data-automation-id="dateInputWrapper"], [data-automation-id="dateSectionYear-input"], [data-automation-id="panel-set-delete-button"], textarea')) {
          best = cur;
        }
      }
      if (best && !seen.has(best)) {
        seen.add(best);
        panels.push(best);
      }
    }
    return panels;
  }

  function isKnownResumeEmployer(companyText, profile) {
    const norm = M.normalizeText(companyText);
    if (!norm) return false;
    const knownTokens = [
      "rsa conference", "rsac", "allata", "skybridge",
      "bering straits", "bsnc", "osteopathic", "acom", "dsci",
      "ernst young", "ernst and young"
    ];
    if (knownTokens.some(tok => norm.includes(tok) || (norm.length >= 3 && tok.includes(norm)))) {
      return true;
    }
    for (const w of (profile?.workHistory || [])) {
      const c = M.normalizeText(w.company || "");
      if (!c) continue;
      const base = M.normalizeText((w.company || "").split("(")[0]);
      if (norm.includes(base) || base.includes(norm) || norm.includes(c) || c.includes(norm)) {
        return true;
      }
    }
    return false;
  }

  async function fixWorkdaySplitWorkExperience(profile) {
    const titleSelector = '[data-automation-id="jobTitle"], input[name="jobTitle"], [data-automation-id="formField-jobTitle"] input';
    const companySelector = '[data-automation-id="company"], input[name="companyName"], input[name="company"], [data-automation-id="formField-company"] input, [data-automation-id="formField-companyName"] input';
    const descSelector = '[data-automation-id="description"], textarea[data-automation-id="description"], textarea';
    let fixedCount = 0;

    for (let guard = 0; guard < 8; guard++) {
      const panels = findWorkdayExperiencePanels();
      if (panels.length < 2) break;

      let mergedOne = false;
      for (let i = 1; i < panels.length; i++) {
        const panel = panels[i];
        const titleEl = panel.querySelector(titleSelector);
        const companyEl = panel.querySelector(companySelector);
        const descEl = panel.querySelector(descSelector);

        const titleVal = (titleEl?.value || "").trim();
        const companyVal = (companyEl?.value || "").trim();
        const descVal = (descEl?.value || "").trim();

        const dateInputs = Array.from(panel.querySelectorAll(
          '[data-automation-id="dateSectionMonth-input"], [data-automation-id="dateSectionYear-input"], input[aria-label="Month"], input[aria-label="Year"], input[placeholder*="YYYY" i]'
        ));
        const hasDates = dateInputs.some(inp => /\d{2,4}/.test((inp.value || "").trim()));

        // A Workday resume-parsed split bullet creates a bogus card with an unrecognized company
        // (e.g. "Cloud Microservices Systems") and blank Job Title and/or blank From/To dates.
        const isBogusSplit =
          !isKnownResumeEmployer(companyVal, profile) &&
          (!titleVal || !hasDates) &&
          (companyVal.length > 0 || descVal.length > 0);

        if (!isBogusSplit) continue;

        const prevPanel = panels[i - 1];
        const prevDescEl = prevPanel.querySelector(descSelector);
        if (prevDescEl) {
          const prevDesc = (prevDescEl.value || "").trim();
          let fragment = "";
          if (descVal) {
            if (companyVal && !M.normalizeText(descVal).startsWith(M.normalizeText(companyVal))) {
              fragment = `${companyVal}: ${descVal}`;
            } else {
              fragment = descVal;
            }
          } else if (companyVal) {
            fragment = companyVal;
          }

          if (fragment) {
            const probe = M.normalizeText(descVal || fragment).slice(0, 48);
            const alreadyPresent = probe.length >= 12 && M.normalizeText(prevDesc).includes(probe);
            if (!alreadyPresent) {
              const combined = prevDesc ? `${prevDesc}\n\n${fragment}` : fragment;
              prevDescEl.scrollIntoView({ block: "center", behavior: "instant" });
              setNativeValue(prevDescEl, combined);
              fixedCount++;
            }
          }
        }

        // Click Delete on the bogus split Work Experience panel
        const deleteBtn =
          panel.querySelector('[data-automation-id="panel-set-delete-button"]') ||
          Array.from(panel.querySelectorAll("button")).find(b =>
            isVisible(b) && (/^delete$/i.test(clean(b.innerText)) || /delete/i.test(b.getAttribute("aria-label") || ""))
          );
        if (deleteBtn) {
          deleteBtn.scrollIntoView({ block: "center", behavior: "instant" });
          deleteBtn.click();
          fixedCount++;
          mergedOne = true;
          await sleep(450);
          break;
        }
      }

      if (!mergedOne) break;
    }

    return fixedCount;
  }

  async function fillEducationAndWorkHistory(profile) {
    let filled = 0;

    // 0. Merge any Workday split Work Experience panels (e.g. "Cloud Microservices Systems" split out of Allata)
    filled += await fixWorkdaySplitWorkExperience(profile);

    // 1. Remove bogus COMPTIA school row if present in iCIMS education section
    const schoolInputs = Array.from(document.querySelectorAll('input[id*="School" i], input[name*="School" i]')).filter(isVisible);
    for (const sInput of schoolInputs) {
      if (/^comptia$/i.test((sInput.value || "").trim())) {
        setNativeValue(sInput, "");
        const row = sInput.closest("tr, div, fieldset, table");
        if (row) {
          row.querySelectorAll("input[type='text']").forEach(inp => setNativeValue(inp, ""));
        }
        const showLess = Array.from(document.querySelectorAll('input[type="button"], button'))
          .find(b => isVisible(b) && /show less.*education/i.test(b.value || b.innerText || ""));
        if (showLess) {
          showLess.click();
          await sleep(200);
        }
        filled++;
      } else if (/troy university/i.test((sInput.value || "").trim())) {
        const container = sInput.closest("table, fieldset, .iCIMS_FieldRow, div");
        if (container) {
          const gpaInput = container.querySelector('input[id*="GPA" i], input[name*="GPA" i]');
          if (gpaInput && isVisible(gpaInput) && !gpaInput.value.trim()) {
            setNativeValue(gpaInput, profile.gpa);
            filled++;
          }
          const startYear = container.querySelector('input[id*="StartDate_Year" i], input[name*="StartDate_Year" i]');
          if (startYear && isVisible(startYear) && !startYear.value.trim()) {
            setNativeValue(startYear, profile.eduStartYear);
            filled++;
          }
          const startMonth = container.querySelector('select[id*="StartDate_Month" i], select[name*="StartDate_Month" i]');
          if (startMonth && isVisible(startMonth) && !readCurrentValue(startMonth)) {
            if (fillNativeSelect(startMonth, profile.eduStartMonth, "Start Month")) filled++;
          }
          const endMonth = container.querySelector('select[id*="GraduationDate_Month" i], select[name*="GraduationDate_Month" i], select[id*="EndDate_Month" i]');
          if (endMonth && isVisible(endMonth)) {
            if (fillNativeSelect(endMonth, profile.eduEndMonth, "End Month")) filled++;
          }
          const endYear = container.querySelector('input[id*="GraduationDate_Year" i], input[name*="GraduationDate_Year" i], input[id*="EndDate_Year" i]');
          if (endYear && isVisible(endYear) && endYear.value.trim() !== profile.eduEndYear) {
            setNativeValue(endYear, profile.eduEndYear);
            filled++;
          }
        }
      }
    }

    // 2. Match work history blocks by employer name
    if (profile.workHistory && profile.workHistory.length > 0) {
      const employerInputs = Array.from(document.querySelectorAll('input[id*="Employer" i], input[name*="Employer" i], input[id*="Company" i], input[name*="Company" i]'))
        .filter(inp => isVisible(inp) && inp.value && inp.value.trim().length >= 2);

      for (const empInput of employerInputs) {
        const empName = empInput.value.trim().toLowerCase();
        const record = profile.workHistory.find(w => {
          const c = (w.company || "").toLowerCase();
          return c.includes(empName) || empName.includes(c.split("(")[0].trim()) ||
            (empName.includes("rsa") && c.includes("rsa")) ||
            (empName.includes("bering") && c.includes("bering")) ||
            (empName.includes("osteopathic") && c.includes("osteopathic")) ||
            (empName.includes("skybridge") && c.includes("skybridge")) ||
            (empName.includes("allata") && c.includes("allata")) ||
            (empName === "dsci" && c.includes("dsci"));
        });
        if (!record) continue;

        const block = empInput.closest("fieldset, table, .iCIMS_FieldGroup, [class*='experience' i], [class*='employment' i]") || empInput.parentElement?.parentElement?.parentElement;
        if (!block) continue;

        const fillBlockInput = (selector, val) => {
          if (!val) return;
          const el = block.querySelector(selector);
          if (el && isVisible(el) && !el.value.trim()) {
            setNativeValue(el, val);
            filled++;
          }
        };

        fillBlockInput('input[id*="Address" i], input[name*="Address" i]', record.street);
        fillBlockInput('input[id*="City" i], input[name*="City" i]', record.city);
        fillBlockInput('input[id*="Zip" i], input[name*="Zip" i]', record.zip);
        fillBlockInput('input[id*="Supervisor" i][id*="Name" i], input[name*="Supervisor" i]:not([name*="Title" i]):not([name*="Phone" i])', record.supervisorName);
        fillBlockInput('input[id*="Supervisor" i][id*="Title" i], input[name*="SupervisorTitle" i]', record.supervisorTitle);
        fillBlockInput('input[id*="Phone" i], input[name*="Phone" i]', record.phone);
        fillBlockInput('input[id*="Reason" i], textarea[id*="Reason" i], input[name*="Reason" i], textarea[name*="Reason" i]', record.reasonForLeaving);

        if (record.mayContact) {
          const mayContactSel = block.querySelector('select[id*="Contact" i], select[name*="Contact" i]');
          if (mayContactSel && isVisible(mayContactSel) && !readCurrentValue(mayContactSel)) {
            if (fillNativeSelect(mayContactSel, record.mayContact, "May We Contact")) filled++;
          }
          const contactRadios = Array.from(block.querySelectorAll('input[type="radio"]')).filter(r => isVisible(r));
          for (const r of contactRadios) {
            const rLbl = getFieldLabel(r);
            if (M.answersEqual(record.mayContact, rLbl, "May We Contact")) {
              if (!r.checked) {
                r.click();
                filled++;
              }
            }
          }
        }
      }
    }

    return filled;
  }

  function findCommonAncestor(elements) {
    const list = (elements || []).filter(Boolean);
    if (list.length === 0) return null;
    let ancestor = list[0].parentElement || list[0];
    while (ancestor && ancestor !== document.body) {
      if (list.every(el => ancestor.contains(el))) {
        return ancestor;
      }
      ancestor = ancestor.parentElement;
    }
    return list[0].closest("fieldset, [role='radiogroup'], .ashby-application-form-field-entry, tr, .iCIMS_FieldRow, .form-group") || list[0].parentElement;
  }

  function inferQuestionFromOptionLabels(optionLabels) {
    const joined = (optionLabels || []).map(l => clean(l).toLowerCase()).join(" | ");
    if (!joined) return "";
    if (/\bmale\b/.test(joined) && /\bfemale\b/.test(joined)) return "Gender";
    if (/\bwhite\b/.test(joined) && (/\basian\b/.test(joined) || /\bblack or african american\b/.test(joined) || /\bhispanic or latino\b/.test(joined) || /\btwo or more races\b/.test(joined))) {
      return "Race/Ethnicity";
    }
    if (/\bprotected veteran\b/.test(joined) || /\bnot a veteran\b/.test(joined)) return "Veteran Status";
    if (/\bhave a disability\b/.test(joined) || /\bdo not have a disability\b/.test(joined)) return "Disability Status";
    return "";
  }

  function isToggleButtonSelected(btn) {
    if (!btn) return false;
    if (btn.getAttribute("aria-pressed") === "true" ||
        btn.getAttribute("aria-checked") === "true" ||
        btn.getAttribute("data-selected") === "true" ||
        btn.getAttribute("data-checked") === "true") {
      return true;
    }
    const ds = (btn.getAttribute("data-state") || "").toLowerCase();
    if (ds === "on" || ds === "checked" || ds === "active" || ds === "selected") return true;
    const cls = typeof btn.className === "string" ? btn.className : "";
    return /(?:^|[\s_-])(?:active|selected|checked|pressed)(?:$|[\s_-])/i.test(cls);
  }

  function extractToggleGroupQuestion(startContainer, memberEls) {
    if (!startContainer) return "";
    const memberSet = new Set(memberEls || []);
    const isInsideMember = (node) => {
      for (const m of memberSet) {
        if (m === node || m.contains(node)) return true;
      }
      return false;
    };

    const readAria = (el) => {
      const labelledBy = (el.getAttribute("aria-labelledby") || "").trim();
      if (labelledBy) {
        const parts = labelledBy.split(/\s+/).map(id => clean(document.getElementById(id)?.innerText || "")).filter(Boolean);
        if (parts.length > 0) return parts.join(" ");
      }
      const aria = clean(el.getAttribute("aria-label") || "");
      return aria;
    };

    let cur = startContainer;
    for (let depth = 0; depth < 5 && cur && cur !== document.body && cur.tagName !== "FORM"; depth++, cur = cur.parentElement) {
      const ariaQ = readAria(cur);
      if (ariaQ && ariaQ.length >= 4 && !/^(?:yes|no|radio\s*group)$/i.test(ariaQ)) {
        return ariaQ;
      }

      const candidates = cur.querySelectorAll('legend, label, .iCIMS_Label, [class*="questionTitle" i], [class*="fieldLabel" i], [class*="label" i], h3, h4, p');
      for (const cand of candidates) {
        if (!isVisible(cand) || isInsideMember(cand)) continue;
        // Skip option labels wrapping a radio/checkbox
        if (cand.querySelector('input[type="radio"], input[type="checkbox"], button')) continue;
        const t = clean(cand.innerText);
        if (!t || t.length < 4 || /^(?:yes|no|n\/a|other)$/i.test(t)) continue;
        return t;
      }
    }
    return "";
  }

  function collectCustomToggleGroups() {
    const groups = [];
    const claimedButtons = new Set();

    // A. Explicit ARIA [role="radiogroup"] containing [role="radio"] buttons/divs
    const ariaGroups = Array.from(document.querySelectorAll('[role="radiogroup"]'));
    for (const grp of ariaGroups) {
      if (isInChrome(grp) || !isVisible(grp)) continue;
      if (grp.querySelector('input[type="radio"]')) continue; // handled by native radio pass
      const btns = Array.from(grp.querySelectorAll('[role="radio"]')).filter(b => !b.disabled && isVisible(b));
      if (btns.length < 2 || btns.length > 8) continue;
      const q = extractToggleGroupQuestion(grp, btns);
      if (!q) continue;
      btns.forEach(b => claimedButtons.add(b));
      const required = grp.getAttribute("aria-required") === "true" || /\*/.test(q);
      groups.push({ container: grp, buttons: btns, question: q, required });
    }

    // B. Segmented Yes/No or toggle <button> groups (e.g., Ashby [ Yes | No ] button controls)
    const candidateButtons = Array.from(document.querySelectorAll('button:not([type="submit"]):not([type="reset"])'))
      .filter(b => !b.disabled && !isInChrome(b) && isVisible(b) && !claimedButtons.has(b));

    const byParent = new Map();
    for (const btn of candidateButtons) {
      const parent = btn.parentElement;
      if (!parent) continue;
      if (!byParent.has(parent)) byParent.set(parent, []);
      byParent.get(parent).push(btn);
    }

    const navActionRe = /^(?:submit|next|back|continue|save|cancel|apply|upload|attach|close|sign\s*in|log\s*in|create\s*account|skip|add|remove|delete|edit)$/i;

    for (const [parent, btns] of byParent.entries()) {
      if (btns.length < 2 || btns.length > 6) continue;
      const labels = btns.map(b => clean(b.innerText || b.getAttribute("aria-label") || ""));
      if (labels.some(l => !l || l.length > 60 || navActionRe.test(l))) continue;

      const isYesNoPair = labels.some(l => /^yes$/i.test(l)) && labels.some(l => /^no$/i.test(l));
      const hasAriaPressed = btns.every(b => b.hasAttribute("aria-pressed") || b.hasAttribute("aria-checked") || b.hasAttribute("data-selected"));
      if (!isYesNoPair && !hasAriaPressed) continue;

      const q = extractToggleGroupQuestion(parent, btns);
      if (!q) continue;

      const fieldContainer = parent.closest('.ashby-application-form-field-entry, fieldset, [role="group"], .form-group') || parent;
      const required = parent.getAttribute("aria-required") === "true" ||
        fieldContainer.getAttribute("aria-required") === "true" ||
        Boolean(fieldContainer.querySelector('[class*="required" i], .required')) ||
        /\*/.test(q);

      btns.forEach(b => claimedButtons.add(b));
      groups.push({ container: parent, buttons: btns, question: q, required });
    }

    return groups;
  }

  async function fillWorkdayCurrentDateInputs() {
    let filled = 0;
    const today = new Date();
    const mm = String(today.getMonth() + 1).padStart(2, "0");
    const dd = String(today.getDate()).padStart(2, "0");
    const yyyy = String(today.getFullYear());

    const wrappers = Array.from(document.querySelectorAll('[data-automation-id="dateInputWrapper"]')).filter(isVisible);
    const seen = new Set();

    const tryFillWrapper = async (wrapper) => {
      if (!wrapper || seen.has(wrapper)) return;
      seen.add(wrapper);

      const monthEl = wrapper.querySelector('[data-automation-id="dateSectionMonth-input"], input[aria-label="Month"]');
      const dayEl = wrapper.querySelector('[data-automation-id="dateSectionDay-input"], input[aria-label="Day"]');
      const yearEl = wrapper.querySelector('[data-automation-id="dateSectionYear-input"], input[aria-label="Year"]');
      if (!monthEl || !dayEl || !yearEl) return; // Work Experience From/To only has Month+Year

      const container = wrapper.closest('[data-automation-id^="formField-"], fieldset, .form-group') || wrapper.parentElement;
      const lblText = clean(container?.querySelector("label, legend")?.innerText || container?.getAttribute("data-automation-id") || "");
      if (/\b(?:birth|dob|start|available|graduation|from|to|expir|education|experience)\b/i.test(lblText)) {
        return;
      }

      const curM = (monthEl.value || "").trim();
      const curD = (dayEl.value || "").trim();
      const curY = (yearEl.value || "").trim();
      if (/\d/.test(curM) || /\d/.test(curD) || /\d/.test(curY)) return;

      monthEl.scrollIntoView({ block: "center", behavior: "instant" });
      monthEl.focus();
      setNativeValue(monthEl, mm);
      dayEl.focus();
      setNativeValue(dayEl, dd);
      yearEl.focus();
      setNativeValue(yearEl, yyyy);
      yearEl.blur();
      await sleep(120);

      // Backup: if Workday's masked date input didn't commit typed values, use the calendar picker Today button
      if (!/\d/.test((yearEl.value || "").trim())) {
        const iconBtn = wrapper.querySelector('[data-automation-id="dateIcon"], button[aria-label*="Calendar" i]') ||
          container?.querySelector('[data-automation-id="dateIcon"], button[aria-label*="Calendar" i]');
        if (iconBtn && isVisible(iconBtn)) {
          iconBtn.click();
          await sleep(250);
          const todayBtn = document.querySelector('[data-automation-id="datePickerSelectedToday"], [data-automation-id="datePickerDay"][aria-current="date"], button[aria-current="date"]');
          if (todayBtn && isVisible(todayBtn)) {
            todayBtn.click();
            await sleep(150);
          }
        }
      }
      filled++;
    };

    for (const w of wrappers) {
      await tryFillWrapper(w);
    }

    // Fallback when dateSection inputs exist without a dateInputWrapper
    const looseDays = Array.from(document.querySelectorAll('[data-automation-id="dateSectionDay-input"], input[aria-label="Day"]')).filter(isVisible);
    for (const dayEl of looseDays) {
      const container = dayEl.closest('[data-automation-id^="formField-"], fieldset, div');
      if (container) await tryFillWrapper(container);
    }

    return filled;
  }

  async function runSinglePass(profile, options = {}) {
    let filledCount = 0;
    const filledFields = [];
    const unansweredRequired = [];
    const password = options.password || "";

    // Clear prior missing highlights
    document.querySelectorAll(`.${HIGHLIGHT_CLASS}`).forEach(el => el.classList.remove(HIGHLIGHT_CLASS));

    // 0. Workday segmented current-date inputs (e.g. Form CC-305 Disability Sign-Off Date *)
    const workdayDatesFilled = await fillWorkdayCurrentDateInputs();
    if (workdayDatesFilled > 0) {
      filledCount += workdayDatesFilled;
      filledFields.push("Date (today)");
    }

    // 1. Checkboxes (GDPR, Privacy Policy, Signature, Jury Waiver — including visually-hidden Ashby checkboxes wrapped in <label>)
    const getCheckboxClickTarget = (cb) => {
      if (isVisible(cb)) return cb;
      if (cb.id) {
        const lbl = document.querySelector(`label[for="${CSS.escape(cb.id)}"]`);
        if (lbl && isVisible(lbl)) return lbl;
      }
      const wrapped = cb.closest("label");
      if (wrapped && isVisible(wrapped)) return wrapped;
      const parent = cb.parentElement;
      if (parent && isVisible(parent) && parent.querySelectorAll('input[type="checkbox"]').length === 1) {
        return parent;
      }
      return null;
    };

    const checkboxes = Array.from(document.querySelectorAll('input[type="checkbox"], [role="checkbox"]'));
    for (const cb of checkboxes) {
      if (cb.disabled || isInChrome(cb)) continue;
      const clickTarget = getCheckboxClickTarget(cb);
      if (!clickTarget) continue;
      let lbl = getFieldLabel(cb);
      // Include surrounding field heading (e.g. Ashby "I have read and agree to <Company>'s Applicant Privacy Notice*" above "[ ] I agree")
      const entryContainer = cb.closest('.ashby-application-form-field-entry, [data-automation-id^="formField-"], fieldset, .form-group, .iCIMS_FieldRow');
      if (entryContainer && (!lbl || lbl.length <= 20)) {
        const heading = entryContainer.querySelector('label, legend, h3, h4, [class*="questionTitle" i], [class*="fieldLabel" i]');
        if (heading && !heading.contains(cb)) {
          const hText = clean(heading.innerText);
          if (hText && hText.length <= 400 && (!lbl || !hText.toLowerCase().includes(lbl.toLowerCase()))) {
            lbl = lbl ? `${hText} ${lbl}` : hText;
          }
        }
      }
      const req = isFieldRequired(cb, lbl) || Boolean(entryContainer && /\*/.test(lbl));
      const ans = M.answerForQuestion(profile, lbl, {
        type: "checkbox",
        id: cb.id,
        name: cb.name,
        dataAutomationId: cb.getAttribute("data-automation-id") || "",
        required: req
      });

      const isNative = cb.tagName === "INPUT";
      const checked = isNative ? cb.checked : cb.getAttribute("aria-checked") === "true";

      if (ans === "Yes") {
        if (!checked) {
          clickTarget.click();
          if (isNative && !cb.checked) {
            cb.click();
          }
          if (isNative && !cb.checked) {
            cb.checked = true;
            cb.dispatchEvent(new Event("input", { bubbles: true }));
            cb.dispatchEvent(new Event("change", { bubbles: true }));
          }
          filledCount++;
          filledFields.push(lbl || cb.id || "Checkbox");
        } else if (cb.id === "accept_gdpr" || /gdpr|privacy/i.test(cb.id || "")) {
          // Re-dispatch change to unlock iCIMS .gdprAnswerSubmitButton
          cb.dispatchEvent(new Event("input", { bubbles: true }));
          cb.dispatchEvent(new Event("change", { bubbles: true }));
        }
      } else if (req && !checked) {
        (clickTarget || cb).classList.add(HIGHLIGHT_CLASS);
        const q = lbl || cb.id || "Required checkbox";
        tagWatchQuestion(cb, q);
        unansweredRequired.push(q);
      }
    }

    // 2. Radio groups (native <input type="radio">, including visually-hidden inputs styled as toggle pills)
    const getRadioClickTarget = (radio) => {
      if (isVisible(radio)) return radio;
      if (radio.id) {
        const lbl = document.querySelector(`label[for="${CSS.escape(radio.id)}"]`);
        if (lbl && isVisible(lbl)) return lbl;
      }
      const wrapped = radio.closest("label");
      if (wrapped && isVisible(wrapped)) return wrapped;
      const parent = radio.parentElement;
      if (parent && isVisible(parent) && parent.querySelectorAll('input[type="radio"]').length === 1) {
        return parent;
      }
      return null;
    };

    const radios = Array.from(document.querySelectorAll('input[type="radio"]'))
      .filter(r => !r.disabled && !isInChrome(r) && Boolean(getRadioClickTarget(r)));
    const radioGroups = new Map();
    for (const r of radios) {
      const key = r.name || r.id;
      if (!radioGroups.has(key)) radioGroups.set(key, []);
      radioGroups.get(key).push(r);
    }
    for (const [groupName, groupRadios] of radioGroups.entries()) {
      if (groupRadios.some(r => r.checked)) continue;
      const commonContainer = findCommonAncestor(groupRadios);
      const container = commonContainer?.closest("fieldset, [role='radiogroup'], .ashby-application-form-field-entry, tr, .iCIMS_FieldRow, .form-group") || commonContainer;
      const optionLabels = groupRadios.map(r => getFieldLabel(r) || clean(getRadioClickTarget(r)?.innerText || ""));
      const optionSet = new Set(optionLabels.map(l => clean(l).toLowerCase()).filter(Boolean));
      const inferredQ = inferQuestionFromOptionLabels(optionLabels);
      let groupQ = extractToggleGroupQuestion(container, groupRadios);
      if (!groupQ || optionSet.has(clean(groupQ).toLowerCase())) {
        groupQ = inferredQ || groupName;
      } else if (inferredQ && !/\b(?:gender|race|ethnicity|veteran|disability|hispanic|latino)\b/i.test(groupQ)) {
        // When a long EEO preamble/bullet list sits between the heading and radio options (e.g. Ashby Race),
        // prefer the unambiguous semantic group type inferred directly from the EEO options.
        groupQ = inferredQ;
      }
      const isYesNo = optionLabels.some(l => /^yes$/i.test(l)) && optionLabels.some(l => /^no$/i.test(l));
      const ans = M.answerForQuestion(profile, groupQ, { type: "radio", name: groupName, isYesNo });
      if (ans) {
        const target = groupRadios.find((r, idx) => M.answersEqual(ans, optionLabels[idx], groupQ));
        if (target) {
          const clickTarget = getRadioClickTarget(target) || target;
          clickTarget.click();
          if (!target.checked) target.click();
          target.dispatchEvent(new Event("change", { bubbles: true }));
          filledCount++;
          filledFields.push(`${groupQ}: ${optionLabels[groupRadios.indexOf(target)] || getFieldLabel(target)}`);
          continue;
        }
      }
      if (groupRadios.some(r => isFieldRequired(r, groupQ)) || /\*/.test(groupQ)) {
        container?.classList.add(HIGHLIGHT_CLASS);
        const q = groupQ || groupName;
        if (container) tagWatchQuestion(container, q);
        for (const r of groupRadios) {
          tagWatchQuestion(r, q);
          const lblTarget = getRadioClickTarget(r);
          if (lblTarget && lblTarget !== r) tagWatchQuestion(lblTarget, q);
        }
        unansweredRequired.push(q);
      } else {
        const q = groupQ || groupName;
        if (container) tagWatchQuestion(container, q);
        for (const r of groupRadios) {
          tagWatchQuestion(r, q);
          const lblTarget = getRadioClickTarget(r);
          if (lblTarget && lblTarget !== r) tagWatchQuestion(lblTarget, q);
        }
      }
    }

    // 2b. Custom segmented button toggles (e.g., Ashby [Yes | No] button pairs) & ARIA [role="radiogroup"]
    const buttonGroups = collectCustomToggleGroups();
    for (const group of buttonGroups) {
      if (group.buttons.some(isToggleButtonSelected)) continue;
      const optionLabels = group.buttons.map(b => clean(b.innerText || b.getAttribute("aria-label") || ""));
      const inferredQ = inferQuestionFromOptionLabels(optionLabels);
      let groupQ = group.question;
      if (!groupQ || (inferredQ && !/\b(?:gender|race|ethnicity|veteran|disability|hispanic|latino)\b/i.test(groupQ))) {
        groupQ = inferredQ || groupQ;
      }
      if (!groupQ) continue;
      const isYesNo = optionLabels.some(l => /^yes$/i.test(l)) && optionLabels.some(l => /^no$/i.test(l));
      const ans = M.answerForQuestion(profile, groupQ, { type: "radio", isYesNo });
      if (ans) {
        const idx = optionLabels.findIndex(lbl => M.answersEqual(ans, lbl, groupQ));
        if (idx >= 0) {
          group.buttons[idx].click();
          filledCount++;
          filledFields.push(`${groupQ}: ${optionLabels[idx]}`);
          continue;
        }
      }
      if (group.required) {
        group.container.classList.add(HIGHLIGHT_CLASS);
        tagWatchQuestion(group.container, groupQ);
        for (const b of group.buttons) tagWatchQuestion(b, groupQ);
        unansweredRequired.push(groupQ);
      } else {
        tagWatchQuestion(group.container, groupQ);
        for (const b of group.buttons) tagWatchQuestion(b, groupQ);
      }
    }

    // 3. Text, Email, Tel, Number, Date, Password, Textarea, Select, and Comboboxes (including a[role="combobox"])
    const selector = [
      'input:not([type="hidden"]):not([type="submit"]):not([type="button"]):not([type="file"]):not([type="checkbox"]):not([type="radio"]):not([type="search"])',
      'textarea',
      'select',
      'a[role="combobox"]',
      'button[role="combobox"]',
      'div[role="combobox"]',
      'button[aria-haspopup="listbox"]'
    ].join(", ");

    const fields = Array.from(document.querySelectorAll(selector));
    for (const field of fields) {
      if (field.disabled || field.readOnly || isInChrome(field) || !isVisible(field)) continue;
      if (field.classList.contains("dropdown-search")) continue;
      if (field.tagName === "SELECT" && isShadowedByIcimsDropdown(field)) continue;

      const cur = readCurrentValue(field);
      if (cur && field.type !== "password") continue;

      const question = getFieldLabel(field);
      const req = isFieldRequired(field, question);
      const isIcimsDd = field.tagName === "A" && (
        field.id.endsWith("_icimsDropdown") ||
        field.id === "dropdown" ||
        field.classList.contains("dropdown-select")
      );
      const isCombo = field.getAttribute("role") === "combobox" || field.getAttribute("aria-haspopup") === "listbox";

      let isYesNo = false;
      if (field.tagName === "SELECT") {
        const optTexts = Array.from(field.options).map(o => clean(o.text).toLowerCase());
        isYesNo = optTexts.includes("yes") && optTexts.includes("no") && optTexts.length <= 5;
      }

      const digitsOnly = field.type === "number" || /digits|0.?9/i.test(question);
      const sectionHint = clean(field.closest("fieldset, section, .iCIMS_FieldGroup")?.querySelector("h2, h3, legend")?.innerText || "");

      const ans = M.answerForQuestion(profile, question, {
        type: (field.type || "").toLowerCase(),
        id: field.id,
        name: field.name,
        dataAutomationId: field.getAttribute("data-automation-id") || "",
        required: req,
        isYesNo,
        isSelectLike: isCombo || isIcimsDd || field.tagName === "SELECT",
        digitsOnly,
        sectionHint,
        password
      });

      if (!ans) {
        if (req && !cur) {
          field.classList.add(HIGHLIGHT_CLASS);
          const q = question || field.id || field.name || "Required field";
          tagWatchQuestion(field, q);
          unansweredRequired.push(q);
        } else if (!cur && question) {
          tagWatchQuestion(field, question);
        }
        continue;
      }

      let ok = false;
      if (field.tagName === "SELECT") {
        ok = fillNativeSelect(field, ans, question);
      } else if (isIcimsDd) {
        ok = await fillIcimsDropdown(field, ans, question);
      } else if (isCombo) {
        ok = await fillGenericCombobox(field, ans, question);
      } else {
        setNativeValue(field, ans);
        ok = true;
      }

      if (ok) {
        filledCount++;
        filledFields.push(question || field.id || field.name);
      } else if (req) {
        field.classList.add(HIGHLIGHT_CLASS);
        const q = question || field.id || field.name || "Required field";
        tagWatchQuestion(field, q);
        unansweredRequired.push(q);
      } else if (question) {
        tagWatchQuestion(field, question);
      }
    }

    return { filledCount, filledFields, unansweredRequired };
  }

  async function fillCurrentFrame(options = {}) {
    isRunningExtensionFill = true;
    try {
      const profileObj = await loadActiveProfile();
      const profile = M.buildProfileIndex(profileObj);

      // Merge & clean up any Workday resume-parsed split Work Experience cards (e.g. bullet headings parsed as fake employers)
      // BEFORE runSinglePass so those deleted bogus cards are not flagged as unanswered required fields.
      let totalFilled = await fixWorkdaySplitWorkExperience(profile);

      const pass1 = await runSinglePass(profile, options);
      totalFilled += pass1.filledCount;
      const allFilledFields = [...pass1.filledFields];

      // Optional address fixer for iCIMS resume-parsed wrong cities (e.g. San Francisco -> Navarre)
      if (options.fixParsedAddress !== false) {
        totalFilled += await fixParsedAddressIfWrong(profile);
      }

      // Optional Education & Work History filler
      if (options.fillWorkHistory) {
        totalFilled += await fillEducationAndWorkHistory(profile);
      }

      // Second pass after 700ms for cascading dropdowns (How did you hear -> Please specify*, Country -> State*)
      let finalUnanswered = pass1.unansweredRequired;
      if (pass1.filledCount > 0) {
        await sleep(700);
        const pass2 = await runSinglePass(profile, options);
        totalFilled += pass2.filledCount;
        allFilledFields.push(...pass2.filledFields);
        finalUnanswered = pass2.unansweredRequired;
      }

      const dedupedUnanswered = [...new Set(finalUnanswered.filter(Boolean))];
      return {
        frameUrl: window.location.href,
        isTopFrame,
        filledCount: totalFilled,
        filledFields: allFilledFields,
        unansweredRequired: dedupedUnanswered
      };
    } finally {
      isRunningExtensionFill = false;
    }
  }

  async function loadActiveProfile() {
    const stored = await chrome.storage.local.get(["customProfile", "accountPassword", "learnedAnswers"]);
    let baseProfile;
    if (stored.customProfile && stored.customProfile.entries) {
      baseProfile = stored.customProfile;
    } else {
      const url = chrome.runtime.getURL("default-profile.json");
      const resp = await fetch(url);
      baseProfile = await resp.json();
    }

    const learned = stored.learnedAnswers && typeof stored.learnedAnswers === "object"
      ? stored.learnedAnswers
      : null;
    if (!learned || Object.keys(learned).length === 0) {
      return baseProfile;
    }

    // Put learned answers FIRST so they override any stale defaults in buildProfileIndex's first-key-wins map
    return {
      ...baseProfile,
      entries: {
        ...learned,
        ...(baseProfile.entries || {})
      }
    };
  }

  async function runFillWithStoredOptions(fillWorkHistory) {
    const stored = await chrome.storage.local.get(["accountPassword", "fixParsedAddress"]);
    return await fillCurrentFrame({
      password: stored.accountPassword || "",
      fixParsedAddress: stored.fixParsedAddress !== false,
      fillWorkHistory: Boolean(fillWorkHistory)
    });
  }

  // Exposed on the content script isolated world so background.js can fan out across ALL frames via chrome.scripting.executeScript
  window.__jaRunFill = async (options = {}) => {
    try {
      const result = await runFillWithStoredOptions(Boolean(options.fillWorkHistory));
      return { ok: true, result };
    } catch (err) {
      return { ok: false, error: String(err) };
    }
  };

  window.__jaUpdateHudStatus = (summary) => {
    const statusEl = document.getElementById("ja-hud-status");
    if (!statusEl || !summary) return;
    const reqLeft = summary.unansweredRequired?.length || 0;
    statusEl.textContent = reqLeft > 0
      ? `Filled ${summary.filledCount} · ${reqLeft} req left`
      : `Filled ${summary.filledCount} ✓`;
    statusEl.title = reqLeft > 0
      ? `Remaining required:\n- ${summary.unansweredRequired.join("\n- ")}`
      : "All detected required fields filled";
  };

  // Listen for fill requests or HUD toggle messages
  chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
    if (msg && msg.type === "JA_FILL_FRAME") {
      runFillWithStoredOptions(Boolean(msg.fillWorkHistory))
        .then(result => sendResponse({ ok: true, result }))
        .catch(err => sendResponse({ ok: false, error: String(err) }));
      return true;
    }
    if (msg && msg.type === "JA_SET_HUD_VISIBILITY" && isTopFrame) {
      const existing = document.getElementById("ja-autofill-hud");
      if (msg.show === false && existing) {
        existing.remove();
      } else if (msg.show !== false && !existing) {
        mountFloatingHudIfEnabled(true);
      }
      sendResponse({ ok: true });
      return false;
    }
  });

  // Known job / ATS portals where auto-filling login & create-account forms is safe
  const JOB_PORTAL_HOST_RE = /(?:icims\.com|myworkdayjobs\.com|workday\.com|greenhouse\.io|ashbyhq\.com|lever\.co|dropbox\.jobs|smartrecruiters\.com|workable\.com|bamboohr\.com|jobvite\.com|rippling\.com|taleo\.net|successfactors\.com|ultipro\.com|ukg\.net|dayforcehcm\.com|paylocity\.com|paycomonline\.net|brassring\.com|avature\.net|breezy\.hr|recruitee\.com|jazzhr\.com|applytojob\.com|pinpointhq\.com|workatastartup\.com|builtin\.com|ziprecruiter\.com|remotesource\.com)/i;

  function isKnownJobPortalFrame() {
    const url = window.location.href || "";
    const ref = document.referrer || "";
    if (JOB_PORTAL_HOST_RE.test(url) || JOB_PORTAL_HOST_RE.test(ref)) return true;
    if (document.querySelector('#icims_content_iframe, iframe[name="icims_content_iframe"], #enterEmailForm, input[name="PersonProfileFields.Login"]')) {
      return true;
    }
    return false;
  }

  function detectAuthOrCreateAccountForm() {
    if (document.querySelector("#enterEmailForm, #enterEmailSubmitButton")) return true;
    const pwFields = Array.from(document.querySelectorAll('input[type="password"]')).filter(el => !el.disabled && !el.readOnly && isVisible(el));
    if (pwFields.length > 0) return true;
    if (document.querySelector('input[name="PersonProfileFields.Login"], input#username, [data-automation-id="createAccountSubmitButton"], [data-automation-id="signInSubmitButton"], [data-automation-id="verifyPassword"]')) {
      return true;
    }
    if (/\/(?:login|signin|sign-in|register|signup|create-account|candidate)\b/i.test(window.location.href)) {
      const emailEl = document.querySelector('#email, input[type="email"], input[name*="email" i], input[name*="login" i]');
      if (emailEl && isVisible(emailEl)) return true;
    }
    return false;
  }

  const autoFilledAuthElements = new WeakSet();
  let authAutoFillInFlight = false;

  async function runAuthAutoFillPass() {
    if (authAutoFillInFlight) return;
    if (!isKnownJobPortalFrame() || !detectAuthOrCreateAccountForm()) return;

    const stored = await chrome.storage.local.get(["autoFillAuth", "accountPassword"]);
    if (stored.autoFillAuth === false) return;

    authAutoFillInFlight = true;
    try {
      const profileObj = await loadActiveProfile();
      const profile = M.buildProfileIndex(profileObj);
      const password = stored.accountPassword || "";
      let filledCount = 0;
      let missingPassword = false;

      const isIcimsEmailGate = Boolean(
        document.querySelector("#enterEmailForm, #enterEmailSubmitButton") ||
        (/icims\.com/i.test(window.location.href) && /\/login\b/i.test(window.location.href))
      );

      // 1. Auth inputs (email, login/username, password, confirm/verify password, and iCIMS email-gate phone)
      const authInputs = Array.from(document.querySelectorAll(
        'input:not([type="hidden"]):not([type="submit"]):not([type="button"]):not([type="file"]):not([type="checkbox"]):not([type="radio"]):not([type="search"]), a#dropdown[role="combobox"]'
      ));

      for (const field of authInputs) {
        if (field.disabled || field.readOnly || isInChrome(field) || !isVisible(field)) continue;
        if (autoFilledAuthElements.has(field)) continue;

        const fieldType = (field.type || "").toLowerCase();
        const dataAutoId = field.getAttribute("data-automation-id") || "";
        const idName = `${field.id || ""} ${field.name || ""} ${dataAutoId}`.toLowerCase();
        const label = getFieldLabel(field);

        const isPassword = fieldType === "password";
        const isEmailOrLogin =
          fieldType === "email" ||
          /personprofilefields\.login|\busername\b|\blogin\b|\bemail\b/.test(idName) ||
          /^(?:email|e-mail|email address|e-mail address|login|username|username or email address)$/i.test(label);
        const isGatePhone =
          isIcimsEmailGate && (
            field.id === "dropdown" ||
            field.id === "rcf3602" ||
            fieldType === "tel" ||
            /phone/.test(idName) ||
            /phone/i.test(label)
          );

        if (!isPassword && !isEmailOrLogin && !isGatePhone) continue;

        const cur = readCurrentValue(field);
        if (cur) {
          autoFilledAuthElements.add(field);
          continue;
        }

        if (isPassword) {
          if (!password) {
            missingPassword = true;
            continue;
          }
          setNativeValue(field, password);
          autoFilledAuthElements.add(field);
          filledCount++;
          continue;
        }

        if (field.tagName === "A" && field.id === "dropdown") {
          const ok = await fillIcimsDropdown(field, profile.countryPhoneCode, "Phone Country Code");
          if (ok) {
            autoFilledAuthElements.add(field);
            filledCount++;
          }
          continue;
        }

        if (isGatePhone && profile.phone) {
          setNativeValue(field, profile.phone);
          autoFilledAuthElements.add(field);
          filledCount++;
          continue;
        }

        if (isEmailOrLogin && profile.email) {
          setNativeValue(field, profile.email);
          autoFilledAuthElements.add(field);
          filledCount++;
        }
      }

      // 2. Auth consent / GDPR / Create Account terms checkboxes
      const authCheckboxes = Array.from(document.querySelectorAll('input[type="checkbox"], [role="checkbox"]'));
      for (const cb of authCheckboxes) {
        if (cb.disabled || isInChrome(cb) || autoFilledAuthElements.has(cb)) continue;
        const lbl = getFieldLabel(cb);
        const cbVisible = isVisible(cb) || (cb.id && isVisible(document.querySelector(`label[for="${CSS.escape(cb.id)}"]`)));
        if (!cbVisible) continue;
        const dataAutoId = cb.getAttribute("data-automation-id") || "";
        const ans = M.answerForQuestion(profile, lbl, {
          type: "checkbox",
          id: cb.id,
          name: cb.name,
          dataAutomationId: dataAutoId,
          required: isFieldRequired(cb, lbl)
        });
        if (ans !== "Yes") continue;

        const isNative = cb.tagName === "INPUT";
        const checked = isNative ? cb.checked : cb.getAttribute("aria-checked") === "true";
        if (!checked) {
          cb.click();
          if (isNative && !cb.checked) cb.checked = true;
          cb.dispatchEvent(new Event("input", { bubbles: true }));
          cb.dispatchEvent(new Event("change", { bubbles: true }));
          filledCount++;
        } else if (cb.id === "accept_gdpr" || /gdpr|privacy/i.test(cb.id || "")) {
          cb.dispatchEvent(new Event("input", { bubbles: true }));
          cb.dispatchEvent(new Event("change", { bubbles: true }));
        }
        autoFilledAuthElements.add(cb);
      }

      if (filledCount > 0 || missingPassword) {
        chrome.runtime.sendMessage({
          type: "JA_AUTH_AUTOFILL_NOTICE",
          filledCount,
          missingPassword
        }).catch(() => {});
      }
    } finally {
      authAutoFillInFlight = false;
    }
  }

  function startAuthAutoFillWatcher() {
    if (!isKnownJobPortalFrame()) return;

    let debounceTimer = null;
    const schedulePass = (delayMs = 300) => {
      clearTimeout(debounceTimer);
      debounceTimer = setTimeout(() => {
        runAuthAutoFillPass().catch(() => {});
      }, delayMs);
    };

    // Initial pass after load
    schedulePass(350);

    // Watch for SPA auth dialogs / switching from Sign In -> Create Account (e.g. Workday, Auth0, iCIMS)
    let observer = null;
    let disconnectTimer = null;
    const armObserver = () => {
      if (observer) return;
      observer = new MutationObserver(() => schedulePass(250));
      if (document.body) {
        observer.observe(document.body, { childList: true, subtree: true });
      }
      clearTimeout(disconnectTimer);
      disconnectTimer = setTimeout(() => {
        if (observer) {
          observer.disconnect();
          observer = null;
        }
      }, 15000);
    };

    armObserver();

    // Re-arm watcher when user clicks a button/link like "Create Account" or navigates SPA routes
    document.addEventListener("click", (evt) => {
      const target = evt.target && evt.target.closest ? evt.target.closest("a, button") : null;
      if (!target) return;
      const txt = clean(target.innerText || target.getAttribute("aria-label") || "");
      if (/\b(?:create account|sign up|register|sign in|log in|next|continue)\b/i.test(txt)) {
        armObserver();
        schedulePass(400);
      }
    }, true);

    window.addEventListener("hashchange", () => {
      armObserver();
      schedulePass(350);
    });
    window.addEventListener("popstate", () => {
      armObserver();
      schedulePass(350);
    });
  }

  // ===== Automatic Job Description Capture & Tailored Resume Upload =====

  function detectPlatformName(urlStr) {
    const u = (urlStr || "").toLowerCase();
    if (u.includes("icims.com")) return "iCIMS";
    if (u.includes("myworkdayjobs.com") || u.includes("workday.com")) return "Workday";
    if (u.includes("greenhouse.io")) return "Greenhouse";
    if (u.includes("ashbyhq.com")) return "Ashby";
    if (u.includes("lever.co")) return "Lever";
    if (u.includes("dropbox.jobs")) return "Dropbox";
    if (u.includes("smartrecruiters.com")) return "SmartRecruiters";
    if (u.includes("linkedin.com")) return "LinkedIn";
    if (u.includes("dice.com")) return "Dice";
    if (u.includes("ziprecruiter.com")) return "ZipRecruiter";
    if (u.includes("remotesource.com")) return "RemoteSource";
    return "ATS";
  }

  function isGenericNonTitle(text) {
    const t = clean(text).toLowerCase();
    if (!t || t.length < 3 || t.length > 140) return true;
    return /^(?:login|log in|sign in|sign up|create account|create profile|enter email|welcome|careers|jobs|job search|dashboard|candidate portal|candidate profile|application|apply|my profile|personal information|eeo|equal employment|thank you|error|home)$/.test(t);
  }

  function inferCompanyFromUrlAndMeta(urlStr) {
    const ogSite = clean(document.querySelector('meta[property="og:site_name"]')?.getAttribute("content") || "");
    if (ogSite && !/icims|workday|greenhouse|lever|ashby/i.test(ogSite)) return ogSite;

    try {
      const u = new URL(urlStr);
      const host = u.hostname.toLowerCase();
      if (host.endsWith(".icims.com")) {
        const sub = host.replace(/\.icims\.com$/, "")
          .replace(/^(?:careers|jobs|external|internal|us|global|apply|recruiting|talent)[-_.]?/i, "")
          .replace(/[-_.]?(?:careers|jobs|external|us)$/i, "");
        if (sub && sub !== "login") {
          return sub.replace(/[-_]+/g, " ").replace(/\b\w/g, c => c.toUpperCase());
        }
      }
      if (host.includes("myworkdayjobs.com")) {
        const sub = host.split(".")[0];
        if (sub) return sub.replace(/[-_]+/g, " ").replace(/\b\w/g, c => c.toUpperCase());
      }
      if (/greenhouse\.io|ashbyhq\.com|lever\.co/.test(host)) {
        const slug = u.pathname.split("/").filter(Boolean)[0];
        if (slug && !/^(?:jobs|apply|embed)$/i.test(slug)) {
          return slug.replace(/[-_]+/g, " ").replace(/\b\w/g, c => c.toUpperCase());
        }
      }
      if (host.includes("dropbox.jobs")) return "Dropbox";
    } catch {
      // Ignore
    }

    const dt = clean(document.title || "");
    const parts = dt.split(/\s+[\|\-–—]\s+/);
    if (parts.length >= 2) {
      const candidate = parts[parts.length - 1].replace(/\b(?:careers|jobs|icims|apply)\b/gi, "").trim();
      if (candidate.length >= 2 && candidate.length <= 50) return candidate;
    }
    return "";
  }

  function extractJobContext() {
    const url = window.location.href || "";
    const platform = detectPlatformName(url);
    const company = inferCompanyFromUrlAndMeta(url);

    // Extract Job Title
    const titleSelectors = [
      "h1.iCIMS_Header",
      ".iCIMS_Header",
      '[data-automation-id="jobPostingHeader"]',
      ".app-title",
      ".posting-headline h2",
      "h1[class*='title' i]",
      "h1"
    ];
    let jobTitle = "";
    for (const sel of titleSelectors) {
      const el = document.querySelector(sel);
      if (!el) continue;
      const txt = clean(el.innerText || "").replace(/\s+in\s+[A-Z][^|]+$/i, "").trim();
      if (!isGenericNonTitle(txt)) {
        jobTitle = txt;
        break;
      }
    }
    if (!jobTitle) {
      const ogTitle = clean(document.querySelector('meta[property="og:title"]')?.getAttribute("content") || "");
      const candidate = ogTitle || clean((document.title || "").split(/\s+[\|\-–—]\s+/)[0] || "");
      if (!isGenericNonTitle(candidate)) jobTitle = candidate;
    }

    // Extract Job Description (only when the frame actually looks like a job posting, not a login/EEO form)
    const isAuthOrFormOnly = /\/(?:login|signin|sign-in|candidate|eeo|questions|form)\b/i.test(url) &&
      !document.querySelector(".iCIMS_JobContent, .iCIMS_InfoMsg_Job, [data-automation-id='jobPostingDescription']");
    let jobDescription = "";
    if (!isAuthOrFormOnly) {
      const jdSelectors = [
        ".iCIMS_JobContent",
        ".iCIMS_InfoMsg_Job",
        '[data-automation-id="jobPostingDescription"]',
        "#job-description",
        "#content .job-post-content",
        ".posting-page .section-wrapper",
        '[class*="job-description" i]',
        '[class*="jobDescription" i]',
        "main",
        "article"
      ];
      for (const sel of jdSelectors) {
        const el = document.querySelector(sel);
        if (!el) continue;
        const txt = (el.innerText || "").replace(/\r/g, "").replace(/\n{3,}/g, "\n\n").trim();
        if (txt.length >= 250 && /responsibilit|qualificat|experience|requirement|about the role|overview|skills|engineer|developer|architect|salary|benefits/i.test(txt)) {
          jobDescription = txt.slice(0, 12000);
          break;
        }
      }
    }

    if (!jobTitle && !jobDescription) return null;
    return { platform, jobTitle, company, jobUrl: url, jobDescription };
  }

  window.__jaExtractJobContext = extractJobContext;

  function captureJobContextIfRelevant() {
    if (!isKnownJobPortalFrame() && !/linkedin\.com\/jobs/i.test(window.location.href)) return;
    const ctx = extractJobContext();
    if (ctx && (ctx.jobDescription.length >= 250 || ctx.jobTitle)) {
      chrome.runtime.sendMessage({ type: "JA_CACHE_JOB_CONTEXT", context: ctx }).catch(() => {});
    }
  }

  function findBestResumeFileInput(force = false) {
    const inputs = Array.from(document.querySelectorAll('input[type="file"]')).filter(el => !el.disabled && !isInChrome(el));
    if (inputs.length === 0) return null;

    const scored = [];
    for (const input of inputs) {
      if (!force && input.files && input.files.length > 0 && input.getAttribute("data-ja-resume-uploaded")) {
        continue;
      }
      const label = getFieldLabel(input);
      const nearby = clean(input.closest("div, section, fieldset, tr, form")?.innerText || "").slice(0, 260);
      const sig = `${input.id || ""} ${input.name || ""} ${input.getAttribute("aria-label") || ""} ${input.getAttribute("data-automation-id") || ""} ${label} ${nearby}`.toLowerCase();

      // Reject explicit cover letter / photo / avatar / transcript inputs unless no resume input exists
      if (/\b(?:cover\s*letter|headshot|photo|avatar|transcript|portfolio|writing\s*sample)\b/.test(sig) && !/\b(?:resume|cv)\b/.test(sig)) {
        continue;
      }

      let score = 1;
      if (/\b(?:resume|cv|curriculum)\b/.test(sig)) score += 10;
      if (/file-upload-input-ref|cp_resume|resumeupload/i.test(sig)) score += 8;
      if ((input.accept || "").toLowerCase().includes("pdf")) score += 3;
      if (isVisible(input)) score += 2;
      scored.push({ input, score });
    }

    if (scored.length === 0) return null;
    scored.sort((a, b) => b.score - a.score);
    return scored[0].input;
  }

  window.__jaHasPendingResumeInput = (force = false) => {
    return Boolean(findBestResumeFileInput(Boolean(force)));
  };

  function base64ToUint8Array(base64) {
    const bin = atob(base64);
    const bytes = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) {
      bytes[i] = bin.charCodeAt(i);
    }
    return bytes;
  }

  window.__jaAttachResume = async ({ fileName, pdfBase64, force = false } = {}) => {
    if (!pdfBase64) return { attached: false, error: "Empty PDF payload." };
    const input = findBestResumeFileInput(Boolean(force));
    if (!input) return { attached: false };

    try {
      const bytes = base64ToUint8Array(pdfBase64);
      const safeName = fileName || "Jonathon_Smith_Resume.pdf";
      const file = new File([bytes], safeName, {
        type: "application/pdf",
        lastModified: Date.now()
      });

      const dt = new DataTransfer();
      dt.items.add(file);
      input.files = dt.files;
      input.setAttribute("data-ja-resume-uploaded", safeName);
      input.dispatchEvent(new Event("input", { bubbles: true }));
      input.dispatchEvent(new Event("change", { bubbles: true }));

      // If iCIMS's resume parser repopulates address fields (e.g. San Francisco, CA) after upload, snap back to personal.md address
      if (/icims\.com/i.test(window.location.href)) {
        setTimeout(async () => {
          try {
            const stored = await chrome.storage.local.get(["fixParsedAddress"]);
            if (stored.fixParsedAddress !== false) {
              const profileObj = await loadActiveProfile();
              const profile = M.buildProfileIndex(profileObj);
              await fixParsedAddressIfWrong(profile);
            }
          } catch {
            // Ignore
          }
        }, 3200);
      }

      return { attached: true, fileName: safeName };
    } catch (err) {
      return { attached: false, error: String(err) };
    }
  };

  const autoTriggeredResumeInputs = new WeakSet();

  async function maybeAutoTailorAndUploadResume() {
    if (!isKnownJobPortalFrame()) return;
    const stored = await chrome.storage.local.get(["autoUploadResume"]);
    if (stored.autoUploadResume === false) return;

    const input = findBestResumeFileInput(false);
    if (!input || autoTriggeredResumeInputs.has(input)) return;
    if (input.files && input.files.length > 0) return;

    autoTriggeredResumeInputs.add(input);
    const liveContext = extractJobContext();
    chrome.runtime.sendMessage({
      type: "JA_TAILOR_AND_UPLOAD_RESUME",
      auto: true,
      force: false,
      liveContext
    }).catch(() => {});
  }

  function startResumeAutoWatcher() {
    if (!isKnownJobPortalFrame() && !/linkedin\.com\/jobs/i.test(window.location.href)) return;

    // Capture JD quickly + again after dynamic SPA content renders
    setTimeout(captureJobContextIfRelevant, 450);
    setTimeout(captureJobContextIfRelevant, 1800);

    // Check for resume upload input on load and when SPA swaps views (e.g. Workday Autofill with Resume / iCIMS Create Profile)
    let timer = null;
    const scheduleResumeCheck = (ms = 650) => {
      clearTimeout(timer);
      timer = setTimeout(() => {
        captureJobContextIfRelevant();
        maybeAutoTailorAndUploadResume().catch(() => {});
      }, ms);
    };

    scheduleResumeCheck(700);

    if (document.body) {
      const obs = new MutationObserver(() => scheduleResumeCheck(500));
      obs.observe(document.body, { childList: true, subtree: true });
      setTimeout(() => obs.disconnect(), 18000);
    }
  }

  // Floating in-page HUD pill (top frame only, shown on ATS / job application pages)
  function isLikelyJobApplicationPage() {
    const host = window.location.hostname.toLowerCase();
    const url = window.location.href.toLowerCase();
    if (/(?:^|\.)(?:dice\.com|linkedin\.com)$/i.test(host)) {
      return false;
    }
    if (JOB_PORTAL_HOST_RE.test(host + url)) {
      return true;
    }
    if (document.querySelector('#icims_content_iframe, iframe[name="icims_content_iframe"], #enterEmailForm')) {
      return true;
    }
    return /\/(?:apply|candidate|application|careers|jobs)\b/.test(url) &&
      document.querySelectorAll("form input, form select, form textarea").length >= 2;
  }

  async function mountFloatingHudIfEnabled(forceCheck = false) {
    if (!isTopFrame) return;
    const stored = await chrome.storage.local.get(["showHud"]);
    if (!forceCheck && stored.showHud === false) return;
    if (!isLikelyJobApplicationPage()) return;
    if (document.getElementById("ja-autofill-hud")) return;

    const hud = document.createElement("div");
    hud.id = "ja-autofill-hud";
    hud.innerHTML = `
      <button id="ja-hud-fill" title="Fill all frames on this page (Alt+Shift+F)">⚡ Fill Form</button>
      <button id="ja-hud-resume" title="Tailor & upload resume PDF for this job">📄 Resume</button>
      <button id="ja-hud-work" title="Fill Work History & Education details">📋 Work/Edu</button>
      <span id="ja-hud-queue-sep" style="display:none"></span>
      <button id="ja-hud-applied" style="display:none" title="Mark this queued job Applied and open the next URL (Alt+Shift+N)">✓ Applied → Next</button>
      <button id="ja-hud-skip" style="display:none" title="Skip this queued job and open the next URL">⏭ Skip</button>
      <span id="ja-hud-status"></span>
      <button id="ja-hud-close" title="Hide bar on this page">×</button>
    `;
    document.body.appendChild(hud);

    const statusEl = hud.querySelector("#ja-hud-status");
    const sepEl = hud.querySelector("#ja-hud-queue-sep");
    const appliedBtn = hud.querySelector("#ja-hud-applied");
    const skipBtn = hud.querySelector("#ja-hud-skip");

    const showQueueControls = (job) => {
      if (!job) return;
      sepEl.style.display = "inline-block";
      appliedBtn.style.display = "inline-flex";
      skipBtn.style.display = "inline-flex";
      const label = [job.company, job.salaryText].filter(Boolean).join(" · ");
      if (label && !statusEl.textContent) {
        statusEl.textContent = label;
        statusEl.title = `${job.title || ""}\n${job.company || ""}${job.salaryText ? `\n${job.salaryText}` : ""}`;
      }
    };

    try {
      chrome.runtime.sendMessage({ type: "JA_GET_TAB_QUEUE_JOB" }, (resp) => {
        if (chrome.runtime.lastError) return;
        if (resp && resp.job) {
          showQueueControls(resp.job);
        }
      });
    } catch {
      // Ignore
    }

    const advanceQueue = async (markStatus) => {
      statusEl.textContent = markStatus === "applied" ? "Saving & loading next..." : "Skipping...";
      try {
        const res = await chrome.runtime.sendMessage({
          type: "JA_QUEUE_MARK_AND_NEXT",
          status: markStatus
        });
        if (res && res.ok && !res.nextJob) {
          statusEl.textContent = "Queue finished ✓";
        } else if (!res || !res.ok) {
          statusEl.textContent = res?.error || "Queue error";
        }
      } catch {
        statusEl.textContent = "Queue error";
      }
    };

    const runViaBackground = async (fillWorkHistory) => {
      statusEl.textContent = "Filling...";
      try {
        const res = await chrome.runtime.sendMessage({ type: "JA_TRIGGER_FILL_ALL_FRAMES", fillWorkHistory });
        if (res && res.ok) {
          const reqLeft = res.unansweredRequired?.length || 0;
          statusEl.textContent = reqLeft > 0
            ? `Filled ${res.filledCount} · ${reqLeft} req left`
            : `Filled ${res.filledCount} ✓`;
          statusEl.title = reqLeft > 0 ? `Remaining required:\n- ${res.unansweredRequired.join("\n- ")}` : "All detected required fields filled";
        } else {
          statusEl.textContent = "No fields";
        }
      } catch (e) {
        statusEl.textContent = "Error";
      }
    };

    const runResumeUpload = async () => {
      statusEl.textContent = "Tailoring resume...";
      try {
        const res = await chrome.runtime.sendMessage({
          type: "JA_TAILOR_AND_UPLOAD_RESUME",
          auto: false,
          force: true
        });
        if (res && res.uploaded) {
          statusEl.textContent = res.tailored ? "Tailored resume ✓" : "Default resume ✓";
          statusEl.title = `${res.fileName}${res.headline ? `\n${res.headline}` : ""}`;
        } else {
          statusEl.textContent = res?.bridgeOffline ? "Bridge offline" : (res?.noFileInput ? "No file input" : "Upload failed");
          statusEl.title = res?.error || "";
        }
      } catch (e) {
        statusEl.textContent = "Error";
      }
    };

    hud.querySelector("#ja-hud-fill").addEventListener("click", () => runViaBackground(false));
    hud.querySelector("#ja-hud-resume").addEventListener("click", runResumeUpload);
    hud.querySelector("#ja-hud-work").addEventListener("click", () => runViaBackground(true));
    appliedBtn.addEventListener("click", () => advanceQueue("applied"));
    skipBtn.addEventListener("click", () => advanceQueue("skipped"));
    hud.querySelector("#ja-hud-close").addEventListener("click", () => hud.remove());
  }

  window.__jaSetHudText = (text, title = "") => {
    const statusEl = document.getElementById("ja-hud-status");
    if (!statusEl) return;
    statusEl.textContent = text;
    if (title) statusEl.title = title;
  };

  mountFloatingHudIfEnabled();
  startAuthAutoFillWatcher();
  startResumeAutoWatcher();
  startManualAnswerLearner();
})();
