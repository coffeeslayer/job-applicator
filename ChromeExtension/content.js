// Content script running in ALL frames (outer page, icims_content_iframe, nested #icims_formFrame, Greenhouse, Ashby, Lever, Workday, Dropbox, etc.)
// Never clicks Submit/Next and never interacts with CAPTCHAs — fills fields cleanly and highlights remaining required fields.

(function () {
  const M = window.JobApplicatorMatcher;
  if (!M) return;

  const isTopFrame = window === window.top;
  const HIGHLIGHT_CLASS = "ja-autofill-missing-required";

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
      const aria = clean(el.getAttribute("aria-label"));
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
      const container = el.closest(".iCIMS_FieldRow, .form-group, .field, .form-field, td, tr, li, fieldset, [class*='question' i]");
      if (container) {
        const heading = container.querySelector("label, legend, .iCIMS_Label, .field-label, p, span");
        if (heading && !heading.contains(el)) {
          const t = clean(heading.innerText);
          if (t && t.length <= 260) parts.push(t);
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
    const row = el.closest(".iCIMS_FieldRow, .form-group, .field, td");
    if (row && row.querySelector("label .required, .iCIMS_Required")) return true;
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
      return (el.value || "").trim();
    }
    const txt = clean(el.innerText);
    return M.isPlaceholderText(txt) ? "" : txt;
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
    el.scrollIntoView({ block: "center", behavior: "instant" });
    el.click();
    await sleep(250);

    const controlledId = (el.getAttribute("aria-controls") || el.getAttribute("aria-owns") || "").split(/\s+/)[0];
    let scope = controlledId ? document.getElementById(controlledId) : null;
    if (!scope || !isVisible(scope)) {
      const popups = Array.from(document.querySelectorAll('[role="listbox"], .select__menu, [data-automation-id="activeListContainer"]')).filter(isVisible);
      scope = popups[popups.length - 1] || document;
    }

    const opts = Array.from(scope.querySelectorAll('[role="option"], .select__option, li'))
      .filter(opt => isVisible(opt) && !M.isPlaceholderText(opt.innerText));

    let match = opts.find(opt => M.normalizeText(opt.innerText) === M.normalizeText(answer));
    if (!match) match = opts.find(opt => M.answersEqual(answer, opt.innerText, question));
    if (match) {
      match.click();
      await sleep(180);
      return true;
    }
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

  async function fillEducationAndWorkHistory(profile) {
    let filled = 0;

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

  async function runSinglePass(profile, options = {}) {
    let filledCount = 0;
    const filledFields = [];
    const unansweredRequired = [];
    const password = options.password || "";

    // Clear prior missing highlights
    document.querySelectorAll(`.${HIGHLIGHT_CLASS}`).forEach(el => el.classList.remove(HIGHLIGHT_CLASS));

    // 1. Checkboxes (GDPR, Privacy Policy, Signature, Jury Waiver)
    const checkboxes = Array.from(document.querySelectorAll('input[type="checkbox"], [role="checkbox"]'));
    for (const cb of checkboxes) {
      if (cb.disabled || isInChrome(cb)) continue;
      const lbl = getFieldLabel(cb);
      const cbVisible = isVisible(cb) || (cb.id && isVisible(document.querySelector(`label[for="${CSS.escape(cb.id)}"]`)));
      if (!cbVisible) continue;
      const req = isFieldRequired(cb, lbl);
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
          cb.click();
          if (isNative && !cb.checked) {
            cb.checked = true;
          }
          cb.dispatchEvent(new Event("input", { bubbles: true }));
          cb.dispatchEvent(new Event("change", { bubbles: true }));
          filledCount++;
          filledFields.push(lbl || cb.id || "Checkbox");
        } else if (cb.id === "accept_gdpr" || /gdpr|privacy/i.test(cb.id || "")) {
          // Re-dispatch change to unlock iCIMS .gdprAnswerSubmitButton
          cb.dispatchEvent(new Event("input", { bubbles: true }));
          cb.dispatchEvent(new Event("change", { bubbles: true }));
        }
      } else if (req && !checked) {
        cb.classList.add(HIGHLIGHT_CLASS);
        unansweredRequired.push(lbl || cb.id || "Required checkbox");
      }
    }

    // 2. Radio groups
    const radios = Array.from(document.querySelectorAll('input[type="radio"]')).filter(r => !r.disabled && !isInChrome(r) && isVisible(r));
    const radioGroups = new Map();
    for (const r of radios) {
      const key = r.name || r.id;
      if (!radioGroups.has(key)) radioGroups.set(key, []);
      radioGroups.get(key).push(r);
    }
    for (const [groupName, groupRadios] of radioGroups.entries()) {
      if (groupRadios.some(r => r.checked)) continue;
      const container = groupRadios[0].closest("fieldset, [role='radiogroup'], tr, .iCIMS_FieldRow, .form-group, div");
      const groupQ = clean(
        container?.querySelector("legend, .iCIMS_Label, label, p, h3, h4")?.innerText ||
        groupName
      );
      const optionLabels = groupRadios.map(r => getFieldLabel(r));
      const isYesNo = optionLabels.some(l => /^yes$/i.test(l)) && optionLabels.some(l => /^no$/i.test(l));
      const ans = M.answerForQuestion(profile, groupQ, { type: "radio", name: groupName, isYesNo });
      if (ans) {
        const target = groupRadios.find((r, idx) => M.answersEqual(ans, optionLabels[idx], groupQ));
        if (target) {
          target.click();
          target.dispatchEvent(new Event("change", { bubbles: true }));
          filledCount++;
          filledFields.push(`${groupQ}: ${getFieldLabel(target)}`);
          continue;
        }
      }
      if (groupRadios.some(r => isFieldRequired(r, groupQ))) {
        container?.classList.add(HIGHLIGHT_CLASS);
        unansweredRequired.push(groupQ || groupName);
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
        digitsOnly,
        sectionHint,
        password
      });

      if (!ans) {
        if (req && !cur) {
          field.classList.add(HIGHLIGHT_CLASS);
          unansweredRequired.push(question || field.id || field.name || "Required field");
        }
        continue;
      }

      let ok = false;
      if (field.tagName === "SELECT") {
        ok = fillNativeSelect(field, ans, question);
      } else if (isIcimsDd) {
        ok = await fillIcimsDropdown(field, ans, question);
      } else if (isCombo && field.tagName !== "INPUT") {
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
        unansweredRequired.push(question || field.id || field.name || "Required field");
      }
    }

    return { filledCount, filledFields, unansweredRequired };
  }

  async function fillCurrentFrame(options = {}) {
    const profileObj = await loadActiveProfile();
    const profile = M.buildProfileIndex(profileObj);

    const pass1 = await runSinglePass(profile, options);
    let totalFilled = pass1.filledCount;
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
  }

  async function loadActiveProfile() {
    const stored = await chrome.storage.local.get(["customProfile", "accountPassword"]);
    if (stored.customProfile && stored.customProfile.entries) {
      return stored.customProfile;
    }
    const url = chrome.runtime.getURL("default-profile.json");
    const resp = await fetch(url);
    return await resp.json();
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
  const JOB_PORTAL_HOST_RE = /(?:icims\.com|myworkdayjobs\.com|workday\.com|greenhouse\.io|ashbyhq\.com|lever\.co|dropbox\.jobs|smartrecruiters\.com|workable\.com|bamboohr\.com|jobvite\.com|rippling\.com|taleo\.net|successfactors\.com|ultipro\.com|ukg\.net|dayforcehcm\.com|paylocity\.com|paycomonline\.net|brassring\.com|avature\.net|breezy\.hr|recruitee\.com|jazzhr\.com|dice\.com|ziprecruiter\.com|remotesource\.com)/i;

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
    if (JOB_PORTAL_HOST_RE.test(host + url) || /linkedin\.com\/jobs/i.test(host + url)) {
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
})();
