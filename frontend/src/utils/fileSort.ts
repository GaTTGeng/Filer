import type { FileNode, SortDirection, SortField } from '../types';

export function compareFiles(field: SortField, direction: SortDirection) {
  return (a: FileNode, b: FileNode): number => {
    if (field !== 'modifiedAt') {
      if (a.kind === 'folder' && b.kind !== 'folder') return -1;
      if (a.kind !== 'folder' && b.kind === 'folder') return 1;
    }
    let cmp = 0;
    if (field === 'name') {
      cmp = a.name.localeCompare(b.name, 'zh-CN');
    } else if (field === 'modifiedAt') {
      const ta = Date.parse(a.modifiedAt);
      const tb = Date.parse(b.modifiedAt);
      // Unknown dates stay last in both directions; ties keep their listing order.
      if (Number.isNaN(ta)) return Number.isNaN(tb) ? 0 : 1;
      if (Number.isNaN(tb)) return -1;
      cmp = ta - tb;
    } else if (field === 'size') {
      cmp = a.sizeBytes - b.sizeBytes;
    } else if (field === 'kind') {
      cmp = a.kindLabel.localeCompare(b.kindLabel, 'zh-CN');
    }
    return direction === 'asc' ? cmp : -cmp;
  };
}
