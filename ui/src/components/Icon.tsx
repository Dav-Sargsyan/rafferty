const paths: Record<string, string> = {
  power: 'M12 3v8M6.3 6.8a8 8 0 1 0 11.4 0',
  minimize: 'M5 12h14',
  maximize: 'M6 6h12v12H6z',
  restore: 'M8 8h10v10H8zM6 15V6h9',
  close: 'M6 6l12 12M18 6L6 18',
  check: 'M5 12.5l4.5 4.5L19 7.5',
  cross: 'M7 7l10 10M17 7L7 17',
  dot: 'M12 12h.01',
  refresh: 'M19 12a7 7 0 1 1-2.05-4.95M19 4v4h-4',
  copy: 'M9 9h10v10H9zM5 15V5h10',
  folder: 'M3.5 6.5h6l2 2h9v10h-17z',
  chevron: 'M9 6l6 6-6 6',
  chevronDown: 'M6 9l6 6 6-6',
  back: 'M15 6l-6 6 6 6',
  warning: 'M12 4l9 16H3zM12 10v4M12 17h.01',
  info: 'M12 21a9 9 0 1 1 0-18 9 9 0 0 1 0 18zM12 11v5M12 8h.01',
  wrench: 'M14.5 6.5a4 4 0 0 0 5 5L12 19a2.1 2.1 0 0 1-3-3l7.5-7.5a4 4 0 0 1-2-2zM14.5 6.5l3-3',
  play: 'M8 5.5v13l10-6.5z',
  twitch: 'M5 4h15v10l-4 4h-4l-3 3v-3H5zM11 8.5v4M15.5 8.5v4',
  send: 'M20.5 4.5L3.5 11l6 2.5M20.5 4.5l-3 15-8-6M20.5 4.5l-11 9v5.5l3-3.2',
  film: 'M4 6h16v12H4zM8 6v12M16 6v12M4 10h4M4 14h4M16 10h4M16 14h4',
  message: 'M5 5h14v10H10l-4 4v-4H5z',
  mic: 'M12 4a2.5 2.5 0 0 1 2.5 2.5v5a2.5 2.5 0 0 1-5 0v-5A2.5 2.5 0 0 1 12 4zM6.5 11a5.5 5.5 0 0 0 11 0M12 16.5V20',
  gamepad: 'M7 9h10a4 4 0 0 1 3.9 4.9l-.6 2.6a2 2 0 0 1-3.4.9L15 15.5H9l-1.9 1.9a2 2 0 0 1-3.4-.9l-.6-2.6A4 4 0 0 1 7 9zM8 12v2M7 13h2M15.5 12.5h.01M17 14h.01',
  globe: 'M12 21a9 9 0 1 1 0-18 9 9 0 0 1 0 18zM3.5 12h17M12 3c2.5 2.5 3.5 5.5 3.5 9s-1 6.5-3.5 9c-2.5-2.5-3.5-5.5-3.5-9s1-6.5 3.5-9z',
  block: 'M12 21a9 9 0 1 1 0-18 9 9 0 0 1 0 18zM5.6 5.6l12.8 12.8',
  sparkle: 'M12 3l1.8 5.2L19 10l-5.2 1.8L12 17l-1.8-5.2L5 10l5.2-1.8zM18.5 15.5l.7 1.8 1.8.7-1.8.7-.7 1.8-.7-1.8-1.8-.7 1.8-.7z',
  plus: 'M12 5v14M5 12h14',
  file: 'M7 3.5h7l4 4v13H7zM14 3.5v4h4',
  sliders: 'M5 7h9M18 7h1M5 17h3M12 17h7M16 5v4M10 15v4',
};

export type IconName = keyof typeof paths;

export function Icon({ name, size = 16, stroke = 1.8 }: { name: IconName; size?: number; stroke?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={stroke}
      strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d={paths[name]} />
    </svg>
  );
}
