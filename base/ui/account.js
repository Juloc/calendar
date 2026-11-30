/* =====================================================================
 * The parts of the settings page that are the same in every app: appearance, account and safety, devices, history, the installation, about,
 * and the person's own switch for the AI through the centre (aiCard, 0.5.0).
 * Each function returns a card; the app puts them on its settings page and adds its own cards in between.
 * ===================================================================== */
import { t, tp, LANG_CHOICES, getPref, setPref, fmtAgo, fmtDate } from './i18n.js';
import { h, icon, api, field, passwordField, switchField, submit, formValues, showErrors, clearErrors, segmented, openDialog, confirmDialog, toast, theme, prefs, badge, skeleton, notice, errorText, ApiError } from './base.js';
import { authenticator, recoveryCodes } from './auth.js';
import { roleName } from './people.js';

const card = (title, ...body) => h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: title }), ...body);
const flushCard = (title, action, body) => h('section', { class: 'card flush' }, h('div', { class: 'card-head' }, h('h2', { class: 'card-title', text: title }), action), body);

/** Light or dark and the language. Both are kept on the server, so they follow the person to every device. */
export function appearanceCard() {
  const lang = field({ label: t('settings.language'), name: 'lang', type: 'select', value: getPref(), options: LANG_CHOICES });
  lang.querySelector('input[name=lang]').addEventListener('change', async (e) => {
    setPref(e.target.value);
    try { await prefs.set('lang', e.target.value); } catch { /* kept locally */ }
    location.reload();
  });
  const scheme = segmented({
    name: 'scheme', label: t('settings.scheme'), value: theme.get(),
    options: [['auto', t('settings.schemeAuto'), 'monitor'], ['light', t('settings.schemeLight'), 'sun'], ['dark', t('settings.schemeDark'), 'moon']],
    onchange: (v) => { theme.set(v); prefs.set('scheme', v).catch((e) => toast(errorText(e), { kind: 'danger' })); },
  });
  return card(t('settings.appearance'), h('div', { class: 'field' }, h('span', { class: 'field-label', text: t('settings.scheme') }), scheme), lang);
}

/** Password, authenticator and recovery codes of the signed-in person. Every change asks for the current password. */
export function securityCard(me) {
  const left = h('span', { class: 'row-sub', text: '' });
  api('GET', '/api/auth/sessions').then((r) => { left.textContent = tp('account.recoveryLeft', r.recoveryLeft); }).catch(() => {});
  const row = (ic, title, sub, label, run) => h('li', null, h('div', { class: 'row wrap' },
    h('span', { class: 'row-lead' }, icon(ic)),
    h('div', { class: 'row-main' }, h('span', { class: 'row-title', text: title }), typeof sub === 'string' ? h('span', { class: 'row-sub', text: sub }) : sub),
    h('button', { class: 'btn outline', type: 'button', text: label, onclick: run })));
  return flushCard(t('account.security'), null, h('ul', { class: 'list' },
    h('li', null, h('div', { class: 'row' }, h('span', { class: 'avatar', text: me.user.slice(0, 1) }),
      h('div', { class: 'row-main' }, h('span', { class: 'row-title', text: me.user }), h('span', { class: 'row-sub', text: me.roles.length ? me.roles.map((r) => roleName(me, r)).join(', ') : t('role.none') })))),
    // a person who signed in through the central sign-in has no password or authenticator here
    ...(me.viaHub ? [h('li', null, h('div', { class: 'row' }, notice(t('account.viaHub'))))] : [
      row('lock', t('account.password'), t('account.passwordSub'), t('common.change'), changePassword),
      row('shield', t('account.totp'), left, t('account.totpReplace'), replaceAuthenticator)])));
}

function changePassword() {
  const form = h('form', { class: 'form', id: 'pw-form' },
    passwordField({ label: t('account.current'), name: 'current', autocomplete: 'current-password', required: true }),
    passwordField({ label: t('account.next'), name: 'next', hint: t('setup.passwordHint'), autocomplete: 'new-password', required: true }),
    notice(t('account.passwordNote')));
  openDialog({
    title: t('account.password'), body: form,
    actions: [{ label: t('common.cancel'), kind: 'ghost' }, {
      label: t('account.passwordSave'), kind: 'primary', run: async () => {
        clearErrors(form);
        try { await api('POST', '/api/auth/password', formValues(form)); }
        catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(form, e); return false; }
        toast(t('account.passwordDone'), { kind: 'ok' });
      },
    }],
  });
}

