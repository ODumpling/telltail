import { fileURLToPath, URL } from 'node:url'
import tailwindcss from '@tailwindcss/vite'
import { tanstackRouter } from '@tanstack/router-plugin/vite'
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vitest/config'

// Server URL injected by the Aspire AppHost (WithReference(server)); falls back to the server's launch profile.
const serverUrl =
  process.env.services__server__https__0 ?? process.env.services__server__http__0 ?? 'http://localhost:5136'

export default defineConfig({
  plugins: [tanstackRouter({ target: 'react', autoCodeSplitting: true }), react(), tailwindcss()],
  resolve: {
    alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) },
  },
  server: {
    // Aspire assigns the port via PORT; plain `pnpm dev` uses Vite's default.
    port: process.env.PORT ? Number(process.env.PORT) : undefined,
    strictPort: !!process.env.PORT,
    proxy: {
      '/api': { target: serverUrl, changeOrigin: true, secure: false },
      '/health': { target: serverUrl, changeOrigin: true, secure: false },
      // The hub only accepts browser connections from its own origin; present the proxied ones as such.
      '/hubs': {
        target: serverUrl,
        changeOrigin: true,
        secure: false,
        ws: true,
        configure: (proxy) => {
          const origin = new URL(serverUrl).origin
          proxy.on('proxyReq', (request) => request.setHeader('origin', origin))
          proxy.on('proxyReqWs', (request) => request.setHeader('origin', origin))
        },
      },
    },
  },
  build: {
    // Release: the server hosts the built SPA from its wwwroot.
    outDir: '../src/TellTail.Server/wwwroot',
    emptyOutDir: true,
  },
  test: {
    environment: 'jsdom',
    globals: true,
    setupFiles: ['./src/test/setup.ts'],
    css: false,
  },
})
