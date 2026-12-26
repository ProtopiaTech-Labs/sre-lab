import { defineConfig } from '@playwright/test';

export default defineConfig({
  testDir: './tests/e2e',
  retries: 0,
  reporter: 'list',
  use: {
    baseURL: 'https://user1-shop.workshop2.indexoutofrange.com',
    trace: 'retain-on-failure',
  },
});
