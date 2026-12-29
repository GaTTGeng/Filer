import { cleanup, render } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { hostBridge } from '../bridge/hostBridge';
import { ModalOverlay } from './ModalOverlay';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

it('keeps the native gutter dimmed until the last overlay closes', () => {
  vi.stubGlobal('chrome', { webview: {} });
  const sync = vi.spyOn(hostBridge.windowControls, 'setModalBackdrop').mockResolvedValue({ applied: true });
  const a = render(<ModalOverlay>A</ModalOverlay>);
  const b = render(<ModalOverlay>B</ModalOverlay>);
  a.unmount();
  expect(sync.mock.calls).toEqual([[true]]);
  b.unmount();
  expect(sync.mock.calls).toEqual([[true], [false]]);
});

it('does not call the native window bridge in browser preview', () => {
  vi.stubGlobal('chrome', undefined);
  const sync = vi.spyOn(hostBridge.windowControls, 'setModalBackdrop');
  const overlay = render(<ModalOverlay>Preview</ModalOverlay>);
  overlay.unmount();
  expect(sync).not.toHaveBeenCalled();
});
