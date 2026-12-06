import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { Map as MapLibre } from 'maplibre-gl';
import { MapHostBridge, resourceUrl } from '../src/map-host-bridge';
import { createMap } from '../src/map-engine';

vi.mock('maplibre-gl', async importOriginal => {
  const actual = await importOriginal<typeof import('maplibre-gl')>();
  class FakeMarker {
    private readonly element: HTMLElement;
    private lngLat?: [number, number];
    constructor(options?: { element?: HTMLElement }) {
      this.element = options?.element ?? document.createElement('div');
    }
    getElement() { return this.element; }
    setLngLat(lngLat: [number, number]) { this.lngLat = lngLat; this.element.dataset.lngLat = lngLat.join(','); return this; }
    addTo(map: { getCanvasContainer: () => HTMLElement }) { map.getCanvasContainer().appendChild(this.element); return this; }
    remove() { this.element.remove(); return this; }
  }
  return { ...actual, Marker: FakeMarker };
});

vi.mock('../src/map-engine', () => ({
  createMap: vi.fn(),
  blankStyle: () => ({ version: 8, sources: {}, layers: [] }),
  setGestures: vi.fn(),
}));

const origin = 'https://honua-local.invalid';
const camera = { center: { latitude: 21, longitude: -158 }, zoom: 4, bearing: 0, pitch: 0 };
const style = { version: 8, sources: {}, layers: [] };
const init = {
  v: 1,
  type: 'init' as const,
  styleJson: JSON.stringify(style),
  camera,
  minZoom: 0,
  maxZoom: 22,
  isInteractive: true,
  showUserLocation: false,
  trackingMode: 'None' as const,
};
const layer = { id: 'locations', kind: 'Feature', sourceId: 'observations', sourceProtocol: 'geojson', zIndex: 0, isVisible: true };

function fakeMap() {
  const callbacks = new Map<string, (event?: unknown) => void>();
  const sources = new Map();
  const layers = new Map();
  const wrappedCenter = { wrap: () => ({ lat: 21, lng: -158 }) };
  const canvasContainer = document.createElement('div');
  return {
    on: (name: string, handler: () => void) => callbacks.set(name, handler),
    off: (name: string) => callbacks.delete(name),
    emit: (name: string, event?: unknown) => callbacks.get(name)?.(event),
    getCenter: () => wrappedCenter, getZoom: () => 4, getBearing: () => 0, getPitch: () => 0,
    getBounds: () => ({ getWest: () => -160, getEast: () => -156, getNorth: () => 23, getSouth: () => 19 }),
    getCanvasContainer: () => canvasContainer,
    getOpacity: () => 1,
    _getMapId: () => 1,
    project: vi.fn(() => ({ x: 140, y: 95 })), unproject: vi.fn(() => wrappedCenter),
    jumpTo: vi.fn(),
    easeTo: vi.fn(),
    fitBounds: vi.fn(),
    queryRenderedFeatures: vi.fn(() => []),
    setStyle: vi.fn(() => { sources.clear(); layers.clear(); }),
    addSource: vi.fn((id, source) => sources.set(id, { ...source, setData: vi.fn() })),
    getSource: (id: string) => sources.get(id), removeSource: (id: string) => sources.delete(id),
    addLayer: (spec: { id: string }) => layers.set(spec.id, spec), getLayer: (id: string) => layers.get(id),
    removeLayer: (id: string) => layers.delete(id), moveLayer: vi.fn(), remove: vi.fn(),
  };
}

