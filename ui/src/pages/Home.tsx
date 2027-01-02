import { useEffect, useState } from 'react';
import { api } from '../bridge';
import { ago, serviceName, techniqueName, useStore } from '../store';
import type { HostCheck, Recipe, Snapshot, TargetReport } from '../types';
import { Lamp, type LampState } from '../components/Lamp';
import { Icon, type IconName } from '../components/Icon';
import { Spinner, StatusMark } from '../components/Controls';
import { t } from '../lang';

/** Services on the home page (the internet check only speaks up when it fails); those with a group show their alt and arrows to switch it. */
const services = (): { id: string; name: string; icon: IconName; group?: 'youtube' | 'video' | 'sites' | 'voice' | 'twitch'; units?: string }[] => [
  { id: 'youtube', name: 'YouTube', icon: 'play', group: 'youtube' },
  { id: 'video', name: t('Видео YouTube', 'YouTube video'), icon: 'film', group: 'video', units: t('серверов', 'servers') },
  { id: 'discord', name: 'Discord', icon: 'message', group: 'sites' },
  { id: 'voice', name: t('Голос Discord', 'Discord voice'), icon: 'mic', group: 'voice', units: t('серверов', 'servers') },
  { id: 'twitch', name: 'Twitch', icon: 'twitch', group: 'twitch', units: t('серверов', 'servers') },
];

const groupNames = (): Record<string, string> => ({ youtube: 'YouTube', video: t('Видео YouTube', 'YouTube video'), sites: t('Discord и сайты', 'Discord and sites'), voice: t('Голос Discord', 'Discord voice'), twitch: 'Twitch' });
const TUNE_GROUPS = ['youtube', 'video', 'sites', 'voice', 'twitch'] as const;

interface Status { title: string; text: string; lamp: LampState }

function describe(s: Snapshot, reports: TargetReport[] | null): Status {
  const running = s.engine.state === 'running';
  if (!s.isAdministrator) return { lamp: 'trouble', title: t('Нужны права администратора', 'Administrator rights needed'), text: t('Без них Windows не даёт Rafferty работать с трафиком. Перезапустите программу — Windows спросит разрешение.', 'Without them Windows won’t let Rafferty work with network traffic. Restart the program and Windows will ask for permission.') };
  if (s.activity === 'tuning') return { lamp: 'warming', title: t('Подбираю настройки', 'Finding what works'), text: t('Пробую способы обхода по очереди и проверяю каждый настоящей загрузкой. Обычно это одна-две минуты.', 'Trying bypass methods one by one and testing each with a real download. This usually takes a minute or two.') };
  if (s.activity === 'repair') return { lamp: 'warming', title: t('Чиню', 'Fixing it'), text: t('Это займёт несколько секунд.', 'This takes a few seconds.') };
  if (s.activity === 'selftest') return { lamp: 'warming', title: t('Самопроверка', 'Self-test'), text: t('Запускаю каждый набор приёмов, чтобы убедиться, что движок их принимает.', 'Starting every set of methods to make sure the engine accepts them.') };
  if (s.engine.state === 'starting') return { lamp: 'warming', title: t('Включаю', 'Turning on'), text: t('Пара секунд.', 'Just a couple of seconds.') };
  if (s.engine.state === 'stopping') return { lamp: 'warming', title: t('Выключаю', 'Turning off'), text: t('Пара секунд.', 'Just a couple of seconds.') };
  if (s.engine.state === 'failed') return { lamp: 'trouble', title: t('Не удалось включить', 'Could not turn on'), text: s.engine.error ?? t('Откройте «Диагностику» — там видно, что мешает.', 'Open Diagnostics to see what is in the way.') };
  if (!running) return { lamp: 'off', title: t('Обход выключен', 'Bypass is off'), text: t('Нажмите на лампу. YouTube, Discord и Twitch заработают через пару секунд.', 'Press the lamp. YouTube, Discord and Twitch will work in a couple of seconds.') };
  if (s.checking || !reports) {
    const only = services().filter(x => s.checkingTargets.includes(x.id));
    return { lamp: 'lit', title: t('Обход включён', 'Bypass is on'), text: only.length > 0 && only.length < services().length ? t(`Проверяю: ${only.map(x => x.name).join(', ')}…`, `Checking: ${only.map(x => x.name).join(', ')}…`) : t('Проверяю, всё ли открывается…', 'Checking that everything opens…') };
  }
  const broken = reports.filter(r => r.id !== 'internet' && r.id !== 'telegram' && r.health !== 'working');
  const slow = broken.filter(r => r.hosts.every(h => h.reached));
  const offline = reports.find(r => r.id === 'internet')?.health === 'blocked';
  if (offline) return { lamp: 'trouble', title: t('Нет интернета', 'No internet'), text: t('Не открываются даже обычные сайты. Проверьте подключение к сети.', 'Even ordinary sites don’t open. Check your network connection.') };
  if (broken.length === 0) return { lamp: 'lit', title: t('Всё работает', 'Everything works'), text: t('YouTube, Discord, голосовые звонки и Twitch работают. Можно свернуть окно — Rafferty останется в трее.', 'YouTube, Discord, voice calls and Twitch all work. You can minimize the window: Rafferty stays in the tray.') };
  if (slow.length === broken.length) return { lamp: 'lit', title: t('Видео загружается медленно', 'Video loads slowly'), text: t(`${slow.map(serviceName).join(' и ')}: открывается, но может подтормаживать. Переключите альт стрелками ниже или нажмите «Что-то не работает?» — Rafferty поищет быстрее.`, `${slow.map(serviceName).join(' and ')}: it opens but may stutter. Switch the alt with the arrows below, or press “Something not working?” and Rafferty will look for a faster one.`) };
  return { lamp: 'trouble', title: t('Работает не всё', 'Not everything works'), text: t(`${broken.map(serviceName).join(' и ')} пока не работает. Переключите альт стрелками ниже или нажмите «Что-то не работает?» — Rafferty подберёт сам.`, `Not working yet: ${broken.map(serviceName).join(' and ')}. Switch the alt with the arrows below, or press “Something not working?” and Rafferty will find one for you.`) };
}

