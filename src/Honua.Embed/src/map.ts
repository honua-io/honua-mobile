import mapCss from 'maplibre-gl/dist/maplibre-gl.css?inline';
import type { mountEmbedMap } from './embed-map-renderer';
import {
  createHonuaEmbedExtensionHost,
  type HonuaEmbedExtensionHost,
} from './extensions';
import {
  assertHonuaDomAvailable,
  createHonuaTemplate,
  defineHonuaCustomElement,
  HonuaHTMLElementBase,
} from './dom';

export interface HonuaMapCoordinate {
  latitude: number;
  longitude: number;
}

export interface HonuaMapBounds {
  minLongitude: number;
  minLatitude: number;
  maxLongitude: number;
  maxLatitude: number;
}

export interface HonuaMapConfig {
  serviceUrl: string | null;
  layerIds: string[];
  apiKey: string | null;
  center: HonuaMapCoordinate | null;
  zoom: number;
  bounds: HonuaMapBounds | null;
  basemap: string;
  interactive: boolean;
  search: boolean;
  identify: boolean;
  attribution: string | null;
  theme: 'light' | 'dark';
  label: string;
}

export interface HonuaMapIdentifyDetail {
  x: number;
  y: number;
  config: HonuaMapConfig;
}

export interface HonuaMapSearchDetail {
  query: string;
  config: HonuaMapConfig;
}

const DEFAULT_ZOOM = 10;
const ELEMENT_NAME = 'honua-map';

const MAP_STYLES = `
  ${mapCss}
  :host {
    --honua-map-background: #f4f7f9;
    --honua-map-foreground: #13212c;
    --honua-map-muted: #566774;
    --honua-map-accent: #1f7a8c;
    --honua-map-surface: #ffffff;
    --honua-map-border: rgba(19, 33, 44, 0.16);
    --honua-map-control-size: 36px;
    --honua-map-font-family: Inter, ui-sans-serif, system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif;
    display: block;
    min-height: 280px;
    color: var(--honua-map-foreground);
    font-family: var(--honua-map-font-family);
  }

  :host([theme="dark"]) {
    --honua-map-background: #101820;
    --honua-map-foreground: #eef5f7;
    --honua-map-muted: #a9b8bf;
    --honua-map-accent: #4fb4c8;
    --honua-map-surface: #15232d;
    --honua-map-border: rgba(238, 245, 247, 0.2);
  }

  .map {
    position: relative;
    min-height: inherit;
    height: 100%;
    overflow: hidden;
    background: var(--honua-map-background);
    border: 1px solid var(--honua-map-border);
    border-radius: 8px;
    box-sizing: border-box;
  }

  .map:focus-visible {
    outline: 3px solid color-mix(in srgb, var(--honua-map-accent) 60%, transparent);
    outline-offset: 2px;
  }

  .surface {
    position: absolute;
    inset: 0;
  }

  .toolbar,
  .layers,
  .meta,
  .controls,
  .popup {
    position: absolute;
    z-index: 1;
  }

  .toolbar {
    top: 12px;
    left: 12px;
    right: 12px;
    display: none;
  }

  :host([search]:not([search="false"]):not([search="0"]):not([search="no"])) .toolbar {
    display: block;
  }

  .search {
    display: flex;
    max-width: 440px;
    background: var(--honua-map-surface);
    border: 1px solid var(--honua-map-border);
    border-radius: 8px;
    box-shadow: 0 10px 28px rgba(19, 33, 44, 0.14);
  }

  input {
    min-width: 0;
    flex: 1;
    height: 38px;
    padding: 0 12px;
    color: var(--honua-map-foreground);
    background: transparent;
    border: 0;
    font: inherit;
    outline: 0;
  }

  button {
    width: var(--honua-map-control-size);
    height: var(--honua-map-control-size);
    color: var(--honua-map-foreground);
    background: var(--honua-map-surface);
    border: 1px solid var(--honua-map-border);
    border-radius: 6px;
    font: inherit;
    font-size: 18px;
    line-height: 1;
    cursor: pointer;
  }

  button:hover {
    border-color: var(--honua-map-accent);
  }

  svg {
    width: 18px;
    height: 18px;
    stroke: currentColor;
    stroke-width: 2;
    stroke-linecap: round;
    stroke-linejoin: round;
    fill: none;
    pointer-events: none;
  }

  .search button {
    height: 38px;
    border-width: 0 0 0 1px;
    border-radius: 0 8px 8px 0;
  }

  .controls {
    right: 12px;
    top: 12px;
    display: none;
    gap: 6px;
    flex-direction: column;
  }

  .controls > button[data-action] {
    display: none;
  }

  .controls[data-honua-extension-active="true"],
  :host([interactive]:not([interactive="false"]):not([interactive="0"]):not([interactive="no"])) .controls {
    display: flex;
  }

  :host([interactive]:not([interactive="false"]):not([interactive="0"]):not([interactive="no"])) .controls > button[data-action] {
    display: block;
  }

  :host([search]:not([search="false"]):not([search="0"]):not([search="no"])) .controls {
    top: 62px;
  }

  .extension-controls {
    display: contents;
  }

  .layers {
    left: 12px;
    bottom: 12px;
    display: flex;
    max-width: calc(100% - 24px);
    flex-wrap: wrap;
    gap: 6px;
  }

  .layer {
    max-width: 180px;
    overflow: hidden;
    padding: 4px 8px;
    color: var(--honua-map-foreground);
    text-overflow: ellipsis;
    white-space: nowrap;
    background: color-mix(in srgb, var(--honua-map-surface) 88%, transparent);
    border: 1px solid var(--honua-map-border);
    border-radius: 999px;
    font-size: 12px;
  }

  .meta {
    right: 12px;
    bottom: 12px;
    max-width: min(420px, calc(100% - 24px));
    color: var(--honua-map-muted);
    font-size: 12px;
    text-align: right;
  }

  .popup {
    display: none;
    min-width: 160px;
    padding: 8px 10px;
    color: var(--honua-map-foreground);
    background: var(--honua-map-surface);
    border: 1px solid var(--honua-map-border);
    border-radius: 8px;
    box-shadow: 0 14px 30px rgba(19, 33, 44, 0.16);
    font-size: 13px;
    pointer-events: none;
  }

  .popup[data-open="true"] {
    display: block;
  }

  .sr-only {
    position: absolute;
    width: 1px;
    height: 1px;
    overflow: hidden;
    clip: rect(0, 0, 0, 0);
    white-space: nowrap;
  }
`;

