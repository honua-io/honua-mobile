import { Marker, MercatorCoordinate, type Map as MapLibre, type StyleSpecification } from 'maplibre-gl';
import { createMap, blankStyle, setGestures } from './map-engine';
import { MapOverlays } from './map-overlays';
import {
  coordinate,
  position,
  type Bounds,
  type ClientMessage,
  type Coordinate,
  type HostMessage,
  type ScreenPoint,
  type UserLocationTrackingMode,
} from './map-bridge-contract';

const nativeOrigin = 'https://honua-local.invalid';
const validTrackingModes = new Set<UserLocationTrackingMode>(['None', 'Follow', 'FollowWithHeading']);

function normalizeTrackingMode(mode: unknown, fallback: UserLocationTrackingMode = 'None'): UserLocationTrackingMode {
  if (mode === undefined) return fallback;
  if (typeof mode === 'string' && validTrackingModes.has(mode as UserLocationTrackingMode)) {
    return mode as UserLocationTrackingMode;
  }
  throw new Error('Unsupported user location tracking mode ' + String(mode));
}

function resourceOrigin(url: URL) {
  return url.protocol === 'honua-local:' && url.host === 'app' ? 'honua-local://app' : url.origin;
}

export function resourceUrl(input: string, origin: string) {
  if (input.startsWith('data:') || input.startsWith('blob:')) return input;
  // The PMTiles protocol fetches byte ranges itself, bypassing MapLibre's transformRequest.
  // Rewrite the archive address inside the protocol URL before handing it to the plugin.
  const prefix = input.startsWith('pmtiles://') ? 'pmtiles://' : '';
  const url = new URL(input.slice(prefix.length), origin);
  if (url.username || url.password) throw new Error('Unsupported map resource URL');
  const source = resourceOrigin(url);
  if (source === origin) return prefix + url.href;
  if (!['https:', 'http:'].includes(url.protocol)) throw new Error('Unsupported map resource URL');
  const virtualPath = /^\/(offline|proxy)\//.test(url.pathname);
  if (virtualPath && (source === nativeOrigin || source === location.origin)) return prefix + origin + url.pathname + url.search;
  if (source === location.origin) return prefix + url.href;
  return prefix + origin + '/proxy/server/_public/' + url.protocol.slice(0, -1) + '/' + url.host + url.pathname + url.search;
}

function readStyle(message: { styleUri?: string; styleJson?: string }, origin: string): string | StyleSpecification {
  if (message.styleJson) {
    const style = JSON.parse(message.styleJson) as StyleSpecification;
    for (const source of Object.values(style.sources ?? {})) {
      if ('url' in source && typeof source.url === 'string' && source.url.startsWith('pmtiles://')) {
        source.url = resourceUrl(source.url, origin);
      }
    }
    return style;
  }
  if (message.styleUri) return resourceUrl(message.styleUri, origin);
  return blankStyle();
}

function fitCoordinates(bounds: Bounds): [[number, number], [number, number]] {
  const crs = (bounds.crs ?? 'EPSG:4326').toUpperCase();
  if (['EPSG:4326', 'OGC:CRS84', 'CRS:84'].includes(crs)) return [[bounds.minX, bounds.minY], [bounds.maxX, bounds.maxY]];
  if (['EPSG:3857', 'EPSG:102100'].includes(crs)) {
    const circumference = 2 * Math.PI * 6378137;
    const degrees = (x: number, y: number): [number, number] => new MercatorCoordinate(0.5 + x / circumference, 0.5 - y / circumference).toLngLat().toArray();
    return [degrees(bounds.minX, bounds.minY), degrees(bounds.maxX, bounds.maxY)];
  }
  throw new Error('Unsupported fitBounds CRS ' + crs);
}

export class MapHostBridge {
  private map?: MapLibre;
  private overlays?: MapOverlays;
  private userMarker?: Marker;
  private userLocation?: { coordinate: Coordinate; accuracyMeters?: number; headingDegrees?: number };
  private showUserLocation = false;
  private trackingMode: UserLocationTrackingMode = 'None';
  private origin = nativeOrigin;
  private ready = false;
  private loadingStyle = false;
  private styleKey?: string;
  private lastMove = -Infinity;

  constructor(private readonly container: HTMLElement, private readonly post: (message: Record<string, unknown>) => void,
    private readonly onMapCreated?: (map: MapLibre) => void) {}

  get userLocationVisible() { return this.showUserLocation; }

  get userLocationTrackingMode() { return this.trackingMode; }

  private emit<T extends ClientMessage['type']>(type: T, payload: Omit<Extract<ClientMessage, { type: T }>, 'v' | 'type'>) {
    this.post({ type, v: 1, ...payload });
  }