describe('native map host v1 bridge', () => {
  let map: ReturnType<typeof fakeMap>;
  let post: ReturnType<typeof vi.fn>;
  let bridge: MapHostBridge;

  beforeEach(() => {
    map = fakeMap();
    vi.mocked(createMap).mockReset().mockReturnValue(map as unknown as MapLibre);
    post = vi.fn();
    bridge = new MapHostBridge(document.createElement('div'), post);
  });

  it.each(['https://app.honua.local', 'honua-local://app'])('routes portable style resources through %s', native => {
    expect(resourceUrl(origin + '/offline/tiles/s/4/5/6', native)).toBe(native + '/offline/tiles/s/4/5/6');
    expect(resourceUrl(native + '/proxy/server/path', native)).toBe(native + '/proxy/server/path');
    expect(resourceUrl('https://tiles.example/a', native)).toBe(native + '/proxy/server/_public/https/tiles.example/a');
    const source = { type: 'vector', url: 'pmtiles://' + origin + '/offline/archive/world' };
    bridge.receive({ ...init, virtualResourceOrigin: native, styleJson: JSON.stringify({ ...style, sources: { world: source } }) });
    expect(map.setStyle).toHaveBeenCalledWith(expect.objectContaining({
      sources: { world: { ...source, url: 'pmtiles://' + native + '/offline/archive/world' } },
    }), { diff: false });
  });

  it('negotiates readiness once after style load and ignores the native snapshot style replay', () => {
    bridge.receive(JSON.stringify(init));
    expect(post).not.toHaveBeenCalled();
    expect(createMap).toHaveBeenCalledWith(expect.objectContaining({ center: [-158, 21], maxPitch: 85 }));
    map.emit('style.load');
    expect(post).toHaveBeenNthCalledWith(1, { type: 'ready', v: 1, camera });
    expect(post).toHaveBeenNthCalledWith(2, expect.objectContaining({ type: 'cameraIdle', camera, isUserGesture: false }));
    bridge.receive({ v: 1, type: 'setStyle', styleJson: init.styleJson });
    expect(map.setStyle).toHaveBeenCalledOnce();
    expect(map.setStyle).toHaveBeenCalledWith(style, { diff: false });
    map.emit('webglcontextlost');
    expect(post).toHaveBeenLastCalledWith({ type: 'rendererLost', v: 1, reason: 'webglcontextlost' });
    bridge.dispose();
    expect(map.remove).toHaveBeenCalledOnce();
  });

  it.each(['missing resource', 'malformed JSON'])('recovers from a %s initial style on the same map', failure => {
    bridge.receive({ ...init, styleUri: '/offline/styles/missing', styleJson: failure === 'malformed JSON' ? '{' : undefined });
    if (failure === 'missing resource') map.emit('error', { error: new Error('404') });
    expect(post.mock.calls.map(([message]) => message)).toEqual([
      expect.objectContaining({ type: 'error', code: 'StyleLoadFailed', isRecoverable: true }),
    ]);
    bridge.receive({ v: 1, type: 'setStyle', styleJson: init.styleJson });
    map.emit('style.load');
    expect(map.setStyle).toHaveBeenLastCalledWith(style, { diff: false });
    expect(createMap).toHaveBeenCalledOnce();
    expect(post.mock.calls.filter(([message]) => message.type === 'ready')).toHaveLength(1);
  });

  it('allows retry of the same style after a failed load', () => {
    bridge.receive(init);
    map.emit('style.load');
    const command = { v: 1, type: 'setStyle', styleUri: '/offline/styles/next' };
    bridge.receive(command);
    map.emit('error', { error: new Error('unavailable') });
    expect(post).toHaveBeenLastCalledWith(expect.objectContaining({ type: 'error', code: 'StyleLoadFailed', isRecoverable: true }));
    bridge.receive(command);
    expect(map.setStyle).toHaveBeenCalledTimes(3);
  });

  it('retains feature and annotation data, order, and changes received during a style replacement', () => {
    bridge.receive(init);
    const data = { type: 'FeatureCollection', features: [] };
    bridge.receive({ v: 1, type: 'applyLayerDiff', added: [layer], layerOrder: ['locations'] });
    bridge.receive({ v: 1, type: 'setFeatureLayerData', layerId: layer.id, inlineGeoJson: JSON.stringify(data) });
    bridge.receive({ v: 1, type: 'applyAnnotationDiff', added: [{ id: 'pin', annotationType: 'Point', coordinates: [camera.center] }] });
    expect(map.addSource).not.toHaveBeenCalled();
    map.emit('style.load');
    expect(map.getSource('honua:source:locations').data).toEqual(data);
    expect(map.getSource('honua:annotations').data.features[0].geometry).toEqual({ type: 'Point', coordinates: [-158, 21] });
    bridge.receive({ v: 1, type: 'setStyle', styleUri: '/offline/styles/replacement' });
    const virtualDataUri = origin + '/offline/features/observations';
    bridge.receive({ v: 1, type: 'setFeatureLayerData', layerId: layer.id, virtualDataUri });
    bridge.receive({ v: 1, type: 'applyAnnotationDiff', removedIds: ['pin'] });
    map.emit('style.load');
    expect(map.getSource('honua:source:locations').data).toBe(virtualDataUri);
    expect(map.getSource('honua:annotations')).toBeUndefined();
    expect(map.moveLayer).toHaveBeenCalledWith('honua:circle:locations', undefined);
    expect(post.mock.calls.filter(([message]) => message.type === 'ready')).toHaveLength(1);
    bridge.receive({ v: 1, type: 'applyLayerDiff', removedIds: [layer.id] });
    expect(map.getLayer('honua:circle:locations')).toBeUndefined();
    expect(map.getSource('honua:source:locations')).toBeUndefined();
  });

  it('clears invalidated feature data staged before the first layer descriptor', () => {
    bridge.receive(init);
    map.emit('style.load');
    const stagedUri = origin + '/offline/features/dynamic/staged?rev=1';
    const matching = { ...layer, id: 'matching' };
    for (const descriptor of [layer, matching]) {
      bridge.receive({ v: 1, type: 'setFeatureLayerData', layerId: descriptor.id, virtualDataUri: stagedUri });
    }
    bridge.receive({ v: 1, type: 'applyLayerDiff', removedIds: [layer.id] });
    bridge.receive({ v: 1, type: 'applyLayerDiff', added: [{ ...layer, filter: 'new' }, matching] });
    expect(map.getSource('honua:source:locations').data).toEqual({ type: 'FeatureCollection', features: [] });
    expect(map.getSource('honua:source:matching').data).toBe(stagedUri);
  });

  it.each([
    { sourceId: 'new-source' }, { sourceLocator: 'new-collection' }, { sourceCrs: 'EPSG:3857' },
    { filter: 'open = true' }, { filterLanguage: 'Cql2Text' }, { outFields: ['name'] },
  ])('discards stale feature data when a layer query changes: %o', change => {
    bridge.receive(init);
    const dataUri = origin + '/offline/features/dynamic/locations?rev=1';
    bridge.receive({ v: 1, type: 'applyLayerDiff', added: [layer] });
    bridge.receive({ v: 1, type: 'setFeatureLayerData', layerId: layer.id, virtualDataUri: dataUri });
    map.emit('style.load');
    bridge.receive({ v: 1, type: 'applyLayerDiff', updated: [{ ...layer, rendererHints: { opacity: 0.5 } }] });
    expect(map.getSource('honua:source:locations').data).toBe(dataUri);

    bridge.receive({ v: 1, type: 'setStyle', styleUri: '/offline/styles/changed' });
    bridge.receive({ v: 1, type: 'applyLayerDiff', updated: [{ ...layer, ...change }] });
    map.emit('style.load');
    expect(map.getSource('honua:source:locations').data).toEqual({ type: 'FeatureCollection', features: [] });
  });

  it('maps logical feature IDs to rendered layers for spatial queries and correlates failed requests', () => {
    bridge.receive(init);
    map.emit('style.load');
    bridge.receive({ v: 1, type: 'applyLayerDiff', added: [layer] });
    const request = { v: 1, type: 'queryRenderedFeatures', requestId: 'q1', point: { x: 30, y: 20 }, hitRadiusDips: 5, layerIds: [layer.id] };
    const geometry = { type: 'Point', coordinates: [-158, 21] };
    map.queryRenderedFeatures.mockReturnValueOnce([{ id: 42, layer: { id: 'honua:circle:locations' }, geometry, properties: { observer: 'M' } }]);
    bridge.receive(request);
    expect(map.queryRenderedFeatures).toHaveBeenCalledWith([[25, 15], [35, 25]], { layers: ['honua:fill:locations', 'honua:line:locations', 'honua:circle:locations'] });
    expect(post).toHaveBeenLastCalledWith({ v: 1, type: 'rpcResponse', requestId: 'q1', success: true, features: [
      expect.objectContaining({ id: '42', layerId: 'locations', sourceId: 'observations', geometry }),
    ] });
    map.queryRenderedFeatures.mockImplementationOnce(() => { throw new Error('style unavailable'); });
    bridge.receive(request);
    expect(post).toHaveBeenLastCalledWith({ type: 'rpcResponse', v: 1, requestId: 'q1', success: false, errorMessage: 'style unavailable' });
  });

  it('projects in logical pixels, unprojects wrapped longitude, and rejects unknown commands and versions', () => {
    bridge.receive(init);
    bridge.receive({ v: 1, type: 'project', requestId: 'p', coordinate: camera.center });
    expect(map.project).toHaveBeenCalledWith([-158, 21]);
    expect(post).toHaveBeenLastCalledWith({ type: 'rpcResponse', v: 1, requestId: 'p', success: true, screenPoint: { x: 140, y: 95 } });
    bridge.receive({ v: 1, type: 'unproject', requestId: 'u', point: { x: 140, y: 95 } });
    expect(post).toHaveBeenLastCalledWith({ type: 'rpcResponse', v: 1, requestId: 'u', success: true, coordinate: camera.center });
    for (const invalid of [{ v: 1, type: 'other' }, { ...init, v: 2 }]) {
      bridge.receive(invalid);
      expect(post).toHaveBeenLastCalledWith(expect.objectContaining({ type: 'error', v: 1, code: 'BridgeProtocolError' }));
    }
  });

  it('routes external resources through the native public-host allowlist and preserves offline resource paths', () => {
    expect(resourceUrl('https://tiles.test:8443/assets/glyph.pbf?rev=3', origin)).toBe(origin + '/proxy/server/_public/https/tiles.test:8443/assets/glyph.pbf?rev=3');
    expect(resourceUrl('/offline/tiles/map/0/0/0', origin)).toBe(origin + '/offline/tiles/map/0/0/0');
    expect(resourceUrl('pmtiles://' + origin + '/offline/pmtiles/map', origin)).toBe('pmtiles://' + origin + '/offline/pmtiles/map');
    const proxiedArchive = 'pmtiles://' + origin + '/proxy/server/_public/https/tiles.test/region.pmtiles';
    expect(resourceUrl('pmtiles://https://tiles.test/region.pmtiles', origin)).toBe(proxiedArchive);
    expect(resourceUrl(proxiedArchive + '/0/0/0', origin)).toBe(proxiedArchive + '/0/0/0');
    expect(() => resourceUrl('pmtiles://https://name:secret@tiles.test/a', origin)).toThrow('Unsupported');
    expect(() => resourceUrl('https://name:secret@tiles.test/a', origin)).toThrow('Unsupported');
  });

  it('wires showUserLocation and trackingMode from init through setUserLocation updates and disposal', () => {
    const container = document.createElement('div');
    bridge = new MapHostBridge(container, post);
    bridge.receive({
      ...init,
      showUserLocation: true,
      trackingMode: 'FollowWithHeading',
    });

    expect(bridge.userLocationVisible).toBe(true);
    expect(bridge.userLocationTrackingMode).toBe('FollowWithHeading');
    expect(container.dataset.showUserLocation).toBe('true');
    expect(container.dataset.trackingMode).toBe('FollowWithHeading');

    bridge.receive({
      v: 1,
      type: 'setUserLocation',
      coordinate: { latitude: 21.31, longitude: -157.86 },
      accuracyMeters: 4.5,
      headingDegrees: 135,
      isVisible: true,
      trackingMode: 'FollowWithHeading',
    });

    const marker = map.getCanvasContainer().querySelector('.honua-user-location') as HTMLElement | null;
    expect(marker).not.toBeNull();
    expect(marker?.dataset.trackingMode).toBe('FollowWithHeading');
    expect(marker?.dataset.accuracyMeters).toBe('4.5');
    expect(marker?.dataset.headingDegrees).toBe('135');
    expect(map.jumpTo).toHaveBeenLastCalledWith({ center: [-157.86, 21.31], bearing: 135 });

    bridge.receive({
      v: 1,
      type: 'setUserLocation',
      coordinate: { latitude: 21.32, longitude: -157.87 },
      isVisible: false,
      trackingMode: 'None',
    });
    expect(bridge.userLocationVisible).toBe(false);
    expect(bridge.userLocationTrackingMode).toBe('None');
    expect(map.getCanvasContainer().querySelector('.honua-user-location')).toBeNull();

    bridge.receive({ ...init, trackingMode: 'InvalidMode' });
    expect(post).toHaveBeenLastCalledWith(expect.objectContaining({
      type: 'error',
      code: 'InitializationFailed',
      isRecoverable: false,
    }));

    bridge.dispose();
    expect(container.dataset.showUserLocation).toBeUndefined();
    expect(container.dataset.trackingMode).toBeUndefined();
  });
});
