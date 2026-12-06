import { api } from '../bridge';
import { useStore } from '../store';
import { Icon } from './Icon';

export type Page = 'home' | 'diagnostics' | 'settings' | 'pro';

const TABS: { id: Page; label: string }[] = [
  { id: 'home', label: 'Главная' },
  { id: 'diagnostics', label: 'Диагностика' },
  { id: 'settings', label: 'Настройки' },
];

export function TitleBar({ page, onPage, lit }: { page: Page; onPage(page: Page): void; lit: boolean }) {
  const { maximized } = useStore();
  return (
    <header className="titlebar" onDoubleClick={e => { if (e.target === e.currentTarget) void api.toggleMaximize(); }}>
      <div className="brand">
        <svg className={`brand-lamp${lit ? ' is-lit' : ''}`} viewBox="0 0 20 20" aria-hidden="true">
          <circle cx="10" cy="10" r="7.25" />
        </svg>
        <span>Rafferty</span>
      </div>
      <nav className="tabs" aria-label="Разделы">
        {TABS.map(tab => (
          <button key={tab.id} type="button" className={tab.id === page ? 'is-active' : undefined}
            aria-current={tab.id === page ? 'page' : undefined} onClick={() => onPage(tab.id)}>
            {tab.label}
          </button>
        ))}
      </nav>
      <button type="button" className={`pro-link${page === 'pro' ? ' is-active' : ''}`} aria-current={page === 'pro' ? 'page' : undefined}
        onClick={() => onPage('pro')} title="Ручная настройка приёмов, списков и движка">
        <Icon name="sliders" size={15} /> Для профи
      </button>
      <div className="window-controls">
        <button type="button" aria-label="Свернуть" onClick={() => void api.minimize()}><Icon name="minimize" size={14} /></button>
        <button type="button" aria-label={maximized ? 'Восстановить' : 'Развернуть'} onClick={() => void api.toggleMaximize()}>
          <Icon name={maximized ? 'restore' : 'maximize'} size={12} />
        </button>
        <button type="button" aria-label="Закрыть" className="is-close" onClick={() => void api.close()}><Icon name="close" size={14} /></button>
      </div>
    </header>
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
