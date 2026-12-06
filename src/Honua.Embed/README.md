# @honua-io/embed

Published versions install anonymously from npmjs.com. The release workflow
does not consider a version shipped until a clean, credential-free install and
import pass; if the requested version is not present in the public registry,
build the package from this checkout rather than configuring a private feed.

Framework-agnostic web components for embedding Honua map and 3D scene views in SaaS and ISV applications.

## Install

```bash
npm install @honua-io/embed
```

## Map Use

```html
<script type="module">
  import '@honua-io/embed';
</script>

<honua-map
  service-url="https://services.honua.example/FeatureServer"
  layer-ids="assets,work-orders"
  center="21.3069,-157.8583"
  zoom="12"
  basemap="streets"
  interactive
  search
  identify
  attribution="City GIS">
</honua-map>
```

The component renders a MapLibre GL JS map. Choose `streets`, `dark`,
`satellite`, or an HTTPS style URL with the `basemap` attribute. For feature
query results supplied by your application, pair MapLibre with the deck.gl
adapter.

```js
import maplibregl from 'maplibre-gl';
import { HonuaWebDisplayAdapter } from '@honua-io/embed';

const map = new maplibregl.Map({
  container: 'map',
  style: 'https://tiles.example/styles/streets.json',
  center: [-157.8583, 21.3069],
  zoom: 12,
});
const display = new HonuaWebDisplayAdapter(map);

display.setFeatureQueryResult(featureQueryResultPage, {
  source: sourceDescriptor,
});
display.fitToSource(sourceDescriptor, { padding: 32 });
```

The adapter keeps MapLibre responsible for the base map and camera while deck.gl
owns Honua feature overlays. Use `setView(...)` for imperative center/zoom or
bounds changes, `setFeatureQueryResults(...)` for query batches,
`appendFeatureQueryResult(...)` for paged query results from the same source,
`getFeatureCollection(...)` for cached GeoJSON, and `removeLayer(...)` or
`clearFeatureLayers()` when a host screen changes active sources.

## Native map host

`npm run build:map-host` builds the self-contained WebView2 host in
`dist/map-host/`. The full npm build includes it in the package. Copy the
directory together so `map-host.html` can load the local MapLibre module,
worker, stylesheets, and PMTiles support. Honua.Mobile.Maui.Maps sends a v1
`init` command after navigation and receives `ready` when the style loads.
Offline tiles, PMTiles archives, feature data, and allowed server requests
use the native virtual resource router.

## Scene Use

```html
<script type="module">
  import '@honua-io/embed';
</script>

<honua-scene
  tileset-url="https://example.com/tileset.json"
  center="21.3069,-157.8583"
  height="1800"
  heading="20"
  pitch="-35">
</honua-scene>
```

`<honua-scene>` uses CesiumJS from npm and the package build copies Cesium runtime assets into `dist/cesium`. CesiumJS is Apache-2.0 open source; Cesium ion is optional and only needed when an integrator chooses ion-hosted assets or services.

Offline browser/WebView packages can assign a host-controlled resolver:

```js
import { createCacheStorageScenePackageResolver } from '@honua-io/embed';

const scene = document.querySelector('honua-scene');
scene.packageAssetResolver = createCacheStorageScenePackageResolver({
  cacheName: 'honua-scene-packages',
  responseMode: 'cache-url',
});
scene.setAttribute('package-id', manifest.packageId);
scene.setAttribute('tileset-asset', primaryTileset.path);
scene.setAttribute('package-expires-at', manifest.offlineUseExpiresAtUtc);
```

`responseMode: 'cache-url'` returns stable package-local URLs so Cesium can
resolve nested 3D Tiles, terrain, textures, and metadata relative to the entry
asset. Serve the configured URL prefix from a service worker or WebView bridge
with `matchCacheStorageScenePackageRequest(...)`. Use `responseMode:
'object-url'` only for standalone assets or hosts that rewrite nested
references.

## Map Attributes

