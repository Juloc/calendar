/* The week view: seven days, each a list of its entries (phone), side by side on a wide screen. */
import { t, locale } from '/base/i18n.js';
import { h, icon, switchField } from '/base/base.js';
import { today, addDays, weekStart, dayLabel } from '/time.js';
import { loadHints, hintsRow } from '/hints.js';
import { parseField } from '/ai.js';
import { loadRange, spanOnDay, kindOf, stateOf, timeText, entryDetail, statusBlock } from '/entries.js';

export async function weekPage(app, ymd) {
  const { zone, pages } = app;
  const monday = weekStart(ymd || today(zone));
  const entries = await loadRange(monday, addDays(monday, 7), zone, app.prefs.family);
  const status = await statusBlock(zone, pages.refresh);
  const hints = await loadHints(monday, addDays(monday, 6));
  const todayYmd = today(zone);
  const ask = await parseField(app, todayYmd >= monday && todayYmd <= addDays(monday, 6) ? todayYmd : monday);       // the sentence is about today, or the first day of another week
  const days = Array.from({ length: 7 }, (_, i) => addDays(monday, i));

  const cols = days.map((d) => {
    const items = entries.map((e) => ({ e, s: spanOnDay(e, d, zone) })).filter((x) => x.s).sort((a, b) => (b.e.allDay - a.e.allDay) || a.s.from - b.s.from);
    return h('section', { class: 'week-day card' + (d === todayYmd ? ' today' : '') },
      h('a', { class: 'week-head', href: '#/day/' + d }, h('strong', { text: dayLabel(d, locale()) })),
      items.length
        ? h('ul', { class: 'week-list' }, items.map(({ e }) => h('li', null,
            h('button', { class: `week-ev ${kindOf(e)} ${stateOf(e)}`, type: 'button', onclick: () => entryDetail({ entry: e, zone, done: pages.refresh }) },
              h('span', { class: 'week-time', text: timeText(e, zone) }), h('span', { class: 'week-title', text: e.title || t('entry.busy.short') })))))
        : h('p', { class: 'muted', text: t('week.empty') }));
  });

  const family = switchField({ label: t('week.family'), name: 'family', checked: app.prefs.family, onchange: (ev) => { app.prefs.family = ev.target.checked; pages.refresh(); } });
  family.classList.remove('reverse');
  const nav = h('div', { class: 'cluster between daynav' },
    h('button', { class: 'btn ghost icon-only', type: 'button', 'aria-label': t('week.prev'), onclick: () => pages.go('/week/' + addDays(monday, -7)) }, icon('left')),
    h('button', { class: 'btn outline', type: 'button', onclick: () => pages.go('/week') }, t('day.today')),
    h('button', { class: 'btn ghost icon-only', type: 'button', 'aria-label': t('week.next'), onclick: () => pages.go('/week/' + addDays(monday, 7)) }, icon('right')));
  return {
    title: `${t('week.title')} · ${dayLabel(monday, locale(), { day: 'numeric', month: 'short' })}`,
    body: h('div', { class: 'page stack' }, nav, status.el, ask, hintsRow(hints, true), family, h('div', { class: 'week' }, cols)),
  };
}
