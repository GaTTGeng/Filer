import React, { useEffect, useRef, useState } from 'react';
import {
  FolderOpen,
  Eye,
  Pencil,
  Copy,
  Scissors,
  ClipboardPaste,
  Trash2,
  Info,
  FolderPlus,
  FileText,
  FileCode2,
  FileSpreadsheet,
  FileJson,
  Presentation,
  Table,
  Plus,
  ChevronRight,
  ExternalLink,
  RotateCcw,
  FolderSearch,
  Link2,
  Star,
  RefreshCw,
  X,
} from 'lucide-react';
import { ContextMenuState, FileNode, StorageAddress } from '../types';
import { STORAGE_ROOT_PATH } from '../utils/storagePath';
import { NEW_FILE_TEMPLATES, NewFileTemplate } from '../utils/newFileTemplates';

interface ContextMenuProps {
  menu: ContextMenuState | null;
  targetNode: FileNode | null;
  canPaste: boolean;
  canModifySelection: boolean;
  isTrashView: boolean;
  canCreateFolder: boolean;
  canRevealInExplorer: boolean;
  canCopyPath: boolean;
  canMoveToTrash?: boolean;
  onClose: () => void;
  onOpen: (node: FileNode) => void;
  onOpenInNewTab: (address: StorageAddress) => void;
  onQuickLook: (node: FileNode) => void;
  onRevealInExplorer: () => void;
  onCopyFullPath: () => void;
  onStartRename: (nodeId: string) => void;
  onCopy: () => void;
  onCut: () => void;
  onPaste: () => void;
  onDelete: () => void;
  onPermanentDelete: () => void;
  onRestore: () => void;
  onShowInfo: () => void;
  onNewFolder: () => void;
  onNewFile: (template?: NewFileTemplate) => void;
  onToggleStar: (id: string) => void;
  onRemoveRecent?: (node: FileNode) => void;
  onRefresh: () => void;
}

function renderTemplateIcon(id: string) {
  switch (id) {
    case 'docx':
      return <FileText className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF] group-hover/item:text-white" />;
    case 'xlsx':
      return <FileSpreadsheet className="w-3.5 h-3.5 shrink-0 text-emerald-600 dark:text-emerald-400 group-hover/item:text-white" />;
    case 'pptx':
      return <Presentation className="w-3.5 h-3.5 shrink-0 text-orange-500 dark:text-orange-400 group-hover/item:text-white" />;
    case 'json':
      return <FileJson className="w-3.5 h-3.5 shrink-0 text-amber-600 dark:text-amber-400 group-hover/item:text-white" />;
    case 'csv':
      return <Table className="w-3.5 h-3.5 shrink-0 text-teal-600 dark:text-teal-400 group-hover/item:text-white" />;
    case 'html':
    case 'yaml':
    case 'py':
      return <FileCode2 className="w-3.5 h-3.5 shrink-0 text-indigo-500 dark:text-indigo-400 group-hover/item:text-white" />;
    default:
      return <FileText className="w-3.5 h-3.5 shrink-0 text-neutral-500 dark:text-neutral-400 group-hover/item:text-white" />;
  }
}

