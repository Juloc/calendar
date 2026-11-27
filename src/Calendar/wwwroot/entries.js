/* What day and week share: loading entries, the entry dialog, the notices of edits Google replaced, the sync line. */
import { t, locale, fmtDate } from '/base/i18n.js';
import { h, icon, api, openDialog, confirmDialog, toast, field, switchField, formValues, showErrors, clearErrors, notice, badge, errorText, ApiError } from '/base/base.js';
import { dayRange, local, hhmm, parseHhmm, zonedToUtc, dayLabel } from '/time.js';

/** Entries of a range of local days, mine and (if asked) the family's busy times. */
export async function loadRange(fromYmd, toYmdExclusive, zone, family) {
  const from = dayRange(fromYmd, zone)[0], to = dayRange(toYmdExclusive, zone)[0];
  const r = await api('GET', `/api/entries?from=${encodeURIComponent(new Date(from).toISOString())}&to=${encodeURIComponent(new Date(to).toISOString())}` + (family ? '&scope=family' : ''));
  return [...r.mine, ...r.family];
}

/** The local day(s) of an entry that fall into [ymd]: minutes since midnight, clipped to the day. */
export function spanOnDay(e, ymd, zone) {
  const [s, en] = dayRange(ymd, zone);
  const a = Math.max(new Date(e.start).getTime(), s), b = Math.min(new Date(e.end).getTime(), en);
  if (b <= a) return null;
  return { from: Math.round((a - s) / 60000), to: Math.round((b - s) / 60000) };
}

export const kindOf = (e) => (e.origin === 'family' ? 'family' : e.origin === 'fixed' ? (e.kind === 'birthday' ? 'birthday' : 'fixed') : e.origin === 'routine' ? (e.kind === 'break' ? 'break' : 'routine') : e.origin === 'task' ? 'task' : e.readonly ? 'read' : 'own');
/** What the block of a routine is doing: shown as a class so the views dim a skipped block and strike a done one. */
export const stateOf = (e) => (e.origin === 'routine' || e.origin === 'task' ? e.state : '');
export const isBlock = (e) => e.origin === 'routine' || e.origin === 'task';

export function timeText(e, zone) {
  if (e.allDay) return t('day.allDay');
  return `${hhmm(local(new Date(e.start).getTime(), zone).minutes)}–${hhmm(local(new Date(e.end).getTime(), zone).minutes)}`;
}

/** The dialog to add or edit an entry of the own calendar. */
export function entryDialog({ entry, ymd, zone, done }) {
  const s = entry ? local(new Date(entry.start).getTime(), zone) : null;
  const e = entry ? local(new Date(entry.end).getTime() - (entry.allDay ? 1 : 0), zone) : null;
  const form = h('form', { class: 'form stack' },
    field({ label: t('entry.title'), name: 'title', value: entry ? entry.title : '', maxlength: 200, required: true, autocomplete: 'off' }),
    field({ label: t('entry.date'), name: 'date', type: 'date', value: s ? s.ymd : ymd, required: true }),
    h('div', { class: 'cluster' },
      field({ label: t('entry.start'), name: 'start', type: 'time', value: s && !entry.allDay ? hhmm(s.minutes) : '09:00' }),
      field({ label: t('entry.end'), name: 'end', type: 'time', value: e && !entry.allDay ? hhmm(e.minutes) : '10:00' })),
    switchField({ label: t('entry.allDay'), name: 'allDay', checked: !!(entry && entry.allDay) }),
    switchField({ label: t('entry.busy'), name: 'busy', checked: entry ? entry.busy : true }),
    field({ label: t('entry.kind'), name: 'kind', type: 'select', value: entry ? entry.kind : 'event',
      options: [['event', t('entry.kind.event')], ['appointment', t('entry.kind.appointment')], ['other', t('entry.kind.other')]] }));
  const save = async () => {
    clearErrors(form);
    const v = formValues(form);
    const [y, m, d] = (v.date || ymd).split('-').map(Number);
    let start, end;
    if (v.allDay) { const r = dayRange(v.date, zone); start = r[0]; end = r[1]; }
    else {
      const a = parseHhmm(v.start || '00:00'), b = parseHhmm(v.end || '00:00');
      start = zonedToUtc(y, m, d, Math.floor(a / 60), a % 60, zone);
      end = zonedToUtc(y, m, d, Math.floor(b / 60), b % 60, zone);
    }
    const body = { title: v.title, start: new Date(start).toISOString(), end: new Date(end).toISOString(), allDay: v.allDay, busy: v.busy, kind: entry && entry.origin === 'routine' ? 'event' : v.kind };   // a block of a routine keeps its own kind on the server
    try { await api(entry ? 'PUT' : 'POST', entry ? '/api/entries/' + entry.id : '/api/entries', body); }
    catch (err) { if (!(err instanceof ApiError)) throw err; showErrors(form, err); return false; }
    toast(entry ? t('entry.saved') : t('entry.added'), { kind: 'ok' });
    done();
  };
  const dialog = openDialog({ title: entry ? t('entry.edit') : t('entry.new'), body: form,
    actions: [{ label: t('common.cancel'), kind: 'ghost' }, { label: entry ? t('common.save') : t('entry.add'), kind: 'primary', run: save }] });
  // Enter in a field saves (a form with several fields and no submit button would not submit by itself)
  form.addEventListener('keydown', (ev) => { if (ev.key === 'Enter' && ev.target.tagName === 'INPUT') { ev.preventDefault(); dialog.el.querySelector('.dialog-foot .btn.primary').click(); } });
}

