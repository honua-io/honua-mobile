import { Map as MapLibre, addProtocol, type StyleSpecification } from 'maplibre-gl';
import { Protocol } from 'pmtiles';

let protocol: Protocol | undefined;

export function createMap(options: ConstructorParameters<typeof MapLibre>[0]) {
  if (!protocol) {
    protocol = new Protocol();
    addProtocol('pmtiles', protocol.tile);
  }
  return new MapLibre(options);
}

export function setGestures(map: MapLibre, enabled: boolean) {
  for (const handler of [map.boxZoom, map.doubleClickZoom, map.dragPan, map.dragRotate, map.keyboard,
    map.scrollZoom, map.touchZoomRotate, map.touchPitch]) {
    if (enabled) handler.enable();
    else handler.disable();
  }
}

export function blankStyle(): StyleSpecification {
  return { version: 8, sources: {}, layers: [{ id: 'background', type: 'background', paint: { 'background-color': '#e7ecea' } }] };
}
