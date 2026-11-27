/* Read in Google Tasks once, and sort what was read: proposals the person confirms. Nothing here writes to Google. */
import { t, hasKey, locale } from '/base/i18n.js';
import { h, icon, api, openDialog, confirmDialog, toast, field, switchField, formValues, showErrors, clearErrors, errorText, badge, notice, emptyState, ApiError } from '/base/base.js';
import { planTabs } from '/tasks.js';
import { dayLabel } from '/time.js';

export async function importPage(app) {
  const { pages } = app;
  const [state, ai, areas, pending] = await Promise.all([api('GET', '/api/tasks/import/state'), api('GET', '/api/ai/state'), api('GET', '/api/areas'), api('GET', '/api/tasks/import?limit=100')]);
  const rows = pending.items.filter((r) => r.state === 'new' || r.state === 'proposed');
  const counts = state.counts || {};

  const connect = state.connected && !state.hasPermission
    ? h('button', { class: 'btn primary', type: 'button', onclick: async () => {
        try { const r = await api('POST', '/api/tasks/import/start'); location.assign(r.url); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
      } }, icon('cloud'), t('import.allow'))
    : null;
  const read = state.hasPermission
    ? h('div', { class: 'stack s' }, switchField({ label: t('import.completed'), name: 'completed', checked: false }),
        h('button', { class: 'btn primary', type: 'button', onclick: async (ev) => {
          const done = ev.target.closest('.stack').querySelector('[name=completed]').checked;
          try { const r = await api('POST', '/api/tasks/import/run', { includeCompleted: done }); toast(t('import.read', { n: r.added }), { kind: 'ok' }); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
        } }, icon('download'), t('import.run')),
        h('button', { class: 'btn ghost', type: 'button', onclick: async () => {
          if (!await confirmDialog({ title: t('import.giveUpTitle'), text: t('import.giveUpText'), confirmLabel: t('import.giveUp') })) return;
          try { await api('POST', '/api/google/disconnect', { deleteOwnCalendar: false }); toast(t('import.gaveUp'), { kind: 'ok' }); location.hash = '#/settings'; } catch (e) { toast(errorText(e), { kind: 'danger' }); }
        } }, t('import.giveUp')))
    : null;

  const useAi = switchField({ label: t('import.useAi'), hint: ai.configured && ai.enabled ? t('import.useAiHint', { n: ai.limit - ai.usedToday }) : t('import.aiOff'), name: 'useAi', checked: false });
  const notes = switchField({ label: t('import.notes'), hint: t('import.notesHint'), name: 'notes', checked: false });
  if (!(ai.configured && ai.enabled)) { useAi.querySelector('input').disabled = true; notes.querySelector('input').disabled = true; }
  const propose = h('div', { class: 'stack s' }, useAi, notes, h('button', { class: 'btn outline', type: 'button', onclick: async (ev) => {
    const box = ev.target.closest('.stack');
    try {
      const r = await api('POST', '/api/tasks/import/propose', { useAi: box.querySelector('[name=useAi]').checked, includeNotes: box.querySelector('[name=notes]').checked });
      toast(r.ai && r.ai !== 'ok' ? t('import.aiNot.' + r.ai) : t('import.proposed', { n: r.proposed }), { kind: r.ai && r.ai !== 'ok' ? 'warn' : 'ok' }); pages.refresh();
    } catch (e) { toast(errorText(e), { kind: 'danger' }); }
  } }, icon('spark'), t('import.propose')));

  const list = rows.map((r) => {
    const sub = [r.listTitle, r.pAreaName ? t('import.area', { a: r.pAreaName }) : t('tasks.noArea'), `${r.pMinutes || 30} ${t('routine.min')}`, (r.pDueOn || r.dueOn) ? t('tasks.dueOn', { d: dayLabel(r.pDueOn || r.dueOn, locale()) }) : null].filter(Boolean).join(' · ');
    return h('li', null, h('div', { class: 'row' },
      h('div', { class: 'row-main' }, h('span', { class: 'row-title', text: r.title }), h('span', { class: 'row-sub', text: sub }), r.pReason ? h('span', { class: 'row-sub', text: r.pReason }) : null),
      r.pMadeBy ? badge(r.pMadeBy === 'ai' ? t('import.byAi') : t('import.byRules'), r.pMadeBy === 'ai' ? 'accent' : '') : null,
      h('button', { class: 'btn ghost icon-only', type: 'button', 'aria-label': t('import.accept'), onclick: () => acceptDialog(pages, r, areas) }, icon('check')),
      h('button', { class: 'btn ghost icon-only', type: 'button', 'aria-label': t('import.skip'), onclick: async () => {
        try { await api('POST', `/api/tasks/import/${r.id}/skip`); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
      } }, icon('x'))));
  });
  const acceptAll = rows.some((r) => r.state === 'proposed')
    ? h('button', { class: 'btn primary', type: 'button', onclick: async () => {
        try { const r = await api('POST', '/api/tasks/import/accept-all'); toast(t('import.acceptedAll', { n: r.made }), { kind: 'ok' }); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
      } }, icon('check-circle'), t('import.acceptAll'))
    : null;

  return {
    title: t('plan.title'),
    body: h('div', { class: 'page narrow stack l' }, planTabs('import'),
      h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('import.title') }), h('p', { class: 'muted', text: t('import.intro') }),
        !state.connected ? notice(t('import.needGoogle'), 'info') : null, connect, read,
        h('p', { class: 'muted', text: t('import.counts', { a: counts.new || 0, b: counts.proposed || 0, c: counts.accepted || 0, d: counts.skipped || 0 }) })),
      rows.length ? h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('import.sort') }), h('p', { class: 'muted', text: t('import.sortHint') }), propose, acceptAll, h('ul', { class: 'list lines' }, list))
        : emptyState({ icon: 'inbox', title: t('import.emptyTitle'), text: t('import.emptyText') })),
  };
}

