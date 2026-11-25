import React, { useState, useRef, useEffect } from 'react';
import { createPortal } from 'react-dom';

interface TooltipProps {
  label: string;
  shortcut?: string;
  placement?: 'bottom' | 'top' | 'right' | 'left';
  children: React.ReactElement;
  disabled?: boolean;
}

export const Tooltip: React.FC<TooltipProps> = ({
  label,
  shortcut,
  placement = 'bottom',
  children,
  disabled = false,
}) => {
  const [visible, setVisible] = useState(false);
  const [coords, setCoords] = useState<{ top: number; left: number }>({ top: 0, left: 0 });
  const triggerRef = useRef<HTMLSpanElement>(null);
  const timerRef = useRef<number | null>(null);

  const clearTimer = () => {
    if (timerRef.current !== null) {
      window.clearTimeout(timerRef.current);
      timerRef.current = null;
    }
  };

  useEffect(() => {
    return () => clearTimer();
  }, []);

  const updatePosition = () => {
    const el = triggerRef.current;
    if (!el) return;
    const rect = el.getBoundingClientRect();
    const gap = 8;

    let top = 0;
    let left = 0;

    if (placement === 'bottom') {
      top = rect.bottom + gap;
      left = rect.left + rect.width / 2;
    } else if (placement === 'top') {
      top = rect.top - gap;
      left = rect.left + rect.width / 2;
    } else if (placement === 'right') {
      top = rect.top + rect.height / 2;
      left = rect.right + gap;
    } else {
      top = rect.top + rect.height / 2;
      left = rect.left - gap;
    }

    // Clamp horizontally so tooltips near viewport edges never clip
    if (placement === 'bottom' || placement === 'top') {
      left = Math.max(64, Math.min(window.innerWidth - 64, left));
    }

    setCoords({ top, left });
  };

  const handleEnter = () => {
    if (disabled) return;
    clearTimer();
    timerRef.current = window.setTimeout(() => {
      updatePosition();
      setVisible(true);
    }, 240);
  };

  const handleLeave = () => {
    clearTimer();
    setVisible(false);
  };

  const transformClass =
    placement === 'bottom'
      ? '-translate-x-1/2'
      : placement === 'top'
        ? '-translate-x-1/2 -translate-y-full'
        : placement === 'right'
          ? '-translate-y-1/2'
          : '-translate-x-full -translate-y-1/2';

  return (
    <span
      ref={triggerRef}
      onMouseEnter={handleEnter}
      onMouseLeave={handleLeave}
      onMouseDown={handleLeave}
      className="inline-flex items-center"
    >
      {children}
      {visible &&
        createPortal(
          <div
            role="tooltip"
            style={{ top: coords.top, left: coords.left }}
            className={`fixed z-[70] pointer-events-none select-none ${transformClass}`}
          >
            <div className="px-2.5 py-1 rounded-[7px] bg-neutral-900/92 dark:bg-[#2C2E34]/96 text-white dark:text-neutral-100 border border-white/[0.12] shadow-[0_6px_18px_rgba(0,0,0,0.22)] backdrop-blur-xl flex items-center gap-1.5 text-[11.5px] font-medium leading-tight whitespace-nowrap">
              <span>{label}</span>
              {shortcut && (
                <span className="font-mono text-[10.5px] text-neutral-400 dark:text-neutral-400">
                  {shortcut}
                </span>
              )}
            </div>
          </div>,
          document.body
        )}
    </span>
  );
};
