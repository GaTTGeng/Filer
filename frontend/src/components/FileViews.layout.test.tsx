import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { FileViews } from './FileViews';
import { InspectorPanel } from './InspectorPanel';
import type { FileNode, StorageVolume, ViewMode } from '../types';

const mockVolume: StorageVolume = {
  id: 'vol-local-c',
  name: '本地磁盘 (C:)',
  subtitle: 'NTFS · 500 GB',
  category: 'local',
  rootFolderId: 'vol-local-c:/',
  rootPath: '/',
  mounted: true,
  readOnly: false,
  usedBytes: 100 * 1024 ** 3,
  totalBytes: 500 * 1024 ** 3,
  fileSystem: 'NTFS',
};

const longFilename =
  'very_long_enterprise_release_archive_filename_that_previously_pushed_inspector_panel_out_of_viewport_2026_12_10_final_v2.tar.gz';

const sampleItems: FileNode[] = [
  {
    id: `vol-local-c:/${longFilename}`,
    volumeId: 'vol-local-c',
    parentId: 'vol-local-c:/',
    path: `/${longFilename}`,
    parentPath: '/',
    name: longFilename,
    kind: 'archive',
    kindLabel: '压缩归档',
    extension: 'gz',
    sizeBytes: 1024 * 1024 * 42,
    modifiedAt: '2026-12-10T08:30:00Z',
    createdAt: '2026-12-10T08:00:00Z',
  },
];

function renderFileViews(overrides: Partial<React.ComponentProps<typeof FileViews>> = {}) {
  return render(
    <FileViews
      viewMode="list"
      items={sampleItems}
      allFiles={sampleItems}
      volumes={[mockVolume]}
      activeLocation={{ type: 'folder', address: { volumeId: 'vol-local-c', path: '/' } }}
      selectedIds={[]}
      draggingIds={[]}
      renamingId={null}
      sortField="name"
      sortDirection="asc"
      isTrashView={false}
      onSelect={vi.fn()}
      onOpenNode={vi.fn()}
      onNavigateFolder={vi.fn()}
      onSortChange={vi.fn()}
      onContextMenu={vi.fn()}
      onCommitRename={vi.fn()}
      onCancelRename={vi.fn()}
      onNewFolder={vi.fn()}
      onRestoreFromTrash={vi.fn()}
      onEmptyTrash={vi.fn()}
      onQuickLook={vi.fn()}
      onDropOnFolder={vi.fn()}
      onDragStartIds={vi.fn()}
      onDragEndIds={vi.fn()}
      {...overrides}
    />
  );
}

describe('Expanded folder status rows (issue #66)', () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it('keeps loading, empty and error rows aligned with the visible columns as the list resizes', () => {
    let notifyResize: () => void;
    const observe = vi.fn();
    const disconnect = vi.fn();
    vi.stubGlobal('ResizeObserver', class {
      constructor(callback: () => void) {
        notifyResize = callback;
      }
      observe = observe;
      disconnect = disconnect;
    });

    const folders: FileNode[] = ['Loading', 'Empty', 'Denied'].map((name) => ({
      ...sampleItems[0],
      id: `${mockVolume.id}:/${name}`,
      name,
      path: `/${name}`,
      kind: 'folder',
      kindLabel: '文件夹',
    }));
    const onExpandFolder = vi.fn();
    const { unmount } = renderFileViews({
      items: folders,
      allFiles: folders,
      selectedIds: [folders[0].id],
      expandedFolderLoading: { [folders[0].id]: true },
      loadedFolderKeys: { [folders[1].id]: true },
      expandedFolderErrors: {
        [folders[2].id]: { code: 'PERMISSION_DENIED', message: '没有权限访问目录' },
      },
      onExpandFolder,
    });
    const table = screen.getByRole('table') as HTMLTableElement;
    expect(observe).toHaveBeenCalledWith(table.parentElement);
    expect(table.classList.contains('w-full')).toBe(true);
    for (const folder of folders) {
      fireEvent.click(screen.getByRole('button', { name: `展开 ${folder.name}` }));
    }

    // jsdom has no layout engine. Apply the actual container query classes to the cells.
    for (const [width, count] of [[839, 4], [640, 4], [639, 3], [500, 3], [499, 2], [840, 5]]) {
      for (const cell of table.querySelectorAll<HTMLElement>('th, td')) {
        const breakpoint = cell.className.match(/@\[(\d+)px\]:table-cell/);
        if (breakpoint) cell.style.display = width < Number(breakpoint[1]) ? 'none' : 'table-cell';
      }
      act(() => notifyResize());
      for (const row of table.rows) {
        const visible = Array.from(row.cells).filter((cell) => cell.style.display !== 'none');
        expect(visible.reduce((sum, cell) => sum + cell.colSpan, 0)).toBe(count);
      }
    }
    expect(table.tBodies[0].rows).toHaveLength(6);
    fireEvent.click(screen.getByRole('button', { name: '重试' }));
    expect(onExpandFolder).toHaveBeenLastCalledWith(
      { volumeId: mockVolume.id, path: '/Denied' },
      { force: true }
    );
    unmount();
    expect(disconnect).toHaveBeenCalled();
  });
});