function replaceAuthenticator() {
  const first = h('form', { class: 'form' },
    h('p', { class: 'muted', text: t('account.totpIntro') }),
    passwordField({ label: t('account.current'), name: 'current', autocomplete: 'current-password', required: true }));
  const dialog = openDialog({
    title: t('account.totp'), body: first,
    actions: [{ label: t('common.cancel'), kind: 'ghost' }, {
      label: t('common.next'), kind: 'primary', run: async () => {
        clearErrors(first);
        let begun;
        try { begun = await api('POST', '/api/auth/totp/begin', formValues(first)); }
        catch (e) { if (!(e instanceof ApiError)) throw e; showErrors(first, e); return false; }
        dialog.close();
        confirmNew(begun);
      },
    }],
  });
}

function confirmNew(begun) {
  const form = h('form', { class: 'form' },
    authenticator(begun.uri, begun.secret),
    field({ label: t('setup.totpCode'), name: 'code', class: 'input code', inputmode: 'numeric', autocomplete: 'one-time-code', required: true }));
  const dialog = openDialog({
    title: t('account.totp'), body: form,
    actions: [{ label: t('common.cancel'), kind: 'ghost' }, {
      label: t('account.totpConfirm'), kind: 'primary', run: async () => {
        clearErrors(form);
        let done;
        try { done = await api('POST', '/api/auth/totp/finish', formValues(form)); }
        catch (e) { if (!(e instanceof ApiError)) throw e; if (e.code === 'totp.wrong') e.fields = { code: 'totp.wrong' }; showErrors(form, e); return false; }
        dialog.close();
        openDialog({
          title: t('setup.recoveryTitle'),
          body: h('div', { class: 'stack' }, notice(t('account.totpDone'), 'ok'), h('p', { class: 'muted', text: t('setup.recoveryIntro') }), recoveryCodes(done.recovery)),
          actions: [{ label: t('setup.recoverySaved'), kind: 'primary' }],
        });
      },
    }],
  });
}

/** What a browser calls itself, in a few words a person recognises ("Firefox on Linux"). */
export function deviceName(userAgent) {
  const ua = userAgent || '';
  const os = /Android/.test(ua) ? 'Android' : /iPhone|iPad|iPod/.test(ua) ? 'iOS' : /Windows/.test(ua) ? 'Windows' : /Mac OS X|Macintosh/.test(ua) ? 'macOS' : /Linux|X11/.test(ua) ? 'Linux' : '';
  const browser = /Firefox\//.test(ua) ? 'Firefox' : /Edg\//.test(ua) ? 'Edge' : /OPR\//.test(ua) ? 'Opera' : /Chrome\//.test(ua) ? 'Chrome' : /Safari\//.test(ua) ? 'Safari' : '';
  const phone = /Android|iPhone|iPod|Mobile/.test(ua);
  const name = browser && os ? t('devices.on', { browser, os }) : browser || os || t('devices.unknown');
  return { name, icon: phone ? 'phone' : os ? 'laptop' : 'monitor' };
}

/** The list of devices (AUTH-04): one row per session; each can be signed out, and all others at once. */
export function devicesCard() {
  const list = h('ul', { class: 'list' }, h('li', { class: 'row' }, skeleton(2)));
  const others = h('button', { class: 'btn ghost', type: 'button', text: t('devices.endOthers'), hidden: true });
  async function load() {
    const { sessions } = await api('GET', '/api/auth/sessions');
    others.hidden = sessions.length < 2;
    list.replaceChildren(...sessions.map((s) => {
      const d = deviceName(s.userAgent);
      return h('li', null, h('div', { class: 'row' },
        h('span', { class: 'row-lead' }, icon(d.icon)),
        h('div', { class: 'row-main' },
          h('span', { class: 'row-title', text: d.name }),
          h('span', { class: 'row-sub', text: [s.current ? t('devices.now') : t('devices.lastSeen', { ago: fmtAgo(s.lastSeen) }), s.ip, t('devices.since', { date: fmtDate(s.createdAt, { dateStyle: 'medium' }) })].filter(Boolean).join(' · ') })),
        s.current ? badge(t('devices.this'), 'accent') : h('button', { class: 'btn ghost danger', type: 'button', text: t('devices.end'), onclick: () => end(s, d) })));
    }));
  }
  async function end(s, d) {
    if (!await confirmDialog({ title: t('devices.endTitle'), text: t('devices.endText', { name: d.name }), confirmLabel: t('devices.end'), danger: true })) return;
    try { await api('DELETE', '/api/auth/sessions/' + s.id); toast(t('devices.ended'), { kind: 'ok' }); await load(); }
    catch (e) { toast(errorText(e), { kind: 'danger' }); }
  }
  others.addEventListener('click', async () => {
    if (!await confirmDialog({ title: t('devices.endOthers'), text: t('devices.endOthersText'), confirmLabel: t('devices.endOthers'), danger: true })) return;
    try { const r = await api('POST', '/api/auth/logout-others'); toast(tp('devices.endedN', r.ended), { kind: 'ok' }); await load(); }
    catch (e) { toast(errorText(e), { kind: 'danger' }); }
  });
  load().catch((e) => list.replaceChildren(h('li', { class: 'row' }, notice(errorText(e), 'danger'))));
  return flushCard(t('devices.title'), others, list);
}

