import { useEffect, useMemo, useRef, useState } from 'react';
import { api } from '../bridge';
import { count, lang, t } from '../lang';
import { ago, useStore } from '../store';
import type { ListInfo, LogLevel, Recipe, SelfTestResult, Settings, TechniqueInfo } from '../types';
import { ActionButton, Segmented, Toggle } from '../components/Controls';
import { Icon } from '../components/Icon';

type Section = 'techniques' | 'engine' | 'lists' | 'log';

const sections = (): { id: Section; label: string }[] => [
  { id: 'techniques', label: t('Приёмы', 'Methods') },
  { id: 'engine', label: t('Движок', 'Engine') },
  { id: 'lists', label: t('Списки', 'Lists') },
  { id: 'log', label: t('Журнал', 'Log') },
];

export function Pro() {
  const [section, setSection] = useState<Section>('techniques');
  return (
    <div className="page is-wide">
      <header className="page-head">
        <div>
          <h1>{t('Для профи', 'Advanced')}</h1>
          <p className="page-lede">{t('Ручное управление. Если вы не уверены, что делаете, — всё это Rafferty настраивает сам.', 'Manual control. If you’re not sure what something does, leave it: Rafferty sets all of this up by itself.')}</p>
        </div>
      </header>
      <nav className="subtabs" aria-label={t('Разделы для профи', 'Advanced sections')}>
        {sections().map(s => (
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

const slots = (): { key: keyof Recipe; label: string; hint: string; source: 'tls' | 'quic' | 'voice' | 'gameUdp'; group?: string }[] => [
  { key: 'youtube', label: 'YouTube (TLS)', hint: t('Сайт, картинки и поиск YouTube', 'The YouTube site, images and search'), source: 'tls', group: 'youtube' },
  { key: 'video', label: t('Видео YouTube (TLS)', 'YouTube video (TLS)'), hint: t('Серверы googlevideo.com', 'The googlevideo.com servers'), source: 'tls', group: 'video' },
  { key: 'youtubeQuic', label: t('QUIC для YouTube (UDP 443)', 'QUIC for YouTube (UDP 443)'), hint: t('Альт 5 выключает QUIC: видео идёт обычным путём, который Rafferty проверяет', 'Alt 5 turns QUIC off: video takes the ordinary route, which Rafferty can test'), source: 'quic' },
  { key: 'sites', label: t('Сайты и Discord (TLS, HTTP)', 'Sites and Discord (TLS, HTTP)'), hint: t('Discord, свои сайты и встроенный список', 'Discord, your own sites and the built-in list'), source: 'tls', group: 'sites' },
  { key: 'twitch', label: 'Twitch (TLS)', hint: t('Сайт и серверы стримов. С любым альтом QUIC для Twitch выключен', 'The site and stream servers. With any alt, QUIC is off for Twitch'), source: 'tls', group: 'twitch' },
  { key: 'quic', label: t('QUIC для остальных сайтов (UDP 443)', 'QUIC for other sites (UDP 443)'), hint: t('Быстрый протокол Discord и других сайтов', 'The fast protocol used by Discord and other sites'), source: 'quic' },
  { key: 'voice', label: t('Голос Discord (UDP)', 'Discord voice (UDP)'), hint: t('Голосовые каналы и звонки', 'Voice channels and calls'), source: 'voice', group: 'voice' },
  { key: 'gameUdp', label: t('Игры (UDP)', 'Games (UDP)'), hint: t('Работает при включённом режиме для игр', 'Works when game mode is on'), source: 'gameUdp' },
];

function verdictText(technique: TechniqueInfo, group?: string) {
  const v = group ? technique.verdicts[group] : undefined;
  return v ? ` — ${v.passed}/${v.total}` : '';
}

function Techniques() {
  const { snapshot, techniques, run } = useStore();
  if (!snapshot || !techniques) return null;
  const manual = snapshot.manual;
  const recipe = snapshot.recipe;
  const setSlot = (key: keyof Recipe, id: string) => void run(() => api.setManualRecipe({ ...recipe, [key]: id }));
  const tested = techniques.tls.filter(x => Object.keys(x.verdicts).length > 0);

  return (
    <>
      <section className="panel">
        <Toggle label={t('Выбирать приёмы вручную', 'Choose methods by hand')} checked={manual}
          hint={manual ? t('Автоподбор и автопочинка не меняют ваш выбор.', 'Automatic tuning and repair won’t change your choice.') : t('Сейчас приёмы выбирает Rafferty: подбор, сторож и «Что-то не работает?» меняют их сами.', 'Rafferty is choosing now: tuning, the watchdog and “Something not working?” change them on their own.')}
          onChange={v => void run(() => api.setManualRecipe(v ? recipe : null))} />
        <div className="recipe">
          {slots().map(slot => (
            <label key={slot.key} className="recipe-slot">
              <span className="recipe-label">{slot.label}<span className="recipe-hint">{slot.hint}</span></span>
              <select className="select" value={recipe[slot.key]} disabled={!manual} onChange={e => setSlot(slot.key, e.target.value)}>
                {techniques[slot.source].filter(x => !slot.group || x.groups.includes(slot.group)).map(x => (
                  <option key={x.id} value={x.id}>{x.name}{verdictText(x, slot.group)}</option>
                ))}
              </select>
            </label>
          ))}
        </div>
        <div className="button-row">
          <button type="button" className="button" disabled={snapshot.activity !== null || manual} onClick={() => void run(() => api.tune('full'))}>
            <Icon name="refresh" /> {t('Полный перебор всех приёмов', 'Try every method')}
          </button>
          <span className="panel-meta">{snapshot.tunedAt ? t(`Последний подбор ${ago(snapshot.tunedAt)}`, `Last tuned ${ago(snapshot.tunedAt)}`) : t('На этой сети подбора ещё не было', 'Not tuned on this network yet')}</span>
        </div>
      </section>

      <section className="panel">
        <h2>{t('Результаты на этой сети', 'Results on this network')}</h2>
        {tested.length === 0 ? <p className="empty">{t('Здесь появятся результаты подбора: сколько адресов открылось с каждым приёмом.', 'Tuning results will appear here: how many addresses opened with each method.')}</p> : (
          <table className="data-table">
            <thead><tr><th>{t('Приём', 'Method')}</th><th>YouTube</th><th>{t('Видео', 'Video')}</th><th>Twitch</th><th>{t('Сайты и Discord', 'Sites and Discord')}</th><th>{t('Что делает', 'What it does')}</th></tr></thead>
            <tbody>
              {tested.map(x => (
                <tr key={x.id}>
                  <td className="nowrap">{x.name}</td>
                  {['youtube', 'video', 'twitch', 'sites'].map(g => {
                    const v = x.verdicts[g];
                    return <td key={g} className={`nowrap ${v ? (v.ratio === 1 ? 'is-ok' : v.ratio > 0 ? 'is-warn' : 'is-bad') : 'is-muted'}`}>{v ? `${v.passed}/${v.total}${v.mbps ? `, ${v.mbps.toFixed(0)} ${t('Мбит/с', 'Mbps')}` : v.ratio > 0 ? `, ${Math.round(v.latencyMs)} ${t('мс', 'ms')}` : ''}` : '—'}</td>;
                  })}
                  <td className="is-muted">{x.about}</td>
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
        <h2>{t('Параметры движка', 'Engine options')}</h2>
        <div className="setting">
          <div className="setting-text"><span className="setting-label">{t('Окно TCP для видео YouTube', 'TCP window for YouTube video')}</span><span className="setting-hint">{t('Сервер googlevideo.com отвечает маленькими порциями, поверх подобранного альта для видео. Помогает у немногих провайдеров и замедляет видео — включайте, только если без него видео не идёт.', 'Makes googlevideo.com reply in small portions, on top of the chosen video alt. It helps with a few providers and slows video down, so turn it on only if video won’t play without it.')}</span></div>
          <Segmented label={t('Окно TCP', 'TCP window')} value={settings.youtubeWs} onChange={v => save({ youtubeWs: v })}
            options={[{ value: 'off', label: t('Выкл', 'Off') }, { value: 'on', label: t('Вкл', 'On') }]} />
        </div>
        <div className="setting">
          <div className="setting-text"><span className="setting-label">{t('Оживлять зависшее видео', 'Revive frozen video')}</span><span className="setting-hint">{t('Если YouTube или его видеосервер перестал отвечать, соединение сбрасывается и браузер сразу открывает новое. Серверу, который не ответил вовсе, достаётся другой альт.', 'When YouTube or its video server stops replying, the connection is reset and the browser opens a new one right away. A server that never replied gets a different alt.')}</span></div>
          <Segmented label={t('Оживлять зависшее видео', 'Revive frozen video')} value={settings.reviveVideo ? 'on' : 'off'} onChange={v => save({ reviveVideo: v === 'on' })}
            options={[{ value: 'off', label: t('Выкл', 'Off') }, { value: 'on', label: t('Вкл', 'On') }]} />
        </div>
        <div className="setting">
          <div className="setting-text"><span className="setting-label">{t('Адреса без домена', 'Addresses without a domain')}</span><span className="setting-hint">{t('Обрабатывать соединения по IP: по встроенному списку подсетей или все подряд.', 'Handle connections by IP: those in the built-in subnet list, or all of them.')}</span></div>
          <Segmented label={t('Адреса', 'Addresses')} value={settings.ipSet} onChange={v => save({ ipSet: v })}
            options={[{ value: 'none', label: t('Только домены', 'Domains only') }, { value: 'loaded', label: t('Список подсетей', 'Subnet list') }, { value: 'any', label: t('Все адреса', 'All addresses') }]} />
        </div>
        <div className="setting">
          <div className="setting-text"><span className="setting-label">{t('Фильтр игр', 'Game filter')}</span><span className="setting-hint">{t('Какой трафик игр обрабатывать и на каких портах.', 'Which game traffic to handle, and on which ports.')}</span></div>
          <Segmented label={t('Фильтр игр', 'Game filter')} value={settings.gameFilter} onChange={v => save({ gameFilter: v })}
            options={[{ value: 'off', label: t('Выкл', 'Off') }, { value: 'tcp', label: 'TCP' }, { value: 'udp', label: 'UDP' }, { value: 'all', label: t('TCP и UDP', 'TCP and UDP') }]} />
        </div>
        <div className="ports">
          <label>{t('Порты TCP', 'TCP ports')}<input className="input is-mono" value={ports.tcp} onChange={e => setPorts(p => ({ ...p, tcp: e.target.value }))}
            onBlur={() => ports.tcp !== settings.gameTcpPorts && save({ gameTcpPorts: ports.tcp })} spellCheck={false} /></label>
          <label>{t('Порты UDP', 'UDP ports')}<input className="input is-mono" value={ports.udp} onChange={e => setPorts(p => ({ ...p, udp: e.target.value }))}
            onBlur={() => ports.udp !== settings.gameUdpPorts && save({ gameUdpPorts: ports.udp })} spellCheck={false} /></label>
        </div>
      </section>

      <section className="panel">
        <div className="panel-head">
          <h2>{t('Самопроверка', 'Self-test')}</h2>
          <ActionButton className="button is-small" disabled={snapshot.activity !== null || !snapshot.isAdministrator} busyLabel={t('Проверяю', 'Checking')}
            onClick={async () => setSelfTest((await run(() => api.selfTest())) ?? null)}>{t('Запустить', 'Run')}</ActionButton>
        </div>
        <p className="panel-hint">{t('Запускает движок с каждым набором приёмов и убеждается, что он их принимает. Сайты при этом не проверяются — это можно делать в любой стране.', 'Starts the engine with every set of methods to make sure it accepts them. No sites are checked, so this works in any country.')}</p>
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
          <h2>{t('Командная строка', 'Command line')}</h2>
          <button type="button" className="button is-small" onClick={() => { void navigator.clipboard.writeText(commandLine); notify('success', t('Скопировано.', 'Copied.')); }}><Icon name="copy" /> {t('Копировать', 'Copy')}</button>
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
                <ActionButton className="button is-primary" disabled={draft === (current.content ?? '')} busyLabel={t('Сохраняю', 'Saving')} onClick={async () => {
                  const saved = await run(() => api.saveList(current.id, draft), t('Список сохранён.', 'List saved.'));
                  if (saved) setLists(ls => ls.map(l => (l.id === saved.id ? saved : l)));
                }}>{t('Сохранить', 'Save')}</ActionButton>
                <span className="panel-meta">{t('По одному адресу в строке. Строки с # — комментарии.', 'One address per line. Lines starting with # are comments.')}</span>
              </div>
            </>
          ) : (
            <p className="empty">{t(`Встроенный список: ${current.entries} записей. Он обновляется вместе с программой. Чтобы добавить своё, используйте «Мои сайты» или «Не трогать».`, `Built-in list: ${count(current.entries, 'entry', 'entries')}. It is updated together with the program. To add your own, use “My sites” or “Leave alone”.`)}</p>
          )}
        </div>
      )}
    </section>
  );
}

const levels = (): { value: LogLevel | 'all'; label: string }[] => [
  { value: 'all', label: t('Всё', 'All') }, { value: 'error', label: t('Ошибки', 'Errors') }, { value: 'warning', label: t('Предупреждения', 'Warnings') }, { value: 'engine', label: t('Движок', 'Engine') },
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
        <Segmented<LogLevel | 'all'> label={t('Фильтр журнала', 'Log filter')} value={level} onChange={setLevel} options={levels()} />
        <button type="button" className="button is-small" onClick={() => void api.openDataFolder()}><Icon name="folder" /> {t('Файлы журнала', 'Log files')}</button>
      </div>
      <div className="log" ref={box} role="log">
        {lines.length === 0 ? <p className="empty">{t('Пусто.', 'Empty.')}</p> : lines.map((l, i) => (
          <div key={i} className={`log-line is-${l.level}`}>
            <time>{new Date(l.time).toLocaleTimeString(lang() === 'en' ? 'en-GB' : 'ru-RU')}</time><span>{l.text}</span>
          </div>
        ))}
      </div>
    </section>
  );
}
