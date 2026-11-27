/* The inbox: tasks with a size, an area and maybe a due date; and the areas. Tasks are laid into free time as blocks by the planner. */
import { t, hasKey, locale } from '/base/i18n.js';
import { h, icon, api, openDialog, confirmDialog, toast, field, switchField, formValues, showErrors, clearErrors, errorText, badge, emptyState, copyText, ApiError } from '/base/base.js';
import { dayLabel } from '/time.js';

const FILTERS = [['', 'tasks.filter.all'], ['soon', 'tasks.filter.soon'], ['none', 'tasks.filter.nodue'], ['noarea', 'tasks.filter.noarea']];

/** The two places inside the plan: routines and tasks. */
export function planTabs(active) {
  return h('div', { class: 'chips' }, [['/plan', 'plan.tab.routines', 'routines'], ['/plan/tasks', 'plan.tab.tasks', 'tasks'], ['/plan/import', 'plan.tab.import', 'import']].map(([href, key, id]) =>
    h('a', { class: 'chip' + (id === active ? ' on' : ''), href: '#' + href, text: t(key) })));
}

export async function tasksPage(app, filter = '') {
  const { pages } = app;
  const areas = await api('GET', '/api/areas');
  const byId = Object.fromEntries(areas.map((a) => [a.id, a]));
  const q = filter === 'soon' ? '&due=soon' : filter === 'none' ? '&due=none' : filter === 'noarea' ? '&area=none' : '';
  const page = await api('GET', '/api/tasks?state=open&limit=100' + q);

  const quick = h('form', { class: 'form stack' },
    field({ label: t('tasks.field.title'), name: 'title', maxlength: 200, required: true, autocomplete: 'off' }),
    h('div', { class: 'cluster' },
      field({ label: t('tasks.field.minutes'), name: 'minutes', type: 'number', value: '30', min: 5, max: 600, inputmode: 'numeric' }),
      field({ label: t('tasks.field.due'), name: 'dueOn', type: 'date' })),
    h('button', { class: 'btn primary', type: 'submit' }, icon('plus'), t('tasks.add')));
  quick.addEventListener('submit', async (ev) => {
    ev.preventDefault(); clearErrors(quick);
    const v = formValues(quick);
    try { await api('POST', '/api/tasks', { title: v.title, minutes: Number(v.minutes), dueOn: v.dueOn || null }); toast(t('tasks.added'), { kind: 'ok' }); pages.refresh(); }
    catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(quick, e); }
  });

  const rows = page.items.map((task) => {
    const area = task.areaId ? byId[task.areaId] : null;
    const tick = h('button', { class: 'tick', type: 'button', 'aria-label': t('tasks.markDone'), onclick: async (ev) => {
      ev.stopPropagation();
      try { await api('POST', `/api/tasks/${task.id}/state`, { state: 'done' }); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
    } }, icon('circle'));
    return h('li', null, h('div', { class: 'row item' }, tick,
      h('button', { class: 'row-main linklike', type: 'button', onclick: () => taskDialog(pages, task, areas) },
        h('span', { class: 'row-title', text: task.title }),
        h('span', { class: 'row-sub', text: `${task.minutes} ${t('routine.min')}` + (task.dueOn ? ' · ' + t('tasks.dueOn', { d: dayLabel(task.dueOn, locale()) }) : '') + (task.minutesDone ? ' · ' + t('tasks.done', { n: task.minutesDone }) : '') + (task.sourceApp ? ' · ' + t('tasks.fromApp', { app: task.sourceApp }) : '') })),
      area ? badge(area.name, 'accent') : null));
  });

  return {
    title: t('plan.title'),
    body: h('div', { class: 'page narrow stack l' }, planTabs('tasks'),
      h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('tasks.new') }), quick),
      h('div', { class: 'chips' }, FILTERS.map(([id, key]) => h('a', { class: 'chip' + (id === filter ? ' on' : ''), href: '#/plan/tasks' + (id ? '/' + id : ''), text: t(key) }))),
      rows.length ? h('ul', { class: 'list lines card flush' }, rows) : emptyState({ icon: 'inbox', title: t('tasks.emptyTitle'), text: t('tasks.emptyText') }),
      page.next ? h('p', { class: 'muted', text: t('tasks.more') }) : null),
  };
}

