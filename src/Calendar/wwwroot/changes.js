/* The changes of the planner: every run with what it did and why, and one tap to take a run back. */
import { t, hasKey, fmtDate, fmtAgo } from '/base/i18n.js';
import { h, icon, api, confirmDialog, toast, errorText, badge, emptyState } from '/base/base.js';
import { local, hhmm } from '/time.js';

const reasonText = (r) => (hasKey('change.reason.' + r) ? t('change.reason.' + r) : r);

function span(app, x) {
  if (!x) return '';
  const a = local(new Date(x.start).getTime(), app.zone), b = local(new Date(x.end).getTime(), app.zone);
  return `${a.ymd} ${hhmm(a.minutes)}–${hhmm(b.minutes)}`;
}

export async function changesPage(app) {
  const runs = await api('GET', '/api/plan/runs');
  const rows = runs.map((r) => h('li', null, h('a', { class: 'row', href: '#/changes/' + r.id },
    h('div', { class: 'row-main' },
      h('span', { class: 'row-title', text: t('change.by.' + r.by) + ' · ' + fmtAgo(r.createdAt) }),
      h('span', { class: 'row-sub', text: t('change.counts', { c: r.summary.created, m: r.summary.moved, r: r.summary.removed }) })),
    r.undoneAt ? badge(t('change.undone'), '') : null, h('span', { class: 'row-end' }, icon('right')))));
  return {
    title: t('change.title'),
    body: h('div', { class: 'page narrow stack' }, h('p', { class: 'muted', text: t('change.intro') }),
      rows.length ? h('ul', { class: 'list lines card flush' }, rows) : emptyState({ icon: 'list', title: t('change.emptyTitle'), text: t('change.emptyText') })),
  };
}

export async function runPage(app, id) {
  const { run, changes } = await api('GET', '/api/plan/runs/' + id);
  const undo = h('button', { class: 'btn outline danger', type: 'button', disabled: !!run.undoneAt, onclick: async () => {
    if (!await confirmDialog({ title: t('change.undoTitle'), text: t('change.undoText'), confirmLabel: t('change.undo'), danger: true })) return;
    try {
      const r = await api('POST', `/api/plan/runs/${id}/undo`);
      toast(r.kept ? t('change.undoneSome', { n: r.undone, k: r.kept }) : t('change.undoneAll', { n: r.undone }), { kind: 'ok' });
      app.pages.refresh();
    } catch (e) { toast(errorText(e), { kind: 'danger' }); }
  } }, icon('refresh'), t('change.undo'));
  const rows = changes.map((c) => {
    const x = c.after || c.before;
    return h('li', null, h('div', { class: 'row' }, h('div', { class: 'row-main' },
      h('span', { class: 'row-title', text: (x && x.title) || '' }),
      h('span', { class: 'row-sub', text: t('change.action.' + c.action) + ': ' + (c.action === 'move' ? span(app, c.before) + ' → ' + span(app, c.after) : span(app, x)) }),
      h('span', { class: 'row-sub', text: reasonText(c.reason) })),
      c.undone ? badge(t('change.undone'), '') : null));
  });
  return {
    title: t('change.by.' + run.by) + ' · ' + fmtDate(run.createdAt), back: '#/changes',
    actions: [undo],
    body: h('div', { class: 'page narrow stack' }, run.undoneAt ? h('p', { class: 'muted', text: t('change.wasUndone') }) : null, h('ul', { class: 'list lines card flush' }, rows)),
  };
}
