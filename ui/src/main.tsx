import { StrictMode, useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import './styles.css';
import { StoreProvider, useStore } from './store';
import { ResizeEdges, TitleBar, type Page } from './components/TitleBar';
import { RepairSheet } from './components/RepairSheet';
import { Icon } from './components/Icon';
import { isDesktop } from './bridge';
import { t } from './lang';
import { Home } from './pages/Home';
import { Diagnostics } from './pages/Diagnostics';
import { Settings } from './pages/Settings';
import { Pro } from './pages/Pro';

function App() {
  const [page, setPage] = useState<Page>('home');
  const [repairing, setRepairing] = useState(false);
  const { snapshot, toasts, dismiss } = useStore();
  const lit = snapshot?.engine.state === 'running';
  const main = useRef<HTMLElement>(null);
  useEffect(() => { main.current?.scrollTo(0, 0); }, [page]);

  return (
    <div className={`app${isDesktop ? ' is-desktop' : ''}`}>
      {isDesktop && <ResizeEdges />}
      <TitleBar page={page} onPage={setPage} lit={lit} />
      <main className="content" ref={main}>
        {page === 'home' && <Home onRepair={() => setRepairing(true)} onDiagnostics={() => setPage('diagnostics')} />}
        {page === 'diagnostics' && <Diagnostics />}
        {page === 'settings' && <Settings />}
        {page === 'pro' && <Pro />}
      </main>
      {repairing && <RepairSheet onClose={() => setRepairing(false)} onDiagnostics={() => setPage('diagnostics')} />}
      <div className="toasts" role="status" aria-live="polite">
        {toasts.map(toast => (
          <div key={toast.id} className={`toast is-${toast.kind}`}>
            <span>{toast.text}</span>
            <button type="button" aria-label={t('Закрыть уведомление', 'Dismiss notification')} onClick={() => dismiss(toast.id)}><Icon name="close" size={12} /></button>
          </div>
        ))}
      </div>
    </div>
  );
}

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <StoreProvider>
      <App />
    </StoreProvider>
  </StrictMode>,
);
