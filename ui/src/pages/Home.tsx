import { useState } from 'react';
import { api } from '../bridge';
import { ago, techniqueName, useStore } from '../store';
import type { HostCheck, Recipe, Snapshot, TargetReport } from '../types';
import { Lamp, type LampState } from '../components/Lamp';
import { Icon, type IconName } from '../components/Icon';
import { Spinner, StatusMark } from '../components/Controls';

/** Services on the home page (the internet check only speaks up when it fails); those with a group show their alt and arrows to switch it. */
const SERVICES: { id: string; name: string; icon: IconName; group?: 'youtube' | 'video' | 'sites' | 'voice' | 'twitch'; units?: string }[] = [
  { id: 'youtube', name: 'YouTube', icon: 'play', group: 'youtube' },
  { id: 'video', name: 'Видео YouTube', icon: 'film', group: 'video', units: 'серверов' },
  { id: 'discord', name: 'Discord', icon: 'message', group: 'sites' },
  { id: 'voice', name: 'Голос Discord', icon: 'mic', group: 'voice', units: 'серверов' },
  { id: 'twitch', name: 'Twitch', icon: 'twitch', group: 'twitch', units: 'серверов' },
];

const GROUP_NAMES: Record<string, string> = { youtube: 'YouTube', video: 'Видео YouTube', sites: 'Discord и сайты', voice: 'Голос Discord', twitch: 'Twitch' };
const TUNE_GROUPS = ['youtube', 'video', 'sites', 'voice', 'twitch'] as const;

interface Status { title: string; text: string; lamp: LampState }

