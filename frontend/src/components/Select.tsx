import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { Check, ChevronDown } from 'lucide-react';

export interface SelectOption<T extends string = string> {
  value: T;
  label: string;
}

interface SelectProps<T extends string = string> {
  id?: string;
  ariaLabel?: string;
  value: T;
  options: SelectOption<T>[];
  disabled?: boolean;
  size?: 'sm' | 'md';
  fullWidth?: boolean;
  className?: string;
  onChange: (value: T) => void;
}

export function Select<T extends string = string>({
  id,
  ariaLabel,
  value,
  options,
  disabled = false,
  size = 'md',
  fullWidth = false,
  className = '',
  onChange,
}: SelectProps<T>) {
  const [open, setOpen] = useState(false);
  const [activeIndex, setActiveIndex] = useState<number>(() =>
    Math.max(0, options.findIndex((o) => o.value === value))
  );
  const [menuStyle, setMenuStyle] = useState<{
    top: number;
    left: number;
    minWidth: number;
    openUpward: boolean;
  } | null>(null);

  const triggerRef = useRef<HTMLButtonElement>(null);
  const menuRef = useRef<HTMLDivElement>(null);

  const selectedOption = options.find((o) => o.value === value) ?? options[0];

  useEffect(() => {
    if (disabled) setOpen(false);
  }, [disabled]);

  useEffect(() => {
    if (!open) return;
    const idx = options.findIndex((o) => o.value === value);
    setActiveIndex(idx >= 0 ? idx : 0);
  }, [open, options, value]);

  useLayoutEffect(() => {
    if (!open) {
      setMenuStyle(null);
      return;
    }

    const updatePosition = () => {
      const rect = triggerRef.current?.getBoundingClientRect();
      if (!rect) return;
      const estimatedHeight = Math.min(260, options.length * 34 + 12);
      const spaceBelow = window.innerHeight - rect.bottom - 8;
      const spaceAbove = rect.top - 8;
      const openUpward = spaceBelow < estimatedHeight && spaceAbove > spaceBelow;
      const minWidth = Math.max(rect.width, 128);
      const maxLeft = Math.max(8, window.innerWidth - minWidth - 8);
      const left = Math.min(Math.max(8, rect.left), maxLeft);
      const top = openUpward ? Math.max(8, rect.top - 6) : rect.bottom + 6;
      setMenuStyle({ top, left, minWidth, openUpward });
    };

    updatePosition();
    window.addEventListener('resize', updatePosition);
    window.addEventListener('scroll', updatePosition, true);
    return () => {
      window.removeEventListener('resize', updatePosition);
      window.removeEventListener('scroll', updatePosition, true);
    };
  }, [open, options.length]);

  useEffect(() => {
    if (!open) return;

    const handlePointerDown = (event: MouseEvent) => {
      const target = event.target as Node | null;
      if (
        (triggerRef.current && triggerRef.current.contains(target)) ||
        (menuRef.current && menuRef.current.contains(target))
      ) {
        return;
      }
      setOpen(false);
    };

    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        setOpen(false);
        triggerRef.current?.focus();
      } else if (event.key === 'ArrowDown') {
        event.preventDefault();
        setActiveIndex((prev) => (prev + 1) % Math.max(1, options.length));
      } else if (event.key === 'ArrowUp') {
        event.preventDefault();
        setActiveIndex((prev) => (prev - 1 + options.length) % Math.max(1, options.length));
      } else if (event.key === 'Enter' || event.key === ' ') {
        event.preventDefault();
        const chosen = options[activeIndex];
        if (chosen) {
          onChange(chosen.value);
        }
        setOpen(false);
        triggerRef.current?.focus();
      } else if (event.key === 'Tab') {
        setOpen(false);
      }
    };

    document.addEventListener('mousedown', handlePointerDown);
    document.addEventListener('keydown', handleKeyDown, true);
    return () => {
      document.removeEventListener('mousedown', handlePointerDown);
      document.removeEventListener('keydown', handleKeyDown, true);
    };
  }, [open, options, activeIndex, onChange]);

  const sizeCls =
    size === 'sm'
      ? 'h-[26px] pl-2.5 pr-2 text-[11.5px] rounded-[6px] gap-1'
      : 'h-[32px] pl-2.5 pr-2 text-[12.5px] rounded-[7px] gap-2';

  const triggerStateCls = open
    ? 'border-[#007AFF] ring-2 ring-[#007AFF]/18 dark:border-[#409CFF] dark:ring-[#409CFF]/20 glass-input-active'
    : 'border-neutral-200/90 dark:border-white/[0.12] hover:border-neutral-300 dark:hover:border-white/[0.2] hover:bg-neutral-50 dark:hover:bg-white/[0.09] glass-surface-control';

  return (
    <div className={`relative inline-flex ${fullWidth ? 'w-full' : ''} ${className}`}>
      {/* Visually hidden native select preserves label association, form state, and keyboard/test compatibility */}
      <select
        id={id}
        aria-label={ariaLabel}
        value={value}
        disabled={disabled}
        tabIndex={-1}
        onChange={(e) => onChange(e.target.value as T)}
        className="sr-only"
      >
        {options.map((opt) => (
          <option key={opt.value} value={opt.value}>
            {opt.label}
          </option>
        ))}
      </select>

      <button
        ref={triggerRef}
        type="button"
        disabled={disabled}
        aria-haspopup="listbox"
        aria-expanded={open}
        title={ariaLabel}
        onClick={() => {
          if (!disabled) setOpen((prev) => !prev);
        }}
        onKeyDown={(e) => {
          if (disabled) return;
          if (e.key === 'ArrowDown' || e.key === 'ArrowUp' || e.key === 'Enter' || e.key === ' ') {
            if (!open) {
              e.preventDefault();
              setOpen(true);
            }
          }
        }}
        className={`${fullWidth ? 'w-full' : 'min-w-[96px]'} ${sizeCls} inline-flex items-center justify-between border bg-white dark:bg-[#23252B] text-neutral-800 dark:text-neutral-100 font-normal transition-all cursor-pointer select-none focus:outline-none focus-visible:border-[#007AFF] focus-visible:ring-2 focus-visible:ring-[#007AFF]/20 disabled:opacity-45 disabled:pointer-events-none ${triggerStateCls}`}
      >
        <span className="truncate">{selectedOption?.label ?? ''}</span>
        <ChevronDown
          className={`w-3.5 h-3.5 shrink-0 text-neutral-400 dark:text-neutral-400 glass:text-slate-600 transition-transform duration-150 ${
            open ? 'rotate-180 text-[#007AFF] dark:text-[#409CFF]' : ''
          }`}
        />
      </button>

      {open &&
        menuStyle &&
        typeof document !== 'undefined' &&
        createPortal(
          <div
            ref={menuRef}
            role="listbox"
            aria-label={ariaLabel}
            style={{
              position: 'fixed',
              top: menuStyle.top,
              left: menuStyle.left,
              minWidth: menuStyle.minWidth,
              transform: menuStyle.openUpward ? 'translateY(-100%)' : undefined,
            }}
            className="z-[120] max-h-[260px] overflow-y-auto p-1 rounded-[10px] glass:rounded-[14px] bg-white/98 dark:bg-[#26282E]/98 glass-popover backdrop-blur-2xl border border-neutral-200/90 dark:border-white/[0.12] shadow-[0_14px_34px_rgba(15,23,42,0.16),0_2px_8px_rgba(15,23,42,0.06)] dark:shadow-[0_18px_42px_rgba(0,0,0,0.52)] select-none animate-dropdown-in"
          >
            {options.map((opt, idx) => {
              const selected = opt.value === value;
              const highlighted = idx === activeIndex;
              return (
                <button
                  key={opt.value}
                  type="button"
                  role="option"
                  aria-selected={selected}
                  onMouseEnter={() => setActiveIndex(idx)}
                  onMouseDown={(e) => e.preventDefault()}
                  onClick={() => {
                    onChange(opt.value);
                    setOpen(false);
                    triggerRef.current?.focus();
                  }}
                  className={`w-full px-2.5 py-1.5 rounded-[6px] glass:rounded-[9px] text-left text-[12.5px] flex items-center justify-between gap-3 transition-colors cursor-pointer ${
                    highlighted
                      ? 'bg-[#007AFF] glass:bg-[#007AFF]/85 text-white'
                      : selected
                        ? 'bg-[#007AFF]/10 dark:bg-[#0A84FF]/16 glass:bg-white/30 text-[#007AFF] dark:text-[#409CFF] font-medium'
                        : 'text-neutral-700 dark:text-neutral-200 glass:text-slate-800 hover:bg-black/[0.04] dark:hover:bg-white/[0.06] glass:hover:bg-white/22'
                  }`}
                >
                  <span className="truncate">{opt.label}</span>
                  {selected && (
                    <Check
                      className={`w-3.5 h-3.5 shrink-0 ${
                        highlighted ? 'text-white' : 'text-[#007AFF] dark:text-[#409CFF]'
                      }`}
                    />
                  )}
                </button>
              );
            })}
          </div>,
          document.body
        )}
    </div>
  );
}