| Attribute | Purpose |
| --- | --- |
| `service-url` | Honua service or FeatureServer base URL. |
| `layer-ids` | Comma-separated layer identifiers. |
| `api-key` | API key for integrations. It is available in `element.config` but never rendered. |
| `center` | Initial latitude/longitude pair, for example `21.3069,-157.8583`. |
| `zoom` | Initial zoom level, clamped from `0` to `24`. |
| `bbox` | Initial bounds as `minLon,minLat,maxLon,maxLat`. |
| `basemap` | `streets`, `satellite`, `dark`, or an integration-defined style id. |
| `interactive` | Enables keyboard focus and zoom controls. |
| `search` | Shows the search control and emits `honua-map-search`. |
| `identify` | Enables click/identify events and emits `honua-map-identify`. |
| `attribution` | Optional attribution text. No Honua branding is shown by default. |
| `theme` | `light` or `dark`. |
| `label` | Accessible map label, defaulting to `Embedded map`. |

## Scene Attributes

| Attribute | Purpose |
| --- | --- |
| `tileset-url` | External or Honua-hosted 3D Tiles `tileset.json` URL. |
| `terrain-url` | Optional Cesium terrain provider URL. |
| `package-id` | SDK-validated offline scene package identifier. |
| `tileset-asset` | Package-local `tileset.json` path resolved by `packageAssetResolver`. |
| `terrain-asset` | Optional package-local terrain asset path resolved by `packageAssetResolver`. |
| `package-expires-at` | Offline-use expiry timestamp. Expired packages emit `expired-package`. |
| `ion-token` | Optional Cesium ion token. It is not rendered. |
| `cesium-base-url` | Optional URL for hosted Cesium `Assets`, `Workers`, `ThirdParty`, and `Widgets` (`https:`, same-origin relative path, or `http://localhost` / `http://127.0.0.1` for local dev). |
| `metadata-url` | URL of a `honua-scene-metadata/v1` document. The scene fetches and parses it, then emits `honua-scene-metadata-change`. |
| `center` | Initial latitude/longitude pair, for example `21.3069,-157.8583`. |
| `height` | Initial camera height in meters. |
| `heading` | Initial camera heading in degrees. |
| `pitch` | Initial camera pitch in degrees. |
| `roll` | Initial camera roll in degrees. |
| `autoload` | Set to `false`, `0`, or `no` to disable automatic loading. |
| `theme` | `light` or `dark`. |

`HonuaSceneElement` also exposes an imperative API: `metadata` (property),
`applyView(view)`, `addLayer(metadata)`, `removeLayer(id)`,
`setLayerVisibility(id, visible)`, `setLayerOpacity(id, opacity)`,
`getLayer(id)`, and `samplePoint(x, y)` (returns
`{ latitude, longitude, height } | null` for the surface picked at canvas-space
`x`/`y`). `addLayer` is also re-entrant — calling it again with the same `id`
but a different `kind` or `url` detaches the previous tileset and reloads from
the new source. See the [Scene Controls guide](../../docs/guides/scene-controls.md)
for the metadata shape and the full event reference.

## Events

| Event | Detail |
| --- | --- |
| `honua-map-ready` | Current `HonuaMapConfig`. |
| `honua-map-config-change` | Current `HonuaMapConfig`. |
| `honua-map-search` | `{ query, config }`. |
| `honua-map-identify` | `{ x, y, config }`. |
| `honua-scene-ready` | `{ config, widget, tileset }`. |
| `honua-scene-config-change` | Current `HonuaSceneConfig`. |
| `honua-scene-load-error` | `{ source, code, message, config, error }`. |
| `honua-scene-camera-change` | `{ center, height, orientation, config }`. |
| `honua-scene-identify` | `{ x, y, picked, position, config }` where `position` is `{ latitude, longitude, height } \| null`. |
| `honua-scene-metadata-change` | `{ metadata, source }`. |
| `honua-scene-metadata-error` | `{ url, code, message, path?, error? }`. |
| `honua-scene-layer-change` | `{ layerId, reason, layer, visible, opacity }`. |
| `honua-scene-layer-toggle` | `{ layerId, visible, controlId }` (from `<honua-scene-layers>`). |
| `honua-scene-layer-opacity` | `{ layerId, opacity, controlId }`. |
| `honua-scene-bookmark-apply` | `{ bookmarkId, view, controlId }`. |
| `honua-scene-timeline-change` | `{ phaseId, startUtc, endUtc, visibleLayerIds, controlId }`. |
| `honua-scene-compare-set` | `{ modeId, side, leftLayerIds, rightLayerIds, controlId }`. |
| `honua-scene-feature-select` | `{ featureId, attributes, controlId }`. |
| `honua-scene-measurement-add` | `{ measurementId, kind, points, distance?, area?, controlId }`. |
| `honua-scene-measurement-clear` | `{ measurementId, controlId }`. |
| `honua-scene-control-error` | `{ controlId, kind, message, error? }`. |
| `honua-embed-extension-error` | `{ extensionId, target, lifecycle, error }`. |

