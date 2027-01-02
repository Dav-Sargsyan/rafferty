import type {
  Api, Events, HostCheck, Issue, ListInfo, LogLine, Recipe, Settings, Snapshot, SystemCheck, TargetReport,
  TechniqueCatalog, TechniqueInfo, TuneRound,
} from './types';
import { lang, t } from './lang';

type Listener<K extends keyof Events> = (data: Events[K]) => void;
const listeners: { [K in keyof Events]?: Set<Listener<K>> } = {};

export function on<K extends keyof Events>(name: K, listener: Listener<K>): () => void {
  const set = (listeners[name] ??= new Set() as never) as Set<Listener<K>>;
  set.add(listener);
  return () => set.delete(listener);
}

function emit<K extends keyof Events>(name: K, data: Events[K]) {
  (listeners[name] as Set<Listener<K>> | undefined)?.forEach(l => l(data));
}

interface WebView {
  postMessage(message: unknown): void;
  addEventListener(type: 'message', handler: (e: { data: unknown }) => void): void;
}

const webview: WebView | undefined = (window as unknown as { chrome?: { webview?: WebView } }).chrome?.webview;
export const isDesktop = webview !== undefined;

/** How each call's arguments become the host's named parameters. */
const PARAMS: Partial<Record<keyof Api, (...args: never[]) => unknown>> = {
  tune: (mode: string) => ({ mode }),
  runChecks: (customHosts?: string[]) => ({ customHosts: customHosts ?? [] }),
  fixSystemCheck: (id: string) => ({ id }),
  saveSettings: (settings: Settings) => settings,
  setManualRecipe: (recipe: Recipe | null) => ({ recipe }),
  saveList: (id: string, content: string) => ({ id, content }),
  addToList: (id: string, value: string) => ({ id, value }),
  removeFromList: (id: string, value: string) => ({ id, value }),
  repair: (issue: Issue, value?: string) => ({ issue, value: value ?? null }),
  stepTechnique: (group: string, delta: number) => ({ group, delta }),
  startResize: (edge: string) => ({ edge }),
};

function createDesktopApi(view: WebView): Api {
  let next = 1;
  const pending = new Map<number, { resolve: (v: unknown) => void; reject: (e: Error) => void }>();
  view.addEventListener('message', e => {
    const msg = e.data as { type: string; id?: number; ok?: boolean; result?: unknown; error?: string; name?: keyof Events; data?: unknown };
    if (msg.type === 'result' && msg.id !== undefined) {
      const p = pending.get(msg.id);
      pending.delete(msg.id);
      if (!p) return;
      if (msg.ok) p.resolve(msg.result);
      else p.reject(new Error(msg.error ?? t('Неизвестная ошибка', 'Unknown error')));
    } else if (msg.type === 'event' && msg.name) {
      emit(msg.name, msg.data as never);
    }
  });
  return new Proxy({} as Api, {
    get: (_t, method: string) => (...args: unknown[]) =>
      new Promise((resolve, reject) => {
        const id = next++;
        pending.set(id, { resolve, reject });
        const params = (PARAMS[method as keyof Api] as ((...a: unknown[]) => unknown) | undefined)?.(...args) ?? null;
        view.postMessage({ type: 'call', id, method, params });
      }),
  });
}

/* ------------------------------------------------------------------ */
/* Browser preview: a believable simulated core for designing the UI.  */
/* ------------------------------------------------------------------ */

const sleep = (ms: number) => new Promise(r => setTimeout(r, ms));

const targets = (): [string, string, string[]][] => [
  ['youtube', 'YouTube', ['www.youtube.com', 'i.ytimg.com', 'yt3.ggpht.com']],
  ['video', t('Видео YouTube', 'YouTube video'), ['redirector.googlevideo.com', 'rr1---sn-n8v7kn7r.googlevideo.com']],
  ['discord', 'Discord', ['discord.com', 'gateway.discord.gg', 'cdn.discordapp.com', 'updates.discord.com']],
  ['voice', t('Голос Discord', 'Discord voice'), ['finland', 'warsaw', 'bucharest'].map(r => t(`Сервер ${r}`, `Server ${r}`))],
  ['twitch', 'Twitch', ['www.twitch.tv', 'usher.ttvnw.net', 'euc11.playlist.ttvnw.net', 'gql.twitch.tv']],
  ['telegram', 'Telegram', [1, 2, 3, 4, 5].map(n => t(`Дата-центр ${n}`, `Data center ${n}`))],
  ['internet', t('Интернет', 'Internet'), ['ya.ru', 'www.google.com']],
];

