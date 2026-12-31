// Relays the content script's calls to the local LMS app; page scripts cannot reach 127.0.0.1 themselves.
const APP = "http://127.0.0.1:5000/api/collectors/south-carolina/assist";

const SITE = /^https:\/\/verify\.llronline\.com\//i;

// Fallback for site requests the page context could not complete; uses the browser's own site cookies.
function siteFetch(message, reply) {
  if (typeof message.url !== "string" || !SITE.test(message.url)) {
    reply({ ok: false, status: 0, error: "not a South Carolina lookup address" });
    return false;
  }
  fetch(message.url, { credentials: "include", cache: "no-store", ...(message.init || {}) })
    .then(async response => reply({ ok: response.ok, status: response.status, url: response.url, text: await response.text() }))
    .catch(error => reply({ ok: false, status: 0, error: String(error) }));
  return true;
}

chrome.runtime.onMessage.addListener((message, _sender, reply) => {
  if (message && message.site) return siteFetch(message, reply);
  if (!message || typeof message.path !== "string" || !/^\/(next|page|complete|links|event)$/.test(message.path)) {
    reply({ ok: false, status: 0, error: "unknown call" });
    return false;
  }
  fetch(APP + message.path, {
    method: message.body === undefined ? "GET" : "POST",
    headers: { "Content-Type": "application/json", "X-Lms-Collector": "sc-llr-assist" },
    body: message.body === undefined ? undefined : JSON.stringify(message.body),
    cache: "no-store"
  })
    .then(async response => {
      const text = await response.text();
      let json = null;
      try { json = text ? JSON.parse(text) : null; } catch { }
      reply({ ok: response.ok, status: response.status, json });
    })
    .catch(error => reply({ ok: false, status: 0, error: String(error) }));
  return true;
});
