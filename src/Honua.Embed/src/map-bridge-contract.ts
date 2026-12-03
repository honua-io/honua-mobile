// JSON wire shapes shared with HonuaMapBridgeProtocol.cs.
export type UserLocationTrackingMode = 'None' | 'Follow' | 'FollowWithHeading';
export type MapErrorCode =
  | 'Unknown'
  | 'RuntimeUnavailable'
  | 'StyleLoadFailed'
  | 'RendererLost'
  | 'BridgeProtocolError'
  | 'ResourceLoadFailed'
  | 'QueryFailed'
  | 'InitializationFailed';

export interface Coordinate { latitude: number; longitude: number }
export interface ScreenPoint { x: number; y: number }
export interface Camera { center: Coordinate; zoom: number; bearing: number; pitch: number }
export interface Bounds { minX: number; minY: number; maxX: number; maxY: number; crs?: string }
export interface ViewportTransform extends Camera {
  viewportWidthDips: number;
  viewportHeightDips: number;
  visibleBounds?: Bounds;
}
export interface RenderedFeature {
  layerId: string;
  id?: string;
  sourceId?: string;
  sourceLayer?: string;
  geometryType?: string;
  geometry?: unknown;
  properties?: Record<string, unknown>;
}
interface Transition { animate?: boolean; durationMs?: number }
interface MapStyle { styleJson?: string; styleUri?: string }
export interface Interaction { isInteractive: boolean; minZoom: number; maxZoom: number }
export interface LayerDescriptor {
  id: string; kind: 'Feature' | 'VectorTile' | 'RasterTile'; sourceId: string;
  sourceProtocol: string; sourceLocator?: string; sourceCrs?: string; displayCrs?: string;
  filter?: string; filterLanguage?: string; outFields?: string[]; isVisible: boolean; zIndex: number;
  rendererHints?: Record<string, unknown>;
}
export interface AnnotationStyle {
  fillColor?: string;
  strokeColor: string;
  strokeWidth: number;
  opacity: number;
  textColor: string;
  textSize: number;
}
export interface Annotation {
  id: string; annotationType: 'Point' | 'Text' | 'Polyline' | 'Polygon'; coordinates: Coordinate[];
  text?: string; style?: AnnotationStyle;
  metadata?: Record<string, unknown>;
}
export interface Diff<T> { added?: T[]; updated?: T[]; removedIds?: string[] }
export type HostMessage = { v: number } & (
  | { type: 'init'; camera: Camera; virtualResourceOrigin?: string; showUserLocation: boolean; trackingMode: UserLocationTrackingMode } & Interaction & MapStyle
  | { type: 'setStyle' } & MapStyle
  | { type: 'setCamera' } & Partial<Camera> & Transition
  | { type: 'fitBounds'; bounds: Bounds; paddingTopDips: number; paddingRightDips: number; paddingBottomDips: number; paddingLeftDips: number; maxZoom?: number } & Transition
  | { type: 'applyLayerDiff'; layerOrder?: string[] } & Diff<LayerDescriptor>
  | { type: 'applyAnnotationDiff' } & Diff<Annotation>
  | { type: 'setFeatureLayerData'; layerId: string; virtualDataUri?: string; inlineGeoJson?: string }
  | { type: 'setUserLocation'; coordinate?: Coordinate; accuracyMeters?: number; headingDegrees?: number; isVisible: boolean; trackingMode: UserLocationTrackingMode }
  | { type: 'setInteractionOptions' } & Interaction
  | { type: 'queryRenderedFeatures'; requestId: string; point: ScreenPoint; hitRadiusDips: number; layerIds?: string[] }
  | { type: 'project'; requestId: string; coordinate: Coordinate }
  | { type: 'unproject'; requestId: string; point: ScreenPoint }
);
export type ClientMessage = { v: number } & (
  | { type: 'ready'; camera?: Camera }
  | { type: 'cameraChanged'; camera: Camera; isUserGesture: boolean; viewportTransform?: ViewportTransform }
  | { type: 'cameraIdle'; camera: Camera; isUserGesture: boolean; viewportTransform?: ViewportTransform }
  | { type: 'featureTapped'; coordinate: Coordinate; screenPoint: ScreenPoint; features: RenderedFeature[] }
  | { type: 'mapTapped'; coordinate: Coordinate; screenPoint: ScreenPoint }
  | { type: 'mapLongPressed'; coordinate: Coordinate; screenPoint: ScreenPoint }
  | { type: 'rpcResponse'; requestId: string; success: boolean; errorMessage?: string; features?: RenderedFeature[]; coordinate?: Coordinate; screenPoint?: ScreenPoint }
  | { type: 'error'; code: MapErrorCode; message: string; isRecoverable: boolean }
  | { type: 'rendererLost'; reason?: string }
);
export function position(point: Coordinate): [number, number] { return [point.longitude, point.latitude]; }
export function coordinate(point: { lng: number; lat: number }): Coordinate { return { latitude: point.lat, longitude: point.lng }; }
