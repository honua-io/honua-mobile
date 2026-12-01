import { expect, test } from "@playwright/test";
import { createServer } from "node:http";
import { readFile } from "node:fs/promises";
import { resolve, sep } from "node:path";
import { pathToFileURL } from "node:url";
import { once } from "node:events";

const assets = new URL("../dist/", import.meta.url);
const installedHost = process.env.HONUA_MAP_BROWSER_ASSET_DIR
  ? pathToFileURL(resolve(process.env.HONUA_MAP_BROWSER_ASSET_DIR) + sep) : null;
const archive = await readFile(new URL("../../../tests/fixtures/maps/world.pmtiles", import.meta.url));
const origin = "https://honua-local.invalid";
const coordinate = { latitude: 21.31, longitude: -157.86 };
let host;
let server;

test.beforeAll(async () => {
  server = createServer(async (request, response) => {
    const pathname = new URL(request.url, "http://localhost").pathname;
    if (installedHost && !pathname.startsWith("/map-host/")) {
      response.writeHead(404).end();
      return;
    }
    const root = installedHost ?? assets;
    const file = new URL(installedHost ? pathname.slice("/map-host/".length) : "." + pathname, root);
    if (!file.href.startsWith(root.href)) {
      response.writeHead(404).end();
      return;
    }
    try {
      const data = await readFile(file);
      const type = pathname.endsWith(".html") ? "text/html" : pathname.endsWith(".css") ? "text/css" : "text/javascript";
      response.writeHead(200, { "Content-Type": type }).end(data);
    } catch {
      response.writeHead(404).end();
    }
  });
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  host = "http://127.0.0.1:" + server.address().port;
});

test.afterAll(() => new Promise(resolve => server.close(resolve)));

