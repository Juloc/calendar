// The pictures of the README (docs/screenshots/README.md). Runs only through dev/screenshots.sh, on a fresh throwaway stack with the stand-in for Google.
// "setup" makes the first account (setup code from the app's log, a random password nobody keeps), enters the stand-in's client, connects the stand-in's
// made-up account and adds made-up dates, routines, areas and tasks; then it plans. The tests "shot ..." each take one picture into /out/screenshots.
// Every name and text here is invented (CLAUDE.md rule 5).
import { test, expect } from '@playwright/test';
import { createHmac, randomBytes } from 'node:crypto';
import { mkdirSync, writeFileSync } from 'node:fs';

const SHOTS = '/out/screenshots';
const AUTH = '/out/auth.json';
const ZONE = 'Europe/Berlin';                     // the account's planning zone (the app's default) and the browser's zone (playwright.config.mjs)
const API = { 'X-Base': '1', Origin: 'http://127.0.0.1:8080' };   // the base refuses a change without the header and its own origin
const WIDE = { viewport: { width: 1440, height: 1000 } };
const PHONE = { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true, deviceScaleFactor: 2 };

// ---------- days and times ----------

const ymdIn = (ms) => new Intl.DateTimeFormat('en-CA', { timeZone: ZONE, year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date(ms));
const addDays = (ymd, n) => { const [y, m, d] = ymd.split('-').map(Number); return new Date(Date.UTC(y, m - 1, d + n)).toISOString().slice(0, 10); };
const dow = (ymd) => new Date(ymd + 'T12:00:00Z').getUTCDay();          // 0 Sunday .. 6 Saturday
/** The day all pictures show: the next Monday after today, so the whole week lies ahead and inside the planner's 14 days, whenever this runs. */
const today = ymdIn(Date.now());
const MONDAY = addDays(today, ((8 - dow(today)) % 7) || 7);
const day = (i) => addDays(MONDAY, i);
/** A local time of the zone as an instant (ISO). */
function at(ymd, hm) {
  const [y, m, d] = ymd.split('-').map(Number), [H, M] = hm.split(':').map(Number);
  const want = Date.UTC(y, m - 1, d, H, M);
  let t = want;
  for (let i = 0; i < 3; i++) {
    const p = Object.fromEntries(new Intl.DateTimeFormat('en-US', { timeZone: ZONE, hourCycle: 'h23', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' })
      .formatToParts(new Date(t)).map((x) => [x.type, x.value]));
    t += want - Date.UTC(+p.year, +p.month - 1, +p.day, +p.hour, +p.minute);
  }
  return new Date(t).toISOString();
}

// ---------- the authenticator (RFC 6238, as the base checks it: SHA-1, 6 digits, 30 seconds) ----------

function totp(secret, step = Math.floor(Date.now() / 30000)) {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  let bits = '';
  for (const c of secret.replace(/[\s=]/g, '').toUpperCase()) bits += alphabet.indexOf(c).toString(2).padStart(5, '0');
  const key = Buffer.from(bits.match(/.{8}/g).map((b) => parseInt(b, 2)));
  const counter = Buffer.alloc(8); counter.writeBigUInt64BE(BigInt(step));
  const mac = createHmac('sha1', key).update(counter).digest();
  const o = mac[mac.length - 1] & 15;
  return String((mac.readUInt32BE(o) & 0x7fffffff) % 1_000_000).padStart(6, '0');
}

// ---------- the made-up world ----------

const ENTRIES = [
  // the Monday of the pictures: a full working day with a dentist in the afternoon
  [0, '09:00', '10:00', 'Team meeting', 'event'],
  [0, '11:30', '12:15', 'Call with Sam', 'event'],
  [0, '14:00', '15:00', 'Dentist', 'appointment'],
  [0, '18:30', '19:30', 'Choir practice', 'event'],
  // the rest of the week
  [1, '08:30', '12:00', 'Workshop', 'event'],
  [1, '19:00', '20:00', "Parents' evening", 'event'],
  [2, '09:00', '10:00', 'Team meeting', 'event'],
  [2, '15:30', '16:00', 'Haircut', 'appointment'],
  [3, '12:30', '13:30', 'Lunch with Alex', 'event'],
  [3, '16:00', '17:30', 'Project review', 'event'],
  [4, '09:00', '09:30', 'Plan the week', 'event'],
  [4, '17:00', '18:00', 'Car service', 'appointment'],
  [5, '10:00', '11:00', 'Farmers market', 'event'],
  [5, '15:00', '18:00', "Sam's birthday party", 'event'],
  [6, '11:00', '13:00', 'Family brunch', 'event'],
];
const ALL = 127, MON = 1, WED = 4, FRI = 16;                 // days of the week as bits, Monday first
// blocks of at least 45 minutes: a shorter one is too low on the timeline for its title
const ROUTINES = [
  { title: 'Walk', kind: 'routine', minutes: 45, perPeriod: 'day', times: 1, daysOfWeek: ALL, windowFrom: '12:00', windowTo: '17:00', flexible: true, minGapMinutes: 0, priority: 2 },
  // on fixed weekdays, not "3 times a week": the planner always plans the current week of a weekly routine, even before its start, and would show
  // the week of the run as "did not fit"
  { title: 'Training', kind: 'routine', minutes: 60, perPeriod: 'day', times: 1, daysOfWeek: MON | WED | FRI, windowFrom: '17:00', windowTo: '20:00', flexible: true, minGapMinutes: 0, priority: 2 },
  { title: 'Break', kind: 'break', minutes: 15, perPeriod: 'day', times: 1, daysOfWeek: ALL, windowFrom: '08:00', windowTo: '18:00', flexible: true, minGapMinutes: 0, afterWorkMinutes: 90, priority: 1 },
  { title: 'Reading', kind: 'routine', minutes: 45, perPeriod: 'day', times: 1, daysOfWeek: ALL, windowFrom: '20:00', windowTo: '21:00', flexible: true, minGapMinutes: 0, priority: 3 },
  // fits nowhere on the Monday (the dentist takes its window): this is what "did not fit" and the hints show
  { title: 'Yoga', kind: 'routine', minutes: 60, perPeriod: 'day', times: 1, daysOfWeek: MON, windowFrom: '14:00', windowTo: '15:30', flexible: true, minGapMinutes: 0, priority: 3 },
];
const AREAS = [['Home', 140], ['Health', 200], ['Work', 260], ['Family', 330]];
const TASKS = [
  ['Fix the bike light', 30, 'Home', null],
  ['Sort the tax papers', 60, 'Home', 9],
  ['Book an eye test', 15, 'Health', 5],
  ['Write the project summary', 90, 'Work', 3],
  ['Plan the summer trip', 45, 'Family', null],
  ['Order a present for Sam', 20, 'Family', 4],
  ['Clear out the garage', 120, 'Home', null],
];

test('setup', async ({ page, context }) => {
  mkdirSync(SHOTS, { recursive: true });
  const ok = async (res, what) => { expect(res.status(), what + ': ' + (await res.text().catch(() => ''))).toBeLessThan(300); return res.json().catch(() => ({})); };
  const post = async (url, data, what = url) => ok(await page.request.post(url, { headers: API, data }), what);
  const put = async (url, data, what = url) => ok(await page.request.put(url, { headers: API, data }), what);
  const get = async (url) => ok(await page.request.get(url), url);

  // the first account: the setup code from the log, a throwaway password, the authenticator code computed from the secret
  const code = process.env.SHOTS_SETUP_CODE || '';
  expect(code, 'setup code (dev/screenshots.sh reads it from the log)').not.toBe('');
  const user = 'anna', password = randomBytes(18).toString('base64url');
  const begin = await post('/api/setup/begin', { code, user, password }, 'setup begin');
  await post('/api/setup/finish', { code, user, totp: totp(begin.secret) }, 'setup finish');
  await put('/api/settings/lang', { value: 'en' }, 'language');

  // the stand-in's client, as its own page shows it
  const standin = await (await page.request.get('/standin/google/')).text();
  const clientId = standin.match(/Client id: (\S+)/)[1], clientSecret = standin.match(/Client secret: (\S+)/)[1];
  await put('/api/google/client', { clientId, clientSecret }, 'client');

  // connect: the consent page of the stand-in, one of its made-up accounts, back to the app (whose settings page finishes the connection)
  await page.addInitScript(() => localStorage.setItem('base.lang', 'en'));
  await page.goto('/');
  const { url } = await post('/api/google/connect', undefined, 'connect');
  await page.goto(url);
  await page.getByRole('button', { name: 'Continue as anna@example.com' }).click();
  await page.waitForURL(/\/#\/settings$/);
  await expect.poll(async () => { const s = await get('/api/google/status'); return s.status === 'connected' && s.hasOwnCalendar; }, { timeout: 60_000 }).toBe(true);

  // the stand-in's made-up calendars are all read (their few dates lie today, before the pictured week); the work calendar is shared as busy times
  for (const c of await get('/api/calendars')) {
    if (c.isOwn) continue;
    await put('/api/calendars/' + c.id, { chosen: true }, 'calendar ' + c.summary);
    if (c.role === 'owner' && c.summary.endsWith('work')) await put('/api/calendars/' + c.id, { sharedWithFamily: true, familyVisibility: 'busy' }, 'share ' + c.summary);
  }

  // a birthday in the pictured week, and the planning settings (the defaults, with a slightly shorter day so the timeline fits a screen)
  const [, bm, bd] = day(2).split('-').map(Number);
  await post('/api/fixed/birthdays', { name: 'Grandma Rose', month: bm, day: bd, year: 1951 }, 'birthday');
  const plan = await get('/api/settings/plan');
  await put('/api/settings/plan', { ...plan, zone: ZONE, dayStart: '08:00', dayEnd: '21:00' }, 'plan settings');

  for (const [i, from, to, title, kind] of ENTRIES) await post('/api/entries', { title, start: at(day(i), from), end: at(day(i), to), allDay: false, busy: true, kind }, title);
  // the routines start with the pictured week: nothing is due (or missed) in the days before it
  for (const r of ROUTINES) await post('/api/routines', { afterWorkMinutes: null, active: true, endsOn: null, ...r, startsOn: MONDAY }, r.title);
  const areas = {};
  for (const [name, hue] of AREAS) areas[name] = (await post('/api/areas', { name, hue }, name)).id;
  for (const [title, minutes, area, due] of TASKS)
    await post('/api/tasks', { title, minutes, areaId: areas[area], dueOn: due === null ? null : day(due), priority: 2, splittable: minutes > 60, note: '' }, title);

  // plan now (the worker would do it within 15 seconds too), then wait until everything reached the stand-in's calendar
  await post('/api/plan/run', undefined, 'plan');
  await expect.poll(async () => (await get('/api/google/status')).waiting, { timeout: 90_000, intervals: [2000] }).toBe(0);
  await expect.poll(async () => (await get('/api/plan/state')).waiting, { timeout: 60_000, intervals: [2000] }).toBeFalsy();
  await context.storageState({ path: AUTH });
  writeFileSync('/out/monday', MONDAY + '\n');
});

/** A page signed in as the account of "setup", in English, light or dark (the app follows the device while no scheme is chosen). */
async function open(browser, options, scheme) {
  const context = await browser.newContext({ ...options, colorScheme: scheme, storageState: AUTH });
  await context.addInitScript(() => localStorage.setItem('base.lang', 'en'));
  const page = await context.newPage();
  const errors = [];
  page.on('pageerror', (e) => errors.push(e.message));
  page.on('response', (r) => { if (r.url().includes('/api/') && r.status() >= 400) errors.push(`${r.status()} ${r.url()}`); });
  return { context, page, errors };
}

/** The picture, once nothing loads any more, no toast stands, no entry waits for Google and nothing sticks out at the right edge. */
async function shot(page, errors, name, { fit = false, until = null } = {}) {
  await page.waitForLoadState('networkidle', { timeout: 10_000 }).catch(() => {});
  // or it ends a little below an element (a long page cut after a whole card, not through one)
  if (until) {
    const box = await until.boundingBox();
    await page.setViewportSize({ width: page.viewportSize().width, height: Math.ceil(box.y + box.height + 32) });
  }
  // a wide picture shows the whole page: the window grows to the page's height (the side bar is as tall as the window, so no full-page stitching)
  if (fit) {
    const { width, height } = page.viewportSize();
    const full = await page.evaluate(() => document.documentElement.scrollHeight);
    if (full > height) await page.setViewportSize({ width, height: full });
  }
  await page.waitForTimeout(800);
  await expect(page.locator('.toast')).toHaveCount(0, { timeout: 15_000 });
  await expect(page.locator('.skeleton')).toHaveCount(0);
  await expect(page.getByText('waiting', { exact: false })).toHaveCount(0);
  const over = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(over, 'the page is wider than the screen').toBeLessThanOrEqual(0);
  expect(errors).toEqual([]);
  await page.screenshot({ path: `${SHOTS}/${name}.png` });
}

const monday = () => MONDAY;

test('shot day-wide-light', async ({ browser }) => {
  const { context, page, errors } = await open(browser, WIDE, 'light');
  await page.goto('/#/day/' + monday());
  await expect(page.locator('.tl-ev', { hasText: 'Walk' })).toBeVisible();
  await expect(page.locator('.overview')).toBeVisible();
  await shot(page, errors, 'day-wide-light', { fit: true });
  await context.close();
});

test('shot week-wide-light', async ({ browser }) => {
  const { context, page, errors } = await open(browser, WIDE, 'light');
  await page.goto('/#/week/' + monday());
  await expect(page.locator('.week-ev', { hasText: 'Training' }).first()).toBeVisible();
  await shot(page, errors, 'week-wide-light', { fit: true });
  await context.close();
});

test('shot plan-wide-dark', async ({ browser }) => {
  const { context, page, errors } = await open(browser, WIDE, 'dark');
  await page.goto('/#/plan');
  await expect(page.getByText('Yoga').first()).toBeVisible();
  await shot(page, errors, 'plan-wide-dark', { fit: true });
  await context.close();
});

test('shot tasks-wide-light', async ({ browser }) => {
  const { context, page, errors } = await open(browser, WIDE, 'light');
  await page.goto('/#/plan/tasks');
  await expect(page.getByText('Fix the bike light')).toBeVisible();
  await shot(page, errors, 'tasks-wide-light', { fit: true });
  await context.close();
});

test('shot settings-wide-light', async ({ browser }) => {
  const { context, page, errors } = await open(browser, WIDE, 'light');
  await page.goto('/#/settings');
  await expect(page.locator('dd', { hasText: 'anna@example.com' })).toBeVisible();
  await shot(page, errors, 'settings-wide-light', { until: page.locator('section.card').nth(1) });
  await context.close();
});

test('shot day-phone-dark', async ({ browser }) => {
  const { context, page, errors } = await open(browser, PHONE, 'dark');
  await page.goto('/#/day/' + monday());
  await expect(page.locator('.tl-ev', { hasText: 'Walk' })).toBeVisible();
  await shot(page, errors, 'day-phone-dark');
  await context.close();
});

test('shot block-phone-light', async ({ browser }) => {
  const { context, page, errors } = await open(browser, PHONE, 'light');
  await page.goto('/#/day/' + monday());
  await page.locator('.tl-ev', { hasText: 'Walk' }).click();
  await expect(page.locator('dialog.dialog')).toBeVisible();
  await shot(page, errors, 'block-phone-light');
  await context.close();
});