function describe(s: Snapshot, reports: TargetReport[] | null): Status {
  const running = s.engine.state === 'running';
  if (!s.isAdministrator) return { lamp: 'trouble', title: 'Нужны права администратора', text: 'Без них Windows не даёт Rafferty работать с трафиком. Перезапустите программу — Windows спросит разрешение.' };
  if (s.activity === 'tuning') return { lamp: 'warming', title: 'Подбираю настройки', text: 'Пробую способы обхода по очереди и проверяю каждый настоящей загрузкой. Обычно это одна-две минуты.' };
  if (s.activity === 'repair') return { lamp: 'warming', title: 'Чиню', text: 'Это займёт несколько секунд.' };
  if (s.activity === 'selftest') return { lamp: 'warming', title: 'Самопроверка', text: 'Запускаю каждый набор приёмов, чтобы убедиться, что движок их принимает.' };
  if (s.engine.state === 'starting') return { lamp: 'warming', title: 'Включаю', text: 'Пара секунд.' };
  if (s.engine.state === 'stopping') return { lamp: 'warming', title: 'Выключаю', text: 'Пара секунд.' };
  if (s.engine.state === 'failed') return { lamp: 'trouble', title: 'Не удалось включить', text: s.engine.error ?? 'Откройте «Диагностику» — там видно, что мешает.' };
  if (!running) return { lamp: 'off', title: 'Обход выключен', text: 'Нажмите на лампу. YouTube, Discord и Twitch заработают через пару секунд.' };
  if (s.checking || !reports) {
    const only = SERVICES.filter(x => s.checkingTargets.includes(x.id));
    return { lamp: 'lit', title: 'Обход включён', text: only.length > 0 && only.length < SERVICES.length ? `Проверяю: ${only.map(x => x.name).join(', ')}…` : 'Проверяю, всё ли открывается…' };
  }
  const broken = reports.filter(r => r.id !== 'internet' && r.id !== 'telegram' && r.health !== 'working');
  const slow = broken.filter(r => r.hosts.every(h => h.reached));
  const offline = reports.find(r => r.id === 'internet')?.health === 'blocked';
  if (offline) return { lamp: 'trouble', title: 'Нет интернета', text: 'Не открываются даже обычные сайты. Проверьте подключение к сети.' };
  if (broken.length === 0) return { lamp: 'lit', title: 'Всё работает', text: 'YouTube, Discord, голосовые звонки и Twitch работают. Можно свернуть окно — Rafferty останется в трее.' };
  if (slow.length === broken.length) return { lamp: 'lit', title: 'Видео загружается медленно', text: `${slow.map(r => r.name).join(' и ')}: открывается, но может подтормаживать. Переключите альт стрелками ниже или нажмите «Что-то не работает?» — Rafferty поищет быстрее.` };
  return { lamp: 'trouble', title: 'Работает не всё', text: `${broken.map(r => r.name).join(' и ')} пока не работает. Переключите альт стрелками ниже или нажмите «Что-то не работает?» — Rafferty подберёт сам.` };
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
          label={!s.isAdministrator ? 'Перезапустить с правами администратора' : s.activity ? 'Остановить' : running ? 'Выключить обход' : 'Включить обход'} />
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
                    <span className="tune-group">{GROUP_NAMES[g]}</span>
                    <span className="tune-what">{found ? (found === 'as-is' ? 'работает без обхода' : `работает ${techniqueName(techniques, found)}`) : current ? (current.techniqueId === 'as-is' ? 'пробую без обхода' : `пробую ${techniqueName(techniques, current.techniqueId)}`) : ''}</span>
                  </li>
                );
              })}
              <li className="tune-count">Вариант {Math.min(tune.round.index + 1, tune.round.total)} из {tune.round.total}</li>
            </ul>
          )}

          <div className="hero-actions">
            {!s.isAdministrator ? (
              <button type="button" className="button is-primary" onClick={() => void run(() => api.fixSystemCheck('admin'))}>Перезапустить с правами</button>
            ) : s.activity === 'tuning' ? (
              <button type="button" className="button" onClick={() => void run(() => api.cancel())}>Остановить подбор</button>
            ) : s.engine.state === 'failed' ? (
              <>
                <button type="button" className="button is-primary" onClick={() => void run(() => api.connect())}>Попробовать снова</button>
                <button type="button" className="button" onClick={onDiagnostics}>Диагностика</button>
              </>
            ) : running ? (
              <>
                <button type="button" className="button is-primary" onClick={onRepair} disabled={busy}>
                  <Icon name="wrench" /> Что-то не работает?
                </button>
                <button type="button" className="button is-quiet" onClick={toggle} disabled={busy}>Выключить</button>
              </>
            ) : (
              <>
                <button type="button" className="button is-primary" onClick={toggle} disabled={busy}>
                  <Icon name="power" /> Включить
                </button>
                <button type="button" className="button is-quiet" onClick={onRepair} disabled={busy}>Что-то не работает?</button>
              </>
            )}
          </div>
        </div>
      </section>

      <section className="services" aria-label="Сервисы">
        {SERVICES.map(service => (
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
          <span>Версия {s.update.version} скачана. Она включится при следующем запуске.</span>
          <button type="button" className="button is-small" disabled={busy} onClick={() => void run(() => api.installUpdate())}>Обновить сейчас</button>
        </div>
      )}

      <footer className="home-foot">
        <span>
          {s.manual ? 'Способы выбраны вручную в разделе «Для профи».'
            : s.tunedAt ? `Настроено для этой сети ${ago(s.tunedAt)}.` : 'Эта сеть ещё не настраивалась — Rafferty подберёт всё сам при включении.'}
          {s.lastCheckedAt && !s.checking && ` Проверено ${ago(s.lastCheckedAt)}.`}
        </span>
        <button type="button" className="link-button" disabled={s.checking || busy} onClick={() => void run(() => api.runChecks())}>
          <Icon name="refresh" size={14} /> Проверить снова
        </button>
      </footer>
    </div>
  );
}

const SLOT: Record<'youtube' | 'video' | 'sites' | 'voice' | 'twitch', keyof Recipe> = { youtube: 'youtube', video: 'video', sites: 'sites', voice: 'voice', twitch: 'twitch' };

