import { describe, expect, it } from 'vitest';
import { getUpdateVersionDisplay } from './updates';

describe('preview version display', () => {
  it.each([
    ['1.4.0-release.g0123456789ab', '1.4.0-pre', '012345'],
    ['v1.4.0-release.gabcdef123456', 'v1.4.0-pre', 'abcdef'],
    ['1.4.0', '1.4.0', null],
    ['v1.4.0', 'v1.4.0', null],
    ['1.4.0-release.g01234567', '1.4.0-release.g01234567', null],
  ])('formats %s as %s', (version, label, shortCommit) => {
    expect(getUpdateVersionDisplay(version)).toEqual({ label, shortCommit });
  });
});
