import { useState } from 'react';
import { api } from '../bridge';
import { t } from '../lang';
import { serviceName, useStore } from '../store';
import type { CheckOutcome, SystemCheck, TargetReport } from '../types';
import { ActionButton, Disclosure, Spinner, StatusMark } from '../components/Controls';
import { Icon } from '../components/Icon';

const outcomes = (): Record<CheckOutcome, string> => ({
  ok: t('открылся', 'opened'), timeout: t('нет ответа', 'no reply'), stalled: t('замирает', 'stalls'), reset: t('обрывается', 'gets cut off'), dns: t('адрес не найден', 'address not found'),
  certificate: t('подмена сертификата', 'forged certificate'), slow: t('медленно', 'slow'), unreachable: t('сервер недоступен', 'server unreachable'), unsupported: t('не поддерживается', 'not supported'), error: t('ошибка', 'error'),
});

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
          <h1>{t('Диагностика', 'Diagnostics')}</h1>
          <p className="page-lede">{t('Ищет то, что мешает на самом компьютере, и проверяет, какие сайты открываются.', 'Looks for anything in the way on this computer and checks which sites open.')}</p>
        </div>
        <button type="button" className="button is-primary" onClick={() => void checkAll()} disabled={checking}>
          {checking ? <><Spinner /> {t('Проверяю', 'Checking')}</> : <><Icon name="refresh" /> {checks ? t('Проверить ещё раз', 'Check again') : t('Проверить всё', 'Check everything')}</>}
        </button>
      </header>

      <section className="panel">
        <div className="panel-head">
          <h2>{t('Компьютер', 'This computer')}</h2>
          {checks && (problems === 0
            ? <span className="panel-meta is-ok">{t('Ничего не мешает', 'Nothing in the way')}</span>
            : fixable.length > 1 && <ActionButton className="button is-small" onClick={fixAll} busyLabel={t('Исправляю', 'Fixing')}>{t('Исправить всё', 'Fix all')}</ActionButton>)}
        </div>
        {!checks ? (
          <p className="empty">{checking ? t('Проверяю службы, другие программы обхода, прокси и DNS…', 'Checking services, other bypass programs, the proxy and DNS…') : t('Нажмите «Проверить всё». Это займёт несколько секунд.', 'Press “Check everything”. It takes a few seconds.')}</p>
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
                ) : c.fixLabel && <ActionButton className="button is-small" onClick={() => fix(c.id)} busyLabel={t('Минутку', 'One moment')}>{c.fixLabel}</ActionButton>}
              </li>
            ))}
          </ul>
        )}
      </section>

      <section className="panel">
        <div className="panel-head">
          <h2>{t('Сайты', 'Sites')}</h2>
          {snapshot?.engine.state !== 'running' && <span className="panel-meta">{t('Обход выключен — вы видите, что режет провайдер', 'The bypass is off, so this is what your provider blocks')}</span>}
        </div>
        <form className="inline-form" onSubmit={e => { e.preventDefault(); void checkAll(); }}>
          <input className="input" value={custom} onChange={e => setCustom(e.target.value)} placeholder={t('Проверить ещё один сайт, например rutracker.org', 'Check one more site, for example rutracker.org')}
            aria-label={t('Адрес сайта для проверки', 'Site address to check')} spellCheck={false} autoComplete="off" />
        </form>
        {!shownReports ? (
          <p className="empty">{t('Здесь появятся YouTube, Discord и обычные сайты для сравнения.', 'YouTube, Discord and a few ordinary sites for comparison will appear here.')}</p>
        ) : (
          <ul className="site-list">
            {shownReports.map(r => (
              <li key={r.id} className="site">
                <div className="site-row">
                  <StatusMark tone={r.health === 'working' ? 'ok' : r.health === 'partial' ? 'warn' : r.health === 'blocked' ? 'bad' : 'idle'} />
                  <span className="site-name">{serviceName(r)}</span>
                  <span className="site-state">
                    {r.health === 'working' ? t('Открывается', 'Opens') : r.health === 'partial' ? t(`Частично: ${r.hosts.filter(h => h.ok).length} из ${r.hosts.length}`, `Partly: ${r.hosts.filter(h => h.ok).length} of ${r.hosts.length}`) : r.health === 'blocked' ? t('Не открывается', 'Won’t open') : t('Не проверено', 'Not checked')}
                  </span>
                </div>
                {r.health !== 'working' && r.hosts.find(h => h.problem) && <p className="site-problem">{r.hosts.find(h => h.problem)!.problem}</p>}
                <Disclosure summary={t('Подробности', 'Details')}>
                  <table className="host-table">
                    <tbody>
                      {r.hosts.map(h => (
                        <tr key={h.host}>
                          <td className="host-name">{h.host}</td>
                          {h.checks.map(c => (
                            <td key={c.protocol} className={c.outcome === 'ok' ? 'is-ok' : c.outcome === 'unsupported' ? '' : 'is-bad'}>
                              {c.protocol}: {outcomes()[c.outcome]}{c.latencyMs != null ? `, ${Math.round(c.latencyMs)} ${t('мс', 'ms')}` : ''}{c.bytes > 0 ? `, ${Math.round(c.bytes / 1024)} ${t('КБ', 'KB')}` : ''}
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
            <h2>{t('Не помогло?', 'Didn’t help?')}</h2>
            <p className="page-lede">{t('Сохраните отчёт и отправьте его разработчику. В нём нет паролей и истории — только результаты проверок и журнал.', 'Save a report and send it to the developer. It holds no passwords or history, only check results and the log.')}</p>
          </div>
          <ActionButton className="button" busyLabel={t('Собираю отчёт', 'Preparing the report')} onClick={async () => {
            const path = await run(() => api.saveReport());
            if (path) notify('success', t('Отчёт сохранён на рабочий стол.', 'Report saved to your desktop.'));
          }}><Icon name="file" /> {t('Сохранить отчёт', 'Save report')}</ActionButton>
        </div>
      </section>
    </div>
  );
}

const rank = (c: SystemCheck) => ({ problem: 0, warning: 1, info: 2, ok: 3 })[c.severity];
