import React, { useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { HelpCircle } from 'lucide-react';

interface HelpTipProps {
  text: string;
  placement?: 'top' | 'bottom' | 'right' | 'left';
  ariaLabel?: string;
  className?: string;
}

/**
 * Compact inline `?` help icon that reveals concise explanatory copy on hover/focus,
 * keeping forms and settings panels clean and uncluttered.
 */
export const HelpTip: React.FC<HelpTipProps> = ({
  text,
  placement = 'top',
  ariaLabel = '说明',
  className = '',
}) => {
  const [visible, setVisible] = useState(false);
  const [coords, setCoords] = useState<{ top: number; left: number; actualPlacement: 'top' | 'bottom' | 'right' | 'left' }>({
    top: 0,
    left: 0,
    actualPlacement: placement,
  });
  const triggerRef = useRef<HTMLSpanElement>(null);
  const timerRef = useRef<number | null>(null);

  const clearTimer = () => {
    if (timerRef.current !== null) {
      window.clearTimeout(timerRef.current);
      timerRef.current = null;
    }
  };

  useEffect(() => () => clearTimer(), []);

  const updatePosition = () => {
    const el = triggerRef.current;
    if (!el) return;
    const rect = el.getBoundingClientRect();
    const gap = 8;
    let actualPlacement = placement;

    if (placement === 'top' && rect.top < 72) {
      actualPlacement = 'bottom';
    } else if (placement === 'bottom' && window.innerHeight - rect.bottom < 72) {
      actualPlacement = 'top';
    }

    let top = 0;
    let left = 0;

    if (actualPlacement === 'top') {
      top = rect.top - gap;
      left = rect.left + rect.width / 2;
    } else if (actualPlacement === 'bottom') {
      top = rect.bottom + gap;
      left = rect.left + rect.width / 2;
    } else if (actualPlacement === 'right') {
      top = rect.top + rect.height / 2;
      left = rect.right + gap;
    } else {
      top = rect.top + rect.height / 2;
      left = rect.left - gap;
    }

    if (actualPlacement === 'top' || actualPlacement === 'bottom') {
      left = Math.max(140, Math.min(window.innerWidth - 140, left));
    }

    setCoords({ top, left, actualPlacement });
  };

  const show = (immediate = false) => {
    clearTimer();
    if (immediate) {
      updatePosition();
      setVisible(true);
      return;
    }
    timerRef.current = window.setTimeout(() => {
      updatePosition();
      setVisible(true);
    }, 120);
  };

  const hide = () => {
    clearTimer();
    setVisible(false);
  };

  const transformClass =
    coords.actualPlacement === 'bottom'
      ? '-translate-x-1/2'
      : coords.actualPlacement === 'top'
        ? '-translate-x-1/2 -translate-y-full'
        : coords.actualPlacement === 'right'
          ? '-translate-y-1/2'
          : '-translate-x-full -translate-y-1/2';

  return (
    <span
      ref={triggerRef}
      role="img"
      tabIndex={0}
      aria-label={ariaLabel}
      onMouseEnter={() => show(false)}
      onMouseLeave={hide}
      onFocus={() => show(true)}
      onBlur={hide}
      onClick={(e) => {
        e.stopPropagation();
        e.preventDefault();
        if (visible) hide();
        else show(true);
      }}
      onKeyDown={(e) => {
        if (e.key === 'Escape') {
          hide();
        }
      }}
      className={`inline-flex items-center justify-center align-middle text-neutral-400 hover:text-neutral-600 dark:text-neutral-500 dark:hover:text-neutral-200 focus-visible:outline-none focus-visible:text-[#007AFF] transition-colors cursor-help shrink-0 ${className}`}
    >
      <HelpCircle className="w-3.5 h-3.5" />
      {visible &&
        createPortal(
          <div
            role="tooltip"
            style={{ top: coords.top, left: coords.left }}
            className={`fixed z-[80] pointer-events-none select-none ${transformClass}`}
          >
            <div className="max-w-[260px] px-2.5 py-1.5 rounded-[8px] bg-neutral-900/94 dark:bg-[#2C2E34]/98 glass:bg-slate-900/90 text-white dark:text-neutral-100 border border-white/[0.12] shadow-[0_8px_24px_rgba(0,0,0,0.24)] backdrop-blur-xl text-[11.5px] font-normal leading-relaxed whitespace-normal text-left">
              {text}
            </div>
          </div>,
          document.body
        )}
    </span>
  );
};
