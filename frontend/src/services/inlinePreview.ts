import { useEffect, useState } from 'react';
import type { FileNode, FilePreviewKind, StorageAddress, StorageVolume } from '../types';
import { filerApi } from './filerApi';

interface Content {
  kind: FilePreviewKind;
  streamId?: string;
  imageUrl?: string;
  imageDimensions?: string;
  textContent?: string;
}

interface Request {
  owners: number;
  controller: AbortController;
  result: Promise<Content | null>;
  streamId?: string;
}

const pending = new Map<string, Request>();
const cache = new Map<string, { expires: number; content: Content }>();
const volumeKeys = new WeakMap<StorageVolume, number>();
let nextVolumeKey = 0;

// Bound both remote I/O and outstanding bridge messages while scrolling.
const queue = new Set<() => void>();
let thumbnailCount = 0;

function thumbnail(address: StorageAddress, signal: AbortSignal): Promise<Content | null> {
  return new Promise((resolve, reject) => {
    const abort = () => {
      queue.delete(start);
      resolve(null);
    };
    const start = () => {
      queue.delete(start);
      signal.removeEventListener('abort', abort);
      thumbnailCount++;
      filerApi.storage.getThumbnail(address, signal)
        .then((result) => resolve(result ? {
          kind: 'image',
          imageUrl: `data:image/jpeg;base64,${result.jpeg}`,
          imageDimensions: `${result.width} × ${result.height}`,
        } : null), reject)
        .finally(() => {
          thumbnailCount--;
          queue.values().next().value?.();
        });
    };
    if (thumbnailCount < 2) start();
    else {
      queue.add(start);
      signal.addEventListener('abort', abort, { once: true });
    }
  });
}

function release(streamId?: string) {
  if (streamId) void filerApi.storage.releasePreview(streamId).catch(() => {});
}

function acquire(key: string, address: StorageAddress, small: boolean) {
  const cached = cache.get(key);
  if (cached) {
    cache.delete(key);
    if (cached.expires > Date.now()) {
      cache.set(key, cached);
      return { result: Promise.resolve(cached.content), dispose: () => {} };
    }
  }

  let request = pending.get(key);
  if (!request) {
    const controller = new AbortController();
    const { signal } = controller;
    const fresh: Request = { owners: 0, controller, result: Promise.resolve(null) };
    const load = small ? thumbnail(address, signal) : filerApi.storage.getPreview(address, 8192, signal);
    fresh.result = load.then((content) => {
      if (signal.aborted) {
        release(content?.streamId);
        return null;
      }
      fresh.streamId = content?.streamId;
      // Keep only small payloads after unmount. Media streams live exactly as
      // long as their last visible consumer, never in the LRU.
      if (content && !content.streamId && (small || content.kind === 'text')) {
        cache.set(key, { content, expires: Date.now() + 30_000 });
        if (cache.size > 96) cache.delete(cache.keys().next().value!);
      }
      return content;
    }).catch(() => null);
    pending.set(key, fresh);
    request = fresh;
  }
  const owner = request;
  owner.owners++;
  return {
    result: owner.result,
    dispose() {
      if (--owner.owners) return;
      pending.delete(key);
      owner.controller.abort();
      release(owner.streamId);
    },
  };
}

function canLoad(node: FileNode, volume: StorageVolume | undefined, small: boolean) {
  if (!volume?.mounted || volume.category === 'cloud' || volume.driveType === 'network' ||
      !node.path || node.trashed || node.isSymlink || node.isJunction ||
      node.kind === 'symlink' || node.kind === 'folder' || node.kind === 'archive' ||
      node.kind === 'binary') return false;
  if (node.kind !== 'image') return !small;
  if (small && !/\.(jpe?g|png|bmp|gif|webp)$/i.test(node.name)) return false;
  const remote = volume.category === 'nfs';
  const maxMiB = small ? (remote ? 2 : 8) : (remote ? 8 : 16);
  return !/\.svg$/i.test(node.name) && node.sizeBytes > 0 && node.sizeBytes <= maxMiB * 1024 * 1024;
}

export function useInlinePreview(
  node: FileNode,
  volume: StorageVolume | undefined,
  small = false,
  visible = true
): { content: Content | null; loading: boolean } {
  const [state, setState] = useState<{ key: string; content: Content | null }>();
  const { volumeId, path } = node;
  const enabled = visible && filerApi.isDesktopHost && canLoad(node, volume, small);
  // A remounted share may reuse a volume id for a different export.
  if (enabled && volume && !volumeKeys.has(volume)) volumeKeys.set(volume, ++nextVolumeKey);
  const key = enabled && volume
    ? JSON.stringify([volumeKeys.get(volume), volumeId, path, node.modifiedAt, node.changedAt, node.sizeBytes, small])
    : null;

  useEffect(() => {
    if (!key || !path) {
      setState(undefined);
      return;
    }
    let active = true;
    const request = acquire(key, { volumeId, path }, small);
    request.result.then((content) => {
      if (active) setState({ key, content });
    });
    return () => {
      active = false;
      request.dispose();
    };
  }, [key, volumeId, path, small]);

  if (!key) {
    // Fixture URLs are bundled demo assets, never arbitrary host-supplied URLs.
    const content: Content | null = !filerApi.isDesktopHost && node.imageUrl?.startsWith('/src/assets/images/')
      ? { kind: 'image', imageUrl: node.imageUrl, imageDimensions: node.imageDimensions }
      : !filerApi.isDesktopHost && !small && node.textContent !== undefined
        ? { kind: 'text', textContent: node.textContent }
        : null;
    return { content, loading: false };
  }
  return state?.key === key
    ? { content: state.content, loading: false }
    : { content: null, loading: true };
}