## Scene Controls

`<honua-scene-layers>`, `<honua-scene-bookmarks>`, `<honua-scene-timeline>`,
`<honua-scene-compare>`, `<honua-scene-inspector>`, and
`<honua-scene-measure>` compose with `<honua-scene>` and consume a typed
`HonuaSceneMetadata` document instead of hard-coded URLs. Bind a control to a
scene with `for="<css-selector>"` (or place it as a sibling and let it resolve
the nearest preceding `<honua-scene>`).

```html
<honua-scene
  id="scene"
  metadata-url="/scenes/site.json"
  tileset-url="https://example.test/site/primary/tileset.json">
</honua-scene>
<honua-scene-layers for="#scene"></honua-scene-layers>
<honua-scene-bookmarks for="#scene"></honua-scene-bookmarks>
<honua-scene-timeline for="#scene"></honua-scene-timeline>
<honua-scene-compare for="#scene"></honua-scene-compare>
<honua-scene-inspector for="#scene"></honua-scene-inspector>
<honua-scene-measure for="#scene"></honua-scene-measure>
```

`metadata-url` carries the control content (layers/bookmarks/timeline/
compare/inspector); `tileset-url`, `terrain-url`, or a configured offline
package still has to be set for the primary 3D Tiles dataset to load.

See the [Scene Controls guide](../../docs/guides/scene-controls.md) for the
metadata schema, control composition recipes, and the full typed event
surface. The local `examples/scene-construction/` demo wires all six controls
together against a public CesiumGS sample tileset.

## Generated Map Snippets

```ts
import { createHonuaMapSnippet } from '@honua-io/embed';

const snippet = createHonuaMapSnippet({
  serviceUrl: 'https://services.honua.example/FeatureServer',
  layerIds: ['assets', 'work-orders'],
  center: { latitude: 21.3069, longitude: -157.8583 },
  zoom: 12,
  interactive: true,
  search: true,
  identify: true,
  label: 'City asset map',
  style: {
    accent: '#0f766e',
    fontFamily: 'Aptos, sans-serif',
  },
}, {
  elementName: 'city-asset-map',
});
```

Custom element names generate a script that calls `defineHonuaMapElement(...)`.
`apiKey` is omitted unless `includeCredentials: true` is passed.

For CDN distribution, use `createHonuaMapCdnSnippet`. It emits the CDN module
script and the same white-label custom element markup. When a custom
`elementName` is provided, the snippet imports `defineHonuaMapElement(...)` from
the CDN bundle and registers that branded tag name.

```ts
import { createHonuaMapCdnSnippet } from '@honua-io/embed/snippets';

const snippet = createHonuaMapCdnSnippet({
  serviceUrl: 'https://services.honua.example/FeatureServer',
  layerIds: ['assets'],
  interactive: true,
  label: 'City asset map',
}, {
  scriptUrl: 'https://cdn.honua.dev/embed.js',
  scriptAttributes: {
    integrity: 'sha384-...',
    crossOrigin: 'anonymous',
  },
});
```

After `npm run build`, generate `dist/cdn-manifest.json` for CDN publishing
metadata:

```bash
npm run cdn:manifest
```

