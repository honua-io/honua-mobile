// JSON wire shapes shared with HonuaMapBridgeProtocol.cs.
export interface Coordinate { latitude: number; longitude: number }
export interface ScreenPoint { x: number; y: number }
export interface Camera { center: Coordinate; zoom: number; bearing: number; pitch: number }
export interface Bounds { minX: number; minY: number; maxX: number; maxY: number; crs?: string }
interface Transition { animate?: boolean; durationMs?: number }
interface MapStyle { styleJson?: string; styleUri?: string }
export interface Interaction { isInteractive: boolean; minZoom: number; maxZoom: number }
export interface LayerDescriptor {
  id: string; kind: 'Feature' | 'VectorTile' | 'RasterTile'; sourceId: string;
  sourceProtocol: string; sourceLocator?: string; sourceCrs?: string; displayCrs?: string;
  filter?: string; filterLanguage?: string; outFields?: string[]; isVisible: boolean; zIndex: number;
  rendererHints?: Record<string, unknown>;
}
export interface Annotation {
  id: string; annotationType: 'Point' | 'Text' | 'Polyline' | 'Polygon'; coordinates: Coordinate[];
  text?: string; style?: { fillColor?: string; strokeColor: string; strokeWidth: number; opacity: number; textColor: string; textSize: number };
  metadata?: Record<string, unknown>;
}
export interface Diff<T> { added?: T[]; updated?: T[]; removedIds?: string[] }
export type HostMessage = { v: number } & (
  | { type: 'init'; camera: Camera; virtualResourceOrigin?: string } & Interaction & MapStyle
  | { type: 'setStyle' } & MapStyle
  | { type: 'setCamera' } & Partial<Camera> & Transition
  | { type: 'fitBounds'; bounds: Bounds; paddingTopDips: number; paddingRightDips: number; paddingBottomDips: number; paddingLeftDips: number; maxZoom?: number } & Transition
  | { type: 'applyLayerDiff'; layerOrder?: string[] } & Diff<LayerDescriptor>
  | { type: 'applyAnnotationDiff' } & Diff<Annotation>
  | { type: 'setFeatureLayerData'; layerId: string; virtualDataUri?: string; inlineGeoJson?: string }
  | { type: 'setUserLocation'; coordinate?: Coordinate; accuracyMeters?: number; headingDegrees?: number; isVisible: boolean; trackingMode: string }
  | { type: 'setInteractionOptions' } & Interaction
  | { type: 'queryRenderedFeatures'; requestId: string; point: ScreenPoint; hitRadiusDips: number; layerIds?: string[] }
  | { type: 'project'; requestId: string; coordinate: Coordinate }
  | { type: 'unproject'; requestId: string; point: ScreenPoint }
);
export function position(point: Coordinate): [number, number] { return [point.longitude, point.latitude]; }
export function coordinate(point: { lng: number; lat: number }): Coordinate { return { latitude: point.lat, longitude: point.lng }; }
