import { memo, type PropsWithChildren } from 'react';
import { compiler, RuleType } from 'markdown-to-jsx/react';

interface ReleaseNotesProps {
  text: string;
  onOpenReleasePage: (url: string) => void;
}

// Only make known release destinations interactive. The desktop host checks them again.
function releaseLink(href?: string): string | null {
  if (!href) return null;
  try {
    const url = new URL(href);
    if (url.username || url.password) return null;
    if (
      (url.origin === 'https://github.com' && /^\/GaTTGeng\/Filer(?:\/|$)/i.test(url.pathname)) ||
      (url.origin === 'https://124.222.25.118:8443' && /^\/filer\/updates\/releases(?:\/|$)/i.test(url.pathname)) ||
      url.href === 'https://developer.microsoft.com/microsoft-edge/webview2/'
    ) {
      return url.href;
    }
  } catch {
    // Relative or malformed destinations are plain text.
  }
  return null;
}

const heading = 'font-semibold leading-snug text-neutral-900 dark:text-neutral-50 not-first:mt-3';

export default memo(function ReleaseNotes({ text, onOpenReleasePage }: ReleaseNotesProps) {
  return compiler(text, {
    forceBlock: true,
    wrapper: null,
    disableFrontmatter: true,
    disableParsingRawHTML: true,
    overrides: {
      h2: { props: { className: heading + ' text-[15px]' } },
      h3: { props: { className: heading + ' text-[14px]' } },
      h4: { props: { className: heading + ' text-[13px]' } },
      p: { props: { className: 'whitespace-pre-line' } },
      ul: { props: { className: 'list-disc pl-5 space-y-1' } },
      ol: { props: { className: 'list-decimal pl-5 space-y-1' } },
      strong: { props: { className: 'font-semibold text-neutral-900 dark:text-white' } },
      table: { props: { className: 'block max-w-full overflow-x-auto' } },
      img: ({ alt }: { alt?: string }) => <>{alt}</>,
      a: ({ href, children }: PropsWithChildren<{ href?: string }>) => {
        const url = releaseLink(href);
        if (!url) return <>{children}</>;
        return (
          <button
            type="button"
            role="link"
            title={url}
            onClick={() => onOpenReleasePage(url)}
            className="max-w-full cursor-pointer text-left align-baseline whitespace-normal [overflow-wrap:anywhere] text-blue-700 dark:text-blue-300 underline underline-offset-2"
          >
            {children}
          </button>
        );
      },
    },
    renderRule(next, node, _, state) {
      // Treat fence metadata as untrusted; only render code text, never its attributes.
      if (node.type === RuleType.codeBlock) {
        return (
          <pre
            key={state.key}
            className="max-w-full overflow-x-auto whitespace-pre rounded-md bg-neutral-200/65 dark:bg-black/30 p-2 font-mono text-[12px]"
          >
            <code>{node.text}</code>
          </pre>
        );
      }
      if (node.type === RuleType.codeInline) {
        return (
          <code key={state.key} className="rounded bg-neutral-200/75 dark:bg-white/10 px-1 py-0.5 font-mono text-[12px]">
            {node.text}
          </code>
        );
      }
      return next();
    },
  });
});
