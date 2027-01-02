/* Mirrors the C# records in Rafferty2.Core (camelCase JSON, camelCase enum strings). */

export type EngineState = 'off' | 'starting' | 'running' | 'stopping' | 'failed';
export type GameFilterMode = 'off' | 'tcp' | 'udp' | 'all';
export type IpSetMode = 'none' | 'loaded' | 'any';
export type YoutubeWsMode = 'off' | 'on';
export type TuneStepState = 'testing' | 'passed' | 'partial' | 'failed';
export type CheckOutcome = 'ok' | 'timeout' | 'stalled' | 'reset' | 'dns' | 'certificate' | 'unsupported' | 'error' | 'slow' | 'unreachable';
export type ServiceHealth = 'unknown' | 'working' | 'partial' | 'blocked';
export type Severity = 'ok' | 'info' | 'warning' | 'problem';
export type LogLevel = 'info' | 'success' | 'warning' | 'error' | 'engine';
export type NoticeKind = 'info' | 'success' | 'warning' | 'error';
export type Activity = 'tuning' | 'repair' | 'selftest';
export type Issue = 'youtube' | 'discord' | 'voice' | 'twitch' | 'telegram' | 'game' | 'site' | 'exclude' | 'everything';

export interface Recipe {
  youtube: string;
  sites: string;
  quic: string;
  voice: string;
  gameUdp: string;
  /** YouTube's video servers. */
  video: string;
  youtubeQuic: string;
  twitch: string;
}

export interface EngineStatus {
  state: EngineState;
  recipe: Recipe | null;
  processId: number | null;
  since: string | null;
  error: string | null;
  commandLine: string | null;
}

export interface Settings {
  language: 'ru' | 'en';
  manualRecipe: Recipe | null;
  connectOnLaunch: boolean;
  startWithWindows: boolean;
  startMinimized: boolean;
  closeToTray: boolean;
  notifications: boolean;
  autoTuneOnNewNetwork: boolean;
  restartOnCrash: boolean;
  autoUpdate: boolean;
  watchdog: boolean;
  gameFilter: GameFilterMode;
  gameTcpPorts: string;
  gameUdpPorts: string;
  ipSet: IpSetMode;
  youtubeWs: YoutubeWsMode;
  reviveVideo: boolean;
  suggestedSites: number;
  telegram: boolean;
  telegramPort: number;
  telegramSecret: string;
}

export interface ProtocolCheck {
  protocol: string;
  outcome: CheckOutcome;
  latencyMs: number | null;
  detail: string | null;
  bytes: number;
  mbps: number | null;
}

export interface HostCheck {
  targetId: string;
  host: string;
  checks: ProtocolCheck[];
  ok: boolean;
  /** Opens, though possibly slowly. */
  reached: boolean;
  mbps: number | null;
  latencyMs: number | null;
  problem: string | null;
}

export interface TargetReport {
  id: string;
  name: string;
  health: ServiceHealth;
  hosts: HostCheck[];
}

export interface Snapshot {
  engine: EngineStatus;
  settings: Settings;
  networkId: string;
  recipe: Recipe;
  manual: boolean;
  activity: Activity | null;
  tuning: boolean;
  checking: boolean;
  /** Ids of the services being checked right now. */
  checkingTargets: string[];
  isAdministrator: boolean;
  lastReports: TargetReport[] | null;
  lastCheckedAt: string | null;
  tunedAt: string | null;
  update: UpdateInfo;
  telegram: TelegramStatus;
}

/** Telegram Desktop's own way through Rafferty; works with the bypass off too. */
export interface TelegramStatus {
  listening: boolean;
  /** Connections Telegram keeps open right now; only "none or some" is kept up to date. */
  clients: number;
  problem: string | null;
}

export interface UpdateInfo {
  state: 'idle' | 'checking' | 'downloading' | 'ready' | 'failed';
  version: string | null;
  percent: number;
  message: string | null;
}

export interface TechniqueVerdict {
  passed: number;
  total: number;
  latencyMs: number;
  testedAt: string;
  problem: string | null;
  mbps: number | null;
  ratio: number;
}

export interface TechniqueInfo {
  id: string;
  name: string;
  about: string;
  groups: string[];
  verdicts: Record<string, TechniqueVerdict>;
}

export interface TechniqueCatalog {
  tls: TechniqueInfo[];
  quic: TechniqueInfo[];
  voice: TechniqueInfo[];
  gameUdp: TechniqueInfo[];
}

export interface GroupResult {
  group: string;
  techniqueId: string;
  state: TuneStepState;
  passed: number;
  checks: number;
  latencyMs: number | null;
  problem: string | null;
  mbps: number | null;
}

export interface TuneRound {
  index: number;
  total: number;
  state: TuneStepState;
  groups: GroupResult[];
  error: string | null;
}

export interface SystemCheck {
  id: string;
  title: string;
  severity: Severity;
  detail: string;
  fixLabel: string | null;
}

export interface ListInfo {
  id: string;
  title: string;
  description: string;
  editable: boolean;
  entries: number;
  content: string | null;
}

export interface LogLine {
  time: string;
  level: LogLevel;
  text: string;
}

export interface Notice {
  kind: NoticeKind;
  text: string;
}

export interface RepairResult {
  kind: NoticeKind;
  message: string;
  askFeedback: boolean;
}

export interface SelfTestResult {
  label: string;
  ok: boolean;
  error: string | null;
}

export interface About {
  version: string;
  dataFolder: string;
  techniques: number;
}

export interface Api {
  getSnapshot(): Promise<Snapshot>;
  getTechniques(): Promise<TechniqueCatalog>;
  connect(): Promise<void>;
  disconnect(): Promise<void>;
  tune(mode: 'quick' | 'full'): Promise<void>;
  cancel(): Promise<void>;
  runChecks(customHosts?: string[]): Promise<TargetReport[]>;
  getSystemChecks(): Promise<SystemCheck[]>;
  fixSystemCheck(id: string): Promise<string>;
  saveSettings(settings: Settings): Promise<void>;
  setManualRecipe(recipe: Recipe | null): Promise<void>;
  getLists(): Promise<ListInfo[]>;
  saveList(id: string, content: string): Promise<ListInfo>;
  addToList(id: string, value: string): Promise<boolean>;
  removeFromList(id: string, value: string): Promise<boolean>;
  repair(issue: Issue, value?: string): Promise<RepairResult>;
  stepTechnique(group: string, delta: number): Promise<void>;
  /** Turns the proxy on and opens Telegram with the offer to use it; returns the link. */
  connectTelegram(): Promise<string>;
  disconnectTelegram(): Promise<void>;
  checkUpdate(): Promise<void>;
  installUpdate(): Promise<void>;
  selfTest(): Promise<SelfTestResult[]>;
  saveReport(): Promise<string>;
  getLog(): Promise<LogLine[]>;
  getCommandLine(): Promise<string>;
  getAbout(): Promise<About>;
  openDataFolder(): Promise<void>;
  openLicenses(): Promise<void>;
  getWindowState(): Promise<{ maximized: boolean }>;
  minimize(): Promise<void>;
  toggleMaximize(): Promise<void>;
  close(): Promise<void>;
  startResize(edge: string): Promise<void>;
}

export interface Events {
  snapshot: Snapshot;
  tune: TuneRound;
  check: HostCheck;
  notice: Notice;
  log: LogLine;
  window: { maximized: boolean };
}
