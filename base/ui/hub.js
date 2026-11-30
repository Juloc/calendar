/* =====================================================================
 * The settings card "Central sign-in" (role admin): the address of the centre, the client id and the secret the centre made for this app,
 * on or off, and a button that reads the description of the centre. The secret is sent to the server and never comes back (AUTH-13).
 *   hubCard(me)
 * The settings card "Connections" (role admin, 0.5.0, AI-01): the public address of the centre, an optional inner address for the server's calls, the app key
 * it made for this app, the level of the AI
 * (a model of the centre and an effort), the daily cap for everybody and whether the centre may count per person (a pseudonym, off by default).
 * The key is sent to the server and never comes back.
 *   connectionsCard({ state })      state: { url, innerUrl?, keySet, host } instead of asking the server (the catalogue)
 * ===================================================================== */
import { t } from './i18n.js';
import { h, icon, api, field, passwordField, switchField, submit, confirmDialog, toast, notice, copyText, errorText, ApiError } from './base.js';
export const EFFORTS = ['minimal', 'low', 'medium', 'high', 'xhigh'];
import { roleName } from './people.js';

export function hubCard(me) {
  const url = field({ label: t('hub.url'), name: 'url', type: 'url', hint: t('hub.urlHint'), placeholder: 'https://', autocomplete: 'off', autocapitalize: 'none', spellcheck: 'false' });
  const clientId = field({ label: t('hub.clientId'), name: 'clientId', autocomplete: 'off', autocapitalize: 'none', spellcheck: 'false' });
  const secret = passwordField({ label: t('hub.secret'), name: 'secret', hint: t('hub.secretHint'), autocomplete: 'off' });
  const enabled = switchField({ label: t('hub.enabled'), hint: t('hub.enabledHint'), name: 'enabled' });
  enabled.classList.remove('reverse');
  const result = h('div', { 'aria-live': 'polite' });
  let state = { secretSet: false };

  const checkButton = h('button', { class: 'btn outline', type: 'button', text: t('hub.check') });
  const removeButton = h('button', { class: 'btn ghost danger', type: 'button', text: t('hub.remove') });
  const form = submit(h('form', { class: 'form' }, url, clientId, secret, enabled, result,
    h('div', { class: 'form-actions' }, removeButton, checkButton, h('button', { class: 'btn primary', type: 'submit', text: t('common.save') }))),
  async (v) => {
    try {
      await api('PUT', '/api/hub-settings', { url: v.url, clientId: v.clientId, secret: v.secret || undefined, enabled: !!form.elements.enabled.checked });
    } catch (e) { if (e instanceof ApiError && e.fields) throw e; if (e instanceof ApiError) toast(errorText(e), { kind: 'danger' }); else throw e; return; }
    form.elements.secret.value = '';
    toast(t('hub.saved'), { kind: 'ok' });
    await load();
  });

  function show(s) {
    state = s;
    form.elements.url.value = s.url || '';
    form.elements.innerUrl.value = s.innerUrl || '';
    form.elements.clientId.value = s.clientId || '';
    form.elements.enabled.checked = s.enabled;
    form.elements.secret.placeholder = s.secretSet ? '••••••••' : '';
    const hint = secret.querySelector('.field-hint');
    if (hint) hint.textContent = s.secretSet ? t('hub.secretKept') : t('hub.secretHint');
  }
  const load = () => api('GET', '/api/hub-settings').then(show).catch((e) => result.replaceChildren(notice(errorText(e), 'danger')));

  checkButton.addEventListener('click', async () => {
    result.replaceChildren();
    if (!state.url) { result.replaceChildren(notice(t('hub.checkSaveFirst'), 'danger')); return; }
    checkButton.disabled = true;
    try { const r = await api('POST', '/api/hub-settings/check'); result.replaceChildren(notice(t('hub.checkOk', { name: r.name }), 'ok')); }
    catch (e) { result.replaceChildren(notice(errorText(e), 'danger')); }
    finally { checkButton.disabled = false; }
  });

  removeButton.addEventListener('click', async () => {
    if (!await confirmDialog({ title: t('hub.removeTitle'), text: t('hub.removeText'), confirmLabel: t('hub.remove'), danger: true })) return;
    try { await api('DELETE', '/api/hub-settings'); await load(); result.replaceChildren(); }
    catch (e) { toast(errorText(e), { kind: 'danger' }); }
  });

  // what the person has to enter in the centre: these two addresses are the ones of this very page
  const line = (label, value) => h('div', { class: 'field' }, h('span', { class: 'field-label', text: label }),
    h('div', { class: 'line' }, h('code', { class: 'secret grow', text: value }), h('button', { class: 'btn ghost icon-only', type: 'button', 'aria-label': t('common.copy'), onclick: () => copyText(value) }, icon('copy'))));
  const enter = h('div', { class: 'stack s' }, h('h3', { class: 'h3', text: t('hub.enter') }),
    line(t('hub.returnAddress'), location.origin + '/api/auth/hub/callback'),
    line(t('hub.signedOutAddress'), location.origin + '/'),
    line(t('hub.logoutAddress'), location.origin + '/api/auth/hub/backchannel-logout'),
    h('p', { class: 'field-hint', text: t('hub.rolesLine', { roles: me.appRoles.map((r) => r.key + ' (' + roleName(me, r.key) + ')').join(', ') }) }));

  load();
  return h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('hub.title') }), h('p', { class: 'muted', text: t('hub.intro') }), form, enter);
}

