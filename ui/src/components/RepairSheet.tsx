import { useEffect, useRef, useState } from 'react';
import { api } from '../bridge';
import { techniqueName, useStore } from '../store';
import type { Issue, RepairResult } from '../types';
import { Icon, type IconName } from './Icon';
import { Spinner } from './Controls';

const ISSUES: { id: Issue; icon: IconName; title: string; hint: string }[] = [
  { id: 'youtube', icon: 'play', title: 'YouTube не открывается или видео тормозит', hint: 'Подберу альт для сайта и для видео, проверю скорость' },
  { id: 'discord', icon: 'message', title: 'Discord не загружается', hint: 'Подберу другой способ для Discord и сайтов' },
  { id: 'voice', icon: 'mic', title: 'В Discord не слышно голос', hint: 'Подберу альт, с которым голосовые серверы отвечают' },
  { id: 'twitch', icon: 'twitch', title: 'Twitch не открывается или стрим не грузится', hint: 'Подберу альт для сайта и серверов стримов' },
  { id: 'telegram', icon: 'send', title: 'Telegram не подключается', hint: 'Проверю дорогу до его серверов' },
  { id: 'game', icon: 'gamepad', title: 'Игра не подключается', hint: 'Включу режим для игр' },
  { id: 'site', icon: 'globe', title: 'Не открывается другой сайт', hint: 'Добавлю его и проверю' },
  { id: 'exclude', icon: 'block', title: 'Какой-то сайт сломался после включения', hint: 'Rafferty перестанет его трогать' },
];

const GROUP_NAMES: Record<string, string> = { youtube: 'YouTube', video: 'Видео YouTube', sites: 'Discord и сайты', voice: 'Голос Discord', twitch: 'Twitch' };

type Step = { kind: 'choose' } | { kind: 'input'; issue: 'site' | 'exclude' } | { kind: 'working'; issue: Issue } | { kind: 'result'; issue: Issue; value?: string; result: RepairResult };

