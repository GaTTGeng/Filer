import { describe, expect, it } from 'vitest';
import { formatUpdateVersionForDisplay } from './updates';

describe('preview version display', () => {
  it.each([
    ['1.4.0-release.g0123456789ab', '1.4.0-pre.g012345'],
    ['v1.4.0-release.gabcdef123456', 'v1.4.0-pre.gabcdef'],
    ['1.4.0', '1.4.0'],
    ['v1.4.0', 'v1.4.0'],
    ['1.4.0-release.g01234567', '1.4.0-release.g01234567'],
  ])('formats %s as %s', (version, display) => {
    expect(formatUpdateVersionForDisplay(version)).toBe(display);
  });
});