The manifest records the package name/version, default CDN URLs, and each
published file's byte size, SHA-256 hash, and SHA-384 SRI value. It
includes core entries such as `embed.js`, `index.js`, `iframe.js`, and
`snippets.js`, plus React/Vue wrapper entries and top-level Vite chunks, alongside the files in `map-host/`. It does
not enumerate the copied Cesium asset tree. Use the manifest entry for the
hosted script when emitting CDN snippets. The publish workflow also uploads the
built `dist/` directory as a CDN artifact for operators that promote static
assets separately from the npm package.

```ts
const manifest = await fetch('https://cdn.honua.dev/cdn-manifest.json').then((response) => response.json());
const embedEntry = manifest.files.find((file) => file.path === 'embed.js');

const snippet = createHonuaMapCdnSnippet(options, {
  scriptUrl: embedEntry.url,
  scriptAttributes: {
    integrity: embedEntry.integrity,
    crossOrigin: 'anonymous',
  },
});
```

Server-side builders that only generate markup can import from
`@honua-io/embed/snippets` to avoid loading the browser custom element
entrypoint.

Embed configurators can route a user-selected target through
`createHonuaMapEmbedBuilderSnippet` instead of duplicating switch logic across
the concrete helpers. The default target is `web-component`; supported map
targets are `web-component`, `cdn`, `iframe`, `react`, `react-iframe`, `vue`,
`vue-iframe`, `angular`, and `angular-iframe`.

```ts
import { createHonuaMapEmbedBuilderSnippet } from '@honua-io/embed/snippets';

const snippet = createHonuaMapEmbedBuilderSnippet(options, {
  target: selectedTarget,
  cdn: {
    scriptUrl: 'https://cdn.honua.dev/embed.js',
    scriptAttributes: {
      integrity: 'sha384-...',
      crossOrigin: 'anonymous',
    },
  },
  iframe: {
    iframeUrl: 'https://cdn.honua.dev/embed/map.html',
    parentOrigin: 'https://portal.example.com',
  },
});
```

For hosts that cannot load custom elements, use `createHonuaMapIframeSnippet`.
Map options are encoded into the iframe URL query string, with `apiKey` omitted
unless `includeCredentials: true` is passed. The package build includes the
static fallback shell at `dist/embed/map.html`; CDN deployments can serve that
file as `https://cdn.honua.dev/embed/map.html`.

```ts
import { createHonuaMapIframeSnippet } from '@honua-io/embed/snippets';

const snippet = createHonuaMapIframeSnippet({
  serviceUrl: 'https://services.honua.example/FeatureServer',
  layerIds: ['assets'],
  search: true,
  identify: true,
  label: 'City asset map',
}, {
  iframeUrl: 'https://cdn.honua.dev/embed/map.html',
  parentOrigin: 'https://portal.example.com',
  iframe: {
    title: 'City asset map',
  },
});
```

The iframe shell imports `../iframe.js`, hydrates a full-frame `<honua-map>`
from the query string, and forwards `honua-map-ready`,
`honua-map-config-change`, `honua-map-search`, and `honua-map-identify` to the
parent window with `{ source: 'honua-map-iframe', version: 1, type, detail }`.
Credentials (`apiKey`, `ionToken`) are stripped from forwarded event details.
Set an explicit `http:`/`https:` `parentOrigin` when generating snippets so
forwarded messages and inbound `honua-map-configure` commands are scoped to the
embedding application origin. When `parent-origin` is omitted, set to `*`, or
malformed, the iframe disables both parent event forwarding and inbound
configure commands instead of falling back to `*`. Generated iframe snippets
default to `sandbox="allow-scripts allow-forms"` (omitting `allow-same-origin`
when `parentOrigin` is omitted, relative, or same-origin with `iframeUrl`) and
include `allow-same-origin` only when an explicit cross-origin `parentOrigin`
differs from an absolute `http:`/`https:` `iframeUrl` origin (preserving
origin-scoped `postMessage` and configure commands without enabling same-origin
sandbox escape). A security warning comment is prepended whenever
`includeCredentials: true` embeds a credential in query parameters or markup.

Hosts can validate and subscribe to forwarded iframe events from the browser
entrypoint. The `origin` filter is the iframe shell origin.

