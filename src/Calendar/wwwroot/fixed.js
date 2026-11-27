/* Fixed dates of everyday life (milestone 2): subscription links and birthdays. They are shown in the day and week view and never copied into Google. */
import { t, hasKey, fmtAgo, locale } from '/base/i18n.js';
import { h, icon, api, openDialog, confirmDialog, toast, field, formValues, showErrors, clearErrors, errorText, badge, ApiError } from '/base/base.js';

function errorLabel(code) { return hasKey('err.fixed.' + code) ? t('err.fixed.' + code) : t('err.failed'); }

export async function fixedCard(pages) {
  const sources = await api('GET', '/api/fixed/sources');
  const rows = sources.map((s) => {
    const refresh = h('button', { class: 'btn ghost icon-only', type: 'button', 'aria-label': t('fixed.refresh'), onclick: async () => {
      try { const r = await api('POST', `/api/fixed/sources/${s.id}/refresh`); toast(r.error ? errorLabel(r.error) : t('fixed.refreshed'), { kind: r.error ? 'danger' : 'ok' }); pages.refresh(); }
      catch (e) { toast(errorText(e), { kind: 'danger' }); }
    } }, icon('refresh'));
    const remove = h('button', { class: 'btn ghost icon-only danger', type: 'button', 'aria-label': t('common.delete'), onclick: async () => {
      if (!await confirmDialog({ title: t('fixed.removeTitle'), text: t('fixed.removeText', { title: s.title }), confirmLabel: t('common.delete'), danger: true })) return;
      try { await api('DELETE', '/api/fixed/sources/' + s.id); toast(t('fixed.removed'), { kind: 'ok' }); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
    } }, icon('trash'));
    return h('li', null, h('div', { class: 'row' },
      h('div', { class: 'row-main' }, h('span', { class: 'row-title', text: s.title }),
        h('span', { class: 'row-sub', text: s.host + ' · ' + t('fixed.entries', { n: s.entries }) + (s.fetchedAt ? ' · ' + t('fixed.fetched', { when: fmtAgo(s.fetchedAt) }) : '') })),
      s.error ? badge(errorLabel(s.error), 'warn') : null, refresh, remove));
  });
  const add = h('button', { class: 'btn outline', type: 'button', onclick: () => addDialog(pages) }, icon('plus'), t('fixed.add'));
  return h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('fixed.title') }), h('p', { class: 'muted', text: t('fixed.intro') }),
    rows.length ? h('ul', { class: 'list lines' }, rows) : h('p', { class: 'muted', text: t('fixed.empty') }), add);
}

function addDialog(pages) {
  const form = h('form', { class: 'form stack' },
    field({ label: t('fixed.field.title'), name: 'title', maxlength: 100, required: true, autocomplete: 'off' }),
    field({ label: t('fixed.field.url'), name: 'url', type: 'url', hint: t('fixed.field.urlHint'), maxlength: 2000, required: true, autocomplete: 'off' }));
  const dialog = openDialog({ title: t('fixed.add'), body: form, actions: [
    { label: t('common.cancel'), kind: 'ghost' },
    { label: t('fixed.addButton'), kind: 'primary', run: async () => {
      clearErrors(form);
      try { await api('POST', '/api/fixed/sources', formValues(form)); }
      catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); return false; }
      toast(t('fixed.added'), { kind: 'ok' }); pages.refresh();
    } }] });
  // Enter in a field saves (a form with several fields and no submit button would not submit by itself)
  form.addEventListener('keydown', (ev) => { if (ev.key === 'Enter' && ev.target.tagName === 'INPUT') { ev.preventDefault(); dialog.el.querySelector('.dialog-foot .btn.primary').click(); } });
}

