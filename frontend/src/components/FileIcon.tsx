import React, { useEffect, useRef, useState } from 'react';
import {
  FileCode2,
  FileText,
  FileArchive,
  Film,
  Music,
  Settings2,
  Package,
  CornerUpRight,
  Image as ImageIcon,
} from 'lucide-react';
import { FileNode, StorageVolume } from '../types';
import { useInlinePreview } from '../services/inlinePreview';

interface FileIconProps {
  node: FileNode;
  size?: 'sm' | 'md' | 'lg' | 'xl';
  showThumbnail?: boolean;
  volume?: StorageVolume;
}

export const FileIcon: React.FC<FileIconProps> = ({
  node,
  size = 'md',
  showThumbnail = true,
  volume,
}) => {

  const boxDims = {
    sm: 'w-5 h-5',
    md: 'w-9 h-9',
    lg: 'w-16 h-16',
    xl: 'w-24 h-24',
  }[size];

  if (node.kind === 'image' && showThumbnail && size !== 'sm') {
    return <ImageThumbnail node={node} volume={volume} size={size} />;
  }

  if (node.kind === 'folder') {
    const isNfs = node.volumeId.startsWith('vol-nfs');
    const isCloud = node.volumeId.startsWith('vol-cloud');

    // Authentic macOS Finder folder SVG with subtle lighting
    const topFill = isNfs ? '#3E8EDE' : isCloud ? '#38A2E8' : '#4FA9F5';
    const bodyStart = isNfs ? '#5AA8F0' : isCloud ? '#63C0FA' : '#6CC0FF';
    const bodyEnd = isNfs ? '#2F7CD1' : isCloud ? '#2D8FD8' : '#3593E8';

    return (
      <div className={`${boxDims} relative shrink-0 flex items-center justify-center`}>
        <svg viewBox="0 0 64 54" className="w-full h-full drop-shadow-[0_1px_1.5px_rgba(0,0,0,0.12)]">
          <defs>
            <linearGradient id={`folder-${node.id}`} x1="0" y1="0" x2="0" y2="1">
              <stop offset="0%" stopColor={bodyStart} />
              <stop offset="100%" stopColor={bodyEnd} />
            </linearGradient>
          </defs>
          {/* Back tab */}
          <path
            d="M4 11C4 7.686 6.686 5 10 5h14.2c1.7 0 3.3.8 4.3 2.1l2.2 2.9H54c3.314 0 6 2.686 6 6v29c0 3.314-2.686 6-6 6H10c-3.314 0-6-2.686-6-6V11z"
            fill={topFill}
          />
          {/* Front folder flap */}
          <rect
            x="4"
            y="14"
            width="56"
            height="37"
            rx="6"
            fill={`url(#folder-${node.id})`}
          />
          {/* Top specular hairline */}
          <line
            x1="8"
            y1="15.2"
            x2="56"
            y2="15.2"
            stroke="rgba(255,255,255,0.45)"
            strokeWidth="1.2"
            strokeLinecap="round"
          />
        </svg>
      </div>
    );
  }

  if (node.kind === 'symlink') {
    return (
      <div className={`${boxDims} relative shrink-0 flex items-center justify-center`}>
        <svg viewBox="0 0 64 54" className="w-full h-full drop-shadow-[0_1px_1.5px_rgba(0,0,0,0.12)]">
          <path
            d="M4 11C4 7.686 6.686 5 10 5h14.2c1.7 0 3.3.8 4.3 2.1l2.2 2.9H54c3.314 0 6 2.686 6 6v29c0 3.314-2.686 6-6 6H10c-3.314 0-6-2.686-6-6V11z"
            fill="#64748B"
          />
          <rect x="4" y="14" width="56" height="37" rx="6" fill="#94A3B8" />
        </svg>
        <span className="absolute -bottom-0.5 -right-0.5 bg-white dark:bg-neutral-900 glass:bg-white/60 glass:backdrop-blur-md rounded-sm p-0.5 ring-1 ring-black/15 dark:ring-white/20 glass:ring-slate-900/[0.14] text-neutral-700 dark:text-neutral-200">
          <CornerUpRight className={size === 'sm' ? 'w-2.5 h-2.5' : 'w-3 h-3'} />
        </span>
      </div>
    );
  }

  // Document sheet style for files
  const ext = (node.extension || '').toUpperCase().slice(0, 4);

  const iconColorMap: Record<FileNode['kind'], string> = {
    folder: 'text-sky-500',
    code: 'text-[#007AFF] dark:text-[#409CFF]',
    document: 'text-neutral-600 dark:text-neutral-300',
    image: 'text-violet-500 dark:text-violet-400',
    archive: 'text-amber-600 dark:text-amber-400',
    video: 'text-rose-500 dark:text-rose-400',
    audio: 'text-emerald-600 dark:text-emerald-400',
    config: 'text-teal-600 dark:text-teal-400',
    symlink: 'text-slate-500',
    binary: 'text-slate-600 dark:text-slate-300',
  };

  const InnerGlyph = () => {
    const cls = size === 'sm' ? 'w-3 h-3' : size === 'md' ? 'w-4 h-4' : 'w-6 h-6';
    switch (node.kind) {
      case 'code':
        return <FileCode2 className={`${cls} ${iconColorMap.code}`} />;
      case 'archive':
        return <FileArchive className={`${cls} ${iconColorMap.archive}`} />;
      case 'video':
        return <Film className={`${cls} ${iconColorMap.video}`} />;
      case 'audio':
        return <Music className={`${cls} ${iconColorMap.audio}`} />;
      case 'config':
        return <Settings2 className={`${cls} ${iconColorMap.config}`} />;
      case 'binary':
        return <Package className={`${cls} ${iconColorMap.binary}`} />;
      case 'image':
        return <ImageIcon className={`${cls} ${iconColorMap.image}`} />;
      default:
        return <FileText className={`${cls} ${iconColorMap.document}`} />;
    }
  };

  if (size === 'sm') {
    return (
      <div className="w-5 h-5 shrink-0 flex items-center justify-center rounded-[4px] bg-white dark:bg-neutral-800 glass:bg-white/45 glass:backdrop-blur-sm border border-neutral-200/90 dark:border-neutral-700/80 glass:border-slate-900/[0.12]">
        <InnerGlyph />
      </div>
    );
  }

  return (
    <div
      className={`${boxDims} relative shrink-0 flex flex-col items-center justify-center rounded-[7px] bg-gradient-to-b from-white to-neutral-50 dark:from-neutral-800 dark:to-neutral-850 border border-neutral-200/90 dark:border-neutral-700/80 shadow-[0_1px_2px_rgba(0,0,0,0.06)]`}
    >
      {/* Subtle dog-ear corner */}
      <span
        aria-hidden="true"
        className="absolute top-0 right-0 w-2.5 h-2.5 bg-neutral-100 dark:bg-neutral-700/80 rounded-bl-[3px] border-b border-l border-neutral-200 dark:border-neutral-600/80"
      />
      <InnerGlyph />
      {size !== 'md' && ext && (
        <span className="mt-1 text-[9px] font-semibold tracking-wider text-neutral-500 dark:text-neutral-400 font-mono">
          {ext}
        </span>
      )}
    </div>
  );
};