/** Telegram is closed by address, so it has no alts: the app itself is connected through Rafferty, with the bypass on or off. */
function TelegramRow({ snapshot: s }: { snapshot: Snapshot }) {
  const { run, notify } = useStore();
  const [working, setWorking] = useState(false);
  const { listening, clients, problem } = s.telegram;
  const report = s.lastReports?.find(r => r.id === 'telegram') ?? null;
  const checking = s.checkingTargets.includes('telegram');
  const closed = report?.hosts.filter(h => !h.ok).length ?? 0;

  let tone: 'ok' | 'warn' | 'bad' | 'idle' | 'busy' = 'idle';
  let label = 'Не подключён';
  let detail = 'Если Telegram на компьютере не грузится, подключите его через Rafferty. Обход для этого включать не нужно.';
  if (problem) { tone = 'bad'; label = 'Не удалось включить'; detail = `${problem} Нажмите «Подключить» ещё раз.`; }
  else if (listening && report?.health === 'blocked' && !checking) { tone = 'bad'; label = 'Серверы закрыты'; detail = 'Провайдер закрыл все известные адреса Telegram. Попробуйте позже: часто это проходит.'; }
  else if (listening && clients === 0) { tone = 'busy'; label = 'Жду Telegram'; detail = 'Согласитесь включить прокси в окне Telegram. Окна нет? Вставьте ссылку в адресную строку браузера.'; }
  else if (listening && closed > 0 && !checking) { tone = 'warn'; label = 'Работает частично'; detail = `Не отвечает дата-центров: ${closed} из ${report!.hosts.length}. Часть фото и видео может не грузиться.`; }
  else if (listening) { tone = 'ok'; label = 'Подключён'; detail = 'Держите Rafferty запущенным: когда он закрыт, Telegram не подключится.'; }

  const act = (job: () => Promise<unknown>) => { setWorking(true); void run(job).finally(() => setWorking(false)); };
  const connect = () => act(() => api.connectTelegram());
  const copy = () => act(async () => {
    await navigator.clipboard.writeText(`tg://proxy?server=127.0.0.1&port=${s.settings.telegramPort}&secret=${s.settings.telegramSecret}`);
    notify('success', 'Ссылка скопирована. Вставьте её в адресную строку браузера и нажмите Enter.');
  });
  const disconnect = () => act(async () => {
    await api.disconnectTelegram();
    notify('info', 'Теперь выключите прокси и в самом Telegram, иначе он не подключится.');
  });

  return (
    <section className={`telegram is-${tone}`} aria-label="Telegram">
      <span className="service-icon"><Icon name="send" size={18} /></span>
      <div className="telegram-text">
        <p className="telegram-head"><strong>Telegram</strong> <span className="telegram-state" aria-live="polite"><StatusMark tone={tone} /> {label}</span></p>
        <p className="telegram-detail">{detail}</p>
      </div>
      <div className="telegram-actions">
        {listening && clients === 0 && <button type="button" className="button is-small is-quiet" onClick={copy} disabled={working}>Скопировать ссылку</button>}
        {(!listening || clients === 0) && <button type="button" className="button is-small" onClick={connect} disabled={working}>{listening ? 'Открыть Telegram' : 'Подключить'}</button>}
        {listening && <button type="button" className="button is-small is-quiet" onClick={disconnect} disabled={working}>Отключить</button>}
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
      <button type="button" className="alt-step" onClick={() => step(-1)} disabled={off} aria-label={`Предыдущий альт для ${GROUP_NAMES[group]}`} title="Предыдущий альт">
        <Icon name="back" size={14} />
      </button>
      <span className="alt-name" aria-live="polite">{switching ? <Spinner size={12} /> : name}</span>
      <button type="button" className="alt-step" onClick={() => step(1)} disabled={off} aria-label={`Следующий альт для ${GROUP_NAMES[group]}`} title="Следующий альт">
        <Icon name="chevron" size={14} />
      </button>
    </span>
  );
}

function ServiceTile({ name, icon, report, live, checking, alt, units = 'адресов' }: {
  name: string; icon: IconName; report: TargetReport | null; live: HostCheck[] | null; checking: boolean; alt: React.ReactNode; units?: string;
}) {
  let tone: 'ok' | 'warn' | 'bad' | 'idle' | 'busy' = 'idle';
  let label = 'Не проверено';
  let detail = '';
  if (checking) {
    tone = 'busy';
    label = 'Проверяю';
    if (live && live.length > 0) detail = `${live.filter(h => h.ok).length} из ${live.length} ответило`;
  } else if (report) {
    const ok = report.hosts.filter(h => h.ok);
    const latency = ok.length ? Math.round(ok.reduce((sum, h) => sum + (h.latencyMs ?? 0), 0) / ok.length) : null;
    const mbps = Math.max(0, ...report.hosts.map(h => h.mbps ?? 0));
    if (report.health === 'working') { tone = 'ok'; label = 'Работает'; detail = mbps ? `${Math.round(mbps)} Мбит/с` : latency ? `отклик ${latency} мс` : ''; }
    else if (report.health === 'partial' && report.hosts.every(h => h.reached)) { tone = 'warn'; label = 'Медленно'; detail = `${mbps.toFixed(1)} Мбит/с`; }
    else if (report.health === 'partial') { tone = 'warn'; label = 'Частично'; detail = `${ok.length} из ${report.hosts.length} ${units}`; }
    else if (report.health === 'blocked') { tone = 'bad'; label = 'Не работает'; detail = report.hosts.find(h => h.problem)?.problem ?? ''; }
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
