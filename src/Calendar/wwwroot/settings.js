/* Settings: the Google connection, the calendars, the planning day and (for the administrator) the installation's Google client. */
import { t, hasKey } from '/base/i18n.js';
import { h, icon, api, openDialog, confirmDialog, toast, field, switchField, formValues, showErrors, clearErrors, notice, badge, errorText, ApiError, copyText } from '/base/base.js';
import { appearanceCard, securityCard, devicesCard, historyCard, installationCard, aboutCard } from '/base/account.js';
import { peopleCard } from '/base/people.js';
import { hubCard } from '/base/hub.js';
import { fixedCard, birthdaysCard, ownAddressesCard } from '/fixed.js';
import { areasCard, appKeysCard } from '/tasks.js';
import { aiCard } from '/import.js';

/**
 * The way back from Google arrives as ?google=...; it is shown once and removed from the address. "pending" means Google sent the code back and the app
 * must finish the sign-in with a POST from this signed-in session (only the person and the session that started it can).
 */
async function announceReturn() {
  const q = new URLSearchParams(location.search);
  const g = q.get('google');
  if (!g) return;
  history.replaceState(null, '', location.pathname + location.hash);
  if (g === 'pending') {
    try { await api('POST', '/api/google/finish', { state: q.get('state') }); toast(t('google.connectedOk'), { kind: 'ok' }); }
    catch (e) { toast(errorText(e), { kind: 'danger' }); }
  } else if (g === 'denied') toast(t('google.denied'), { kind: 'danger' });
  else { const code = q.get('code'); toast(code && hasKey('err.' + code) ? t('err.' + code) : t('google.failed'), { kind: 'danger' }); }
}

export async function settingsPage(app) {
  const { me, pages } = app;
  await announceReturn();
  const [status, calendars, plan] = await Promise.all([api('GET', '/api/google/status'), api('GET', '/api/calendars'), api('GET', '/api/settings/plan')]);
  const isAdmin = me.roles.includes('admin');

  const body = h('div', { class: 'page narrow stack l' },
    googleCard(status, pages), calendarsCard(calendars, status, pages), await fixedCard(pages), await birthdaysCard(pages), await areasCard(pages), await appKeysCard(pages), await aiCard(me), planCard(plan, pages),
    isAdmin ? clientCard(pages) : null, isAdmin ? ownAddressesCard() : null,
    appearanceCard(), securityCard(me), devicesCard(), historyCard(),
    isAdmin ? peopleCard(me) : null, isAdmin ? hubCard(me) : null, isAdmin ? installationCard() : null, aboutCard(me));
  return { title: t('settings.title'), body };
}

function googleCard(st, pages) {
  const connected = st.status === 'connected';
  const facts = h('dl', { class: 'facts' },
    h('dt', { text: t('google.state') }), h('dd', null, badge(t('google.status.' + st.status), connected ? 'ok' : st.status === 'needs_reconnect' ? 'warn' : ''),
      st.reason ? ' ' : null),
    st.account ? h('dt', { text: t('google.account') }) : null, st.account ? h('dd', { text: st.account }) : null);
  const connect = h('button', { class: 'btn primary', type: 'button', disabled: !st.clientSet, onclick: async () => {
    try { const r = await api('POST', '/api/google/connect'); location.assign(r.url); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
  } }, icon('cloud'), t('google.connect'));
  const disconnect = h('button', { class: 'btn ghost danger', type: 'button', onclick: () => disconnectDialog(pages) }, icon('power'), t('google.disconnect'));
  const sync = h('button', { class: 'btn outline', type: 'button', onclick: async () => {
    try { await api('POST', '/api/sync'); toast(t('sync.synced'), { kind: 'ok' }); setTimeout(pages.refresh, 1500); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
  } }, icon('refresh'), t('sync.now'));
  return h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('google.title') }),
    h('p', { class: 'muted', text: t('google.intro') }), notice(t('google.note'), 'info'),
    st.clientSet ? null : notice(t('google.notSet'), 'warn'), facts,
    h('div', { class: 'cluster' }, connected ? [sync, disconnect] : st.status === 'needs_reconnect' ? [connect, disconnect] : [connect]));
}

function disconnectDialog(pages) {
  const form = h('form', { class: 'form stack' }, h('p', { class: 'muted', text: t('google.disconnectText') }),
    switchField({ label: t('google.deleteOwn'), hint: t('google.deleteOwnHint'), name: 'deleteOwn', checked: false }));
  openDialog({ title: t('google.disconnectTitle'), body: form, actions: [
    { label: t('common.cancel'), kind: 'ghost' },
    { label: t('google.disconnect'), kind: 'danger', run: async () => {
      await api('POST', '/api/google/disconnect', { deleteOwnCalendar: formValues(form).deleteOwn });
      toast(t('google.disconnected'), { kind: 'ok' }); pages.refresh();
    } }] });
}

