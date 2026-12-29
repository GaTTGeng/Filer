import React, { useEffect } from 'react';
import { hostBridge } from '../bridge/hostBridge';

let openOverlays = 0;
function syncNativeBackdrop(visible: boolean) {
  // Browser previews and older desktop hosts need no native frame update.
  void hostBridge.windowControls.setModalBackdrop(visible).catch(() => {});
}

interface ModalOverlayProps {
  children: React.ReactNode;
  onBackdropClick?: () => void;
  onBackdropMouseDown?: () => void;
  role?: 'dialog' | 'alertdialog';
  ariaModal?: boolean;
  ariaLabelledBy?: string;
  ariaLabel?: string;
  className?: string;
}

/**
 * Full-viewport modal overlay whose backdrop-blur layer extends beyond viewport edges
 * (-inset-12 inside overflow-hidden) so Chromium/WebView2 never renders an unblurred
 * bright halo along the 4 window borders.
 */
export const ModalOverlay: React.FC<ModalOverlayProps> = ({
  children,
  onBackdropClick,
  onBackdropMouseDown,
  role,
  ariaModal,
  ariaLabelledBy,
  ariaLabel,
  className = 'p-4',
}) => {
  useEffect(() => {
    if (!window.chrome?.webview) return;
    if (++openOverlays === 1) syncNativeBackdrop(true);
    return () => {
      if (--openOverlays === 0) syncNativeBackdrop(false);
    };
  }, []);

  return (
    <div
      role={role}
      aria-modal={ariaModal}
      aria-labelledby={ariaLabelledBy}
      aria-label={ariaLabel}
      onClick={(e) => {
        if (e.target === e.currentTarget) {
          onBackdropClick?.();
        }
      }}
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) {
          onBackdropMouseDown?.();
        }
      }}
      className={`fixed inset-0 z-50 flex items-center justify-center overflow-hidden ${className}`}
    >
      <div
        aria-hidden="true"
        className="pointer-events-none absolute -inset-12 bg-black/42 dark:bg-black/58 glass:bg-slate-900/[0.08] backdrop-blur-md glass:backdrop-blur-[2px]"
      />
      <div
        className="relative z-10 w-full flex items-center justify-center"
        onClick={(e) => {
          if (e.target === e.currentTarget) {
            onBackdropClick?.();
          }
        }}
        onMouseDown={(e) => {
          if (e.target === e.currentTarget) {
            onBackdropMouseDown?.();
          }
        }}
      >
        {children}
      </div>
    </div>
  );
};
