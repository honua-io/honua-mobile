import { expect, test } from "@playwright/test";
import { createServer } from "node:http";
import { readFile } from "node:fs/promises";
import { once } from "node:events";

const assets = new URL("../dist/", import.meta.url);
const archive = await readFile(new URL("../../../tests/fixtures/maps/world.pmtiles", import.meta.url));
const origin = "https://honua-local.invalid";
const coordinate = { latitude: 21.31, longitude: -157.86 };
let host;
let server;

test.beforeAll(async () => {
  server = createServer(async (request, response) => {
    const pathname = new URL(request.url, "http://localhost").pathname;
    const file = new URL("." + pathname, assets);
    if (!file.href.startsWith(assets.href)) {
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
  await send({ type: "init", virtualResourceOrigin: origin, camera: { center: coordinate, zoom: 1, bearing: 0, pitch: 0 },
    isInteractive: true, minZoom: 0, maxZoom: 22, styleJson: JSON.stringify(style) });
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
  expect(violations).toEqual([]);
  await page.locator("canvas.maplibregl-canvas").evaluate(canvas => {
    canvas.getContext("webgl2").getExtension("WEBGL_lose_context").loseContext();
  });
  expect((await next("rendererLost")).reason).toMatch(/context/i);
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
