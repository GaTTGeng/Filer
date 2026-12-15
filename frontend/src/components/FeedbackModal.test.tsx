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
  return { body, submit, onSubmitted };
}

describe('FeedbackModal', () => {
  afterEach(cleanup);

  it('discloses the automatically attached diagnostics and submits only on user action', async () => {
    const maskedReceipt = {
      ...receipt, contentRedacted: true, diagnosticsIncluded: true,
      eventCount: 6, summaryCount: 0, capture: { context: 'captured', history: 'unavailable' },
    };
    const rpc = vi.spyOn(hostBridge, 'call').mockResolvedValue(maskedReceipt);
    const { submit, onSubmitted } = open();
    expect(screen.getByText('提交时附带的诊断信息')).toBeTruthy();
    expect(screen.getByText(/最多 64 条事件.*近 3 天/)).toBeTruthy();
    expect(screen.queryByRole('checkbox', { name: /诊断|日志/ })).toBeNull();
    fireEvent.change(screen.getByLabelText('错误提示或错误码（选填）'), { target: { value: ' GATEWAY-403 ' } });
    expect(rpc).not.toHaveBeenCalled();
    fireEvent.click(submit);
    expect(screen.queryByText('感谢您的反馈')).toBeNull();
    expect(await screen.findByText(receipt.id)).toBeTruthy();
    expect(rpc.mock.calls[0].slice(0, 2)).toEqual([
      'diagnostics.submitFeedback', { category: 'bug', body: '示例正文', errorMessage: 'GATEWAY-403', attachments: [], includeEnvironment: true, includeExceptionContext: true, includeLogs: true },
    ]);
    expect(screen.getByText(/已在发送副本中遮盖/)).toBeTruthy();
    expect(screen.getByText(/已附 6 条事件、0 组告警计数，部分诊断缺失或已截断/)).toBeTruthy();
    expect(onSubmitted).toHaveBeenCalledExactlyOnceWith(maskedReceipt);
  });

  it('keeps input on rejection and timeout, requires a receipt, then permits retry', async () => {
    const rpc = vi.spyOn(hostBridge, 'call')
      .mockRejectedValueOnce(new BridgeRpcError({ code: -32020, message: '请稍后再试' }))
      .mockRejectedValueOnce(new Error('simulated timeout'))
      .mockResolvedValueOnce({})
      .mockResolvedValueOnce({ ...receipt, diagnosticsIncluded: true });
    const { submit, body, onSubmitted } = open();
    fireEvent.click(screen.getByRole('radio', { name: '功能建议' }));
    fireEvent.change(screen.getByLabelText(/联系方式/), { target: { value: 'test@example.invalid' } });
    for (let i = 0; i < 3; i++) {
      fireEvent.click(submit);
      expect(await screen.findByRole('alert')).toBeTruthy();
      expect(onSubmitted).not.toHaveBeenCalled();
      expect(body.value).toBe('  示例正文  ');
    }
    fireEvent.click(submit);
    expect(await screen.findByText(receipt.id)).toBeTruthy();
    expect(rpc.mock.calls[3][1]).toEqual({
      category: 'feature', body: '示例正文', contact: 'test@example.invalid', attachments: [], includeEnvironment: true, includeExceptionContext: true, includeLogs: true,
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

  it('pre-attaches an initial screenshot and error message while requiring privacy confirmation before submit', () => {
    const screenshot = new File([new Uint8Array([137, 80, 78, 71])], '当前页面截图.png', { type: 'image/png' });
    render(
      <FeedbackModal
        open
        appVersion="1.2.0"
        initialAttachments={[screenshot]}
        initialErrorMessage="RPC call 'storage.listDirectory' timed out after 15000ms."
        onClose={vi.fn()}
      />
    );
    expect(screen.getByText('当前页面截图.png')).toBeTruthy();
    expect(screen.getByText('1 / 5')).toBeTruthy();
    const errorInput = screen.getByLabelText('错误提示或错误码（选填）') as HTMLTextAreaElement;
    expect(errorInput.value).toBe("RPC call 'storage.listDirectory' timed out after 15000ms.");
    const body = screen.getByLabelText(/反馈正文/) as HTMLTextAreaElement;
    fireEvent.change(body, { target: { value: '打开 Google Drive 超时' } });
    const submit = screen.getByRole('button', { name: '提交反馈' }) as HTMLButtonElement;
    expect(submit.disabled).toBe(true);
    fireEvent.click(screen.getByRole('checkbox', { name: /我已检查/ }));
    expect(submit.disabled).toBe(false);
  });
});
