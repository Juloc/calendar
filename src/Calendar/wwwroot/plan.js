/* The plan: what did not fit, and the routines (what to do, how long, how often, when it fits). */
import { t, hasKey, fmtDay, locale } from '/base/i18n.js';
import { h, icon, api, openDialog, confirmDialog, toast, field, switchField, formValues, showErrors, clearErrors, errorText, badge, notice, emptyState, ApiError } from '/base/base.js';
import { dayLabel } from '/time.js';
import { planTabs } from '/tasks.js';

const DAYS = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'];

function whenText(r) {
  const n = DAYS.filter((_, i) => r.daysOfWeek & (1 << i));
  const days = n.length === 7 ? t('routine.everyDay') : n.map((d) => t('dow.' + d)).join(', ');
  const times = r.kind === 'break' ? t('routine.afterWork', { n: r.afterWorkMinutes }) : (r.perPeriod === 'week' ? t('routine.perWeek', { n: r.times }) : (r.times > 1 ? t('routine.perDay', { n: r.times }) : days));
  return `${r.minutes} ${t('routine.min')} · ${times}${r.perPeriod === 'week' && r.kind !== 'break' ? ' · ' + days : ''} · ${r.windowFrom}–${r.windowTo}${r.flexible ? '' : ' · ' + t('routine.fixed')}`;
}

export async function planPage(app) {
  const { pages, zone } = app;
  const [routines, state] = await Promise.all([api('GET', '/api/routines'), api('GET', '/api/plan/state')]);

  const runNow = h('button', { class: 'btn primary', type: 'button', onclick: async () => {
    try {
      const r = await api('POST', '/api/plan/run');
      toast(r.created + r.moved + r.removed === 0 ? t('plan.nothingNew') : t('plan.done', { c: r.created, m: r.moved, r: r.removed }), { kind: 'ok' });
      pages.refresh();
    } catch (e) { toast(errorText(e), { kind: 'danger' }); }
  } }, icon('refresh'), t('plan.run'));

  const unplaced = state.unplaced.length
    ? h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('plan.unplaced') }), h('p', { class: 'muted', text: t('plan.unplacedHint') }),
        h('ul', { class: 'list lines' }, state.unplaced.map((u) => h('li', null, h('div', { class: 'row' },
          h('div', { class: 'row-main' }, h('span', { class: 'row-title', text: u.title }),
            h('span', { class: 'row-sub', text: (u.week ? t('plan.weekOf', { d: dayLabel(u.day, locale()) }) : dayLabel(u.day, locale())) + ' · ' + (hasKey('plan.why.' + u.reason) ? t('plan.why.' + u.reason) : u.reason) })),
          badge(t('plan.notPlaced'), 'warn'))))))
    : null;

  const rows = routines.map(({ routine: r, stats: s }) => {
    const toggle = h('button', { class: 'btn ghost icon-only', type: 'button', 'aria-label': r.active ? t('routine.pause') : t('routine.resume'), onclick: async () => {
      try { await api('PUT', '/api/routines/' + r.id, { ...r, active: !r.active }); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
    } }, icon(r.active ? 'power' : 'check-circle'));
    const stat = s.weekTotal || s.monthTotal
      ? t('routine.stats', { wt: s.weekTotal, wd: s.weekDone, ws: s.weekSkipped, mt: s.monthTotal, md: s.monthDone })
      : t('routine.noStats');
    const often = s.monthSkipped >= 3 && s.monthSkipped * 2 >= s.monthTotal ? h('p', { class: 'muted', text: t('routine.oftenSkipped') }) : null;
    return h('li', null, h('div', { class: 'row' },
      h('button', { class: 'row-main linklike', type: 'button', onclick: () => routineDialog(pages, r) },
        h('span', { class: 'row-title', text: r.title + (r.active ? '' : ' (' + t('routine.paused') + ')') }), h('span', { class: 'row-sub', text: whenText(r) }), h('span', { class: 'row-sub', text: stat }), often),
      toggle));
  });
  const routinesCard = h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('routine.title') }), h('p', { class: 'muted', text: t('routine.intro') }),
    rows.length ? h('ul', { class: 'list lines' }, rows) : emptyState({ icon: 'clock', title: t('routine.emptyTitle'), text: t('routine.emptyText') }),
    h('button', { class: 'btn outline', type: 'button', onclick: () => routineDialog(pages, null) }, icon('plus'), t('routine.add')));

  return {
    title: t('plan.title'),
    actions: [runNow],
    body: h('div', { class: 'page narrow stack l' }, planTabs('routines'), state.waiting ? notice(t('plan.waiting'), 'info') : null, unplaced, routinesCard),
  };
}

