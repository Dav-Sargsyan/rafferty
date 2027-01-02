import { useEffect, useRef, useState } from 'react';
import { api } from '../bridge';
import { techniqueName, useStore } from '../store';
import type { Issue, RepairResult } from '../types';
import { Icon, type IconName } from './Icon';
import { Spinner } from './Controls';
import { t } from '../lang';

const issues = (): { id: Issue; icon: IconName; title: string; hint: string }[] => [
  { id: 'youtube', icon: 'play', title: t('YouTube не открывается или видео тормозит', 'YouTube won’t open or videos stutter'), hint: t('Подберу альт для сайта и для видео, проверю скорость', 'I’ll find an alt for the site and one for video, and test the speed') },
  { id: 'discord', icon: 'message', title: t('Discord не загружается', 'Discord won’t load'), hint: t('Подберу другой способ для Discord и сайтов', 'I’ll find another method for Discord and sites') },
  { id: 'voice', icon: 'mic', title: t('В Discord не слышно голос', 'No sound in Discord voice chat'), hint: t('Подберу альт, с которым голосовые серверы отвечают', 'I’ll find an alt that gets a reply from the voice servers') },
  { id: 'twitch', icon: 'twitch', title: t('Twitch не открывается или стрим не грузится', 'Twitch won’t open or a stream won’t load'), hint: t('Подберу альт для сайта и серверов стримов', 'I’ll find an alt for the site and the stream servers') },
  { id: 'telegram', icon: 'send', title: t('Telegram не подключается', 'Telegram won’t connect'), hint: t('Проверю дорогу до его серверов', 'I’ll check the way to its servers') },
  { id: 'game', icon: 'gamepad', title: t('Игра не подключается', 'A game won’t connect'), hint: t('Включу режим для игр', 'I’ll turn on game mode') },
  { id: 'site', icon: 'globe', title: t('Не открывается другой сайт', 'Another site won’t open'), hint: t('Добавлю его и проверю', 'I’ll add it and check') },
  { id: 'exclude', icon: 'block', title: t('Какой-то сайт сломался после включения', 'A site broke after turning Rafferty on'), hint: t('Rafferty перестанет его трогать', 'Rafferty will leave it alone') },
];

const groupNames = (): Record<string, string> => ({ youtube: 'YouTube', video: t('Видео YouTube', 'YouTube video'), sites: t('Discord и сайты', 'Discord and sites'), voice: t('Голос Discord', 'Discord voice'), twitch: 'Twitch' });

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
            <button type="button" className="icon-button" aria-label={t('Назад', 'Back')} onClick={() => setStep({ kind: 'choose' })}><Icon name="back" /></button>
          ) : <span className="sheet-head-spacer" />}
          <h2 id="sheet-title">{step.kind === 'working' ? t('Чиню…', 'Fixing it…') : step.kind === 'result' ? t('Готово', 'Done') : t('Что не работает?', 'What isn’t working?')}</h2>
          <button type="button" className="icon-button" aria-label={t('Закрыть', 'Close')} onClick={onClose} disabled={busy}><Icon name="close" /></button>
        </header>

        {step.kind === 'choose' && (
          <>
            {!snapshot?.isAdministrator && (
              <p className="sheet-note is-warning">{t('Rafferty запущен без прав администратора — сначала перезапустите его на вкладке «Диагностика».', 'Rafferty is running without administrator rights. Restart it from the Diagnostics tab first.')}</p>
            )}
            <ul className="issue-list">
              {issues().map(issue => (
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
                <Icon name="sparkle" /> {t('Ничего не работает — исправить всё', 'Nothing works: fix everything')}
              </button>
            </div>
          </>
        )}

        {step.kind === 'input' && (
          <form className="sheet-form" onSubmit={e => { e.preventDefault(); if (value.trim()) void repair(step.issue, value.trim()); }}>
            <label htmlFor="repair-site" className="sheet-label">
              {step.issue === 'site' ? t('Адрес сайта, который не открывается', 'Address of the site that won’t open') : t('Адрес сайта, который сломался', 'Address of the site that broke')}
            </label>
            <input id="repair-site" className="input" value={value} onChange={e => setValue(e.target.value)}
              placeholder={step.issue === 'site' ? t('например, rutracker.org', 'for example, rutracker.org') : t('например, online.sberbank.ru', 'for example, mybank.com')} autoComplete="off" spellCheck={false} />
            <p className="sheet-hint">
              {step.issue === 'site'
                ? t('Можно вставить ссылку целиком — Rafferty сам вырежет адрес.', 'You can paste the whole link: Rafferty will pick out the address.')
                : t('Так бывает с банками и сайтами с защитой. Rafferty будет пропускать этот сайт как есть.', 'This happens with banks and other protected sites. Rafferty will let this one through untouched.')}
            </p>
            <button type="submit" className="button is-primary" disabled={!value.trim()}>
              {step.issue === 'site' ? t('Добавить и проверить', 'Add and check') : t('Больше не трогать', 'Leave it alone')}
            </button>
          </form>
        )}

        {step.kind === 'working' && (
          <div className="sheet-working">
            <Spinner size={22} />
            {tune.round && (step.issue === 'youtube' || step.issue === 'discord' || step.issue === 'voice' || step.issue === 'twitch' || step.issue === 'site' || step.issue === 'everything') ? (
              <div className="working-text">
                <p>{t(`Пробую способ ${tune.round.index + 1} из ${tune.round.total}.`, `Trying method ${tune.round.index + 1} of ${tune.round.total}.`)}</p>
                <ul className="working-groups">
                  {tune.round.groups.map(g => (
                    <li key={g.group}>{groupNames()[g.group] ?? g.group}: {t(`«${techniqueName(techniques, g.techniqueId)}»`, techniqueName(techniques, g.techniqueId))}{g.state === 'testing' ? '…' : g.state === 'passed' ? t(' — работает', ' works') : t(' — не подошёл', ' didn’t work')}</li>
                  ))}
                </ul>
              </div>
            ) : (
              <p className="working-text">{t('Это займёт несколько секунд. Не закрывайте окно.', 'This takes a few seconds. Keep the window open.')}</p>
            )}
            {snapshot?.activity === 'tuning' && <button type="button" className="button is-quiet" onClick={() => void api.cancel()}>{t('Остановить', 'Stop')}</button>}
          </div>
        )}

        {step.kind === 'result' && (
          <div className={`sheet-result is-${step.result.kind}`}>
            <span className="result-icon"><Icon name={step.result.kind === 'success' ? 'check' : step.result.kind === 'info' ? 'info' : 'warning'} size={22} /></span>
            <p className="result-text">{step.result.message}</p>
            {step.result.askFeedback ? (
              <div className="result-actions">
                <span className="result-question">{t('Заработало?', 'Does it work now?')}</span>
                <button type="button" className="button is-primary" onClick={onClose}>{t('Да, работает', 'Yes, it works')}</button>
                <button type="button" className="button" onClick={() => void repair(step.issue, step.value)}>{t('Нет, попробовать другой способ', 'No, try another method')}</button>
              </div>
            ) : (
              <div className="result-actions">
                <button type="button" className="button is-primary" onClick={onClose}>{t('Закрыть', 'Close')}</button>
                {step.result.kind !== 'success' && (
                  <button type="button" className="button" onClick={() => { onClose(); onDiagnostics(); }}>{t('Открыть диагностику', 'Open Diagnostics')}</button>
                )}
              </div>
            )}
          </div>
        )}
      </div>
    </div>
  );
}
