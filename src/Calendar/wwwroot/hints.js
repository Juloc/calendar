/* Hints about the plan and the overview of a day (plain code on the server, milestone 5a). A hint is a sentence, never a change.
 * Both calls may fail or be empty: the page then simply shows nothing of them. */
import { t, hasKey, locale } from '/base/i18n.js';
import { h, api, notice } from '/base/base.js';
import { dayLabel } from '/time.js';

const MAX_SHOWN = 4;

/** The warnings of the days from..to (YYYY-MM-DD, both included), or none when the call fails. */
export async function loadHints(from, to) {
  try { return (await api('GET', `/api/hints?from=${from}&to=${to}`)).warnings; } catch { return []; }
}

/** The words of one warning: {kind, title, other, minutes, buffer}. A busy time without a title has no name. */
export function hintText(w) {
  const anon = w.other ? '' : '.anon';
  if (w.kind === 'overlap') return t('hint.overlap' + anon, { a: w.title, b: w.other });
  if (w.kind === 'buffer') return t('hint.buffer' + anon, { a: w.title, b: w.other, min: w.minutes, buf: w.buffer });
  return t('hint.unplaced', { a: w.title, why: hasKey('plan.why.' + w.other) ? t('plan.why.' + w.other) : w.other });
}

/** A row of notices for the warnings (withDay: the day's name in front, for the week). Nothing when there are none. */
export function hintsRow(warnings, withDay = false) {
  if (!warnings.length) return null;
  const text = (w) => (withDay ? dayLabel(w.day, locale()) + ' · ' : '') + hintText(w);
  return h('section', { class: 'stack hints', 'aria-label': t('hint.title') },
    warnings.slice(0, MAX_SHOWN).map((w) => notice(text(w), 'warn')),
    warnings.length > MAX_SHOWN ? h('p', { class: 'muted', text: t('hint.more', { n: warnings.length - MAX_SHOWN }) }) : null);
}

/** The overview of the day as a card, or nothing for a free day or a failed call. */
export async function overviewCard(ymd) {
  let o;
  try { o = await api('GET', `/api/overview?day=${ymd}`); } catch { return null; }
  const lines = o.madeBy === 'plain' ? (o.lines || []).filter((l) => l.key !== 'free') : (o.text || '').split('\n').filter(Boolean).slice(0, 6);
  if (!lines.length) return null;
  const word = (l) => {
    if (typeof l === 'string') return l;                                    // a text of the AI (a later slice)
    if (l.key === 'warning') return t('overview.warning', { text: hintText({ kind: l.items[0], title: l.items[1], other: l.items[2], minutes: l.items[3], buffer: l.items[4] }) });
    return t('overview.' + l.key, { list: l.items.join(', ') + (l.more ? ' ' + t('overview.more', { n: l.more }) : '') });
  };
  return h('section', { class: 'card stack overview' }, h('h2', { class: 'card-title', text: t('overview.title') }),
    h('ul', { class: 'overview-lines' }, lines.map((l) => h('li', { text: word(l) }))));
}
