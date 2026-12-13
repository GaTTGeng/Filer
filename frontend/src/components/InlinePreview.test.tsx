import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { FileNode, FilePreview, FileThumbnail, StorageVolume } from '../types';
import { filerApi } from '../services/filerApi';
import { FileViews } from './FileViews';
import { InspectorPanel } from './InspectorPanel';
import { InlinePreview } from './InlinePreview';

vi.mock('../services/filerApi', () => ({
  filerApi: {
    isDesktopHost: true,
    getPreviewStreamUrl: (id: string) => `/stream/${id}`,
    storage: {
      getPreview: vi.fn(),
      getThumbnail: vi.fn(),
      releasePreview: vi.fn().mockResolvedValue({ released: true }),
    },
  },
}));

const storage = vi.mocked(filerApi.storage);
let volume: StorageVolume;

function file(name: string, kind: FileNode['kind'] = 'image'): FileNode {
  return {
    id: `${volume.id}:/${name}`, volumeId: volume.id, parentId: volume.rootFolderId,
    name, path: `/${name}`, kind, kindLabel: kind, sizeBytes: 1024,
    createdAt: '2026-01-01', modifiedAt: '2026-01-02',
  };
}

function preview(kind: FilePreview['kind'], streamId?: string): FilePreview {
  return { kind, streamId, mimeType: 'application/octet-stream', sizeBytes: 1024, bytesRead: 0, truncated: false };
}

function views(viewMode: 'icons' | 'columns' | 'gallery', items: FileNode[]) {
  return (
    <FileViews viewMode={viewMode} items={items} allFiles={items} volumes={[volume]}
      activeLocation={{ type: 'folder', address: { volumeId: volume.id, path: '/' } }}
      selectedIds={[items[0].id]} draggingIds={[]} renamingId={null}
      sortField="name" sortDirection="asc" isTrashView={false}
      onSelect={vi.fn()} onOpenNode={vi.fn()} onNavigateFolder={vi.fn()} onSortChange={vi.fn()}
      onContextMenu={vi.fn()} onCommitRename={vi.fn()} onCancelRename={vi.fn()} onNewFolder={vi.fn()}
      onRestoreFromTrash={vi.fn()} onEmptyTrash={vi.fn()} onQuickLook={vi.fn()}
      onDropOnFolder={vi.fn()} onDragStartIds={vi.fn()} onDragEndIds={vi.fn()} />
  );
}

