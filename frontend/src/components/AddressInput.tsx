import { useEffect, useRef, useState } from 'react';
import { FolderOpen, Loader2 } from 'lucide-react';
import type { StorageAddress } from '../types';

interface AddressInputProps {
  initialValue: string;
  onResolve: (value: string) => Promise<StorageAddress>;
  onNavigate: (address: StorageAddress) => void;
  onCancel: () => void;
}

export function AddressInput({ initialValue, onResolve, onNavigate, onCancel }: AddressInputProps) {
  const inputRef = useRef<HTMLInputElement>(null);
  const request = useRef(0);
  const [error, setError] = useState('');
  const [pending, setPending] = useState(false);

  useEffect(() => {
    inputRef.current?.focus();
    inputRef.current?.select();
    return () => { request.current++; };
  }, []);

  const cancel = () => {
    request.current++;
    onCancel();
  };

  const submit = async (value: string) => {
    if (pending) return;
    const token = ++request.current;
    setError('');
    setPending(true);
    try {
      const address = await onResolve(value);
      if (token !== request.current) return;
      onNavigate(address);
    } catch (err) {
      if (token !== request.current) return;
      setError(err instanceof Error ? err.message : '无法打开该目录。');
      setPending(false);
    }
  };

  return (
    <div className="relative h-[32px] flex items-center gap-2 px-3 rounded-[8px] bg-white dark:bg-[#16171A] glass-input-active border border-[#007AFF]/70">
      {pending ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <FolderOpen className="w-3.5 h-3.5" />}
      <input
        ref={inputRef}
        aria-label="输入目录路径"
        aria-invalid={Boolean(error)}
        aria-describedby={error ? 'address-error' : undefined}
        defaultValue={initialValue}
        placeholder="C:\Users 或 nas:/export/folder"
        className="flex-1 min-w-0 bg-transparent text-[13px] select-text focus:outline-none"
        onBlur={cancel}
        onChange={() => {
          request.current++;
          setError('');
          setPending(false);
        }}
        onKeyDown={(event) => {
          if (event.nativeEvent.isComposing) return;
          if (event.key === 'Escape') {
            event.preventDefault();
            cancel();
          } else if (event.key === 'Enter') {
            event.preventDefault();
            void submit(event.currentTarget.value);
          }
        }}
      />
      {error && (
        <div id="address-error" role="alert" className="absolute top-full mt-1 left-0 w-full break-words rounded-lg bg-white dark:bg-[#26282C] glass-popover border border-neutral-200/80 dark:border-white/[0.1] p-2 text-xs text-rose-600 dark:text-rose-400 shadow-lg">
          {error}
        </div>
      )}
    </div>
  );
}
