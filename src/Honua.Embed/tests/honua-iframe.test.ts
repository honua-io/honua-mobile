import { beforeEach, describe, expect, it, vi } from 'vitest';
import {
  addHonuaMapIframeMessageListener,
  addHonuaSceneIframeMessageListener,
  hydrateHonuaMapIframe,
  hydrateHonuaSceneIframe,
  isHonuaMapIframeCommand,
  isHonuaMapIframeMessage,
  isHonuaSceneIframeCommand,
  isHonuaSceneIframeMessage,
  parseHonuaMapIframeConfig,
  parseHonuaSceneIframeConfig,
  postHonuaMapIframeConfigure,
  postHonuaSceneIframeConfigure,
  type HonuaMapIframeCommand,
  type HonuaMapIframeMessage,
  type HonuaSceneIframeCommand,
  type HonuaSceneIframeMessage,
} from '../src/iframe';

describe('honua map iframe fallback', () => {
  beforeEach(() => {
    document.body.replaceChildren();
    window.history.replaceState(null, '', '/embed/map.html');
  });

  it('parses map options and parent origin from iframe query parameters', () => {
    const url = new URL('/embed/map.html', window.location.href);
    url.searchParams.set('service-url', 'https://services.example.test/FeatureServer');
    url.searchParams.set('layer-ids', 'assets, work-orders');
    url.searchParams.set('api-key', 'public-browser-key');
    url.searchParams.set('center', '21.3069,-157.8583');
    url.searchParams.set('zoom', '12');
    url.searchParams.set('bbox', '-158.3,21.2,-157.6,21.6');
    url.searchParams.set('basemap', 'dark');
    url.searchParams.set('interactive', 'true');
    url.searchParams.set('search', 'true');
    url.searchParams.set('identify', 'true');
    url.searchParams.set('attribution', 'City GIS');
    url.searchParams.set('theme', 'dark');
    url.searchParams.set('label', 'City asset map');
    url.searchParams.set('--honua-map-accent', '#0f766e');
    url.searchParams.set('--honua-map-font-family', 'Aptos, sans-serif');
    url.searchParams.set('parent-origin', 'https://portal.example.test/admin');

    const config = parseHonuaMapIframeConfig(url);

    expect(config.parentOrigin).toBe('https://portal.example.test');
    expect(config.options).toMatchObject({
      serviceUrl: 'https://services.example.test/FeatureServer',
      layerIds: ['assets', 'work-orders'],
      apiKey: 'public-browser-key',
      center: { latitude: 21.3069, longitude: -157.8583 },
      zoom: 12,
      bounds: {
        minLongitude: -158.3,
        minLatitude: 21.2,
        maxLongitude: -157.6,
        maxLatitude: 21.6,
      },
      basemap: 'dark',
      interactive: true,
      search: true,
      identify: true,
      attribution: 'City GIS',
      theme: 'dark',
      label: 'City asset map',
      style: {
        accent: '#0f766e',
        fontFamily: 'Aptos, sans-serif',
      },
    });

    const flagConfig = parseHonuaMapIframeConfig(new URLSearchParams('search&interactive=false'));
    expect(flagConfig.options.search).toBe(true);
    expect(flagConfig.options.interactive).toBe(false);
    expect(flagConfig.parentOrigin).toBeNull();

    const wildcardOriginConfig = parseHonuaMapIframeConfig(new URLSearchParams('parent-origin=*'));
    expect(wildcardOriginConfig.parentOrigin).toBeNull();

    const javascriptOriginConfig = parseHonuaMapIframeConfig(new URLSearchParams('parent-origin=javascript:alert(1)'));
    expect(javascriptOriginConfig.parentOrigin).toBeNull();

    const invalidOriginConfig = parseHonuaMapIframeConfig(new URLSearchParams('parent-origin=portal.example.test'));
    expect(invalidOriginConfig.parentOrigin).toBeNull();
  });

  it('hydrates a full-frame map element from the current URL', () => {
    const mount = document.createElement('div');
    mount.id = 'honua-map-frame-root';
    document.body.append(mount);
    const url = new URL('/embed/map.html', window.location.href);
    url.searchParams.set('service-url', 'https://services.example.test/FeatureServer');
    url.searchParams.set('layer-ids', 'assets');
    url.searchParams.set('search', 'true');
    url.searchParams.set('--honua-map-accent', '#0f766e');
    window.history.replaceState(null, '', url);

    const runtime = hydrateHonuaMapIframe({ parent: null });

    expect(mount.querySelector('honua-map')).toBe(runtime.element);
    expect(runtime.element.getAttribute('service-url')).toBe('https://services.example.test/FeatureServer');
    expect(runtime.element.getAttribute('layer-ids')).toBe('assets');
    expect(runtime.element.hasAttribute('search')).toBe(true);
    expect(runtime.element.style.getPropertyValue('--honua-map-accent')).toBe('#0f766e');
    expect(runtime.element.style.height).toBe('100%');
  });

  it('forwards map events to the parent frame with the scoped target origin', () => {
    const url = new URL('/embed/map.html', window.location.href);
    url.searchParams.set('label', 'City asset map');
    url.searchParams.set('parent-origin', 'https://portal.example.test');
    window.history.replaceState(null, '', url);
    const parent = {
      postMessage: vi.fn<(message: HonuaMapIframeMessage, targetOrigin: string) => void>(),
    };

    const runtime = hydrateHonuaMapIframe({ parent });
    runtime.element.dispatchEvent(new CustomEvent('honua-map-search', {
      bubbles: true,
      composed: true,
      detail: {
        query: 'hydrants',
      },
    }));

    expect(parent.postMessage).toHaveBeenLastCalledWith({
      source: 'honua-map-iframe',
      version: 1,
      type: 'honua-map-search',
      detail: {
        query: 'hydrants',
      },
    }, 'https://portal.example.test');

    runtime.disconnect();
    runtime.element.dispatchEvent(new CustomEvent('honua-map-identify', {
      detail: { x: 12, y: 34 },
    }));

    expect(parent.postMessage).toHaveBeenCalledTimes(2);
  });

  it('does not forward events or accept configure commands when parent-origin is unset or wildcard', () => {
    for (const parentOriginParam of [null, '*']) {
      document.body.replaceChildren();
      const url = new URL('/embed/map.html', window.location.href);
      url.searchParams.set('api-key', 'secret-map-key');
      if (parentOriginParam !== null) {
        url.searchParams.set('parent-origin', parentOriginParam);
      }
      window.history.replaceState(null, '', url);
      const parent = {
        postMessage: vi.fn<(message: HonuaMapIframeMessage, targetOrigin: string) => void>(),
      };

      const runtime = hydrateHonuaMapIframe({ parent });
      runtime.element.dispatchEvent(new CustomEvent('honua-map-search', {
        detail: { query: 'hydrants' },
      }));
      window.dispatchEvent(new MessageEvent('message', {
        data: {
          source: 'honua-map-host',
          version: 1,
          type: 'honua-map-configure',
          options: { basemap: 'satellite' },
        },
        origin: 'https://evil.example.test',
        source: parent as unknown as MessageEventSource,
      }));

      expect(runtime.config.parentOrigin).toBeNull();
      expect(parent.postMessage).not.toHaveBeenCalled();
      expect(runtime.element.hasAttribute('basemap')).toBe(false);
    }

    const wildcardTargetParent = {
      postMessage: vi.fn<(message: HonuaMapIframeMessage, targetOrigin: string) => void>(),
    };
    const runtime = hydrateHonuaMapIframe({ parent: wildcardTargetParent, targetOrigin: '*' });
    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-map-host',
        version: 1,
        type: 'honua-map-configure',
        options: { basemap: 'dark' },
      },
      origin: 'https://evil.example.test',
      source: wildcardTargetParent as unknown as MessageEventSource,
    }));
    expect(wildcardTargetParent.postMessage).not.toHaveBeenCalled();
    expect(runtime.element.hasAttribute('basemap')).toBe(false);
  });

  it('strips apiKey and ionToken from forwarded map iframe events', () => {
    const url = new URL('/embed/map.html', window.location.href);
    url.searchParams.set('service-url', 'https://services.example.test/FeatureServer');
    url.searchParams.set('api-key', 'super-secret-map-key');
    url.searchParams.set('identify', 'true');
    url.searchParams.set('parent-origin', 'https://portal.example.test');
    window.history.replaceState(null, '', url);
    const parent = {
      postMessage: vi.fn<(message: HonuaMapIframeMessage, targetOrigin: string) => void>(),
    };

    const runtime = hydrateHonuaMapIframe({ parent });
    runtime.element.setAttribute('zoom', '14');
    runtime.element.identifyAt(12, 34);
    runtime.element.dispatchEvent(new CustomEvent('honua-map-config-change', {
      detail: {
        serviceUrl: 'https://services.example.test/FeatureServer',
        apiKey: 'leaked-synthetic-key',
        ionToken: 'leaked-ion-token',
      },
    }));

    expect(parent.postMessage.mock.calls.length).toBeGreaterThanOrEqual(4);
    for (const [message, targetOrigin] of parent.postMessage.mock.calls) {
      expect(targetOrigin).toBe('https://portal.example.test');
      const serialized = JSON.stringify(message);
      expect(serialized).not.toContain('super-secret-map-key');
      expect(serialized).not.toContain('leaked-synthetic-key');
      expect(serialized).not.toContain('leaked-ion-token');
      expect(serialized).not.toContain('"apiKey"');
      expect(serialized).not.toContain('"ionToken"');
    }

    runtime.disconnect();
  });

  it('rejects wildcard origin filters in iframe message listeners', () => {
    const listener = vi.fn<(message: HonuaMapIframeMessage, event: MessageEvent) => void>();
    const disconnect = addHonuaMapIframeMessageListener(listener, {
      origin: '*',
    });

    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-map-iframe',
        version: 1,
        type: 'honua-map-ready',
        detail: {},
      },
      origin: 'https://evil.example.test',
    }));

    disconnect();
    expect(listener).not.toHaveBeenCalled();
  });

  it('does not forward events when parent-origin is invalid', () => {
    const url = new URL('/embed/map.html', window.location.href);
    url.searchParams.set('parent-origin', 'portal.example.test');
    window.history.replaceState(null, '', url);
    const parent = {
      postMessage: vi.fn<(message: HonuaMapIframeMessage, targetOrigin: string) => void>(),
    };

    const runtime = hydrateHonuaMapIframe({ parent });
    runtime.element.dispatchEvent(new CustomEvent('honua-map-search', {
      detail: { query: 'hydrants' },
    }));

    expect(runtime.config.parentOrigin).toBeNull();
    expect(parent.postMessage).not.toHaveBeenCalled();
  });

  it('identifies iframe fallback messages by source, version, and forwarded event type', () => {
    expect(isHonuaMapIframeMessage({
      source: 'honua-map-iframe',
      version: 1,
      type: 'honua-map-search',
      detail: { query: 'hydrants' },
    })).toBe(true);

    expect(isHonuaMapIframeMessage({
      source: 'other-frame',
      version: 1,
      type: 'honua-map-search',
      detail: {},
    })).toBe(false);

    expect(isHonuaMapIframeMessage({
      source: 'honua-map-iframe',
      version: 1,
      type: 'unscoped-event',
      detail: {},
    })).toBe(false);
  });

  it('posts typed configure commands to a map iframe target', () => {
    const target = {
      postMessage: vi.fn<(message: HonuaMapIframeCommand, targetOrigin: string) => void>(),
    };

    postHonuaMapIframeConfigure(target, {
      basemap: 'satellite',
      search: true,
    }, 'https://cdn.honua.dev');

    expect(target.postMessage).toHaveBeenCalledWith({
      source: 'honua-map-host',
      version: 1,
      type: 'honua-map-configure',
      options: {
        basemap: 'satellite',
        search: true,
      },
    }, 'https://cdn.honua.dev');
  });

  it('identifies iframe configure commands by source, version, type, and options', () => {
    expect(isHonuaMapIframeCommand({
      source: 'honua-map-host',
      version: 1,
      type: 'honua-map-configure',
      options: {
        basemap: 'satellite',
      },
    })).toBe(true);

    expect(isHonuaMapIframeCommand({
      source: 'honua-map-iframe',
      version: 1,
      type: 'honua-map-configure',
      options: {},
    })).toBe(false);

    expect(isHonuaMapIframeCommand({
      source: 'honua-map-host',
      version: 1,
      type: 'honua-map-configure',
      options: null,
    })).toBe(false);
  });

  it('applies configure commands from the declared parent origin and source', () => {
    const parent = {
      postMessage: vi.fn<(message: HonuaMapIframeMessage, targetOrigin: string) => void>(),
    };
    const parentSource = parent as unknown as MessageEventSource;

    const url = new URL('/embed/map.html', window.location.href);
    url.searchParams.set('service-url', 'https://services.example.test/FeatureServer');
    url.searchParams.set('layer-ids', 'assets');
    url.searchParams.set('search', 'false');
    url.searchParams.set('--honua-map-accent', '#0f766e');
    url.searchParams.set('parent-origin', 'https://portal.example.test');
    window.history.replaceState(null, '', url);

    const runtime = hydrateHonuaMapIframe({ parent });

    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-map-host',
        version: 1,
        type: 'honua-map-configure',
        options: {
          basemap: 'satellite',
          search: true,
        },
      },
      origin: 'https://other.example.test',
      source: parentSource,
    }));
    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-map-host',
        version: 1,
        type: 'honua-map-configure',
        options: {
          basemap: 'dark',
          identify: true,
        },
      },
      origin: 'https://portal.example.test',
      source: window,
    }));
    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-map-host',
        version: 1,
        type: 'honua-map-configure',
        options: {
          basemap: 'streets',
          search: true,
          style: {
            fontFamily: 'Aptos, sans-serif',
          },
        },
      },
      origin: 'https://portal.example.test',
      source: parentSource,
    }));

    expect(runtime.element.getAttribute('basemap')).toBe('streets');
    expect(runtime.element.hasAttribute('search')).toBe(true);
    expect(runtime.element.hasAttribute('identify')).toBe(false);
    expect(runtime.element.style.getPropertyValue('--honua-map-font-family')).toBe('Aptos, sans-serif');
    expect(runtime.config.options).toMatchObject({
      serviceUrl: 'https://services.example.test/FeatureServer',
      layerIds: ['assets'],
      basemap: 'streets',
      search: true,
      style: {
        accent: '#0f766e',
        fontFamily: 'Aptos, sans-serif',
      },
    });

    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-map-host',
        version: 1,
        type: 'honua-map-configure',
        options: {
          basemap: undefined,
          search: undefined,
          style: {
            fontFamily: undefined,
            foreground: '#111827',
          },
        },
      },
      origin: 'https://portal.example.test',
      source: parentSource,
    }));

    expect(runtime.element.getAttribute('basemap')).toBe('streets');
    expect(runtime.element.hasAttribute('search')).toBe(true);
    expect(runtime.element.style.getPropertyValue('--honua-map-font-family')).toBe('Aptos, sans-serif');
    expect(runtime.element.style.getPropertyValue('--honua-map-foreground')).toBe('#111827');
    expect(runtime.config.options).toMatchObject({
      basemap: 'streets',
      search: true,
      style: {
        accent: '#0f766e',
        fontFamily: 'Aptos, sans-serif',
        foreground: '#111827',
      },
    });

    runtime.disconnect();
    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-map-host',
        version: 1,
        type: 'honua-map-configure',
        options: {
          basemap: 'topographic',
        },
      },
      origin: 'https://portal.example.test',
      source: parentSource,
    }));

    expect(runtime.element.getAttribute('basemap')).toBe('streets');
  });

  it('does not listen for configure commands when parent-origin is invalid', () => {
    const parent = {
      postMessage: vi.fn<(message: HonuaMapIframeMessage, targetOrigin: string) => void>(),
    };

    const url = new URL('/embed/map.html', window.location.href);
    url.searchParams.set('parent-origin', 'portal.example.test');
    window.history.replaceState(null, '', url);

    const runtime = hydrateHonuaMapIframe({ parent });
    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-map-host',
        version: 1,
        type: 'honua-map-configure',
        options: {
          basemap: 'satellite',
        },
      },
      origin: 'https://portal.example.test',
      source: parent as unknown as MessageEventSource,
    }));

    expect(runtime.config.parentOrigin).toBeNull();
    expect(runtime.element.hasAttribute('basemap')).toBe(false);
  });

  it('subscribes to iframe fallback messages with origin and source filtering', () => {
    const sourceFrame = document.createElement('iframe');
    document.body.append(sourceFrame);
    const source = sourceFrame.contentWindow;
    const listener = vi.fn<(message: HonuaMapIframeMessage, event: MessageEvent) => void>();
    const message: HonuaMapIframeMessage = {
      source: 'honua-map-iframe',
      version: 1,
      type: 'honua-map-identify',
      detail: { x: 12, y: 34 },
    };
    const disconnect = addHonuaMapIframeMessageListener(listener, {
      origin: 'https://portal.example.test/admin/embed',
      source,
    });

    window.dispatchEvent(new MessageEvent('message', {
      data: message,
      origin: 'https://other.example.test',
      source,
    }));
    window.dispatchEvent(new MessageEvent('message', {
      data: message,
      origin: 'https://portal.example.test',
      source: window,
    }));
    window.dispatchEvent(new MessageEvent('message', {
      data: message,
      origin: 'https://portal.example.test',
      source,
    }));

    expect(listener).toHaveBeenCalledTimes(1);
    expect(listener.mock.calls[0]?.[0]).toBe(message);
    expect(listener.mock.calls[0]?.[1].origin).toBe('https://portal.example.test');

    disconnect();
    window.dispatchEvent(new MessageEvent('message', {
      data: message,
      origin: 'https://portal.example.test',
      source,
    }));

    expect(listener).toHaveBeenCalledTimes(1);
  });

  it('rejects scene configure commands when parent-origin is unset or wildcard and strips ionToken from events', () => {
    for (const parentOriginParam of [null, '*']) {
      document.body.replaceChildren();
      const url = new URL('/embed/scene.html', window.location.href);
      url.searchParams.set('ion-token', 'secret-ion-token');
      url.searchParams.set('autoload', 'false');
      if (parentOriginParam !== null) {
        url.searchParams.set('parent-origin', parentOriginParam);
      }
      window.history.replaceState(null, '', url);
      const parent = {
        postMessage: vi.fn<(message: HonuaSceneIframeMessage, targetOrigin: string) => void>(),
      };

      const runtime = hydrateHonuaSceneIframe({ parent });
      window.dispatchEvent(new MessageEvent('message', {
        data: {
          source: 'honua-scene-host',
          version: 1,
          type: 'honua-scene-configure',
          options: { theme: 'light' },
        },
        origin: 'https://evil.example.test',
        source: parent as unknown as MessageEventSource,
      }));

      expect(runtime.config.parentOrigin).toBeNull();
      expect(parent.postMessage).not.toHaveBeenCalled();
      expect(runtime.element.hasAttribute('theme')).toBe(false);
    }

    document.body.replaceChildren();
    const url = new URL('/embed/scene.html', window.location.href);
    url.searchParams.set('ion-token', 'secret-ion-token');
    url.searchParams.set('autoload', 'false');
    url.searchParams.set('parent-origin', 'https://portal.example.test');
    window.history.replaceState(null, '', url);
    const parent = {
      postMessage: vi.fn<(message: HonuaSceneIframeMessage, targetOrigin: string) => void>(),
    };

    const runtime = hydrateHonuaSceneIframe({ parent });
    runtime.element.dispatchEvent(new CustomEvent('honua-scene-ready', {
      detail: {
        config: { tilesetUrl: 'https://tiles.example.test/tileset.json', ionToken: 'secret-ion-token' },
        widget: {},
        tileset: {},
      },
    }));

    expect(parent.postMessage).toHaveBeenCalledOnce();
    const serialized = JSON.stringify(parent.postMessage.mock.calls[0]?.[0]);
    expect(serialized).not.toContain('secret-ion-token');
    expect(serialized).not.toContain('"ionToken"');
    runtime.disconnect();
  });
});

