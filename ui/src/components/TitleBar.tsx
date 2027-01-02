import { api } from '../bridge';
import { useStore } from '../store';
import { t } from '../lang';
import { Icon } from './Icon';

export type Page = 'home' | 'diagnostics' | 'settings' | 'pro';

const tabs = (): { id: Page; label: string }[] => [
  { id: 'home', label: t('Главная', 'Home') },
  { id: 'diagnostics', label: t('Диагностика', 'Diagnostics') },
  { id: 'settings', label: t('Настройки', 'Settings') },
];

export function TitleBar({ page, onPage, lit }: { page: Page; onPage(page: Page): void; lit: boolean }) {
  const { maximized } = useStore();
  return (
    <header className="titlebar" onDoubleClick={e => { if (e.target === e.currentTarget) void api.toggleMaximize(); }}>
      <div className="brand">
        <BrandMark lit={lit} />
        <span>Rafferty</span>
      </div>
      <nav className="tabs" aria-label={t('Разделы', 'Sections')}>
        {tabs().map(tab => (
          <button key={tab.id} type="button" className={tab.id === page ? 'is-active' : undefined}
            aria-current={tab.id === page ? 'page' : undefined} onClick={() => onPage(tab.id)}>
            {tab.label}
          </button>
        ))}
      </nav>
      <button type="button" className={`pro-link${page === 'pro' ? ' is-active' : ''}`} aria-current={page === 'pro' ? 'page' : undefined}
        onClick={() => onPage('pro')} title={t('Ручная настройка приёмов, списков и движка', 'Set methods, lists and the engine by hand')}>
        <Icon name="sliders" size={15} /> {t('Для профи', 'Advanced')}
      </button>
      <div className="window-controls">
        <button type="button" aria-label={t('Свернуть', 'Minimize')} onClick={() => void api.minimize()}><Icon name="minimize" size={14} /></button>
        <button type="button" aria-label={maximized ? t('Восстановить', 'Restore') : t('Развернуть', 'Maximize')} onClick={() => void api.toggleMaximize()}>
          <Icon name={maximized ? 'restore' : 'maximize'} size={12} />
        </button>
        <button type="button" aria-label={t('Закрыть', 'Close')} className="is-close" onClick={() => void api.close()}><Icon name="close" size={14} /></button>
      </div>
    </header>
  );
}

/** The logo in its simplified form for small sizes; grey while the bypass is off. */
function BrandMark({ lit }: { lit: boolean }) {
  return (
    <svg className={`brand-mark${lit ? ' is-lit' : ''}`} viewBox="0 0 512 512" aria-hidden="true">
      <defs>
        <linearGradient id="brand-tile" x1=".2" y1="0" x2=".8" y2="1">
          <stop className="brand-from" /><stop offset=".52" className="brand-mid" /><stop offset="1" className="brand-to" />
        </linearGradient>
      </defs>
      <rect width="512" height="512" rx="128" fill="url(#brand-tile)" />
      <g className="brand-ink" fill="none" strokeLinecap="round" strokeLinejoin="round">
        <path d="M6 27V8h7a5.5 5.5 0 0 1 0 11H6M12.5 19l6.5 8" transform="translate(24 104) scale(11.4)" strokeWidth="4.4" />
        <path d="M324 190V136a48 48 0 0 1 95-8" strokeWidth="36" />
        <rect className="brand-lock" x="290" y="186" width="164" height="130" rx="26" stroke="none" />
      </g>
    </svg>
  );
}

/** Invisible edges that let a frameless window be resized. */
export function ResizeEdges() {
  const { maximized } = useStore();
  if (maximized) return null;
  const edges = ['n', 's', 'e', 'w', 'ne', 'nw', 'se', 'sw'] as const;
  return (
    <>
      {edges.map(edge => (
        <div key={edge} className={`resize resize-${edge}`} onMouseDown={e => { if (e.button === 0) void api.startResize(edge); }} />
      ))}
    </>
  );
}
