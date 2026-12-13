import { useCallback, useRef, useState } from 'react';
import type { MouseEvent } from 'react';
import type { FileNode, ViewMode } from '../types';

// DOM order includes expanded tree rows, but not loading/error rows. In column
// view the ref belongs only to the current directory, never its neighbors.
export function useFileSelection(
  view: ViewMode,
  selected: string[],
  commit: (ids: string[]) => void
) {
  const root = useRef<HTMLDivElement>(null);
  const [current, setRange] = useState<{ anchor: string; focus: string } | null>(null);
  const rows = () => Array.from(root.current?.querySelectorAll<HTMLElement>('[data-file-id]') ?? []);
  const ids = () => rows().map((el) => el.dataset.fileId!);

  const focus = current && selected.includes(current.focus) ? current.focus : selected.at(-1);
  const anchor = current && selected.includes(current.anchor) ? current.anchor : focus;

  const select = useCallback((next: string[]) => {
    setRange(next.length ? { anchor: next[0], focus: next[next.length - 1] } : null);
    commit([...new Set(next)]);
  }, [commit]);

  const extend = (ordered: string[], to: string, additive = false) => {
    const start = anchor ? ordered.indexOf(anchor) : -1;
    const end = ordered.indexOf(to);
    if (!anchor || start < 0 || end < 0) return select([to]);
    setRange({ anchor, focus: to });
    const span = ordered.slice(Math.min(start, end), Math.max(start, end) + 1);
    commit([...new Set(additive ? [...selected, ...span] : span)]);
  };

  const click = (event: MouseEvent, node: FileNode) => {
    event.stopPropagation();
    const toggle = event.ctrlKey || event.metaKey;
    const id = node.id;
    if (event.shiftKey) {
      extend(ids(), id, toggle);
    } else if (toggle) {
      const next = selected.includes(id) ? selected.filter((s) => s !== id) : [...selected, id];
      const last = next.at(-1);
      setRange(last ? { anchor: last, focus: last } : null);
      commit(next);
    } else {
      select([id]);
    }
  };

  const move = (key: string, shift: boolean) => {
    const elements = rows();
    if (!elements.length) return;
    const ordered = elements.map((el) => el.dataset.fileId!);
    const index = focus ? ordered.indexOf(focus) : -1;
    const backwards = key === 'ArrowUp' || key === 'ArrowLeft';
    const last = elements.length - 1;
    let next = backwards ? last : 0;
    if (index !== -1) {
      let stride = 1;
      if (view === 'icons' && (key === 'ArrowUp' || key === 'ArrowDown')) {
        // Use the resolved responsive grid, not an estimate based on window size.
        const columns = getComputedStyle(elements[0].parentElement!).gridTemplateColumns;
        stride = columns.trim().split(/\s+/).length;
        if (backwards ? index < stride : Math.floor(index / stride) === Math.floor(last / stride)) return;
      }
      next = Math.max(0, Math.min(last, index + (backwards ? -stride : stride)));
    }
    if (shift) extend(ordered, ordered[next]);
    else select([ordered[next]]);
    elements[next].focus({ preventScroll: true });
    elements[next].scrollIntoView?.({ block: 'nearest', inline: 'nearest' });
  };

  const isVisible = () => {
    const visible = new Set(ids());
    return selected.every((id) => visible.has(id));
  };

  return { root, focus, select, click, move, isVisible };
}

export type FileSelectionHandle = Pick<ReturnType<typeof useFileSelection>, 'move' | 'select' | 'isVisible' | 'root'>;