/** For the administrator: the addresses and names of this installation itself. A link may not lead there (see OwnAddresses). */
export function ownAddressesCard() {
  const box = field({ label: t('own.field'), name: 'own', type: 'textarea', rows: 3, hint: t('own.hint'), spellcheck: 'false', autocapitalize: 'none' });
  const form = h('form', { class: 'form stack' }, box, h('button', { class: 'btn primary', type: 'submit' }, t('common.save')));
  api('GET', '/api/instance-settings').then((r) => { box.querySelector('textarea').value = (r.settings['fixed.ownAddresses'] || []).join('\n'); }).catch(() => {});
  form.addEventListener('submit', async (ev) => {
    ev.preventDefault(); clearErrors(form);
    const list = form.querySelector('textarea').value.split(/[\s,]+/).filter(Boolean);
    try {
      if (list.length) await api('PUT', '/api/instance-settings/fixed.ownAddresses', { value: list }); else await api('DELETE', '/api/instance-settings/fixed.ownAddresses');
      toast(t('common.saved'), { kind: 'ok' });
    } catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); }
  });
  return h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('own.title') }), h('p', { class: 'muted', text: t('own.intro') }), form);
}

export async function birthdaysCard(pages) {
  const list = await api('GET', '/api/fixed/birthdays');
  const rows = list.map((b) => h('li', null, h('div', { class: 'row' },
    h('button', { class: 'row-main linklike', type: 'button', onclick: () => birthdayDialog(pages, b) },
      h('span', { class: 'row-title', text: b.name }), h('span', { class: 'row-sub', text: dayText(b) })),
    h('span', { class: 'row-end' }, icon('edit')))));
  const add = h('button', { class: 'btn outline', type: 'button', onclick: () => birthdayDialog(pages, null) }, icon('plus'), t('bd.add'));
  return h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('bd.title') }), h('p', { class: 'muted', text: t('bd.intro') }),
    rows.length ? h('ul', { class: 'list lines' }, rows) : h('p', { class: 'muted', text: t('bd.empty') }), add);
}

function dayText(b) {
  const d = new Date(Date.UTC(2000, b.month - 1, b.day, 12)).toLocaleDateString(locale(), { day: 'numeric', month: 'long', timeZone: 'UTC' });
  return b.year ? `${d} ${b.year}` : d;
}

function birthdayDialog(pages, b) {
  const months = Array.from({ length: 12 }, (_, i) => [String(i + 1), new Date(Date.UTC(2000, i, 1, 12)).toLocaleDateString(locale(), { month: 'long', timeZone: 'UTC' })]);
  const form = h('form', { class: 'form stack' },
    field({ label: t('bd.name'), name: 'name', value: b ? b.name : '', maxlength: 100, required: true, autocomplete: 'off' }),
    h('div', { class: 'cluster' },
      field({ label: t('bd.day'), name: 'day', type: 'number', value: b ? String(b.day) : '', min: 1, max: 31, required: true, inputmode: 'numeric' }),
      field({ label: t('bd.month'), name: 'month', type: 'select', value: String(b ? b.month : new Date().getMonth() + 1), options: months }),
      field({ label: t('bd.year'), name: 'year', type: 'number', value: b && b.year ? String(b.year) : '', hint: t('bd.yearHint'), min: 1900, max: 2100, inputmode: 'numeric' })));
  const body = (v) => ({ name: v.name, day: Number(v.day), month: Number(v.month), year: v.year ? Number(v.year) : null });
  const actions = [{ label: t('common.cancel'), kind: 'ghost' }];
  if (b) actions.push({ label: t('common.delete'), kind: 'ghost', run: async () => {
    try { await api('DELETE', '/api/fixed/birthdays/' + b.id); toast(t('bd.deleted'), { kind: 'ok' }); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
  } });
  actions.push({ label: t('common.save'), kind: 'primary', run: async () => {
    clearErrors(form);
    try { await api(b ? 'PUT' : 'POST', b ? '/api/fixed/birthdays/' + b.id : '/api/fixed/birthdays', body(formValues(form))); }
    catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); return false; }
    toast(t('bd.saved'), { kind: 'ok' }); pages.refresh();
  } });
  const dialog = openDialog({ title: b ? t('bd.edit') : t('bd.add'), body: form, actions });
  // Enter in a field saves (a form with several fields and no submit button would not submit by itself)
  form.addEventListener('keydown', (ev) => { if (ev.key === 'Enter' && ev.target.tagName === 'INPUT') { ev.preventDefault(); dialog.el.querySelector('.dialog-foot .btn.primary').click(); } });
}