function taskDialog(pages, task, areas) {
  const form = h('form', { class: 'form stack' },
    field({ label: t('tasks.field.title'), name: 'title', value: task.title, maxlength: 200, required: true, autocomplete: 'off' }),
    h('div', { class: 'cluster' },
      field({ label: t('tasks.field.minutes'), name: 'minutes', type: 'number', value: String(task.minutes), min: 5, max: 600, inputmode: 'numeric' }),
      field({ label: t('tasks.field.due'), name: 'dueOn', type: 'date', value: task.dueOn || '' })),
    field({ label: t('tasks.field.area'), name: 'areaId', type: 'select', value: task.areaId || '', options: [['', t('tasks.noArea')], ...areas.map((a) => [a.id, a.name])] }),
    field({ label: t('routine.field.priority'), name: 'priority', type: 'select', value: String(task.priority), options: [['1', t('routine.priority.1')], ['2', t('routine.priority.2')], ['3', t('routine.priority.3')]] }),
    switchField({ label: t('tasks.field.split'), hint: t('tasks.field.splitHint'), name: 'splittable', checked: task.splittable }),
    field({ label: t('tasks.field.note'), name: 'note', type: 'textarea', value: task.note, maxlength: 4000, hint: t('tasks.field.noteHint') }));
  const actions = [{ label: t('common.cancel'), kind: 'ghost' }, { label: t('tasks.drop'), kind: 'ghost', run: async () => {
    try { await api('POST', `/api/tasks/${task.id}/state`, { state: 'dropped' }); toast(t('tasks.dropped'), { kind: 'ok' }); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
  } }, { label: t('common.save'), kind: 'primary', run: async () => {
    clearErrors(form);
    const v = formValues(form);
    try { await api('PUT', '/api/tasks/' + task.id, { title: v.title, minutes: Number(v.minutes), dueOn: v.dueOn || null, areaId: v.areaId || null, priority: Number(v.priority), splittable: v.splittable, note: v.note }); }
    catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); return false; }
    toast(t('tasks.saved'), { kind: 'ok' }); pages.refresh();
  } }];
  openDialog({ title: t('tasks.edit'), body: form, actions });
}

export async function areasCard(pages) {
  const areas = await api('GET', '/api/areas');
  const rows = areas.map((a) => h('li', null, h('div', { class: 'row' },
    h('button', { class: 'row-main linklike', type: 'button', onclick: () => areaDialog(pages, a) }, h('span', { class: 'row-title', text: a.name })), h('span', { class: 'row-end' }, icon('edit')))));
  return h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('areas.title') }), h('p', { class: 'muted', text: t('areas.intro') }),
    rows.length ? h('ul', { class: 'list lines' }, rows) : h('p', { class: 'muted', text: t('areas.empty') }),
    h('button', { class: 'btn outline', type: 'button', onclick: () => areaDialog(pages, null) }, icon('plus'), t('areas.add')));
}

function areaDialog(pages, a) {
  const form = h('form', { class: 'form stack' }, field({ label: t('areas.name'), name: 'name', value: a ? a.name : '', maxlength: 50, required: true, autocomplete: 'off' }));
  const actions = [{ label: t('common.cancel'), kind: 'ghost' }];
  if (a) actions.push({ label: t('common.delete'), kind: 'ghost', run: async () => {
    try { await api('DELETE', '/api/areas/' + a.id); toast(t('areas.deleted'), { kind: 'ok' }); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
  } });
  actions.push({ label: t('common.save'), kind: 'primary', run: async () => {
    clearErrors(form);
    try { await api(a ? 'PUT' : 'POST', a ? '/api/areas/' + a.id : '/api/areas', { name: formValues(form).name, hue: a ? a.hue : 200 }); }
    catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); return false; }
    toast(t('areas.saved'), { kind: 'ok' }); pages.refresh();
  } });
  const dialog = openDialog({ title: a ? t('areas.edit') : t('areas.add'), body: form, actions });
  form.addEventListener('keydown', (ev) => { if (ev.key === 'Enter' && ev.target.tagName === 'INPUT') { ev.preventDefault(); dialog.el.querySelector('.dialog-foot .btn.primary').click(); } });
}