function routineDialog(pages, r) {
  const v = r || { title: '', kind: 'routine', minutes: 30, perPeriod: 'day', times: 1, daysOfWeek: 127, windowFrom: '12:00', windowTo: '18:00', flexible: true, minGapMinutes: 0, afterWorkMinutes: 90, priority: 2, active: true, startsOn: null, endsOn: null };
  const dayBoxes = DAYS.map((d, i) => {
    const box = h('input', { type: 'checkbox', name: 'dow' + i }); box.checked = !!(v.daysOfWeek & (1 << i));
    return h('label', { class: 'chip' }, box, h('span', { text: t('dow.' + d) }));
  });
  const form = h('form', { class: 'form stack' },
    field({ label: t('routine.field.title'), name: 'title', value: v.title, maxlength: 100, required: true, autocomplete: 'off' }),
    field({ label: t('routine.field.kind'), name: 'kind', type: 'select', value: v.kind, options: [['routine', t('routine.kind.routine')], ['break', t('routine.kind.break')]] }),
    h('div', { class: 'cluster' },
      field({ label: t('routine.field.minutes'), name: 'minutes', type: 'number', value: String(v.minutes), min: 5, max: 480, inputmode: 'numeric' }),
      field({ label: t('routine.field.afterWork'), name: 'afterWorkMinutes', type: 'number', value: String(v.afterWorkMinutes || 90), hint: t('routine.field.afterWorkHint'), min: 15, max: 480, inputmode: 'numeric' })),
    h('div', { class: 'cluster' },
      field({ label: t('routine.field.per'), name: 'perPeriod', type: 'select', value: v.perPeriod, options: [['day', t('routine.per.day')], ['week', t('routine.per.week')]] }),
      field({ label: t('routine.field.times'), name: 'times', type: 'number', value: String(v.times), min: 1, max: 14, inputmode: 'numeric' })),
    h('div', { class: 'stack s' }, h('span', { class: 'field-label', text: t('routine.field.days') }), h('div', { class: 'chips' }, dayBoxes)),
    h('div', { class: 'cluster' },
      field({ label: t('routine.field.from'), name: 'windowFrom', type: 'time', value: v.windowFrom }),
      field({ label: t('routine.field.to'), name: 'windowTo', type: 'time', value: v.windowTo, hint: t('routine.field.toHint') })),
    switchField({ label: t('routine.field.flexible'), hint: t('routine.field.flexibleHint'), name: 'flexible', checked: v.flexible }),
    h('div', { class: 'cluster' },
      field({ label: t('routine.field.gap'), name: 'minGapMinutes', type: 'number', value: String(v.minGapMinutes), min: 0, max: 240, inputmode: 'numeric' }),
      field({ label: t('routine.field.priority'), name: 'priority', type: 'select', value: String(v.priority), options: [['1', t('routine.priority.1')], ['2', t('routine.priority.2')], ['3', t('routine.priority.3')]] })),
    h('div', { class: 'cluster' },
      field({ label: t('routine.field.starts'), name: 'startsOn', type: 'date', value: v.startsOn || '' }),
      field({ label: t('routine.field.ends'), name: 'endsOn', type: 'date', value: v.endsOn || '' })),
    switchField({ label: t('routine.field.active'), name: 'active', checked: v.active }));
  // a break has "after how long", a routine has "how often"
  const show = () => {
    const isBreak = form.querySelector('[name=kind]').value === 'break';
    for (const n of ['afterWorkMinutes']) form.querySelector(`[data-field=${n}]`).hidden = !isBreak;
    for (const n of ['perPeriod', 'times', 'minGapMinutes']) form.querySelector(`[data-field=${n}]`).hidden = isBreak;
  };
  form.querySelector('[name=kind]').addEventListener('change', show);
  show();
  const body = () => {
    const f = formValues(form);
    return {
      title: f.title, kind: f.kind, minutes: Number(f.minutes), perPeriod: f.perPeriod, times: Number(f.times),
      daysOfWeek: DAYS.reduce((m, _, i) => m | (f['dow' + i] ? 1 << i : 0), 0), windowFrom: f.windowFrom, windowTo: f.windowTo, flexible: f.flexible, minGapMinutes: Number(f.minGapMinutes),
      afterWorkMinutes: f.kind === 'break' ? Number(f.afterWorkMinutes) : null, priority: Number(f.priority), active: f.active, startsOn: f.startsOn || null, endsOn: f.endsOn || null,
    };
  };
  const actions = [{ label: t('common.cancel'), kind: 'ghost' }];
  if (r) actions.push({ label: t('common.delete'), kind: 'ghost', run: async () => {
    setTimeout(async () => {
      if (!await confirmDialog({ title: t('routine.deleteTitle'), text: t('routine.deleteText', { title: r.title }), confirmLabel: t('common.delete'), danger: true })) return;
      try { await api('DELETE', '/api/routines/' + r.id); toast(t('routine.deleted'), { kind: 'ok' }); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
    }, 0);
  } });
  actions.push({ label: t('common.save'), kind: 'primary', run: async () => {
    clearErrors(form);
    try { await api(r ? 'PUT' : 'POST', r ? '/api/routines/' + r.id : '/api/routines', body()); }
    catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); return false; }
    toast(t('routine.saved'), { kind: 'ok' }); pages.refresh();
  } });
  const dialog = openDialog({ title: r ? t('routine.edit') : t('routine.add'), body: form, actions, wide: true });
  form.addEventListener('keydown', (ev) => { if (ev.key === 'Enter' && ev.target.tagName === 'INPUT' && ev.target.type !== 'checkbox') { ev.preventDefault(); dialog.el.querySelector('.dialog-foot .btn.primary').click(); } });
}
