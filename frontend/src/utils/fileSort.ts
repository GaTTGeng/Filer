import type { FileNode, SortDirection, SortField } from '../types';

export function compareFiles(field: SortField, direction: SortDirection, foldersFirst = true) {
  return (a: FileNode, b: FileNode): number => {
    if (foldersFirst) {
      if (a.kind === 'folder' && b.kind !== 'folder') return -1;
      if (a.kind !== 'folder' && b.kind === 'folder') return 1;
    }
    let cmp = 0;
    if (field === 'name') {
      cmp = a.name.localeCompare(b.name, 'zh-CN');
    } else if (field === 'modifiedAt') {
      const ta = Date.parse(a.modifiedAt);
      const tb = Date.parse(b.modifiedAt);
      cmp =
        Number.isNaN(ta) || Number.isNaN(tb)
          ? a.modifiedAt.localeCompare(b.modifiedAt)
          : ta - tb;
    } else if (field === 'size') {
      cmp = a.sizeBytes - b.sizeBytes;
    } else if (field === 'kind') {
      cmp = a.kindLabel.localeCompare(b.kindLabel, 'zh-CN');
    }
    return direction === 'asc' ? cmp : -cmp;
  };
}