function acceptDialog(pages, r, areas) {
  const form = h('form', { class: 'form stack' },
    field({ label: t('tasks.field.title'), name: 'title', value: r.title, maxlength: 200, required: true, autocomplete: 'off' }),
    h('div', { class: 'cluster' },
      field({ label: t('tasks.field.minutes'), name: 'minutes', type: 'number', value: String(r.pMinutes || 30), min: 5, max: 600, inputmode: 'numeric' }),
      field({ label: t('tasks.field.due'), name: 'dueOn', type: 'date', value: r.pDueOn || r.dueOn || '' })),
    field({ label: t('tasks.field.area'), name: 'areaName', value: r.pAreaName || '', hint: t('import.areaHint'), maxlength: 50, autocomplete: 'off', list: 'area-names' }),
    h('datalist', { id: 'area-names' }, areas.map((a) => h('option', { value: a.name }))));
  const dialog = openDialog({ title: t('import.acceptTitle'), body: form, actions: [{ label: t('common.cancel'), kind: 'ghost' }, { label: t('import.accept'), kind: 'primary', run: async () => {
    clearErrors(form);
    const v = formValues(form);
    try { await api('POST', `/api/tasks/import/${r.id}/accept`, { title: v.title, minutes: Number(v.minutes), dueOn: v.dueOn || null, areaName: v.areaName || null, priority: r.pPriority || 2 }); }
    catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); return false; }
    toast(t('import.acceptedOne'), { kind: 'ok' }); pages.refresh();
  } }] });
  form.addEventListener('keydown', (ev) => { if (ev.key === 'Enter' && ev.target.tagName === 'INPUT') { ev.preventDefault(); dialog.el.querySelector('.dialog-foot .btn.primary').click(); } });
}

/** The AI, for a person (the switch) and for the administrator (the hub's gateway, the key is write-only). */
export async function aiCard(me) {
  const ai = await api('GET', '/api/ai/state');
  const isAdmin = me.roles.includes('admin');
  const sw = switchField({ label: t('ai.enable'), hint: t('ai.enableHint'), name: 'enabled', checked: ai.enabled, onchange: async (e) => {
    try { await api('PUT', '/api/ai/enabled', { enabled: e.target.checked }); toast(t('cal.saved'), { kind: 'ok' }); } catch (err) { toast(errorText(err), { kind: 'danger' }); }
  } });
  sw.classList.remove('reverse');
  const parts = [h('h2', { class: 'card-title', text: t('ai.title') }), h('p', { class: 'muted', text: t('ai.intro') }), ai.configured ? sw : notice(t('ai.off'), 'info')];
  if (isAdmin) {
    const form = h('form', { class: 'form stack' },
      field({ label: t('ai.url'), name: 'url', value: ai.host ? 'https://' + ai.host : '', hint: t('ai.urlHint'), maxlength: 200, autocomplete: 'off' }),
      field({ label: t('ai.key'), name: 'key', type: 'password', hint: t('ai.keyHint'), maxlength: 300, autocomplete: 'off' }),
      h('button', { class: 'btn primary', type: 'submit' }, t('common.save')));
    form.addEventListener('submit', async (ev) => {
      ev.preventDefault(); clearErrors(form);
      try { await api('PUT', '/api/ai/gateway', formValues(form)); toast(t('cal.saved'), { kind: 'ok' }); location.reload(); } catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); }
    });
    parts.push(h('h3', { text: t('ai.gateway') }), form);
  }
  return h('section', { class: 'card stack' }, parts);
}
