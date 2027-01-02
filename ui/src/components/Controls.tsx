import { useState, type ReactNode } from 'react';
import { t } from '../lang';
import { Icon } from './Icon';

export function Toggle({ checked, onChange, label, hint, disabled }: {
  checked: boolean; onChange(value: boolean): void; label: string; hint?: ReactNode; disabled?: boolean;
}) {
  return (
    <label className={`toggle-row${disabled ? ' is-disabled' : ''}`}>
      <span className="toggle-text">
        <span className="toggle-label">{label}</span>
        {hint && <span className="toggle-hint">{hint}</span>}
      </span>
      <input type="checkbox" role="switch" checked={checked} disabled={disabled} onChange={e => onChange(e.target.checked)} />
      <span className="switch" aria-hidden="true"><span className="switch-thumb" /></span>
    </label>
  );
}

export function Segmented<T extends string>({ value, options, onChange, label }: {
  value: T; options: { value: T; label: string }[]; onChange(value: T): void; label: string;
}) {
  return (
    <div className="segmented" role="radiogroup" aria-label={label}>
      {options.map(option => (
        <button key={option.value} type="button" role="radio" aria-checked={option.value === value}
          className={option.value === value ? 'is-active' : undefined} onClick={() => onChange(option.value)}>
          {option.label}
        </button>
      ))}
    </div>
  );
}

export function Spinner({ size = 14 }: { size?: number }) {
  return <span className="spinner" style={{ width: size, height: size }} role="status" aria-label={t('Подождите', 'Please wait')} />;
}

/** A button that shows a spinner while its async action runs. */
export function ActionButton({ onClick, children, className = 'button', disabled, busyLabel }: {
  onClick(): Promise<unknown>; children: ReactNode; className?: string; disabled?: boolean; busyLabel?: string;
}) {
  const [busy, setBusy] = useState(false);
  return (
    <button type="button" className={className} disabled={disabled || busy}
      onClick={async () => { setBusy(true); try { await onClick(); } finally { setBusy(false); } }}>
      {busy ? <><Spinner /> {busyLabel ?? children}</> : children}
    </button>
  );
}

/** A collapsible block for details most people never need. */
export function Disclosure({ summary, children }: { summary: string; children: ReactNode }) {
  const [open, setOpen] = useState(false);
  return (
    <div className={`disclosure${open ? ' is-open' : ''}`}>
      <button type="button" className="disclosure-toggle" aria-expanded={open} onClick={() => setOpen(o => !o)}>
        <Icon name="chevron" size={14} /> {summary}
      </button>
      {open && <div className="disclosure-body">{children}</div>}
    </div>
  );
}

/** Status mark: a filled dot for good, a ring for unknown, an exclamation for trouble. */
export function StatusMark({ tone }: { tone: 'ok' | 'warn' | 'bad' | 'idle' | 'busy' }) {
  if (tone === 'busy') return <Spinner size={12} />;
  return <span className={`mark is-${tone}`} aria-hidden="true" />;
}