describe('FileViews and InspectorPanel responsive layout regressions (issue #60)', () => {
  if (!Element.prototype.scrollTo) {
    Element.prototype.scrollTo = vi.fn();
  }

  afterEach(() => {
    cleanup();
  });

  it.each<ViewMode>(['list', 'icons', 'columns', 'gallery'])(
    'applies min-w-0 to %s view root container so flex siblings are never pushed off-screen',
    (mode) => {
      const { container } = renderFileViews({ viewMode: mode });
      const root = container.firstElementChild as HTMLElement;
      expect(root).not.toBeNull();
      expect(root.className).toContain('flex-1');
      expect(root.className).toContain('min-w-0');
    }
  );

  it('applies min-w-0 to error, loading, and empty state containers', () => {
    const errorRender = renderFileViews({
      items: [],
      error: { code: 'NETWORK_TIMEOUT', message: '连接超时' },
    });
    expect((errorRender.container.firstElementChild as HTMLElement).className).toContain('min-w-0');
    errorRender.unmount();

    const loadingListRender = renderFileViews({ items: [], loading: true, viewMode: 'list' });
    expect((loadingListRender.container.firstElementChild as HTMLElement).className).toContain(
      'min-w-0'
    );
    loadingListRender.unmount();

    const loadingIconsRender = renderFileViews({ items: [], loading: true, viewMode: 'icons' });
    expect((loadingIconsRender.container.firstElementChild as HTMLElement).className).toContain(
      'min-w-0'
    );
    loadingIconsRender.unmount();

    const loadingSearchRender = renderFileViews({
      items: [],
      loading: true,
      isSearching: true,
      searchQuery: 'report',
    });
    expect((loadingSearchRender.container.firstElementChild as HTMLElement).className).toContain(
      'min-w-0'
    );
    loadingSearchRender.unmount();

    const emptyRender = renderFileViews({ items: [], loading: false, viewMode: 'list' });
    expect((emptyRender.container.firstElementChild as HTMLElement).className).toContain('min-w-0');
  });

  it('uses table-fixed and filename truncation in list view so long filenames do not expand past parent', () => {
    const { container } = renderFileViews({ viewMode: 'list' });
    const table = container.querySelector('table');
    expect(table).not.toBeNull();
    expect(table!.className).toContain('table-fixed');

    const nameSpan = screen.getByTitle(longFilename);
    expect(nameSpan.className).toContain('truncate');
  });

  it('renders InspectorPanel in docked mode by default and overlay drawer mode on narrow viewports', () => {
    const onClose = vi.fn();
    const { rerender } = render(
      <InspectorPanel
        selectedNodes={sampleItems}
        currentVolume={mockVolume}
        allVolumes={[mockVolume]}
        overlay={false}
        onClose={onClose}
        onToggleStar={vi.fn()}
        onUpdatePosixBit={vi.fn()}
        onQuickLook={vi.fn()}
      />
    );

    const dockedPanel = screen.getByTestId('inspector-panel');
    expect(dockedPanel.getAttribute('data-layout-mode')).toBe('docked');
    expect(screen.queryByTestId('inspector-backdrop')).toBeNull();

    rerender(
      <InspectorPanel
        selectedNodes={sampleItems}
        currentVolume={mockVolume}
        allVolumes={[mockVolume]}
        overlay={true}
        onClose={onClose}
        onToggleStar={vi.fn()}
        onUpdatePosixBit={vi.fn()}
        onQuickLook={vi.fn()}
      />
    );

    const overlayPanel = screen.getByTestId('inspector-panel');
    expect(overlayPanel.getAttribute('data-layout-mode')).toBe('overlay');
    expect(overlayPanel.className).toContain('absolute');

    const backdrop = screen.getByTestId('inspector-backdrop');
    fireEvent.click(backdrop);
    expect(onClose).toHaveBeenCalledTimes(1);
  });
});
