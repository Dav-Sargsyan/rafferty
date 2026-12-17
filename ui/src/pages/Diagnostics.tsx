import { useState } from 'react';
import { api } from '../bridge';
import { useStore } from '../store';
import type { CheckOutcome, SystemCheck, TargetReport } from '../types';
import { ActionButton, Disclosure, Spinner, StatusMark } from '../components/Controls';
import { Icon } from '../components/Icon';

const OUTCOME: Record<CheckOutcome, string> = {
  ok: 'открылся', timeout: 'нет ответа', stalled: 'замирает', reset: 'обрывается', dns: 'адрес не найден',
  certificate: 'подмена сертификата', slow: 'медленно', unreachable: 'сервер недоступен', unsupported: 'не поддерживается', error: 'ошибка',
};

const tone = (severity: SystemCheck['severity']) => severity === 'ok' ? 'ok' : severity === 'info' ? 'idle' : severity === 'warning' ? 'warn' : 'bad';

export function Diagnostics() {
  const { snapshot, run, notify } = useStore();
  const [checks, setChecks] = useState<SystemCheck[] | null>(null);
  const [reports, setReports] = useState<TargetReport[] | null>(null);
  const [checking, setChecking] = useState(false);
  const [custom, setCustom] = useState('');

  const checkAll = async () => {
    setChecking(true);
    try {
      const [system, sites] = await Promise.all([
        api.getSystemChecks(),
        api.runChecks(custom.trim() ? [custom.trim()] : []),
      ]);
      setChecks(system);
      setReports(sites);
    } catch (error) {
      notify('error', error instanceof Error ? error.message : String(error));
    } finally {
      setChecking(false);
    }
  };

  const fix = async (id: string) => {
    const message = await run(() => api.fixSystemCheck(id));
    if (message) notify('success', message);
    if (id !== 'admin') setChecks(await api.getSystemChecks());
  };

  const fixable = checks?.filter(c => c.fixLabel && c.id !== 'admin' && (c.severity === 'problem' || c.severity === 'warning')) ?? [];
  const fixAll = async () => {
    for (const c of fixable) {
      const message = await run(() => api.fixSystemCheck(c.id));
      if (message) notify('success', message);
    }
    setChecks(await api.getSystemChecks());
  };

  const problems = checks?.filter(c => c.severity === 'problem' || c.severity === 'warning').length ?? 0;
  const shownReports = reports ?? snapshot?.lastReports ?? null;

  return (
    <div className="page">
      <header className="page-head">
        <div>
          <h1>Диагностика</h1>
          <p className="page-lede">Ищет то, что мешает на самом компьютере, и проверяет, какие сайты открываются.</p>
        </div>
        <button type="button" className="button is-primary" onClick={() => void checkAll()} disabled={checking}>
          {checking ? <><Spinner /> Проверяю</> : <><Icon name="refresh" /> {checks ? 'Проверить ещё раз' : 'Проверить всё'}</>}
        </button>
      </header>

      <section className="panel">
        <div className="panel-head">
          <h2>Компьютер</h2>
          {checks && (problems === 0
            ? <span className="panel-meta is-ok">Ничего не мешает</span>
            : fixable.length > 1 && <ActionButton className="button is-small" onClick={fixAll} busyLabel="Исправляю">Исправить всё</ActionButton>)}
        </div>
        {!checks ? (
          <p className="empty">{checking ? 'Проверяю службы, другие программы обхода, прокси и DNS…' : 'Нажмите «Проверить всё». Это займёт несколько секунд.'}</p>
        ) : (
          <ul className="check-list">
            {[...checks].sort((a, b) => rank(a) - rank(b)).map(c => (
              <li key={c.id} className={`check is-${tone(c.severity)}`}>
                <StatusMark tone={tone(c.severity)} />
                <div className="check-text">
                  <span className="check-title">{c.title}</span>
                  {c.severity !== 'ok' && <span className="check-detail">{c.detail}</span>}
                </div>
                {c.severity === 'ok' ? (
                  <span className="check-ok">
                    {c.detail}
                    {c.fixLabel && <> · <button type="button" className="link-button" onClick={() => void fix(c.id)}>{c.fixLabel}</button></>}
                  </span>
                ) : c.fixLabel && <ActionButton className="button is-small" onClick={() => fix(c.id)} busyLabel="Минутку">{c.fixLabel}</ActionButton>}
              </li>
            ))}
          </ul>
        )}
      </section>

      <section className="panel">
        <div className="panel-head">
          <h2>Сайты</h2>
          {snapshot?.engine.state !== 'running' && <span className="panel-meta">Обход выключен — вы видите, что режет провайдер</span>}
        </div>
        <form className="inline-form" onSubmit={e => { e.preventDefault(); void checkAll(); }}>
          <input className="input" value={custom} onChange={e => setCustom(e.target.value)} placeholder="Проверить ещё один сайт, например rutracker.org"
            aria-label="Адрес сайта для проверки" spellCheck={false} autoComplete="off" />
        </form>
        {!shownReports ? (
          <p className="empty">Здесь появятся YouTube, Discord и обычные сайты для сравнения.</p>
        ) : (
          <ul className="site-list">
            {shownReports.map(r => (
              <li key={r.id} className="site">
                <div className="site-row">
                  <StatusMark tone={r.health === 'working' ? 'ok' : r.health === 'partial' ? 'warn' : r.health === 'blocked' ? 'bad' : 'idle'} />
                  <span className="site-name">{r.name}</span>
                  <span className="site-state">
                    {r.health === 'working' ? 'Открывается' : r.health === 'partial' ? `Частично: ${r.hosts.filter(h => h.ok).length} из ${r.hosts.length}` : r.health === 'blocked' ? 'Не открывается' : 'Не проверено'}
                  </span>
                </div>
                {r.health !== 'working' && r.hosts.find(h => h.problem) && <p className="site-problem">{r.hosts.find(h => h.problem)!.problem}</p>}
                <Disclosure summary="Подробности">
                  <table className="host-table">
                    <tbody>
                      {r.hosts.map(h => (
                        <tr key={h.host}>
                          <td className="host-name">{h.host}</td>
                          {h.checks.map(c => (
                            <td key={c.protocol} className={c.outcome === 'ok' ? 'is-ok' : c.outcome === 'unsupported' ? '' : 'is-bad'}>
                              {c.protocol}: {OUTCOME[c.outcome]}{c.latencyMs != null ? `, ${Math.round(c.latencyMs)} мс` : ''}{c.bytes > 0 ? `, ${Math.round(c.bytes / 1024)} КБ` : ''}
                            </td>
                          ))}
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </Disclosure>
              </li>
            ))}
          </ul>
        )}
      </section>

      <section className="panel is-plain">
        <div className="report">
          <div>
            <h2>Не помогло?</h2>
            <p className="page-lede">Сохраните отчёт и отправьте его разработчику. В нём нет паролей и истории — только результаты проверок и журнал.</p>
          </div>
          <ActionButton className="button" busyLabel="Собираю отчёт" onClick={async () => {
            const path = await run(() => api.saveReport());
            if (path) notify('success', 'Отчёт сохранён на рабочий стол.');
          }}><Icon name="file" /> Сохранить отчёт</ActionButton>
        </div>
      </section>
    </div>
  );
}

const rank = (c: SystemCheck) => ({ problem: 0, warning: 1, info: 2, ok: 3 })[c.severity];
