(() => {
  if (window.__gpuCodecOsdHooked) return;
  window.__gpuCodecOsdHooked = true;

  let lastVideoMime = "";
  let lastVideoEl = null;
  let lastFrames = 0;
  let lastFrameTime = 0;
  let measuredFps = 0;

  function recordMime(mime) {
    if (typeof mime !== "string") return;
    const lower = mime.toLowerCase();
    if (lower.startsWith("video/") || /codecs\s*=\s*"?(av01|hev1|hvc1|dvh1|dvhe|vp09|vp9|vp8|avc1|avc3)/i.test(mime)) {
      if (!lower.startsWith("audio/")) {
        lastVideoMime = mime;
      }
    }
  }

  function wrapMediaSource(ctor) {
    if (!ctor || !ctor.prototype || ctor.prototype.__gpuCodecWrapped) return;
    ctor.prototype.__gpuCodecWrapped = true;
    const origAdd = ctor.prototype.addSourceBuffer;
    if (typeof origAdd === "function") {
      ctor.prototype.addSourceBuffer = function (mimeType) {
        try { recordMime(mimeType); } catch {}
        const sb = origAdd.apply(this, arguments);
        if (sb && typeof sb.changeType === "function" && !sb.__gpuCodecChangeWrapped) {
          sb.__gpuCodecChangeWrapped = true;
          const origChange = sb.changeType;
          sb.changeType = function (newType) {
            try { recordMime(newType); } catch {}
            return origChange.apply(this, arguments);
          };
        }
        return sb;
      };
    }
  }

  wrapMediaSource(window.MediaSource);
  wrapMediaSource(window.ManagedMediaSource);

  function pickActiveVideo() {
    const videos = Array.from(document.querySelectorAll("video"));
    if (videos.length === 0) return null;
    // Prefer largest playing video with non-zero dimensions.
    let best = null;
    let bestScore = -1;
    for (const v of videos) {
      const area = (v.videoWidth || 0) * (v.videoHeight || 0);
      if (area <= 0) continue;
      const score = area * (v.paused ? 0.1 : 10);
      if (score > bestScore) {
        bestScore = score;
        best = v;
      }
    }
    return best;
  }

  setInterval(() => {
    const video = pickActiveVideo();
    if (!video) return;

    const now = performance.now();
    if (video !== lastVideoEl) {
      lastVideoEl = video;
      lastFrames = 0;
      lastFrameTime = now;
      measuredFps = 0;
    }

    if (typeof video.getVideoPlaybackQuality === "function") {
      const q = video.getVideoPlaybackQuality();
      const total = q ? q.totalVideoFrames : 0;
      if (lastFrameTime > 0 && total >= lastFrames) {
        const dt = (now - lastFrameTime) / 1000.0;
        if (dt >= 0.4) {
          const df = total - lastFrames;
          measuredFps = video.paused ? 0 : Math.round((df / dt) * 10) / 10;
          lastFrames = total;
          lastFrameTime = now;
        }
      } else {
        lastFrames = total;
        lastFrameTime = now;
      }
    }

    let mime = lastVideoMime;
    if (!mime && video.currentSrc) {
      if (/\.webm(\?|$)/i.test(video.currentSrc)) mime = "video/webm; codecs=\"vp9\"";
      else if (/\.mp4(\?|$)/i.test(video.currentSrc)) mime = "video/mp4; codecs=\"avc1\"";
    }

    if (!mime && video.videoWidth <= 0) return;

    window.postMessage({
      __gpuCodecOsd: true,
      host: location.hostname || "",
      title: document.title || "",
      mime: mime || "",
      width: video.videoWidth || 0,
      height: video.videoHeight || 0,
      fps: measuredFps,
      paused: !!video.paused,
      hdr: false
    }, "*");
  }, 1000);
})();
