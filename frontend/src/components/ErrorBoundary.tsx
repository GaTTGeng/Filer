import React from 'react';
import { AlertTriangle, ChevronDown, ChevronRight, MessageSquareText, RefreshCw, RotateCcw } from 'lucide-react';
import { filerApi } from '../services/filerApi';
import { classifyClientError, reportFrontendError } from '../diagnostics/globalErrorHandlers';
import { capturePageScreenshot } from '../utils/pageScreenshot';
import { FeedbackModal } from './FeedbackModal';

interface ErrorBoundaryProps {
  children: React.ReactNode;
}

interface ErrorBoundaryState {
  hasError: boolean;
  error: Error | null;
  componentStack: string | null;
  detailsOpen: boolean;
  feedbackOpen: boolean;
  feedbackAttachments: File[];
  appVersion: string;
  logDirectoryPath?: string;
}

export class ErrorBoundary extends React.Component<ErrorBoundaryProps, ErrorBoundaryState> {
  private capturingFeedback = false;

  constructor(props: ErrorBoundaryProps) {
    super(props);
    this.state = {
      hasError: false,
      error: null,
      componentStack: null,
      detailsOpen: false,
      feedbackOpen: false,
      feedbackAttachments: [],
      appVersion: '1.2.0',
      logDirectoryPath: undefined,
    };
  }

  static getDerivedStateFromError(error: Error): Partial<ErrorBoundaryState> {
    return {
      hasError: true,
      error,
    };
  }

  componentDidCatch(error: Error, errorInfo: React.ErrorInfo): void {
    const componentStack = errorInfo.componentStack ?? null;
    this.setState({ componentStack });

    console.error('[Filer] React ErrorBoundary caught an error:', error, errorInfo);
    reportFrontendError({
      source: 'react.ErrorBoundary',
      errorKind: classifyClientError(error),
      message: error.message || error.name || 'React render error',
      stack: error.stack,
      componentStack: componentStack ?? undefined,
      severity: 'critical',
    });

    if (filerApi.isDesktopHost) {
      void filerApi.diagnostics
        .getLogInfo()
        .then((info) => {
          if (info.logDirectory) {
            this.setState({ logDirectoryPath: info.logDirectory });
          }
        })
        .catch(() => {
          // Ignore diagnostics info failures when rendering the crash fallback.
        });
      void filerApi.updates
        .getStatus()
        .then((status) => {
          if (status.currentVersion) {
            this.setState({ appVersion: status.currentVersion });
          }
        })
        .catch(() => {
          // Ignore updater status failures when rendering the crash fallback.
        });
    }
  }

  private readonly handleReset = () => {
    this.setState({
      hasError: false,
      error: null,
      componentStack: null,
      detailsOpen: false,
      feedbackOpen: false,
      feedbackAttachments: [],
    });
  };

  private readonly handleReload = () => {
    window.location.reload();
  };

  private readonly handleOpenFeedback = () => {
    if (this.capturingFeedback) return;
    this.capturingFeedback = true;
    void (async () => {
      try {
        const screenshot = await capturePageScreenshot({ filename: '当前页面截图.png' });
        this.setState({
          feedbackAttachments: screenshot ? [screenshot] : [],
          feedbackOpen: true,
        });
      } finally {
        this.capturingFeedback = false;
      }
    })();
  };

