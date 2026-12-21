import type {
  Api, Events, HostCheck, Issue, ListInfo, LogLine, Recipe, Settings, Snapshot, SystemCheck, TargetReport,
  TechniqueCatalog, TechniqueInfo, TuneRound,
} from './types';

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
      else p.reject(new Error(msg.error ?? 'Неизвестная ошибка'));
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

const TARGETS: [string, string, string[]][] = [
  ['youtube', 'YouTube', ['www.youtube.com', 'i.ytimg.com', 'yt3.ggpht.com']],
  ['video', 'Видео YouTube', ['redirector.googlevideo.com', 'rr1---sn-n8v7kn7r.googlevideo.com']],
  ['discord', 'Discord', ['discord.com', 'gateway.discord.gg', 'cdn.discordapp.com', 'updates.discord.com']],
  ['voice', 'Голос Discord', ['Сервер finland', 'Сервер warsaw', 'Сервер bucharest']],
  ['twitch', 'Twitch', ['www.twitch.tv', 'usher.ttvnw.net', 'euc11.playlist.ttvnw.net', 'gql.twitch.tv']],
  ['telegram', 'Telegram', ['Дата-центр 1', 'Дата-центр 2', 'Дата-центр 3', 'Дата-центр 4', 'Дата-центр 5']],
  ['internet', 'Интернет', ['ya.ru', 'www.google.com']],
];

/** Recipe slot of each tuning group. */
const SLOT: Record<string, 'youtube' | 'video' | 'sites' | 'voice' | 'twitch'> = { youtube: 'youtube', video: 'video', sites: 'sites', voice: 'voice', twitch: 'twitch' };
const GROUP_OF_TARGET: Record<string, string> = { youtube: 'youtube', video: 'video', discord: 'sites', voice: 'voice', twitch: 'twitch' };