/**
 * Connections (role admin): where the centre is and the key it made for this app. With both, the AI features of the app ask the centre; without them they say
 * "not available" and everything else works (CODE-01). "Check connection" asks the centre for its models, which fills the choice of the level.
 * state: { url, keySet, host } for the catalogue (nothing is asked or sent then).
 */
export function connectionsCard({ state: given } = {}) {
  const demo = !!given;
  const url = field({ label: t('conn.url'), name: 'url', type: 'url', hint: t('conn.urlHint'), placeholder: 'https://', autocomplete: 'off', autocapitalize: 'none', spellcheck: 'false' });
  // the inner address is the server's way to the same centre inside its own network; the browser and every origin check keep the public one
  const inner = field({ label: t('conn.innerUrl'), name: 'innerUrl', type: 'url', hint: t('conn.innerUrlHint'), autocomplete: 'off', autocapitalize: 'none', spellcheck: 'false' });
  const key = passwordField({ label: t('conn.key'), name: 'key', hint: t('conn.keyHint'), autocomplete: 'off', autocapitalize: 'none', spellcheck: 'false' });
  const result = h('div', { 'aria-live': 'polite' });
  const status = h('div', { 'aria-live': 'polite' });       // where the connection stands: none, an address without a key, set up
  let state = { keySet: false };

  const checkButton = h('button', { class: 'btn outline', type: 'button', text: t('conn.check') });
  const removeButton = h('button', { class: 'btn ghost danger', type: 'button', text: t('conn.remove') });
  // two steps that also stand apart in the store: the address, then the key. A later "Connect to JulOS" button (sign in at the centre, which hands the
  // key over) goes next to the key field and fills the same key; the paste stays as the way that always works.
  const form = submit(h('form', { class: 'form' }, url, inner, key, result,
    h('div', { class: 'form-actions' }, removeButton, checkButton, h('button', { class: 'btn primary', type: 'submit', text: t('common.save') }))),
  async (v) => {
    if (demo) { toast(t('conn.saved'), { kind: 'ok' }); return; }
    await api('PUT', '/api/hub-connection', { url: v.url, innerUrl: v.innerUrl || undefined, key: v.key || undefined });
    form.elements.key.value = '';
    toast(t('conn.saved'), { kind: 'ok' });
    await load();
  });

  function show(s) {
    state = s;
    form.elements.url.value = s.url || '';
    form.elements.innerUrl.value = s.innerUrl || '';
    form.elements.key.placeholder = s.keySet ? '••••••••' : '';
    const hint = key.querySelector('.field-hint');
    if (hint) hint.textContent = s.keySet ? t('conn.keyKept') : t('conn.keyHint');
    removeButton.hidden = !s.url;
    status.replaceChildren(!s.url ? notice(t('conn.stateNone')) : !s.keySet ? notice(t('conn.stateNoKey'), 'warn') : notice(t('conn.stateReady', { host: s.host }), 'ok'));
  }
  const load = () => api('GET', '/api/hub-connection').then(show).catch((e) => result.replaceChildren(notice(errorText(e), 'danger')));

  /* ---- the level and the cap: ordinary settings of the installation (ai.model, ai.effort, ai.daily_calls_cap) ---- */
  const modelField = field({ label: t('conn.model'), name: 'model', type: 'select', value: 'default', options: [['default', t('conn.modelDefault')]] });
  const effortField = field({ label: t('conn.effort'), name: 'effort', type: 'select', value: '', options: efforts(EFFORTS) });
  const cap = field({ label: t('conn.cap'), name: 'cap', type: 'number', min: 1, max: 1000, inputmode: 'numeric', hint: t('conn.capHint'), placeholder: '60' });
  const person = switchField({ label: t('conn.personHeader'), hint: t('conn.personHeaderHint'), name: 'personHeader' });
  person.classList.remove('reverse');
  const modelBox = modelField.querySelector('.dd'), effortBox = effortField.querySelector('.dd');
  let models = [];
  function efforts(list) { return [['', t('conn.effortDefault')], ...list.map((e) => [e, t('conn.effort.' + e)])]; }
  function fitEfforts() {
    const m = models.find((x) => x.id === modelBox.value);
    const list = m && m.efforts.length ? m.efforts : EFFORTS;
    effortBox.setOptions(efforts(list));
    if (effortBox.value && !list.includes(effortBox.value)) effortBox.value = '';
  }
  modelBox.input.addEventListener('change', fitEfforts);
  function showModels(list) {
    models = list;
    const current = modelBox.value;
    const options = [['default', t('conn.modelDefault')], ...list.map((m) => [m.id, (m.name || m.id) + (m.default ? ' · ' + t('conn.modelIsDefault') : ''), m.name ? m.id : undefined])];
    if (current !== 'default' && !list.some((m) => m.id === current)) options.push([current, current]);
    modelBox.setOptions(options);
    modelBox.value = current;
    fitEfforts();
  }
  const levelForm = submit(h('form', { class: 'form' }, h('h3', { class: 'h3', text: t('conn.level') }), h('p', { class: 'field-hint', text: t('conn.levelHint') }),
    modelField, effortField, cap, person, h('div', { class: 'form-actions' }, h('button', { class: 'btn primary', type: 'submit', text: t('conn.saveLevel') }))),
  async (v) => {
    if (demo) { toast(t('conn.saved'), { kind: 'ok' }); return; }
    const put = (k, value) => (value === '' || value === 'default' || value === null ? api('DELETE', '/api/instance-settings/' + k) : api('PUT', '/api/instance-settings/' + k, { value }));
    try {
      await put('ai.model', v.model);
      await put('ai.effort', v.effort);
      await put('ai.daily_calls_cap', v.cap === '' ? null : Number(v.cap));
      await put('ai.person_header', levelForm.elements.personHeader.checked ? true : null);
    } catch (e) { if (e instanceof ApiError && e.code === 'setting.invalid') e.fields = { cap: 'conn.capBad' }; throw e; }
    toast(t('conn.saved'), { kind: 'ok' });
  });
  const loadLevel = () => api('GET', '/api/instance-settings').then((r) => {
    const s = r.settings || {};
    if (s['ai.model']) { if (!models.some((m) => m.id === s['ai.model'])) modelBox.setOptions([['default', t('conn.modelDefault')], [s['ai.model'], s['ai.model']]]); modelBox.value = s['ai.model']; }
    effortBox.value = s['ai.effort'] || '';
    levelForm.elements.personHeader.checked = s['ai.person_header'] === true;
    cap.querySelector('input').value = s['ai.daily_calls_cap'] ?? '';
  }).catch(() => {});

  checkButton.addEventListener('click', async () => {
    result.replaceChildren();
    if (!state.url || !state.keySet) { result.replaceChildren(notice(t('conn.checkSaveFirst'), 'danger')); return; }
    if (demo) { showModels([{ id: 'example/fast', name: 'Fast', efforts: ['low', 'medium'], default: true }, { id: 'example/deep', name: 'Deep', efforts: EFFORTS, default: false }]); result.replaceChildren(notice(t('conn.checkOk', { host: state.host }), 'ok')); return; }
    checkButton.disabled = true;
    try { const r = await api('POST', '/api/hub-connection/check'); showModels(r.models || []); result.replaceChildren(notice(t('conn.checkOk', { host: state.host }), 'ok')); }
    catch (e) { result.replaceChildren(notice(errorText(e), 'danger')); }
    finally { checkButton.disabled = false; }
  });

  removeButton.addEventListener('click', async () => {
    if (!await confirmDialog({ title: t('conn.removeTitle'), text: t('conn.removeText'), confirmLabel: t('conn.remove'), danger: true })) return;
    if (demo) { show({ keySet: false }); return; }
    try { await api('DELETE', '/api/hub-connection'); await load(); result.replaceChildren(); }
    catch (e) { toast(errorText(e), { kind: 'danger' }); }
  });

  if (demo) show(given); else { load(); loadLevel(); }
  return h('section', { class: 'card stack' }, h('h2', { class: 'card-title', text: t('conn.title') }), h('p', { class: 'muted', text: t('conn.intro') }), status, form, levelForm);
}
