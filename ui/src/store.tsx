import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { api, on } from './bridge';
import { count, lang, setLang, t } from './lang';
import type { HostCheck, LogLine, Notice, NoticeKind, Snapshot, TargetReport, TechniqueCatalog, TuneRound } from './types';

export interface Toast extends Notice { id: number }

/** The latest round of a tuning run, and what each group has found so far. */
export interface TuneProgress {
  round: TuneRound | null;
  found: Record<string, string>;
}

interface Store {
  snapshot: Snapshot | null;
  techniques: TechniqueCatalog | null;
  tune: TuneProgress;
  liveChecks: Map<string, HostCheck>;
  log: LogLine[];
  toasts: Toast[];
  maximized: boolean;
  refreshTechniques(): Promise<void>;
  notify(kind: NoticeKind, text: string): void;
  dismiss(id: number): void;
  run<T>(action: () => Promise<T>, success?: string): Promise<T | undefined>;
}

const Context = createContext<Store | null>(null);

export function useStore(): Store {
  const store = useContext(Context);
  if (!store) throw new Error('Store is missing');
  return store;
}

export function StoreProvider({ children }: { children: ReactNode }) {
  const [snapshot, setSnapshot] = useState<Snapshot | null>(null);
  const [techniques, setTechniques] = useState<TechniqueCatalog | null>(null);
  const [tune, setTune] = useState<TuneProgress>({ round: null, found: {} });
  const [liveChecks, setLiveChecks] = useState<Map<string, HostCheck>>(new Map());
  const [log, setLog] = useState<LogLine[]>([]);
  const [toasts, setToasts] = useState<Toast[]>([]);
  const [maximized, setMaximized] = useState(false);
  const toastId = useRef(1);
  const wasTuning = useRef(false);
  const wasChecking = useRef(false);

  const refreshTechniques = useCallback(async () => setTechniques(await api.getTechniques()), []);

  const notify = useCallback((kind: NoticeKind, text: string) => {
    const id = toastId.current++;
    setToasts(list => [...list.filter(t => t.text !== text).slice(-2), { id, kind, text }]);
    setTimeout(() => setToasts(list => list.filter(t => t.id !== id)), kind === 'error' ? 9000 : 5000);
  }, []);

  const dismiss = useCallback((id: number) => setToasts(list => list.filter(t => t.id !== id)), []);

  const run = useCallback(async <T,>(action: () => Promise<T>, success?: string) => {
    try {
      const result = await action();
      if (success) notify('success', success);
      return result;
    } catch (error) {
      notify('error', error instanceof Error ? error.message : String(error));
      return undefined;
    }
  }, [notify]);

  useEffect(() => {
    void api.getSnapshot().then(s => { setLang(s.settings.language); setSnapshot(s); });
    void refreshTechniques();
    void api.getLog().then(setLog);
    void api.getWindowState().then(s => setMaximized(s.maximized));
    const offs = [
      on('snapshot', s => {
        // The whole page is drawn again with the new snapshot, and the alts bring their names from the program.
        if (s.settings.language !== lang()) { setLang(s.settings.language); void refreshTechniques(); }
        setSnapshot(s);
        if (s.tuning && !wasTuning.current) setTune({ round: null, found: {} });
        if (!s.tuning && wasTuning.current) void refreshTechniques();
        if (s.checking && !wasChecking.current) setLiveChecks(new Map());
        wasTuning.current = s.tuning;
        wasChecking.current = s.checking;
      }),
      on('tune', round => setTune(t => {
        const found = { ...t.found };
        for (const g of round.groups) if (g.state === 'passed') found[g.group] = g.techniqueId;
        return { round, found };
      })),
      on('check', host => setLiveChecks(map => new Map(map).set(`${host.targetId}|${host.host}`, host))),
      on('log', line => setLog(list => (list.length > 2500 ? [...list.slice(-2000), line] : [...list, line]))),
      on('notice', n => notify(n.kind, n.text)),
      on('window', w => setMaximized(w.maximized)),
    ];
    return () => offs.forEach(off => off());
  }, [notify, refreshTechniques]);

  const value = useMemo<Store>(() => ({
    snapshot, techniques, tune, liveChecks, log, toasts, maximized, refreshTechniques, notify, dismiss, run,
  }), [snapshot, techniques, tune, liveChecks, log, toasts, maximized, refreshTechniques, notify, dismiss, run]);

  return <Context.Provider value={value}>{children}</Context.Provider>;
}

export function techniqueName(catalog: TechniqueCatalog | null, id: string | null | undefined): string {
  if (!id) return '—';
  if (!catalog) return id;
  return [...catalog.tls, ...catalog.quic, ...catalog.voice, ...catalog.gameUdp].find(t => t.id === id)?.name ?? id;
}

/** Named here by id: a report made before the language was changed still carries its old name. */
export function serviceName(report: TargetReport): string {
  switch (report.id) {
    case 'video': return t('Видео YouTube', 'YouTube video');
    case 'voice': return t('Голос Discord', 'Discord voice');
    case 'internet': return t('Интернет', 'Internet');
    case 'custom': return t('Свои сайты', 'Your sites');
    default: return report.name;
  }
}

/** "5 minutes ago" style wording. */
export function ago(iso: string | null | undefined): string {
  if (!iso) return '';
  const seconds = Math.max(0, (Date.now() - new Date(iso).getTime()) / 1000);
  if (seconds < 60) return t('только что', 'just now');
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return t(`${minutes} ${plural(minutes, 'минуту', 'минуты', 'минут')} назад`, `${count(minutes, 'minute')} ago`);
  const hours = Math.round(minutes / 60);
  if (hours < 24) return t(`${hours} ${plural(hours, 'час', 'часа', 'часов')} назад`, `${count(hours, 'hour')} ago`);
  const days = Math.round(hours / 24);
  return t(`${days} ${plural(days, 'день', 'дня', 'дней')} назад`, `${count(days, 'day')} ago`);
}

export function plural(n: number, one: string, few: string, many: string): string {
  const mod10 = n % 10, mod100 = n % 100;
  if (mod10 === 1 && mod100 !== 11) return one;
  if (mod10 >= 2 && mod10 <= 4 && (mod100 < 12 || mod100 > 14)) return few;
  return many;
}
