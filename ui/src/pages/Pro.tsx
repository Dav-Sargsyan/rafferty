import { useEffect, useMemo, useRef, useState } from 'react';
import { api } from '../bridge';
import { ago, useStore } from '../store';
import type { ListInfo, LogLevel, Recipe, SelfTestResult, Settings, TechniqueInfo } from '../types';
import { ActionButton, Segmented, Toggle } from '../components/Controls';
import { Icon } from '../components/Icon';

type Section = 'techniques' | 'engine' | 'lists' | 'log';

const SECTIONS: { id: Section; label: string }[] = [
  { id: 'techniques', label: 'Приёмы' },
  { id: 'engine', label: 'Движок' },
  { id: 'lists', label: 'Списки' },
  { id: 'log', label: 'Журнал' },
];

export function Pro() {
  const [section, setSection] = useState<Section>('techniques');
  return (
    <div className="page is-wide">
      <header className="page-head">
        <div>
          <h1>Для профи</h1>
          <p className="page-lede">Ручное управление. Если вы не уверены, что делаете, — всё это Rafferty настраивает сам.</p>
        </div>
      </header>
      <nav className="subtabs" aria-label="Разделы для профи">
        {SECTIONS.map(s => (
          <button key={s.id} type="button" className={s.id === section ? 'is-active' : undefined} aria-current={s.id === section ? 'page' : undefined}
            onClick={() => setSection(s.id)}>{s.label}</button>
        ))}
      </nav>
      {section === 'techniques' && <Techniques />}
      {section === 'engine' && <Engine />}
      {section === 'lists' && <Lists />}
      {section === 'log' && <Log />}
    </div>
  );
}

const SLOTS: { key: keyof Recipe; label: string; hint: string; source: 'tls' | 'quic' | 'voice' | 'gameUdp'; group?: string }[] = [
  { key: 'youtube', label: 'YouTube (TLS)', hint: 'Сайт, картинки и поиск YouTube', source: 'tls', group: 'youtube' },
  { key: 'video', label: 'Видео YouTube (TLS)', hint: 'Серверы googlevideo.com', source: 'tls', group: 'video' },
  { key: 'youtubeQuic', label: 'QUIC для YouTube (UDP 443)', hint: 'Альт 5 выключает QUIC: видео идёт обычным путём, который Rafferty проверяет', source: 'quic' },
  { key: 'sites', label: 'Сайты и Discord (TLS, HTTP)', hint: 'Discord, свои сайты и встроенный список', source: 'tls', group: 'sites' },
  { key: 'twitch', label: 'Twitch (TLS)', hint: 'Сайт и серверы стримов. С любым альтом QUIC для Twitch выключен', source: 'tls', group: 'twitch' },
  { key: 'quic', label: 'QUIC для остальных сайтов (UDP 443)', hint: 'Быстрый протокол Discord и других сайтов', source: 'quic' },
  { key: 'voice', label: 'Голос Discord (UDP)', hint: 'Голосовые каналы и звонки', source: 'voice', group: 'voice' },
  { key: 'gameUdp', label: 'Игры (UDP)', hint: 'Работает при включённом режиме для игр', source: 'gameUdp' },
];

function verdictText(t: TechniqueInfo, group?: string) {
  const v = group ? t.verdicts[group] : undefined;
  return v ? ` — ${v.passed}/${v.total}` : '';
}

