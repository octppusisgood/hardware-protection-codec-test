const ENDPOINT = "http://127.0.0.1:47621/stream";

chrome.runtime.onMessage.addListener((msg) => {
  if (!msg || msg.type !== "osd_stream" || !msg.payload) return;
  fetch(ENDPOINT, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(msg.payload)
  }).catch(() => {});
});
