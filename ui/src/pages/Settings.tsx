import { useEffect, useState } from 'react';
import { api } from '../bridge';
import { useStore } from '../store';
import type { About, ListInfo, Settings as SettingsType, UpdateInfo } from '../types';
import { Segmented, Toggle } from '../components/Controls';
import { t } from '../lang';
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
          <h1>{t('Настройки', 'Settings')}</h1>
          <p className="page-lede">{t('Rafferty настраивает обход сам. Здесь — только то, как он ведёт себя на вашем компьютере.', 'Rafferty sets up the bypass by itself. These settings are only about how it behaves on your computer.')}</p>
        </div>
      </header>

      <section className="panel">
        <div className="setting">
          {/* Both names are always written in their own language, so anyone can find the way back. */}
          <div className="setting-text"><span className="setting-label">Язык / Language</span></div>
          <Segmented label="Язык / Language" value={settings.language} onChange={v => save({ language: v })}
            options={[{ value: 'ru', label: 'Русский' }, { value: 'en', label: 'English' }]} />
        </div>
      </section>

      <section className="panel">
        <h2>{t('Запуск', 'Startup')}</h2>
        <Toggle label={t('Запускать вместе с Windows', 'Start with Windows')} hint={t('Rafferty будет тихо ждать в трее рядом с часами.', 'Rafferty will wait quietly in the tray next to the clock.')}
          checked={settings.startWithWindows} onChange={v => save({ startWithWindows: v })} />
        <Toggle label={t('Включать обход сразу после запуска', 'Turn the bypass on at launch')} checked={settings.connectOnLaunch} onChange={v => save({ connectOnLaunch: v })} />
        <Toggle label={t('Открываться свёрнутым в трей', 'Start minimized to the tray')} checked={settings.startMinimized} onChange={v => save({ startMinimized: v })} />
        <Toggle label={t('Крестик сворачивает в трей', 'Close button hides to the tray')} hint={t('Чтобы выйти совсем, нажмите на значок в трее правой кнопкой.', 'To quit completely, right-click the tray icon.')}
          checked={settings.closeToTray} onChange={v => save({ closeToTray: v })} />
        <Toggle label={t('Показывать уведомления', 'Show notifications')} hint={t('Когда окно скрыто: например, если Rafferty сам что-то починил.', 'While the window is hidden: for example, when Rafferty has fixed something by itself.')}
          checked={settings.notifications} onChange={v => save({ notifications: v })} />
      </section>

      <section className="panel">
        <h2>{t('Сам следит и чинит', 'Watches and repairs itself')}</h2>
        <Toggle label={t('Проверять работу каждые 10 минут', 'Check every 10 minutes')} hint={t('Если YouTube, Discord или Twitch перестанут открываться, Rafferty сам подберёт новый альт. Проверка длится около секунды и компьютер не нагружает.', 'If YouTube, Discord or Twitch stops opening, Rafferty finds a new alt by itself. A check takes about a second and doesn’t slow the computer down.')}
          checked={settings.watchdog} onChange={v => save({ watchdog: v })} />
        <Toggle label={t('Настраиваться в новой сети', 'Tune itself on new networks')} hint={t('Дома, на работе и в кафе провайдеры режут по-разному. Rafferty запоминает каждую сеть.', 'Providers block differently at home, at work and in a café. Rafferty remembers every network.')}
          checked={settings.autoTuneOnNewNetwork} onChange={v => save({ autoTuneOnNewNetwork: v })} />
        <Toggle label={t('Перезапускаться после сбоя', 'Restart after a crash')} checked={settings.restartOnCrash} onChange={v => save({ restartOnCrash: v })} />
      </section>

      <section className="panel">
        <h2>{t('Игры', 'Games')}</h2>
        <Toggle label={t('Режим для игр', 'Game mode')} hint={t('Помогает, если игры не подключаются к серверам. Не включайте без нужды: он обрабатывает больше трафика.', 'Helps when games can’t reach their servers. Leave it off unless you need it: it handles more traffic.')}
          checked={settings.gameFilter !== 'off'} onChange={v => save({ gameFilter: v ? 'all' : 'off' })} />
      </section>

      <SiteList id="my-sites" title={t('Мои сайты', 'My sites')} hint={t('Сайты, которые тоже нужно открывать через Rafferty. YouTube, Discord, Twitch и Telegram добавлять не нужно. Новые видео в ленте TikTok скрывает для России сам TikTok: обход на это не влияет.', 'Other sites to open through Rafferty. There’s no need to add YouTube, Discord, Twitch or Telegram. In Russia, TikTok itself hides new videos from the feed, and a bypass can’t change that.')}
        placeholder={t('Добавить сайт, например rutracker.org', 'Add a site, for example rutracker.org')} empty={t('Пока пусто. Добавьте сайт, который не открывается.', 'Nothing here yet. Add a site that won’t open.')} />
      <SiteList id="my-exclude" title={t('Не трогать', 'Leave alone')} hint={t('Сайты, которые Rafferty пропускает как есть. Сюда стоит добавить банк или игру с античитом, если они начали капризничать.', 'Sites Rafferty lets through untouched. Add your bank or a game with anti-cheat here if they start acting up.')}
        placeholder={t('Добавить сайт, например online.sberbank.ru', 'Add a site, for example mybank.com')} empty={t('Пусто — Rafferty не трогает ваши сайты сверх встроенного списка.', 'Empty: only the built-in exceptions apply.')} />

      <section className="panel">
        <h2>{t('Обновления', 'Updates')}</h2>
        <Toggle label={t('Обновляться автоматически', 'Update automatically')} hint={t('Rafferty сам скачает новую версию и проверит файл. Она включится при следующем запуске.', 'Rafferty downloads the new version and verifies the file. It takes over at the next start.')}
          checked={settings.autoUpdate} onChange={v => save({ autoUpdate: v })} />
        <div className="button-row">
          {snapshot.update.state === 'ready'
            ? <button type="button" className="button is-primary" disabled={snapshot.activity !== null} onClick={() => void run(() => api.installUpdate())}>{t('Обновить до', 'Update to')} {snapshot.update.version}</button>
            : <button type="button" className="button" disabled={snapshot.update.state === 'checking' || snapshot.update.state === 'downloading'} onClick={() => void run(() => api.checkUpdate())}><Icon name="refresh" /> {t('Проверить обновления', 'Check for updates')}</button>}
          <span className="panel-meta" aria-live="polite">{updateText(snapshot.update)}</span>
        </div>
      </section>

      <section className="panel">
        <h2>{t('О программе', 'About')}</h2>
        <p className="about">Rafferty {about?.version ?? ''}. {t('Работает только на вашем компьютере: без VPN и чужих серверов, трафик никуда не уходит.', 'Runs only on your computer: no VPN, no third-party servers, and your traffic isn’t sent anywhere else.')}</p>
        <div className="button-row">
          <button type="button" className="button" onClick={() => void run(() => api.openDataFolder())}><Icon name="folder" /> {t('Папка программы', 'Program folder')}</button>
          <button type="button" className="button" onClick={() => void run(() => api.openLicenses())}><Icon name="file" /> {t('Лицензии компонентов', 'Component licenses')}</button>
        </div>
      </section>
    </div>
  );
}

