chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg?.type === "FALLBACK_DOWNLOAD" && msg.url) {
    chrome.downloads.download(
      {
        url: msg.url,
        filename: msg.filename || undefined,
        saveAs: false,
      },
      (downloadId) => {
        if (chrome.runtime.lastError) {
          sendResponse({ ok: false, error: chrome.runtime.lastError.message });
        } else {
          sendResponse({ ok: true, downloadId });
        }
      }
    );
    return true;
  }

  if (msg?.type === "FETCH_AS_DATA_URL" && msg.url) {
    (async () => {
      let resp = null;
      let lastErr = null;
      for (const cred of ["include", "omit"]) {
        try {
          const r = await fetch(msg.url, { credentials: cred });
          if (r.ok) {
            resp = r;
            break;
          }
          lastErr = new Error(`HTTP ${r.status}`);
        } catch (err) {
          lastErr = err;
        }
      }
      if (!resp) {
        throw lastErr || new Error("fetch 失败");
      }

      const blob = await resp.blob();
      const buf = await blob.arrayBuffer();
      const bytes = new Uint8Array(buf);
      const chunks = [];
      const chunkSize = 0x8000;
      for (let i = 0; i < bytes.length; i += chunkSize) {
        chunks.push(String.fromCharCode(...bytes.subarray(i, i + chunkSize)));
      }
      const mimeType =
        blob.type || msg.fallbackMime || "application/octet-stream";
      sendResponse({
        ok: true,
        mimeType,
        dataUrl: `data:${mimeType};base64,${btoa(chunks.join(""))}`,
      });
    })().catch((err) => {
      sendResponse({ ok: false, error: String(err) });
    });
    return true;
  }
});