/** Access for other apps: a key per app (shown once), what it sent last, one tap to remove an app with everything it sent. */
export async function appKeysCard(pages) {
  const keys = await api('GET', '/api/app-keys');
  const rows = keys.map((k) => h('li', null, h('div', { class: 'row' },
    h('div', { class: 'row-main' }, h('span', { class: 'row-title', text: k.app }), h('span', { class: 'row-sub', text: k.lastUsedAt ? t('keys.lastUsed', { when: new Date(k.lastUsedAt).toLocaleString(locale()) }) + ' · ' + t('keys.calls', { n: k.callsToday }) : t('keys.never') })),
    h('button', { class: 'btn ghost icon-only danger', type: 'button', 'aria-label': t('common.delete'), onclick: () => removeKeyDialog(pages, k) }, icon('trash')))));
  return h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('keys.title' ) }), h('p', { class: 'muted', text: t('keys.intro') }),
    rows.length ? h('ul', { class: 'list lines' }, rows) : h('p', { class: 'muted', text: t('keys.empty') }),
    h('button', { class: 'btn outline', type: 'button', onclick: () => newKeyDialog(pages) }, icon('plus'), t('keys.add')));
}

function newKeyDialog(pages) {
  const form = h('form', { class: 'form stack' }, field({ label: t('keys.app'), name: 'app', hint: t('keys.appHint'), maxlength: 31, required: true, autocomplete: 'off', autocapitalize: 'none' }));
  const dialog = openDialog({ title: t('keys.add'), body: form, actions: [{ label: t('common.cancel'), kind: 'ghost' }, { label: t('keys.make'), kind: 'primary', run: async () => {
    clearErrors(form);
    let r;
    try { r = await api('POST', '/api/app-keys', { app: formValues(form).app }); } catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); return false; }
    setTimeout(() => showKey(pages, r), 0);
  } }] });
  form.addEventListener('keydown', (ev) => { if (ev.key === 'Enter' && ev.target.tagName === 'INPUT') { ev.preventDefault(); dialog.el.querySelector('.dialog-foot .btn.primary').click(); } });
}

function showKey(pages, r) {
  const code = h('code', { class: 'mono', text: r.key });
  openDialog({ title: t('keys.shown'), body: h('div', { class: 'stack' }, h('p', { class: 'muted', text: t('keys.shownHint', { app: r.app }) }), code,
    h('button', { class: 'btn outline', type: 'button', onclick: () => copyText(r.key).then(() => toast(t('common.copied'), { kind: 'ok' })) }, icon('copy'), t('common.copy'))),
    actions: [{ label: t('keys.done'), kind: 'primary' }], onClose: () => pages.refresh() });
}

function removeKeyDialog(pages, k) {
  const form = h('form', { class: 'form stack' }, h('p', { class: 'muted', text: t('keys.removeText', { app: k.app }) }), switchField({ label: t('keys.withData'), hint: t('keys.withDataHint'), name: 'withData', checked: false }));
  openDialog({ title: t('keys.removeTitle'), body: form, actions: [{ label: t('common.cancel'), kind: 'ghost' }, { label: t('common.delete'), kind: 'danger', run: async () => {
    try { await api('DELETE', `/api/app-keys/${k.id}?withData=${formValues(form).withData}`); toast(t('keys.removed'), { kind: 'ok' }); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
  } }] });
}
