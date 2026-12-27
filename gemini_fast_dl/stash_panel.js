(() => {
  if (window.__geminiFastDlStash) return;

  const META_KEY = "gemini_stash_meta_v1";
  const IMG_KEY_PREFIX = "gemini_stash_img_";
  const VID_KEY_PREFIX = "gemini_stash_vid_";
  const COPIED_VIDEO_MARKER_PREFIX = "gemini-stash-video:";
  const COPIED_LOCAL_FILE_MARKER_PREFIX = "gemini-stash-localfile:";
  const VIDEO_DB_NAME = "gemini_fast_dl_stash_db";
  const VIDEO_STORE_NAME = "videos";
  const HANDLE_STORE_NAME = "handles";
  const CONTENT_DIR_HANDLE_KEY = "content_dir";
  const DEFAULT_MAX_IMAGES = 30;
  const DEFAULT_MAX_VIDEOS = 30;
  const MIN_MAX_ITEMS = 1;
  const MAX_MAX_ITEMS = 9999;

  const DEFAULT_META = {
    maxImages: DEFAULT_MAX_IMAGES,
    imageIds: [], // FIFO 队列：最旧在前，最新在后
    maxVideos: DEFAULT_MAX_VIDEOS,
    videoIds: [], // FIFO 队列：最旧在前，最新在后
    texts: [], // 不限制数量：[{ id, title, content, createdAt, updatedAt }]
    collapsed: false,
    activeTab: "images",
  };

  let state = {
    meta: { ...DEFAULT_META },
    imagesMap: new Map(), // id -> imageRecord
    videosMap: new Map(), // id -> videoMetaRecord (blob 存在 IndexedDB)
    textSearch: "",
    editingTextId: null,
    draftTitle: "",
    draftContent: "",
    previewImageId: null,
    previewVideoId: null,
    localDir: {
      handle: null,
      permission: "none", // "none" | "prompt" | "granted"
      files: [], // [{ name, size, lastModified, type, kind, ext, thumbUrl }]
      search: "",
      lastSig: "",
      previewFileName: null,
    },
  };

  const localThumbUrlCache = new Map(); // sig -> objectUrl

  let activeVideoPreviewUrl = null;
  function revokeVideoPreviewUrl() {
    if (activeVideoPreviewUrl) {
      URL.revokeObjectURL(activeVideoPreviewUrl);
      activeVideoPreviewUrl = null;
    }
  }

  let writeChain = Promise.resolve();

  function enqueueWrite(task) {
    const run = writeChain.then(task, task);
    writeChain = run.catch(() => {});
    return run;
  }

  function genId(prefix = "item") {
    return `${prefix}_${Date.now()}_${Math.random().toString(36).slice(2, 8)}`;
  }

  function clampMaxCount(val, fallback = DEFAULT_MAX_IMAGES) {
    const n = parseInt(val, 10);
    if (!Number.isFinite(n)) return fallback;
    return Math.max(MIN_MAX_ITEMS, Math.min(MAX_MAX_ITEMS, n));
  }

  // ============== IndexedDB 视频 Blob 存储 ==============

  let videoDbPromise = null;
  function openVideoDb() {
    if (videoDbPromise) return videoDbPromise;
    videoDbPromise = new Promise((resolve, reject) => {
      const req = indexedDB.open(VIDEO_DB_NAME, 2);
      req.onupgradeneeded = () => {
        const db = req.result;
        if (!db.objectStoreNames.contains(VIDEO_STORE_NAME)) {
          db.createObjectStore(VIDEO_STORE_NAME);
        }
        if (!db.objectStoreNames.contains(HANDLE_STORE_NAME)) {
          db.createObjectStore(HANDLE_STORE_NAME);
        }
      };
      req.onsuccess = () => resolve(req.result);
      req.onerror = () => {
        videoDbPromise = null;
        reject(req.error || new Error("打开数据库失败"));
      };
    });
    return videoDbPromise;
  }

  async function idbPutHandle(key, handle) {
    const db = await openVideoDb();
    return new Promise((resolve, reject) => {
      const tx = db.transaction(HANDLE_STORE_NAME, "readwrite");
      tx.objectStore(HANDLE_STORE_NAME).put(handle, key);
      tx.oncomplete = () => resolve();
      tx.onerror = () => reject(tx.error || new Error("保存文件夹句柄失败"));
    });
  }

  async function idbGetHandle(key) {
    const db = await openVideoDb();
    return new Promise((resolve) => {
      try {
        const tx = db.transaction(HANDLE_STORE_NAME, "readonly");
        const req = tx.objectStore(HANDLE_STORE_NAME).get(key);
        req.onsuccess = () => resolve(req.result || null);
        req.onerror = () => resolve(null);
      } catch (_) {
        resolve(null);
      }
    });
  }

  async function idbDeleteHandle(key) {
    try {
      const db = await openVideoDb();
      await new Promise((resolve) => {
        const tx = db.transaction(HANDLE_STORE_NAME, "readwrite");
        tx.objectStore(HANDLE_STORE_NAME).delete(key);
        tx.oncomplete = () => resolve();
        tx.onerror = () => resolve();
      });
    } catch (_) {}
  }

  async function idbPutVideo(id, blob) {
    const db = await openVideoDb();
    return new Promise((resolve, reject) => {
      const tx = db.transaction(VIDEO_STORE_NAME, "readwrite");
      tx.objectStore(VIDEO_STORE_NAME).put(blob, id);
      tx.oncomplete = () => resolve();
      tx.onerror = () => reject(tx.error || new Error("写入视频失败"));
    });
  }

  async function idbGetVideo(id) {
    const db = await openVideoDb();
    return new Promise((resolve, reject) => {
      const tx = db.transaction(VIDEO_STORE_NAME, "readonly");
      const req = tx.objectStore(VIDEO_STORE_NAME).get(id);
      req.onsuccess = () => resolve(req.result instanceof Blob ? req.result : null);
      req.onerror = () => reject(req.error || new Error("读取视频失败"));
    });
  }

  async function idbDeleteVideos(ids) {
    if (!ids || ids.length === 0) return;
    try {
      const db = await openVideoDb();
      await new Promise((resolve) => {
        const tx = db.transaction(VIDEO_STORE_NAME, "readwrite");
        const store = tx.objectStore(VIDEO_STORE_NAME);
        for (const id of ids) store.delete(id);
        tx.oncomplete = () => resolve();
        tx.onerror = () => resolve();
      });
    } catch (err) {
      console.warn("[素材箱] 删除 IndexedDB 视频失败:", err);
    }
  }

  function storageGet(keys) {
    return new Promise((resolve) => {
      if (!chrome?.storage?.local) {
        resolve({});
        return;
      }
      chrome.storage.local.get(keys, (res) => {
        if (chrome.runtime.lastError) {
          console.warn("[素材箱] 读取存储失败:", chrome.runtime.lastError.message);
          resolve({});
          return;
        }
        resolve(res || {});
      });
    });
  }

  function storageSet(items) {
    return new Promise((resolve, reject) => {
      if (!chrome?.storage?.local) {
        resolve();
        return;
      }
      chrome.storage.local.set(items, () => {
        if (chrome.runtime.lastError) {
          reject(new Error(chrome.runtime.lastError.message));
          return;
        }
        resolve();
      });
    });
  }

  function storageRemove(keys) {
    return new Promise((resolve) => {
      if (!chrome?.storage?.local || !keys || (Array.isArray(keys) && keys.length === 0)) {
        resolve();
        return;
      }
      chrome.storage.local.remove(keys, () => {
        if (chrome.runtime.lastError) {
          console.warn("[素材箱] 删除存储失败:", chrome.runtime.lastError.message);
        }
        resolve();
      });
    });
  }

  function normalizeMeta(raw) {
    const merged = { ...DEFAULT_META, ...(raw && typeof raw === "object" ? raw : {}) };
    merged.maxImages = clampMaxCount(merged.maxImages, DEFAULT_MAX_IMAGES);
    merged.imageIds = Array.isArray(merged.imageIds)
      ? merged.imageIds.filter((x) => typeof x === "string")
      : [];
    merged.maxVideos = clampMaxCount(merged.maxVideos, DEFAULT_MAX_VIDEOS);
    merged.videoIds = Array.isArray(merged.videoIds)
      ? merged.videoIds.filter((x) => typeof x === "string")
      : [];
    merged.texts = Array.isArray(merged.texts)
      ? merged.texts.filter((x) => x && typeof x.id === "string" && typeof x.content === "string")
      : [];
    merged.collapsed = Boolean(merged.collapsed);
    merged.activeTab =
      merged.activeTab === "texts" ||
      merged.activeTab === "videos" ||
      merged.activeTab === "local"
        ? merged.activeTab
        : "images";
    return merged;
  }

  async function loadAllFromStorage() {
    const metaRes = await storageGet([META_KEY]);
    const meta = normalizeMeta(metaRes[META_KEY]);

    const imgKeys = meta.imageIds.map((id) => `${IMG_KEY_PREFIX}${id}`);
    const vidKeys = meta.videoIds.map((id) => `${VID_KEY_PREFIX}${id}`);
    const allKeys = [...imgKeys, ...vidKeys];
    const itemRes = allKeys.length > 0 ? await storageGet(allKeys) : {};

    const nextImgMap = new Map();
    const validImgIds = [];
    for (const id of meta.imageIds) {
      const rec = itemRes[`${IMG_KEY_PREFIX}${id}`];
      if (rec && rec.dataUrl) {
        nextImgMap.set(id, rec);
        validImgIds.push(id);
      }
    }
    meta.imageIds = validImgIds;

    const nextVidMap = new Map();
    const validVidIds = [];
    for (const id of meta.videoIds) {
      const rec = itemRes[`${VID_KEY_PREFIX}${id}`];
      if (rec && rec.id) {
        nextVidMap.set(id, rec);
        validVidIds.push(id);
      }
    }
    meta.videoIds = validVidIds;

    state.meta = meta;
    state.imagesMap = nextImgMap;
    state.videosMap = nextVidMap;
  }

  function blobToDataUrl(blob) {
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onloadend = () => resolve(String(reader.result || ""));
      reader.onerror = () => reject(new Error("读取图片失败"));
      reader.readAsDataURL(blob);
    });
  }

  function dataUrlToBlob(dataUrl, fallbackMime = "image/png") {
    const [header, b64] = String(dataUrl || "").split(",", 2);
    const mimeMatch = header.match(/data:([^;]+);/i);
    const mime = mimeMatch ? mimeMatch[1] : fallbackMime;
    const bin = atob(b64 || "");
    const bytes = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
    return new Blob([bytes], { type: mime });
  }

  function loadImageElement(src) {
    return new Promise((resolve, reject) => {
      const img = new Image();
      img.onload = () => resolve(img);
      img.onerror = () => reject(new Error("图片解码失败"));
      img.src = src;
    });
  }

  async function dataUrlToPngBlob(dataUrl) {
    const img = await loadImageElement(dataUrl);
    const canvas = document.createElement("canvas");
    canvas.width = img.naturalWidth || img.width || 1;
    canvas.height = img.naturalHeight || img.height || 1;
    const ctx = canvas.getContext("2d");
    ctx.drawImage(img, 0, 0);
    return new Promise((resolve, reject) => {
      canvas.toBlob((blob) => {
        if (blob) resolve(blob);
        else reject(new Error("PNG 转换失败"));
      }, "image/png");
    });
  }

  function formatTime(ts) {
    if (!ts) return "";
    const d = new Date(ts);
    const pad = (n) => String(n).padStart(2, "0");
    return `${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
  }

  function mimeToExt(mime) {
    const m = (mime || "").toLowerCase();
    if (m.includes("gif")) return "gif";
    if (m.includes("webp")) return "webp";
    if (m.includes("jpeg") || m.includes("jpg")) return "jpg";
    return "png";
  }

  function videoMimeToExt(mime) {
    const m = (mime || "").toLowerCase();
    if (m.includes("webm")) return "webm";
    if (m.includes("quicktime")) return "mov";
    if (m.includes("ogg")) return "ogv";
    return "mp4";
  }

  function formatDuration(sec) {
    if (!Number.isFinite(sec) || sec <= 0) return "";
    const s = Math.round(sec);
    const m = Math.floor(s / 60);
    const r = s % 60;
    return `${m}:${String(r).padStart(2, "0")}`;
  }

  function formatSize(bytes) {
    if (!Number.isFinite(bytes) || bytes <= 0) return "";
    if (bytes < 1024 * 1024) return `${Math.max(1, Math.round(bytes / 1024))}KB`;
    return `${(bytes / (1024 * 1024)).toFixed(1)}MB`;
  }

  function extractVideoMetaAndThumb(blob) {
    return new Promise((resolve) => {
      const url = URL.createObjectURL(blob);
      const video = document.createElement("video");
      video.muted = true;
      video.playsInline = true;
      video.preload = "metadata";

      let settled = false;
      const done = (result) => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        video.pause();
        video.removeAttribute("src");
        video.load();
        URL.revokeObjectURL(url);
        resolve(result);
      };

      const timer = setTimeout(
        () => done({ width: 0, height: 0, duration: 0, thumbDataUrl: "" }),
        5000
      );

      video.addEventListener("loadeddata", () => {
        const width = video.videoWidth || 0;
        const height = video.videoHeight || 0;
        const duration = Number.isFinite(video.duration) ? video.duration : 0;
        const capture = () => {
          let thumbDataUrl = "";
          try {
            if (width > 0 && height > 0) {
              const maxDim = 320;
              const scale = Math.min(1, maxDim / Math.max(width, height));
              const canvas = document.createElement("canvas");
              canvas.width = Math.max(1, Math.round(width * scale));
              canvas.height = Math.max(1, Math.round(height * scale));
              const ctx = canvas.getContext("2d");
              ctx.drawImage(video, 0, 0, canvas.width, canvas.height);
              thumbDataUrl = canvas.toDataURL("image/jpeg", 0.78);
            }
          } catch (_) {}
          done({ width, height, duration, thumbDataUrl });
        };

        if (duration > 0.2) {
          video.addEventListener("seeked", capture, { once: true });
          try {
            video.currentTime = Math.min(0.2, duration / 2);
          } catch (_) {
            capture();
          }
        } else {
          capture();
        }
      });

      video.addEventListener("error", () =>
        done({ width: 0, height: 0, duration: 0, thumbDataUrl: "" })
      );

      video.src = url;
    });
  }

  // ============== 数据操作（带 FIFO 规则与持久化） ==============

  async function addImageBlob(blob, name = "") {
    if (!(blob instanceof Blob) || blob.size === 0) {
      throw new Error("无效的图片数据");
    }
    const mimeType = blob.type || "image/png";
    const dataUrl = await blobToDataUrl(blob);
    let width = 0;
    let height = 0;
    try {
      const img = await loadImageElement(dataUrl);
      width = img.naturalWidth || 0;
      height = img.naturalHeight || 0;
    } catch (_) {}

    const id = genId("img");
    const record = {
      id,
      dataUrl,
      mimeType,
      width,
      height,
      name: name || `图片_${formatTime(Date.now())}`,
      createdAt: Date.now(),
    };

    let evictedCount = 0;
    await enqueueWrite(async () => {
      const res = await storageGet([META_KEY]);
      const meta = normalizeMeta(res[META_KEY]);
      meta.imageIds.push(id);

      const evictedIds = [];
      while (meta.imageIds.length > meta.maxImages) {
        evictedIds.push(meta.imageIds.shift());
      }
      evictedCount = evictedIds.length;

      await storageSet({
        [`${IMG_KEY_PREFIX}${id}`]: record,
        [META_KEY]: meta,
      });

      if (evictedIds.length > 0) {
        await storageRemove(evictedIds.map((eid) => `${IMG_KEY_PREFIX}${eid}`));
      }

      state.meta = meta;
      state.imagesMap.set(id, record);
      for (const eid of evictedIds) {
        state.imagesMap.delete(eid);
      }
    });

    render();
    if (evictedCount > 0) {
      showToast(`已存入图片（超出上限，已自动移除最旧 ${evictedCount} 张）`);
    } else {
      showToast("已存入素材箱");
    }
    return record;
  }

  async function deleteImage(id) {
    await enqueueWrite(async () => {
      const res = await storageGet([META_KEY]);
      const meta = normalizeMeta(res[META_KEY]);
      meta.imageIds = meta.imageIds.filter((x) => x !== id);
      await storageSet({ [META_KEY]: meta });
      await storageRemove([`${IMG_KEY_PREFIX}${id}`]);

      state.meta = meta;
      state.imagesMap.delete(id);
      if (state.previewImageId === id) {
        state.previewImageId = null;
      }
    });
    render();
    showToast("已删除图片");
  }

  async function clearAllImages() {
    await enqueueWrite(async () => {
      const res = await storageGet([META_KEY]);
      const meta = normalizeMeta(res[META_KEY]);
      const removeKeys = meta.imageIds.map((id) => `${IMG_KEY_PREFIX}${id}`);
      meta.imageIds = [];
      await storageSet({ [META_KEY]: meta });
      await storageRemove(removeKeys);

      state.meta = meta;
      state.imagesMap.clear();
      state.previewImageId = null;
    });
    render();
    showToast("已清空所有图片");
  }

  async function setMaxImages(newMaxRaw) {
    const newMax = clampMaxCount(newMaxRaw, DEFAULT_MAX_IMAGES);
    let evictedCount = 0;

    await enqueueWrite(async () => {
      const res = await storageGet([META_KEY]);
      const meta = normalizeMeta(res[META_KEY]);
      meta.maxImages = newMax;

      const evictedIds = [];
      while (meta.imageIds.length > meta.maxImages) {
        evictedIds.push(meta.imageIds.shift());
      }
      evictedCount = evictedIds.length;

      await storageSet({ [META_KEY]: meta });
      if (evictedIds.length > 0) {
        await storageRemove(evictedIds.map((eid) => `${IMG_KEY_PREFIX}${eid}`));
      }

      state.meta = meta;
      for (const eid of evictedIds) {
        state.imagesMap.delete(eid);
      }
    });

    render();
    if (evictedCount > 0) {
      showToast(`图片上限已设为 ${newMax}（已移除最旧 ${evictedCount} 张）`);
    } else {
      showToast(`图片上限已设为 ${newMax} 张`);
    }
  }

  async function addVideoBlob(blob, name = "") {
    if (!(blob instanceof Blob) || blob.size === 0) {
      throw new Error("无效的视频数据");
    }
    const mimeType =
      blob.type && blob.type.startsWith("video/") ? blob.type : "video/mp4";
    const info = await extractVideoMetaAndThumb(blob);
    const id = genId("vid");
    const record = {
      id,
      name: name || `视频_${formatTime(Date.now())}`,
      mimeType,
      width: info.width,
      height: info.height,
      duration: info.duration,
      size: blob.size,
      thumbDataUrl: info.thumbDataUrl,
      createdAt: Date.now(),
    };

    let evictedCount = 0;
    await enqueueWrite(async () => {
      await idbPutVideo(id, blob);

      const res = await storageGet([META_KEY]);
      const meta = normalizeMeta(res[META_KEY]);
      meta.videoIds.push(id);

      const evictedIds = [];
      while (meta.videoIds.length > meta.maxVideos) {
        evictedIds.push(meta.videoIds.shift());
      }
      evictedCount = evictedIds.length;

      await storageSet({
        [`${VID_KEY_PREFIX}${id}`]: record,
        [META_KEY]: meta,
      });

      if (evictedIds.length > 0) {
        await storageRemove(evictedIds.map((eid) => `${VID_KEY_PREFIX}${eid}`));
        await idbDeleteVideos(evictedIds);
      }

      state.meta = meta;
      state.videosMap.set(id, record);
      for (const eid of evictedIds) {
        state.videosMap.delete(eid);
      }
    });

    render();
    if (evictedCount > 0) {
      showToast(`已存入视频（超出上限，已自动移除最旧 ${evictedCount} 个）`);
    } else {
      showToast("已存入视频到素材箱");
    }
    return record;
  }

  async function deleteVideo(id) {
    await enqueueWrite(async () => {
      const res = await storageGet([META_KEY]);
      const meta = normalizeMeta(res[META_KEY]);
      meta.videoIds = meta.videoIds.filter((x) => x !== id);
      await storageSet({ [META_KEY]: meta });
      await storageRemove([`${VID_KEY_PREFIX}${id}`]);
      await idbDeleteVideos([id]);

      state.meta = meta;
      state.videosMap.delete(id);
      if (state.previewVideoId === id) {
        revokeVideoPreviewUrl();
        state.previewVideoId = null;
      }
    });
    render();
    showToast("已删除视频");
  }

  async function clearAllVideos() {
    await enqueueWrite(async () => {
      const res = await storageGet([META_KEY]);
      const meta = normalizeMeta(res[META_KEY]);
      const ids = [...meta.videoIds];
      meta.videoIds = [];
      await storageSet({ [META_KEY]: meta });
      await storageRemove(ids.map((id) => `${VID_KEY_PREFIX}${id}`));
      await idbDeleteVideos(ids);

      state.meta = meta;
      state.videosMap.clear();
      revokeVideoPreviewUrl();
      state.previewVideoId = null;
    });
    render();
    showToast("已清空所有视频");
  }

  async function setMaxVideos(newMaxRaw) {
    const newMax = clampMaxCount(newMaxRaw, DEFAULT_MAX_VIDEOS);
    let evictedCount = 0;

    await enqueueWrite(async () => {
      const res = await storageGet([META_KEY]);
      const meta = normalizeMeta(res[META_KEY]);
      meta.maxVideos = newMax;

      const evictedIds = [];
      while (meta.videoIds.length > meta.maxVideos) {
        evictedIds.push(meta.videoIds.shift());
      }
      evictedCount = evictedIds.length;

      await storageSet({ [META_KEY]: meta });
      if (evictedIds.length > 0) {
        await storageRemove(evictedIds.map((eid) => `${VID_KEY_PREFIX}${eid}`));
        await idbDeleteVideos(evictedIds);
      }

      state.meta = meta;
      for (const eid of evictedIds) {
        state.videosMap.delete(eid);
      }
    });

    render();
    if (evictedCount > 0) {
      showToast(`视频上限已设为 ${newMax}（已移除最旧 ${evictedCount} 个）`);
    } else {
      showToast(`视频上限已设为 ${newMax} 个`);
    }
  }

  async function saveTextItem(title, content, editId = null) {
    const trimmed = String(content || "").trim();
    if (!trimmed) {
      showToast("请输入文本内容");
      return false;
    }
    const cleanTitle = String(title || "").trim();

    await enqueueWrite(async () => {
      const res = await storageGet([META_KEY]);
      const meta = normalizeMeta(res[META_KEY]);
      const now = Date.now();

      if (editId) {
        const idx = meta.texts.findIndex((t) => t.id === editId);
        if (idx >= 0) {
          meta.texts[idx] = {
            ...meta.texts[idx],
            title: cleanTitle,
            content: trimmed,
            updatedAt: now,
          };
        }
      } else {
        meta.texts.unshift({
          id: genId("txt"),
          title: cleanTitle,
          content: trimmed,
          createdAt: now,
          updatedAt: now,
        });
      }

      await storageSet({ [META_KEY]: meta });
      state.meta = meta;
    });

    state.editingTextId = null;
    render();
    showToast(editId ? "已更新文本" : "已保存文本");
    return true;
  }

  async function deleteTextItem(id) {
    await enqueueWrite(async () => {
      const res = await storageGet([META_KEY]);
      const meta = normalizeMeta(res[META_KEY]);
      meta.texts = meta.texts.filter((t) => t.id !== id);
      await storageSet({ [META_KEY]: meta });
      state.meta = meta;
    });
    if (state.editingTextId === id) {
      state.editingTextId = null;
    }
    render();
    showToast("已删除文本");
  }

  async function updateUiPref(patch) {
    await enqueueWrite(async () => {
      const res = await storageGet([META_KEY]);
      const meta = normalizeMeta({ ...res[META_KEY], ...patch });
      await storageSet({ [META_KEY]: meta });
      state.meta = meta;
    });
    render();
  }

  // ============== 复制与下载 ==============

  async function copyStoredImage(record) {
    if (!record?.dataUrl) return;
    try {
      const rawBlob = dataUrlToBlob(record.dataUrl, record.mimeType || "image/png");
      const mime = (record.mimeType || rawBlob.type || "image/png").toLowerCase();

      if (mime === "image/gif") {
        const itemPayload = {};
        const supports =
          typeof ClipboardItem !== "undefined" &&
          typeof ClipboardItem.supports === "function"
            ? (t) => ClipboardItem.supports(t)
            : () => false;

        if (supports("image/gif")) itemPayload["image/gif"] = rawBlob;
        if (supports("web image/gif")) itemPayload["web image/gif"] = rawBlob;
        if (record.dataUrl.length <= 10 * 1024 * 1024) {
          itemPayload["text/html"] = new Blob(
            [`<img src="${record.dataUrl}" alt="gif">`],
            { type: "text/html" }
          );
        }
        try {
          itemPayload["image/png"] = await dataUrlToPngBlob(record.dataUrl);
        } catch (_) {}

        await navigator.clipboard.write([new ClipboardItem(itemPayload)]);
        showToast("已复制 GIF 到剪贴板");
        return;
      }

      const pngBlob =
        mime === "image/png" ? rawBlob : await dataUrlToPngBlob(record.dataUrl);
      await navigator.clipboard.write([
        new ClipboardItem({ "image/png": pngBlob }),
      ]);
      showToast("已复制图片到剪贴板");
    } catch (err) {
      console.warn("[素材箱] 复制图片失败:", err);
      showToast("复制图片失败，请确保页面处于激活状态");
    }
  }

  async function copyStoredText(text) {
    try {
      await navigator.clipboard.writeText(text);
      showToast("已复制文本到剪贴板");
    } catch (err) {
      // 兜底方案
      try {
        const ta = document.createElement("textarea");
        ta.value = text;
        ta.style.position = "fixed";
        ta.style.opacity = "0";
        document.body.appendChild(ta);
        ta.select();
        document.execCommand("copy");
        ta.remove();
        showToast("已复制文本到剪贴板");
      } catch (_) {
        showToast("复制文本失败");
      }
    }
  }

  function downloadStoredImage(record) {
    if (!record?.dataUrl) return;
    const blob = dataUrlToBlob(record.dataUrl, record.mimeType || "image/png");
    const ext = mimeToExt(record.mimeType || blob.type);
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    const safeName = (record.name || `stash_${record.id}`).replace(/[\\/:*?"<>|]/g, "_");
    a.download = safeName.endsWith(`.${ext}`) ? safeName : `${safeName}.${ext}`;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 2000);
  }

  async function pasteImageFromClipboardButton() {
    if (!navigator.clipboard || typeof navigator.clipboard.read !== "function") {
      showToast("浏览器不支持直接读取剪贴板，请直接按 Ctrl+V 粘贴");
      return;
    }
    try {
      const items = await navigator.clipboard.read();
      let added = 0;
      for (const item of items) {
        const imgType = item.types.find((t) => t.startsWith("image/"));
        if (imgType) {
          const blob = await item.getType(imgType);
          await addImageBlob(blob, `剪贴板_${formatTime(Date.now())}`);
          added++;
        }
      }
      if (added === 0) {
        showToast("剪贴板中没有图片");
      }
    } catch (err) {
      console.warn("[素材箱] 读取剪贴板失败:", err);
      showToast("请先点一下素材箱空白处，再按 Ctrl+V 粘贴图片");
    }
  }

  async function downloadStoredVideo(record) {
    if (!record?.id) return;
    try {
      const blob = await idbGetVideo(record.id);
      if (!blob) {
        showToast("视频数据不存在，可能已被清理");
        return;
      }
      const ext = videoMimeToExt(record.mimeType || blob.type);
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      const safeName = (record.name || `stash_${record.id}`).replace(/[\\/:*?"<>|]/g, "_");
      a.download = safeName.endsWith(`.${ext}`) ? safeName : `${safeName}.${ext}`;
      document.body.appendChild(a);
      a.click();
      a.remove();
      setTimeout(() => URL.revokeObjectURL(url), 2000);
      showToast("已开始下载视频");
    } catch (err) {
      console.warn("[素材箱] 下载视频失败:", err);
      showToast("下载视频失败");
    }
  }

  // ============== 本地 content 文件夹管理 ==============

  const TEXT_EXTS = new Set([
    "txt", "md", "markdown", "json", "csv", "tsv", "log", "xml", "yaml", "yml",
    "ini", "conf", "cfg", "toml", "js", "ts", "jsx", "tsx", "py", "java", "c",
    "cpp", "h", "cs", "go", "rs", "rb", "php", "html", "htm", "css", "scss",
    "sql", "sh", "bat", "ps1", "prompt",
  ]);
  const IMAGE_EXTS = new Set(["png", "jpg", "jpeg", "gif", "webp", "bmp", "svg", "ico", "avif"]);
  const VIDEO_EXTS = new Set(["mp4", "webm", "mov", "mkv", "avi", "m4v", "ogv"]);
  const AUDIO_EXTS = new Set(["mp3", "wav", "ogg", "m4a", "flac", "aac", "opus"]);

  function getFileExt(name) {
    const idx = String(name || "").lastIndexOf(".");
    return idx > 0 ? name.slice(idx + 1).toLowerCase() : "";
  }

  function classifyLocalFile(name, mime) {
    const m = (mime || "").toLowerCase();
    const ext = getFileExt(name);
    if (m.startsWith("image/") || IMAGE_EXTS.has(ext)) return "image";
    if (m.startsWith("video/") || VIDEO_EXTS.has(ext)) return "video";
    if (m.startsWith("audio/") || AUDIO_EXTS.has(ext)) return "audio";
    if (m.startsWith("text/") || m === "application/json" || TEXT_EXTS.has(ext)) {
      return "text";
    }
    return "other";
  }

  function getLocalFileIcon(kind, ext) {
    if (kind === "image") return "🖼️";
    if (kind === "video") return "🎬";
    if (kind === "audio") return "🎵";
    if (kind === "text") return "📝";
    if (ext === "pdf") return "📕";
    if (["zip", "rar", "7z", "tar", "gz"].includes(ext)) return "🗜️";
    if (["doc", "docx"].includes(ext)) return "📘";
    if (["xls", "xlsx"].includes(ext)) return "📗";
    if (["ppt", "pptx"].includes(ext)) return "📙";
    return "📄";
  }

  async function initLocalDirHandle() {
    if (typeof window.showDirectoryPicker !== "function") return;
    const handle = await idbGetHandle(CONTENT_DIR_HANDLE_KEY);
    if (!handle) {
      state.localDir.handle = null;
      state.localDir.permission = "none";
      return;
    }
    state.localDir.handle = handle;
    try {
      const perm = await handle.queryPermission({ mode: "readwrite" });
      state.localDir.permission = perm === "granted" ? "granted" : "prompt";
      if (perm === "granted") {
        await refreshLocalFiles(true);
      }
    } catch (_) {
      state.localDir.permission = "prompt";
    }
  }

  async function pickLocalContentDir() {
    if (typeof window.showDirectoryPicker !== "function") {
      showToast("当前浏览器不支持本地文件夹访问 API");
      return;
    }
    try {
      const handle = await window.showDirectoryPicker({
        id: "gemini-fast-dl-content",
        mode: "readwrite",
      });
      await idbPutHandle(CONTENT_DIR_HANDLE_KEY, handle);
      state.localDir.handle = handle;
      state.localDir.permission = "granted";
      state.localDir.lastSig = "";
      await refreshLocalFiles(false);
      showToast(`已绑定文件夹：${handle.name}`);
    } catch (err) {
      if (err?.name !== "AbortError") {
        console.warn("[素材箱] 选择文件夹失败:", err);
        showToast("绑定文件夹失败：" + (err?.message || "请重试"));
      }
    }
  }

  async function requestLocalDirPermission() {
    const handle = state.localDir.handle;
    if (!handle) {
      await pickLocalContentDir();
      return;
    }
    try {
      const perm = await handle.requestPermission({ mode: "readwrite" });
      state.localDir.permission = perm === "granted" ? "granted" : "prompt";
      if (perm === "granted") {
        state.localDir.lastSig = "";
        await refreshLocalFiles(false);
        showToast(`已恢复访问：${handle.name}`);
      } else {
        showToast("未授予读写权限");
      }
    } catch (err) {
      console.warn("[素材箱] 授权失败:", err);
      await pickLocalContentDir();
    }
  }

  async function unbindLocalDir() {
    await idbDeleteHandle(CONTENT_DIR_HANDLE_KEY);
    for (const url of localThumbUrlCache.values()) {
      URL.revokeObjectURL(url);
    }
    localThumbUrlCache.clear();
    state.localDir.handle = null;
    state.localDir.permission = "none";
    state.localDir.files = [];
    state.localDir.lastSig = "";
    state.localDir.previewFileName = null;
    render();
    showToast("已解除文件夹绑定");
  }

  let isRefreshingLocal = false;
  async function refreshLocalFiles(silent = false) {
    const handle = state.localDir.handle;
    if (!handle || state.localDir.permission !== "granted" || isRefreshingLocal) {
      return;
    }
    isRefreshingLocal = true;
    try {
      const nextFiles = [];
      const activeSigs = new Set();

      for await (const [name, entry] of handle.entries()) {
        if (entry.kind !== "file") continue;
        if (name === ".DS_Store" || name === "Thumbs.db" || name === "desktop.ini") {
          continue;
        }
        try {
          const file = await entry.getFile();
          const ext = getFileExt(name);
          const kind = classifyLocalFile(name, file.type);
          const sig = `${name}|${file.size}|${file.lastModified}`;
          activeSigs.add(sig);

          let thumbUrl = "";
          if (kind === "image") {
            if (localThumbUrlCache.has(sig)) {
              thumbUrl = localThumbUrlCache.get(sig);
            } else {
              thumbUrl = URL.createObjectURL(file);
              localThumbUrlCache.set(sig, thumbUrl);
            }
          }

          nextFiles.push({
            name,
            size: file.size,
            lastModified: file.lastModified,
            type: file.type || "",
            ext,
            kind,
            thumbUrl,
            sig,
          });
        } catch (_) {}
      }

      // 按修改时间倒序，最新下载的排最前面
      nextFiles.sort((a, b) => b.lastModified - a.lastModified || a.name.localeCompare(b.name));

      // 释放已移除或已变更图片的旧 ObjectURL
      for (const [sig, url] of localThumbUrlCache.entries()) {
        if (!activeSigs.has(sig)) {
          URL.revokeObjectURL(url);
          localThumbUrlCache.delete(sig);
        }
      }

      const listSig = nextFiles.map((f) => f.sig).join("\n");
      const changed = listSig !== state.localDir.lastSig;
      state.localDir.files = nextFiles;
      state.localDir.lastSig = listSig;

      if (changed || !silent) {
        render();
      }
    } catch (err) {
      if (err?.name === "NotAllowedError") {
        state.localDir.permission = "prompt";
        render();
      } else if (!silent) {
        console.warn("[素材箱] 读取 content 文件夹失败:", err);
        showToast("读取文件夹失败");
      }
    } finally {
      isRefreshingLocal = false;
    }
  }

  async function addFilesToLocalDir(fileList) {
    const handle = state.localDir.handle;
    if (!handle || state.localDir.permission !== "granted") {
      showToast("请先绑定并授权 content 文件夹");
      return;
    }
    const files = Array.from(fileList || []);
    if (files.length === 0) return;

    let added = 0;
    for (const file of files) {
      try {
        const safeName = (file.name || `file_${Date.now()}`).replace(/[\\/:*?"<>|]/g, "_");
        const fh = await handle.getFileHandle(safeName, { create: true });
        const writable = await fh.createWritable();
        await writable.write(file);
        await writable.close();
        added++;
      } catch (err) {
        console.warn("[素材箱] 写入本地文件失败:", file.name, err);
      }
    }
    await refreshLocalFiles(false);
    if (added > 0) {
      showToast(`已添加 ${added} 个文件到 ${handle.name}`);
    } else {
      showToast("添加文件失败");
    }
  }

  async function deleteLocalFile(name) {
    const handle = state.localDir.handle;
    if (!handle || state.localDir.permission !== "granted") return;
    if (!window.confirm(`确定从本地文件夹「${handle.name}」永久删除「${name}」吗？`)) {
      return;
    }
    try {
      await handle.removeEntry(name);
      if (state.localDir.previewFileName === name) {
        revokeVideoPreviewUrl();
        state.localDir.previewFileName = null;
      }
      await refreshLocalFiles(false);
      showToast(`已删除：${name}`);
    } catch (err) {
      console.warn("[素材箱] 删除本地文件失败:", err);
      showToast("删除失败：" + (err?.message || ""));
    }
  }

  async function getLocalFileObject(name) {
    const handle = state.localDir.handle;
    if (!handle || state.localDir.permission !== "granted") return null;
    try {
      const fh = await handle.getFileHandle(name);
      return await fh.getFile();
    } catch (_) {
      return null;
    }
  }

  async function copyLocalFile(item, forceFileMode = false) {
    const file = await getLocalFileObject(item.name);
    if (!file) {
      showToast("文件不存在或已被移动");
      refreshLocalFiles(false);
      return;
    }

    // 1. 文本文件默认复制纯文本内容（除非强制按文件复制）
    if (!forceFileMode && item.kind === "text") {
      try {
        const text = await file.text();
        await copyStoredText(text);
        return;
      } catch (err) {
        console.warn("[素材箱] 读取文本文件失败:", err);
      }
    }

    // 2. 图片文件直接写入系统剪贴板（兼容 PNG/JPG/WebP/GIF，任何应用可直接粘贴）
    if (!forceFileMode && item.kind === "image") {
      try {
        const dataUrl = await blobToDataUrl(file);
        await copyStoredImage({
          dataUrl,
          mimeType: file.type || (item.ext === "gif" ? "image/gif" : "image/png"),
        });
        return;
      } catch (err) {
        console.warn("[素材箱] 复制本地图片失败:", err);
      }
    }

    // 3. 视频 / PDF / 压缩包 / 任意其他文件：通过剪贴板标记，在 Gemini 输入框 Ctrl+V 直接粘贴原文件
    try {
      const marker = `${COPIED_LOCAL_FILE_MARKER_PREFIX}${encodeURIComponent(item.name)}`;
      const payload = {
        "text/html": new Blob([`<span title="${marker}"></span>`], {
          type: "text/html",
        }),
      };
      try {
        await navigator.clipboard.write([new ClipboardItem(payload)]);
      } catch (_) {
        await navigator.clipboard.writeText(marker);
      }
      showToast(`已复制「${item.name}」，在 Gemini 输入框按 Ctrl+V 即可粘贴`);
    } catch (err) {
      console.warn("[素材箱] 复制本地文件失败:", err);
      showToast("复制失败，请确保页面处于激活状态");
    }
  }

  function extractCopiedLocalFileName(clipboardData) {
    if (!clipboardData) return null;
    const html = clipboardData.getData("text/html") || "";
    const htmlMatch = html.match(/gemini-stash-localfile:([^"'\s<>]+)/);
    if (htmlMatch) {
      try {
        return decodeURIComponent(htmlMatch[1]);
      } catch (_) {
        return htmlMatch[1];
      }
    }
    const text = (clipboardData.getData("text/plain") || "").trim();
    if (text.startsWith(COPIED_LOCAL_FILE_MARKER_PREFIX)) {
      const raw = text.slice(COPIED_LOCAL_FILE_MARKER_PREFIX.length).trim();
      try {
        return decodeURIComponent(raw);
      } catch (_) {
        return raw;
      }
    }
    return null;
  }

  async function copyStoredVideo(record) {
    if (!record?.id) return;
    try {
      const blob = await idbGetVideo(record.id);
      if (!blob) {
        showToast("视频数据不存在，可能已被清理");
        return;
      }

      const marker = `${COPIED_VIDEO_MARKER_PREFIX}${record.id}`;
      const payload = {
        "text/html": new Blob(
          [`<span title="${marker}"></span>`],
          { type: "text/html" }
        ),
      };

      if (record.thumbDataUrl) {
        try {
          payload["image/png"] = await dataUrlToPngBlob(record.thumbDataUrl);
        } catch (_) {}
      }

      try {
        await navigator.clipboard.write([new ClipboardItem(payload)]);
      } catch (_) {
        await navigator.clipboard.writeText(marker);
      }

      showToast("已复制视频，在 Gemini 输入框按 Ctrl+V 即可粘贴");
    } catch (err) {
      console.warn("[素材箱] 复制视频失败:", err);
      showToast("复制视频失败，请确保页面处于激活状态");
    }
  }

  let isDispatchingSyntheticVideoPaste = false;

  function extractCopiedVideoId(clipboardData) {
    if (!clipboardData) return null;
    const html = clipboardData.getData("text/html") || "";
    const htmlMatch = html.match(/gemini-stash-video:([a-zA-Z0-9_-]+)/);
    if (htmlMatch) return htmlMatch[1];

    const text = (clipboardData.getData("text/plain") || "").trim();
    if (text.startsWith(COPIED_VIDEO_MARKER_PREFIX)) {
      return text.slice(COPIED_VIDEO_MARKER_PREFIX.length).trim() || null;
    }
    return null;
  }

  function findGeminiInputTarget(origTarget) {
    if (
      origTarget instanceof Element &&
      origTarget.closest('[contenteditable="true"], textarea, rich-textarea')
    ) {
      return origTarget;
    }
    return (
      document.querySelector(
        'rich-textarea [contenteditable="true"], .ql-editor[contenteditable="true"], textarea'
      ) || origTarget
    );
  }

  document.addEventListener(
    "paste",
    (e) => {
      if (isDispatchingSyntheticVideoPaste) return;
      const videoId = extractCopiedVideoId(e.clipboardData);
      const localFileName = videoId ? null : extractCopiedLocalFileName(e.clipboardData);
      if (!videoId && !localFileName) return;

      e.preventDefault();
      e.stopImmediatePropagation();

      const target = findGeminiInputTarget(e.target);
      (async () => {
        let file = null;
        if (videoId) {
          const blob = await idbGetVideo(videoId);
          if (!blob) {
            showToast("已复制的视频不存在或已被淘汰");
            return;
          }
          const rec = state.videosMap.get(videoId);
          const mime = rec?.mimeType || blob.type || "video/mp4";
          const ext = videoMimeToExt(mime);
          const baseName = (rec?.name || `gemini_video_${videoId}`).replace(
            /[\\/:*?"<>|]/g,
            "_"
          );
          const filename = baseName.endsWith(`.${ext}`)
            ? baseName
            : `${baseName}.${ext}`;
          file = new File([blob], filename, {
            type: mime,
            lastModified: Date.now(),
          });
        } else if (localFileName) {
          file = await getLocalFileObject(localFileName);
          if (!file) {
            showToast(`本地文件不存在或未授权：${localFileName}`);
            return;
          }
        }

        const dt = new DataTransfer();
        dt.items.add(file);

        if (target && typeof target.focus === "function") {
          target.focus();
        }

        const pasteEvt = new ClipboardEvent("paste", {
          bubbles: true,
          cancelable: true,
          clipboardData: dt,
        });

        isDispatchingSyntheticVideoPaste = true;
        try {
          (target || document.activeElement || document.body).dispatchEvent(
            pasteEvt
          );
        } finally {
          isDispatchingSyntheticVideoPaste = false;
        }
        showToast(`已粘贴「${file.name}」到对话`);
      })().catch((err) => {
        console.warn("[素材箱] 粘贴文件失败:", err);
        showToast("粘贴文件失败");
      });
    },
    true
  );

  async function copyStoredVideoFrame(record, liveVideoEl = null) {
    try {
      let pngBlob = null;
      if (liveVideoEl && liveVideoEl.videoWidth > 0 && liveVideoEl.videoHeight > 0) {
        const canvas = document.createElement("canvas");
        canvas.width = liveVideoEl.videoWidth;
        canvas.height = liveVideoEl.videoHeight;
        canvas.getContext("2d").drawImage(liveVideoEl, 0, 0);
        pngBlob = await new Promise((resolve, reject) => {
          canvas.toBlob((b) => (b ? resolve(b) : reject(new Error("截图失败"))), "image/png");
        });
      } else if (record?.thumbDataUrl) {
        pngBlob = await dataUrlToPngBlob(record.thumbDataUrl);
      }

      if (!pngBlob) {
        showToast("无法获取视频画面");
        return;
      }
      await navigator.clipboard.write([new ClipboardItem({ "image/png": pngBlob })]);
      showToast("已复制视频画面到剪贴板");
    } catch (err) {
      console.warn("[素材箱] 复制视频画面失败:", err);
      showToast("复制画面失败，请确保页面处于激活状态");
    }
  }

  async function handleFiles(fileList) {
    const allFiles = Array.from(fileList || []);
    const imgFiles = allFiles.filter((f) => f.type.startsWith("image/"));
    const vidFiles = allFiles.filter((f) => f.type.startsWith("video/"));
    if (imgFiles.length === 0 && vidFiles.length === 0) {
      showToast("请选择图片或视频文件");
      return;
    }
    for (const file of imgFiles) {
      try {
        await addImageBlob(file, file.name);
      } catch (err) {
        console.warn("[素材箱] 添加图片文件失败:", err);
      }
    }
    for (const file of vidFiles) {
      try {
        await addVideoBlob(file, file.name);
      } catch (err) {
        console.warn("[素材箱] 添加视频文件失败:", err);
      }
    }
  }

  // ============== Shadow DOM UI ==============

  const host = document.createElement("div");
  host.id = "gemini-fast-dl-stash-host";
  Object.assign(host.style, {
    position: "fixed",
    top: "0",
    right: "0",
    zIndex: "2147483640",
    pointerEvents: "none",
  });

  const shadow = host.attachShadow({ mode: "open" });

  const styleEl = document.createElement("style");
  styleEl.textContent = `
    :host {
      all: initial;
      font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, "PingFang SC", "Microsoft YaHei", sans-serif;
    }
    * {
      box-sizing: border-box;
    }
    .collapsed-btn {
      position: fixed;
      top: 50%;
      right: 0;
      transform: translateY(-50%);
      pointer-events: auto;
      display: flex;
      flex-direction: column;
      align-items: center;
      gap: 4px;
      padding: 10px 8px;
      background: rgba(24, 25, 30, 0.92);
      color: #f1f3f5;
      border: 1px solid rgba(255, 255, 255, 0.16);
      border-right: none;
      border-radius: 10px 0 0 10px;
      cursor: pointer;
      box-shadow: -4px 4px 16px rgba(0, 0, 0, 0.35);
      backdrop-filter: blur(10px);
      font-size: 12px;
      font-weight: 600;
      writing-mode: vertical-rl;
      letter-spacing: 2px;
      transition: background 0.15s, padding-right 0.15s;
    }
    .collapsed-btn:hover {
      background: rgba(38, 40, 48, 0.96);
      padding-right: 11px;
    }
    .panel {
      position: fixed;
      top: 72px;
      right: 16px;
      width: 368px;
      max-width: calc(100vw - 24px);
      max-height: calc(100vh - 96px);
      pointer-events: auto;
      display: flex;
      flex-direction: column;
      background: rgba(24, 25, 30, 0.94);
      color: #e8eaed;
      border: 1px solid rgba(255, 255, 255, 0.14);
      border-radius: 14px;
      box-shadow: 0 12px 36px rgba(0, 0, 0, 0.45);
      backdrop-filter: blur(14px);
      overflow: hidden;
      font-size: 13px;
    }
    .panel.dragover {
      border-color: #8ab4f8;
      box-shadow: 0 0 0 2px rgba(138, 180, 248, 0.45), 0 12px 36px rgba(0, 0, 0, 0.45);
    }
    .header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      padding: 10px 12px;
      border-bottom: 1px solid rgba(255, 255, 255, 0.08);
      background: rgba(255, 255, 255, 0.03);
      flex-shrink: 0;
    }
    .title {
      font-weight: 700;
      font-size: 14px;
      display: flex;
      align-items: center;
      gap: 6px;
      color: #fff;
    }
    .icon-btn {
      background: rgba(255, 255, 255, 0.08);
      color: #e8eaed;
      border: 1px solid rgba(255, 255, 255, 0.12);
      border-radius: 7px;
      padding: 4px 8px;
      font-size: 12px;
      cursor: pointer;
      transition: background 0.15s;
    }
    .icon-btn:hover {
      background: rgba(255, 255, 255, 0.16);
    }
    .tabs {
      display: flex;
      padding: 6px 8px 0;
      gap: 4px;
      border-bottom: 1px solid rgba(255, 255, 255, 0.08);
      flex-shrink: 0;
    }
    .tab-btn {
      flex: 1;
      padding: 6px 4px;
      background: transparent;
      color: #9aa0a6;
      border: none;
      border-bottom: 2px solid transparent;
      cursor: pointer;
      font-size: 12px;
      font-weight: 600;
      white-space: nowrap;
      transition: color 0.15s, border-color 0.15s;
    }
    .tab-btn.active {
      color: #8ab4f8;
      border-bottom-color: #8ab4f8;
    }
    .tab-btn:hover:not(.active) {
      color: #e8eaed;
    }
    .toolbar {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 6px;
      padding: 8px 12px;
      border-bottom: 1px solid rgba(255, 255, 255, 0.06);
      flex-shrink: 0;
    }
    .btn {
      padding: 5px 10px;
      border-radius: 7px;
      border: 1px solid rgba(255, 255, 255, 0.14);
      background: rgba(255, 255, 255, 0.08);
      color: #f1f3f5;
      font-size: 12px;
      font-weight: 500;
      cursor: pointer;
      white-space: nowrap;
      transition: background 0.15s;
    }
    .btn:hover {
      background: rgba(255, 255, 255, 0.16);
    }
    .btn-primary {
      background: #1a73e8;
      border-color: #1a73e8;
      color: #fff;
    }
    .btn-primary:hover {
      background: #2b7de9;
    }
    .btn-danger {
      color: #f28b82;
      border-color: rgba(242, 139, 130, 0.3);
    }
    .btn-danger:hover {
      background: rgba(242, 139, 130, 0.16);
    }
    .limit-wrap {
      margin-left: auto;
      display: flex;
      align-items: center;
      gap: 4px;
      font-size: 12px;
      color: #9aa0a6;
    }
    .limit-input {
      width: 54px;
      padding: 3px 6px;
      border-radius: 6px;
      border: 1px solid rgba(255, 255, 255, 0.18);
      background: rgba(0, 0, 0, 0.3);
      color: #fff;
      font-size: 12px;
      text-align: center;
      outline: none;
    }
    .limit-input:focus {
      border-color: #8ab4f8;
    }
    .body {
      flex: 1;
      overflow-y: auto;
      padding: 10px 12px 12px;
      min-height: 160px;
    }
    .body::-webkit-scrollbar {
      width: 6px;
    }
    .body::-webkit-scrollbar-thumb {
      background: rgba(255, 255, 255, 0.18);
      border-radius: 3px;
    }
    .hint {
      font-size: 11px;
      color: #9aa0a6;
      margin-bottom: 8px;
      line-height: 1.4;
    }
    .empty {
      text-align: center;
      color: #9aa0a6;
      padding: 28px 12px;
      border: 1px dashed rgba(255, 255, 255, 0.16);
      border-radius: 10px;
      line-height: 1.6;
      font-size: 12px;
    }
    .img-grid {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
      gap: 8px;
    }
    .img-card {
      background: rgba(255, 255, 255, 0.04);
      border: 1px solid rgba(255, 255, 255, 0.1);
      border-radius: 9px;
      overflow: hidden;
      display: flex;
      flex-direction: column;
      transition: border-color 0.15s;
    }
    .img-card:hover {
      border-color: rgba(138, 180, 248, 0.55);
    }
    .img-thumb-wrap {
      position: relative;
      aspect-ratio: 1 / 1;
      background: rgba(0, 0, 0, 0.35);
      cursor: pointer;
      overflow: hidden;
      display: flex;
      align-items: center;
      justify-content: center;
    }
    .img-thumb-wrap img {
      width: 100%;
      height: 100%;
      object-fit: cover;
      display: block;
    }
    .img-badge {
      position: absolute;
      top: 5px;
      left: 5px;
      padding: 1px 5px;
      border-radius: 4px;
      background: rgba(0, 0, 0, 0.72);
      color: #e8eaed;
      font-size: 10px;
      font-weight: 600;
    }
    .img-actions {
      display: flex;
      align-items: center;
      gap: 4px;
      padding: 5px;
      background: rgba(0, 0, 0, 0.2);
    }
    .img-actions .btn {
      padding: 3px 6px;
      font-size: 11px;
    }
    .img-actions .copy-main {
      flex: 1;
      text-align: center;
    }
    .text-editor {
      display: flex;
      flex-direction: column;
      gap: 6px;
      margin-bottom: 10px;
      padding-bottom: 10px;
      border-bottom: 1px solid rgba(255, 255, 255, 0.08);
    }
    .input, .textarea {
      width: 100%;
      padding: 7px 9px;
      border-radius: 7px;
      border: 1px solid rgba(255, 255, 255, 0.16);
      background: rgba(0, 0, 0, 0.28);
      color: #f1f3f5;
      font-size: 12px;
      font-family: inherit;
      outline: none;
    }
    .input:focus, .textarea:focus {
      border-color: #8ab4f8;
    }
    .textarea {
      resize: vertical;
      min-height: 68px;
      max-height: 180px;
      line-height: 1.45;
    }
    .editor-actions {
      display: flex;
      justify-content: flex-end;
      gap: 6px;
    }
    .search-wrap {
      margin-bottom: 8px;
    }
    .text-list {
      display: flex;
      flex-direction: column;
      gap: 8px;
    }
    .text-card {
      background: rgba(255, 255, 255, 0.04);
      border: 1px solid rgba(255, 255, 255, 0.1);
      border-radius: 9px;
      padding: 8px 10px;
      display: flex;
      flex-direction: column;
      gap: 6px;
      transition: border-color 0.15s;
    }
    .text-card:hover {
      border-color: rgba(138, 180, 248, 0.5);
    }
    .text-card-head {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 6px;
    }
    .text-card-title {
      font-weight: 600;
      font-size: 12px;
      color: #8ab4f8;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .text-card-time {
      font-size: 10px;
      color: #9aa0a6;
      flex-shrink: 0;
    }
    .text-card-content {
      font-size: 12px;
      color: #e8eaed;
      line-height: 1.45;
      white-space: pre-wrap;
      word-break: break-word;
      max-height: 110px;
      overflow-y: auto;
      cursor: pointer;
    }
    .text-card-actions {
      display: flex;
      align-items: center;
      gap: 6px;
      justify-content: flex-end;
    }
    .text-card-actions .btn {
      padding: 3px 8px;
      font-size: 11px;
    }
    .toast {
      position: fixed;
      top: 20px;
      right: 20px;
      pointer-events: none;
      background: rgba(26, 115, 232, 0.95);
      color: #fff;
      padding: 8px 14px;
      border-radius: 8px;
      font-size: 12px;
      font-weight: 600;
      box-shadow: 0 6px 20px rgba(0, 0, 0, 0.35);
      opacity: 0;
      transform: translateY(-6px);
      transition: opacity 0.18s, transform 0.18s;
      z-index: 2147483647;
    }
    .toast.show {
      opacity: 1;
      transform: translateY(0);
    }
    .lightbox {
      position: fixed;
      inset: 0;
      pointer-events: auto;
      background: rgba(0, 0, 0, 0.78);
      display: flex;
      align-items: center;
      justify-content: center;
      z-index: 2147483646;
      padding: 24px;
    }
    .lightbox-inner {
      background: #1e1f24;
      border: 1px solid rgba(255, 255, 255, 0.16);
      border-radius: 12px;
      padding: 12px;
      max-width: 90vw;
      max-height: 90vh;
      display: flex;
      flex-direction: column;
      gap: 10px;
      align-items: center;
    }
    .lightbox-inner img,
    .lightbox-inner video {
      max-width: 82vw;
      max-height: 74vh;
      object-fit: contain;
      border-radius: 6px;
      background: #000;
    }
    .video-placeholder {
      font-size: 30px;
      opacity: 0.7;
    }
    .video-play-icon {
      position: absolute;
      width: 34px;
      height: 34px;
      border-radius: 50%;
      background: rgba(0, 0, 0, 0.62);
      border: 1px solid rgba(255, 255, 255, 0.35);
      color: #fff;
      display: flex;
      align-items: center;
      justify-content: center;
      font-size: 14px;
      padding-left: 2px;
      pointer-events: none;
    }
    .img-badge-br {
      position: absolute;
      bottom: 5px;
      right: 5px;
      padding: 1px 5px;
      border-radius: 4px;
      background: rgba(0, 0, 0, 0.72);
      color: #e8eaed;
      font-size: 10px;
      font-weight: 600;
    }
    .lightbox-bar {
      display: flex;
      gap: 8px;
      align-items: center;
    }
    .lightbox-text {
      width: 72vw;
      max-width: 720px;
      max-height: 68vh;
      overflow: auto;
      background: rgba(0, 0, 0, 0.35);
      border: 1px solid rgba(255, 255, 255, 0.12);
      border-radius: 8px;
      padding: 12px;
      color: #e8eaed;
      font-size: 12px;
      line-height: 1.5;
      white-space: pre-wrap;
      word-break: break-word;
      font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
    }
    .local-list {
      display: flex;
      flex-direction: column;
      gap: 7px;
    }
    .local-card {
      display: flex;
      align-items: center;
      gap: 8px;
      padding: 7px 8px;
      background: rgba(255, 255, 255, 0.04);
      border: 1px solid rgba(255, 255, 255, 0.1);
      border-radius: 9px;
      transition: border-color 0.15s;
    }
    .local-card:hover {
      border-color: rgba(138, 180, 248, 0.55);
    }
    .local-thumb {
      width: 44px;
      height: 44px;
      border-radius: 7px;
      background: rgba(0, 0, 0, 0.35);
      flex-shrink: 0;
      display: flex;
      align-items: center;
      justify-content: center;
      overflow: hidden;
      cursor: pointer;
      font-size: 20px;
    }
    .local-thumb img {
      width: 100%;
      height: 100%;
      object-fit: cover;
      display: block;
    }
    .local-info {
      flex: 1;
      min-width: 0;
      display: flex;
      flex-direction: column;
      gap: 2px;
      cursor: pointer;
    }
    .local-name {
      font-size: 12px;
      font-weight: 600;
      color: #f1f3f5;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
    .local-meta {
      font-size: 10px;
      color: #9aa0a6;
      display: flex;
      gap: 6px;
    }
    .local-actions {
      display: flex;
      align-items: center;
      gap: 4px;
      flex-shrink: 0;
    }
    .local-actions .btn {
      padding: 4px 7px;
      font-size: 11px;
    }
    .dir-pill {
      font-size: 11px;
      color: #8ab4f8;
      background: rgba(138, 180, 248, 0.12);
      padding: 2px 7px;
      border-radius: 6px;
      max-width: 120px;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }
  `;

  const root = document.createElement("div");
  const toastEl = document.createElement("div");
  toastEl.className = "toast";

  const fileInput = document.createElement("input");
  fileInput.type = "file";
  fileInput.accept = "image/*";
  fileInput.multiple = true;
  fileInput.style.display = "none";
  fileInput.addEventListener("change", () => {
    if (fileInput.files && fileInput.files.length > 0) {
      handleFiles(fileInput.files);
      fileInput.value = "";
    }
  });

  const videoFileInput = document.createElement("input");
  videoFileInput.type = "file";
  videoFileInput.accept = "video/*";
  videoFileInput.multiple = true;
  videoFileInput.style.display = "none";
  videoFileInput.addEventListener("change", () => {
    if (videoFileInput.files && videoFileInput.files.length > 0) {
      handleFiles(videoFileInput.files);
      videoFileInput.value = "";
    }
  });

  const localFileInput = document.createElement("input");
  localFileInput.type = "file";
  localFileInput.multiple = true;
  localFileInput.style.display = "none";
  localFileInput.addEventListener("change", () => {
    if (localFileInput.files && localFileInput.files.length > 0) {
      addFilesToLocalDir(localFileInput.files);
      localFileInput.value = "";
    }
  });

  shadow.appendChild(styleEl);
  shadow.appendChild(root);
  shadow.appendChild(toastEl);
  shadow.appendChild(fileInput);
  shadow.appendChild(videoFileInput);
  shadow.appendChild(localFileInput);

  let toastTimer = null;
  function showToast(msg) {
    toastEl.textContent = msg;
    toastEl.classList.add("show");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => {
      toastEl.classList.remove("show");
    }, 2000);
  }

  function render() {
    root.innerHTML = "";
    const { meta } = state;

    if (meta.collapsed) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "collapsed-btn";
      btn.title = "展开常用图片、视频与文本素材箱";
      btn.textContent = `素材箱 ${meta.imageIds.length}/${meta.videoIds.length}/${meta.texts.length}`;
      btn.addEventListener("click", () => updateUiPref({ collapsed: false }));
      root.appendChild(btn);
      return;
    }

    const panel = document.createElement("div");
    panel.className = "panel";
    panel.tabIndex = -1;

    // 拖拽图片进入面板直接保存
    panel.addEventListener("dragover", (e) => {
      e.preventDefault();
      panel.classList.add("dragover");
    });
    panel.addEventListener("dragleave", () => {
      panel.classList.remove("dragover");
    });
    panel.addEventListener("drop", (e) => {
      e.preventDefault();
      panel.classList.remove("dragover");
      if (e.dataTransfer?.files?.length) {
        if (state.meta.activeTab === "local" && state.localDir.permission === "granted") {
          addFilesToLocalDir(e.dataTransfer.files);
        } else {
          handleFiles(e.dataTransfer.files);
        }
      }
    });

    // 在面板内按 Ctrl+V 直接粘贴图片（在本地文件夹页则写入 content 文件夹）
    panel.addEventListener("paste", (e) => {
      const activeEl = shadow.activeElement;
      const isTextField =
        activeEl &&
        (activeEl.tagName === "INPUT" || activeEl.tagName === "TEXTAREA");
      const items = Array.from(e.clipboardData?.items || []);
      const imgItems = items.filter((it) => it.type.startsWith("image/"));
      if (imgItems.length > 0 && !isTextField) {
        e.preventDefault();
        if (state.meta.activeTab === "local" && state.localDir.permission === "granted") {
          const files = imgItems
            .map((it, idx) => {
              const b = it.getAsFile();
              if (!b) return null;
              const ext = mimeToExt(b.type);
              return new File([b], `paste_${Date.now()}_${idx}.${ext}`, { type: b.type });
            })
            .filter(Boolean);
          if (files.length) addFilesToLocalDir(files);
        } else {
          imgItems.forEach((it) => {
            const blob = it.getAsFile();
            if (blob) addImageBlob(blob, `粘贴_${formatTime(Date.now())}`);
          });
        }
      }
    });

    // Header
    const header = document.createElement("div");
    header.className = "header";
    const title = document.createElement("div");
    title.className = "title";
    title.textContent = "🧰 常用素材箱";

    const collapseBtn = document.createElement("button");
    collapseBtn.type = "button";
    collapseBtn.className = "icon-btn";
    collapseBtn.textContent = "收起 ⟩";
    collapseBtn.title = "折叠素材箱";
    collapseBtn.addEventListener("click", () => updateUiPref({ collapsed: true }));

    header.appendChild(title);
    header.appendChild(collapseBtn);
    panel.appendChild(header);

    // Tabs
    const tabs = document.createElement("div");
    tabs.className = "tabs";

    const imgTabBtn = document.createElement("button");
    imgTabBtn.type = "button";
    imgTabBtn.className = `tab-btn${meta.activeTab === "images" ? " active" : ""}`;
    imgTabBtn.textContent = `🖼️图 ${meta.imageIds.length}`;
    imgTabBtn.title = `图片 (${meta.imageIds.length}/${meta.maxImages})`;
    imgTabBtn.addEventListener("click", () => updateUiPref({ activeTab: "images" }));

    const vidTabBtn = document.createElement("button");
    vidTabBtn.type = "button";
    vidTabBtn.className = `tab-btn${meta.activeTab === "videos" ? " active" : ""}`;
    vidTabBtn.textContent = `🎬视 ${meta.videoIds.length}`;
    vidTabBtn.title = `视频 (${meta.videoIds.length}/${meta.maxVideos})`;
    vidTabBtn.addEventListener("click", () => updateUiPref({ activeTab: "videos" }));

    const txtTabBtn = document.createElement("button");
    txtTabBtn.type = "button";
    txtTabBtn.className = `tab-btn${meta.activeTab === "texts" ? " active" : ""}`;
    txtTabBtn.textContent = `📝文 ${meta.texts.length}`;
    txtTabBtn.title = `文本 (${meta.texts.length}，不限)`;
    txtTabBtn.addEventListener("click", () => updateUiPref({ activeTab: "texts" }));

    const localTabBtn = document.createElement("button");
    localTabBtn.type = "button";
    localTabBtn.className = `tab-btn${meta.activeTab === "local" ? " active" : ""}`;
    localTabBtn.textContent = `📁目录 ${state.localDir.files.length}`;
    localTabBtn.title = "本地 content 文件夹（第三方下载文件自动同步显示）";
    localTabBtn.addEventListener("click", () => {
      updateUiPref({ activeTab: "local" });
      if (state.localDir.permission === "granted") {
        refreshLocalFiles(true);
      }
    });

    tabs.appendChild(imgTabBtn);
    tabs.appendChild(vidTabBtn);
    tabs.appendChild(txtTabBtn);
    tabs.appendChild(localTabBtn);
    panel.appendChild(tabs);

    if (meta.activeTab === "images") {
      renderImagesTab(panel);
    } else if (meta.activeTab === "videos") {
      renderVideosTab(panel);
    } else if (meta.activeTab === "local") {
      renderLocalDirTab(panel);
    } else {
      renderTextsTab(panel);
    }

    root.appendChild(panel);

    if (state.previewImageId && state.imagesMap.has(state.previewImageId)) {
      renderLightbox(state.imagesMap.get(state.previewImageId));
    } else if (state.previewVideoId && state.videosMap.has(state.previewVideoId)) {
      renderVideoLightbox(state.videosMap.get(state.previewVideoId));
    } else if (state.localDir.previewFileName) {
      const found = state.localDir.files.find(
        (f) => f.name === state.localDir.previewFileName
      );
      if (found) renderLocalFileLightbox(found);
    }
  }

  function renderImagesTab(panel) {
    const { meta } = state;

    const toolbar = document.createElement("div");
    toolbar.className = "toolbar";

    const addBtn = document.createElement("button");
    addBtn.type = "button";
    addBtn.className = "btn btn-primary";
    addBtn.textContent = "+ 添加图片";
    addBtn.addEventListener("click", () => fileInput.click());

    const pasteBtn = document.createElement("button");
    pasteBtn.type = "button";
    pasteBtn.className = "btn";
    pasteBtn.textContent = "📋 粘贴";
    pasteBtn.title = "从剪贴板粘贴图片（也可直接拖入图片或 Ctrl+V）";
    pasteBtn.addEventListener("click", pasteImageFromClipboardButton);

    const limitWrap = document.createElement("div");
    limitWrap.className = "limit-wrap";
    const limitLabel = document.createElement("span");
    limitLabel.textContent = "上限";
    limitLabel.title = "超出数量时按先进先出（FIFO）自动移除最旧图片";

    const limitInput = document.createElement("input");
    limitInput.type = "number";
    limitInput.min = String(MIN_MAX_ITEMS);
    limitInput.max = String(MAX_MAX_ITEMS);
    limitInput.value = String(meta.maxImages);
    limitInput.className = "limit-input";
    limitInput.title = "配置最多保存的图片张数（默认 30，超出先进先出）";

    const applyLimit = () => {
      const next = clampMaxCount(limitInput.value, DEFAULT_MAX_IMAGES);
      limitInput.value = String(next);
      if (next !== state.meta.maxImages) {
        setMaxImages(next);
      }
    };
    limitInput.addEventListener("change", applyLimit);
    limitInput.addEventListener("keydown", (e) => {
      if (e.key === "Enter") {
        e.preventDefault();
        applyLimit();
      }
    });

    limitWrap.appendChild(limitLabel);
    limitWrap.appendChild(limitInput);

    toolbar.appendChild(addBtn);
    toolbar.appendChild(pasteBtn);
    toolbar.appendChild(limitWrap);

    if (meta.imageIds.length > 0) {
      const clearBtn = document.createElement("button");
      clearBtn.type = "button";
      clearBtn.className = "btn btn-danger";
      clearBtn.textContent = "清空";
      clearBtn.addEventListener("click", () => {
        if (window.confirm(`确定清空全部 ${meta.imageIds.length} 张已存图片吗？`)) {
          clearAllImages();
        }
      });
      toolbar.appendChild(clearBtn);
    }

    panel.appendChild(toolbar);

    const body = document.createElement("div");
    body.className = "body";

    const hint = document.createElement("div");
    hint.className = "hint";
    hint.textContent = "点击图片即可复制；支持拖拽上传、Ctrl+V 粘贴，或在 Gemini 图片左上角点「📥存入」。超出上限按先进先出淘汰。";
    body.appendChild(hint);

    // 展示时最新在前（FIFO 淘汰最旧的 imageIds[0]）
    const orderedIds = [...meta.imageIds].reverse();

    if (orderedIds.length === 0) {
      const empty = document.createElement("div");
      empty.className = "empty";
      empty.textContent = "暂无已存图片\n可点击上方「+ 添加图片」、拖入图片、按 Ctrl+V，或在 Gemini 生成图上点击「📥存入」";
      empty.style.whiteSpace = "pre-line";
      body.appendChild(empty);
    } else {
      const grid = document.createElement("div");
      grid.className = "img-grid";

      for (const id of orderedIds) {
        const rec = state.imagesMap.get(id);
        if (!rec) continue;

        const card = document.createElement("div");
        card.className = "img-card";

        const thumbWrap = document.createElement("div");
        thumbWrap.className = "img-thumb-wrap";
        thumbWrap.title = `${rec.name || "图片"}\n点击直接复制到剪贴板`;
        thumbWrap.addEventListener("click", () => copyStoredImage(rec));

        const img = document.createElement("img");
        img.src = rec.dataUrl;
        img.alt = rec.name || "stash";
        img.loading = "lazy";
        thumbWrap.appendChild(img);

        if ((rec.mimeType || "").includes("gif")) {
          const badge = document.createElement("span");
          badge.className = "img-badge";
          badge.textContent = "GIF";
          thumbWrap.appendChild(badge);
        }

        const actions = document.createElement("div");
        actions.className = "img-actions";

        const copyBtn = document.createElement("button");
        copyBtn.type = "button";
        copyBtn.className = "btn copy-main";
        copyBtn.textContent = "📋 复制";
        copyBtn.addEventListener("click", () => copyStoredImage(rec));

        const previewBtn = document.createElement("button");
        previewBtn.type = "button";
        previewBtn.className = "btn";
        previewBtn.textContent = "🔍";
        previewBtn.title = "大图预览";
        previewBtn.addEventListener("click", () => {
          state.previewImageId = rec.id;
          render();
        });

        const delBtn = document.createElement("button");
        delBtn.type = "button";
        delBtn.className = "btn btn-danger";
        delBtn.textContent = "✕";
        delBtn.title = "删除";
        delBtn.addEventListener("click", () => deleteImage(rec.id));

        actions.appendChild(copyBtn);
        actions.appendChild(previewBtn);
        actions.appendChild(delBtn);

        card.appendChild(thumbWrap);
        card.appendChild(actions);
        grid.appendChild(card);
      }

      body.appendChild(grid);
    }

    panel.appendChild(body);
  }

  function renderVideosTab(panel) {
    const { meta } = state;

    const toolbar = document.createElement("div");
    toolbar.className = "toolbar";

    const addBtn = document.createElement("button");
    addBtn.type = "button";
    addBtn.className = "btn btn-primary";
    addBtn.textContent = "+ 添加视频";
    addBtn.addEventListener("click", () => videoFileInput.click());

    const limitWrap = document.createElement("div");
    limitWrap.className = "limit-wrap";
    const limitLabel = document.createElement("span");
    limitLabel.textContent = "上限";
    limitLabel.title = "超出数量时按先进先出（FIFO）自动移除最旧视频";

    const limitInput = document.createElement("input");
    limitInput.type = "number";
    limitInput.min = String(MIN_MAX_ITEMS);
    limitInput.max = String(MAX_MAX_ITEMS);
    limitInput.value = String(meta.maxVideos);
    limitInput.className = "limit-input";
    limitInput.title = "配置最多保存的视频数量（默认 30，超出先进先出）";

    const applyLimit = () => {
      const next = clampMaxCount(limitInput.value, DEFAULT_MAX_VIDEOS);
      limitInput.value = String(next);
      if (next !== state.meta.maxVideos) {
        setMaxVideos(next);
      }
    };
    limitInput.addEventListener("change", applyLimit);
    limitInput.addEventListener("keydown", (e) => {
      if (e.key === "Enter") {
        e.preventDefault();
        applyLimit();
      }
    });

    limitWrap.appendChild(limitLabel);
    limitWrap.appendChild(limitInput);

    toolbar.appendChild(addBtn);
    toolbar.appendChild(limitWrap);

    if (meta.videoIds.length > 0) {
      const clearBtn = document.createElement("button");
      clearBtn.type = "button";
      clearBtn.className = "btn btn-danger";
      clearBtn.textContent = "清空";
      clearBtn.addEventListener("click", () => {
        if (window.confirm(`确定清空全部 ${meta.videoIds.length} 个已存视频吗？`)) {
          clearAllVideos();
        }
      });
      toolbar.appendChild(clearBtn);
    }

    panel.appendChild(toolbar);

    const body = document.createElement("div");
    body.className = "body";

    const hint = document.createElement("div");
    hint.className = "hint";
    hint.textContent = "点「📋 复制」后可在 Gemini 对话框按 Ctrl+V 粘贴该视频；点击缩略图播放预览。超出上限按先进先出淘汰。";
    body.appendChild(hint);

    const orderedIds = [...meta.videoIds].reverse();

    if (orderedIds.length === 0) {
      const empty = document.createElement("div");
      empty.className = "empty";
      empty.textContent = "暂无已存视频\n可点击上方「+ 添加视频」、拖入视频文件，或在 Gemini 生成视频上点击「📥存入」";
      empty.style.whiteSpace = "pre-line";
      body.appendChild(empty);
    } else {
      const grid = document.createElement("div");
      grid.className = "img-grid";

      for (const id of orderedIds) {
        const rec = state.videosMap.get(id);
        if (!rec) continue;

        const card = document.createElement("div");
        card.className = "img-card";

        const thumbWrap = document.createElement("div");
        thumbWrap.className = "img-thumb-wrap";
        thumbWrap.title = `${rec.name || "视频"}\n点击播放预览`;
        thumbWrap.addEventListener("click", () => {
          state.previewVideoId = rec.id;
          render();
        });

        if (rec.thumbDataUrl) {
          const img = document.createElement("img");
          img.src = rec.thumbDataUrl;
          img.alt = rec.name || "video";
          img.loading = "lazy";
          thumbWrap.appendChild(img);
        } else {
          const ph = document.createElement("div");
          ph.className = "video-placeholder";
          ph.textContent = "🎬";
          thumbWrap.appendChild(ph);
        }

        const playIcon = document.createElement("div");
        playIcon.className = "video-play-icon";
        playIcon.textContent = "▶";
        thumbWrap.appendChild(playIcon);

        const dur = formatDuration(rec.duration);
        const sz = formatSize(rec.size);
        if (dur) {
          const badge = document.createElement("span");
          badge.className = "img-badge";
          badge.textContent = dur;
          thumbWrap.appendChild(badge);
        }
        if (sz) {
          const szBadge = document.createElement("span");
          szBadge.className = "img-badge-br";
          szBadge.textContent = sz;
          thumbWrap.appendChild(szBadge);
        }

        const actions = document.createElement("div");
        actions.className = "img-actions";

        const copyBtn = document.createElement("button");
        copyBtn.type = "button";
        copyBtn.className = "btn copy-main";
        copyBtn.textContent = "📋 复制";
        copyBtn.title = "复制视频（在 Gemini 输入框按 Ctrl+V 可直接粘贴该视频）";
        copyBtn.addEventListener("click", () => copyStoredVideo(rec));

        const dlBtn = document.createElement("button");
        dlBtn.type = "button";
        dlBtn.className = "btn";
        dlBtn.textContent = "⬇️";
        dlBtn.title = "下载原始视频文件";
        dlBtn.addEventListener("click", () => downloadStoredVideo(rec));

        const delBtn = document.createElement("button");
        delBtn.type = "button";
        delBtn.className = "btn btn-danger";
        delBtn.textContent = "✕";
        delBtn.title = "删除";
        delBtn.addEventListener("click", () => deleteVideo(rec.id));

        actions.appendChild(copyBtn);
        actions.appendChild(dlBtn);
        actions.appendChild(delBtn);

        card.appendChild(thumbWrap);
        card.appendChild(actions);
        grid.appendChild(card);
      }

      body.appendChild(grid);
    }

    panel.appendChild(body);
  }

  function renderLocalDirTab(panel) {
    const { localDir } = state;

    const toolbar = document.createElement("div");
    toolbar.className = "toolbar";

    if (localDir.permission === "granted" && localDir.handle) {
      const dirBadge = document.createElement("span");
      dirBadge.className = "dir-pill";
      dirBadge.textContent = `📂 ${localDir.handle.name}`;
      dirBadge.title = `当前已绑定文件夹：${localDir.handle.name}`;

      const addBtn = document.createElement("button");
      addBtn.type = "button";
      addBtn.className = "btn btn-primary";
      addBtn.textContent = "+ 添加文件";
      addBtn.addEventListener("click", () => localFileInput.click());

      const refreshBtn = document.createElement("button");
      refreshBtn.type = "button";
      refreshBtn.className = "btn";
      refreshBtn.textContent = "🔄";
      refreshBtn.title = "立即刷新文件夹（平时每 2.5 秒自动刷新）";
      refreshBtn.addEventListener("click", () => {
        refreshLocalFiles(false);
        showToast("已刷新文件夹");
      });

      const changeBtn = document.createElement("button");
      changeBtn.type = "button";
      changeBtn.className = "btn";
      changeBtn.textContent = "更换";
      changeBtn.title = "重新选择要监听的本地文件夹";
      changeBtn.addEventListener("click", pickLocalContentDir);

      toolbar.appendChild(dirBadge);
      toolbar.appendChild(addBtn);
      toolbar.appendChild(refreshBtn);
      toolbar.appendChild(changeBtn);
    } else if (localDir.permission === "prompt" && localDir.handle) {
      const authBtn = document.createElement("button");
      authBtn.type = "button";
      authBtn.className = "btn btn-primary";
      authBtn.textContent = `🔓 恢复访问「${localDir.handle.name}」`;
      authBtn.addEventListener("click", requestLocalDirPermission);

      const changeBtn = document.createElement("button");
      changeBtn.type = "button";
      changeBtn.className = "btn";
      changeBtn.textContent = "更换目录";
      changeBtn.addEventListener("click", pickLocalContentDir);

      toolbar.appendChild(authBtn);
      toolbar.appendChild(changeBtn);
    } else {
      const bindBtn = document.createElement("button");
      bindBtn.type = "button";
      bindBtn.className = "btn btn-primary";
      bindBtn.textContent = "📂 绑定 content 文件夹";
      bindBtn.addEventListener("click", pickLocalContentDir);
      toolbar.appendChild(bindBtn);
    }

    panel.appendChild(toolbar);

    const body = document.createElement("div");
    body.className = "body";

    if (localDir.permission !== "granted" || !localDir.handle) {
      const empty = document.createElement("div");
      empty.className = "empty";
      empty.style.whiteSpace = "pre-line";
      empty.textContent =
        localDir.permission === "prompt" && localDir.handle
          ? `浏览器重启后需要点击上方按钮一键确认权限，\n即可继续读取「${localDir.handle.name}」文件夹中的文件。`
          : "点击上方「📂 绑定 content 文件夹」选择本地 content 目录。\n绑定后，第三方软件下载到该目录的任意文件（图片/视频/文档/文本等）都会自动实时显示，支持复制、添加与删除。";
      body.appendChild(empty);
      panel.appendChild(body);
      return;
    }

    const hint = document.createElement("div");
    hint.className = "hint";
    hint.textContent =
      "自动实时同步目录最新文件；图片/文本直接复制内容，视频及其他文件点「📋」后在 Gemini 输入框 Ctrl+V 即可粘贴。支持拖入文件添加。";
    body.appendChild(hint);

    if (localDir.files.length > 0) {
      const searchWrap = document.createElement("div");
      searchWrap.className = "search-wrap";
      const searchInput = document.createElement("input");
      searchInput.type = "search";
      searchInput.className = "input";
      searchInput.placeholder = `搜索 ${localDir.handle.name} 中的文件（共 ${localDir.files.length} 个）...`;
      searchInput.value = localDir.search;
      searchInput.addEventListener("input", () => {
        state.localDir.search = searchInput.value;
        renderLocalFileList(listContainer);
      });
      searchWrap.appendChild(searchInput);
      body.appendChild(searchWrap);
    }

    const listContainer = document.createElement("div");
    body.appendChild(listContainer);
    renderLocalFileList(listContainer);

    panel.appendChild(body);
  }

  function renderLocalFileList(container) {
    container.innerHTML = "";
    const kw = state.localDir.search.trim().toLowerCase();
    const files = state.localDir.files.filter(
      (f) => !kw || f.name.toLowerCase().includes(kw)
    );

    if (files.length === 0) {
      const empty = document.createElement("div");
      empty.className = "empty";
      empty.textContent =
        state.localDir.files.length === 0
          ? "文件夹为空，第三方软件下载文件到这里或拖入文件后会自动显示"
          : "没有匹配的文件";
      container.appendChild(empty);
      return;
    }

    const list = document.createElement("div");
    list.className = "local-list";

    for (const item of files) {
      const card = document.createElement("div");
      card.className = "local-card";

      const thumb = document.createElement("div");
      thumb.className = "local-thumb";
      thumb.title =
        item.kind === "image" || item.kind === "video" || item.kind === "text"
          ? "点击预览"
          : item.name;
      if (item.kind === "image" && item.thumbUrl) {
        const img = document.createElement("img");
        img.src = item.thumbUrl;
        img.alt = item.name;
        img.loading = "lazy";
        thumb.appendChild(img);
      } else {
        thumb.textContent = getLocalFileIcon(item.kind, item.ext);
      }
      thumb.addEventListener("click", () => {
        if (item.kind === "image" || item.kind === "video" || item.kind === "text") {
          state.localDir.previewFileName = item.name;
          render();
        } else {
          copyLocalFile(item, true);
        }
      });

      const info = document.createElement("div");
      info.className = "local-info";
      info.title = item.name;
      info.addEventListener("click", () => copyLocalFile(item, false));

      const nameEl = document.createElement("div");
      nameEl.className = "local-name";
      nameEl.textContent = item.name;

      const metaEl = document.createElement("div");
      metaEl.className = "local-meta";
      const parts = [];
      if (item.ext) parts.push(item.ext.toUpperCase());
      const sz = formatSize(item.size);
      if (sz) parts.push(sz);
      parts.push(formatTime(item.lastModified));
      metaEl.textContent = parts.join(" · ");

      info.appendChild(nameEl);
      info.appendChild(metaEl);

      const actions = document.createElement("div");
      actions.className = "local-actions";

      const copyBtn = document.createElement("button");
      copyBtn.type = "button";
      copyBtn.className = "btn btn-primary";
      copyBtn.textContent = "📋";
      copyBtn.title =
        item.kind === "image"
          ? "复制图片到剪贴板"
          : item.kind === "text"
            ? "复制文本内容到剪贴板"
            : "复制文件（在 Gemini 输入框 Ctrl+V 粘贴）";
      copyBtn.addEventListener("click", () => copyLocalFile(item, false));

      if (item.kind === "text") {
        const attachBtn = document.createElement("button");
        attachBtn.type = "button";
        attachBtn.className = "btn";
        attachBtn.textContent = "📎";
        attachBtn.title = "作为文件复制（在 Gemini 输入框 Ctrl+V 以附件粘贴）";
        attachBtn.addEventListener("click", () => copyLocalFile(item, true));
        actions.appendChild(copyBtn);
        actions.appendChild(attachBtn);
      } else {
        actions.appendChild(copyBtn);
      }

      const delBtn = document.createElement("button");
      delBtn.type = "button";
      delBtn.className = "btn btn-danger";
      delBtn.textContent = "✕";
      delBtn.title = "从本地文件夹删除";
      delBtn.addEventListener("click", () => deleteLocalFile(item.name));
      actions.appendChild(delBtn);

      card.appendChild(thumb);
      card.appendChild(info);
      card.appendChild(actions);
      list.appendChild(card);
    }

    container.appendChild(list);
  }

  function renderLocalFileLightbox(item) {
    revokeVideoPreviewUrl();

    const closeLightbox = () => {
      revokeVideoPreviewUrl();
      state.localDir.previewFileName = null;
      render();
    };

    const lb = document.createElement("div");
    lb.className = "lightbox";
    lb.addEventListener("click", (e) => {
      if (e.target === lb) closeLightbox();
    });

    const inner = document.createElement("div");
    inner.className = "lightbox-inner";

    const bar = document.createElement("div");
    bar.className = "lightbox-bar";

    const copyBtn = document.createElement("button");
    copyBtn.type = "button";
    copyBtn.className = "btn btn-primary";
    copyBtn.textContent =
      item.kind === "image"
        ? "📋 复制图片"
        : item.kind === "text"
          ? "📋 复制文本"
          : "📋 复制视频";
    copyBtn.addEventListener("click", () => copyLocalFile(item, false));

    const closeBtn = document.createElement("button");
    closeBtn.type = "button";
    closeBtn.className = "btn";
    closeBtn.textContent = "关闭";
    closeBtn.addEventListener("click", closeLightbox);

    if (item.kind === "image" && item.thumbUrl) {
      const img = document.createElement("img");
      img.src = item.thumbUrl;
      img.alt = item.name;
      inner.appendChild(img);
    } else if (item.kind === "video") {
      const videoEl = document.createElement("video");
      videoEl.controls = true;
      videoEl.autoplay = true;
      videoEl.loop = true;
      videoEl.playsInline = true;
      inner.appendChild(videoEl);

      getLocalFileObject(item.name).then((file) => {
        if (!file || state.localDir.previewFileName !== item.name) return;
        const url = URL.createObjectURL(file);
        activeVideoPreviewUrl = url;
        videoEl.src = url;
      });
    } else if (item.kind === "text") {
      const pre = document.createElement("div");
      pre.className = "lightbox-text";
      pre.textContent = "加载中...";
      inner.appendChild(pre);

      getLocalFileObject(item.name).then(async (file) => {
        if (!file || state.localDir.previewFileName !== item.name) return;
        const text = await file.text();
        pre.textContent = text;
      });
    }

    bar.appendChild(copyBtn);
    bar.appendChild(closeBtn);
    inner.appendChild(bar);
    lb.appendChild(inner);
    root.appendChild(lb);
  }

  function renderTextsTab(panel) {
    const { meta } = state;
    const body = document.createElement("div");
    body.className = "body";

    const editingItem = state.editingTextId
      ? meta.texts.find((t) => t.id === state.editingTextId)
      : null;

    // 编辑器
    const editor = document.createElement("div");
    editor.className = "text-editor";

    const titleInput = document.createElement("input");
    titleInput.type = "text";
    titleInput.className = "input";
    titleInput.placeholder = "标题 / 标签（可选，例如：赛博朋克画风）";
    titleInput.value = editingItem ? editingItem.title || "" : state.draftTitle;
    titleInput.addEventListener("input", () => {
      if (!editingItem) state.draftTitle = titleInput.value;
    });

    const contentArea = document.createElement("textarea");
    contentArea.className = "textarea";
    contentArea.placeholder = "输入常用提示词或文本（数量不限，Ctrl+Enter 快速保存）";
    contentArea.value = editingItem ? editingItem.content || "" : state.draftContent;
    contentArea.addEventListener("input", () => {
      if (!editingItem) state.draftContent = contentArea.value;
    });

    const doSave = async () => {
      const ok = await saveTextItem(
        titleInput.value,
        contentArea.value,
        editingItem ? editingItem.id : null
      );
      if (ok) {
        state.draftTitle = "";
        state.draftContent = "";
        titleInput.value = "";
        contentArea.value = "";
      }
    };

    contentArea.addEventListener("keydown", (e) => {
      if ((e.ctrlKey || e.metaKey) && e.key === "Enter") {
        e.preventDefault();
        doSave();
      }
    });

    const editorActions = document.createElement("div");
    editorActions.className = "editor-actions";

    if (editingItem) {
      const cancelBtn = document.createElement("button");
      cancelBtn.type = "button";
      cancelBtn.className = "btn";
      cancelBtn.textContent = "取消编辑";
      cancelBtn.addEventListener("click", () => {
        state.editingTextId = null;
        render();
      });
      editorActions.appendChild(cancelBtn);
    }

    const saveBtn = document.createElement("button");
    saveBtn.type = "button";
    saveBtn.className = "btn btn-primary";
    saveBtn.textContent = editingItem ? "保存修改" : "+ 保存文本";
    saveBtn.addEventListener("click", doSave);
    editorActions.appendChild(saveBtn);

    editor.appendChild(titleInput);
    editor.appendChild(contentArea);
    editor.appendChild(editorActions);
    body.appendChild(editor);

    // 搜索过滤（当有多条文本时非常方便）
    if (meta.texts.length > 0) {
      const searchWrap = document.createElement("div");
      searchWrap.className = "search-wrap";
      const searchInput = document.createElement("input");
      searchInput.type = "search";
      searchInput.className = "input";
      searchInput.placeholder = `搜索已存文本（共 ${meta.texts.length} 条，数量不限）...`;
      searchInput.value = state.textSearch;
      searchInput.addEventListener("input", () => {
        state.textSearch = searchInput.value;
        renderTextList(listContainer);
      });
      searchWrap.appendChild(searchInput);
      body.appendChild(searchWrap);
    }

    const listContainer = document.createElement("div");
    body.appendChild(listContainer);
    renderTextList(listContainer);

    panel.appendChild(body);
  }

  function renderTextList(container) {
    container.innerHTML = "";
    const kw = state.textSearch.trim().toLowerCase();
    const items = state.meta.texts.filter((t) => {
      if (!kw) return true;
      return (
        (t.title || "").toLowerCase().includes(kw) ||
        (t.content || "").toLowerCase().includes(kw)
      );
    });

    if (items.length === 0) {
      const empty = document.createElement("div");
      empty.className = "empty";
      empty.textContent = state.meta.texts.length === 0
        ? "暂无已存文本，在上方输入常用提示词并保存即可"
        : "没有匹配的文本";
      container.appendChild(empty);
      return;
    }

    const list = document.createElement("div");
    list.className = "text-list";

    for (const item of items) {
      const card = document.createElement("div");
      card.className = "text-card";

      const head = document.createElement("div");
      head.className = "text-card-head";

      const titleEl = document.createElement("div");
      titleEl.className = "text-card-title";
      titleEl.textContent = item.title || "未命名文本";

      const timeEl = document.createElement("div");
      timeEl.className = "text-card-time";
      timeEl.textContent = formatTime(item.updatedAt || item.createdAt);

      head.appendChild(titleEl);
      head.appendChild(timeEl);

      const contentEl = document.createElement("div");
      contentEl.className = "text-card-content";
      contentEl.textContent = item.content;
      contentEl.title = "点击直接复制";
      contentEl.addEventListener("click", () => copyStoredText(item.content));

      const actions = document.createElement("div");
      actions.className = "text-card-actions";

      const copyBtn = document.createElement("button");
      copyBtn.type = "button";
      copyBtn.className = "btn btn-primary";
      copyBtn.textContent = "📋 复制";
      copyBtn.addEventListener("click", () => copyStoredText(item.content));

      const editBtn = document.createElement("button");
      editBtn.type = "button";
      editBtn.className = "btn";
      editBtn.textContent = "编辑";
      editBtn.addEventListener("click", () => {
        state.editingTextId = item.id;
        render();
      });

      const delBtn = document.createElement("button");
      delBtn.type = "button";
      delBtn.className = "btn btn-danger";
      delBtn.textContent = "删除";
      delBtn.addEventListener("click", () => deleteTextItem(item.id));

      actions.appendChild(copyBtn);
      actions.appendChild(editBtn);
      actions.appendChild(delBtn);

      card.appendChild(head);
      card.appendChild(contentEl);
      card.appendChild(actions);
      list.appendChild(card);
    }

    container.appendChild(list);
  }

  function renderLightbox(record) {
    const lb = document.createElement("div");
    lb.className = "lightbox";
    lb.addEventListener("click", (e) => {
      if (e.target === lb) {
        state.previewImageId = null;
        render();
      }
    });

    const inner = document.createElement("div");
    inner.className = "lightbox-inner";

    const img = document.createElement("img");
    img.src = record.dataUrl;
    img.alt = record.name || "preview";

    const bar = document.createElement("div");
    bar.className = "lightbox-bar";

    const copyBtn = document.createElement("button");
    copyBtn.type = "button";
    copyBtn.className = "btn btn-primary";
    copyBtn.textContent = "📋 复制图片";
    copyBtn.addEventListener("click", () => copyStoredImage(record));

    const dlBtn = document.createElement("button");
    dlBtn.type = "button";
    dlBtn.className = "btn";
    dlBtn.textContent = "⬇️ 下载";
    dlBtn.addEventListener("click", () => downloadStoredImage(record));

    const closeBtn = document.createElement("button");
    closeBtn.type = "button";
    closeBtn.className = "btn";
    closeBtn.textContent = "关闭";
    closeBtn.addEventListener("click", () => {
      state.previewImageId = null;
      render();
    });

    bar.appendChild(copyBtn);
    bar.appendChild(dlBtn);
    bar.appendChild(closeBtn);

    inner.appendChild(img);
    inner.appendChild(bar);
    lb.appendChild(inner);
    root.appendChild(lb);
  }

  function renderVideoLightbox(record) {
    revokeVideoPreviewUrl();

    const closeLightbox = () => {
      revokeVideoPreviewUrl();
      state.previewVideoId = null;
      render();
    };

    const lb = document.createElement("div");
    lb.className = "lightbox";
    lb.addEventListener("click", (e) => {
      if (e.target === lb) closeLightbox();
    });

    const inner = document.createElement("div");
    inner.className = "lightbox-inner";

    const videoEl = document.createElement("video");
    videoEl.controls = true;
    videoEl.autoplay = true;
    videoEl.loop = true;
    videoEl.playsInline = true;
    if (record.thumbDataUrl) {
      videoEl.poster = record.thumbDataUrl;
    }

    const bar = document.createElement("div");
    bar.className = "lightbox-bar";

    const copyVideoBtn = document.createElement("button");
    copyVideoBtn.type = "button";
    copyVideoBtn.className = "btn btn-primary";
    copyVideoBtn.textContent = "📋 复制视频";
    copyVideoBtn.addEventListener("click", () => copyStoredVideo(record));

    const copyFrameBtn = document.createElement("button");
    copyFrameBtn.type = "button";
    copyFrameBtn.className = "btn";
    copyFrameBtn.textContent = "🖼️ 复制当前画面";
    copyFrameBtn.addEventListener("click", () => copyStoredVideoFrame(record, videoEl));

    const dlBtn = document.createElement("button");
    dlBtn.type = "button";
    dlBtn.className = "btn";
    dlBtn.textContent = "⬇️ 下载视频";
    dlBtn.addEventListener("click", () => downloadStoredVideo(record));

    const closeBtn = document.createElement("button");
    closeBtn.type = "button";
    closeBtn.className = "btn";
    closeBtn.textContent = "关闭";
    closeBtn.addEventListener("click", closeLightbox);

    bar.appendChild(copyVideoBtn);
    bar.appendChild(copyFrameBtn);
    bar.appendChild(dlBtn);
    bar.appendChild(closeBtn);

    inner.appendChild(videoEl);
    inner.appendChild(bar);
    lb.appendChild(inner);
    root.appendChild(lb);

    idbGetVideo(record.id)
      .then((blob) => {
        if (!blob || state.previewVideoId !== record.id) return;
        const url = URL.createObjectURL(blob);
        activeVideoPreviewUrl = url;
        videoEl.src = url;
      })
      .catch((err) => {
        console.warn("[素材箱] 加载预览视频失败:", err);
        showToast("加载视频失败");
      });
  }

  // ============== 跨标签页实时同步 & 启动 ==============

  if (chrome?.storage?.onChanged) {
    chrome.storage.onChanged.addListener((changes, areaName) => {
      if (areaName !== "local") return;
      const relevant = Object.keys(changes).some(
        (k) =>
          k === META_KEY ||
          k.startsWith(IMG_KEY_PREFIX) ||
          k.startsWith(VID_KEY_PREFIX)
      );
      if (!relevant) return;
      loadAllFromStorage().then(render);
    });
  }

  function mount() {
    if (!document.getElementById(host.id)) {
      (document.documentElement || document.body).appendChild(host);
    }
    Promise.all([loadAllFromStorage(), initLocalDirHandle()]).then(render);
  }

  // 定时自动刷新 content 文件夹（第三方软件下载文件后约 2.5 秒内自动出现）
  setInterval(() => {
    if (
      !document.hidden &&
      !state.meta.collapsed &&
      state.meta.activeTab === "local" &&
      state.localDir.permission === "granted"
    ) {
      refreshLocalFiles(true);
    }
  }, 2500);

  window.addEventListener("focus", () => {
    if (!state.meta.collapsed && state.localDir.permission === "granted") {
      refreshLocalFiles(true);
    }
  });

  window.__geminiFastDlStash = {
    addImageBlob,
    addVideoBlob,
    saveTextItem,
    openPanel: () => updateUiPref({ collapsed: false }),
  };

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", mount, { once: true });
  } else {
    mount();
  }
})();
