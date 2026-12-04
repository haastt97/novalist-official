import { type SettingsBodyContext } from './settingsBodyContext'
import { ManuscriptMcpSettings } from './ManuscriptMcpSettings'
import { SettingInput } from './SettingsInputs'

export function updatesIntegrationsSettingsBody(context: SettingsBodyContext): React.ReactNode {
  const { view, update, t } = context
  return (
    <>
      {!window.novalist.selfUpdateDisabled && (
        <>
          <label className="relationships-toggle">
            <input
              id="set-check-updates"
              type="checkbox"
              checked={view.global.checkForUpdates !== false}
              onChange={(e) => void update('global', { checkForUpdates: e.target.checked })}
            />
            {t('update.checkForUpdates')}
          </label>
          <div className="settings-hint">{t('update.checkForUpdatesDesc')}</div>
        </>
      )}
      <label className="relationships-toggle">
        <input
          id="set-extension-updates"
          type="checkbox"
          checked={view.global.checkForExtensionUpdates !== false}
          onChange={(e) =>
            void update('global', { checkForExtensionUpdates: e.target.checked })
          }
        />
        {t('settings.checkForExtensionUpdates')}
      </label>
      <div className="settings-hint">{t('settings.checkForExtensionUpdatesDesc')}</div>
      <label className="inspector-label" htmlFor="set-github-token">
        {t('settings.githubToken')}
      </label>
      <SettingInput
        id="set-github-token"
        type="password"
        value={String(view.global.githubToken ?? '')}
        onCommit={(v) => void update('global', { githubToken: v.trim() || null })}
      />
      <div className="settings-hint">{t('settings.githubTokenDesc')}</div>
      <ManuscriptMcpSettings />
    </>
  )
}
