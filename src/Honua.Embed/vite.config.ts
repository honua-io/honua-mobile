import { resolve } from 'node:path';
import { defineConfig } from 'vite';

export default defineConfig({
  define: { 'process.env.NODE_ENV': JSON.stringify('production') },
  build: {
    lib: {
      entry: {
        index: resolve(__dirname, 'src/index.ts'),
        iframe: resolve(__dirname, 'src/iframe.ts'),
        react: resolve(__dirname, 'src/react.ts'),
        snippets: resolve(__dirname, 'src/snippets.ts'),
        vue: resolve(__dirname, 'src/vue.ts'),
      },
      formats: ['es'],
      fileName: (_format, entryName) => `${entryName}.js`,
    },
    rollupOptions: {
      external: ['react', 'vue', 'maplibre-gl'],
      output: {
        paths: { 'maplibre-gl': './map-host/engine.js' },
        assetFileNames: '[name][extname]',
        chunkFileNames: '[name]-[hash].js',
        entryFileNames: '[name].js',
      },
    },
    sourcemap: false,
    target: 'es2022',
  },
});
