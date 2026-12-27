(() => {
  const GEN_IMG_SELECTOR = [
    "generated-image img",
    "single-image.generated-image img",
    ".generated-images img",
    "model-response img",
    "response-container img",
  ].join(", ");

  const GEN_VIDEO_SELECTOR = [
    "generated-video video",
    "model-response video",
    "response-container video",
    "video",
  ].join(", ");

  const EXCLUDE_ANCESTOR_SELECTOR =
    'user-query, .user-query, [class*="user-query"], uploader-file-preview, file-preview, .file-preview';

  function formatTimestamp() {
    const d = new Date();
    const pad = (n) => String(n).padStart(2, "0");
    return `${d.getFullYear()}${pad(d.getMonth() + 1)}${pad(d.getDate())}_${pad(
      d.getHours()
    )}${pad(d.getMinutes())}${pad(d.getSeconds())}`;
  }

  function isGifSrc(src) {
    if (!src) return false;
    return (
      src.startsWith("data:image/gif") ||
      /\.gif(?:$|[?#])/i.test(src) ||
      /[?&](?:format|fm|type)=gif(?:$|&)/i.test(src)
    );
  }

  function getVideoSrc(video) {
    if (!video) return "";
    if (video.currentSrc) return video.currentSrc;
    if (video.src) return video.src;
    const source = video.querySelector("source[src]");
    return source ? source.src : "";
  }

  function guessVideoExt(src, mimeType) {
    const mime = (mimeType || "").toLowerCase();
    if (mime.includes("webm") || /\.webm(?:$|[?#])/i.test(src)) return "webm";
    if (mime.includes("quicktime") || /\.mov(?:$|[?#])/i.test(src)) return "mov";
    return "mp4";
  }

  function detectMimeFromHeader(bytes, fallbackMime = "") {
    if (bytes.length >= 4) {
      // GIF87a / GIF89a
      if (
        bytes[0] === 0x47 &&
        bytes[1] === 0x49 &&
        bytes[2] === 0x46 &&
        bytes[3] === 0x38
      ) {
        return "image/gif";
      }
      // PNG
      if (
        bytes[0] === 0x89 &&
        bytes[1] === 0x50 &&
        bytes[2] === 0x4e &&
        bytes[3] === 0x47
      ) {
        return "image/png";
      }
      // JPEG
      if (bytes[0] === 0xff && bytes[1] === 0xd8 && bytes[2] === 0xff) {
        return "image/jpeg";
      }
      // WebP (RIFF....WEBP)
      if (
        bytes.length >= 12 &&
        bytes[0] === 0x52 &&
        bytes[1] === 0x49 &&
        bytes[2] === 0x46 &&
        bytes[3] === 0x46 &&
        bytes[8] === 0x57 &&
        bytes[9] === 0x45 &&
        bytes[10] === 0x42 &&
        bytes[11] === 0x50
      ) {
        return "image/webp";
      }
    }
    return fallbackMime || "";
  }

  function mimeToExt(mime) {
    const m = (mime || "").toLowerCase();
    if (m.includes("gif")) return "gif";
    if (m.includes("webp")) return "webp";
    if (m.includes("jpeg") || m.includes("jpg")) return "jpg";
    return "png";
  }

  function requestHookedBlob(blobUrl) {
    return new Promise((resolve) => {
      const id = `${Date.now()}_${Math.random().toString(36).slice(2)}`;
      const timer = setTimeout(() => {
        window.removeEventListener("message", onMsg);
        resolve(null);
      }, 600);

      function onMsg(event) {
        if (event.source !== window) return;
        const data = event.data;
        if (!data || data.__geminiFastDl !== "BLOB_RESULT" || data.id !== id) {
          return;
        }
        clearTimeout(timer);
        window.removeEventListener("message", onMsg);
        resolve(data.blob instanceof Blob ? data.blob : null);
      }

      window.addEventListener("message", onMsg);
      window.postMessage({ __geminiFastDl: "GET_BLOB", id, url: blobUrl }, "*");
    });
  }

  function triggerBlobDownload(blob, filename) {
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 2000);
  }

  function sendBackgroundDownload(url, filename) {
    return new Promise((resolve) => {
      if (!url || !chrome?.runtime?.sendMessage) {
        resolve(false);
        return;
      }
      chrome.runtime.sendMessage(
        { type: "FALLBACK_DOWNLOAD", url, filename },
        (resp) => resolve(Boolean(resp?.ok))
      );
    });
  }

  function setBtnTempState(btn, label, oldText, delayMs = 1200) {
    if (!btn) return;
    btn.textContent = label;
    setTimeout(() => {
      btn.textContent = oldText;
      btn.disabled = false;
    }, delayMs);
  }

  function blobToDataUrl(blob) {
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onloadend = () => resolve(String(reader.result || ""));
      reader.onerror = () => reject(new Error("FileReader 读取失败"));
      reader.readAsDataURL(blob);
    });
  }

  function dataUrlToBlob(dataUrl, fallbackMime = "image/png") {
    const [header, b64] = dataUrl.split(",", 2);
    const mimeMatch = header.match(/data:([^;]+);/i);
    const mime = mimeMatch ? mimeMatch[1] : fallbackMime;
    const bin = atob(b64);
    const bytes = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
    return new Blob([bytes], { type: mime });
  }

  async function inspectBlobMime(blob) {
    const head = new Uint8Array(await blob.slice(0, 16).arrayBuffer());
    const realMime = detectMimeFromHeader(head, blob.type);
    if (realMime && realMime !== blob.type) {
      return { blob: new Blob([blob], { type: realMime }), mime: realMime };
    }
    return { blob, mime: realMime || blob.type || "" };
  }

  async function getOriginalMediaBlob(src) {
    if (!src) return null;

    if (src.startsWith("data:")) {
      return inspectBlobMime(dataUrlToBlob(src));
    }

    if (src.startsWith("blob:")) {
      const hooked = await requestHookedBlob(src);
      if (hooked) return inspectBlobMime(hooked);
      try {
        const resp = await fetch(src);
        if (resp.ok) return inspectBlobMime(await resp.blob());
      } catch (_) {}
      return null;
    }

    try {
      const resp = await fetch(src);
      if (resp.ok) return inspectBlobMime(await resp.blob());
    } catch (_) {}

    if (chrome?.runtime?.sendMessage) {
      const bgResp = await new Promise((resolve) => {
        chrome.runtime.sendMessage(
          { type: "FETCH_AS_DATA_URL", url: src },
          (resp) => resolve(resp)
        );
      });
      if (bgResp?.ok && bgResp.dataUrl) {
        return inspectBlobMime(
          dataUrlToBlob(bgResp.dataUrl, bgResp.mimeType || "image/png")
        );
      }
    }
    return null;
  }

  function elementToPngBlob(el, width, height) {
    return new Promise((resolve, reject) => {
      try {
        const canvas = document.createElement("canvas");
        canvas.width = width;
        canvas.height = height;
        const ctx = canvas.getContext("2d");
        ctx.drawImage(el, 0, 0, width, height);
        canvas.toBlob((blob) => {
          if (blob) resolve(blob);
          else reject(new Error("canvas.toBlob 返回空"));
        }, "image/png");
      } catch (err) {
        reject(err);
      }
    });
  }

  async function downloadImageOrGif(img, btn) {
    const src = img.currentSrc || img.src || "";
    const gifHint = isGifSrc(src);
    if (
      !img.complete ||
      (!gifHint && img.naturalWidth < 120 && img.naturalHeight < 120)
    ) {
      return;
    }

    const oldText = btn ? btn.textContent : "⚡秒下";
    if (btn) {
      btn.textContent = "导出中...";
      btn.disabled = true;
    }

    const baseName = `gemini_${formatTimestamp()}_${img.naturalWidth}x${img.naturalHeight}`;

    // 1. 优先读取原始二进制并按文件头识别真实格式（GIF / WebP 动图不会被 Canvas 压成静态图）
    const orig = await getOriginalMediaBlob(src);
    if (orig && (orig.mime === "image/gif" || orig.mime === "image/webp")) {
      const ext = mimeToExt(orig.mime);
      triggerBlobDownload(orig.blob, `${baseName}.${ext}`);
      setBtnTempState(btn, ext === "gif" ? "已下GIF" : "已下载", oldText);
      return;
    }

    // 2. 若 URL 明确是 GIF 但拉取失败，走后台下载
    if (gifHint) {
      const ok = await sendBackgroundDownload(src, `${baseName}.gif`);
      setBtnTempState(btn, ok ? "已下GIF" : "下载失败", oldText);
      return;
    }

    // 3. 普通静态图：若有原始 PNG/JPG 直接落盘，否则走 Canvas 导出 PNG
    if (orig && (orig.mime === "image/png" || orig.mime === "image/jpeg")) {
      const ext = mimeToExt(orig.mime);
      triggerBlobDownload(orig.blob, `${baseName}.${ext}`);
      setBtnTempState(btn, "已下载", oldText);
      return;
    }

    const filename = `${baseName}.png`;
    try {
      const blob = await elementToPngBlob(
        img,
        img.naturalWidth,
        img.naturalHeight
      );
      triggerBlobDownload(blob, filename);
      setBtnTempState(btn, "已下载", oldText);
    } catch (err) {
      console.warn("[Gemini秒下] Canvas 导出失败，走后台下载兜底:", err);
      const ok = await sendBackgroundDownload(src, filename);
      setBtnTempState(btn, ok ? "已下载" : "下载失败", oldText);
    }
  }

  async function downloadVideo(video, btn) {
    const src = getVideoSrc(video);
    const oldText = btn ? btn.textContent : "⚡下视频";
    if (!src) {
      setBtnTempState(btn, "无视频源", oldText);
      return;
    }

    if (btn) {
      btn.textContent = "下载中...";
      btn.disabled = true;
    }

    const dims =
      video.videoWidth && video.videoHeight
        ? `_${video.videoWidth}x${video.videoHeight}`
        : "";
    const baseName = `gemini_video_${formatTimestamp()}${dims}`;

    if (src.startsWith("blob:") || src.startsWith("data:")) {
      const hooked = src.startsWith("blob:") ? await requestHookedBlob(src) : null;
      if (hooked) {
        const ext = guessVideoExt(src, hooked.type);
        triggerBlobDownload(hooked, `${baseName}.${ext}`);
        setBtnTempState(btn, "已下载", oldText);
        return;
      }
      try {
        const resp = await fetch(src);
        if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
        const blob = await resp.blob();
        const ext = guessVideoExt(src, blob.type);
        triggerBlobDownload(blob, `${baseName}.${ext}`);
        setBtnTempState(btn, "已下载", oldText);
        return;
      } catch (err) {
        console.warn("[Gemini秒下] Blob 视频读取失败，尝试后台下载:", err);
      }
    }

    const ext = guessVideoExt(src, "");
    const ok = await sendBackgroundDownload(src, `${baseName}.${ext}`);
    setBtnTempState(btn, ok ? "已下载" : "下载失败", oldText);
  }

  async function copyImageToClipboard(img, btn) {
    const src = img.currentSrc || img.src || "";
    const gifHint = isGifSrc(src);
    if (
      !img.complete ||
      (!gifHint && img.naturalWidth < 120 && img.naturalHeight < 120)
    ) {
      return;
    }

    const oldText = btn ? btn.textContent : "📋复制";
    if (btn) {
      btn.textContent = "复制中...";
      btn.disabled = true;
    }

    // 1. 按真实文件头检测是否为 GIF 动图（不依赖 URL 后缀）
    const orig = await getOriginalMediaBlob(src);
    if (orig && orig.mime === "image/gif") {
      try {
        const dataUrl = await blobToDataUrl(orig.blob);
        const itemPayload = {};
        const supports =
          typeof ClipboardItem !== "undefined" &&
          typeof ClipboardItem.supports === "function"
            ? (t) => ClipboardItem.supports(t)
            : () => false;

        if (supports("image/gif")) {
          itemPayload["image/gif"] = orig.blob;
        }
        if (supports("web image/gif")) {
          itemPayload["web image/gif"] = orig.blob;
        }

        const htmlImgSrc =
          dataUrl.length <= 10 * 1024 * 1024 ? dataUrl : src;
        itemPayload["text/html"] = new Blob(
          [`<img src="${htmlImgSrc}" alt="gif">`],
          { type: "text/html" }
        );

        try {
          itemPayload["image/png"] = await elementToPngBlob(
            img,
            img.naturalWidth,
            img.naturalHeight
          );
        } catch (_) {}

        await navigator.clipboard.write([new ClipboardItem(itemPayload)]);
        setBtnTempState(btn, "已复制GIF", oldText);
        return;
      } catch (err) {
        console.warn("[Gemini秒下] 复制 GIF 失败，尝试降级:", err);
      }
    }

    // 2. 普通静态图复制（无损 PNG）
    try {
      const pngBlob = await elementToPngBlob(
        img,
        img.naturalWidth,
        img.naturalHeight
      );
      await navigator.clipboard.write([
        new ClipboardItem({ "image/png": pngBlob }),
      ]);
      setBtnTempState(btn, "已复制", oldText);
    } catch (err) {
      console.warn("[Gemini秒下] 复制图片失败，尝试复制链接:", err);
      try {
        if (src && !src.startsWith("blob:")) {
          await navigator.clipboard.writeText(src);
          setBtnTempState(btn, "已复制链接", oldText);
          return;
        }
      } catch (_) {}
      setBtnTempState(btn, "复制失败", oldText);
    }
  }

  async function copyVideoFrameOrLink(video, btn) {
    const oldText = btn ? btn.textContent : "📋复制";
    if (btn) {
      btn.textContent = "复制中...";
      btn.disabled = true;
    }

    const src = getVideoSrc(video);
    try {
      if (video.videoWidth > 0 && video.videoHeight > 0) {
        const pngBlob = await elementToPngBlob(
          video,
          video.videoWidth,
          video.videoHeight
        );
        await navigator.clipboard.write([
          new ClipboardItem({ "image/png": pngBlob }),
        ]);
        setBtnTempState(btn, "已复制画面", oldText);
        return;
      }
    } catch (err) {
      console.warn("[Gemini秒下] 复制视频当前帧失败，降级复制链接:", err);
    }

    try {
      if (src) {
        await navigator.clipboard.writeText(src);
        setBtnTempState(btn, "已复制链接", oldText);
        return;
      }
    } catch (_) {}
    setBtnTempState(btn, "复制失败", oldText);
  }

  async function saveImageToStash(img, btn) {
    const stash = window.__geminiFastDlStash;
    if (!stash || typeof stash.addImageBlob !== "function") return;

    const src = img.currentSrc || img.src || "";
    const gifHint = isGifSrc(src);
    if (
      !img.complete ||
      (!gifHint && img.naturalWidth < 120 && img.naturalHeight < 120)
    ) {
      return;
    }

    const oldText = btn ? btn.textContent : "📥存入";
    if (btn) {
      btn.textContent = "存入中...";
      btn.disabled = true;
    }

    try {
      let blob = null;
      const orig = await getOriginalMediaBlob(src);
      if (orig?.blob) {
        blob = orig.blob;
      } else {
        blob = await elementToPngBlob(
          img,
          img.naturalWidth,
          img.naturalHeight
        );
      }
      const name = `gemini_${formatTimestamp()}_${img.naturalWidth}x${img.naturalHeight}`;
      await stash.addImageBlob(blob, name);
      setBtnTempState(btn, "已存入", oldText);
    } catch (err) {
      console.warn("[Gemini秒下] 存入素材箱失败:", err);
      setBtnTempState(btn, "存入失败", oldText);
    }
  }

  async function saveVideoToStash(video, btn) {
    const stash = window.__geminiFastDlStash;
    if (!stash || typeof stash.addVideoBlob !== "function") return;

    const src = getVideoSrc(video);
    const oldText = btn ? btn.textContent : "📥存入";
    if (!src) {
      setBtnTempState(btn, "无视频源", oldText);
      return;
    }

    if (btn) {
      btn.textContent = "存入中...";
      btn.disabled = true;
    }

    try {
      let blob = null;
      if (src.startsWith("blob:")) {
        blob = await requestHookedBlob(src);
        if (!blob) {
          try {
            const resp = await fetch(src);
            if (resp.ok) blob = await resp.blob();
          } catch (_) {}
        }
      } else if (src.startsWith("data:")) {
        blob = dataUrlToBlob(src, "video/mp4");
      } else {
        for (const cred of ["include", "omit"]) {
          try {
            const resp = await fetch(src, { credentials: cred });
            if (resp.ok) {
              blob = await resp.blob();
              break;
            }
          } catch (_) {}
        }

        if (!blob && chrome?.runtime?.sendMessage) {
          const bgResp = await new Promise((resolve) => {
            chrome.runtime.sendMessage(
              { type: "FETCH_AS_DATA_URL", url: src, fallbackMime: "video/mp4" },
              (resp) => {
                if (chrome.runtime.lastError) {
                  resolve({ ok: false, error: chrome.runtime.lastError.message });
                  return;
                }
                resolve(resp);
              }
            );
          });
          if (bgResp?.ok && bgResp.dataUrl) {
            blob = dataUrlToBlob(bgResp.dataUrl, bgResp.mimeType || "video/mp4");
          } else {
            console.warn("[Gemini秒下] 后台拉取视频失败:", bgResp?.error, src);
          }
        }
      }

      if (!blob || blob.size === 0) {
        setBtnTempState(btn, "读取失败", oldText);
        return;
      }

      const ext = guessVideoExt(src, blob.type);
      const videoMime =
        blob.type && blob.type.startsWith("video/")
          ? blob.type
          : ext === "webm"
            ? "video/webm"
            : ext === "mov"
              ? "video/quicktime"
              : "video/mp4";
      const normalizedBlob =
        blob.type === videoMime ? blob : new Blob([blob], { type: videoMime });

      const dims =
        video.videoWidth && video.videoHeight
          ? `_${video.videoWidth}x${video.videoHeight}`
          : "";
      const name = `gemini_video_${formatTimestamp()}${dims}`;

      await stash.addVideoBlob(normalizedBlob, name);
      setBtnTempState(btn, "已存入", oldText);
    } catch (err) {
      console.warn("[Gemini秒下] 存入视频失败:", err);
      setBtnTempState(btn, "存入失败", oldText);
    }
  }

  function createActionButton(text, title, onClick) {
    const btn = document.createElement("button");
    btn.type = "button";
    btn.textContent = text;
    btn.title = title;
    Object.assign(btn.style, {
      padding: "5px 10px",
      borderRadius: "8px",
      border: "1px solid rgba(255, 255, 255, 0.22)",
      background: "rgba(20, 20, 24, 0.82)",
      color: "#fff",
      fontSize: "12px",
      fontWeight: "600",
      cursor: "pointer",
      backdropFilter: "blur(4px)",
      lineHeight: "1.2",
      whiteSpace: "nowrap",
    });
    btn.addEventListener("click", (e) => {
      e.preventDefault();
      e.stopPropagation();
      onClick(btn);
    });
    return btn;
  }

  function createToolbar(container) {
    if (getComputedStyle(container).position === "static") {
      container.style.position = "relative";
    }
    const bar = document.createElement("div");
    bar.dataset.geminiFastDlBar = "1";
    Object.assign(bar.style, {
      position: "absolute",
      top: "10px",
      left: "10px",
      zIndex: "9999",
      display: "flex",
      gap: "6px",
      alignItems: "center",
    });
    container.appendChild(bar);
    return bar;
  }

  function attachImageToolbar(img) {
    if (img.dataset.fastDlAttached) return;
    if (img.closest(EXCLUDE_ANCESTOR_SELECTOR)) return;
    if (!img.complete) return;
    const src = img.currentSrc || img.src || "";
    const isGif = isGifSrc(src);
    if (!isGif && (img.naturalWidth < 200 || img.naturalHeight < 200)) return;
    if (isGif && img.naturalWidth < 80 && img.naturalHeight < 80) return;

    const container =
      img.closest("single-image, generated-image, .image-container") ||
      img.parentElement;
    if (!container) return;

    img.dataset.fastDlAttached = "1";
    const bar = createToolbar(container);

    const dlBtn = createActionButton(
      isGif ? "⚡下GIF" : "⚡秒下",
      "自动按真实文件格式导出原图/GIF动图（快捷键 Alt+S）",
      (btn) => downloadImageOrGif(img, btn)
    );
    const copyBtn = createActionButton(
      isGif ? "📋复制GIF" : "📋复制",
      "复制图片/GIF到剪贴板（快捷键 Alt+C）",
      (btn) => copyImageToClipboard(img, btn)
    );
    const stashBtn = createActionButton(
      "📥存入",
      "存入右侧常用素材箱（超出上限按先进先出淘汰）",
      (btn) => saveImageToStash(img, btn)
    );

    bar.appendChild(dlBtn);
    bar.appendChild(copyBtn);
    bar.appendChild(stashBtn);
  }

  function attachVideoToolbar(video) {
    if (video.dataset.fastDlAttached) return;
    if (video.closest(EXCLUDE_ANCESTOR_SELECTOR)) return;
    const src = getVideoSrc(video);
    if (!src) return;

    const container =
      video.closest("generated-video, .video-container") || video.parentElement;
    if (!container) return;

    video.dataset.fastDlAttached = "1";
    const bar = createToolbar(container);

    const dlBtn = createActionButton(
      "⚡下视频",
      "快速下载当前视频（MP4/WebM）",
      (btn) => downloadVideo(video, btn)
    );
    const copyBtn = createActionButton(
      "📋复制",
      "复制当前视频画面到剪贴板（失败时复制链接）",
      (btn) => copyVideoFrameOrLink(video, btn)
    );
    const stashBtn = createActionButton(
      "📥存入",
      "存入右侧常用素材箱（超出上限按先进先出淘汰）",
      (btn) => saveVideoToStash(video, btn)
    );

    bar.appendChild(dlBtn);
    bar.appendChild(copyBtn);
    bar.appendChild(stashBtn);
  }

  function scan() {
    document.querySelectorAll(GEN_IMG_SELECTOR).forEach((img) => {
      if (img.complete) {
        attachImageToolbar(img);
      } else if (!img.dataset.fastDlListening) {
        img.dataset.fastDlListening = "1";
        img.addEventListener("load", () => attachImageToolbar(img), {
          once: true,
        });
      }
    });

    document.querySelectorAll(GEN_VIDEO_SELECTOR).forEach((video) => {
      if (getVideoSrc(video)) {
        attachVideoToolbar(video);
      } else if (!video.dataset.fastDlListening) {
        video.dataset.fastDlListening = "1";
        video.addEventListener("loadeddata", () => attachVideoToolbar(video), {
          once: true,
        });
      }
    });
  }

  // 快捷键：Alt+S 秒下最新媒体；Alt+C 复制最新图片/GIF
  window.addEventListener("keydown", (e) => {
    if (!e.altKey) return;
    const key = e.key.toLowerCase();

    if (key === "s") {
      const medias = Array.from(
        document.querySelectorAll(`${GEN_IMG_SELECTOR}, ${GEN_VIDEO_SELECTOR}`)
      ).filter((el) => {
        if (el.closest(EXCLUDE_ANCESTOR_SELECTOR)) return false;
        if (el.tagName === "VIDEO") return Boolean(getVideoSrc(el));
        return (
          el.complete &&
          (isGifSrc(el.currentSrc || el.src) ||
            (el.naturalWidth >= 200 && el.naturalHeight >= 200))
        );
      });
      const latest = medias[medias.length - 1];
      if (!latest) return;
      e.preventDefault();
      if (latest.tagName === "VIDEO") {
        downloadVideo(latest, null);
      } else {
        downloadImageOrGif(latest, null);
      }
    } else if (key === "c") {
      const imgs = Array.from(document.querySelectorAll(GEN_IMG_SELECTOR)).filter(
        (i) =>
          !i.closest(EXCLUDE_ANCESTOR_SELECTOR) &&
          i.complete &&
          (isGifSrc(i.currentSrc || i.src) ||
            (i.naturalWidth >= 200 && i.naturalHeight >= 200))
      );
      const latest = imgs[imgs.length - 1];
      if (latest) {
        e.preventDefault();
        copyImageToClipboard(latest, null);
      }
    }
  });

  const observer = new MutationObserver(scan);
  observer.observe(document.body, { childList: true, subtree: true });
  scan();
})();