let sharedMapStyleSheet: CSSStyleSheet | null | undefined;

function getSharedMapStyleSheet(): CSSStyleSheet | null {
  if (typeof CSSStyleSheet === 'undefined') {
    return null;
  }

  if (sharedMapStyleSheet !== undefined) {
    return sharedMapStyleSheet;
  }

  try {
    const sheet = new CSSStyleSheet();
    if (typeof sheet.replaceSync !== 'function') {
      sharedMapStyleSheet = null;
      return null;
    }

    sheet.replaceSync(MAP_STYLES);
    sharedMapStyleSheet = sheet;
    return sheet;
  } catch {
    sharedMapStyleSheet = null;
    return null;
  }
}

function applyMapStyles(root: ShadowRoot): void {
  const sheet = getSharedMapStyleSheet();
  if (sheet && 'adoptedStyleSheets' in root && Array.isArray(root.adoptedStyleSheets)) {
    try {
      root.adoptedStyleSheets = [...root.adoptedStyleSheets, sheet];
      return;
    } catch {
      // Fall back to a per-root <style> element when adoptedStyleSheets is unsupported or read-only.
    }
  }

  const style = document.createElement('style');
  style.textContent = MAP_STYLES;
  root.prepend(style);
}

const template = createHonuaTemplate(`
  <section class="map" role="application" aria-label="Embedded map">
    <div class="surface"></div>
    <form class="toolbar" part="toolbar">
      <div class="search">
        <label class="sr-only" for="honua-map-search">Search</label>
        <input id="honua-map-search" name="search" type="search" autocomplete="off" placeholder="Search">
        <button type="submit" aria-label="Search">
          <svg aria-hidden="true" focusable="false" viewBox="0 0 24 24">
            <circle cx="11" cy="11" r="7"></circle>
            <path d="m20 20-3.5-3.5"></path>
          </svg>
        </button>
      </div>
    </form>
    <div class="controls" part="controls">
      <button type="button" data-action="zoom-in" aria-label="Zoom in">+</button>
      <button type="button" data-action="zoom-out" aria-label="Zoom out">&minus;</button>
      <div class="extension-controls" part="extension-controls" data-honua-extension-controls></div>
    </div>
    <div class="layers" part="layers"></div>
    <output class="popup" part="popup"></output>
    <div class="meta" part="attribution"></div>
  </section>
`);

export class HonuaMapElement extends HonuaHTMLElementBase {
  static get observedAttributes(): string[] {
    return [
      'service-url',
      'layer-ids',
      'api-key',
      'center',
      'zoom',
      'bbox',
      'basemap',
      'interactive',
      'search',
      'identify',
      'attribution',
      'theme',
      'label',
    ];
  }

  readonly #root: ShadowRoot;
  readonly #extensionHost: HonuaEmbedExtensionHost<'map'>;
  #readyDispatched = false;
  #generation = 0;
  #renderer?: ReturnType<typeof mountEmbedMap>;

