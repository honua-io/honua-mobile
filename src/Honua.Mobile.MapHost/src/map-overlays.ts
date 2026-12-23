import { Marker, type GeoJSONSource, type LayerSpecification, type Map as MapLibre, type MapGeoJSONFeature } from 'maplibre-gl';
import type { Feature, FeatureCollection, GeoJSON, Geometry } from 'geojson';
import { position, type Annotation, type Diff, type LayerDescriptor } from './map-bridge-contract';

const empty: FeatureCollection = { type: 'FeatureCollection', features: [] };
const annotationSource = 'honua:annotations';
// The map engine turns feature ids into numbers, so the exact id travels as a property. The native side writes the same name.
const exactIdProperty = 'honua:id';

function sourceId(id: string) { return 'honua:source:' + id; }
function layerId(id: string, kind: string) { return 'honua:' + kind + ':' + id; }
function textHint(layer: LayerDescriptor, key: string) {
  const value = layer.rendererHints?.[key];
  return typeof value === 'string' && value ? value : undefined;
}

function sameFeatureQuery(a: LayerDescriptor, b: LayerDescriptor) {
  const aFields = a.outFields ?? ['*'];
  const bFields = b.outFields ?? ['*'];
  return a.kind === b.kind && a.sourceId === b.sourceId && a.sourceProtocol === b.sourceProtocol
    && a.sourceLocator === b.sourceLocator && a.sourceCrs?.toLowerCase() === b.sourceCrs?.toLowerCase()
    && a.displayCrs?.toLowerCase() === b.displayCrs?.toLowerCase() && a.filter === b.filter
    && a.filterLanguage === b.filterLanguage && aFields.length === bFields.length
    && aFields.every((field, i) => field === bFields[i]);
}

export class MapOverlays {
  private readonly layers = new Map<string, LayerDescriptor>();
  private readonly data = new Map<string, GeoJSON | string>();
  private readonly drawn = new Map<string, LayerDescriptor>();
  private readonly annotations = new Map<string, Annotation>();
  private readonly labels = new Map<string, Marker>();
  private order?: string[];
  private loaded = false;

  constructor(private readonly map: MapLibre, private readonly origin: string) {}

  changingStyle() { this.loaded = false; }

  styleLoaded() {
    this.loaded = true;
    this.drawn.clear();
    for (const descriptor of this.layers.values()) this.draw(descriptor);
    this.reorder();
    this.drawAnnotations();
  }

  dispose() {
    for (const marker of this.labels.values()) marker.remove();
    this.labels.clear();
  }

  applyLayers(diff: Diff<LayerDescriptor> & { layerOrder?: string[] }) {
    for (const id of diff.removedIds ?? []) {
      this.remove(id);
      this.layers.delete(id);
      this.data.delete(id);
    }
    for (const layer of [...diff.added ?? [], ...diff.updated ?? []]) {
      const old = this.layers.get(layer.id);
      if (old && !sameFeatureQuery(old, layer)) this.data.delete(layer.id);
      this.remove(layer.id);
      this.layers.set(layer.id, layer);
      if (this.loaded) this.draw(layer);
    }
    if (diff.layerOrder) this.order = diff.layerOrder;
    if (this.loaded) this.reorder();
  }

  featureData(id: string, data: GeoJSON | string) {
    this.data.set(id, data);
    if (this.loaded && this.layers.get(id)?.kind === 'Feature') this.map.getSource<GeoJSONSource>(sourceId(id))?.setData(data);
  }

  selection(feature: MapGeoJSONFeature) {
    const layer = this.drawn.get(feature.layer.id);
    const { [exactIdProperty]: exactId, ...properties } = feature.properties ?? {};
    const id = exactId ?? feature.id;
    return { layerId: layer?.id ?? feature.layer.id, id: id == null ? undefined : String(id),
      sourceId: layer?.sourceId ?? feature.source, sourceLayer: feature.sourceLayer,
      geometryType: feature.geometry.type, geometry: feature.geometry, properties };
  }

  styleLayerIds(ids: string[]) {
    return ids.flatMap(id => this.layers.has(id)
      ? [...this.drawn].filter(([, layer]) => layer.id === id).map(([rendered]) => rendered)
      : this.map.getLayer(id) ? [id] : []);
  }

  private reorder() {
    const order = this.order ?? [...this.layers.values()].sort((a, b) => a.zIndex - b.zIndex).map(layer => layer.id);
    const before = this.map.getLayer(annotationSource + ':fill') ? annotationSource + ':fill' : undefined;
    for (const id of this.styleLayerIds(order)) this.map.moveLayer(id, before);
  }

  private remove(id: string) {
    if (!this.loaded) return;
    for (const [rendered, descriptor] of this.drawn) {
      if (descriptor.id !== id) continue;
      this.map.removeLayer(rendered);
      this.drawn.delete(rendered);
    }
    if (this.map.getSource(sourceId(id))) this.map.removeSource(sourceId(id));
  }