function calendarsCard(list, st, pages) {
  const save = async (c, patch) => {
    try { await api('PUT', '/api/calendars/' + c.id, patch); toast(t('cal.saved'), { kind: 'ok' }); } catch (e) { toast(errorText(e), { kind: 'danger' }); pages.refresh(); }
  };
  const rows = list.map((c) => {
    const read = switchField({ label: c.isOwn ? t('cal.own') : c.summary, name: 'chosen', checked: c.chosen, hint: c.isOwn ? c.summary : t('cal.role') + ': ' + c.role,
      onchange: async (e) => { await save(c, { chosen: e.target.checked }); pages.refresh(); } });
    if (c.isOwn) read.querySelector('input').disabled = true;
    read.classList.remove('reverse');
    const ai = field({ label: t('cal.ai'), name: 'ai', type: 'select', value: c.aiVisibility, options: [['none', t('cal.ai.none')], ['busy', t('cal.ai.busy')], ['all', t('cal.ai.all')]] });
    ai.querySelector('select').addEventListener('change', (e) => save(c, { aiVisibility: e.target.value }));
    ai.querySelector('select').disabled = !c.chosen;
    const shareValue = !c.sharedWithFamily ? 'off' : c.familyVisibility === 'all' ? 'all' : 'busy';
    const share = field({ label: t('cal.share'), name: 'share', type: 'select', value: shareValue, options: [['off', t('cal.share.off')], ['busy', t('cal.share.busy')], ['all', t('cal.share.all')]] });
    share.querySelector('select').addEventListener('change', (e) => save(c, e.target.value === 'off' ? { sharedWithFamily: false } : { sharedWithFamily: true, familyVisibility: e.target.value }));
    share.querySelector('select').disabled = !c.chosen;
    return h('li', { class: 'cal-row stack s' }, read, h('div', { class: 'cluster' }, ai, share));
  });
  const refresh = h('button', { class: 'btn outline', type: 'button', onclick: async () => {
    try { await api('POST', '/api/calendars/refresh'); pages.refresh(); } catch (e) { toast(errorText(e), { kind: 'danger' }); }
  } }, icon('refresh'), t('google.refresh'));
  return h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('google.calendars') }),
    rows.length ? h('ul', { class: 'list lines' }, rows) : h('p', { class: 'muted', text: t('google.calendars.empty') }),
    st.status === 'connected' ? refresh : null);
}

function planCard(plan, pages) {
  const form = h('form', { class: 'form stack' },
    field({ label: t('plan.zone'), name: 'zone', value: plan.zone, hint: t('plan.zoneHint'), maxlength: 64, autocomplete: 'off' }),
    h('div', { class: 'cluster' },
      field({ label: t('plan.dayStart'), name: 'dayStart', type: 'time', value: plan.dayStart }),
      field({ label: t('plan.dayEnd'), name: 'dayEnd', type: 'time', value: plan.dayEnd })),
    field({ label: t('plan.limit'), name: 'maxPlannedMinutes', type: 'number', value: String(plan.maxPlannedMinutes), min: 30, max: 960, inputmode: 'numeric' }),
    h('div', { class: 'cluster' },
      field({ label: t('plan.bufEventBefore'), name: 'bufferEventBefore', type: 'number', value: String(plan.bufferEventBefore), min: 0, max: 240, inputmode: 'numeric' }),
      field({ label: t('plan.bufEventAfter'), name: 'bufferEventAfter', type: 'number', value: String(plan.bufferEventAfter), min: 0, max: 240, inputmode: 'numeric' })),
    h('div', { class: 'cluster' },
      field({ label: t('plan.bufApptBefore'), name: 'bufferAppointmentBefore', type: 'number', value: String(plan.bufferAppointmentBefore), min: 0, max: 240, inputmode: 'numeric' }),
      field({ label: t('plan.bufApptAfter'), name: 'bufferAppointmentAfter', type: 'number', value: String(plan.bufferAppointmentAfter), min: 0, max: 240, inputmode: 'numeric' })),
    field({ label: t('plan.horizon'), name: 'horizonDays', type: 'number', value: String(plan.horizonDays), min: 1, max: 42, inputmode: 'numeric' }),
    h('button', { class: 'btn primary', type: 'submit' }, t('common.save')));
  form.addEventListener('submit', async (ev) => {
    ev.preventDefault(); clearErrors(form);
    try { const v = formValues(form); for (const k of ['maxPlannedMinutes', 'bufferEventBefore', 'bufferEventAfter', 'bufferAppointmentBefore', 'bufferAppointmentAfter', 'horizonDays']) v[k] = Number(v[k]); await api('PUT', '/api/settings/plan', v); toast(t('plan.saved'), { kind: 'ok' }); location.reload(); }
    catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); }
  });
  return h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('plan.title') }), form);
}

function clientCard(pages) {
  const redirect = location.origin + '/google/callback';
  const form = h('form', { class: 'form stack' },
    field({ label: t('client.id'), name: 'clientId', autocomplete: 'off', maxlength: 300 }),
    field({ label: t('client.secret'), name: 'clientSecret', type: 'password', autocomplete: 'off', maxlength: 300 }),
    h('button', { class: 'btn primary', type: 'submit' }, t('client.save')));
  const state = h('p', { class: 'muted' });
  api('GET', '/api/google/client').then((c) => { if (c.set) { state.textContent = t('client.set') + ' ' + c.clientId; form.querySelector('[name=clientId]').value = c.clientId; } });
  form.addEventListener('submit', async (ev) => {
    ev.preventDefault(); clearErrors(form);
    try { await api('PUT', '/api/google/client', formValues(form)); toast(t('client.saved'), { kind: 'ok' }); pages.refresh(); }
    catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); }
  });
  return h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('client.title') }), h('p', { class: 'muted', text: t('client.intro') }), state, form,
    h('div', { class: 'stack s' }, h('span', { class: 'field-hint', text: t('client.redirect') }),
      h('div', { class: 'cluster' }, h('code', { text: redirect }), h('button', { class: 'btn ghost icon-only', type: 'button', 'aria-label': t('common.copy'), onclick: () => copyText(redirect) }, icon('copy')))));
}
