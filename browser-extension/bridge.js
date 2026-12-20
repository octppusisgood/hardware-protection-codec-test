window.addEventListener("message", (event) => {
  if (event.source !== window) return;
  const data = event.data;
  if (!data || data.__gpuCodecOsd !== true) return;
  try {
    chrome.runtime.sendMessage({ type: "osd_stream", payload: data });
  } catch {}
});
