import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// The SPA is built into the API's wwwroot and served from the same origin (cookie auth, SameSite=Strict).
export default defineConfig({
  plugins: [react()],
  build: { outDir: '../src/Platform.Api/wwwroot', emptyOutDir: true },
  server: { proxy: { '/api': 'http://localhost:5080', '/health': 'http://localhost:5080' } },
  test: { environment: 'jsdom', globals: true },
});
