/* Dates in the person's time zone, without a library. The server stores instants (UTC); the pages show and ask in the person's zone (plan settings). */

const fmt = new Map();
function parts(ms, zone) {
  let f = fmt.get(zone);
  if (!f) { f = new Intl.DateTimeFormat('en-US', { timeZone: zone, hourCycle: 'h23', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit' }); fmt.set(zone, f); }
  const p = Object.fromEntries(f.formatToParts(new Date(ms)).map((x) => [x.type, +x.value]));
  return p;
}

/** The offset of a zone at an instant, in minutes. */
export function offsetMinutes(ms, zone) {
  const p = parts(ms, zone);
  return (Date.UTC(p.year, p.month - 1, p.day, p.hour, p.minute, p.second) - Math.floor(ms / 1000) * 1000) / 60000;
}

/** The instant (ms) of a local date and time in a zone. A time that does not exist (summer-time gap) moves forward. */
export function zonedToUtc(y, mo, d, h, mi, zone) {
  const guess = Date.UTC(y, mo - 1, d, h, mi);
  const off = offsetMinutes(guess, zone);
  let t = guess - off * 60000;
  const off2 = offsetMinutes(t, zone);
  if (off2 !== off) t = guess - off2 * 60000;
  return t;
}

/** Local parts of an instant: { ymd: '2026-12-01', minutes: minutes since local midnight, y, m, d }. */
export function local(ms, zone) {
  const p = parts(ms, zone);
  const pad = (n) => String(n).padStart(2, '0');
  return { y: p.year, m: p.month, d: p.day, ymd: `${p.year}-${pad(p.month)}-${pad(p.day)}`, minutes: p.hour * 60 + p.minute };
}

/** The instants where a local day starts and ends. */
export function dayRange(ymd, zone) {
  const [y, m, d] = ymd.split('-').map(Number);
  const next = new Date(Date.UTC(y, m - 1, d + 1));
  return [zonedToUtc(y, m, d, 0, 0, zone), zonedToUtc(next.getUTCFullYear(), next.getUTCMonth() + 1, next.getUTCDate(), 0, 0, zone)];
}

export function addDays(ymd, n) {
  const [y, m, d] = ymd.split('-').map(Number);
  const t = new Date(Date.UTC(y, m - 1, d + n));
  return `${t.getUTCFullYear()}-${String(t.getUTCMonth() + 1).padStart(2, '0')}-${String(t.getUTCDate()).padStart(2, '0')}`;
}

/** Monday of the week of a local date. */
export function weekStart(ymd) {
  const [y, m, d] = ymd.split('-').map(Number);
  const dow = (new Date(Date.UTC(y, m - 1, d)).getUTCDay() + 6) % 7;
  return addDays(ymd, -dow);
}

export const today = (zone) => local(Date.now(), zone).ymd;
export const hhmm = (minutes) => `${String(Math.floor(minutes / 60)).padStart(2, '0')}:${String(minutes % 60).padStart(2, '0')}`;
export const parseHhmm = (s) => { const [h, m] = s.split(':').map(Number); return h * 60 + m; };

/** A local date label such as "Mon 1 Dec", in the language of the interface. */
export function dayLabel(ymd, locale, opts = { weekday: 'short', day: 'numeric', month: 'short' }) {
  const [y, m, d] = ymd.split('-').map(Number);
  return new Date(Date.UTC(y, m - 1, d, 12)).toLocaleDateString(locale, { ...opts, timeZone: 'UTC' });
}