function createMockApi(): Api {
  const params = new URLSearchParams(location.search);
  let catalog: TechniqueCatalog = { tls: [], quic: [], voice: [], gameUdp: [] };
  const ready = import('../../strategies/techniques.json').then(m => {
    const lib = m.default as unknown as Record<keyof TechniqueCatalog, { id: string; name: string; about?: string; groups?: string[] }[]>;
    const info = (t: { id: string; name: string; about?: string; groups?: string[] }, tls: boolean): TechniqueInfo =>
      ({ id: t.id, name: t.name, about: t.about ?? '', groups: tls ? (t.groups ?? ['youtube', 'video', 'sites', 'twitch']) : [], verdicts: {} });
    catalog = { tls: lib.tls.map(t => info(t, true)), quic: lib.quic.map(t => info(t, false)), voice: lib.voice.map(t => ({ ...info(t, false), groups: ['voice'] })), gameUdp: lib.gameUdp.map(t => info(t, false)) };
  });
  const works: Record<string, Set<string>> = { youtube: new Set(['host-mask', 'decoy-google']), video: new Set(['twin-reverse', 'twin-noack']), sites: new Set(['decoy-split', 'md5-disorder']), voice: new Set(['voice-wide']), twitch: new Set(params.get('twitch') ? ['twitch-twin-reverse'] : ['as-is']) };
  const list = (g: string) => (g === 'voice' ? catalog.voice : catalog.tls.filter(t => t.groups.includes(g)));
  const rank = (g: string, id: string) => (g === 'twitch' ? (id === 'as-is' ? 2 : Number(id.startsWith('twitch'))) : g === 'video' ? Number(id.startsWith('twin')) : 0);
  const log: LogLine[] = [];
  let cancel = false;
  const settings: Settings = {
    manualRecipe: null, connectOnLaunch: true, startWithWindows: false, startMinimized: false, closeToTray: true,
    notifications: true, autoTuneOnNewNetwork: true, restartOnCrash: true, autoUpdate: true, watchdog: true, gameFilter: 'off',
    gameTcpPorts: '1024-65535', gameUdpPorts: '1024-65535', ipSet: 'none', youtubeWs: 'off', reviveVideo: true, suggestedSites: 1,
    telegram: false, telegramPort: 14430, telegramSecret: '',
  };
  const recipe: Recipe = { youtube: 'overlap', sites: 'overlap', quic: 'quic-decoy', voice: 'voice-standard', gameUdp: 'game-standard', video: 'twin', youtubeQuic: 'quic-off', twitch: 'as-is' };
  const snap: Snapshot = {
    engine: { state: 'off', recipe: null, processId: null, since: null, error: null, commandLine: null },
    settings, networkId: '3fa1c09e7d21', recipe, manual: false, activity: null, tuning: false, checking: false, checkingTargets: [],
    isAdministrator: params.get('admin') !== '0', lastReports: null, lastCheckedAt: null, tunedAt: null,
    update: params.get('update') ? { state: 'ready', version: '2.0.7', percent: 100, message: null } : { state: 'idle', version: null, percent: 0, message: null },
    telegram: { listening: false, clients: 0, problem: null },
  };
  const lists: ListInfo[] = [
    { id: 'my-sites', title: 'Мои сайты', description: 'Сайты, которые нужно открывать через Rafferty. Поддомены подхватываются сами.', editable: true, entries: 3, content: 'instagram.com\ntiktok.com\nrutracker.org' },
    { id: 'my-exclude', title: 'Не трогать', description: 'Сайты, которые Rafferty пропускает как есть: банки, госуслуги, игры с античитом.', editable: true, entries: 1, content: 'sberbank.ru' },
    { id: 'my-ip-exclude', title: 'Не трогать (IP)', description: 'Адреса и подсети, которые обход пропускает без изменений.', editable: true, entries: 0, content: '' },
    { id: 'sites', title: 'Встроенный список сайтов', description: 'Discord и другие заблокированные сервисы.', editable: false, entries: 74, content: null },
    { id: 'youtube', title: 'Встроенный список YouTube', description: 'Домены YouTube и Google, которые обрабатываются отдельно.', editable: false, entries: 31, content: null },
    { id: 'exclude', title: 'Встроенные исключения', description: 'Сервисы, которые ломаются от обхода.', editable: false, entries: 52, content: null },
    { id: 'ip-ranges', title: 'Подсети', description: 'Адреса для режима «по списку подсетей» и для игр.', editable: false, entries: 1830, content: null },
  ];
  const push = () => emit('snapshot', structuredClone(snap));
  const write = (level: LogLine['level'], text: string) => {
    const line = { time: new Date().toISOString(), level, text };
    log.push(line);
    emit('log', line);
  };
  write('info', 'Rafferty 2.0.6 готов. Приёмов: 48.');

  const healthy = (group: string) => snap.engine.state === 'running' && works[group]?.has(recipe[SLOT[group]]);
  const probeHost = async (targetId: string, host: string, ok: boolean): Promise<HostCheck> => {
    await sleep(120 + Math.random() * 280);
    const latency = Math.round(40 + Math.random() * 90);
    const check: HostCheck = ok
      ? { targetId, host, ok: true, reached: true, mbps: targetId === 'video' || host === 'www.twitch.tv' ? 48 : null, latencyMs: latency, problem: null, checks: [{ protocol: 'TLS 1.3', outcome: 'ok', latencyMs: latency, detail: null, bytes: 131072, mbps: null }, { protocol: 'TLS 1.2', outcome: 'ok', latencyMs: latency + 8, detail: null, bytes: 0, mbps: null }] }
      : { targetId, host, ok: false, reached: false, mbps: null, latencyMs: null, problem: 'Соединение замирает после первых килобайт — так режет провайдер.', checks: [{ protocol: 'TLS 1.3', outcome: 'stalled', latencyMs: null, detail: 'Соединение замирает после первых килобайт — так режет провайдер.', bytes: 16384, mbps: null }, { protocol: 'TLS 1.2', outcome: 'timeout', latencyMs: null, detail: 'Сайт не ответил вовремя.', bytes: 0, mbps: null }] };
    emit('check', check);
    return check;
  };
  const runChecks = async (custom: string[] = [], only?: string): Promise<TargetReport[]> => {
    const base = TARGETS.filter(([id]) => !only || id === only);
    snap.checking = true; snap.checkingTargets = base.map(([id]) => id); push();
    const targets = [...base, ...custom.map(h => [`custom:${h}`, h, [h]] as [string, string, string[]])];
    const reports = await Promise.all(targets.map(async ([id, name, hosts]) => {
      const ok = id === 'internet' || (id === 'telegram' && !params.get('tgblocked')) || healthy(GROUP_OF_TARGET[id] ?? 'sites');
      const checks = await Promise.all(hosts.map(h => probeHost(id, h, ok)));
      const passed = checks.filter(c => c.ok).length;
      return { id, name, hosts: checks, health: passed === checks.length ? 'working' : passed === 0 ? 'blocked' : 'partial' } as TargetReport;
    }));
    snap.checking = false; snap.checkingTargets = [];
    snap.lastReports = TARGETS.flatMap(([id]) => reports.find(r => r.id === id) ?? snap.lastReports?.find(r => r.id === id) ?? []); snap.lastCheckedAt = new Date().toISOString(); push();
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
        const verdict = { passed, total: checks, latencyMs: 80, testedAt: new Date().toISOString(), problem: ok ? null : 'Соединение замирает', mbps: ok && g === 'video' ? 48 : null, ratio: passed / checks };
        list(g).find(t => t.id === id)!.verdicts[g] = verdict;
        if (ok) locked.set(g, id);
        return { group: g, techniqueId: id, state: ok ? 'passed' : passed > 0 ? 'partial' : 'failed', passed, checks, latencyMs: ok ? 80 : null, problem: ok ? null : 'discord.com: соединение замирает', mbps: ok && g === 'video' ? 48 : null } as TuneRound['groups'][number];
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
    getTechniques: async () => { await ready; return structuredClone(catalog); },
    connect: async () => {
      if (!snap.tunedAt) { emit('notice', { kind: 'info', text: 'Эта сеть ещё не проверялась — подбираю способ обхода.' }); await tune(['youtube', 'video', 'sites', 'voice', 'twitch']); return; }
      await start(); write('success', 'Обход работает.'); void runChecks();
    },
    disconnect: async () => { cancel = true; snap.engine = { state: 'off', recipe: null, processId: null, since: null, error: null, commandLine: null }; push(); write('info', 'Обход выключен.'); },
    tune: async () => { void tune(['youtube', 'video', 'sites', 'voice', 'twitch']); },
    cancel: async () => { cancel = true; },
    runChecks: async custom => runChecks(custom),
    getSystemChecks: async () => {
      await sleep(900);
      const list: SystemCheck[] = [
        { id: 'admin', title: 'Права администратора', severity: snap.isAdministrator ? 'ok' : 'problem', detail: snap.isAdministrator ? 'Есть' : 'Без них Rafferty не может обходить блокировки. Перезапустите программу — Windows спросит разрешение.', fixLabel: snap.isAdministrator ? null : 'Перезапустить' },
        { id: 'bfe', title: 'Служба фильтрации Windows', severity: 'ok', detail: 'Работает', fixLabel: null },
        { id: 'foreign', title: 'Другие программы обхода', severity: 'problem', detail: 'Работает GoodbyeDPI. Две программы обхода мешают друг другу.', fixLabel: 'Закрыть их' },
        { id: 'interfering', title: 'Программы, которые мешают', severity: 'ok', detail: 'Не найдены', fixLabel: null },
        { id: 'proxy', title: 'Прокси', severity: 'ok', detail: 'Не используется', fixLabel: null },
        { id: 'dns', title: 'Подмена адресов (DNS)', severity: 'warning', detail: 'Провайдер подменяет адрес discord.com. Включите защищённый DNS — это одна кнопка.', fixLabel: 'Включить защищённый DNS' },
        { id: 'hosts', title: 'Файл hosts', severity: 'ok', detail: 'Ничего лишнего', fixLabel: null },
        { id: 'tcp-timestamps', title: 'Отметки времени TCP', severity: 'info', detail: 'Выключены. Некоторым приёмам они нужны — включите, если YouTube не открывается.', fixLabel: 'Включить' },
        { id: 'vpn', title: 'VPN', severity: 'ok', detail: 'Не найден', fixLabel: null },
      ];
      return list;
    },
    fixSystemCheck: async id => { await sleep(600); return id === 'dns' ? 'Защищённый DNS включён.' : 'Готово.'; },
    saveSettings: async s => { Object.assign(settings, s); snap.manual = s.manualRecipe !== null; push(); },
    setManualRecipe: async r => { settings.manualRecipe = r; snap.manual = r !== null; if (r) Object.assign(recipe, r); snap.recipe = { ...recipe }; push(); },
    getLists: async () => structuredClone(lists),
    saveList: async (id, content) => { const l = lists.find(x => x.id === id)!; l.content = content; l.entries = content.split('\n').filter(Boolean).length; return structuredClone(l); },
    addToList: async (id, value) => { const l = lists.find(x => x.id === id)!; l.content = [l.content, value].filter(Boolean).join('\n'); l.entries++; return true; },
    removeFromList: async (id, value) => { const l = lists.find(x => x.id === id)!; l.content = (l.content ?? '').split('\n').filter(x => x !== value).join('\n'); l.entries--; return true; },
    repair: async (issue, value) => {
      snap.activity = 'repair'; push();
      try {
        if (issue === 'youtube' || issue === 'discord' || issue === 'voice' || issue === 'twitch') {
          snap.activity = null;
          const ok = await tune(issue === 'youtube' ? ['youtube', 'video'] : [issue === 'discord' ? 'sites' : issue]);
          return ok ? { kind: 'success', message: `Подобрал новый способ: ${issue === 'youtube' ? 'YouTube' : issue === 'twitch' ? 'Twitch' : 'Сайты и Discord'} открывается. Обновите страницу.`, askFeedback: false } : { kind: 'error', message: 'Не удалось открыть ни одним способом. Откройте «Диагностику».', askFeedback: false };
        }
        await sleep(1400);
        switch (issue) {
          case 'telegram': return { kind: 'info', message: 'Серверы Telegram доступны через Rafferty. Нажмите «Подключить» у Telegram на главной.', askFeedback: false };
          case 'game': return { kind: 'info', message: 'Включил режим для игр. Перезапустите игру и проверьте.', askFeedback: true };
          case 'site': return { kind: 'success', message: `${value} теперь открывается.`, askFeedback: false };
          case 'exclude': return { kind: 'success', message: `Rafferty больше не трогает ${value}. Обновите страницу.`, askFeedback: false };
          default: return { kind: 'success', message: 'Исправлено проблем в системе: 1. YouTube и Discord открываются.', askFeedback: false };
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
      snap.update = { state: 'idle', version: null, percent: 0, message: 'У вас последняя версия.' }; push();
    },
    installUpdate: async () => { emit('notice', { kind: 'info', text: 'Здесь Rafferty перезапустится.' }); },
    selfTest: async () => { snap.activity = 'selftest'; push(); await sleep(2500); snap.activity = null; push(); return Array.from({ length: 20 }, (_, i) => ({ label: `Набор ${i + 1}`, ok: true, error: null })); },
    saveReport: async () => 'C:\\Users\\user\\Desktop\\Rafferty-отчёт.txt',
    getLog: async () => [...log],
    getCommandLine: async () => 'rafferty-engine.exe --wf-tcp-out=80,443 --wf-udp-out=443,50000-50100 --lua-init=@rafferty-blobs.lua …',
    getAbout: async () => ({ version: '2.0.6', dataFolder: 'C:\\ProgramData\\Rafferty2', techniques: 48 }),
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