/** What happened to the account lately (AUTH-10): sign-ins, failed attempts, changes. */
export function historyCard() {
  const body = h('div', { class: 'table-wrap' }, h('div', { class: 'row' }, skeleton(2)));
  api('GET', '/api/auth/history').then(({ entries }) => {
    body.replaceChildren(h('table', { class: 'table cards' },
      h('thead', null, h('tr', null, h('th', { text: t('history.event') }), h('th', { text: t('history.when') }), h('th', { text: t('history.from') }))),
      h('tbody', null, entries.slice(0, 15).map((e) => h('tr', null,
        h('td', { 'data-label': t('history.event') }, h('span', null, e.event === 'login.failed' ? badge(t('history.' + e.event), 'danger') : (t('history.' + e.event) || e.event))),
        h('td', { 'data-label': t('history.when'), class: 'nowrap', text: fmtDate(e.at) }),
        h('td', { 'data-label': t('history.from'), class: 'mono', text: e.ip || '' }))))));
  }).catch((e) => body.replaceChildren(h('div', { class: 'row' }, notice(errorText(e), 'danger'))));
  return flushCard(t('history.title'), null, body);
}

/** Settings of the whole installation, for the role admin: the reverse proxies the server believes. */
export function installationCard() {
  const proxies = field({ label: t('install.proxies'), name: 'proxies', type: 'textarea', rows: 3, hint: t('install.proxiesHint'), spellcheck: 'false', autocapitalize: 'none' });
  const form = submit(h('form', { class: 'form' }, proxies, h('div', { class: 'form-actions' }, h('button', { class: 'btn primary', type: 'submit', text: t('common.save') }))), async (v) => {
    const list = v.proxies.split(/[\s,]+/).filter(Boolean);
    try {
      if (list.length) await api('PUT', '/api/instance-settings/proxy.trusted', { value: list });
      else await api('DELETE', '/api/instance-settings/proxy.trusted');
    } catch (e) { if (e instanceof ApiError && e.code === 'setting.invalid') e.fields = { proxies: 'install.proxiesBad' }; throw e; }
    toast(t('common.saved'), { kind: 'ok' });
  });
  api('GET', '/api/instance-settings').then((r) => { proxies.querySelector('textarea').value = (r.settings['proxy.trusted'] || []).join('\n'); }).catch(() => {});
  return card(t('install.title'), form);
}

/**
 * The AI through the centre, for the signed-in person (AI-01): on or off (off until they switch it on), their calls a day (1 to 100) and how many are used today.
 * Without a connected centre it says the AI is not available, and nothing else (CODE-01). state: { configured, enabled, usedToday, limit } for the catalogue.
 * onchange(state) is called after the person switched it on or off, so an AI feature on the same page can follow at once.
 */
export function aiCard({ state: given, onchange } = {}) {
  const body = h('div', { class: 'stack' }, skeleton(2));
  const draw = (s) => {
    if (!s.configured) { body.replaceChildren(notice(t('ai.notAvailable'))); return; }
    const today = h('p', { class: 'field-hint', text: t('ai.today', { used: s.usedToday, limit: s.limit }) });
    const save = (k, value) => (given ? Promise.resolve() : prefs.set(k, value));
    const on = switchField({ label: t('ai.enable'), hint: t('ai.enableHint'), name: 'aiEnabled', checked: s.enabled,
      onchange: (e) => { save('ai.enabled', e.target.checked).then(() => { s.enabled = e.target.checked; limit.hidden = !s.enabled; onchange?.({ ...s }); }).catch((err) => { e.target.checked = !e.target.checked; toast(errorText(err), { kind: 'danger' }); }); } });
    const limit = field({ label: t('ai.limit'), name: 'aiLimit', type: 'number', min: 1, max: 100, inputmode: 'numeric', value: String(s.limit), hint: t('ai.limitHint') });
    limit.hidden = !s.enabled;
    limit.querySelector('input').addEventListener('change', async (e) => {
      const n = Number(e.target.value);
      if (!Number.isInteger(n) || n < 1 || n > 100) { e.target.value = String(s.limit); toast(t('ai.limitHint'), { kind: 'danger' }); return; }
      try { await save('ai.daily_calls', n); s.limit = n; today.textContent = t('ai.today', { used: s.usedToday, limit: n }); toast(t('common.saved'), { kind: 'ok' }); }
      catch (err) { toast(errorText(err), { kind: 'danger' }); }
    });
    body.replaceChildren(on, limit, today);
  };
  if (given) draw(given);
  else api('GET', '/api/account/ai').then(draw).catch((e) => body.replaceChildren(notice(errorText(e), 'danger')));
  return card(t('ai.title'), h('p', { class: 'muted', text: t('ai.intro') }), body);
}

