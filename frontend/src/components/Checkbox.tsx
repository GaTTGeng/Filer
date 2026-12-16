import React, { useEffect, useRef } from 'react';
import { Check, Minus } from 'lucide-react';

export interface CheckboxProps
  extends Omit<React.InputHTMLAttributes<HTMLInputElement>, 'type' | 'size'> {
  indeterminate?: boolean;
  size?: 'sm' | 'md';
}

export const Checkbox: React.FC<CheckboxProps> = ({
  checked = false,
  indeterminate = false,
  disabled = false,
  size = 'md',
  className = '',
  ...rest
}) => {
  const inputRef = useRef<HTMLInputElement>(null);

  useEffect(() => {
    if (inputRef.current) {
      inputRef.current.indeterminate = indeterminate;
    }
  }, [indeterminate]);

  const active = Boolean(checked || indeterminate);
  const boxSizeClass = size === 'sm' ? 'w-3.5 h-3.5 rounded-[4px]' : 'w-4 h-4 rounded-[5px]';
  const iconSizeClass = size === 'sm' ? 'w-2.5 h-2.5' : 'w-3 h-3';

  return (
    <span
      className={`relative inline-flex items-center justify-center shrink-0 align-middle select-none ${boxSizeClass} ${className}`}
    >
      <input
        ref={inputRef}
        type="checkbox"
        checked={checked}
        disabled={disabled}
        className="peer absolute inset-0 m-0 h-full w-full opacity-0 cursor-pointer disabled:cursor-not-allowed"
        {...rest}
      />
      <span
        aria-hidden="true"
        className={[
          'pointer-events-none flex items-center justify-center w-full h-full border transition-[transform,background-color,border-color,box-shadow,opacity] duration-150 ease-out',
          boxSizeClass,
          'peer-focus-visible:ring-2 peer-focus-visible:ring-[#007AFF]/45 dark:peer-focus-visible:ring-[#0A84FF]/55 peer-focus-visible:ring-offset-1 peer-focus-visible:ring-offset-white dark:peer-focus-visible:ring-offset-[#1E2025]',
          'peer-active:scale-[0.92] peer-disabled:opacity-45 peer-disabled:scale-100',
          active
            ? 'bg-gradient-to-b from-[#1A88FF] to-[#007AFF] dark:from-[#1A8CFF] dark:to-[#0A84FF] border-[#006FE6] dark:border-[#2E96FF]/85 text-white shadow-[0_1px_2px_rgba(0,122,255,0.28),inset_0_0.5px_0_rgba(255,255,255,0.3)] dark:shadow-[0_1px_2px_rgba(0,0,0,0.35),inset_0_0.5px_0_rgba(255,255,255,0.24)] peer-hover:brightness-[1.05]'
            : 'bg-white/95 dark:bg-white/[0.06] glass:bg-white/22 border-black/[0.22] dark:border-white/[0.24] glass:border-slate-900/[0.18] shadow-[inset_0_1px_1px_rgba(0,0,0,0.04)] dark:shadow-[inset_0_1px_0_rgba(255,255,255,0.04)] glass:shadow-[inset_1px_1px_2px_rgba(255,255,255,0.26)] peer-hover:border-black/[0.38] dark:peer-hover:border-white/[0.42] glass:peer-hover:border-slate-900/[0.30] peer-hover:bg-neutral-50 dark:peer-hover:bg-white/[0.11] glass:peer-hover:bg-white/34',
        ].join(' ')}
      >
        {indeterminate ? (
          <Minus
            className={`${iconSizeClass} transition-all duration-150 ease-out scale-100 opacity-100`}
            strokeWidth={3}
          />
        ) : (
          <Check
            className={`${iconSizeClass} transition-all duration-150 ease-out ${
              checked ? 'scale-100 opacity-100' : 'scale-75 opacity-0'
            }`}
            strokeWidth={3}
          />
        )}
      </span>
    </span>
  );
};