test("bundled host renders offline tiles, exchanges v1 messages and reports WebGL loss", async ({ context, page }) => {
  const ranges = [];
  const violations = [];
  await page.exposeFunction("recordCspViolation", directive => violations.push(directive));
  await page.addInitScript(() => {
    const channel = new EventTarget();
    window.bridgeEvents = [];
    channel.postMessage = message => window.bridgeEvents.push(message);
    window.chrome ??= {};
    window.chrome.webview = channel;
    window.addEventListener("securitypolicyviolation", event => window.recordCspViolation(event.violatedDirective));
  });
  await context.route(origin + "/offline/pmtiles/world", async route => {
    const request = route.request();
    const headers = {
      "Access-Control-Allow-Origin": host,
      "Access-Control-Allow-Headers": "range, if-match, if-none-match",
      "Access-Control-Expose-Headers": "Content-Range, Accept-Ranges, ETag",
      "Accept-Ranges": "bytes",
      "ETag": '"offline-world"',
    };
    if (request.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
    const match = /^bytes=(\d+)-(\d*)$/.exec(request.headers().range || "");
    if (!match) return route.fulfill({ status: 400, headers });
    const start = Number(match[1]);
    const end = match[2] ? Math.min(Number(match[2]), archive.length - 1) : archive.length - 1;
    ranges.push([start, end]);
    await route.fulfill({ status: 206, headers: { ...headers, "Content-Range": `bytes ${start}-${end}/${archive.length}` }, body: archive.subarray(start, end + 1) });
  });
  const featureRoute = origin + "/offline/features/dynamic/locations";
  await context.route(featureRoute + "?*", route => route.fulfill({
    headers: { "Access-Control-Allow-Origin": host, "Cache-Control": "no-store" },
    json: { type: "Feature", properties: { name: new URL(route.request().url()).searchParams.get("rev") },
      geometry: { type: "Point", coordinates: [coordinate.longitude, coordinate.latitude] } },
  }));
  const send = message => page.evaluate(data => window.chrome.webview.dispatchEvent(new MessageEvent("message", { data })), { v: 1, ...message });
  const next = async (type, requestId) => {
    const handle = await page.waitForFunction(([type, id]) => window.bridgeEvents.find(event =>
      event.v === 1 && event.type === type && (!id || event.requestId === id)), [type, requestId]);
    return handle.jsonValue();
  };
  const rpc = async (type, payload) => {
    const requestId = crypto.randomUUID();
    await send({ type, requestId, ...payload });
    const result = await next("rpcResponse", requestId);
    expect(result.success).toBe(true);
    return result;
  };

  await page.goto(host + "/map-host/map-host.html");
  const style = {
    version: 8,
    sources: {
      world: { type: "raster", url: "pmtiles://" + origin + "/offline/pmtiles/world", tileSize: 256 },
      survey: { type: "geojson", data: { type: "Feature", properties: { name: "Survey site" },
        geometry: { type: "Point", coordinates: [coordinate.longitude, coordinate.latitude] } } },
    },
    layers: [
      { id: "tiles", type: "raster", source: "world" },
      { id: "sites", type: "circle", source: "survey", paint: { "circle-radius": 12 } },
    ],
  };
  const initialize = style => send({ type: "init", virtualResourceOrigin: origin, camera: { center: coordinate, zoom: 1, bearing: 0, pitch: 0 },
    isInteractive: true, minZoom: 0, maxZoom: 22, styleJson: JSON.stringify(style) });
  await initialize(style);
  await next("ready");
  await expect(page.locator("canvas.maplibregl-canvas")).toBeVisible();
  const tileOffset = Number(archive.readBigUInt64LE(56));
  await expect.poll(() => ranges.some(([start]) => start === tileOffset)).toBe(true);
  const { screenPoint } = await rpc("project", { coordinate });
  expect(screenPoint.x).toBeCloseTo(320, 0);
  expect(screenPoint.y).toBeCloseTo(240, 0);
  const roundTrip = await rpc("unproject", { point: screenPoint });
  expect(roundTrip.coordinate.latitude).toBeCloseTo(coordinate.latitude, 5);
  expect(roundTrip.coordinate.longitude).toBeCloseTo(coordinate.longitude, 5);
  await expect.poll(async () => {
    const result = await rpc("queryRenderedFeatures", { point: screenPoint, layerIds: ["sites"], hitRadiusDips: 4 });
    return result.features?.[0]?.properties?.name;
  }).toBe("Survey site");
  await page.mouse.click(screenPoint.x, screenPoint.y);
  const tapped = await next("featureTapped");
  expect(tapped.features[0].layerId).toBe("sites");
  const layer = { id: "locations", kind: "Feature", sourceId: "observations", sourceProtocol: "geojson", isVisible: true, zIndex: 0 };
  const replacement = { ...layer, filter: "active = true" };
  const publish = rev => send({ type: "setFeatureLayerData", layerId: layer.id, virtualDataUri: featureRoute + "?rev=" + rev });
  const visibleNames = async () => {
    const result = await rpc("queryRenderedFeatures", { point: screenPoint, layerIds: [layer.id], hitRadiusDips: 4 });
    return result.features.map(feature => feature.properties.name);
  };
  await send({ type: "applyLayerDiff", added: [layer] });
  await publish("original");
  await expect.poll(visibleNames).toEqual(["original"]);

  const replacementStyle = { version: 8, sources: { probe: style.sources.survey }, layers: [{ id: "probe", type: "circle", source: "probe" }] };
  await send({ type: "setStyle", styleJson: JSON.stringify(replacementStyle) });
  await send({ type: "applyLayerDiff", updated: [replacement] });
  // A rendered probe confirms the replacement style has loaded before testing the invalidated overlay.
  await expect.poll(async () => (await rpc("queryRenderedFeatures", { point: screenPoint, layerIds: ["probe"], hitRadiusDips: 4 })).features.length).toBe(1);
  await expect.poll(visibleNames).toEqual([]);
  await publish("current");
  await expect.poll(visibleNames).toEqual(["current"]);
  await page.locator("canvas.maplibregl-canvas").evaluate(canvas => {
    canvas.getContext("webgl2").getExtension("WEBGL_lose_context").loseContext();
  });
  expect((await next("rendererLost")).reason).toMatch(/context/i);
  await page.reload();
  await initialize(replacementStyle);
  await next("ready");
  await send({ type: "applyLayerDiff", added: [replacement] });
  await publish("current");
  await expect.poll(visibleNames).toEqual(["current"]);
  expect(violations).toEqual([]);
});

test("public embed.js loads the 2D engine, worker and custom style on demand", async ({ page }) => {
  const paths = [];
  const errors = [];
  page.on("request", request => paths.push(new URL(request.url()).pathname));
  page.on("pageerror", error => errors.push(error.message));
  await page.exposeFunction("recordMapError", message => errors.push(message));
  await page.addInitScript(() => {
    document.addEventListener("honua-map-error", event => window.recordMapError(event.detail.message));
  });
  await page.route(host + "/consumer", route => route.fulfill({
    contentType: "text/html",
    body: '<!doctype html><main></main>',
  }));
  await page.route(host + "/fixture-style.json", route => route.fulfill({
    json: {
      version: 8,
      sources: { sites: { type: "geojson", data: { type: "Point", coordinates: [0, 0] } } },
      layers: [{ id: "sites", type: "circle", source: "sites" }],
    },
  }));
  await page.goto(host + "/consumer");
  await page.evaluate(async () => { await import("/embed.js"); });
  expect(await page.evaluate(() => Boolean(customElements.get("honua-map")))).toBe(true);
  expect(paths).not.toContain("/map-host/engine.js");
  await page.evaluate(() => {
    const map = document.createElement("honua-map");
    map.setAttribute("basemap", "/fixture-style.json");
    map.setAttribute("zoom", "4");
    map.setAttribute("interactive", "true");
    document.querySelector("main").append(map);
  });
  const map = page.locator("honua-map");
  await expect(map.locator("canvas.maplibregl-canvas")).toBeVisible();
  await expect.poll(() => paths).toContain("/fixture-style.json");
  await expect.poll(() => paths).toContain("/map-host/maplibre-gl-csp-worker.js");
  await map.getByRole("button", { name: "Zoom in" }).click();
  await expect(map).toHaveAttribute("zoom", "5");
  expect(paths).toContain("/map-host/engine.js");
  expect(paths.some(path => /cesium/i.test(path))).toBe(false);
  expect(errors).toEqual([]);
});
