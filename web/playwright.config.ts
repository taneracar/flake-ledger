import { defineConfig, devices } from '@playwright/test';

// End-to-end: the real ASP.NET Core API (fresh SQLite file, synthetic demo seed) behind the
// Angular dev server's /api proxy. Tests share one database, so they run serially.
export default defineConfig({
  testDir: './e2e',
  fullyParallel: false,
  workers: 1,
  forbidOnly: !!process.env['CI'],
  retries: 0,
  reporter: process.env['CI'] ? [['list'], ['html', { open: 'never' }]] : 'list',
  use: {
    baseURL: 'http://localhost:5202',
    trace: 'retain-on-failure',
  },
  projects: [
    { name: 'desktop', use: { ...devices['Desktop Chrome'] } },
    { name: 'phone', use: { ...devices['Pixel 7'] } },
  ],
  webServer: [
    {
      command: 'rm -f e2e.db && dotnet run --launch-profile http',
      cwd: '../api/FlakeLedger.Api',
      url: 'http://localhost:5269/api/health',
      env: { ConnectionStrings__Ledger: 'Data Source=e2e.db', Seed__Demo: 'true', ASPNETCORE_ENVIRONMENT: 'Development' },
      reuseExistingServer: false,
      timeout: 180_000,
    },
    {
      command: 'npx ng serve --port 5202',
      url: 'http://localhost:5202',
      reuseExistingServer: false,
      timeout: 180_000,
    },
  ],
});