  constructor() {
    super();
    assertHonuaDomAvailable(ELEMENT_NAME);
    this.#root = this.attachShadow({ mode: 'open' });
    this.#root.append(template.content.cloneNode(true));
    applyMapStyles(this.#root);
    this.#extensionHost = createHonuaEmbedExtensionHost({
      target: 'map',
      element: this,
      getConfig: () => this.config,
    });
  }

  get config(): HonuaMapConfig {
    return readConfig(this);
  }

  connectedCallback(): void {
    this.#upgradeProperty('center');
    this.#upgradeProperty('zoom');
    this.#render();
    this.#bindEvents();
    this.#extensionHost.connect();
    void this.#mountRenderer(++this.#generation);

    if (!this.#readyDispatched) {
      this.#readyDispatched = true;
      this.dispatchEvent(new CustomEvent('honua-map-ready', {
        bubbles: true,
        composed: true,
        detail: this.#publicConfig(),
      }));
    }
  }

  disconnectedCallback(): void {
    this.#extensionHost.disconnect();
    this.#generation++;
    this.#renderer?.remove();
    this.#renderer = undefined;
  }

  attributeChangedCallback(name: string): void {
    this.#renderer?.update(name, this.config);
    this.#render();
    this.dispatchEvent(new CustomEvent('honua-map-config-change', {
      bubbles: true,
      composed: true,
      detail: this.#publicConfig(),
    }));
    this.#extensionHost.configChanged();
  }

  setView(center: HonuaMapCoordinate, zoom = this.config.zoom): void {
    this.setAttribute('center', `${center.latitude},${center.longitude}`);
    this.setAttribute('zoom', String(clampZoom(zoom)));
  }

  async #mountRenderer(generation: number): Promise<void> {
    const reportError = (error: unknown) => this.dispatchEvent(new CustomEvent('honua-map-error', {
      bubbles: true, composed: true, detail: { message: error instanceof Error ? error.message : String(error) },
    }));
    if (!globalThis.WebGL2RenderingContext) {
      reportError(new Error('MapLibre requires WebGL 2.'));
      return;
    }
    try {
      const { mountEmbedMap } = await import('./embed-map-renderer');
      if (generation !== this.#generation) return;
      this.#renderer = mountEmbedMap(this.#query('.surface'), this.config, reportError);
    } catch (error) {
      if (generation === this.#generation) reportError(error);
    }
  }

  refresh(): void {
    this.#renderer?.resize();
    this.#render();
  }

  identifyAt(x: number, y: number): void {
    if (!this.config.identify) {
      return;
    }

    const popup = this.#query<HTMLOutputElement>('.popup');
    popup.style.left = `${Math.max(8, x)}px`;
    popup.style.top = `${Math.max(8, y)}px`;
    popup.dataset.open = 'true';
    popup.value = `x ${Math.round(x)}, y ${Math.round(y)}`;

    this.dispatchEvent(new CustomEvent<HonuaMapIdentifyDetail>('honua-map-identify', {
      bubbles: true,
      composed: true,
      detail: { x, y, config: this.#publicConfig() },
    }));
  }

  #bindEvents(): void {
    this.#query<HTMLFormElement>('.toolbar').onsubmit = (event) => {
      event.preventDefault();
      if (!this.config.search) {
        return;
      }

      const input = this.#query<HTMLInputElement>('input[type="search"]');
      const query = input.value.trim();
      if (query.length === 0) {
        return;
      }

      this.dispatchEvent(new CustomEvent<HonuaMapSearchDetail>('honua-map-search', {
        bubbles: true,
        composed: true,
        detail: { query, config: this.#publicConfig() },
      }));
    };

    this.#query<HTMLElement>('.surface').onclick = (event) => {
      const rect = this.#query<HTMLElement>('.map').getBoundingClientRect();
      this.identifyAt(event.clientX - rect.left, event.clientY - rect.top);
    };

    this.#query<HTMLElement>('.controls').onclick = (event) => {
      if (!this.config.interactive) {
        return;
      }

      const target = event.target;
      if (!(target instanceof HTMLElement)) {
        return;
      }

      if (target.dataset.action === 'zoom-in') {
        this.setAttribute('zoom', String(clampZoom((this.#renderer?.zoom() ?? this.config.zoom) + 1)));
      }

      if (target.dataset.action === 'zoom-out') {
        this.setAttribute('zoom', String(clampZoom((this.#renderer?.zoom() ?? this.config.zoom) - 1)));
      }
    };

    this.#query<HTMLElement>('.map').onkeydown = (event) => {
      if (event.target instanceof HTMLCanvasElement) return;
      if (!this.config.interactive) {
        return;
      }

      if (event.key === '+' || event.key === '=') {
        event.preventDefault();
        this.setAttribute('zoom', String(clampZoom((this.#renderer?.zoom() ?? this.config.zoom) + 1)));
      }

      if (event.key === '-' || event.key === '_') {
        event.preventDefault();
        this.setAttribute('zoom', String(clampZoom((this.#renderer?.zoom() ?? this.config.zoom) - 1)));
      }
    };
  }

  #publicConfig(): HonuaMapConfig {
    return {
      ...this.config,
      apiKey: null,
    };
  }

  #render(): void {
    const config = this.config;
    const map = this.#query<HTMLElement>('.map');
    const surface = this.#query<HTMLElement>('.surface');
    const layers = this.#query<HTMLElement>('.layers');
    const meta = this.#query<HTMLElement>('.meta');

    map.tabIndex = config.interactive ? 0 : -1;
    map.setAttribute('aria-label', config.label);
    surface.dataset.basemap = config.basemap;
    layers.replaceChildren(...config.layerIds.map((layerId) => {
      const chip = document.createElement('span');
      chip.className = 'layer';
      chip.setAttribute('part', 'layer');
      chip.textContent = layerId;
      return chip;
    }));
    meta.textContent = config.attribution ?? '';
  }

  #query<T extends Element>(selector: string): T {
    const element = this.#root.querySelector<T>(selector);
    if (!element) {
      throw new Error(`Missing Honua embed element: ${selector}`);
    }

    return element;
  }

  #upgradeProperty(propertyName: string): void {
    if (!Object.prototype.hasOwnProperty.call(this, propertyName)) {
      return;
    }

    const value = (this as unknown as Record<string, unknown>)[propertyName];
    delete (this as unknown as Record<string, unknown>)[propertyName];
    (this as unknown as Record<string, unknown>)[propertyName] = value;
  }
}

export function defineHonuaMapElement(name = ELEMENT_NAME): CustomElementConstructor {
  return defineHonuaCustomElement(name, HonuaMapElement);
}

function readConfig(element: HTMLElement): HonuaMapConfig {
  return {
    serviceUrl: emptyToNull(element.getAttribute('service-url')),
    layerIds: splitList(element.getAttribute('layer-ids')),
    apiKey: emptyToNull(element.getAttribute('api-key')),
    center: parseCoordinate(element.getAttribute('center')),
    zoom: clampZoom(parseNumber(element.getAttribute('zoom')) ?? DEFAULT_ZOOM),
    bounds: parseBounds(element.getAttribute('bbox')),
    basemap: element.getAttribute('basemap')?.trim() || 'streets',
    interactive: parseBooleanAttribute(element, 'interactive'),
    search: parseBooleanAttribute(element, 'search'),
    identify: parseBooleanAttribute(element, 'identify'),
    attribution: emptyToNull(element.getAttribute('attribution')),
    theme: element.getAttribute('theme') === 'dark' ? 'dark' : 'light',
    label: emptyToNull(element.getAttribute('label')) ?? 'Embedded map',
  };
}

function emptyToNull(value: string | null): string | null {
  const trimmed = value?.trim();
  return trimmed ? trimmed : null;
}

function splitList(value: string | null): string[] {
  return value
    ?.split(',')
    .map((item) => item.trim())
    .filter((item) => item.length > 0) ?? [];
}

function parseCoordinate(value: string | null): HonuaMapCoordinate | null {
  const [latitude, longitude] = splitList(value).map(Number);
  if (!Number.isFinite(latitude) || !Number.isFinite(longitude)) {
    return null;
  }

  return { latitude, longitude };
}

function parseBounds(value: string | null): HonuaMapBounds | null {
  const [minLongitude, minLatitude, maxLongitude, maxLatitude] = splitList(value).map(Number);
  if (![minLongitude, minLatitude, maxLongitude, maxLatitude].every(Number.isFinite)) {
    return null;
  }

  return { minLongitude, minLatitude, maxLongitude, maxLatitude };
}

function parseNumber(value: string | null): number | null {
  if (value === null) {
    return null;
  }

  const parsed = Number(value);
  return Number.isFinite(parsed) ? parsed : null;
}

function parseBooleanAttribute(element: HTMLElement, name: string): boolean {
  if (!element.hasAttribute(name)) {
    return false;
  }

  const value = element.getAttribute(name);
  return value === '' || value === null || !['false', '0', 'no'].includes(value.toLowerCase());
}

function clampZoom(value: number): number {
  return Math.max(0, Math.min(24, Math.round(value)));
}

declare global {
  interface HTMLElementTagNameMap {
    'honua-map': HonuaMapElement;
  }
}