  render(): React.ReactNode {
    if (!this.state.hasError) {
      return this.props.children;
    }

    const {
      error,
      componentStack,
      detailsOpen,
      feedbackOpen,
      feedbackAttachments,
      appVersion,
      logDirectoryPath,
    } = this.state;

    return (
      <div className="h-screen w-screen flex items-center justify-center p-6 bg-[#F5F6F8] dark:bg-[#141517] glass-canvas text-neutral-900 dark:text-neutral-100 select-none">
        <div className="w-full max-w-lg rounded-[14px] bg-white dark:bg-[#1E1F23] glass-modal-card border border-neutral-200/90 dark:border-white/[0.1] shadow-[0_18px_50px_rgba(0,0,0,0.12)] p-6">
          <div className="flex items-start gap-3.5">
            <div className="w-11 h-11 rounded-xl bg-rose-500/12 text-rose-600 dark:text-rose-400 flex items-center justify-center shrink-0">
              <AlertTriangle className="w-5 h-5" strokeWidth={1.9} />
            </div>
            <div className="min-w-0 flex-1">
              <h1 className="text-[16px] font-semibold text-neutral-900 dark:text-white">
                界面渲染遇到意外错误
              </h1>
              <p className="mt-1.5 text-[13px] text-neutral-600 dark:text-neutral-400 leading-relaxed">
                Filer 已自动拦截本次前端异常并记录到本地诊断日志，您的本地文件、NFS 挂载配置及后台会话未受影响。
              </p>
              {error?.message && (
                <div className="mt-3 px-3 py-2 rounded-[8px] bg-rose-500/[0.06] dark:bg-rose-500/[0.1] border border-rose-500/20 text-[12px] font-mono text-rose-700 dark:text-rose-300 break-words select-text">
                  {error.message}
                </div>
              )}
            </div>
          </div>

          <div className="mt-5 flex flex-wrap items-center gap-2">
            <button
              type="button"
              onClick={this.handleReset}
              className="flex items-center gap-1.5 px-3.5 py-1.5 rounded-[8px] text-[12.5px] font-medium bg-[#007AFF] hover:bg-[#0066D6] text-white transition-colors cursor-pointer"
            >
              <RotateCcw className="w-3.5 h-3.5" />
              <span>尝试恢复界面</span>
            </button>
            <button
              type="button"
              onClick={this.handleReload}
              className="flex items-center gap-1.5 px-3.5 py-1.5 rounded-[8px] text-[12.5px] font-medium bg-white dark:bg-white/[0.08] glass-surface-control border border-neutral-200 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
            >
              <RefreshCw className="w-3.5 h-3.5" />
              <span>重新加载页面</span>
            </button>
            <button
              type="button"
              onClick={this.handleOpenFeedback}
              className="flex items-center gap-1.5 px-3.5 py-1.5 rounded-[8px] text-[12.5px] font-medium bg-white dark:bg-white/[0.08] glass-surface-control border border-neutral-200 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
            >
              <MessageSquareText className="w-3.5 h-3.5" />
              <span>打开反馈</span>
            </button>
          </div>

          {(error?.stack || componentStack) && (
            <div className="mt-4 pt-3 border-t border-neutral-200/80 dark:border-white/[0.08]">
              <button
                type="button"
                onClick={() => this.setState((prev) => ({ detailsOpen: !prev.detailsOpen }))}
                className="flex items-center gap-1 text-[11.5px] font-medium text-neutral-500 dark:text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-200 cursor-pointer"
              >
                {detailsOpen ? (
                  <ChevronDown className="w-3.5 h-3.5" />
                ) : (
                  <ChevronRight className="w-3.5 h-3.5" />
                )}
                <span>查看错误堆栈详情</span>
              </button>
              {detailsOpen && (
                <pre className="mt-2 max-h-48 overflow-auto p-2.5 rounded-[8px] bg-neutral-100 dark:bg-black/35 text-[11px] font-mono text-neutral-600 dark:text-neutral-300 whitespace-pre-wrap break-all select-text">
                  {[error?.stack, componentStack].filter(Boolean).join('\n\n')}
                </pre>
              )}
            </div>
          )}
        </div>

        <FeedbackModal
          open={feedbackOpen}
          appVersion={appVersion}
          logDirectoryPath={logDirectoryPath}
          initialAttachments={feedbackAttachments}
          initialErrorMessage={error?.message ?? ''}
          onClose={() => this.setState({ feedbackOpen: false, feedbackAttachments: [] })}
        />
      </div>
    );
  }
}