/** Name and versions of the app, and the way to the catalogue of the look. */
export function aboutCard(me) {
  return card(t('about.title'), h('dl', { class: 'facts' },
    h('dt', { text: t('about.app') }), h('dd', { text: me.app.name }),
    h('dt', { text: t('about.version') }), h('dd', { class: 'mono', text: me.app.version + (me.app.commit ? ` (${me.app.commit})` : '') }),
    h('dt', { text: t('about.base') }), h('dd', { class: 'mono', text: me.app.base })),
    h('div', null, h('a', { class: 'btn outline', href: '/base/catalog.html', target: '_blank', rel: 'noopener' }, icon('external'), t('about.catalog'))));
}

/* ---------- "confirm it is you" (0.4.7, AUTH-15) ---------- */

/**
 * Asks the person to confirm it is them before a dangerous step of the app (a bank key, the keys of a DNS provider). The server says how:
 * the password (a person with an own account), a code of the authenticator (a person of the hub with one here), or a new sign-in at the hub.
 * Resolves true once confirmed (at once when a confirmation of the last five minutes still stands), false when the person cancels.
 * For the hub the page leaves for the hub and comes back to `back` (default: this page) with the proof; the promise does not resolve then,
 * the person presses the button again and the step passes. purpose: a short key that stands in the account's history ('bank.key').
 */
export async function confirmIdentity({ purpose, text, back = location.hash, state: given } = {}) {
  const state = given || await api('GET', '/api/auth/step-up');      // given: { way, fresh, hub } instead of asking (the catalogue)
  if (state.fresh) return true;
  if (state.way === 'hub') {
    return new Promise((resolve) => {
      let going = false;
      openDialog({
        title: t('stepup.title'), size: 's',
        body: h('div', { class: 'stack' }, text ? h('p', { text }) : null, h('p', { class: 'muted', text: state.hub ? t('stepup.hub', { hub: state.hub }) : t('stepup.hubOff') })),
        actions: [
          { label: t('common.cancel'), kind: 'ghost' },
          state.hub ? { label: t('stepup.hubGo', { hub: state.hub }), icon: 'external', kind: 'primary', run: async () => {
            const { url } = await api('POST', '/api/auth/hub/confirm', { purpose, back });
            going = true;
            location.assign(url);
            return false;
          } } : null,
        ].filter(Boolean),
        onClose: () => { if (!going) resolve(false); },
      });
    });
  }
  const totp = state.way === 'totp';
  const input = totp
    ? field({ label: t('stepup.code'), name: 'proof', class: 'input code', inputmode: 'numeric', autocomplete: 'one-time-code', required: true })
    : passwordField({ label: t('account.current'), name: 'proof', autocomplete: 'current-password', required: true });
  const form = h('form', { class: 'form' }, text ? h('p', { text }) : null, h('p', { class: 'muted', text: t(totp ? 'stepup.totp' : 'stepup.password') }), input);
  return new Promise((resolve) => {
    let ok = false;
    openDialog({
      title: t('stepup.title'), size: 's', body: form,
      actions: [
        { label: t('common.cancel'), kind: 'ghost' },
        { label: t('stepup.confirm'), icon: 'shield', kind: 'primary', enter: true, run: async () => {
          clearErrors(form);
          try { await api('POST', '/api/auth/step-up', { proof: formValues(form).proof, purpose }); }
          catch (e) {
            if (!(e instanceof ApiError)) throw e;
            // the field of the answer is "current" or "code"; here both are the one field "proof"
            e.fields = { proof: e.fields ? Object.values(e.fields)[0] : e.code };
            showErrors(form, e);
            return false;
          }
          ok = true;
        } },
      ],
      onClose: () => resolve(ok),
    });
  });
}

/**
 * Runs a request that needs a confirmation (an endpoint with .RequireStepUp() on the server): when the server answers stepup.needed, asks with
 * confirmIdentity() and tries once more. Resolves to what fn resolves to, or undefined when the person cancels.
 *   await withStepUp(() => api('PUT', '/api/bank/key', body), { purpose: 'bank.key' })
 */
export async function withStepUp(fn, options = {}) {
  try { return await fn(); }
  catch (e) {
    if (!(e instanceof ApiError) || e.code !== 'stepup.needed') throw e;
    if (!await confirmIdentity(options)) return undefined;
    return fn();
  }
}
