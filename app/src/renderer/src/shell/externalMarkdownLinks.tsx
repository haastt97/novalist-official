import type { Components } from 'react-markdown'

/**
 * Safe link renderer for Markdown surfaces inside Electron windows. Intercepts
 * link clicks so Chromium never navigates the preloaded Electron window, and
 * forwards only http(s) URLs to the system browser.
 */
export const externalMarkdownComponents: Components = {
  a: ({ href, children }) => (
    <a
      href={href}
      onClick={(event) => {
        event.preventDefault()
        if (href && /^https?:\/\//i.test(href)) {
          void window.novalist.openExternal(href)
        }
      }}
    >
      {children}
    </a>
  )
}
