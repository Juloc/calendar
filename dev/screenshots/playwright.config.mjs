import { defineConfig } from '@playwright/test';

// Only for the README pictures (dev/screenshots.sh). The browser runs in the app's network: the app is http://127.0.0.1:8080 for it.
// The zone is the account's planning zone (the app's default), so the times on the pages and in the planner agree.
export default defineConfig({
  testDir: '.',
  testMatch: 'screenshots.spec.mjs',
  outputDir: '/out/results',
  workers: 1,
  retries: 0,
  timeout: 240_000,
  expect: { timeout: 30_000 },
  reporter: [['list']],
  use: {
    baseURL: 'http://127.0.0.1:8080',
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
    actionTimeout: 15_000,
    locale: 'en-GB',
    timezoneId: 'Europe/Berlin',
    serviceWorkers: 'block',
  },
});
