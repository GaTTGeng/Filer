export interface CapturePageScreenshotOptions {
  filename?: string;
  maxWidth?: number;
  maxBytes?: number;
  timeoutMs?: number;
}

const DEFAULT_FILENAME = '当前页面截图.png';
const DEFAULT_MAX_WIDTH = 1440;
const DEFAULT_MAX_BYTES = 900 * 1024;
const DEFAULT_TIMEOUT_MS = 2500;

function bytesToBase64(bytes: Uint8Array): string {
  let binary = '';
  const chunkSize = 0x8000;
  for (let i = 0; i < bytes.length; i += chunkSize) {
    const chunk = bytes.subarray(i, i + chunkSize);
    binary += String.fromCharCode(...chunk);
  }
  return btoa(binary);
}

function collectDocumentCss(): string {
  const chunks: string[] = [];

  for (const sheet of Array.from(document.styleSheets)) {
    try {
      const rules = sheet.cssRules;
      if (!rules) continue;
      for (const rule of Array.from(rules)) {
        chunks.push(rule.cssText);
      }
    } catch {
      // Skip cross-origin stylesheets that cannot be read.
    }
  }

  // Ensure Tailwind v4 custom properties on :root resolve inside SVG foreignObject.
  try {
    const rootStyle = window.getComputedStyle(document.documentElement);
    const customVars: string[] = [];
    for (let i = 0; i < rootStyle.length; i++) {
      const prop = rootStyle[i];
      if (prop.startsWith('--')) {
        const val = rootStyle.getPropertyValue(prop);
        if (val) {
          customVars.push(`${prop}:${val};`);
        }
      }
    }
    if (customVars.length > 0) {
      chunks.push(`:root{${customVars.join('')}}`);
    }
  } catch {
    // Ignore computed style errors in non-browser test environments.
  }

  return chunks.join('\n').replace(/\]\]>/g, ']]]]><![CDATA[>');
}

function inlineImageToDataUrl(img: HTMLImageElement): string | null {
  if (!img.complete || img.naturalWidth <= 0 || img.naturalHeight <= 0) {
    return null;
  }
  try {
    const canvas = document.createElement('canvas');
    canvas.width = img.naturalWidth;
    canvas.height = img.naturalHeight;
    const ctx = canvas.getContext('2d');
    if (!ctx) return null;
    ctx.drawImage(img, 0, 0);
    return canvas.toDataURL('image/png');
  } catch {
    return null;
  }
}

function cloneBodyForScreenshot(width: number, height: number): HTMLElement {
  const clone = document.body.cloneNode(true) as HTMLElement;

  // Strip executable/non-visual tags and explicitly ignored overlays.
  for (const el of Array.from(
    clone.querySelectorAll('script, noscript, style, link, [data-screenshot-ignore="true"]')
  )) {
    el.remove();
  }

  // Synchronize live form control values from the real DOM to the cloned tree.
  const origInputs = Array.from(document.body.querySelectorAll('input, textarea, select'));
  const cloneInputs = Array.from(clone.querySelectorAll('input, textarea, select'));
  const formCount = Math.min(origInputs.length, cloneInputs.length);
  for (let i = 0; i < formCount; i++) {
    const orig = origInputs[i];
    const target = cloneInputs[i];
    if (orig instanceof HTMLInputElement && target instanceof HTMLInputElement) {
      if (orig.type === 'checkbox' || orig.type === 'radio') {
        if (orig.checked) target.setAttribute('checked', 'checked');
        else target.removeAttribute('checked');
      } else {
        target.setAttribute('value', orig.value);
      }
    } else if (orig instanceof HTMLTextAreaElement && target instanceof HTMLTextAreaElement) {
      target.textContent = orig.value;
    } else if (orig instanceof HTMLSelectElement && target instanceof HTMLSelectElement) {
      const origOpts = Array.from(orig.options);
      const targetOpts = Array.from(target.options);
      for (let j = 0; j < Math.min(origOpts.length, targetOpts.length); j++) {
        if (origOpts[j].selected) targetOpts[j].setAttribute('selected', 'selected');
        else targetOpts[j].removeAttribute('selected');
      }
    }
  }

  // Inline loaded images so SVG-as-image doesn't drop blob/external URLs or taint canvas.
  const origImgs = Array.from(document.body.querySelectorAll('img'));
  const cloneImgs = Array.from(clone.querySelectorAll('img'));
  const imgCount = Math.min(origImgs.length, cloneImgs.length);
  for (let i = 0; i < imgCount; i++) {
    const orig = origImgs[i];
    const target = cloneImgs[i];
    const src = target.getAttribute('src') ?? '';
    if (src.startsWith('data:')) continue;
    const dataUrl = inlineImageToDataUrl(orig);
    if (dataUrl) {
      target.setAttribute('src', dataUrl);
      target.removeAttribute('srcset');
    } else {
      target.removeAttribute('src');
      target.removeAttribute('srcset');
    }
  }

  // Snapshot live <canvas> elements as inline <img> tags.
  const origCanvases = Array.from(document.body.querySelectorAll('canvas'));
  const cloneCanvases = Array.from(clone.querySelectorAll('canvas'));
  const canvasCount = Math.min(origCanvases.length, cloneCanvases.length);
  for (let i = 0; i < canvasCount; i++) {
    const orig = origCanvases[i];
    const target = cloneCanvases[i];
    try {
      const dataUrl = orig.toDataURL('image/png');
      const replacement = document.createElement('img');
      replacement.setAttribute('src', dataUrl);
      replacement.setAttribute('class', target.getAttribute('class') ?? '');
      replacement.setAttribute(
        'style',
        `${target.getAttribute('style') ?? ''};width:${orig.clientWidth || orig.width}px;height:${orig.clientHeight || orig.height}px;`
      );
      target.replaceWith(replacement);
    } catch {
      // Leave canvas empty if tainted.
    }
  }

  const bodyComputed = window.getComputedStyle(document.body);
  clone.style.margin = '0';
  clone.style.width = `${width}px`;
  clone.style.height = `${height}px`;
  clone.style.overflow = 'hidden';
  if (!clone.style.backgroundColor && bodyComputed.backgroundColor) {
    clone.style.backgroundColor = bodyComputed.backgroundColor;
  }

  return clone;
}

