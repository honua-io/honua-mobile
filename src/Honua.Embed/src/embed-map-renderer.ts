import type { StyleSpecification } from 'maplibre-gl';
import { createMap, setGestures } from './map-engine';
import type { HonuaMapConfig } from './map';

function styleFor(basemap: string): StyleSpecification | string {
  if (/^https?:\/\//i.test(basemap) || basemap.startsWith('/')) return basemap;
  const satellite = basemap === 'satellite';
  const tiles = satellite
    ? 'https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}'
    : 'https://tile.openstreetmap.org/{z}/{x}/{y}.png';
  return {
    version: 8,
    sources: { basemap: { type: 'raster', tiles: [tiles], tileSize: 256, maxzoom: 19,
      attribution: satellite ? 'Imagery &copy; Esri and contributors' : '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap contributors</a>' } },
    layers: [{ id: 'basemap', type: 'raster', source: 'basemap', paint: basemap === 'dark' ? { 'raster-brightness-max': 0.5, 'raster-saturation': -0.8 } : {} }],
  };
}

export function mountEmbedMap(container: HTMLElement, config: HonuaMapConfig, reportError: (error: Error) => void) {
  const map = createMap({ container, style: styleFor(config.basemap), zoom: config.zoom, maxZoom: 24,
    center: config.center ? [config.center.longitude, config.center.latitude] : [0, 0] });
  map.on('error', event => reportError(new Error(event.error.message)));
  setGestures(map, config.interactive);
  function fit(bounds: NonNullable<HonuaMapConfig['bounds']>) {
    map.fitBounds([[bounds.minLongitude, bounds.minLatitude], [bounds.maxLongitude, bounds.maxLatitude]], { animate: false });
  }
  if (config.bounds) fit(config.bounds);
  return {
    update(name: string, next: HonuaMapConfig) {
      if (name === 'interactive') setGestures(map, next.interactive);
      if (name === 'basemap') map.setStyle(styleFor(next.basemap));
      if (name === 'zoom') map.setZoom(next.zoom);
      if (name === 'center' && next.center) map.setCenter([next.center.longitude, next.center.latitude]);
      if (name === 'bbox' && next.bounds) fit(next.bounds);
    },
    zoom: () => map.getZoom(),
    resize: () => map.resize(),
    remove: () => map.remove(),
  };
}
