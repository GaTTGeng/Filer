import React, { useId } from 'react';

interface FilerAppIconProps {
  className?: string;
}

/**
 * Official Filer application icon matching backend/src/Filer.Desktop/Assets/filer.svg.
 */
export const FilerAppIcon: React.FC<FilerAppIconProps> = ({ className = 'w-11 h-11' }) => {
  const uid = useId().replace(/:/g, '');
  const bgId = `filer-bg-${uid}`;
  const backId = `filer-back-${uid}`;
  const frontId = `filer-front-${uid}`;

  return (
    <svg
      xmlns="http://www.w3.org/2000/svg"
      viewBox="0 0 256 256"
      className={className}
      aria-hidden="true"
    >
      <defs>
        <linearGradient id={bgId} x1="0" y1="0" x2="0" y2="1">
          <stop offset="0%" stopColor="#38A3FF" />
          <stop offset="100%" stopColor="#0066E6" />
        </linearGradient>
        <linearGradient id={backId} x1="0" y1="0" x2="0" y2="1">
          <stop offset="0%" stopColor="#E8F4FF" />
          <stop offset="100%" stopColor="#C8E3FF" />
        </linearGradient>
        <linearGradient id={frontId} x1="0" y1="0" x2="0" y2="1">
          <stop offset="0%" stopColor="#FFFFFF" />
          <stop offset="100%" stopColor="#EBF5FF" />
        </linearGradient>
      </defs>
      <rect x="12" y="12" width="232" height="232" rx="52" fill={`url(#${bgId})`} />
      <rect
        x="18"
        y="18"
        width="220"
        height="220"
        rx="46"
        fill="none"
        stroke="#FFFFFF"
        strokeOpacity="0.22"
        strokeWidth="3"
      />
      <path
        d="M56 76 C56 66 64 58 74 58 L112 58 C118 58 123 61 127 66 L136 78 L182 78 C192 78 200 86 200 96 L200 180 C200 190 192 198 182 198 L74 198 C64 198 56 190 56 180 Z"
        fill={`url(#${backId})`}
      />
      <rect x="56" y="92" width="144" height="106" rx="16" fill={`url(#${frontId})`} />
      <rect x="74" y="114" width="30" height="62" rx="6" fill="#007AFF" fillOpacity="0.16" />
      <rect x="81" y="124" width="16" height="5" rx="2.5" fill="#007AFF" />
      <rect x="81" y="136" width="16" height="5" rx="2.5" fill="#007AFF" fillOpacity="0.6" />
      <rect x="81" y="148" width="16" height="5" rx="2.5" fill="#007AFF" fillOpacity="0.6" />
      <rect x="116" y="120" width="66" height="10" rx="5" fill="#007AFF" fillOpacity="0.85" />
      <rect x="116" y="140" width="52" height="8" rx="4" fill="#007AFF" fillOpacity="0.45" />
      <rect x="116" y="156" width="60" height="8" rx="4" fill="#007AFF" fillOpacity="0.28" />
    </svg>
  );
};
