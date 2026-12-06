import { api } from '../bridge';
import { ago, techniqueName, useStore } from '../store';
import type { HostCheck, Snapshot, TargetReport } from '../types';
import { Lamp, type LampState } from '../components/Lamp';
import { Icon, type IconName } from '../components/Icon';
import { Spinner, StatusMark } from '../components/Controls';

const SERVICES: { id: string; name: string; icon: IconName }[] = [
  { id: 'youtube', name: 'YouTube', icon: 'play' },
  { id: 'discord', name: 'Discord', icon: 'message' },
  { id: 'internet', name: 'Интернет', icon: 'globe' },
];

const GROUP_NAMES: Record<string, string> = { youtube: 'YouTube', sites: 'Discord и сайты' };

interface Status { title: string; text: string; lamp: LampState }

function describe(s: Snapshot, reports: TargetReport[] | null): Status {
  const running = s.engine.state === 'running';
  if (!s.isAdministrator) return { lamp: 'trouble', title: 'Нужны права администратора', text: 'Без них Windows не даёт Rafferty работать с трафиком. Перезапустите программу — Windows спросит разрешение.' };
  if (s.activity === 'tuning') return { lamp: 'warming', title: 'Подбираю настройки', text: 'Пробую способы обхода по очереди и проверяю каждый настоящей загрузкой. Обычно это меньше минуты.' };
  if (s.activity === 'repair') return { lamp: 'warming', title: 'Чиню', text: 'Это займёт несколько секунд.' };
  if (s.activity === 'selftest') return { lamp: 'warming', title: 'Самопроверка', text: 'Запускаю каждый набор приёмов, чтобы убедиться, что движок их принимает.' };
  if (s.engine.state === 'starting') return { lamp: 'warming', title: 'Включаю', text: 'Пара секунд.' };
  if (s.engine.state === 'stopping') return { lamp: 'warming', title: 'Выключаю', text: 'Пара секунд.' };
  if (s.engine.state === 'failed') return { lamp: 'trouble', title: 'Не удалось включить', text: s.engine.error ?? 'Откройте «Диагностику» — там видно, что мешает.' };
  if (!running) return { lamp: 'off', title: 'Обход выключен', text: 'Нажмите на лампу. YouTube и Discord заработают через пару секунд.' };
  if (s.checking || !reports) return { lamp: 'lit', title: 'Обход включён', text: 'Проверяю, всё ли открывается…' };
  const broken = reports.filter(r => r.id !== 'internet' && r.health !== 'working');
  const offline = reports.find(r => r.id === 'internet')?.health === 'blocked';
  if (offline) return { lamp: 'trouble', title: 'Нет интернета', text: 'Не открываются даже обычные сайты. Проверьте подключение к сети.' };
  if (broken.length === 0) return { lamp: 'lit', title: 'Всё работает', text: 'YouTube и Discord открываются. Можно свернуть окно — Rafferty останется в трее.' };
  return { lamp: 'trouble', title: 'Работает не всё', text: `${broken.map(r => r.name).join(' и ')} пока не открывается. Нажмите «Что-то не работает?» — Rafferty подберёт другой способ.` };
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
              {['youtube', 'sites'].filter(g => tune.found[g] || tune.round!.groups.some(r => r.group === g)).map(g => {
                const found = tune.found[g];
                const current = tune.round!.groups.find(r => r.group === g);
                return (
                  <li key={g} className={found ? 'is-found' : undefined}>
                    <StatusMark tone={found ? 'ok' : 'busy'} />
                    <span className="tune-group">{GROUP_NAMES[g]}</span>
                    <span className="tune-what">{found ? `работает: «${techniqueName(techniques, found)}»` : current ? `пробую «${techniqueName(techniques, current.techniqueId)}»` : ''}</span>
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
          <ServiceTile key={service.id} name={service.name} icon={service.icon}
            report={s.lastReports?.find(r => r.id === service.id) ?? null}
            live={s.checking ? [...liveChecks.values()].filter(h => h.targetId === service.id) : null}
            checking={s.checking} />
        ))}
      </section>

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

function ServiceTile({ name, icon, report, live, checking }: { name: string; icon: IconName; report: TargetReport | null; live: HostCheck[] | null; checking: boolean }) {
  let tone: 'ok' | 'warn' | 'bad' | 'idle' | 'busy' = 'idle';
  let label = 'Не проверено';
  let detail = '';
  if (checking) {
    tone = 'busy';
    label = 'Проверяю';
    if (live && live.length > 0) detail = `${live.filter(h => h.ok).length} из ${live.length} открылось`;
  } else if (report) {
    const ok = report.hosts.filter(h => h.ok);
    const latency = ok.length ? Math.round(ok.reduce((sum, h) => sum + (h.latencyMs ?? 0), 0) / ok.length) : null;
    if (report.health === 'working') { tone = 'ok'; label = 'Открывается'; detail = latency ? `отклик ${latency} мс` : ''; }
    else if (report.health === 'partial') { tone = 'warn'; label = 'Частично'; detail = `${ok.length} из ${report.hosts.length} адресов`; }
    else if (report.health === 'blocked') { tone = 'bad'; label = 'Не открывается'; detail = report.hosts.find(h => h.problem)?.problem ?? ''; }
  }
  return (
    <div className={`service is-${tone}`}>
      <span className="service-icon"><Icon name={icon} size={18} /></span>
      <span className="service-name">{name}</span>
      <span className="service-state"><StatusMark tone={tone} /> {label}</span>
      <span className="service-detail" title={detail}>{detail}</span>
    </div>
  );
}