/** Tapping an entry: what it is, and (for the own calendar) edit and delete. */
export function entryDetail({ entry, zone, done }) {
  const kind = kindOf(entry);
  const block = isBlock(entry);
  const editable = kind === 'own' || block;
  const facts = h('dl', { class: 'facts' },
    h('dt', { text: t('entry.date') }), h('dd', { text: fmtDate(entry.start, { dateStyle: 'medium' }) }),
    h('dt', { text: t('entry.start') }), h('dd', { text: timeText(entry, zone) }));
  const body = h('div', { class: 'stack' }, facts,
    kind === 'own' ? h('p', { class: 'muted', text: t('entry.own') }) : null,
    block ? h('p', { class: 'muted', text: t('block.hint') }) : null,
    block && entry.state !== 'planned' ? h('p', null, badge(t('block.state.' + entry.state), entry.state === 'done' ? 'ok' : 'warn')) : null,
    block ? h('div', { class: 'cluster' }, ...stateButtons()) : null,
    kind === 'read' ? h('p', { class: 'muted', text: t('entry.readOnly') }) : null,
    kind === 'fixed' || kind === 'birthday' ? h('p', { class: 'muted', text: t('entry.fixed') }) : null,
    kind === 'family' ? h('p', { class: 'muted', text: t('entry.family') }) : null,
    entry.pinned && editable ? h('p', { class: 'muted', text: t('entry.pinned') }) : null,
    entry.pending ? h('p', { class: 'muted', text: t('entry.waiting') }) : null);
  const actions = editable
    ? [{ label: t('common.delete'), kind: 'ghost', run: () => remove(), keepOpen: false }, { label: t('common.edit'), kind: 'primary', run: () => { setTimeout(() => entryDialog({ entry, zone, ymd: null, done }), 0); } }]
    : [{ label: t('entry.close'), kind: 'primary' }];
  function stateButtons() {
    const set = (state) => async () => {
      try { await api('POST', `/api/entries/${entry.id}/state`, { state }); toast(t('entry.saved'), { kind: 'ok' }); document.querySelector('dialog.dialog')?.querySelector('.dialog-head button')?.click(); done(); }
      catch (err) { toast(errorText(err), { kind: 'danger' }); }
    };
    return entry.state === 'planned'
      ? [h('button', { class: 'btn primary', type: 'button', onclick: set('done') }, icon('check'), t('block.done')), h('button', { class: 'btn outline', type: 'button', onclick: set('skipped') }, t('block.skip'))]
      : [h('button', { class: 'btn outline', type: 'button', onclick: set('planned') }, icon('refresh'), t('block.reopen'))];
  }
  async function remove() {
    setTimeout(async () => {
      if (!await confirmDialog({ title: t('entry.deleteTitle'), text: t('entry.deleteText', { title: entry.title }), confirmLabel: t('common.delete'), danger: true })) return;
      try { await api('DELETE', '/api/entries/' + entry.id); toast(t('entry.deleted'), { kind: 'ok' }); done(); }
      catch (err) { toast(errorText(err), { kind: 'danger' }); }
    }, 0);
  }
  openDialog({ title: entry.title || t('entry.busy.short'), body, actions });
}

/** The line above the views: connection state, waiting changes, and the notices of edits Google replaced. */
export async function statusBlock(zone, refresh) {
  const [st, notices] = await Promise.all([api('GET', '/api/google/status'), api('GET', '/api/notices')]);
  const box = h('div', { class: 'stack s' });
  if (st.status === 'new' || st.status === 'revoked') {
    box.append(notice(st.clientSet ? t('sync.connect') : t('google.notSet'), 'info'),
      h('a', { class: 'btn outline', href: '#/settings' }, icon('sliders'), t('sync.toSettings')));
  } else if (st.status === 'needs_reconnect') {
    box.append(notice(t('sync.reconnect'), 'warn'), h('a', { class: 'btn outline', href: '#/settings' }, icon('sliders'), t('sync.toSettings')));
  } else if (st.waiting > 0) {
    box.append(notice(t('sync.waiting', { n: st.waiting }), 'info'));
  }
  for (const n of notices) {
    const lost = n.lost || {};
    const when = lost.start ? fmtDate(lost.start) : '';
    const dismiss = h('button', { class: 'btn outline', type: 'button', onclick: async () => {
      try { await api('POST', `/api/notices/${n.id}/seen`); card.remove(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
    } }, t('notice.ok'));
    const card = h('div', { class: 'notice warn', role: 'status' }, icon('info'),
      h('div', { class: 'notice-text stack s' },
        h('span', { text: t('notice.' + n.kind, { title: lost.title || '' }) }),
        lost.title ? h('span', { class: 'muted', text: t('notice.was', { title: lost.title, when }) }) : null, dismiss));
    box.append(card);
  }
  return { el: box, status: st };
}

export { dayLabel, locale };
