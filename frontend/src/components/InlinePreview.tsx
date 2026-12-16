import { useState } from 'react';
import { Loader2 } from 'lucide-react';
import type { FileNode, StorageVolume } from '../types';
import { filerApi } from '../services/filerApi';
import { useInlinePreview } from '../services/inlinePreview';
import { FileIcon } from './FileIcon';

interface InlinePreviewProps {
  node: FileNode;
  volume?: StorageVolume;
  gallery?: boolean;
}

export function InlinePreview(props: InlinePreviewProps) {
  const { node } = props;
  return <PreviewContent key={JSON.stringify([node.id, node.modifiedAt, node.changedAt, node.sizeBytes])} {...props} />;
}

function PreviewContent({ node, volume, gallery }: InlinePreviewProps) {
  const { content, loading } = useInlinePreview(node, volume);
  const [imageDimensions, setImageDimensions] = useState(node.imageDimensions);
  const [failed, setFailed] = useState(false);
  const src = content?.streamId ? filerApi.getPreviewStreamUrl(content.streamId) : content?.imageUrl;
  const mediaSize = gallery ? 'max-h-[44vh] max-w-full' : 'max-h-44 max-w-full';

  if (loading) {
    return <div role="status" className="flex gap-2 items-center p-4 text-xs text-neutral-500">
      <Loader2 className="w-4 h-4 animate-spin" />正在加载预览...
    </div>;
  }
  if (content?.kind === 'text') {
    return (
      <div className={`w-full overflow-hidden rounded-lg text-left bg-white dark:bg-neutral-900 glass-surface-control border border-neutral-200 dark:border-white/10 ${gallery ? 'max-w-2xl' : 'mb-3'}`}>
        <div className="px-3 py-1.5 text-xs text-neutral-500">内容摘要</div>
        <pre className={`px-3 pb-3 text-xs text-neutral-800 dark:text-neutral-200 font-mono overflow-auto whitespace-pre-wrap break-words select-text ${gallery ? 'max-h-[38vh]' : 'max-h-36'}`}>
          {content.textContent || '空文本文件'}
        </pre>
      </div>
    );
  }
  if (src && !failed) {
    const onError = () => setFailed(true);
    if (content?.kind === 'image') {
      return (
        <figure className="flex flex-col items-center max-w-full min-h-0 mb-2">
          <img src={src} alt={node.name} referrerPolicy="no-referrer" onError={onError}
            className={`object-contain min-h-0 rounded-lg shadow-sm ${mediaSize}`}
            onLoad={({ currentTarget: image }) => {
              if (image.naturalWidth && image.naturalHeight) {
                setImageDimensions(`${image.naturalWidth} × ${image.naturalHeight}`);
              }
            }}
          />
          {imageDimensions && <figcaption className="mt-1 text-xs text-neutral-500 font-mono-tabular">分辨率 {imageDimensions}</figcaption>}
        </figure>
      );
    }
    if (content?.kind === 'video' || content?.kind === 'audio') {
      const Media = content.kind;
      return <Media src={src} controls preload="none" aria-label={node.name} onError={onError}
        onKeyDown={(e) => e.stopPropagation()} className={`w-full mb-2 rounded-lg ${mediaSize}`} />;
    }
  }
  return <div className="my-2"><FileIcon node={node} size="xl" showThumbnail={false} /></div>;
}
