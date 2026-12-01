import { copyFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { defineConfig } from 'vite';

export default defineConfig({
  publicDir: false,
  build: {
    outDir: 'dist/map-host',
    emptyOutDir: true,
    target: 'es2022',
    lib: { entry: 'src/map-host.ts', formats: ['es'], fileName: () => 'map-host.js' },
    rollupOptions: {
      external: ['maplibre-gl'],
      output: { paths: { 'maplibre-gl': './engine.js' } },
    },
  },
  plugins: [{
    name: 'map-host-assets',
    async writeBundle() {
      const engine = resolve('node_modules/maplibre-gl');
      const files = [
        [resolve(engine, 'dist/maplibre-gl.mjs'), 'maplibre-gl-csp.js'],
        [resolve(engine, 'dist/maplibre-gl-worker.mjs'), 'maplibre-gl-csp-worker.js'],
        [resolve(engine, 'dist/maplibre-gl.css'), 'maplibre-gl.css'],
        [resolve(engine, 'LICENSE.txt'), 'MapLibre-LICENSE.txt'],
        [resolve('node_modules/fflate/LICENSE'), 'fflate-LICENSE.txt'],
        ...['engine.js', 'map-host.html', 'map-host.css', 'PMTiles-LICENSE.txt'].map(name => [resolve('map-host', name), name]),
      ];
      await Promise.all(files.map(([src, name]) => copyFile(src, resolve('dist/map-host', name))));
    },
  }],
});
