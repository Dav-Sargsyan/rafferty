/**
 * The interface speaks Russian and English. Every text is written as a pair, side by side, so neither
 * can be forgotten: t('Включить', 'Turn on').
 */
export type Lang = 'ru' | 'en';

/** The program opens the page with ?lang=ru or ?lang=en; a website showing the interface does the same. */
function fromAddress(): Lang {
  return new URLSearchParams(location.search).get('lang') === 'en' ? 'en' : 'ru';
}

let current: Lang = fromAddress();
document.documentElement.lang = current;

export const lang = (): Lang => current;

/** Takes effect when the page draws itself again, so call it right before new state is set. */
export function setLang(value: Lang) {
  current = value;
  document.documentElement.lang = value;
}

export const t = (ru: string, en: string): string => (current === 'en' ? en : ru);

/** "1 server", "5 servers". */
export const count = (n: number, one: string, many = `${one}s`): string => `${n} ${n === 1 ? one : many}`;