beforeEach(() => {
  volume = {
    id: 'nfs-photos', category: 'nfs', name: 'Photos', subtitle: 'NFS',
    rootFolderId: 'nfs-photos:/', mounted: true, totalBytes: 20480, usedBytes: 1024, fileSystem: 'NFS',
  };
  storage.getPreview.mockReset();
  storage.getThumbnail.mockReset();
  if (!Element.prototype.scrollTo) {
    Element.prototype.scrollTo = vi.fn();
    return () => { Reflect.deleteProperty(Element.prototype, 'scrollTo'); };
  }
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('inline file previews', () => {
  it.each(['gallery', 'columns'] as const)('shares a %s image with the inspector until both close', async (mode) => {
    const image = file('photo.png');
    storage.getPreview.mockResolvedValue(preview('image', 'photo'));
    const view = render(views(mode, [image]));
    const panel = render(<InspectorPanel selectedNodes={[image]} allVolumes={[volume]}
      onClose={vi.fn()} onToggleStar={vi.fn()} onUpdatePosixBit={vi.fn()} onQuickLook={vi.fn()} />);
    expect(screen.getAllByText('正在加载预览...')).toHaveLength(2);
    await waitFor(() => expect(screen.getAllByRole('img')).toHaveLength(2));
    expect(storage.getPreview).toHaveBeenCalledOnce();
    for (const img of screen.getAllByRole('img')) {
      expect(img.getAttribute('src')).toBe('/stream/photo');
      Object.defineProperties(img, { naturalWidth: { value: 640 }, naturalHeight: { value: 480 } });
      fireEvent.load(img);
    }
    expect(screen.getAllByText('分辨率 640 × 480')).toHaveLength(2);
    view.unmount();
    expect(storage.releasePreview).not.toHaveBeenCalled();
    panel.unmount();
    expect(storage.releasePreview).toHaveBeenCalledExactlyOnceWith('photo');
  });

  it('aborts stale work, releases late streams and caches a bounded text excerpt by revision', async () => {
    let finish!: (value: FilePreview) => void;
    storage.getPreview.mockReturnValueOnce(new Promise((resolve) => { finish = resolve; }));
    storage.getPreview.mockResolvedValue({ ...preview('text'), textContent: '<b>literal</b>' });
    const note = file('note.md', 'document');
    const view = render(<InlinePreview node={file('old.png')} volume={volume} />);
    const signal = storage.getPreview.mock.calls[0][2]!;
    view.rerender(<InlinePreview node={note} volume={volume} />);
    expect(signal.aborted).toBe(true);
    await screen.findByText('<b>literal</b>');
    expect(storage.getPreview).toHaveBeenLastCalledWith({ volumeId: volume.id, path: '/note.md' }, 8192, expect.any(AbortSignal));
    await act(async () => finish(preview('image', 'late')));
    expect(storage.releasePreview).toHaveBeenCalledExactlyOnceWith('late');
    expect(screen.queryByRole('img')).toBeNull();
    view.unmount();

    const next = render(<InlinePreview node={note} volume={volume} />);
    await screen.findByText('<b>literal</b>');
    expect(storage.getPreview).toHaveBeenCalledTimes(2);
    next.rerender(<InlinePreview node={{ ...note, sizeBytes: 1025 }} volume={volume} />);
    await screen.findByText('<b>literal</b>');
    expect(storage.getPreview).toHaveBeenCalledTimes(3);
  });

  it.each(['video', 'audio'] as const)('uses explicit %s controls and does not autoplay', async (kind) => {
    storage.getPreview.mockResolvedValue(preview(kind, 'media'));
    render(<InlinePreview node={file('media', kind)} volume={volume} />);
    const media = await screen.findByLabelText('media') as HTMLMediaElement;
    expect(media.localName).toBe(kind);
    expect(media.preload).toBe('none');
    expect(media.controls).toBe(true);
    expect(media.autoplay).toBe(false);
  });

  it('never automatically reads links, trashed items, cloud files, mapped drives or oversized images', () => {
    const node = file('photo.jpg');
    for (const props of [{ isSymlink: true }, { trashed: true }, { sizeBytes: 9 * 1024 * 1024 }]) {
      render(<InlinePreview node={{ ...node, ...props }} volume={volume} />);
    }
    render(<InlinePreview node={node} volume={{ ...volume, category: 'cloud' }} />);
    render(<InlinePreview node={node} volume={{ ...volume, category: 'local', driveType: 'network' }} />);
    expect(storage.getPreview).not.toHaveBeenCalled();
  });

  it('only thumbnails visible icons, limits concurrency and cancels queued and active work', async () => {
    const targets = new Map<Element, IntersectionObserverCallback>();
    vi.stubGlobal('IntersectionObserver', class {
      constructor(private callback: IntersectionObserverCallback) {}
      observe(target: Element) { targets.set(target, this.callback); }
      unobserve(target: Element) { targets.delete(target); }
      disconnect() { targets.clear(); }
    });
    const visible = (el: Element, isIntersecting: boolean) => {
      targets.get(el)!([{ target: el, isIntersecting } as IntersectionObserverEntry], {} as IntersectionObserver);
    };
    const finish: ((value: FileThumbnail | null) => void)[] = [];
    storage.getThumbnail.mockImplementation(() => new Promise(resolve => { finish.push(resolve); }));
    const items = ['a', 'b', 'c', 'd'].map((name) => file(name + '.png'));
    items.push({ ...file('huge.png'), sizeBytes: 2 * 1024 * 1024 + 1 });
    const view = render(views('icons', items));
    expect(storage.getThumbnail).not.toHaveBeenCalled();
    const cells = [...targets.keys()];
    act(() => cells.forEach((cell) => visible(cell, true)));
    expect(storage.getThumbnail).toHaveBeenCalledTimes(2);
    act(() => visible(cells[2], false));
    await act(async () => finish[0]({ jpeg: 'abcd', width: 800, height: 600 }));
    expect(screen.getByRole('img').getAttribute('src')).toBe('data:image/jpeg;base64,abcd');
    expect(storage.getThumbnail.mock.calls.map(([address]) => address.path)).toEqual(['/a.png', '/b.png', '/d.png']);
    act(() => visible(cells[1], false));
    expect(storage.getThumbnail.mock.calls[1][1].aborted).toBe(true);
    await act(async () => { finish[1](null); finish[2](null); });
    expect(storage.getThumbnail).toHaveBeenCalledTimes(3);
    expect(storage.getPreview).not.toHaveBeenCalled();
    view.unmount();
    expect(targets.size).toBe(0);

    storage.getPreview.mockResolvedValue(preview('unsupported'));
    render(views('gallery', [items[0]]));
    act(() => visible([...targets.keys()][0], true));
    await screen.findByRole('img');
    expect(storage.getThumbnail).toHaveBeenCalledTimes(3);
  });
});