```js
import { addHonuaMapIframeMessageListener } from '@honua-io/embed/iframe';

const iframe = document.querySelector('#asset-map-frame');
const disconnect = addHonuaMapIframeMessageListener((message) => {
  if (message.type === 'honua-map-search') {
    console.log(message.detail);
  }
}, {
  origin: 'https://cdn.honua.dev',
  source: iframe.contentWindow,
});
```

Framework hosts can generate starter components without taking a React, Vue, or
Angular dependency from this package. These helpers reuse the same map options,
HTML escaping, iframe query serialization, and default credential omission as
the plain snippet helpers.

```ts
import {
  createHonuaMapAngularIframeSnippet,
  createHonuaMapReactSnippet,
  createHonuaMapVueSnippet,
} from '@honua-io/embed/snippets';

const reactComponent = createHonuaMapReactSnippet({
  serviceUrl: 'https://services.honua.example/FeatureServer',
  layerIds: ['assets'],
  search: true,
  label: 'City asset map',
}, {
  componentName: 'CityAssetMap',
});

const vueComponent = createHonuaMapVueSnippet({
  basemap: 'satellite',
  identify: true,
});

const angularIframeComponent = createHonuaMapAngularIframeSnippet({
  search: true,
}, {
  iframeUrl: 'https://cdn.honua.dev/embed/map.html',
  parentOrigin: 'https://portal.example.com',
});
```

Framework hosts that want package entry points instead of generated source can
import typed wrappers from `@honua-io/embed/react`, `@honua-io/embed/vue`, or
`@honua-io/embed/angular`. React, Vue, and Angular are optional peer
dependencies and are not bundled into the core custom element entrypoint. The
Angular subpath is partial-compiled for Angular application builds and should be
processed by the Angular linker in the host application.

```tsx
import { HonuaMap, HonuaMapBuilder } from '@honua-io/embed/react';

export function AssetMap() {
  return (
    <>
      <HonuaMap
        serviceUrl="https://services.honua.example/FeatureServer"
        layerIds={['assets', 'work-orders']}
        search
        identify
        label="City asset map"
        themeStyle={{ accent: '#0f766e' }}
        onSearch={(detail) => console.log(detail.query)}
      />
      <HonuaMapBuilder
        serviceUrl="https://services.honua.example/FeatureServer"
        target="cdn"
        scriptUrl="https://cdn.honua.dev/embed.js"
        onChange={(detail) => console.log(detail.state.snippet)}
      />
    </>
  );
}
```

```vue
<script setup lang="ts">
import { HonuaMap } from '@honua-io/embed/vue';

const layers = ['assets', 'work-orders'];
</script>

<template>
  <HonuaMap
    service-url="https://services.honua.example/FeatureServer"
    :layer-ids="layers"
    search
    identify
    label="City asset map"
    @search="(detail) => console.log(detail.query)"
  />
</template>
```

```ts
import { Component } from '@angular/core';
import { HonuaMapComponent } from '@honua-io/embed/angular';

@Component({
  selector: 'asset-map',
  standalone: true,
  imports: [HonuaMapComponent],
  template: `
    <honua-map-wrapper
      [serviceUrl]="'https://services.honua.example/FeatureServer'"
      [layerIds]="['assets', 'work-orders']"
      [search]="true"
      [identify]="true"
      [label]="'City asset map'"
      (searchEvent)="handleSearch($event)">
    </honua-map-wrapper>
  `,
})
export class AssetMapComponent {
  handleSearch(detail: { query: string }) {
    console.log(detail.query);
  }
}
```

The wrapper prop names follow the typed embed option shape. Use `themeStyle` for
Honua CSS custom properties so framework-native `style` bindings remain
available for layout.

Use `applyHonuaMapOptions(element, options)` to apply the same options shape to
an existing map element at runtime.

## Embed Builder State

Admin portals can use the builder helpers to power a live configurator without
hand-assembling layer selections, preview attributes, validation, and snippets.
The state helper consumes catalog layer options, normalizes the selected layer
ids, reports warnings/errors for the host UI, and delegates final snippet output
to the existing web component, CDN, iframe, React, Vue, or Angular generators.