const thumbnailTargets = new Map<Element, (visible: boolean) => void>();
let thumbnailObserver: IntersectionObserver | undefined;

function ImageThumbnail({ node, volume, size }: FileIconProps & { size: 'md' | 'lg' | 'xl' }) {
  const holder = useRef<HTMLDivElement>(null);
  const [visible, setVisible] = useState(false);
  const [broken, setBroken] = useState<string>();
  useEffect(() => {
    const target = holder.current;
    if (!target || typeof IntersectionObserver === 'undefined') return;
    thumbnailObserver ??= new IntersectionObserver((entries) => {
      for (const entry of entries) thumbnailTargets.get(entry.target)?.(entry.isIntersecting);
    });
    thumbnailTargets.set(target, setVisible);
    thumbnailObserver.observe(target);
    return () => {
      thumbnailObserver?.unobserve(target);
      thumbnailTargets.delete(target);
      if (!thumbnailTargets.size) {
        thumbnailObserver?.disconnect();
        thumbnailObserver = undefined;
      }
    };
  }, []);

  const { content } = useInlinePreview(node, volume, true, visible);
  const thumbSize = {
    md: 'w-9 h-7 rounded-[4px]',
    lg: 'w-20 h-15 rounded-md',
    xl: 'w-28 h-20 rounded-lg',
  }[size];

  return (
    <div ref={holder} className="flex items-center justify-center shrink-0">
      {content?.imageUrl && content.imageUrl !== broken ? (
        <img src={content.imageUrl} alt={node.name} title={content.imageDimensions} draggable={false} referrerPolicy="no-referrer"
          className={`${thumbSize} object-cover ring-1 ring-black/10 dark:ring-white/15 shadow-xs`}
          onError={() => setBroken(content.imageUrl)}
        />
      ) : (
        <FileIcon node={node} size={size} showThumbnail={false} />
      )}
    </div>
  );
}