/** Recipe slot of each tuning group. */
const SLOT: Record<string, 'youtube' | 'video' | 'sites' | 'voice' | 'twitch'> = { youtube: 'youtube', video: 'video', sites: 'sites', voice: 'voice', twitch: 'twitch' };
const GROUP_OF_TARGET: Record<string, string> = { youtube: 'youtube', video: 'video', discord: 'sites', voice: 'voice', twitch: 'twitch' };

function createMockApi(): Api {
  const params = new URLSearchParams(location.search);
  let catalog: TechniqueCatalog = { tls: [], quic: [], voice: [], gameUdp: [] };
  const english = new Map<string, { name: string; about: string }>();
  const ready = import('../../strategies/techniques.json').then(m => {
    const lib = m.default as unknown as Record<keyof TechniqueCatalog, { id: string; name: string; nameEn?: string; about?: string; aboutEn?: string; groups?: string[] }[]>;
    const info = (x: { id: string; name: string; nameEn?: string; about?: string; aboutEn?: string; groups?: string[] }, tls: boolean): TechniqueInfo =>
      ({ id: x.id, name: x.name, about: x.about ?? '', groups: tls ? (x.groups ?? ['youtube', 'video', 'sites', 'twitch']) : [], verdicts: {} });
    catalog = { tls: lib.tls.map(t => info(t, true)), quic: lib.quic.map(t => info(t, false)), voice: lib.voice.map(t => ({ ...info(t, false), groups: ['voice'] })), gameUdp: lib.gameUdp.map(x => info(x, false)) };
    for (const x of [...lib.tls, ...lib.quic, ...lib.voice, ...lib.gameUdp]) english.set(x.id, { name: x.nameEn ?? x.name.replace('Альт', 'Alt'), about: x.aboutEn ?? '' });
  });
  const works: Record<string, Set<string>> = { youtube: new Set(['host-mask', 'decoy-google']), video: new Set(['twin-reverse', 'twin-noack']), sites: new Set(['decoy-split', 'md5-disorder']), voice: new Set(['voice-wide']), twitch: new Set(params.get('twitch') ? ['twitch-twin-reverse'] : ['as-is']) };
  const list = (g: string) => (g === 'voice' ? catalog.voice : catalog.tls.filter(t => t.groups.includes(g)));
  const rank = (g: string, id: string) => (g === 'twitch' ? (id === 'as-is' ? 2 : Number(id.startsWith('twitch'))) : g === 'video' ? Number(id.startsWith('twin')) : 0);
  const log: LogLine[] = [];
  let cancel = false;
  const settings: Settings = {
    language: lang(), manualRecipe: null, connectOnLaunch: true, startWithWindows: false, startMinimized: false, closeToTray: true,
    notifications: true, autoTuneOnNewNetwork: true, restartOnCrash: true, autoUpdate: true, watchdog: true, gameFilter: 'off',
    gameTcpPorts: '1024-65535', gameUdpPorts: '1024-65535', ipSet: 'none', youtubeWs: 'off', reviveVideo: true, suggestedSites: 1,
    telegram: false, telegramPort: 14430, telegramSecret: '',
  };
  const recipe: Recipe = { youtube: 'overlap', sites: 'overlap', quic: 'quic-decoy', voice: 'voice-standard', gameUdp: 'game-standard', video: 'twin', youtubeQuic: 'quic-off', twitch: 'as-is' };
  const snap: Snapshot = {
    engine: { state: 'off', recipe: null, processId: null, since: null, error: null, commandLine: null },
    settings, networkId: '3fa1c09e7d21', recipe, manual: false, activity: null, tuning: false, checking: false, checkingTargets: [],
    isAdministrator: params.get('admin') !== '0', lastReports: null, lastCheckedAt: null, tunedAt: null,
    update: params.get('update') ? { state: 'ready', version: '2.0.9', percent: 100, message: null } : { state: 'idle', version: null, percent: 0, message: null },
    telegram: { listening: false, clients: 0, problem: null },
  };
  const lists = (): ListInfo[] => listTexts().map(l => ({ ...l, ...listState[l.id] }));
  const listState: Record<string, { content: string | null; entries: number }> = {};
  const listTexts = (): ListInfo[] => [
    { id: 'my-sites', title: t('Мои сайты', 'My sites'), description: t('Сайты, которые нужно открывать через Rafferty. Поддомены подхватываются сами.', 'Sites to open through Rafferty. Subdomains are included automatically.'), editable: true, entries: 3, content: 'instagram.com\ntiktok.com\nrutracker.org' },
    { id: 'my-exclude', title: t('Не трогать', 'Leave alone'), description: t('Сайты, которые Rafferty пропускает как есть: банки, госуслуги, игры с античитом.', 'Sites Rafferty lets through untouched: banks, government services, games with anti-cheat.'), editable: true, entries: 1, content: 'sberbank.ru' },
    { id: 'my-ip-exclude', title: t('Не трогать (IP)', 'Leave alone (IP)'), description: t('Адреса и подсети, которые обход пропускает без изменений.', 'Addresses and subnets the bypass lets through unchanged.'), editable: true, entries: 0, content: '' },
    { id: 'sites', title: t('Встроенный список сайтов', 'Built-in site list'), description: t('Discord и другие заблокированные сервисы.', 'Discord and other blocked services.'), editable: false, entries: 74, content: null },
    { id: 'youtube', title: t('Встроенный список YouTube', 'Built-in YouTube list'), description: t('Домены YouTube и Google, которые обрабатываются отдельно.', 'YouTube and Google domains that are handled separately.'), editable: false, entries: 31, content: null },
    { id: 'exclude', title: t('Встроенные исключения', 'Built-in exceptions'), description: t('Сервисы, которые ломаются от обхода.', 'Services that a bypass breaks.'), editable: false, entries: 52, content: null },
    { id: 'ip-ranges', title: t('Подсети', 'Subnets'), description: t('Адреса для режима «по списку подсетей» и для игр.', 'Addresses for the “Subnet list” mode and for games.'), editable: false, entries: 1830, content: null },
  ];
  for (const l of listTexts()) listState[l.id] = { content: l.content, entries: l.entries };
  const push = () => emit('snapshot', structuredClone(snap));
  const write = (level: LogLine['level'], text: string) => {
    const line = { time: new Date().toISOString(), level, text };
    log.push(line);
    emit('log', line);
  };
  write('info', t('Rafferty 2.0.8 готов. Приёмов: 48.', 'Rafferty 2.0.8 is ready. Methods: 48.'));

  const healthy = (group: string) => snap.engine.state === 'running' && works[group]?.has(recipe[SLOT[group]]);
  const probeHost = async (targetId: string, host: string, ok: boolean): Promise<HostCheck> => {
    await sleep(120 + Math.random() * 280);
    const latency = Math.round(40 + Math.random() * 90);
    const check: HostCheck = ok
      ? { targetId, host, ok: true, reached: true, mbps: targetId === 'video' || host === 'www.twitch.tv' ? 48 : null, latencyMs: latency, problem: null, checks: [{ protocol: 'TLS 1.3', outcome: 'ok', latencyMs: latency, detail: null, bytes: 131072, mbps: null }, { protocol: 'TLS 1.2', outcome: 'ok', latencyMs: latency + 8, detail: null, bytes: 0, mbps: null }] }
      : { targetId, host, ok: false, reached: false, mbps: null, latencyMs: null, problem: t('Соединение замирает после первых килобайт — так режет провайдер.', 'The connection stalls after the first kilobytes: that’s your provider blocking it.'), checks: [{ protocol: 'TLS 1.3', outcome: 'stalled', latencyMs: null, detail: t('Соединение замирает после первых килобайт — так режет провайдер.', 'The connection stalls after the first kilobytes: that’s your provider blocking it.'), bytes: 16384, mbps: null }, { protocol: 'TLS 1.2', outcome: 'timeout', latencyMs: null, detail: t('Сайт не ответил вовремя.', 'The site did not reply in time.'), bytes: 0, mbps: null }] };
    emit('check', check);
    return check;
  };
  const runChecks = async (custom: string[] = [], only?: string): Promise<TargetReport[]> => {
    const base = targets().filter(([id]) => !only || id === only);
    snap.checking = true; snap.checkingTargets = base.map(([id]) => id); push();
    const all = [...base, ...custom.map(h => [`custom:${h}`, h, [h]] as [string, string, string[]])];
    const reports = await Promise.all(all.map(async ([id, name, hosts]) => {
      const ok = id === 'internet' || (id === 'telegram' && !params.get('tgblocked')) || healthy(GROUP_OF_TARGET[id] ?? 'sites');
      const checks = await Promise.all(hosts.map(h => probeHost(id, h, ok)));
      const passed = checks.filter(c => c.ok).length;
      return { id, name, hosts: checks, health: passed === checks.length ? 'working' : passed === 0 ? 'blocked' : 'partial' } as TargetReport;
    }));
    snap.checking = false; snap.checkingTargets = [];
    snap.lastReports = targets().flatMap(([id]) => reports.find(r => r.id === id) ?? snap.lastReports?.find(r => r.id === id) ?? []); snap.lastCheckedAt = new Date().toISOString(); push();
    return reports;
  };
  const start = async () => {
    snap.engine = { ...snap.engine, state: 'starting' }; push();
    await sleep(500);
    snap.engine = { state: 'running', recipe: { ...recipe }, processId: 4242, since: new Date().toISOString(), error: null, commandLine: 'rafferty-engine.exe …' };
    push();
  };
  const tune = async (groups: string[]) => {
    await ready;
    cancel = false;
    snap.activity = 'tuning'; snap.tuning = true; push();
    const candidates: Record<string, TechniqueInfo[]> = Object.fromEntries(groups.map(g => [g, [...list(g)].sort((a, b) => rank(g, b.id) - rank(g, a.id))]));
    const total = Math.max(...groups.map(g => candidates[g].length));
    const locked = new Map<string, string>();
    for (let i = 0; i < total && !cancel; i++) {
      const testing = groups.filter(g => !locked.has(g) && i < candidates[g].length);
      if (testing.length === 0) break;
      testing.forEach(g => { recipe[SLOT[g]] = candidates[g][i].id; });
      emit('tune', { index: i, total, state: 'testing', error: null, groups: testing.map(g => ({ group: g, techniqueId: candidates[g][i].id, state: 'testing', passed: 0, checks: 0, latencyMs: null, problem: null, mbps: null })) });
      await start();
      await sleep(700);
      const results = testing.map(g => {
        const id = candidates[g][i].id;
        const ok = works[g].has(id);
        const checks = g === 'voice' ? 3 : 4;
        const passed = ok ? checks : Math.random() < 0.3 ? 2 : 0;
        const verdict = { passed, total: checks, latencyMs: 80, testedAt: new Date().toISOString(), problem: ok ? null : t('Соединение замирает', 'The connection stalls'), mbps: ok && g === 'video' ? 48 : null, ratio: passed / checks };
        list(g).find(t => t.id === id)!.verdicts[g] = verdict;
        if (ok) locked.set(g, id);
        return { group: g, techniqueId: id, state: ok ? 'passed' : passed > 0 ? 'partial' : 'failed', passed, checks, latencyMs: ok ? 80 : null, problem: ok ? null : t('discord.com: соединение замирает', 'discord.com: the connection stalls'), mbps: ok && g === 'video' ? 48 : null } as TuneRound['groups'][number];
      });
      emit('tune', { index: i, total, state: results.every(r => r.state === 'passed') ? 'passed' : 'partial', groups: results, error: null });
    }
    locked.forEach((id, g) => { recipe[SLOT[g]] = id; });
    snap.activity = null; snap.tuning = false; snap.tunedAt = new Date().toISOString(); snap.recipe = { ...recipe }; push();
    await runChecks();
    return locked.size === groups.length;
  };

  const api: Api = {
    getSnapshot: async () => structuredClone(snap),
    getTechniques: async () => {
      await ready;
      const copy = structuredClone(catalog);
      if (lang() === 'en') for (const x of [...copy.tls, ...copy.quic, ...copy.voice, ...copy.gameUdp]) Object.assign(x, english.get(x.id));
      return copy;
    },
    connect: async () => {
      if (!snap.tunedAt) { emit('notice', { kind: 'info', text: t('Эта сеть ещё не проверялась — подбираю способ обхода.', 'This network is new to me, so I’m looking for a method that works.') }); await tune(['youtube', 'video', 'sites', 'voice', 'twitch']); return; }
      await start(); write('success', t('Обход работает.', 'The bypass is running.')); void runChecks();
    },
    disconnect: async () => { cancel = true; snap.lastReports = snap.lastReports?.filter(r => r.id === 'telegram') ?? null; snap.engine = { state: 'off', recipe: null, processId: null, since: null, error: null, commandLine: null }; push(); write('info', t('Обход выключен.', 'The bypass is off.')); },
    tune: async () => { void tune(['youtube', 'video', 'sites', 'voice', 'twitch']); },
    cancel: async () => { cancel = true; },
    runChecks: async custom => runChecks(custom),
    getSystemChecks: async () => {
      await sleep(900);
      const list: SystemCheck[] = [
        { id: 'admin', title: t('Права администратора', 'Administrator rights'), severity: snap.isAdministrator ? 'ok' : 'problem', detail: snap.isAdministrator ? t('Есть', 'Granted') : t('Без них Rafferty не может обходить блокировки. Перезапустите программу — Windows спросит разрешение.', 'Rafferty can’t bypass blocks without them. Restart the program and Windows will ask for permission.'), fixLabel: snap.isAdministrator ? null : t('Перезапустить', 'Restart') },
        { id: 'bfe', title: t('Служба фильтрации Windows', 'Windows filtering service'), severity: 'ok', detail: t('Работает', 'Running'), fixLabel: null },
        { id: 'foreign', title: t('Другие программы обхода', 'Other bypass programs'), severity: 'problem', detail: t('Работает GoodbyeDPI. Две программы обхода мешают друг другу.', 'GoodbyeDPI is running. Two bypass programs get in each other’s way.'), fixLabel: t('Закрыть их', 'Close them') },
        { id: 'interfering', title: t('Программы, которые мешают', 'Interfering programs'), severity: 'ok', detail: t('Не найдены', 'None found'), fixLabel: null },
        { id: 'proxy', title: t('Прокси', 'Proxy'), severity: 'ok', detail: t('Не используется', 'Not in use'), fixLabel: null },
        { id: 'dns', title: t('Подмена адресов (DNS)', 'Forged addresses (DNS)'), severity: 'warning', detail: t('Провайдер подменяет адрес discord.com. Включите защищённый DNS — это одна кнопка.', 'Your provider forges the address of discord.com. Turn on secure DNS: it takes one click.'), fixLabel: t('Включить защищённый DNS', 'Turn on secure DNS') },
        { id: 'hosts', title: t('Файл hosts', 'Hosts file'), severity: 'ok', detail: t('Ничего лишнего', 'Nothing unusual'), fixLabel: null },
        { id: 'tcp-timestamps', title: t('Отметки времени TCP', 'TCP timestamps'), severity: 'info', detail: t('Выключены. Некоторым приёмам они нужны — включите, если YouTube не открывается.', 'Off. Some methods need them: turn them on if YouTube won’t open.'), fixLabel: t('Включить', 'Turn on') },
        { id: 'vpn', title: 'VPN', severity: 'ok', detail: t('Не найден', 'Not found'), fixLabel: null },
      ];
      return list;
    },
    fixSystemCheck: async id => { await sleep(600); return id === 'dns' ? t('Защищённый DNS включён.', 'Secure DNS is on.') : t('Готово.', 'Done.'); },
    saveSettings: async s => {
      const spoken = s.language !== settings.language;
      Object.assign(settings, s); snap.manual = s.manualRecipe !== null;
      push();
      if (spoken && snap.lastReports) void runChecks();
    },
    setManualRecipe: async r => { settings.manualRecipe = r; snap.manual = r !== null; if (r) Object.assign(recipe, r); snap.recipe = { ...recipe }; push(); },
    getLists: async () => lists(),
    saveList: async (id, content) => { listState[id] = { content, entries: content.split('\n').filter(Boolean).length }; return lists().find(x => x.id === id)!; },
    addToList: async (id, value) => { const l = listState[id]; l.content = [l.content, value].filter(Boolean).join('\n'); l.entries++; return true; },
    removeFromList: async (id, value) => { const l = listState[id]; l.content = (l.content ?? '').split('\n').filter(x => x !== value).join('\n'); l.entries--; return true; },
    repair: async (issue, value) => {
      snap.activity = 'repair'; push();
      try {
        if (issue === 'youtube' || issue === 'discord' || issue === 'voice' || issue === 'twitch') {
          snap.activity = null;
          const ok = await tune(issue === 'youtube' ? ['youtube', 'video'] : [issue === 'discord' ? 'sites' : issue]);
          return ok ? { kind: 'success', message: t(`Подобрал новый способ: ${issue === 'youtube' ? 'YouTube' : issue === 'twitch' ? 'Twitch' : 'Сайты и Discord'} открывается. Обновите страницу.`, `Found a new method: ${issue === 'youtube' ? 'YouTube opens' : issue === 'twitch' ? 'Twitch opens' : 'Sites and Discord open'} now. Refresh the page.`), askFeedback: false } : { kind: 'error', message: t('Не удалось открыть ни одним способом. Откройте «Диагностику».', 'No method worked. Open Diagnostics.'), askFeedback: false };
        }
        await sleep(1400);
        switch (issue) {
          case 'telegram': return { kind: 'info', message: t('Серверы Telegram доступны через Rafferty. Нажмите «Подключить» у Telegram на главной.', 'Telegram’s servers can be reached through Rafferty. Press “Connect” next to Telegram on the Home page.'), askFeedback: false };
          case 'game': return { kind: 'info', message: t('Включил режим для игр. Перезапустите игру и проверьте.', 'Game mode is on. Restart the game and try again.'), askFeedback: true };
          case 'site': return { kind: 'success', message: t(`${value} теперь открывается.`, `${value} opens now.`), askFeedback: false };
          case 'exclude': return { kind: 'success', message: t(`Rafferty больше не трогает ${value}. Обновите страницу.`, `Rafferty now leaves ${value} alone. Refresh the page.`), askFeedback: false };
          default: return { kind: 'success', message: t('Исправлено проблем в системе: 1. YouTube и Discord открываются.', 'System problems fixed: 1. YouTube and Discord open.'), askFeedback: false };
        }
      } finally {
        snap.activity = null; push();
      }
    },
    stepTechnique: async (group, delta) => {
      await ready;
      const all = list(group);
      const index = all.findIndex(t => t.id === recipe[SLOT[group]]);
      recipe[SLOT[group]] = all[(index + Math.sign(delta) + all.length) % all.length].id;
      snap.recipe = { ...recipe }; push();
      if (snap.engine.state === 'running') { await start(); void runChecks([], group === 'sites' ? 'discord' : group); }
    },
    connectTelegram: async () => {
      settings.telegram = true; snap.telegram = { listening: true, clients: 0, problem: null }; push();
      void runChecks([], 'telegram');
      if (!params.get('tgwait')) setTimeout(() => { snap.telegram = { ...snap.telegram, clients: 3 }; push(); }, 2500);
      return 'tg://proxy?server=127.0.0.1&port=14430&secret=00112233445566778899aabbccddeeff';
    },
    disconnectTelegram: async () => { settings.telegram = false; snap.telegram = { listening: false, clients: 0, problem: null }; push(); },
    checkUpdate: async () => {
      snap.update = { state: 'checking', version: null, percent: 0, message: null }; push();
      await sleep(900);
      snap.update = { state: 'idle', version: null, percent: 0, message: t('У вас последняя версия.', 'You have the latest version.') }; push();
    },
    installUpdate: async () => { emit('notice', { kind: 'info', text: t('Здесь Rafferty перезапустится.', 'Rafferty would restart here.') }); },
    selfTest: async () => { snap.activity = 'selftest'; push(); await sleep(2500); snap.activity = null; push(); return Array.from({ length: 20 }, (_, i) => ({ label: t(`Набор ${i + 1}`, `Set ${i + 1}`), ok: true, error: null })); },
    saveReport: async () => 'C:\\Users\\user\\Desktop\\Rafferty-report.txt',
    getLog: async () => [...log],
    getCommandLine: async () => 'rafferty-engine.exe --wf-tcp-out=80,443 --wf-udp-out=443,50000-50100 --lua-init=@rafferty-blobs.lua …',
    getAbout: async () => ({ version: '2.0.8', dataFolder: 'C:\\ProgramData\\Rafferty2', techniques: 48 }),
    openDataFolder: async () => {},
    openLicenses: async () => {},
    getWindowState: async () => ({ maximized: false }),
    minimize: async () => {},
    toggleMaximize: async () => {},
    close: async () => {},
    startResize: async () => {},
  };
  return api;
}

export const api: Api = webview ? createDesktopApi(webview) : createMockApi();
