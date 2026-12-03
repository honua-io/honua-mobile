import { setWorkerUrl } from './maplibre-gl-csp.js';
setWorkerUrl(new URL('./maplibre-gl-csp-worker.js', import.meta.url).href);
export * from './maplibre-gl-csp.js';