export function Home({ onRepair, onDiagnostics }: { onRepair(): void; onDiagnostics(): void }) {
  const { snapshot, tune, techniques, liveChecks, run } = useStore();
  if (!snapshot) return <div className="page-loading"><Spinner size={20} /></div>;

  const s = snapshot;
  const status = describe(s, s.lastReports);
  const running = s.engine.state === 'running' || s.engine.state === 'starting';
  const busy = s.activity !== null || s.engine.state === 'starting' || s.engine.state === 'stopping';
  const progress = s.activity === 'tuning' && tune.round ? (tune.round.index + (tune.round.state === 'testing' ? 0.5 : 1)) / tune.round.total : null;

  const toggle = () => {
    if (!s.isAdministrator) return void run(() => api.fixSystemCheck('admin'));
    if (s.activity) return void run(() => api.cancel());
    void run(() => (running ? api.disconnect() : api.connect()));
  };

  return (
    <div className="home">
      <section className="hero">
        <Lamp state={status.lamp} progress={progress} onClick={toggle} disabled={s.engine.state === 'stopping'}
          label={!s.isAdministrator ? t('Перезапустить с правами администратора', 'Restart as administrator') : s.activity ? t('Остановить', 'Stop') : running ? t('Выключить обход', 'Turn the bypass off') : t('Включить обход', 'Turn the bypass on')} />
        <div className="hero-text">
          <h1>{status.title}</h1>
          <p className="hero-lede">{status.text}</p>

          {s.activity === 'tuning' && tune.round && (
            <ul className="tune-lines" aria-live="polite">
              {TUNE_GROUPS.filter(g => tune.found[g] || tune.round!.groups.some(r => r.group === g)).map(g => {
                const found = tune.found[g];
                const current = tune.round!.groups.find(r => r.group === g);
                return (
                  <li key={g} className={found ? 'is-found' : undefined}>
                    <StatusMark tone={found ? 'ok' : 'busy'} />
                    <span className="tune-group">{groupNames()[g]}</span>
                    <span className="tune-what">{found ? (found === 'as-is' ? t('работает без обхода', 'works without a bypass') : t(`работает ${techniqueName(techniques, found)}`, `${techniqueName(techniques, found)} works`)) : current ? (current.techniqueId === 'as-is' ? t('пробую без обхода', 'trying without a bypass') : t(`пробую ${techniqueName(techniques, current.techniqueId)}`, `trying ${techniqueName(techniques, current.techniqueId)}`)) : ''}</span>
                  </li>
                );
              })}
              <li className="tune-count">{t('Вариант', 'Option')} {Math.min(tune.round.index + 1, tune.round.total)} {t('из', 'of')} {tune.round.total}</li>
            </ul>
          )}

          <div className="hero-actions">
            {!s.isAdministrator ? (
              <button type="button" className="button is-primary" onClick={() => void run(() => api.fixSystemCheck('admin'))}>{t('Перезапустить с правами', 'Restart as administrator')}</button>
            ) : s.activity === 'tuning' ? (
              <button type="button" className="button" onClick={() => void run(() => api.cancel())}>{t('Остановить подбор', 'Stop searching')}</button>
            ) : s.engine.state === 'failed' ? (
              <>
                <button type="button" className="button is-primary" onClick={() => void run(() => api.connect())}>{t('Попробовать снова', 'Try again')}</button>
                <button type="button" className="button" onClick={onDiagnostics}>{t('Диагностика', 'Diagnostics')}</button>
              </>
            ) : running ? (
              <>
                <button type="button" className="button is-primary" onClick={onRepair} disabled={busy}>
                  <Icon name="wrench" /> {t('Что-то не работает?', 'Something not working?')}
                </button>
                <button type="button" className="button is-quiet" onClick={toggle} disabled={busy}>{t('Выключить', 'Turn off')}</button>
              </>
            ) : (
              <>
                <button type="button" className="button is-primary" onClick={toggle} disabled={busy}>
                  <Icon name="power" /> {t('Включить', 'Turn on')}
                </button>
                <button type="button" className="button is-quiet" onClick={onRepair} disabled={busy}>{t('Что-то не работает?', 'Something not working?')}</button>
              </>
            )}
          </div>
        </div>
      </section>

      <section className="services" aria-label={t('Сервисы', 'Services')}>
        {services().map(service => (
          <ServiceTile key={service.id} name={service.name} icon={service.icon} units={service.units}
            report={s.lastReports?.find(r => r.id === service.id) ?? null}
            live={s.checkingTargets.includes(service.id) ? [...liveChecks.values()].filter(h => h.targetId === service.id) : null}
            checking={s.checkingTargets.includes(service.id)}
            alt={service.group ? (
              <AltSwitch group={service.group} name={techniqueName(techniques, s.recipe[SLOT[service.group]])}
                disabled={busy || !s.isAdministrator} />
            ) : null} />
        ))}
      </section>

      <TelegramRow snapshot={s} />

      {s.update.state === 'ready' && (
        <div className="update-bar">
          <span>{t(`Версия ${s.update.version} скачана. Она включится при следующем запуске.`, `Version ${s.update.version} is downloaded. It takes over the next time you start Rafferty.`)}</span>
          <button type="button" className="button is-small" disabled={busy} onClick={() => void run(() => api.installUpdate())}>{t('Обновить сейчас', 'Update now')}</button>
        </div>
      )}

      <footer className="home-foot">
        <span>
          {s.manual ? t('Способы выбраны вручную в разделе «Для профи».', 'Methods were chosen by hand in Advanced.')
            : s.tunedAt ? t(`Настроено для этой сети ${ago(s.tunedAt)}.`, `Tuned for this network ${ago(s.tunedAt)}.`) : t('Эта сеть ещё не настраивалась — Rafferty подберёт всё сам при включении.', 'This network hasn’t been tuned yet. Rafferty will do it when you turn it on.')}
          {s.lastCheckedAt && !s.checking && t(` Проверено ${ago(s.lastCheckedAt)}.`, ` Checked ${ago(s.lastCheckedAt)}.`)}
        </span>
        <button type="button" className="link-button" disabled={s.checking || busy} onClick={() => void run(() => api.runChecks())}>
          <Icon name="refresh" size={14} /> {t('Проверить снова', 'Check again')}
        </button>
      </footer>
    </div>
  );
}

