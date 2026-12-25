import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'

export default defineConfig(async ({ command, mode, isPreview }) => {
  const plugins = [vue()]
  // The mock only ever joins a local dev or preview server, never a build.
  if (mode === 'mock' && (command === 'serve' || isPreview)) {
    const { mockApi } = await import('./mock/index.js')
    plugins.push(mockApi())
  }
  return {
    base: '/',
    plugins,
    build: {
      outDir: '../src/AgentHub.Web/wwwroot/app',
      emptyOutDir: true,
      assetsInlineLimit: 0, // data: URLs would need a looser CSP
    },
    server: {
      port: 5173,
      proxy: mode === 'mock' ? undefined : { '/api': process.env.AGENTHUB_API || 'http://localhost:8080' },
    },
    preview: { port: 4173 },
  }
})
