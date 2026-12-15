import { describe, expect, it } from 'vitest';
import type { FileNode } from '../types';
import { compareFiles } from './fileSort';

function item(name: string, modifiedAt: string, folder = false): FileNode {
  return {
    id: name,
    parentId: 'root',
    volumeId: 'test',
    name,
    kind: folder ? 'folder' : 'document',
    kindLabel: folder ? 'Folder' : 'Document',
    sizeBytes: folder ? 0 : 32,
    modifiedAt,
    createdAt: '2026-01-01T00:00:00Z',
  };
}

describe('compareFiles', () => {
  const older = item('a.txt', '2026-01-02T00:30:00+02:00');
  const folder = item('middle', '2026-01-01T23:00:00Z', true);
  const newer = item('z.txt', '2026-01-02T00:00:00Z');

  it('orders files and folders by the instant, not the timestamp text or kind', () => {
    expect([folder, newer, older].sort(compareFiles('modifiedAt', 'asc'))).toEqual([older, folder, newer]);
    expect([folder, older, newer].sort(compareFiles('modifiedAt', 'desc'))).toEqual([newer, folder, older]);
  });

  it.each(['asc', 'desc'] as const)('keeps ties stable and missing or invalid dates last (%s)', (direction) => {
    const sameTime = item('same.txt', '2026-01-02T01:00:00+02:00');
    const missing = item('unknown', '', true);
    const invalid = item('invalid.txt', 'not a date');
    const sorted = [missing, sameTime, invalid, folder].sort(compareFiles('modifiedAt', direction));
    expect(sorted).toEqual([sameTime, folder, missing, invalid]);
  });

  it.each(['name', 'size', 'kind'] as const)('keeps folders first when sorting by %s', (field) => {
    expect([older, folder].sort(compareFiles(field, 'asc'))).toEqual([folder, older]);
    expect([older, folder].sort(compareFiles(field, 'desc'))).toEqual([folder, older]);
  });
});