const SLOT: Record<'youtube' | 'video' | 'sites' | 'voice' | 'twitch', keyof Recipe> = { youtube: 'youtube', video: 'video', sites: 'sites', voice: 'voice', twitch: 'twitch' };

/** Set by the button, so that a Telegram which is simply closed is not "waited for" forever. */
let askedTelegram = 0;
const ASKED_FOR = 120_000;

/** Telegram is closed by address, so it has no alts: the app itself is connected through Rafferty, with the bypass on or off. */
function TelegramRow({ snapshot: s }: { snapshot: Snapshot }) {
  const { run, notify } = useStore();
  const [working, setWorking] = useState(false);
  const { listening, clients, problem } = s.telegram;
  const report = s.lastReports?.find(r => r.id === 'telegram') ?? null;
  const checking = s.checkingTargets.includes('telegram');
  const closed = report?.hosts.filter(h => !h.ok).length ?? 0;
  const [, redraw] = useState(0);
  const asked = Date.now() - askedTelegram < ASKED_FOR;
  useEffect(() => {
    if (clients > 0) askedTelegram = 0;
    if (!asked) return;
    const timer = setTimeout(() => redraw(n => n + 1), ASKED_FOR);
    return () => clearTimeout(timer);
  }, [asked, clients]);

  let tone: 'ok' | 'warn' | 'bad' | 'idle' | 'busy' = 'idle';
  let label = t('Не подключён', 'Not connected');
  let detail = t('Если Telegram на компьютере не грузится, подключите его через Rafferty. Обход для этого включать не нужно.', 'If Telegram Desktop won’t load, connect it through Rafferty. The bypass doesn’t have to be on.');
  if (problem) { tone = 'bad'; label = t('Не удалось включить', 'Could not turn on'); detail = t(`${problem} Нажмите «Подключить» ещё раз.`, `${problem} Press “Connect” again.`); }
  else if (listening && report?.health === 'blocked' && !checking) { tone = 'bad'; label = t('Серверы закрыты', 'Servers are blocked'); detail = t('Провайдер закрыл все известные адреса Telegram. Попробуйте позже: часто это проходит.', 'Your provider has blocked every known Telegram address. Try again later: this often passes.'); }
  else if (listening && clients === 0 && !asked) { label = t('Telegram не запущен', 'Telegram isn’t running'); detail = t('Прокси готов: откройте Telegram, и он подключится сам. Если не подключился, нажмите «Открыть Telegram».', 'The proxy is ready: open Telegram and it connects by itself. If it doesn’t, press “Open Telegram”.'); }
  else if (listening && clients === 0) { tone = 'busy'; label = t('Жду Telegram', 'Waiting for Telegram'); detail = t('Согласитесь включить прокси в окне Telegram. Окна нет? Вставьте ссылку в адресную строку браузера.', 'Agree to enable the proxy in the Telegram window. No window? Paste the link into your browser’s address bar.'); }
  else if (listening && closed > 0 && !checking) { tone = 'warn'; label = t('Работает частично', 'Partly works'); detail = t(`Не отвечает дата-центров: ${closed} из ${report!.hosts.length}. Часть фото и видео может не грузиться.`, `${closed} of ${report!.hosts.length} data centers are not responding. Some photos and videos may not load.`); }
  else if (listening) { tone = 'ok'; label = t('Подключён', 'Connected'); detail = t('Держите Rafferty запущенным: когда он закрыт, Telegram не подключится.', 'Keep Rafferty running: Telegram can’t connect while it is closed.'); }

  const act = (job: () => Promise<unknown>) => { setWorking(true); void run(job).finally(() => setWorking(false)); };
  const connect = () => { askedTelegram = Date.now(); act(() => api.connectTelegram()); };
  const copy = () => act(async () => {
    await navigator.clipboard.writeText(`tg://proxy?server=127.0.0.1&port=${s.settings.telegramPort}&secret=${s.settings.telegramSecret}`);
    notify('success', t('Ссылка скопирована. Вставьте её в адресную строку браузера и нажмите Enter.', 'Link copied. Paste it into your browser’s address bar and press Enter.'));
  });
  const disconnect = () => act(async () => {
    await api.disconnectTelegram();
    notify('info', t('Теперь выключите прокси и в самом Telegram, иначе он не подключится.', 'Now turn the proxy off in Telegram too, or it won’t connect.'));
  });

  return (
    <section className={`telegram is-${tone}`} aria-label="Telegram">
      <span className="service-icon"><Icon name="send" size={18} /></span>
      <div className="telegram-text">
        <p className="telegram-head"><strong>Telegram</strong> <span className="telegram-state" aria-live="polite"><StatusMark tone={tone} /> {label}</span></p>
        <p className="telegram-detail">{detail}</p>
      </div>
      <div className="telegram-actions">
        {listening && clients === 0 && <button type="button" className="button is-small is-quiet" onClick={copy} disabled={working}>{t('Скопировать ссылку', 'Copy link')}</button>}
        {(!listening || clients === 0) && <button type="button" className="button is-small" onClick={connect} disabled={working}>{listening ? t('Открыть Telegram', 'Open Telegram') : t('Подключить', 'Connect')}</button>}
        {listening && <button type="button" className="button is-small is-quiet" onClick={disconnect} disabled={working}>{t('Отключить', 'Disconnect')}</button>}
      </div>
    </section>
  );
}

