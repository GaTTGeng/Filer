import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { BridgeRpcError, hostBridge } from '../bridge/hostBridge';
import { FeedbackModal } from './FeedbackModal';

const receipt = { id: '93827935-b09c-4f2b-8bd3-a524419ae629', diagnosticsIncluded: false };
function open() {
  const onSubmitted = vi.fn();
  render(<FeedbackModal open appVersion="1.2.0" onClose={vi.fn()} onSubmitted={onSubmitted} />);
  const body = screen.getByLabelText(/反馈正文/) as HTMLTextAreaElement;
  fireEvent.change(body, { target: { value: '  示例正文  ' } });
  const submit = screen.getByRole('button', { name: '提交反馈' }) as HTMLButtonElement;
  const logs = screen.getByRole('checkbox', { name: /附带最近/ }) as HTMLInputElement;
  return { body, submit, logs, onSubmitted };
}

describe('FeedbackModal', () => {
  afterEach(cleanup);

  it('submits only after user action and defaults to no contact or logs', async () => {
    const rpc = vi.spyOn(hostBridge, 'call').mockResolvedValue(receipt);
    const { logs, submit, onSubmitted } = open();
    expect(logs.checked).toBe(false);
    expect(rpc).not.toHaveBeenCalled();
    fireEvent.click(submit);
    expect(screen.queryByText('感谢您的反馈')).toBeNull();
    expect(await screen.findByText(receipt.id)).toBeTruthy();
    expect(rpc.mock.calls[0].slice(0, 2)).toEqual([
      'diagnostics.submitFeedback', { category: 'bug', body: '示例正文', attachments: [], includeLogs: false },
    ]);
    expect(onSubmitted).toHaveBeenCalledExactlyOnceWith(receipt);
  });

  it('keeps input on rejection and timeout, requires a receipt, then permits retry', async () => {
    const rpc = vi.spyOn(hostBridge, 'call')
      .mockRejectedValueOnce(new BridgeRpcError({ code: -32020, message: '请稍后再试' }))
      .mockRejectedValueOnce(new Error('simulated timeout'))
      .mockResolvedValueOnce({})
      .mockResolvedValueOnce({ ...receipt, diagnosticsIncluded: true });
    const { logs, submit, body, onSubmitted } = open();
    fireEvent.click(screen.getByRole('radio', { name: '功能建议' }));
    fireEvent.change(screen.getByLabelText(/联系方式/), { target: { value: 'test@example.invalid' } });
    fireEvent.click(logs);
    for (let i = 0; i < 3; i++) {
      fireEvent.click(submit);
      expect(await screen.findByRole('alert')).toBeTruthy();
      expect(onSubmitted).not.toHaveBeenCalled();
      expect(body.value).toBe('  示例正文  ');
      expect(logs.checked).toBe(true);
    }
    fireEvent.click(submit);
    expect(await screen.findByText(receipt.id)).toBeTruthy();
    expect(rpc.mock.calls[3][1]).toEqual({
      category: 'feature', body: '示例正文', contact: 'test@example.invalid', attachments: [], includeLogs: true,
    });
  });

  it('rejects oversized or excess attachments, and sends reviewed bytes without paths or names', async () => {
    const rpc = vi.spyOn(hostBridge, 'call').mockResolvedValue(receipt);
    const { submit } = open();
    const input = screen.getByLabelText('选择反馈附件');
    const file = new File(['hello'], 'private-name.txt', { type: 'text/plain' });
    fireEvent.change(input, { target: { files: Array(6).fill(file) } });
    expect(screen.getByText('最多支持添加 5 个附件。')).toBeTruthy();
    fireEvent.change(input, { target: { files: [new File(['x'.repeat(65537)], 'big.txt')] } });
    expect(screen.getByText(/文件不能为空/)).toBeTruthy();
    fireEvent.change(input, { target: { files: [file] } });
    expect(submit.disabled).toBe(true);
    fireEvent.click(screen.getByRole('checkbox', { name: /我已检查/ }));
    fireEvent.click(submit);
    expect(await screen.findByText(receipt.id)).toBeTruthy();
    expect(rpc.mock.calls[0][1]).toMatchObject({ attachments: [{ type: 'text/plain', data: 'aGVsbG8=' }] });
    expect(JSON.stringify(rpc.mock.calls[0][1])).not.toContain(file.name);
  });
});
