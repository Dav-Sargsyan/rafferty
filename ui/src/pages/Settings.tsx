import { useEffect, useState } from 'react';
import { api } from '../bridge';
import { useStore } from '../store';
import type { About, ListInfo, Settings as SettingsType, UpdateInfo } from '../types';
import { Toggle } from '../components/Controls';
import { Icon } from '../components/Icon';

export function Settings() {
  const { snapshot, run } = useStore();
  const [about, setAbout] = useState<About | null>(null);
  useEffect(() => { void api.getAbout().then(setAbout); }, []);
  if (!snapshot) return null;
  const settings = snapshot.settings;
  const save = (patch: Partial<SettingsType>) => void run(() => api.saveSettings({ ...settings, ...patch }));

  return (
    <div className="page">
      <header className="page-head">
        <div>
          <h1>Настройки</h1>
          <p className="page-lede">Rafferty настраивает обход сам. Здесь — только то, как он ведёт себя на вашем компьютере.</p>
        </div>
      </header>

      <section className="panel">
        <h2>Запуск</h2>
        <Toggle label="Запускать вместе с Windows" hint="Rafferty будет тихо ждать в трее рядом с часами."
          checked={settings.startWithWindows} onChange={v => save({ startWithWindows: v })} />
        <Toggle label="Включать обход сразу после запуска" checked={settings.connectOnLaunch} onChange={v => save({ connectOnLaunch: v })} />
        <Toggle label="Открываться свёрнутым в трей" checked={settings.startMinimized} onChange={v => save({ startMinimized: v })} />
        <Toggle label="Крестик сворачивает в трей" hint="Чтобы выйти совсем, нажмите на значок в трее правой кнопкой."
          checked={settings.closeToTray} onChange={v => save({ closeToTray: v })} />
        <Toggle label="Показывать уведомления" hint="Когда окно скрыто: например, если Rafferty сам что-то починил."
          checked={settings.notifications} onChange={v => save({ notifications: v })} />
      </section>

      <section className="panel">
        <h2>Сам следит и чинит</h2>
        <Toggle label="Проверять работу каждые 10 минут" hint="Если YouTube, Discord или Twitch перестанут открываться, Rafferty сам подберёт новый альт. Проверка длится около секунды и компьютер не нагружает."
          checked={settings.watchdog} onChange={v => save({ watchdog: v })} />
        <Toggle label="Настраиваться в новой сети" hint="Дома, на работе и в кафе провайдеры режут по-разному. Rafferty запоминает каждую сеть."
          checked={settings.autoTuneOnNewNetwork} onChange={v => save({ autoTuneOnNewNetwork: v })} />
        <Toggle label="Перезапускаться после сбоя" checked={settings.restartOnCrash} onChange={v => save({ restartOnCrash: v })} />
      </section>

      <section className="panel">
        <h2>Игры</h2>
        <Toggle label="Режим для игр" hint="Помогает, если игры не подключаются к серверам. Не включайте без нужды: он обрабатывает больше трафика."
          checked={settings.gameFilter !== 'off'} onChange={v => save({ gameFilter: v ? 'all' : 'off' })} />
      </section>

      <SiteList id="my-sites" title="Мои сайты" hint="Сайты, которые тоже нужно открывать через Rafferty. YouTube, Discord, Twitch и Telegram добавлять не нужно. Новые видео в ленте TikTok скрывает для России сам TikTok: обход на это не влияет."
        placeholder="Добавить сайт, например rutracker.org" empty="Пока пусто. Добавьте сайт, который не открывается." />
      <SiteList id="my-exclude" title="Не трогать" hint="Сайты, которые Rafferty пропускает как есть. Сюда стоит добавить банк или игру с античитом, если они начали капризничать."
        placeholder="Добавить сайт, например online.sberbank.ru" empty="Пусто — Rafferty не трогает ваши сайты сверх встроенного списка." />

      <section className="panel">
        <h2>Обновления</h2>
        <Toggle label="Обновляться автоматически" hint="Rafferty сам скачает новую версию и проверит файл. Она включится при следующем запуске."
          checked={settings.autoUpdate} onChange={v => save({ autoUpdate: v })} />
        <div className="button-row">
          {snapshot.update.state === 'ready'
            ? <button type="button" className="button is-primary" disabled={snapshot.activity !== null} onClick={() => void run(() => api.installUpdate())}>Обновить до {snapshot.update.version}</button>
            : <button type="button" className="button" disabled={snapshot.update.state === 'checking' || snapshot.update.state === 'downloading'} onClick={() => void run(() => api.checkUpdate())}><Icon name="refresh" /> Проверить обновления</button>}
          <span className="panel-meta" aria-live="polite">{updateText(snapshot.update)}</span>
        </div>
      </section>

      <section className="panel">
        <h2>О программе</h2>
        <p className="about">Rafferty {about?.version ?? ''}. Работает только на вашем компьютере: без VPN и чужих серверов, трафик никуда не уходит.</p>
        <div className="button-row">
          <button type="button" className="button" onClick={() => void run(() => api.openDataFolder())}><Icon name="folder" /> Папка программы</button>
          <button type="button" className="button" onClick={() => void run(() => api.openLicenses())}><Icon name="file" /> Лицензии компонентов</button>
        </div>
      </section>
    </div>
  );
}

function updateText(u: UpdateInfo): string {
  switch (u.state) {
    case 'checking': return 'Проверяю…';
    case 'downloading': return `Скачиваю версию ${u.version}: ${u.percent} %`;
    case 'ready': return 'Скачана и проверена. Программа перезапустится.';
    default: return u.message ?? '';
  }
}

function SiteList({ id, title, hint, placeholder, empty }: { id: string; title: string; hint: string; placeholder: string; empty: string }) {
  const { run, notify } = useStore();
  const [list, setList] = useState<ListInfo | null>(null);
  const [value, setValue] = useState('');
  const refresh = async () => setList((await api.getLists()).find(l => l.id === id) ?? null);
  useEffect(() => { void refresh(); }, []);

  const entries = (list?.content ?? '').split('\n').map(l => l.trim()).filter(l => l && !l.startsWith('#') && !l.endsWith('.example.abc'));

  const add = async () => {
    const text = value.trim();
    if (!text) return;
    const added = await run(() => api.addToList(id, text));
    if (added === false) notify('info', 'Этот сайт уже в списке.');
    setValue('');
    await refresh();
  };

  return (
    <section className="panel">
      <h2>{title}</h2>
      <p className="panel-hint">{hint}</p>
      <form className="inline-form" onSubmit={e => { e.preventDefault(); void add(); }}>
        <input className="input" value={value} onChange={e => setValue(e.target.value)} placeholder={placeholder} aria-label={placeholder} spellCheck={false} autoComplete="off" />
        <button type="submit" className="button" disabled={!value.trim()}><Icon name="plus" /> Добавить</button>
      </form>
      {entries.length === 0 ? <p className="empty">{empty}</p> : (
        <ul className="chips">
          {entries.map(entry => (
            <li key={entry} className="chip">
              <span>{entry}</span>
              <button type="button" aria-label={`Убрать ${entry}`} onClick={async () => { await run(() => api.removeFromList(id, entry)); await refresh(); }}>
                <Icon name="close" size={12} />
              </button>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