function resolveBackgroundColor(): string {
  const bodyBg = window.getComputedStyle(document.body).backgroundColor;
  if (bodyBg && bodyBg !== 'rgba(0, 0, 0, 0)' && bodyBg !== 'transparent') {
    return bodyBg;
  }
  const htmlBg = window.getComputedStyle(document.documentElement).backgroundColor;
  if (htmlBg && htmlBg !== 'rgba(0, 0, 0, 0)' && htmlBg !== 'transparent') {
    return htmlBg;
  }
  return document.documentElement.classList.contains('dark') ? '#141517' : '#ffffff';
}

function loadImage(src: string, timeoutMs: number): Promise<HTMLImageElement> {
  return new Promise((resolve, reject) => {
    const img = new Image();
    let settled = false;
    const timer = window.setTimeout(() => {
      if (settled) return;
      settled = true;
      reject(new Error('Screenshot image load timed out'));
    }, timeoutMs);

    img.onload = () => {
      if (settled) return;
      settled = true;
      window.clearTimeout(timer);
      resolve(img);
    };
    img.onerror = () => {
      if (settled) return;
      settled = true;
      window.clearTimeout(timer);
      reject(new Error('Screenshot image failed to load'));
    };
    img.src = src;
  });
}

function canvasToPngBlob(canvas: HTMLCanvasElement): Promise<Blob | null> {
  return new Promise((resolve) => {
    try {
      canvas.toBlob((blob) => resolve(blob), 'image/png');
    } catch {
      resolve(null);
    }
  });
}

/**
 * Captures a PNG screenshot of the current viewport entirely in the frontend.
 * Returns null gracefully in unsupported/headless environments so callers never block.
 */
export async function capturePageScreenshot(
  options: CapturePageScreenshotOptions = {}
): Promise<File | null> {
  if (typeof window === 'undefined' || typeof document === 'undefined' || !document.body) {
    return null;
  }

  const width = Math.round(window.innerWidth);
  const height = Math.round(window.innerHeight);
  if (width <= 0 || height <= 0) {
    return null;
  }

  const filename = options.filename ?? DEFAULT_FILENAME;
  const maxWidth = options.maxWidth ?? DEFAULT_MAX_WIDTH;
  const maxBytes = options.maxBytes ?? DEFAULT_MAX_BYTES;
  const timeoutMs = options.timeoutMs ?? DEFAULT_TIMEOUT_MS;

  try {
    const css = collectDocumentCss();
    const clonedBody = cloneBodyForScreenshot(width, height);

    const wrapper = document.createElementNS('http://www.w3.org/1999/xhtml', 'div');
    wrapper.setAttribute('class', document.documentElement.className);
    const htmlStyle = document.documentElement.getAttribute('style');
    wrapper.setAttribute(
      'style',
      `${htmlStyle ? `${htmlStyle};` : ''}width:${width}px;height:${height}px;overflow:hidden;`
    );
    wrapper.appendChild(clonedBody);

    const serializedBody = new XMLSerializer().serializeToString(wrapper);
    const svg = [
      `<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}" viewBox="0 0 ${width} ${height}">`,
      `<style><![CDATA[${css}]]></style>`,
      `<foreignObject x="0" y="0" width="100%" height="100%">${serializedBody}</foreignObject>`,
      '</svg>',
    ].join('');

    const svgBytes = new TextEncoder().encode(svg);
    const svgDataUrl = `data:image/svg+xml;base64,${bytesToBase64(svgBytes)}`;
    const image = await loadImage(svgDataUrl, timeoutMs);

    const bgColor = resolveBackgroundColor();
    let scale = Math.min(1, maxWidth / width);
    let blob: Blob | null = null;

    for (let attempt = 0; attempt < 4; attempt++) {
      const targetWidth = Math.max(1, Math.round(width * scale));
      const targetHeight = Math.max(1, Math.round(height * scale));
      const canvas = document.createElement('canvas');
      canvas.width = targetWidth;
      canvas.height = targetHeight;
      const ctx = canvas.getContext('2d');
      if (!ctx) return null;

      ctx.fillStyle = bgColor;
      ctx.fillRect(0, 0, targetWidth, targetHeight);
      ctx.drawImage(image, 0, 0, targetWidth, targetHeight);

      blob = await canvasToPngBlob(canvas);
      if (!blob) return null;
      if (blob.size <= maxBytes) break;
      scale *= 0.75;
    }

    if (!blob || blob.size === 0 || blob.size > 1024 * 1024) {
      return null;
    }

    return new File([blob], filename, {
      type: 'image/png',
      lastModified: Date.now(),
    });
  } catch {
    return null;
  }
}