```ts
import {
  applyHonuaMapBuilderState,
  createHonuaMapBuilderState,
} from '@honua-io/embed';

const state = createHonuaMapBuilderState({
  serviceUrl: 'https://services.honua.example/FeatureServer',
  availableLayers: [
    { id: 'assets', label: 'Assets', defaultSelected: true },
    { id: 'work-orders', label: 'Work orders' },
  ],
  selectedLayerIds: ['assets', 'work-orders'],
  center: { latitude: 21.3069, longitude: -157.8583 },
  zoom: 12,
  interactive: true,
  search: true,
  identify: true,
  label: 'City asset map',
}, {
  target: 'cdn',
  cdn: {
    scriptUrl: 'https://cdn.honua.dev/embed.js',
  },
});

applyHonuaMapBuilderState(document.querySelector('honua-map'), state);
console.log(state.issues, state.snippet);
```

`state.issues` contains warning/error objects suitable for form validation.
Credentials are omitted from generated snippets unless `includeCredentials` is
explicitly enabled for the selected target.

## Embed Builder Element

Use `<honua-map-builder>` when an admin portal needs a complete, framework-free
configurator surface. It renders source, layer, view, branding, and output
controls, keeps a live `<honua-map>` preview in sync, emits
`honua-map-builder-change`, and writes the generated snippet into a readonly
textarea.

```html
<script type="module">
  import '@honua-io/embed';
</script>

<honua-map-builder
  service-url="https://services.honua.example/FeatureServer"
  layer-ids="assets,work-orders"
  center="21.3069,-157.8583"
  zoom="12"
  interactive
  identify
  target="cdn"
  script-url="https://cdn.honua.dev/embed.js">
</honua-map-builder>
```

Layer catalogs can be supplied through the `availableLayers` property or an
`available-layers` JSON attribute. The generated output omits `api-key` unless
the admin explicitly enables credential output.

## Generated Scene Snippets

```ts
import { createHonuaSceneSnippet } from '@honua-io/embed';

const snippet = createHonuaSceneSnippet({
  tilesetUrl: 'https://example.com/tileset.json',
  terrainUrl: 'https://example.com/terrain',
  metadataUrl: 'https://example.com/site.metadata.json',
  center: { latitude: 21.3069, longitude: -157.8583 },
  height: 1800,
  heading: 20,
  pitch: -35,
  roll: 0,
  theme: 'dark',
  autoload: true,
  cesiumBaseUrl: 'https://cdn.example.com/cesium/',
}, {
  elementName: 'city-construction-scene',
});
```

Scene snippet helpers target public or externally hosted 3D Tiles, terrain, and
metadata URLs. They do not create Honua server contracts or SDK scene metadata.
Custom element names generate a script that calls
`defineHonuaSceneElement(...)`. `ionToken` is omitted unless
`includeCredentials: true` is passed.

For CDN distribution, use `createHonuaSceneCdnSnippet`. It emits the CDN module
script and the same white-label custom element markup. When a custom
`elementName` is provided, the snippet imports `defineHonuaSceneElement(...)`
from the CDN bundle and registers that branded tag name.

```ts
import { createHonuaSceneCdnSnippet } from '@honua-io/embed/snippets';

const snippet = createHonuaSceneCdnSnippet({
  tilesetUrl: 'https://example.com/tileset.json',
  metadataUrl: 'https://example.com/site.metadata.json',
  autoload: true,
}, {
  scriptUrl: 'https://cdn.honua.dev/embed.js',
  scriptAttributes: {
    integrity: 'sha384-...',
    crossOrigin: 'anonymous',
  },
});
```

Use `applyHonuaSceneOptions(element, options)` to apply the same scene options
shape to an existing scene element at runtime.

For hosts that cannot load custom elements, use
`createHonuaSceneIframeSnippet`. Scene options are encoded into the iframe URL
query string, with `ionToken` omitted unless `includeCredentials: true` is
passed. The package build includes the static fallback shell at
`dist/embed/scene.html`; CDN deployments can serve that file as
`https://cdn.honua.dev/embed/scene.html`.