  receive(input: unknown) {
    let message: HostMessage | undefined;
    try {
      const value = typeof input === 'string' ? JSON.parse(input) : input;
      if (!value || typeof value !== 'object' || value.v !== 1 || typeof value.type !== 'string') throw new Error('Expected a v1 map bridge command');
      message = value as HostMessage;
      this.dispatch(message);
    } catch (error) {
      const diagnostic = error instanceof Error ? error.message : String(error);
      if (message && 'requestId' in message) this.emit('rpcResponse', { requestId: message.requestId, success: false, errorMessage: diagnostic });
      else this.emit('error', { code: message?.type === 'setStyle' ? 'StyleLoadFailed' : message?.type === 'init' ? 'InitializationFailed' : 'BridgeProtocolError',
        message: diagnostic, isRecoverable: message?.type !== 'init' });
    }
  }

  dispose() {
    this.overlays?.dispose();
    this.userMarker?.remove();
    this.map?.remove();
    this.map = undefined;
    this.overlays = undefined;
    this.userMarker = undefined;
    this.userLocation = undefined;
    this.showUserLocation = false;
    this.trackingMode = 'None';
    delete this.container.dataset.showUserLocation;
    delete this.container.dataset.trackingMode;
    this.ready = false;
    this.loadingStyle = false;
    this.styleKey = undefined;
    this.lastMove = -Infinity;
  }

  private init(message: Extract<HostMessage, { type: 'init' }>) {
    const nextOrigin = resourceOrigin(new URL(message.virtualResourceOrigin ?? nativeOrigin));
    const nextShowUserLocation = Boolean(message.showUserLocation);
    const nextTrackingMode = normalizeTrackingMode(message.trackingMode);
    this.dispose();
    this.origin = nextOrigin;
    this.showUserLocation = nextShowUserLocation;
    this.trackingMode = nextTrackingMode;
    const map = createMap({ container: this.container,
      center: position(message.camera.center), zoom: message.camera.zoom, bearing: message.camera.bearing, pitch: message.camera.pitch,
      minZoom: message.minZoom, maxZoom: message.maxZoom, maxPitch: 85, interactive: message.isInteractive,
      transformRequest: url => ({ url: resourceUrl(url, this.origin) }) });
    this.map = map;
    this.onMapCreated?.(map);
    this.overlays = new MapOverlays(map, this.origin);
    this.syncUserLocation(map);
    map.on('error', event => {
      if (this.loadingStyle) this.styleKey = undefined;
      this.emit('error', { code: this.loadingStyle ? 'StyleLoadFailed' : 'ResourceLoadFailed', message: event.error.message, isRecoverable: true });
    });
    map.on('webglcontextlost', () => this.emit('rendererLost', { reason: 'webglcontextlost' }));
    map.on('style.load', () => {
      this.loadingStyle = false;
      this.overlays?.styleLoaded();
      if (!this.ready) {
        this.ready = true;
        this.emit('ready', { camera: this.camera(map) });
        this.cameraEvent(map, 'cameraIdle', false);
      }
    });
    map.on('move', event => {
      const now = performance.now();
      if (!this.ready || now - this.lastMove < 1000 / 30) return;
      this.lastMove = now;
      this.cameraEvent(map, 'cameraChanged', Boolean(event.originalEvent));
    });
    map.on('moveend', event => {
      if (this.ready) this.cameraEvent(map, 'cameraIdle', Boolean(event.originalEvent));
    });
    map.on('resize', () => { if (this.ready && !map.isMoving()) this.cameraEvent(map, 'cameraIdle', false); });
    map.on('click', event => {
      const { x, y } = event.point;
      const payload = { coordinate: coordinate(event.lngLat.wrap()), screenPoint: { x, y } };
      const features = this.query(map, { x, y }, 0);
      if (features.length) this.emit('featureTapped', { ...payload, features });
      else this.emit('mapTapped', payload);
    });
    map.on('contextmenu', event => {
      event.preventDefault();
      this.emit('mapLongPressed', { coordinate: coordinate(event.lngLat.wrap()), screenPoint: { x: event.point.x, y: event.point.y } });
    });
    this.setStyle(map, message);
  }

  private syncUserLocation(map: MapLibre) {
    this.container.dataset.showUserLocation = String(this.showUserLocation);
    this.container.dataset.trackingMode = this.trackingMode;
    if (this.showUserLocation && this.userLocation) {
      if (!this.userMarker) {
        const element = document.createElement('div');
        element.className = 'honua-user-location';
        element.setAttribute('aria-label', 'User location');
        this.userMarker = new Marker({ element });
      }
      const element = this.userMarker.getElement();
      element.dataset.trackingMode = this.trackingMode;
      if (this.userLocation.accuracyMeters != null) element.dataset.accuracyMeters = String(this.userLocation.accuracyMeters);
      else delete element.dataset.accuracyMeters;
      if (this.userLocation.headingDegrees != null) element.dataset.headingDegrees = String(this.userLocation.headingDegrees);
      else delete element.dataset.headingDegrees;
      this.userMarker.setLngLat(position(this.userLocation.coordinate)).addTo(map);
      if (this.trackingMode === 'Follow' || this.trackingMode === 'FollowWithHeading') {
        map.jumpTo({
          center: position(this.userLocation.coordinate),
          ...(this.trackingMode === 'FollowWithHeading' && this.userLocation.headingDegrees != null && { bearing: this.userLocation.headingDegrees }),
        });
      }
    } else {
      this.userMarker?.remove();
      this.userMarker = undefined;
    }
  }

