(() => {
  const MAX_CACHE = 40;
  const blobCache = new Map();
  const origCreateObjectURL = URL.createObjectURL.bind(URL);

  URL.createObjectURL = function (obj) {
    const url = origCreateObjectURL(obj);
    try {
      if (obj instanceof Blob && obj.size > 0) {
        if (blobCache.size >= MAX_CACHE) {
          const oldestKey = blobCache.keys().next().value;
          blobCache.delete(oldestKey);
        }
        blobCache.set(url, obj);
      }
    } catch (_) {}
    return url;
  };

  window.addEventListener("message", (event) => {
    if (event.source !== window) return;
    const data = event.data;
    if (!data || data.__geminiFastDl !== "GET_BLOB") return;
    const blob = blobCache.get(data.url) || null;
    window.postMessage(
      {
        __geminiFastDl: "BLOB_RESULT",
        id: data.id,
        blob,
      },
      "*"
    );
  });
})();
