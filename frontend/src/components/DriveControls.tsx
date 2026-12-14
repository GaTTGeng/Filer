import { useState } from 'react';
import type { StorageVolume } from '../types';
import { Checkbox } from './Checkbox';

export const DriveLetterSelect = ({ label, value, onChange, disabled }: {
  label: string;
  value: string;
  onChange: (letter: string) => void;
  disabled?: boolean;
}) => (
  <select
    className="rounded-md border border-black/10 dark:border-white/15 bg-white dark:bg-neutral-800 px-1.5 py-1"
    aria-label={label}
    value={value}
    disabled={disabled}
    onChange={(e) => onChange(e.target.value)}
  >
    <option value="">仅应用内</option>
    {['W:', 'V:', 'U:', 'T:'].map((letter) => <option key={letter}>{letter}</option>)}
  </select>
);

export const DriveControls = ({ volume, onChange }: {
  volume: StorageVolume;
  onChange: (volume: StorageVolume, letter: string, map: boolean) => Promise<void>;
}) => {
  const [letter, setLetter] = useState('');
  const [busy, setBusy] = useState(false);
  const current = volume.driveLetter;
  const [allowWrite, setAllowWrite] = useState(false);
  const canApply = !!current || (!!letter && (volume.readOnly || allowWrite));
  const apply = async () => {
    if (busy || !canApply) return;
    setBusy(true);
    try {
      await onChange(volume, current || letter, !current);
      setLetter('');
      setAllowWrite(false);
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="ml-8 mr-2 mb-1.5 text-[11px] text-neutral-600 dark:text-neutral-300">
      <div className="flex items-center gap-2">
        {current ? <span>{current} · {volume.readOnly ? '只读' : '读写'}</span> : (
          <DriveLetterSelect label={`选择盘符：${volume.name}`} value={letter} disabled={busy} onChange={(value) => { setLetter(value); setAllowWrite(false); }} />
        )}
        <button type="button" className="text-[#007AFF] dark:text-[#53A4FF] disabled:opacity-50"
          disabled={busy || !canApply} onClick={() => void apply()}>
          {busy ? '处理中…' : current ? '取消映射' : '映射盘符'}
        </button>
      </div>
      {letter && !current && (
        volume.readOnly ? <p className="mt-1">需安装 Dokany 2.x。当前会话中的其他应用可读取该卷。</p> : (
          <label className="mt-1.5 flex items-start gap-2 cursor-pointer select-none">
            <Checkbox
              size="sm"
              className="mt-0.5"
              checked={allowWrite}
              disabled={busy}
              onChange={(e) => setAllowWrite(e.target.checked)}
            />
            <span>允许读写盘符（实验性，需 Dokany 2.x）。当前会话的其他应用可修改或永久删除共享文件。</span>
          </label>
        )
      )}
    </div>
  );
};