  private setStyle(map: MapLibre, message: { styleJson?: string; styleUri?: string }) {
    const key = JSON.stringify([message.styleJson, message.styleUri]);
    if (this.styleKey === key) return;
    try {
      const style = readStyle(message, this.origin);
      this.loadingStyle = true;
      this.overlays?.changingStyle();
      this.styleKey = key;
      map.setStyle(style, { diff: false });
    } catch (error) {
      this.styleKey = undefined;
      this.emit('error', { code: 'StyleLoadFailed', message: error instanceof Error ? error.message : String(error), isRecoverable: true });
    }
  }

  private camera(map: MapLibre) {
    return { center: coordinate(map.getCenter().wrap()), zoom: map.getZoom(), bearing: map.getBearing(), pitch: map.getPitch() };
  }

  private cameraEvent(map: MapLibre, type: 'cameraChanged' | 'cameraIdle', isUserGesture: boolean) {
    const camera = this.camera(map);
    const bounds = map.getBounds();
    const visibleBounds = { minX: bounds.getWest(), minY: bounds.getSouth(), maxX: bounds.getEast(), maxY: bounds.getNorth(), crs: 'EPSG:4326' };
    this.emit(type, { camera, isUserGesture, viewportTransform: { ...camera, viewportWidthDips: this.container.clientWidth,
      viewportHeightDips: this.container.clientHeight, visibleBounds } });
  }

  private query(map: MapLibre, point: ScreenPoint, radius: number, ids?: string[]) {
    const { x, y } = point;
    const layers = ids && this.overlays!.styleLayerIds(ids);
    if (layers && layers.length === 0) return [];
    const features = map.queryRenderedFeatures(radius > 0 ? [[x - radius, y - radius], [x + radius, y + radius]] : [x, y], layers ? { layers } : {});
    return features.map(feature => this.overlays!.selection(feature));
  }

  private dispatch(message: HostMessage) {
    if (message.type === 'init') { this.init(message); return; }
    const map = this.map;
    if (!map || !this.overlays) throw new Error('Map host needs initialization');
    switch (message.type) {
      case 'setStyle': this.setStyle(map, message); return;
      case 'setCamera': {
        const options = { ...(message.center && { center: position(message.center) }),
          ...(message.zoom != null && { zoom: message.zoom }), ...(message.pitch != null && { pitch: message.pitch }),
          ...(message.bearing != null && { bearing: message.bearing }) };
        if (message.animate) map.easeTo({ ...options, ...(message.durationMs != null && { duration: message.durationMs }) });
        else map.jumpTo(options);
        return;
      }
      case 'fitBounds':
        map.fitBounds(fitCoordinates(message.bounds), { padding: { top: message.paddingTopDips, right: message.paddingRightDips,
          bottom: message.paddingBottomDips, left: message.paddingLeftDips }, ...(message.maxZoom != null && { maxZoom: message.maxZoom }),
          ...(message.durationMs != null && { duration: message.durationMs }), animate: message.animate ?? false });
        return;
      case 'setInteractionOptions':
        if (message.minZoom > map.getMaxZoom()) map.setMaxZoom(message.maxZoom);
        map.setMinZoom(message.minZoom);
        map.setMaxZoom(message.maxZoom);
        setGestures(map, message.isInteractive);
        return;
      case 'applyLayerDiff': this.overlays.applyLayers(message); return;
      case 'applyAnnotationDiff': this.overlays.applyAnnotations(message); return;
      case 'setFeatureLayerData':
        if (message.virtualDataUri) this.overlays.featureData(message.layerId, resourceUrl(message.virtualDataUri, this.origin));
        else if (message.inlineGeoJson) this.overlays.featureData(message.layerId, JSON.parse(message.inlineGeoJson));
        else this.overlays.featureData(message.layerId, { type: 'FeatureCollection', features: [] });
        return;
      case 'setUserLocation': {
        const nextTrackingMode = normalizeTrackingMode(message.trackingMode, this.trackingMode);
        if (typeof message.isVisible === 'boolean') this.showUserLocation = message.isVisible;
        this.trackingMode = nextTrackingMode;
        this.userLocation = message.coordinate
          ? { coordinate: message.coordinate, accuracyMeters: message.accuracyMeters, headingDegrees: message.headingDegrees }
          : undefined;
        this.syncUserLocation(map);
        return;
      }
      case 'queryRenderedFeatures':
        this.emit('rpcResponse', { requestId: message.requestId, success: true, features: this.query(map, message.point, message.hitRadiusDips, message.layerIds) });
        return;
      case 'project': {
        const { x, y } = map.project(position(message.coordinate));
        this.emit('rpcResponse', { requestId: message.requestId, success: true, screenPoint: { x, y } });
        return;
      }
      case 'unproject':
        this.emit('rpcResponse', { requestId: message.requestId, success: true, coordinate: coordinate(map.unproject([message.point.x, message.point.y]).wrap()) });
        return;
      default: throw new Error('Unknown map bridge command');
    }
  }
}