/** "Something does not work": plain choices that each map to one repair action. */
export function RepairSheet({ onClose, onDiagnostics }: { onClose(): void; onDiagnostics(): void }) {
  const { snapshot, tune, techniques, notify } = useStore();
  const [step, setStep] = useState<Step>({ kind: 'choose' });
  const [value, setValue] = useState('');
  const dialog = useRef<HTMLDivElement>(null);
  const busy = step.kind === 'working';

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape' && !busy) onClose(); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [busy, onClose]);

  useEffect(() => { dialog.current?.querySelector<HTMLElement>('button, input')?.focus(); }, [step.kind]);

  const repair = async (issue: Issue, input?: string) => {
    setStep({ kind: 'working', issue });
    try {
      const result = await api.repair(issue, input);
      setStep({ kind: 'result', issue, value: input, result });
    } catch (error) {
      notify('error', error instanceof Error ? error.message : String(error));
      setStep({ kind: 'choose' });
    }
  };

  const choose = (issue: Issue) => {
    if (issue === 'site' || issue === 'exclude') { setValue(''); setStep({ kind: 'input', issue }); }
    else void repair(issue);
  };

  return (
    <div className="sheet-backdrop" onMouseDown={e => { if (e.target === e.currentTarget && !busy) onClose(); }}>
      <div className="sheet" role="dialog" aria-modal="true" aria-labelledby="sheet-title" ref={dialog}>
        <header className="sheet-head">
          {step.kind === 'input' || step.kind === 'result' ? (
            <button type="button" className="icon-button" aria-label="Назад" onClick={() => setStep({ kind: 'choose' })}><Icon name="back" /></button>
          ) : <span className="sheet-head-spacer" />}
          <h2 id="sheet-title">{step.kind === 'working' ? 'Чиню…' : step.kind === 'result' ? 'Готово' : 'Что не работает?'}</h2>
          <button type="button" className="icon-button" aria-label="Закрыть" onClick={onClose} disabled={busy}><Icon name="close" /></button>
        </header>

        {step.kind === 'choose' && (
          <>
            {!snapshot?.isAdministrator && (
              <p className="sheet-note is-warning">Rafferty запущен без прав администратора — сначала перезапустите его на вкладке «Диагностика».</p>
            )}
            <ul className="issue-list">
              {ISSUES.map(issue => (
                <li key={issue.id}>
                  <button type="button" className="issue" onClick={() => choose(issue.id)} disabled={!snapshot?.isAdministrator}>
                    <span className="issue-icon"><Icon name={issue.icon} size={18} /></span>
                    <span className="issue-text"><span className="issue-title">{issue.title}</span><span className="issue-hint">{issue.hint}</span></span>
                    <Icon name="chevron" size={16} />
                  </button>
                </li>
              ))}
            </ul>
            <div className="sheet-foot">
              <button type="button" className="button is-quiet" onClick={() => void repair('everything')} disabled={!snapshot?.isAdministrator}>
                <Icon name="sparkle" /> Ничего не работает — исправить всё
              </button>
            </div>
          </>
        )}

        {step.kind === 'input' && (
          <form className="sheet-form" onSubmit={e => { e.preventDefault(); if (value.trim()) void repair(step.issue, value.trim()); }}>
            <label htmlFor="repair-site" className="sheet-label">
              {step.issue === 'site' ? 'Адрес сайта, который не открывается' : 'Адрес сайта, который сломался'}
            </label>
            <input id="repair-site" className="input" value={value} onChange={e => setValue(e.target.value)}
              placeholder={step.issue === 'site' ? 'например, rutracker.org' : 'например, online.sberbank.ru'} autoComplete="off" spellCheck={false} />
            <p className="sheet-hint">
              {step.issue === 'site'
                ? 'Можно вставить ссылку целиком — Rafferty сам вырежет адрес.'
                : 'Так бывает с банками и сайтами с защитой. Rafferty будет пропускать этот сайт как есть.'}
            </p>
            <button type="submit" className="button is-primary" disabled={!value.trim()}>
              {step.issue === 'site' ? 'Добавить и проверить' : 'Больше не трогать'}
            </button>
          </form>
        )}

        {step.kind === 'working' && (
          <div className="sheet-working">
            <Spinner size={22} />
            {tune.round && (step.issue === 'youtube' || step.issue === 'discord' || step.issue === 'voice' || step.issue === 'twitch' || step.issue === 'site' || step.issue === 'everything') ? (
              <div className="working-text">
                <p>Пробую способ {tune.round.index + 1} из {tune.round.total}.</p>
                <ul className="working-groups">
                  {tune.round.groups.map(g => (
                    <li key={g.group}>{GROUP_NAMES[g.group] ?? g.group}: «{techniqueName(techniques, g.techniqueId)}»{g.state === 'testing' ? '…' : g.state === 'passed' ? ' — работает' : ' — не подошёл'}</li>
                  ))}
                </ul>
              </div>
            ) : (
              <p className="working-text">Это займёт несколько секунд. Не закрывайте окно.</p>
            )}
            {snapshot?.activity === 'tuning' && <button type="button" className="button is-quiet" onClick={() => void api.cancel()}>Остановить</button>}
          </div>
        )}

        {step.kind === 'result' && (
          <div className={`sheet-result is-${step.result.kind}`}>
            <span className="result-icon"><Icon name={step.result.kind === 'success' ? 'check' : step.result.kind === 'info' ? 'info' : 'warning'} size={22} /></span>
            <p className="result-text">{step.result.message}</p>
            {step.result.askFeedback ? (
              <div className="result-actions">
                <span className="result-question">Заработало?</span>
                <button type="button" className="button is-primary" onClick={onClose}>Да, работает</button>
                <button type="button" className="button" onClick={() => void repair(step.issue, step.value)}>Нет, попробовать другой способ</button>
              </div>
            ) : (
              <div className="result-actions">
                <button type="button" className="button is-primary" onClick={onClose}>Закрыть</button>
                {step.result.kind !== 'success' && (
                  <button type="button" className="button" onClick={() => { onClose(); onDiagnostics(); }}>Открыть диагностику</button>
                )}
              </div>
            )}
          </div>
        )}
      </div>
    </div>
  );
}