  private draw(layer: LayerDescriptor) {
    const source = sourceId(layer.id);
    const encoded = encodeURIComponent(layer.sourceId);
    const kind = layer.kind;
    const visibility = layer.isVisible ? 'visible' : 'none';
    const opacity = typeof layer.rendererHints?.opacity === 'number' ? Math.max(0, Math.min(1, layer.rendererHints.opacity)) : 1;
    const color = textHint(layer, 'color') ?? '#14758b';
    if (kind === 'Feature') {
      this.map.addSource(source, { type: 'geojson', data: this.data.get(layer.id) ?? empty });
    } else {
      const type = kind === 'RasterTile' ? 'raster' : 'vector';
      const tileOptions = layer.sourceProtocol.toLowerCase() === 'pmtiles'
        ? { url: 'pmtiles://' + this.origin + '/offline/pmtiles/' + encoded }
        : { tiles: [this.origin + '/offline/tiles/' + encoded + '/{z}/{x}/{y}'] };
      this.map.addSource(source, type === 'vector' ? { type, ...tileOptions } : { type, ...tileOptions, tileSize: 256 });
    }
    const base = { source, layout: { visibility } } as const;
    const vector = kind === 'VectorTile' ? { 'source-layer': textHint(layer, 'sourceLayer') ?? layer.sourceId } : {};
    const specs: LayerSpecification[] = kind === 'RasterTile'
      ? [{ ...base, type: 'raster', id: layerId(layer.id, 'raster'), paint: { 'raster-opacity': opacity } }]
      : [
        { ...base, ...vector, type: 'fill', id: layerId(layer.id, 'fill'), filter: ['==', '$type', 'Polygon'], paint: { 'fill-color': color, 'fill-opacity': opacity * 0.45 } },
        { ...base, ...vector, type: 'line', id: layerId(layer.id, 'line'), filter: ['==', '$type', 'LineString'], paint: { 'line-color': color, 'line-opacity': opacity, 'line-width': 2 } },
        { ...base, ...vector, type: 'circle', id: layerId(layer.id, 'circle'), filter: ['==', '$type', 'Point'], paint: { 'circle-color': color, 'circle-opacity': opacity, 'circle-radius': 6 } },
      ];
    for (const spec of specs) {
      this.map.addLayer(spec);
      this.drawn.set(spec.id, layer);
    }
  }

  applyAnnotations(diff: Diff<Annotation>) {
    for (const id of diff.removedIds ?? []) this.annotations.delete(id);
    for (const item of [...diff.added ?? [], ...diff.updated ?? []]) this.annotations.set(item.id, item);
    if (this.loaded) this.drawAnnotations();
  }

  private drawAnnotations() {
    const features: Feature[] = [];
    for (const label of this.labels.values()) label.remove();
    this.labels.clear();
    for (const item of this.annotations.values()) {
      const coords = item.coordinates.map(position);
      if (!coords.length) continue;
      if (item.annotationType === 'Text') {
        const element = document.createElement('span');
        element.className = 'honua-annotation-text';
        element.textContent = item.text ?? '';
        if (item.style) {
          element.style.color = item.style.textColor;
          element.style.fontSize = item.style.textSize + 'px';
          element.style.opacity = String(item.style.opacity);
        }
        this.labels.set(item.id, new Marker({ element }).setLngLat(coords[0]).addTo(this.map));
        continue;
      }
      let geometry: Geometry;
      switch (item.annotationType) {
        case 'Point': geometry = { type: 'Point', coordinates: coords[0] }; break;
        case 'Polyline': geometry = { type: 'LineString', coordinates: coords }; break;
        case 'Polygon': geometry = { type: 'Polygon', coordinates: [[...coords, coords[0]]] }; break;
      }
      features.push({ type: 'Feature', id: item.id, geometry, properties: { ...item.metadata, ...item.style, [exactIdProperty]: item.id } });
    }
    const data: FeatureCollection = { type: 'FeatureCollection', features };
    const source = this.map.getSource<GeoJSONSource>(annotationSource);
    if (source) { source.setData(data); return; }
    if (!features.length) return;
    this.map.addSource(annotationSource, { type: 'geojson', data });
    this.map.addLayer({ id: annotationSource + ':fill', source: annotationSource, type: 'fill', filter: ['==', '$type', 'Polygon'],
      paint: { 'fill-color': ['coalesce', ['get', 'fillColor'], '#30748a'], 'fill-opacity': ['coalesce', ['get', 'opacity'], 1] } });
    this.map.addLayer({ id: annotationSource + ':stroke', source: annotationSource, type: 'line', filter: ['!=', '$type', 'Point'],
      paint: { 'line-color': ['coalesce', ['get', 'strokeColor'], '#30748a'], 'line-width': ['coalesce', ['get', 'strokeWidth'], 2], 'line-opacity': ['coalesce', ['get', 'opacity'], 1] } });
    this.map.addLayer({ id: annotationSource + ':point', source: annotationSource, type: 'circle', filter: ['==', '$type', 'Point'],
      paint: { 'circle-color': ['coalesce', ['get', 'fillColor'], '#30748a'], 'circle-radius': 6, 'circle-stroke-color': ['coalesce', ['get', 'strokeColor'], '#30748a'],
        'circle-stroke-width': ['coalesce', ['get', 'strokeWidth'], 1], 'circle-opacity': ['coalesce', ['get', 'opacity'], 1] } });
  }
}
