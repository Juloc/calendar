/* The day view: a timeline of one day. Read calendars quiet, the own calendar strong, the family's busy times grey. */
import { t, locale } from '/base/i18n.js';
import { h, icon, api, emptyState, toast, errorText } from '/base/base.js';
import { today, addDays, dayLabel, hhmm } from '/time.js';
import { loadHints, hintsRow, overviewCard } from '/hints.js';
import { parseField } from '/ai.js';
import { loadRange, spanOnDay, kindOf, stateOf, timeText, entryDialog, entryDetail, statusBlock } from '/entries.js';

const ROW = 56;                       // px per hour (set as a variable, the stylesheet draws the lines)

/** Puts overlapping entries side by side: returns [{e, from, to, lane, lanes}]. */
export function layout(items) {
  const sorted = [...items].sort((a, b) => a.from - b.from || b.to - a.to);
  const out = [];
  let group = [], groupEnd = -1;
  const flush = () => { const lanes = Math.max(1, ...group.map((g) => g.lane + 1)); for (const g of group) { g.lanes = lanes; out.push(g); } group = []; };
  for (const it of sorted) {
    if (group.length && it.from >= groupEnd) flush();
    const taken = new Set(group.filter((g) => g.to > it.from).map((g) => g.lane));
    let lane = 0; while (taken.has(lane)) lane++;
    group.push({ ...it, lane });
    groupEnd = Math.max(groupEnd, it.to);
  }
  flush();
  return out;
}

export async function dayPage(app, ymd) {
  const { zone, plan, pages } = app;
  ymd = ymd || today(zone);
  const family = app.prefs.family;
  const entries = await loadRange(ymd, addDays(ymd, 1), zone, family);
  const status = await statusBlock(zone, pages.refresh);
  const [hints, overview, ask] = await Promise.all([loadHints(ymd, ymd), overviewCard(ymd), parseField(app, ymd)]);
  const spans = entries.map((e) => ({ e, ...spanOnDay(e, ymd, zone) })).filter((x) => x.from !== undefined && x.to !== undefined);
  const allDay = spans.filter((s) => s.e.allDay);
  const timed = spans.filter((s) => !s.e.allDay);

  const startMin = Math.min(...[parseInt(plan.dayStart) * 60, ...timed.map((s) => Math.floor(s.from / 60) * 60)]);
  const endMin = Math.max(...[parseInt(plan.dayEnd) * 60, ...timed.map((s) => Math.ceil(s.to / 60) * 60)]);
  const grid = h('div', { class: 'tl' });
  grid.style.setProperty('--rows', String((endMin - startMin) / 60));
  grid.style.setProperty('--row-h', ROW + 'px');
  for (let m = startMin; m < endMin; m += 60) {
    const lab = h('span', { class: 'tl-hour', text: hhmm(m) });
    lab.style.setProperty('--top', ((m - startMin) / 60) * ROW + 'px');
    grid.append(lab);
  }
  for (const it of layout(timed)) {
    const top = ((it.from - startMin) / 60) * ROW, height = Math.max(((it.to - it.from) / 60) * ROW, 22);
    const el = h('button', { class: `tl-ev ${kindOf(it.e)} ${stateOf(it.e)}`, type: 'button', onclick: () => entryDetail({ entry: it.e, zone, done: pages.refresh }) },
      h('span', { class: 'tl-title', text: it.e.title || t('entry.busy.short') }),
      h('span', { class: 'tl-time', text: timeText(it.e, zone) + (it.e.pending ? ' · ' + t('entry.waiting') : '') }));
    el.style.setProperty('--top', top + 'px'); el.style.setProperty('--h', height + 'px');
    el.style.setProperty('--lane', String(it.lane)); el.style.setProperty('--lanes', String(it.lanes));
    grid.append(el);
  }

  const dayChips = allDay.length ? h('div', { class: 'chips' }, allDay.map((s) =>
    h('button', { class: `chip ${kindOf(s.e)} ${stateOf(s.e)}`, type: 'button', onclick: () => entryDetail({ entry: s.e, zone, done: pages.refresh }), text: s.e.title || t('entry.busy.short') }))) : null;

  const nav = h('div', { class: 'cluster between daynav' },
    h('button', { class: 'btn ghost icon-only', type: 'button', 'aria-label': t('day.prev'), onclick: () => pages.go('/day/' + addDays(ymd, -1)) }, icon('left')),
    h('button', { class: 'btn outline', type: 'button', onclick: () => pages.go('/') }, t('day.today')),
    h('button', { class: 'btn ghost icon-only', type: 'button', 'aria-label': t('day.next'), onclick: () => pages.go('/day/' + addDays(ymd, 1)) }, icon('right')));

  const body = h('div', { class: 'page stack' }, nav, status.el, ask, overview, hintsRow(hints), dayChips,
    timed.length || allDay.length ? h('section', { class: 'card flush tl-card' }, grid)
      : emptyState({ icon: 'clock', title: t('day.nothingTitle'), text: t('day.nothing'), action: status.status.hasOwnCalendar ? { label: t('day.add'), icon: 'plus', run: () => add() } : undefined }));
  function add() { entryDialog({ entry: null, ymd, zone, done: pages.refresh }); }
  return {
    title: dayLabel(ymd, locale(), { weekday: 'long', day: 'numeric', month: 'long' }),
    actions: status.status.hasOwnCalendar ? [h('button', { class: 'btn primary', type: 'button', onclick: add }, icon('plus'), t('day.add'))] : [],
    body,
  };
}
