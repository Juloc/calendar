/* Calendar: the plan of the day. The frame, the routes and the shared state (the person's zone and day window); the pages are in day.js, week.js and settings.js. */
import { addMessages, t } from '/base/i18n.js';
import { h, icon, api, shell, router } from '/base/base.js';
import { start } from '/base/auth.js';
import de from '/i18n/de.js';
import en from '/i18n/en.js';
import { dayPage } from '/day.js';
import { weekPage } from '/week.js';
import { settingsPage } from '/settings.js';
import { planPage } from '/plan.js';
import { tasksPage } from '/tasks.js';
import { importPage } from '/import.js';
import { changesPage, runPage } from '/changes.js';

addMessages('de', de);
addMessages('en', en);
if ('serviceWorker' in navigator) navigator.serviceWorker.register('/sw.js').catch(() => { /* the app works without it */ });

start({ icon: 'clock', onSignedIn: run });

async function run(me) {
  const plan = await api('GET', '/api/settings/plan');
  const frame = shell({
    app: { name: me.app.name, icon: 'clock' },
    nav: [
      { label: t('nav.day'), icon: 'list', href: '#/' },
      { label: t('nav.week'), icon: 'grid', href: '#/week' },
      { label: t('nav.plan'), icon: 'check-circle', href: '#/plan' },
      { label: t('nav.changes'), icon: 'activity', href: '#/changes' },
      { label: t('shell.settings'), icon: 'sliders', href: '#/settings', foot: true },
    ],
    person: { name: me.user },
    menu: [{ label: t('shell.settings'), icon: 'sliders', href: '#/settings' }],
    // somebody who came through the central sign-in is sent on to its sign-out, which ends its own session and tells the other apps
    onSignOut: async () => { const r = await api('POST', '/api/auth/logout'); if (r && r.hubLogoutUrl) location.assign(r.hubLogoutUrl); else location.reload(); },
  });
  document.body.append(frame.el);
  // the pages ask for refresh and go while the router is still drawing the first page, so they get a thin front that is filled in right after
  let real = null;
  const app = { me, plan, zone: plan.zone, prefs: { family: false }, pages: { refresh: () => real.refresh(), go: (p) => real.go(p) } };
  real = router({
    '/': () => dayPage(app),
    '/day/:ymd': ({ ymd }) => dayPage(app, ymd),
    '/week': () => weekPage(app),
    '/week/:ymd': ({ ymd }) => weekPage(app, ymd),
    '/plan': () => planPage(app),
    '/plan/import': () => importPage(app),
    '/plan/tasks': () => tasksPage(app),
    '/plan/tasks/:filter': ({ filter }) => tasksPage(app, filter),
    '/changes': () => changesPage(app),
    '/changes/:id': ({ id }) => runPage(app, id),
    '/settings': () => settingsPage(app),
  }, frame);
}