export const ContextMenu: React.FC<ContextMenuProps> = ({
  menu,
  targetNode,
  canPaste,
  canModifySelection,
  isTrashView,
  canCreateFolder,
  canRevealInExplorer,
  canCopyPath,
  canMoveToTrash = true,
  onClose,
  onOpen,
  onOpenInNewTab,
  onQuickLook,
  onRevealInExplorer,
  onCopyFullPath,
  onStartRename,
  onCopy,
  onCut,
  onPaste,
  onDelete,
  onPermanentDelete,
  onRestore,
  onShowInfo,
  onNewFolder,
  onNewFile,
  onToggleStar,
  onRemoveRecent,
  onRefresh,
}) => {
  const ref = useRef<HTMLDivElement>(null);
  const [newSubmenuOpen, setNewSubmenuOpen] = useState(false);

  useEffect(() => {
    setNewSubmenuOpen(false);
  }, [menu]);

  useEffect(() => {
    if (!menu) return;
    const handleOutside = (e: MouseEvent) => {
      if (ref.current && !ref.current.contains(e.target as Node)) {
        onClose();
      }
    };
    const handleEsc = (e: KeyboardEvent) => {
      if (e.key !== 'Escape') return;
      // Consume this before the window's selection handler runs.
      e.preventDefault();
      e.stopPropagation();
      onClose();
    };
    document.addEventListener('mousedown', handleOutside);
    document.addEventListener('keydown', handleEsc);
    return () => {
      document.removeEventListener('mousedown', handleOutside);
      document.removeEventListener('keydown', handleEsc);
    };
  }, [menu, onClose]);

  if (!menu) return null;

  // Keep inside viewport bounds
  const left = Math.min(menu.x, window.innerWidth - 236);
  const top = Math.max(8, Math.min(menu.y, window.innerHeight - 440));
  const openSubmenuLeft = left + 224 + 224 > window.innerWidth - 12;

  const deleteItemCls =
    'w-full px-2.5 py-1.5 rounded-[6px] flex items-center justify-between gap-4 text-[12.5px] text-rose-600 dark:text-rose-400 hover:bg-rose-600 hover:text-white transition-colors cursor-pointer disabled:opacity-35 disabled:pointer-events-none';
  const itemCls =
    'group/item w-full px-2.5 py-1.5 rounded-[6px] flex items-center justify-between gap-4 text-[12.5px] text-neutral-800 dark:text-neutral-200 hover:bg-[#007AFF] hover:text-white transition-colors cursor-pointer disabled:opacity-35 disabled:pointer-events-none';

  const docTemplates = NEW_FILE_TEMPLATES.filter((t) => t.group === 'document');
  const codeTemplates = NEW_FILE_TEMPLATES.filter((t) => t.group === 'code');

  return (
    <div
      ref={ref}
      style={{ left, top }}
      className="fixed z-50 w-[224px] p-1.5 rounded-[11px] bg-white/95 dark:bg-[#26282C]/96 glass-popover backdrop-blur-2xl border border-black/10 dark:border-white/[0.12] shadow-xl select-none"
    >
      {targetNode ? (
        <>
          {!targetNode.recycleBinItem && (
            <button
              type="button"
              onClick={() => {
                onOpen(targetNode);
                onClose();
              }}
              className={itemCls}
            >
              <span className="flex items-center gap-2">
                <FolderOpen className="w-3.5 h-3.5" />
                <span>打开</span>
              </span>
              <span className="text-[11px] opacity-60">Enter</span>
            </button>
          )}

          {targetNode.kind === 'folder' && !isTrashView && (
            <button
              type="button"
              onClick={() => {
                onOpenInNewTab({
                  volumeId: targetNode.volumeId,
                  path: targetNode.path ?? STORAGE_ROOT_PATH,
                });
                onClose();
              }}
              className={itemCls}
            >
              <span className="flex items-center gap-2">
                <ExternalLink className="w-3.5 h-3.5" />
                <span>在新标签页中打开</span>
              </span>
            </button>
          )}

          {targetNode.kind !== 'folder' && !targetNode.recycleBinItem && !targetNode.trashed && (
            <button
              type="button"
              onClick={() => {
                onQuickLook(targetNode);
                onClose();
              }}
              className={itemCls}
            >
              <span className="flex items-center gap-2">
                <Eye className="w-3.5 h-3.5" />
                <span>快速预览</span>
              </span>
              <span className="text-[11px] opacity-60">Space</span>
            </button>
          )}

          <button
            type="button"
            onClick={() => {
              onShowInfo();
              onClose();
            }}
            className={itemCls}
          >
            <span className="flex items-center gap-2">
              <Info className="w-3.5 h-3.5" />
              <span>显示简介</span>
            </span>
            <span className="text-[11px] opacity-60">Ctrl+I</span>
          </button>

          {!isTrashView && !targetNode.trashed && (
            <button
              type="button"
              className={itemCls}
              onClick={() => {
                onToggleStar(targetNode.id);
                onClose();
              }}
            >
              <span className="flex items-center gap-2">
                <Star className="w-3.5 h-3.5" fill={targetNode.starred ? 'currentColor' : 'none'} />
                <span>{targetNode.starred ? '取消收藏' : '收藏'}</span>
              </span>
            </button>
          )}
          {onRemoveRecent && (
            <button
              type="button"
              className={itemCls}
              onClick={() => {
                onRemoveRecent(targetNode);
                onClose();
              }}
            >
              <span className="flex items-center gap-2">
                <X className="w-3.5 h-3.5" />
                <span>从最近使用中移除</span>
              </span>
            </button>
          )}

          {!isTrashView && (canRevealInExplorer || canCopyPath) && (
            <>
              <div className="my-1 h-px bg-neutral-200/80 dark:bg-white/[0.08] glass:bg-slate-900/[0.09]" />
              {canRevealInExplorer && (
                <button
                  type="button"
                  onClick={() => {
                    onRevealInExplorer();
                    onClose();
                  }}
                  className={itemCls}
                >
                  <span className="flex items-center gap-2">
                    <FolderSearch className="w-3.5 h-3.5" />
                    <span>在资源管理器中显示</span>
                  </span>
                </button>
              )}
              {canCopyPath && (
                <button
                  type="button"
                  onClick={() => {
                    onCopyFullPath();
                    onClose();
                  }}
                  className={itemCls}
                >
                  <span className="flex items-center gap-2">
                    <Link2 className="w-3.5 h-3.5" />
                    <span>复制完整路径</span>
                  </span>
                </button>
              )}
            </>
          )}

          <div className="my-1 h-px bg-neutral-200/80 dark:bg-white/[0.08] glass:bg-slate-900/[0.09]" />

          {!isTrashView ? (
            <>
              <button
                type="button"
                disabled={!canModifySelection}
                onClick={() => {
                  onStartRename(targetNode.id);
                  onClose();
                }}
                className={itemCls}
              >
                <span className="flex items-center gap-2">
                  <Pencil className="w-3.5 h-3.5" />
                  <span>重命名</span>
                </span>
                <span className="text-[11px] opacity-60">F2</span>
              </button>

              <button
                type="button"
                onClick={() => {
                  onCopy();
                  onClose();
                }}
                className={itemCls}
              >
                <span className="flex items-center gap-2">
                  <Copy className="w-3.5 h-3.5" />
                  <span>拷贝</span>
                </span>
                <span className="text-[11px] opacity-60">Ctrl+C</span>
              </button>

              <button
                type="button"
                disabled={!canModifySelection}
                onClick={() => {
                  onCut();
                  onClose();
                }}
                className={itemCls}
              >
                <span className="flex items-center gap-2">
                  <Scissors className="w-3.5 h-3.5" />
                  <span>剪切</span>
                </span>
                <span className="text-[11px] opacity-60">Ctrl+X</span>
              </button>

              <div className="my-1 h-px bg-neutral-200/80 dark:bg-white/[0.08] glass:bg-slate-900/[0.09]" />

              <button
                type="button"
                disabled={!canModifySelection}
                onClick={() => {
                  onDelete();
                  onClose();
                }}
                className={deleteItemCls}
              >
                <span className="flex items-center gap-2">
                  <Trash2 className="w-3.5 h-3.5" />
                  <span>{canMoveToTrash ? '移到废纸篓' : '删除…'}</span>
                </span>
                <span className="text-[11px] opacity-70">Del</span>
              </button>

              {canMoveToTrash && (
                <button
                  type="button"
                  disabled={!canModifySelection}
                  onClick={() => {
                    onPermanentDelete();
                    onClose();
                  }}
                  className={deleteItemCls}
                >
                  <span className="flex items-center gap-2">
                    <Trash2 className="w-3.5 h-3.5" />
                    <span>永久删除…</span>
                  </span>
                  <span className="text-[11px] opacity-70">Shift+Del</span>
                </button>
              )}
            </>
          ) : (
            <>
              <button
                type="button"
                disabled={!canModifySelection}
                onClick={() => {
                  onRestore();
                  onClose();
                }}
                className={itemCls}
              >
                <span className="flex items-center gap-2">
                  <RotateCcw className="w-3.5 h-3.5" />
                  <span>放回原处</span>
                </span>
              </button>

              <button
                type="button"
                disabled={!canModifySelection}
                onClick={() => {
                  onPermanentDelete();
                  onClose();
                }}
                className={deleteItemCls}
              >
                <span className="flex items-center gap-2">
                  <Trash2 className="w-3.5 h-3.5" />
                  <span>永久删除…</span>
                </span>
                <span className="text-[11px] opacity-70">Shift+Del</span>
              </button>
            </>
          )}
        </>
      ) : (
        /* Empty canvas menu */
        <>
          <button
            type="button"
            className={itemCls}
            onMouseEnter={() => setNewSubmenuOpen(false)}
            onClick={() => {
              onRefresh();
              onClose();
            }}
          >
            <span className="flex items-center gap-2">
              <RefreshCw className="w-3.5 h-3.5" />
              <span>刷新</span>
            </span>
          </button>

          {/* Unified New Submenu */}
          <div
            className="relative"
            onMouseEnter={() => {
              if (canCreateFolder) setNewSubmenuOpen(true);
            }}
            onMouseLeave={() => setNewSubmenuOpen(false)}
          >
            <button
              type="button"
              aria-haspopup="menu"
              aria-expanded={newSubmenuOpen}
              disabled={!canCreateFolder}
              onClick={() => {
                if (canCreateFolder) setNewSubmenuOpen((v) => !v);
              }}
              className={itemCls}
            >
              <span className="flex items-center gap-2">
                <Plus className="w-3.5 h-3.5" />
                <span>新建</span>
              </span>
              <ChevronRight className="w-3.5 h-3.5 opacity-60" />
            </button>

            {newSubmenuOpen && canCreateFolder && (
              <div
                role="menu"
                aria-label="新建二级菜单"
                className={`absolute top-0 ${
                  openSubmenuLeft ? 'right-full mr-1' : 'left-full ml-1'
                } w-[224px] max-h-[calc(100vh-32px)] overflow-y-auto p-1.5 rounded-[11px] bg-white/96 dark:bg-[#26282C]/96 glass-popover backdrop-blur-2xl border border-black/10 dark:border-white/[0.12] shadow-xl z-50`}
              >
                <button
                  type="button"
                  role="menuitem"
                  onClick={() => {
                    onNewFolder();
                    onClose();
                  }}
                  className={itemCls}
                >
                  <span className="flex items-center gap-2">
                    <FolderPlus className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF] group-hover/item:text-white" />
                    <span>新建文件夹</span>
                  </span>
                </button>

                <div className="my-1 h-px bg-neutral-200/80 dark:bg-white/[0.08] glass:bg-slate-900/[0.09]" />

                {docTemplates.map((tpl) => (
                  <button
                    key={tpl.id}
                    type="button"
                    role="menuitem"
                    onClick={() => {
                      onNewFile(tpl);
                      onClose();
                    }}
                    className={itemCls}
                  >
                    <span className="flex items-center gap-2 min-w-0">
                      {renderTemplateIcon(tpl.id)}
                      <span className="truncate">{tpl.label}</span>
                    </span>
                    <span className="text-[11px] font-mono opacity-60 shrink-0">{tpl.extension}</span>
                  </button>
                ))}

                <div className="my-1 h-px bg-neutral-200/80 dark:bg-white/[0.08] glass:bg-slate-900/[0.09]" />

                {codeTemplates.map((tpl) => (
                  <button
                    key={tpl.id}
                    type="button"
                    role="menuitem"
                    onClick={() => {
                      onNewFile(tpl);
                      onClose();
                    }}
                    className={itemCls}
                  >
                    <span className="flex items-center gap-2 min-w-0">
                      {renderTemplateIcon(tpl.id)}
                      <span className="truncate">{tpl.label}</span>
                    </span>
                    <span className="text-[11px] font-mono opacity-60 shrink-0">{tpl.extension}</span>
                  </button>
                ))}
              </div>
            )}
          </div>

          <button
            type="button"
            disabled={!canPaste}
            onMouseEnter={() => setNewSubmenuOpen(false)}
            onClick={() => {
              onPaste();
              onClose();
            }}
            className={itemCls}
          >
            <span className="flex items-center gap-2">
              <ClipboardPaste className="w-3.5 h-3.5" />
              <span>粘贴项目</span>
            </span>
            <span className="text-[11px] opacity-60">Ctrl+V</span>
          </button>

          <div className="my-1 h-px bg-neutral-200/80 dark:bg-white/[0.08] glass:bg-slate-900/[0.09]" />

          {!isTrashView && canRevealInExplorer && (
            <button
              type="button"
              onMouseEnter={() => setNewSubmenuOpen(false)}
              onClick={() => {
                onRevealInExplorer();
                onClose();
              }}
              className={itemCls}
            >
              <span className="flex items-center gap-2">
                <FolderSearch className="w-3.5 h-3.5" />
                <span>在资源管理器中显示</span>
              </span>
            </button>
          )}

          {!isTrashView && canCopyPath && (
            <button
              type="button"
              onMouseEnter={() => setNewSubmenuOpen(false)}
              onClick={() => {
                onCopyFullPath();
                onClose();
              }}
              className={itemCls}
            >
              <span className="flex items-center gap-2">
                <Link2 className="w-3.5 h-3.5" />
                <span>复制完整路径</span>
              </span>
            </button>
          )}

          <button
            type="button"
            onMouseEnter={() => setNewSubmenuOpen(false)}
            onClick={() => {
              onShowInfo();
              onClose();
            }}
            className={itemCls}
          >
            <span className="flex items-center gap-2">
              <Info className="w-3.5 h-3.5" />
              <span>查看当前卷简介</span>
            </span>
          </button>
        </>
      )}
    </div>
  );
};