describe('honua scene iframe fallback', () => {
  beforeEach(() => {
    document.body.replaceChildren();
    window.history.replaceState(null, '', '/embed/scene.html');
  });

  it('parses scene options and parent origin from iframe query parameters', () => {
    const url = new URL('/embed/scene.html', window.location.href);
    url.searchParams.set('tileset-url', 'https://tiles.example.test/site/tileset.json');
    url.searchParams.set('terrain-url', 'https://terrain.example.test/world');
    url.searchParams.set('metadata-url', 'https://metadata.example.test/site.json');
    url.searchParams.set('ion-token', 'public-browser-token');
    url.searchParams.set('cesium-base-url', 'https://cdn.example.test/cesium/');
    url.searchParams.set('center', '21.3069,-157.8583');
    url.searchParams.set('height', '1800');
    url.searchParams.set('heading', '20');
    url.searchParams.set('pitch', '-35');
    url.searchParams.set('roll', '1');
    url.searchParams.set('theme', 'dark');
    url.searchParams.set('autoload', 'false');
    url.searchParams.set('parent-origin', 'https://portal.example.test/admin');

    const config = parseHonuaSceneIframeConfig(url);

    expect(config.parentOrigin).toBe('https://portal.example.test');
    expect(config.options).toMatchObject({
      tilesetUrl: 'https://tiles.example.test/site/tileset.json',
      terrainUrl: 'https://terrain.example.test/world',
      metadataUrl: 'https://metadata.example.test/site.json',
      ionToken: 'public-browser-token',
      cesiumBaseUrl: 'https://cdn.example.test/cesium/',
      center: { latitude: 21.3069, longitude: -157.8583 },
      height: 1800,
      heading: 20,
      pitch: -35,
      roll: 1,
      theme: 'dark',
      autoload: false,
    });
  });

  it('hydrates a full-frame scene element from the current URL', () => {
    const mount = document.createElement('div');
    mount.id = 'honua-scene-frame-root';
    document.body.append(mount);
    const url = new URL('/embed/scene.html', window.location.href);
    url.searchParams.set('tileset-url', 'https://tiles.example.test/site/tileset.json');
    url.searchParams.set('autoload', 'false');
    window.history.replaceState(null, '', url);

    const runtime = hydrateHonuaSceneIframe({ parent: null });

    expect(mount.querySelector('honua-scene')).toBe(runtime.element);
    expect(runtime.element.getAttribute('tileset-url')).toBe('https://tiles.example.test/site/tileset.json');
    expect(runtime.element.getAttribute('autoload')).toBe('false');
    expect(runtime.element.style.height).toBe('100%');
  });

  it('forwards sanitized scene events to the parent frame with the scoped target origin', () => {
    const url = new URL('/embed/scene.html', window.location.href);
    url.searchParams.set('parent-origin', 'https://portal.example.test');
    window.history.replaceState(null, '', url);
    const parent = {
      postMessage: vi.fn<(message: HonuaSceneIframeMessage, targetOrigin: string) => void>(),
    };
    const widget = { scene: { requestRender: () => undefined } };
    const tileset = { root: { transform: () => undefined } };

    const runtime = hydrateHonuaSceneIframe({ parent });
    runtime.element.dispatchEvent(new CustomEvent('honua-scene-ready', {
      bubbles: true,
      composed: true,
      detail: {
        config: { tilesetUrl: 'https://tiles.example.test/site/tileset.json' },
        widget,
        tileset,
      },
    }));
    runtime.element.dispatchEvent(new CustomEvent('honua-scene-identify', {
      detail: {
        config: { theme: 'dark' },
        x: 12,
        y: 34,
        picked: { id: 'feature-1', widget },
        position: { latitude: 21, longitude: -157, height: 8 },
      },
    }));

    expect(parent.postMessage).toHaveBeenNthCalledWith(1, {
      source: 'honua-scene-iframe',
      version: 1,
      type: 'honua-scene-ready',
      detail: {
        config: { tilesetUrl: 'https://tiles.example.test/site/tileset.json' },
        widget: null,
        tileset: null,
      },
    }, 'https://portal.example.test');
    expect(parent.postMessage).toHaveBeenNthCalledWith(2, {
      source: 'honua-scene-iframe',
      version: 1,
      type: 'honua-scene-identify',
      detail: {
        config: { theme: 'dark' },
        x: 12,
        y: 34,
        picked: { id: 'feature-1', widget: { scene: {} } },
        position: { latitude: 21, longitude: -157, height: 8 },
      },
    }, 'https://portal.example.test');

    runtime.disconnect();
    runtime.element.dispatchEvent(new CustomEvent('honua-scene-camera-change', {
      detail: { height: 100 },
    }));

    expect(parent.postMessage).toHaveBeenCalledTimes(2);
  });

  it('identifies scene iframe messages and configure commands by source, version, and type', () => {
    expect(isHonuaSceneIframeMessage({
      source: 'honua-scene-iframe',
      version: 1,
      type: 'honua-scene-camera-change',
      detail: {},
    })).toBe(true);
    expect(isHonuaSceneIframeMessage({
      source: 'honua-scene-iframe',
      version: 1,
      type: 'honua-scene-layer-toggle',
      detail: {},
    })).toBe(false);
    expect(isHonuaSceneIframeCommand({
      source: 'honua-scene-host',
      version: 1,
      type: 'honua-scene-configure',
      options: { theme: 'light' },
    })).toBe(true);
    expect(isHonuaSceneIframeCommand({
      source: 'honua-scene-host',
      version: 1,
      type: 'honua-scene-configure',
      options: null,
    })).toBe(false);
  });

  it('posts typed configure commands to a scene iframe target', () => {
    const target = {
      postMessage: vi.fn<(message: HonuaSceneIframeCommand, targetOrigin: string) => void>(),
    };

    postHonuaSceneIframeConfigure(target, {
      metadataUrl: 'https://metadata.example.test/site.json',
      autoload: false,
    }, 'https://cdn.honua.dev');

    expect(target.postMessage).toHaveBeenCalledWith({
      source: 'honua-scene-host',
      version: 1,
      type: 'honua-scene-configure',
      options: {
        metadataUrl: 'https://metadata.example.test/site.json',
        autoload: false,
      },
    }, 'https://cdn.honua.dev');
  });

  it('applies configure commands from the declared parent origin and source', () => {
    const parent = {
      postMessage: vi.fn<(message: HonuaSceneIframeMessage, targetOrigin: string) => void>(),
    };
    const parentSource = parent as unknown as MessageEventSource;
    const url = new URL('/embed/scene.html', window.location.href);
    url.searchParams.set('tileset-url', 'https://tiles.example.test/site/tileset.json');
    url.searchParams.set('theme', 'dark');
    url.searchParams.set('autoload', 'false');
    url.searchParams.set('parent-origin', 'https://portal.example.test');
    window.history.replaceState(null, '', url);

    const runtime = hydrateHonuaSceneIframe({ parent });

    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-scene-host',
        version: 1,
        type: 'honua-scene-configure',
        options: { theme: 'light' },
      },
      origin: 'https://other.example.test',
      source: parentSource,
    }));
    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-scene-host',
        version: 1,
        type: 'honua-scene-configure',
        options: { height: 900 },
      },
      origin: 'https://portal.example.test',
      source: window,
    }));
    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-scene-host',
        version: 1,
        type: 'honua-scene-configure',
        options: {
          theme: 'light',
          autoload: true,
          height: 1200,
        },
      },
      origin: 'https://portal.example.test',
      source: parentSource,
    }));

    expect(runtime.element.getAttribute('tileset-url')).toBe('https://tiles.example.test/site/tileset.json');
    expect(runtime.element.getAttribute('theme')).toBe('light');
    expect(runtime.element.hasAttribute('autoload')).toBe(true);
    expect(runtime.element.getAttribute('height')).toBe('1200');
    expect(runtime.config.options).toMatchObject({
      tilesetUrl: 'https://tiles.example.test/site/tileset.json',
      theme: 'light',
      autoload: true,
      height: 1200,
    });

    window.dispatchEvent(new MessageEvent('message', {
      data: {
        source: 'honua-scene-host',
        version: 1,
        type: 'honua-scene-configure',
        options: {
          theme: undefined,
          height: undefined,
          pitch: -35,
        },
      },
      origin: 'https://portal.example.test',
      source: parentSource,
    }));

    expect(runtime.element.getAttribute('theme')).toBe('light');
    expect(runtime.element.getAttribute('height')).toBe('1200');
    expect(runtime.element.getAttribute('pitch')).toBe('-35');
    expect(runtime.config.options).toMatchObject({
      theme: 'light',
      height: 1200,
      pitch: -35,
    });
  });

  it('subscribes to scene iframe fallback messages with origin and source filtering', () => {
    const sourceFrame = document.createElement('iframe');
    document.body.append(sourceFrame);
    const source = sourceFrame.contentWindow;
    const listener = vi.fn<(message: HonuaSceneIframeMessage, event: MessageEvent) => void>();
    const message: HonuaSceneIframeMessage = {
      source: 'honua-scene-iframe',
      version: 1,
      type: 'honua-scene-layer-change',
      detail: { layerId: 'primary' },
    };
    const disconnect = addHonuaSceneIframeMessageListener(listener, {
      origin: 'https://portal.example.test/admin/embed',
      source,
    });

    window.dispatchEvent(new MessageEvent('message', {
      data: message,
      origin: 'https://other.example.test',
      source,
    }));
    window.dispatchEvent(new MessageEvent('message', {
      data: message,
      origin: 'https://portal.example.test',
      source: window,
    }));
    window.dispatchEvent(new MessageEvent('message', {
      data: message,
      origin: 'https://portal.example.test',
      source,
    }));

    expect(listener).toHaveBeenCalledTimes(1);
    expect(listener.mock.calls[0]?.[0]).toBe(message);

    disconnect();
    window.dispatchEvent(new MessageEvent('message', {
      data: message,
      origin: 'https://portal.example.test',
      source,
    }));

    expect(listener).toHaveBeenCalledTimes(1);
  });

  it('rejects scene configure commands when parent-origin is unset or wildcard and strips ionToken from events', () => {
    for (const parentOriginParam of [null, '*']) {
      document.body.replaceChildren();
      const url = new URL('/embed/scene.html', window.location.href);
      url.searchParams.set('ion-token', 'secret-ion-token');
      url.searchParams.set('autoload', 'false');
      if (parentOriginParam !== null) {
        url.searchParams.set('parent-origin', parentOriginParam);
      }
      window.history.replaceState(null, '', url);
      const parent = {
        postMessage: vi.fn<(message: HonuaSceneIframeMessage, targetOrigin: string) => void>(),
      };

      const runtime = hydrateHonuaSceneIframe({ parent });
      window.dispatchEvent(new MessageEvent('message', {
        data: {
          source: 'honua-scene-host',
          version: 1,
          type: 'honua-scene-configure',
          options: { theme: 'light' },
        },
        origin: 'https://evil.example.test',
        source: parent as unknown as MessageEventSource,
      }));

      expect(runtime.config.parentOrigin).toBeNull();
      expect(parent.postMessage).not.toHaveBeenCalled();
      expect(runtime.element.hasAttribute('theme')).toBe(false);
    }

    document.body.replaceChildren();
    const url = new URL('/embed/scene.html', window.location.href);
    url.searchParams.set('ion-token', 'secret-ion-token');
    url.searchParams.set('autoload', 'false');
    url.searchParams.set('parent-origin', 'https://portal.example.test');
    window.history.replaceState(null, '', url);
    const parent = {
      postMessage: vi.fn<(message: HonuaSceneIframeMessage, targetOrigin: string) => void>(),
    };

    const runtime = hydrateHonuaSceneIframe({ parent });
    runtime.element.dispatchEvent(new CustomEvent('honua-scene-ready', {
      detail: {
        config: { tilesetUrl: 'https://tiles.example.test/tileset.json', ionToken: 'secret-ion-token' },
        widget: {},
        tileset: {},
      },
    }));

    expect(parent.postMessage).toHaveBeenCalledOnce();
    const serialized = JSON.stringify(parent.postMessage.mock.calls[0]?.[0]);
    expect(serialized).not.toContain('secret-ion-token');
    expect(serialized).not.toContain('"ionToken"');
    runtime.disconnect();
  });
});
