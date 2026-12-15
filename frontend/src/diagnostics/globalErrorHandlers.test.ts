import { describe, expect, it } from 'vitest';
import { classifyClientError } from './globalErrorHandlers';

describe('feedback error categories', () => {
  it('keeps useful native error types without copying their message', () => {
    expect(classifyClientError(new TypeError('private name'))).toBe('TypeError');
    expect(classifyClientError(new SyntaxError('private source'))).toBe('SyntaxError');
    expect(classifyClientError(new DOMException('private path', 'AbortError'))).toBe('AbortError');
  });

  it('collapses user-controlled names and thrown values to a fixed type', () => {
    const custom = new Error('private value');
    custom.name = 'C:\\Users\\private\\file.txt';
    expect(classifyClientError(custom)).toBe('Other');
    expect(classifyClientError({ name: 'TypeError' })).toBe('Other');
    expect(classifyClientError('https://example.invalid/private')).toBe('Other');
  });
});