function updateText(u: UpdateInfo): string {
  switch (u.state) {
    case 'checking': return t('Проверяю…', 'Checking…');
    case 'downloading': return t(`Скачиваю версию ${u.version}: ${u.percent} %`, `Downloading version ${u.version}: ${u.percent}%`);
    case 'ready': return t('Скачана и проверена. Программа перезапустится.', 'Downloaded and verified. The program will restart.');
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
    if (added === false) notify('info', t('Этот сайт уже в списке.', 'This site is already on the list.'));
    setValue('');
    await refresh();
  };

  return (
    <section className="panel">
      <h2>{title}</h2>
      <p className="panel-hint">{hint}</p>
      <form className="inline-form" onSubmit={e => { e.preventDefault(); void add(); }}>
        <input className="input" value={value} onChange={e => setValue(e.target.value)} placeholder={placeholder} aria-label={placeholder} spellCheck={false} autoComplete="off" />
        <button type="submit" className="button" disabled={!value.trim()}><Icon name="plus" /> {t('Добавить', 'Add')}</button>
      </form>
      {entries.length === 0 ? <p className="empty">{empty}</p> : (
        <ul className="chips">
          {entries.map(entry => (
            <li key={entry} className="chip">
              <span>{entry}</span>
              <button type="button" aria-label={t(`Убрать ${entry}`, `Remove ${entry}`)} onClick={async () => { await run(() => api.removeFromList(id, entry)); await refresh(); }}>
                <Icon name="close" size={12} />
              </button>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
