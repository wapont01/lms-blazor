// LMS South Carolina collector assist. The admin presses Find; this script then walks the results pages with the
// site's own pager, fetches each row's details page and public action history, and posts every page to the LMS app.
(() => {
  "use strict";
  if (!/\/liclookup\/rec\/rec\.aspx$/i.test(location.pathname)) return;

  const ID = "ctl00_ContentPlaceHolder1_UserInputGen_";
  const GRID_TARGET = "ctl00$ContentPlaceHolder2$gv_results";
  const PAGE_SIZE = 25;
  const DETAIL_CONCURRENCY = 2;
  // Minimum spacing between site requests; heavier sessions draw much larger reCAPTCHA challenges on each Find.
  const REQUEST_GAP_MS = 0;
  // The LMS otherwise only hears from the extension when a whole page is saved (minutes apart at this pace).
  const PROGRESS_EVERY_MS = 15000;
  const ATTEMPTS = 3;
  let lastRequestAt = 0;
  const lastNameInput = document.getElementById(ID + "txt_lastName");
  if (!lastNameInput) return;
  // The value the server rendered with this page is the search that produced the results shown.
  const searchedLastName = (lastNameInput.getAttribute("value") || "").trim();
  let busy = false;
  let linksBlocked = false;
  let lastPrefix = null;

  // ---------- banner ----------
  const style = document.createElement("style");
  style.textContent = `
    #lms-sc-banner { position: fixed; top: 0; left: 0; right: 0; z-index: 2147483647; padding: 10px 16px;
      font: bold 18px Arial, sans-serif; text-align: center; color: #fff; box-shadow: 0 2px 8px rgba(0,0,0,.4); }
    #lms-sc-banner small { display: block; font-weight: normal; font-size: 13px; margin-top: 2px; }
    #lms-sc-banner.find { background: #c62828; animation: lms-sc-blink 1s steps(2, start) infinite; }
    #lms-sc-banner.work { background: #1565c0; }
    #lms-sc-banner.idle { background: #616161; font-size: 14px; }
    @keyframes lms-sc-blink { 50% { background: #ffeb3b; color: #b71c1c; } }
    body { padding-top: 64px !important; }`;
  document.head.appendChild(style);
  const banner = document.createElement("div");
  banner.id = "lms-sc-banner";
  document.body.appendChild(banner);
  const originalTitle = document.title;
  function show(kind, title, detail) {
    banner.className = kind;
    banner.textContent = title + "  [v" + chrome.runtime.getManifest().version + "]";
    if (detail) {
      const small = document.createElement("small");
      small.textContent = detail;
      banner.appendChild(small);
    }
    document.title = kind === "find" ? "⚠ PRESS FIND – " + originalTitle : originalTitle;
  }

  // ---------- LMS app ----------
  function app(path, body) {
    return new Promise(resolve => {
      try {
        chrome.runtime.sendMessage({ path, body }, reply =>
          resolve(chrome.runtime.lastError ? { ok: false, status: 0, error: chrome.runtime.lastError.message } : reply));
      } catch (error) {
        resolve({ ok: false, status: 0, error: String(error) });
      }
    });
  }
  const report = message => app("/event", { message });
  const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

  // ---------- search form ----------
  function prepareSearch(prefix) {
    lastNameInput.value = prefix;
    for (const field of ["txt_firstName", "txt_licNum", "txt_city", "txt_state"]) {
      const input = document.getElementById(ID + field);
      if (input) input.value = "";
    }
    const type = document.getElementById(ID + "ddl_type");
    if (type && [...type.options].some(option => option.value === "All")) type.value = "All";
  }

  function needFind(prefix, reason) {
    prepareSearch(prefix);
    show("find", `PRESS FIND for last names starting with "${prefix}"`,
      (reason ? reason + " — " : "") + "The last name box is filled in and the type is All. Collection starts automatically after the results appear.");
  }

  // ---------- page parsing ----------
  function summaryCount(doc) {
    const label = doc.getElementById("ctl00_ContentPlaceHolder2_lbl_results");
    const match = label && /Your search returned:\s*([0-9,]+)\s*record/i.exec(label.textContent);
    return match ? parseInt(match[1].replace(/,/g, ""), 10) : null;
  }

  function resultsHtml(doc) {
    const label = doc.getElementById("ctl00_ContentPlaceHolder2_lbl_results");
    const grid = doc.getElementById("ctl00_ContentPlaceHolder2_gv_results");
    return label.outerHTML + (grid ? "<div>" + grid.outerHTML + "</div>" : "");
  }

  function rows(doc) {
    const grid = doc.getElementById("ctl00_ContentPlaceHolder2_gv_results");
    if (!grid) return [];
    return [...grid.querySelectorAll("a[href*='Rec2.aspx']")].map(anchor => {
      // Links open a pop-up: javascript:spec_window = window.open('Rec2.aspx?cdi=..&LicNum=..&Name=..', ...)
      const href = anchor.getAttribute("href");
      const target = /Rec2\.aspx\?[^'"]*/i.exec(href);
      const url = new URL(target ? target[0].replace(/&amp;/g, "&") : href, location.href);
      return { href: url.href, licenseNumber: (url.searchParams.get("LicNum") || "").trim(), cdi: url.searchParams.get("cdi") || "" };
    });
  }

  function currentPage(doc) {
    const grid = doc.getElementById("ctl00_ContentPlaceHolder2_gv_results");
    const pager = grid && [...grid.rows].find(row => row.querySelector("td[colspan]"));
    const span = pager && pager.querySelector("span");
    return span ? parseInt(span.textContent.trim(), 10) : 1;
  }

  function formFields(doc) {
    const form = doc.querySelector("form");
    const fields = new URLSearchParams();
    for (const element of form.elements) {
      if (!element.name || element.disabled) continue;
      const kind = (element.type || "").toLowerCase();
      if (["submit", "button", "image", "reset", "file"].includes(kind)) continue;
      if ((kind === "checkbox" || kind === "radio") && !element.checked) continue;
      if (element.tagName === "SELECT") {
        for (const option of element.selectedOptions) fields.append(element.name, option.value);
        continue;
      }
      // Paging must repeat the search that produced the page, not what is typed in the box now.
      fields.append(element.name, element === lastNameInput ? searchedLastName : element.value);
    }
    return { action: new URL(form.getAttribute("action") || location.href, location.href).href, fields };
  }

  function viaBackground(url, init) {
    return new Promise((resolve, reject) => {
      try {
        chrome.runtime.sendMessage({ site: true, url, init }, reply => {
          if (chrome.runtime.lastError) return reject(new Error(chrome.runtime.lastError.message));
          if (!reply || reply.status === 0) return reject(new Error((reply && reply.error) || "no reply"));
          resolve(reply);
        });
      } catch (error) {
        reject(error);
      }
    });
  }

  // Reserves the next start slot synchronously, so overlapping callers queue REQUEST_GAP_MS apart.
  function paced() {
    const start = Math.max(Date.now(), lastRequestAt + REQUEST_GAP_MS);
    lastRequestAt = start;
    return sleep(start - Date.now());
  }

  async function load(url, init) {
    const options = { credentials: "include", cache: "no-store", ...init };
    await paced();
    try {
      const response = await fetch(url, options);
      return { ok: response.ok, status: response.status, url: response.url, text: await response.text() };
    } catch (pageError) {
      try {
        await paced();
        return await viaBackground(url, init);
      } catch (backgroundError) {
        throw new Error(`page: ${pageError.message}; extension: ${backgroundError.message}`);
      }
    }
  }

  async function fetchText(url, init) {
    let lastError;
    const shortUrl = url.replace(/^https:\/\/verify\.llronline\.com/i, "").slice(0, 90);
    for (let attempt = 1; attempt <= ATTEMPTS; attempt++) {
      try {
        const response = await load(url, init);
        if (/ExpiredSearch/i.test(response.url)) throw Object.assign(new Error("search session expired"), { expired: true });
        if (!response.ok) throw new Error("HTTP " + response.status);
        return response.text;
      } catch (error) {
        if (error.expired) throw error;
        lastError = error;
        if (attempt < ATTEMPTS) {
          report(`network error (${error.message}) on ${shortUrl}; retrying ${attempt} of ${ATTEMPTS - 1}`);
          await sleep(2000 * attempt * attempt);
        }
      }
    }
    throw lastError;
  }

  async function nextPage(doc, number) {
    const { action, fields } = formFields(doc);
    fields.set("__EVENTTARGET", GRID_TARGET);
    fields.set("__EVENTARGUMENT", "Page$" + number);
    const html = await fetchText(action, {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded" },
      body: fields.toString()
    });
    const next = new DOMParser().parseFromString(html, "text/html");
    if (summaryCount(next) === null) throw new Error("the site did not return a results page");
    return next;
  }

  function pagerNumbers(doc) {
    const numbers = new Set();
    for (const link of doc.querySelectorAll("a[href*='Page$']")) {
      const match = /Page\$(\d+)/.exec(link.getAttribute("href") || "");
      if (match) numbers.add(Number(match[1]));
    }
    return [...numbers];
  }

  function pick(doc, ids) {
    return ids.map(id => doc.getElementById(id)).filter(Boolean).map(element => element.outerHTML).join("\n");
  }

  async function detail(row) {
    const capture = { licenseNumber: row.licenseNumber, cdi: row.cdi, detailHtml: null, ordersHtml: null, error: null };
    try {
      const doc = new DOMParser().parseFromString(await fetchText(row.href), "text/html");
      capture.detailHtml = pick(doc, ["lbl_name", "lbl_add", "lbl_info", "lbl_links", "Panel1"]);
      if (!capture.detailHtml) capture.error = "details page had no license information";
      const frame = doc.querySelector("iframe[src*='CredentialIdnt']");
      if (frame) {
        const orders = new DOMParser().parseFromString(
          await fetchText(new URL(frame.getAttribute("src"), row.href).href), "text/html");
        const table = orders.querySelector("table[id*='gv_POCred']");
        if (table) capture.ordersHtml = table.outerHTML;
        else capture.error = "public action history table was missing";
      }
    } catch (error) {
      if (error.expired) throw error;
      capture.error = "details could not be loaded after " + ATTEMPTS + " attempts: " + error.message;
    }
    return capture;
  }

  async function details(list, progress) {
    const results = new Array(list.length);
    let next = 0;
    let done = 0;
    async function worker() {
      while (next < list.length) {
        const index = next++;
        results[index] = await detail(list[index]);
        progress(++done);
        await sleep(150);
      }
    }
    await Promise.all(Array.from({ length: Math.min(DETAIL_CONCURRENCY, list.length) }, worker));
    return results;
  }

  // ---------- gap pass: linked records no search returned ----------
  async function collectLinks(state) {
    while (state && state.active && !state.prefix && state.links && state.links.length) {
      const saved = state.linksTotal - state.linksRemaining;
      const list = state.links.map(link => ({
        href: new URL(`Rec2.aspx?cdi=${encodeURIComponent(link.cdi || "")}&LicNum=${encodeURIComponent(link.licenseNumber)}`
          + `&Name=${encodeURIComponent(link.name || "")}`, location.href).href,
        licenseNumber: link.licenseNumber, cdi: link.cdi || "", name: link.name || ""
      }));
      const captures = await details(list, done =>
        show("work", `Opening linked records no search returned: ${saved + done} of ${state.linksTotal}`,
          "Do not press Find or leave this page."));
      const reply = await app("/links", captures.map((capture, index) => ({ ...capture, name: list[index].name })));
      if (!reply.ok || !reply.json || !reply.json.ok) {
        const message = (reply.json && reply.json.message) || reply.error || ("HTTP " + reply.status);
        if (reply.json && reply.json.nextPrefix) return;
        throw new Error("the LMS app refused the linked records: " + message);
      }
      if (reply.json.nextPrefix) return;
      const next = await app("/next");
      state = next.ok ? next.json : null;
    }
  }

  // ---------- collection ----------
  async function collect(state) {
    const prefix = state.prefix;
    let advertised = summaryCount(document);
    let saved = new Set(state.savedPages || []);
    let doc = document;
    const pages = Math.max(1, Math.ceil(advertised / PAGE_SIZE));
    for (let number = 1; number <= pages; number++) {
      // Saved pages are skipped without a request; the pager links shown on the current page are the only
      // valid postback targets, so unsaved pages are reached by hopping through them (about 10 pages per hop).
      if (saved.has(number)) continue;
      while (number > 1 && currentPage(doc) !== number) {
        const here = currentPage(doc);
        const hops = pagerNumbers(doc).filter(target => target > here && target <= number);
        const step = hops.length ? Math.max(...hops) : here + 1;
        show("work", `Collecting "${prefix}": opening page ${step} of ${pages}`, "Do not press Find or leave this page.");
        doc = await nextPage(doc, step);
        if (summaryCount(doc) !== advertised) {
          await report(`"${prefix}" now returns ${summaryCount(doc)} records instead of ${advertised}; press Find again for last names starting with "${prefix}"; waiting for verification`);
          return needFind(prefix, "The results changed while paging");
        }
        if (currentPage(doc) !== step) throw new Error(`the site showed page ${currentPage(doc)} instead of ${step}`);
      }
      if (advertised > 0 && currentPage(doc) !== number) throw new Error(`the site showed page ${currentPage(doc)} instead of ${number}`);
      const list = rows(doc);
      let reportedAt = Date.now();
      const captures = await details(list, done => {
        show("work", `Collecting "${prefix}": page ${number} of ${pages}`, `Details ${done} of ${list.length}. Do not press Find or leave this page.`);
        if (Date.now() - reportedAt >= PROGRESS_EVERY_MS && done < list.length) {
          reportedAt = Date.now();
          report(`"${prefix}": collecting page ${number} of ${pages}, details ${done} of ${list.length}`);
        }
      });
      const reply = await app("/page", {
        prefix, page: number, advertised, searchedLastName, resultsHtml: resultsHtml(doc), details: captures
      });
      if (!reply.ok || !reply.json || !reply.json.ok) {
        const message = (reply.json && reply.json.message) || reply.error || ("HTTP " + reply.status);
        if (reply.json && reply.json.nextPrefix) return;
        throw new Error("the LMS app refused page " + number + ": " + message);
      }
      saved = new Set(reply.json.savedPages);
    }
    const reply = await app("/complete", { prefix, advertised });
    if (reply.json && reply.json.restart) {
      await report(`press Find again for last names starting with "${prefix}"; waiting for verification`);
      needFind(prefix, "The results shifted while paging");
    } else if (reply.json && !reply.json.ok && reply.json.missing) {
      throw new Error("pages still missing: " + reply.json.missing.join(", "));
    }
  }

  async function tick() {
    if (busy) return;
    const reply = await app("/next");
    if (!reply.ok || !reply.json) {
      show("idle", "LMS app is not reachable at 127.0.0.1:5000", "Start the LMS app; this page reconnects automatically.");
      return;
    }
    const state = reply.json;
    if (!state.active) {
      lastPrefix = null;
      show("idle", "LMS: no South Carolina collection is waiting", "Start South Carolina Auto Collect in the LMS admin.");
      return;
    }
    if (!state.prefix && state.links && state.links.length) {
      if (linksBlocked) {
        if (banner.className !== "find")
          show("find", "PRESS FIND for any last name (for example \"ZZ\")",
            "The search session expired. Linked records continue automatically after the results appear.");
        return;
      }
      busy = true;
      try {
        await collectLinks(state);
      } catch (error) {
        linksBlocked = true;
        const message = error.expired ? "the search session expired" : "linked records stopped: " + error.message;
        await report(`${message}; press Find in your browser for any last name (for example "ZZ") to resume; waiting for verification`);
        show("find", "PRESS FIND for any last name (for example \"ZZ\")",
          message.charAt(0).toUpperCase() + message.slice(1) + ". Linked records continue automatically after the results appear.");
      } finally {
        busy = false;
      }
      return;
    }
    const hasResults = summaryCount(document) !== null;
    const grid = document.getElementById("ctl00_ContentPlaceHolder2_gv_results");
    if (!hasResults && grid && searchedLastName.toUpperCase() === state.prefix.toUpperCase() && lastPrefix !== state.prefix) {
      lastPrefix = state.prefix;
      const label = document.getElementById("ctl00_ContentPlaceHolder2_lbl_results");
      await report(`"${state.prefix}" results appeared without a record count (count label: `
        + `${label ? JSON.stringify(label.textContent.trim().slice(0, 120)) : "missing"}, `
        + `${grid.rows.length} grid rows); this search cannot be collected yet`);
      show("find", `"${state.prefix}" results have no record count`, "Reported to the LMS app. Leave this page open.");
      return;
    }
    if (hasResults && searchedLastName.toUpperCase() === state.prefix.toUpperCase() && lastPrefix !== state.prefix) {
      lastPrefix = state.prefix;
      busy = true;
      try {
        show("work", `Collecting "${state.prefix}"`, "Do not press Find or leave this page.");
        await collect(state);
      } catch (error) {
        const message = error.expired
          ? "the search session expired"
          : "collection stopped: " + error.message;
        await report(`"${state.prefix}": ${message}; press Find again for last names starting with "${state.prefix}" to resume; waiting for verification`);
        needFind(state.prefix, message.charAt(0).toUpperCase() + message.slice(1));
      } finally {
        busy = false;
      }
      return;
    }
    if (lastPrefix !== state.prefix || banner.className !== "find") {
      lastPrefix = state.prefix;
      needFind(state.prefix);
    }
  }

  show("idle", "LMS South Carolina assist: connecting…");
  tick();
  setInterval(tick, 3000);
})();
