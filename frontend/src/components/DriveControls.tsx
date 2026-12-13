import { useState } from 'react';
import type { StorageVolume } from '../types';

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
  const apply = async () => {
    if (busy || (!current && !letter)) return;
    setBusy(true);
    try {
      await onChange(volume, current || letter, !current);
      setLetter('');
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="ml-8 mr-2 mb-1.5 text-[11px] text-neutral-600 dark:text-neutral-300">
      <div className="flex items-center gap-2">
        {current ? <span>{current} · 只读</span> : (
          <DriveLetterSelect label={`选择盘符：${volume.name}`} value={letter} disabled={busy} onChange={setLetter} />
        )}
        <button type="button" className="text-[#007AFF] dark:text-[#53A4FF] disabled:opacity-50"
          disabled={busy || (!current && !letter)} onClick={() => void apply()}>
          {busy ? '处理中…' : current ? '取消映射' : '映射盘符'}
        </button>
      </div>
      {letter && !current && (
        <p className="mt-1">需安装 Dokany 2.x。当前会话中的其他应用可读取该卷。</p>
      )}
    </div>
  );
};
