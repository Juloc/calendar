/* Words become an entry (milestone 5, story A): one line on Day and Week. The server proposes (nothing is written), a sheet shows what would be made and why,
 * and only the person's confirm sends the proposal to the NORMAL endpoint of that thing, so every normal rule applies. The AI's reason is shown as text, never as HTML. */
import { t, getLang, fmtDay } from '/base/i18n.js';
import { h, icon, api, openDialog, toast, field, errorText } from '/base/base.js';
import { local, hhmm } from '/time.js';

/** Whether the AI can be used by this person now (a hub is set up and the person switched it on). Anything that fails reads as "no": the field is simply not shown. */
async function available() {
  try { const s = await api('GET', '/api/account/ai'); return !!(s.configured && s.enabled); } catch { return false; }
}

/** The field above the views, or null when the AI is not available. `ymd` is the day the sentence is about (the day shown). */
export async function parseField(app, ymd) {
  if (!await available()) return null;
  const input = field({ label: t('ai.parse.label'), name: 'text', placeholder: t('ai.parse.example'), maxlength: 500, autocomplete: 'off', required: true });
  const button = h('button', { class: 'btn primary', type: 'submit' }, icon('spark'), t('ai.parse.go'));
  const form = h('form', { class: 'card stack ai-parse' }, input, button);
  form.addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const text = form.querySelector('input').value.trim();
    if (!text) return;
    button.disabled = true; button.classList.add('busy');
    try {
      const preview = await api('POST', '/api/ai/parse', { text, day: ymd, lang: getLang() });
      previewDialog(app, preview, () => { form.querySelector('input').value = ''; });
    } catch (err) { toast(errorText(err), { kind: 'danger' }); }
    finally { button.disabled = false; button.classList.remove('busy'); }
  });
  return form;
}

const when = (iso, zone) => { const l = local(new Date(iso).getTime(), zone); return fmtDay(new Date(iso), { weekday: 'short', day: 'numeric', month: 'short', timeZone: zone }) + ' ' + hhmm(l.minutes); };
const range = (a, b, zone) => `${when(a, zone)}–${hhmm(local(new Date(b).getTime(), zone).minutes)}`;

/** The sheet: what will be made, where and when, and why. A question has no confirm. */
function previewDialog(app, p, made) {
  const zone = app.zone;
  const r = p.request;
  const facts = [];
  const add = (key, text) => facts.push(h('dt', { text: t(key) }), h('dd', { text }));
  let endpoint = null;
  if (p.kind === 'add_entry') {
    add('ai.parse.what', t('ai.parse.addEntry')); add('entry.title', r.title); add('ai.parse.when', range(r.start, r.end, zone));
    endpoint = ['POST', '/api/entries'];
  } else if (p.kind === 'move_entry') {
    add('ai.parse.what', t('ai.parse.moveEntry')); add('entry.title', r.title); add('ai.parse.was', range(p.oldStart, p.oldEnd, zone)); add('ai.parse.when', range(r.start, r.end, zone));
    endpoint = ['PUT', '/api/entries/' + p.id];
  } else if (p.kind === 'add_task') {
    add('ai.parse.what', t('ai.parse.addTask')); add('entry.title', r.title); add('ai.parse.length', t('ai.parse.min', { n: r.minutes }));
    if (r.dueOn) add('ai.parse.due', fmtDay(r.dueOn + 'T12:00:00Z', { dateStyle: 'medium', timeZone: 'UTC' }));
    if (r.notBefore) add('ai.parse.notBefore', fmtDay(r.notBefore + 'T12:00:00Z', { dateStyle: 'medium', timeZone: 'UTC' }));
    if (p.areaName) add('ai.parse.area', p.areaName);
    endpoint = ['POST', '/api/tasks'];
  } else if (p.kind === 'add_routine') {
    add('ai.parse.what', t('ai.parse.addRoutine')); add('entry.title', r.title); add('ai.parse.length', t('ai.parse.min', { n: r.minutes }));
    add('ai.parse.when', t(r.perPeriod === 'week' ? 'ai.parse.perWeek' : 'ai.parse.perDay', { n: r.times }) + ', ' + r.windowFrom + '–' + r.windowTo);
    endpoint = ['POST', '/api/routines'];
  }
  const body = p.kind === 'question'
    ? h('div', { class: 'stack' }, h('p', { text: p.question }), p.reason ? h('p', { class: 'muted', text: p.reason }) : null)
    : h('div', { class: 'stack' }, h('dl', { class: 'facts' }, facts),
        p.reason ? h('p', { class: 'muted' }, h('strong', { text: t('ai.parse.why') + ' ' }), h('span', { text: p.reason })) : null,     // textContent: the reason is the AI's words, never HTML
        h('p', { class: 'muted', text: t('ai.parse.hint') }));
  const confirm = async () => {
    await api(endpoint[0], endpoint[1], r);                                   // the normal endpoint: an error of it is shown by the dialog and keeps the sheet open
    toast(t('ai.parse.done'), { kind: 'ok' });
    made();
    app.pages.refresh();
  };
  openDialog({ title: p.kind === 'question' ? t('ai.parse.question') : t('ai.parse.title'), body,
    actions: p.kind === 'question' ? [{ label: t('entry.close'), kind: 'primary' }]
      : [{ label: t('common.cancel'), kind: 'ghost' }, { label: t('ai.parse.confirm'), kind: 'primary', run: confirm }] });
}
