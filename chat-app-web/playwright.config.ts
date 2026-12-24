import { defineConfig } from "@playwright/test";
const liveApi = process.env.CHATAPP_E2E_API_URL;
const baseURL = liveApi ? "http://localhost:4173" : "http://127.0.0.1:4173";
export default defineConfig({
  testDir: "./e2e", workers: 1, timeout: 30000,
  use: { baseURL, headless: true, channel: process.env.PLAYWRIGHT_CHANNEL },
  webServer: {
    command: "node node_modules/vite/bin/vite.js --host 127.0.0.1 --port 4173 --strictPort",
    url: baseURL, reuseExistingServer: false,
    env: { VITE_API_BASE_URL: liveApi || "/api", VITE_SIGNALR_HUB_URL: liveApi ? "" : "/hubs/chat", VITE_GOOGLE_CLIENT_ID: "", VITE_GIPHY_API_KEY: "giphy-test-key" },
  },
});
