export default {
  testDir: './tests',
  use: { channel: 'msedge', baseURL: 'http://127.0.0.1:5174' },
  webServer: {
    command: 'npm run dev -- --host 127.0.0.1 --port 5174 --strictPort',
    url: 'http://127.0.0.1:5174',
    reuseExistingServer: false,
  },
  timeout: 12000,
}
