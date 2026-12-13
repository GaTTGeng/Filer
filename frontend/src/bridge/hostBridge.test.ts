import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { BridgeRpcError, HostBridgeClient, isStorageErrorPayload } from './hostBridge';

describe('hostBridge', () => {
  beforeEach(() => {
    delete window.__FILER_HOST__;
    delete window.chrome;
  });

  afterEach(() => {
    delete window.__FILER_HOST__;
    delete window.chrome;
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('detects structured StorageErrorPayload and wraps it in BridgeRpcError', () => {
    const payload = {
      errorCode: 'PATH_NOT_FOUND',
      rpcCode: -32013,
      message: '找不到路径',
      retryable: false,
    };

    expect(isStorageErrorPayload(payload)).toBe(true);
    expect(isStorageErrorPayload({ message: 'missing fields' })).toBe(false);
    expect(isStorageErrorPayload(null)).toBe(false);

    const err = new BridgeRpcError({
      code: -32013,
      message: '找不到路径',
      data: payload,
    });
    expect(err.code).toBe(-32013);
    expect(err.storageError?.errorCode).toBe('PATH_NOT_FOUND');
    expect(err.storageError?.retryable).toBe(false);
  });

  it('correlates WebView2 postMessage requests, propagates RPC errors, and isolates event listeners', async () => {
    const listeners = new Set<(evt: { data: unknown }) => void>();
    const posted: unknown[] = [];

    window.chrome = {
      webview: {
        postMessage: (msg: unknown) => {
          posted.push(msg);
          const parsed = typeof msg === 'string' ? JSON.parse(msg) : msg;
          queueMicrotask(() => {
            if (parsed.method === 'host.ping') {
              const response = JSON.stringify({
                jsonrpc: '2.0',
                id: parsed.id,
                result: { pong: true },
              });
              listeners.forEach((fn) => fn({ data: response }));
            } else if (parsed.method === 'storage.getNode') {
              const response = JSON.stringify({
                jsonrpc: '2.0',
                id: parsed.id,
                error: {
                  code: -32013,
                  message: 'Not found',
                  data: {
                    errorCode: 'PATH_NOT_FOUND',
                    rpcCode: -32013,
                    message: 'Not found',
                    retryable: false,
                  },
                },
              });
              listeners.forEach((fn) => fn({ data: response }));
            }
          });
        },
        addEventListener: (_type, fn) => listeners.add(fn),
        removeEventListener: (_type, fn) => listeners.delete(fn),
      },
    };

    const client = new HostBridgeClient();
    expect(client.isDesktopHost).toBe(true);

    const pingRes = await client.call<{ pong: boolean }>('host.ping');
    expect(pingRes).toEqual({ pong: true });
    expect(posted).toHaveLength(1);

    await expect(client.call('storage.getNode', { volumeId: 'v', path: '/x' })).rejects.toMatchObject({
      name: 'BridgeRpcError',
      code: -32013,
      storageError: { errorCode: 'PATH_NOT_FOUND' },
    });

    // Event fan-out with error isolation
    const received: unknown[] = [];
    const unsub1 = client.onEvent('storage.volumesChanged', () => {
      throw new Error('listener boom');
    });
    const unsub2 = client.onEvent('storage.volumesChanged', (payload) => {
      received.push(payload);
    });

    listeners.forEach((fn) =>
      fn({
        data: JSON.stringify({
          jsonrpc: '2.0',
          event: 'storage.volumesChanged',
          payload: { volumeId: 'vol-local-c', action: 'registered' },
          timestampUtc: new Date().toISOString(),
        }),
      })
    );
    expect(received).toEqual([{ volumeId: 'vol-local-c', action: 'registered' }]);

    unsub1();
    unsub2();
  });

  it('cancels the matching inline preview without losing a late stream id', async () => {
    const client = new HostBridgeClient();
    let complete!: (result: unknown) => void;
    const call = vi.spyOn(client, 'call')
      .mockImplementationOnce(() => new Promise((resolve) => { complete = resolve; }))
      .mockResolvedValueOnce({ cancelled: true });
    const controller = new AbortController();
    const address = { volumeId: 'test', path: '/photo.png' };
    const loading = client.storage.getPreview(address, 8192, controller.signal);
    const params = call.mock.calls[0][1] as { requestId: string };
    expect(params).toMatchObject({ ...address, maxTextBytes: 8192, inline: true, requestId: expect.any(String) });
    controller.abort();
    expect(call).toHaveBeenLastCalledWith('storage.cancelPreview', { requestId: params.requestId });
    complete({ kind: 'image', streamId: 'late-stream' });
    await expect(loading).resolves.toMatchObject({ streamId: 'late-stream' });
  });

  it('rejects WebView2 RPC calls on AbortSignal and timeout', async () => {
    vi.useFakeTimers();
    const listeners = new Set<(evt: { data: unknown }) => void>();
    window.chrome = {
      webview: {
        postMessage: () => {
          // Never respond to test abort & timeout paths.
        },
        addEventListener: (_type, fn) => listeners.add(fn),
        removeEventListener: (_type, fn) => listeners.delete(fn),
      },
    };

    const client = new HostBridgeClient();

    // Abort while in flight
    const ac = new AbortController();
    const abortedPromise = client.call('storage.search', { query: 'abc' }, 5000, ac.signal);
    ac.abort();
    await expect(abortedPromise).rejects.toMatchObject({ name: 'AbortError' });

    // Timeout
    const timeoutPromise = client.call('storage.listDirectory', { volumeId: 'v', path: '/' }, 250);
    const assertion = expect(timeoutPromise).rejects.toThrow(/timed out after 250ms/i);
    await vi.advanceTimersByTimeAsync(260);
    await assertion;
  });

  it('uses loopback HTTP RPC with bearer token and constructs authenticated stream URLs', async () => {
    window.__FILER_HOST__ = {
      transport: 'loopback',
      platform: 'win32',
      mode: 'development',
      loopbackBaseUrl: 'http://127.0.0.1:45123',
      wsUrl: '',
      token: 'secret-token-123',
    };

    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      json: async () => ({
        jsonrpc: '2.0',
        id: 'rpc-1',
        result: { pong: true },
      }),
    });
    vi.stubGlobal('fetch', fetchMock);

    const client = new HostBridgeClient();
    const result = await client.call<{ pong: boolean }>('host.ping');
    expect(result).toEqual({ pong: true });
    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe('http://127.0.0.1:45123/rpc');
    expect((init as RequestInit).headers).toMatchObject({
      'X-Filer-Token': 'secret-token-123',
    });

    expect(client.getStreamUrl('stream-42')).toBe(
      'http://127.0.0.1:45123/stream/stream-42?token=secret-token-123'
    );
  });
});
