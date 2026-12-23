import { readFile } from "node:fs/promises";
import { coordinate, expect, origin, test } from "./map-page.mjs";

const archive = await readFile(new URL("../../../tests/fixtures/maps/world.pmtiles", import.meta.url));

test("bundled host renders offline tiles, exchanges v1 messages and reports WebGL loss", async ({ context, host, map, page }) => {
  const { initialize, next, rpc, send, violations } = map;
  const ranges = [];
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
