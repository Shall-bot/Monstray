// Monstray Figma Bridge - Main Script (1:1 Export)
figma.showUI(__html__, { width: 320, height: 420, themeColors: true });

function sanitizeFileName(name) {
  const cleaned = (name || "layer")
    .replace(/[<>:"/\\|?*\x00-\x1F]/g, "_")
    .replace(/\s+/g, "_")
    .replace(/^_+|_+$/g, "");
  return cleaned || "layer";
}

function getSingleImagePaintHash(node) {
  if (!("fills" in node) || !Array.isArray(node.fills)) return null;
  const visibleFills = node.fills.filter((f) => f && f.visible !== false);
  if (visibleFills.length !== 1) return null;
  const fill = visibleFills[0];
  if (fill.type === "IMAGE" && fill.imageHash) {
    // If the node has children or strokes/effects that user wants composited, only use raw image if it has no children
    if ("children" in node && node.children && node.children.length > 0) {
      return null;
    }
    return fill.imageHash;
  }
  return null;
}

function detectImageMimeAndExt(bytes) {
  if (bytes.length >= 8 &&
      bytes[0] === 0x89 && bytes[1] === 0x50 && bytes[2] === 0x4E && bytes[3] === 0x47) {
    return { mime: "image/png", ext: "png" };
  }
  if (bytes.length >= 3 &&
      bytes[0] === 0xFF && bytes[1] === 0xD8 && bytes[2] === 0xFF) {
    return { mime: "image/jpeg", ext: "jpg" };
  }
  if (bytes.length >= 12 &&
      bytes[0] === 0x52 && bytes[1] === 0x49 && bytes[2] === 0x46 && bytes[3] === 0x46 &&
      bytes[8] === 0x57 && bytes[9] === 0x45 && bytes[10] === 0x42 && bytes[11] === 0x50) {
    return { mime: "image/webp", ext: "webp" };
  }
  if (bytes.length >= 6 &&
      bytes[0] === 0x47 && bytes[1] === 0x49 && bytes[2] === 0x46) {
    return { mime: "image/gif", ext: "gif" };
  }
  return { mime: "application/octet-stream", ext: "bin" };
}

function isPureVectorNode(node) {
  const vectorTypes = new Set([
    "VECTOR",
    "BOOLEAN_OPERATION",
    "STAR",
    "LINE",
    "ELLIPSE",
    "POLYGON"
  ]);
  return vectorTypes.has(node.type);
}

async function exportNode1to1(node, usedNames) {
  const baseName = sanitizeFileName(node.name);
  let bytes;
  let mime;
  let ext;
  let modeLabel;
  let previewBytes = null;

  const imgHash = getSingleImagePaintHash(node);
  if (imgHash) {
    const img = figma.getImageByHash(imgHash);
    if (img) {
      bytes = await img.getBytesAsync();
      const detected = detectImageMimeAndExt(bytes);
      mime = detected.mime;
      ext = detected.ext;
      modeLabel = "ORIGINAL 1:1";
      previewBytes = bytes;
    }
  }

  if (!bytes) {
    if (isPureVectorNode(node)) {
      bytes = await node.exportAsync({ format: "SVG" });
      mime = "image/svg+xml";
      ext = "svg";
      modeLabel = "SVG VECTOR";
      previewBytes = await node.exportAsync({
        format: "PNG",
        constraint: { type: "SCALE", value: 1 }
      });
    } else {
      bytes = await node.exportAsync({
        format: "PNG",
        constraint: { type: "SCALE", value: 1 }
      });
      mime = "image/png";
      ext = "png";
      modeLabel = "PNG 1x";
      previewBytes = bytes;
    }
  }

  let fileName = `${baseName}.${ext}`;
  let counter = 2;
  while (usedNames.has(fileName.toLowerCase())) {
    fileName = `${baseName}_${counter}.${ext}`;
    counter++;
  }
  usedNames.add(fileName.toLowerCase());

  return {
    id: node.id,
    name: node.name,
    fileName,
    mime,
    ext,
    modeLabel,
    width: Math.round(node.width || 0),
    height: Math.round(node.height || 0),
    bytes,
    previewBytes
  };
}

let exportToken = 0;

async function syncSelection() {
  const currentToken = ++exportToken;
  const selection = figma.currentPage.selection;

  if (!selection || selection.length === 0) {
    figma.ui.postMessage({ type: "selection-empty" });
    return;
  }

  figma.ui.postMessage({
    type: "selection-loading",
    count: selection.length
  });

  const usedNames = new Set();
  const items = [];

  for (const node of selection) {
    if (currentToken !== exportToken) return;
    try {
      const exported = await exportNode1to1(node, usedNames);
      items.push(exported);
    } catch (err) {
      items.push({
        id: node.id,
        name: node.name,
        error: String(err && err.message ? err.message : err)
      });
    }
  }

  if (currentToken !== exportToken) return;
  figma.ui.postMessage({
    type: "selection-ready",
    items
  });
}

figma.on("selectionchange", () => {
  syncSelection();
});

figma.ui.onmessage = async (msg) => {
  if (!msg || !msg.type) return;
  if (msg.type === "refresh") {
    await syncSelection();
  } else if (msg.type === "override-format") {
    // Allows user to force PNG 1x or SVG export for current selection
    const format = msg.format;
    const selection = figma.currentPage.selection;
    if (!selection || selection.length === 0) return;

    const usedNames = new Set();
    const items = [];
    for (const node of selection) {
      try {
        const baseName = sanitizeFileName(node.name);
        let bytes, mime, ext, modeLabel, previewBytes;
        if (format === "SVG") {
          bytes = await node.exportAsync({ format: "SVG" });
          mime = "image/svg+xml";
          ext = "svg";
          modeLabel = "SVG VECTOR";
          previewBytes = await node.exportAsync({ format: "PNG", constraint: { type: "SCALE", value: 1 } });
        } else {
          bytes = await node.exportAsync({ format: "PNG", constraint: { type: "SCALE", value: 1 } });
          mime = "image/png";
          ext = "png";
          modeLabel = "PNG 1x";
          previewBytes = bytes;
        }
        let fileName = `${baseName}.${ext}`;
        let counter = 2;
        while (usedNames.has(fileName.toLowerCase())) {
          fileName = `${baseName}_${counter}.${ext}`;
          counter++;
        }
        usedNames.add(fileName.toLowerCase());
        items.push({
          id: node.id,
          name: node.name,
          fileName,
          mime,
          ext,
          modeLabel,
          width: Math.round(node.width || 0),
          height: Math.round(node.height || 0),
          bytes,
          previewBytes
        });
      } catch (err) {
        items.push({ id: node.id, name: node.name, error: String(err) });
      }
    }
    figma.ui.postMessage({ type: "selection-ready", items });
  }
};

syncSelection();
