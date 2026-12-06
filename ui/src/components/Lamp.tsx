import { Icon } from './Icon';

export type LampState = 'off' | 'warming' | 'lit' | 'trouble';

/**
 * The main control: a lamp that glows when the bypass works. While Rafferty is busy the rim fills
 * with progress, so the one thing people look at also tells them how long to wait.
 */
export function Lamp({ state, progress, onClick, disabled, label }: {
  state: LampState; progress?: number | null; onClick(): void; disabled?: boolean; label: string;
}) {
  const r = 86;
  const circumference = 2 * Math.PI * r;
  return (
    <button type="button" className={`lamp is-${state}`} onClick={onClick} disabled={disabled} aria-label={label}>
      <span className="lamp-glow" aria-hidden="true" />
      <svg className="lamp-rim" viewBox="0 0 184 184" aria-hidden="true">
        <circle className="lamp-rim-track" cx="92" cy="92" r={r} />
        {progress != null && (
          <circle className="lamp-rim-fill" cx="92" cy="92" r={r}
            strokeDasharray={circumference} strokeDashoffset={circumference * (1 - Math.min(1, Math.max(0.03, progress)))} />
        )}
      </svg>
      <span className="lamp-face" aria-hidden="true">
        <Icon name="power" size={40} stroke={2} />
      </span>
    </button>
  );
}