function Techniques() {
  const { snapshot, techniques, run } = useStore();
  if (!snapshot || !techniques) return null;
  const manual = snapshot.manual;
  const recipe = snapshot.recipe;
  const setSlot = (key: keyof Recipe, id: string) => void run(() => api.setManualRecipe({ ...recipe, [key]: id }));
  const tested = techniques.tls.filter(t => Object.keys(t.verdicts).length > 0);

  return (
    <>
      <section className="panel">
        <Toggle label="Выбирать приёмы вручную" checked={manual}
          hint={manual ? 'Автоподбор и автопочинка не меняют ваш выбор.' : 'Сейчас приёмы выбирает Rafferty: подбор, сторож и «Что-то не работает?» меняют их сами.'}
          onChange={v => void run(() => api.setManualRecipe(v ? recipe : null))} />
        <div className="recipe">
          {SLOTS.map(slot => (
            <label key={slot.key} className="recipe-slot">
              <span className="recipe-label">{slot.label}<span className="recipe-hint">{slot.hint}</span></span>
              <select className="select" value={recipe[slot.key]} disabled={!manual} onChange={e => setSlot(slot.key, e.target.value)}>
                {techniques[slot.source].filter(t => !slot.group || t.groups.includes(slot.group)).map(t => (
                  <option key={t.id} value={t.id}>{t.name}{verdictText(t, slot.group)}</option>
                ))}
              </select>
            </label>
          ))}
        </div>
        <div className="button-row">
          <button type="button" className="button" disabled={snapshot.activity !== null || manual} onClick={() => void run(() => api.tune('full'))}>
            <Icon name="refresh" /> Полный перебор всех приёмов
          </button>
          <span className="panel-meta">{snapshot.tunedAt ? `Последний подбор ${ago(snapshot.tunedAt)}` : 'На этой сети подбора ещё не было'}</span>
        </div>
      </section>

      <section className="panel">
        <h2>Результаты на этой сети</h2>
        {tested.length === 0 ? <p className="empty">Здесь появятся результаты подбора: сколько адресов открылось с каждым приёмом.</p> : (
          <table className="data-table">
            <thead><tr><th>Приём</th><th>YouTube</th><th>Видео</th><th>Twitch</th><th>Сайты и Discord</th><th>Что делает</th></tr></thead>
            <tbody>
              {tested.map(t => (
                <tr key={t.id}>
                  <td className="nowrap">{t.name}</td>
                  {['youtube', 'video', 'twitch', 'sites'].map(g => {
                    const v = t.verdicts[g];
                    return <td key={g} className={`nowrap ${v ? (v.ratio === 1 ? 'is-ok' : v.ratio > 0 ? 'is-warn' : 'is-bad') : 'is-muted'}`}>{v ? `${v.passed}/${v.total}${v.mbps ? `, ${v.mbps.toFixed(0)} Мбит/с` : v.ratio > 0 ? `, ${Math.round(v.latencyMs)} мс` : ''}` : '—'}</td>;
                  })}
                  <td className="is-muted">{t.about}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>
    </>
  );
}

function Engine() {
  const { snapshot, run, notify } = useStore();
  const [selfTest, setSelfTest] = useState<SelfTestResult[] | null>(null);
  const [commandLine, setCommandLine] = useState('');
  const [ports, setPorts] = useState({ tcp: '', udp: '' });
  const settings = snapshot?.settings;
  useEffect(() => { void api.getCommandLine().then(setCommandLine); }, [snapshot?.settings, snapshot?.recipe]);
  useEffect(() => { if (settings) setPorts({ tcp: settings.gameTcpPorts, udp: settings.gameUdpPorts }); }, [settings?.gameTcpPorts, settings?.gameUdpPorts]);
  if (!snapshot || !settings) return null;
  const save = (patch: Partial<Settings>) => void run(() => api.saveSettings({ ...settings, ...patch }));

  return (
    <>
      <section className="panel">
        <h2>Параметры движка</h2>
        <div className="setting">
          <div className="setting-text"><span className="setting-label">Окно TCP для видео YouTube</span><span className="setting-hint">Сервер googlevideo.com отвечает маленькими порциями, поверх подобранного альта для видео. Помогает у немногих провайдеров и замедляет видео — включайте, только если без него видео не идёт.</span></div>
          <Segmented label="Окно TCP" value={settings.youtubeWs} onChange={v => save({ youtubeWs: v })}
            options={[{ value: 'off', label: 'Выкл' }, { value: 'on', label: 'Вкл' }]} />
        </div>
        <div className="setting">
          <div className="setting-text"><span className="setting-label">Оживлять зависшее видео</span><span className="setting-hint">Если YouTube или его видеосервер перестал отвечать, соединение сбрасывается и браузер сразу открывает новое. Серверу, который не ответил вовсе, достаётся другой альт.</span></div>
          <Segmented label="Оживлять зависшее видео" value={settings.reviveVideo ? 'on' : 'off'} onChange={v => save({ reviveVideo: v === 'on' })}
            options={[{ value: 'off', label: 'Выкл' }, { value: 'on', label: 'Вкл' }]} />
        </div>
        <div className="setting">
          <div className="setting-text"><span className="setting-label">Адреса без домена</span><span className="setting-hint">Обрабатывать соединения по IP: по встроенному списку подсетей или все подряд.</span></div>
          <Segmented label="Адреса" value={settings.ipSet} onChange={v => save({ ipSet: v })}
            options={[{ value: 'none', label: 'Только домены' }, { value: 'loaded', label: 'Список подсетей' }, { value: 'any', label: 'Все адреса' }]} />
        </div>
        <div className="setting">
          <div className="setting-text"><span className="setting-label">Фильтр игр</span><span className="setting-hint">Какой трафик игр обрабатывать и на каких портах.</span></div>
          <Segmented label="Фильтр игр" value={settings.gameFilter} onChange={v => save({ gameFilter: v })}
            options={[{ value: 'off', label: 'Выкл' }, { value: 'tcp', label: 'TCP' }, { value: 'udp', label: 'UDP' }, { value: 'all', label: 'TCP и UDP' }]} />
        </div>
        <div className="ports">
          <label>Порты TCP<input className="input is-mono" value={ports.tcp} onChange={e => setPorts(p => ({ ...p, tcp: e.target.value }))}
            onBlur={() => ports.tcp !== settings.gameTcpPorts && save({ gameTcpPorts: ports.tcp })} spellCheck={false} /></label>
          <label>Порты UDP<input className="input is-mono" value={ports.udp} onChange={e => setPorts(p => ({ ...p, udp: e.target.value }))}
            onBlur={() => ports.udp !== settings.gameUdpPorts && save({ gameUdpPorts: ports.udp })} spellCheck={false} /></label>
        </div>
      </section>

      <section className="panel">
        <div className="panel-head">
          <h2>Самопроверка</h2>
          <ActionButton className="button is-small" disabled={snapshot.activity !== null || !snapshot.isAdministrator} busyLabel="Проверяю"
            onClick={async () => setSelfTest((await run(() => api.selfTest())) ?? null)}>Запустить</ActionButton>
        </div>
        <p className="panel-hint">Запускает движок с каждым набором приёмов и убеждается, что он их принимает. Сайты при этом не проверяются — это можно делать в любой стране.</p>
        {selfTest && (
          <ul className="selftest">
            {selfTest.map((r, i) => (
              <li key={i} className={r.ok ? 'is-ok' : 'is-bad'}><Icon name={r.ok ? 'check' : 'cross'} size={14} /> <span>{r.label}</span>{r.error && <span className="selftest-error">{r.error}</span>}</li>
            ))}
          </ul>
        )}
      </section>

      <section className="panel">
        <div className="panel-head">
          <h2>Командная строка</h2>
          <button type="button" className="button is-small" onClick={() => { void navigator.clipboard.writeText(commandLine); notify('success', 'Скопировано.'); }}><Icon name="copy" /> Копировать</button>
        </div>
        <pre className="code">{commandLine}</pre>
      </section>
    </>
  );
}

function Lists() {
  const { run } = useStore();
  const [lists, setLists] = useState<ListInfo[]>([]);
  const [selected, setSelected] = useState('my-sites');
  const [draft, setDraft] = useState('');
  useEffect(() => { void api.getLists().then(setLists); }, []);
  const current = lists.find(l => l.id === selected);
  useEffect(() => { setDraft(current?.content ?? ''); }, [current?.id, current?.content]);

  return (
    <section className="panel lists">
      <ul className="list-picker">
        {lists.map(l => (
          <li key={l.id}>
            <button type="button" className={l.id === selected ? 'is-active' : undefined} onClick={() => setSelected(l.id)}>
              <span>{l.title}</span><span className="list-count">{l.entries}</span>
            </button>
          </li>
        ))}
      </ul>
      {current && (
        <div className="list-editor">
          <p className="panel-hint">{current.description}</p>
          {current.editable ? (
            <>
              <textarea className="textarea is-mono" value={draft} onChange={e => setDraft(e.target.value)} spellCheck={false}
                aria-label={current.title} placeholder={current.id === 'my-ip-exclude' ? '192.168.0.0/16' : 'example.com'} />
              <div className="button-row">
                <ActionButton className="button is-primary" disabled={draft === (current.content ?? '')} busyLabel="Сохраняю" onClick={async () => {
                  const saved = await run(() => api.saveList(current.id, draft), 'Список сохранён.');
                  if (saved) setLists(ls => ls.map(l => (l.id === saved.id ? saved : l)));
                }}>Сохранить</ActionButton>
                <span className="panel-meta">По одному адресу в строке. Строки с # — комментарии.</span>
              </div>
            </>
          ) : (
            <p className="empty">Встроенный список: {current.entries} записей. Он обновляется вместе с программой. Чтобы добавить своё, используйте «Мои сайты» или «Не трогать».</p>
          )}
        </div>
      )}
    </section>
  );
}

const LEVELS: { value: LogLevel | 'all'; label: string }[] = [
  { value: 'all', label: 'Всё' }, { value: 'error', label: 'Ошибки' }, { value: 'warning', label: 'Предупреждения' }, { value: 'engine', label: 'Движок' },
];

function Log() {
  const { log } = useStore();
  const [level, setLevel] = useState<LogLevel | 'all'>('all');
  const box = useRef<HTMLDivElement>(null);
  const lines = useMemo(() => (level === 'all' ? log : log.filter(l => l.level === level)).slice(-800), [log, level]);
  useEffect(() => {
    const el = box.current;
    if (el && el.scrollHeight - el.scrollTop - el.clientHeight < 80) el.scrollTop = el.scrollHeight;
  }, [lines]);
  return (
    <section className="panel">
      <div className="panel-head">
        <Segmented<LogLevel | 'all'> label="Фильтр журнала" value={level} onChange={setLevel} options={LEVELS} />
        <button type="button" className="button is-small" onClick={() => void api.openDataFolder()}><Icon name="folder" /> Файлы журнала</button>
      </div>
      <div className="log" ref={box} role="log">
        {lines.length === 0 ? <p className="empty">Пусто.</p> : lines.map((l, i) => (
          <div key={i} className={`log-line is-${l.level}`}>
            <time>{new Date(l.time).toLocaleTimeString('ru-RU')}</time><span>{l.text}</span>
          </div>
        ))}
      </div>
    </section>
  );
}