```ts
import { createHonuaSceneIframeSnippet } from '@honua-io/embed/snippets';

const snippet = createHonuaSceneIframeSnippet({
  metadataUrl: 'https://example.com/site.metadata.json',
  autoload: true,
}, {
  parentOrigin: 'https://portal.example.com',
  iframe: {
    title: 'Construction scene',
  },
});
```

The iframe shell imports `../iframe.js`, hydrates a full-frame `<honua-scene>`
from the query string, and forwards only core scene events to the parent window:
`honua-scene-ready`, `honua-scene-config-change`,
`honua-scene-load-error`, `honua-scene-camera-change`,
`honua-scene-identify`, `honua-scene-metadata-change`,
`honua-scene-metadata-error`, and `honua-scene-layer-change`. Cesium widget,
tileset, picked object, and error references are sanitized before forwarding so
messages stay cloneable.

Framework hosts can generate scene starter components with the same public URL
and credential-omission behavior as the plain helpers:

```ts
import {
  createHonuaSceneAngularIframeSnippet,
  createHonuaSceneReactSnippet,
  createHonuaSceneVueSnippet,
} from '@honua-io/embed/snippets';

const reactComponent = createHonuaSceneReactSnippet({
  tilesetUrl: 'https://example.com/tileset.json',
  metadataUrl: 'https://example.com/site.metadata.json',
  autoload: true,
}, {
  componentName: 'ConstructionScene',
});

const vueComponent = createHonuaSceneVueSnippet({
  metadataUrl: 'https://example.com/site.metadata.json',
});

const angularIframeComponent = createHonuaSceneAngularIframeSnippet({
  metadataUrl: 'https://example.com/site.metadata.json',
  autoload: true,
}, {
  iframeUrl: 'https://cdn.honua.dev/embed/scene.html',
  parentOrigin: 'https://portal.example.com',
});
```

## Embed Governance

```ts
import { bindHonuaMapGovernance } from '@honua-io/embed';

const binding = bindHonuaMapGovernance(document.querySelector('honua-map')!, {
  integrationId: 'city-work-orders',
  origin: window.location.origin,
  policy: {
    requiredApiKey: true,
    allowedOrigins: ['https://portal.example.com'],
    allowedServiceOrigins: ['https://services.example.com'],
    allowedLayerIds: ['assets', 'work-orders'],
  },
  sink: (event) => {
    console.log(event.type, event.layerIds, event.apiKeyPresent);
  },
});
```

The governance helper records redacted view, config-change, search, identify,
and policy-denied analytics from existing map events. It can evaluate
server-provided API-key/domain/layer/rate-limit policy state on the client, but
authoritative issuance, CORS, rate limiting, and analytics ingestion remain
server/admin responsibilities.

## Host Extensions

```ts
import { registerHonuaEmbedExtension } from '@honua-io/embed';

const registration = registerHonuaEmbedExtension({
  id: 'isv-locate',
  target: 'map',
  activate(context) {
    context.addControl({
      id: 'locate',
      label: 'Locate asset',
      text: 'L',
      onClick: (_event, clickContext) => {
        clickContext.dispatch('isv-locate', {
          zoom: clickContext.config.zoom,
        });
      },
    });
  },
});
```

Extensions are runtime host hooks for controls, CSS variables, and DOM events.
Shared plugin manifests, source descriptors, and data contracts should come from
versioned `Honua.Sdk.*` packages.

## Styling

The component uses Shadow DOM and exposes CSS custom properties:

```css
honua-map {
  --honua-map-accent: #1f7a8c;
  --honua-map-surface: #ffffff;
  --honua-map-border: rgba(19, 33, 44, 0.16);
  --honua-map-font-family: Inter, sans-serif;
}

honua-scene {
  --honua-scene-accent: #4fb4c8;
  --honua-scene-background: #101820;
  --honua-scene-font-family: Inter, sans-serif;
}
```

This package provides embeddable APIs, accessibility shells, theming, and integration events. Follow-on work can connect the 2D map surface to Honua feature/query endpoints and wire `<honua-scene>` to Honua-hosted scene registries, terrain services, and generated 3D Tiles.