/** "‹ Альт 3 ›": one click switches the alt and the sites are checked again right away. */
function AltSwitch({ group, name, disabled }: { group: string; name: string; disabled: boolean }) {
  const { run } = useStore();
  const [switching, setSwitching] = useState(false);
  const step = (delta: number) => {
    setSwitching(true);
    void run(() => api.stepTechnique(group, delta)).finally(() => setSwitching(false));
  };
  const off = disabled || switching;
  return (
    <span className="alt-switch">
      <button type="button" className="alt-step" onClick={() => step(-1)} disabled={off} aria-label={t(`Предыдущий альт для ${groupNames()[group]}`, `Previous alt for ${groupNames()[group]}`)} title={t('Предыдущий альт', 'Previous alt')}>
        <Icon name="back" size={14} />
      </button>
      <span className="alt-name" aria-live="polite">{switching ? <Spinner size={12} /> : name}</span>
      <button type="button" className="alt-step" onClick={() => step(1)} disabled={off} aria-label={t(`Следующий альт для ${groupNames()[group]}`, `Next alt for ${groupNames()[group]}`)} title={t('Следующий альт', 'Next alt')}>
        <Icon name="chevron" size={14} />
      </button>
    </span>
  );
}

function ServiceTile({ name, icon, report, live, checking, alt, units = t('адресов', 'addresses') }: {
  name: string; icon: IconName; report: TargetReport | null; live: HostCheck[] | null; checking: boolean; alt: React.ReactNode; units?: string;
}) {
  let tone: 'ok' | 'warn' | 'bad' | 'idle' | 'busy' = 'idle';
  let label = t('Не проверено', 'Not checked');
  let detail = '';
  if (checking) {
    tone = 'busy';
    label = t('Проверяю', 'Checking');
    if (live && live.length > 0) detail = t(`${live.filter(h => h.ok).length} из ${live.length} ответило`, `${live.filter(h => h.ok).length} of ${live.length} replied`);
  } else if (report) {
    const ok = report.hosts.filter(h => h.ok);
    const latency = ok.length ? Math.round(ok.reduce((sum, h) => sum + (h.latencyMs ?? 0), 0) / ok.length) : null;
    const mbps = Math.max(0, ...report.hosts.map(h => h.mbps ?? 0));
    if (report.health === 'working') { tone = 'ok'; label = t('Работает', 'Works'); detail = mbps ? t(`${Math.round(mbps)} Мбит/с`, `${Math.round(mbps)} Mbps`) : latency ? t(`отклик ${latency} мс`, `${latency} ms response`) : ''; }
    else if (report.health === 'partial' && report.hosts.every(h => h.reached)) { tone = 'warn'; label = t('Медленно', 'Slow'); detail = t(`${mbps.toFixed(1)} Мбит/с`, `${mbps.toFixed(1)} Mbps`); }
    else if (report.health === 'partial') { tone = 'warn'; label = t('Частично', 'Partly'); detail = t(`${ok.length} из ${report.hosts.length} ${units}`, `${ok.length} of ${report.hosts.length} ${units}`); }
    else if (report.health === 'blocked') { tone = 'bad'; label = t('Не работает', 'Not working'); detail = report.hosts.find(h => h.problem)?.problem ?? ''; }
  }
  return (
    <div className={`service is-${tone}`}>
      <span className="service-icon"><Icon name={icon} size={18} /></span>
      <span className="service-name">{name}</span>
      <span className="service-state"><StatusMark tone={tone} /> {label}</span>
      <span className="service-detail" title={detail}>{detail}</span>
      {alt && <span className="service-alt">{alt}</span>}
    </div>
  );
}
