import { coordinate, expect, origin, test } from "./map-page.mjs";

const emptyStyle = { version: 8, sources: {}, layers: [] };
const pixel = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M/wHwAEBgIApD5fRAAAAABJRU5ErkJggg==", "base64");
const layer = { id: "assets", kind: "Feature", sourceId: "assets", sourceProtocol: "ogc-features", isVisible: true, zIndex: 0 };
const exactIds = {
  "small integer": "42",
  "19-digit integer": "9007199254740993123",
  "zero-padded number": "007",
  "UUID": "0d4b7f8e-93c1-4a53-8f0e-2f4d9f8a7c11",
};

/** GeoJSON as the native side writes it, with the exact id in a property. */
const pointFeature = id => ({
  type: "Feature", id, geometry: { type: "Point", coordinates: [coordinate.longitude, coordinate.latitude] },
  properties: { name: "Hydrant", "honua:id": id },
});

async function showMap(map, camera) {
  await map.initialize(emptyStyle, camera);
  await map.next("ready");
}

async function center(map) {
  return (await map.rpc("project", { coordinate })).screenPoint;
}

async function waitUntilRendered(map, point) {
  await expect.poll(async () =>
    (await map.rpc("queryRenderedFeatures", { point, hitRadiusDips: 4 })).features.length).toBeGreaterThan(0);
}

for (const [name, id] of Object.entries(exactIds)) {
  test(`Tap_ReturnsExactId of a feature: ${name}`, async ({ map, page }) => {
    await showMap(map);
    await map.send({ type: "applyLayerDiff", added: [layer] });
    await map.send({
      type: "setFeatureLayerData", layerId: layer.id,
      inlineGeoJson: JSON.stringify({ type: "FeatureCollection", features: [pointFeature(id)] }),
    });
    const point = await center(map);
    await waitUntilRendered(map, point);

    await page.touchscreen.tap(point.x, point.y);

    const [tapped] = (await map.next("featureTapped")).features;
    expect(tapped.id).toBe(id);
    expect(tapped.layerId).toBe(layer.id);
    expect(tapped.properties).toEqual({ name: "Hydrant" });
  });

  test(`Tap_ReturnsExactId of an annotation: ${name}`, async ({ map, page }) => {
    await showMap(map);
    await map.send({
      type: "applyAnnotationDiff",
      added: [{ id, annotationType: "Point", coordinates: [coordinate], metadata: { crew: "north" } }],
    });
    const point = await center(map);
    await waitUntilRendered(map, point);

    await page.touchscreen.tap(point.x, point.y);

    const [tapped] = (await map.next("featureTapped")).features;
    expect(tapped.id).toBe(id);
    expect(tapped.properties).toEqual({ crew: "north" });
  });
}

test("sprites and tiles for the density of the screen are drawn", async ({ context, deviceScaleFactor, map }) => {
  const requested = [];
  const density = deviceScaleFactor > 1 ? "@2x" : "";
  await context.route(origin + "/**", route => {
    const path = new URL(route.request().url()).pathname;
    requested.push(path);
    const headers = { "Access-Control-Allow-Origin": "*" };
    return path.endsWith(".json")
      ? route.fulfill({ headers, json: { hydrant: { x: 0, y: 0, width: 1, height: 1, pixelRatio: 1 } } })
      : route.fulfill({ headers, contentType: "image/png", body: pixel });
  });

  await map.initialize({
    version: 8,
    sprite: "https://tiles.example/sprites/assets",
    sources: {
      imagery: { type: "raster", tiles: ["https://tiles.example/urn:x:1/{z}/{x}/{y}{ratio}.png"], tileSize: 256 },
      hydrants: { type: "geojson", data: pointFeature("42") },
    },
    layers: [
      { id: "imagery", type: "raster", source: "imagery" },
      { id: "hydrants", type: "symbol", source: "hydrants", layout: { "icon-image": "hydrant", "icon-size": 20 } },
    ],
  });
  await map.next("ready");
  await waitUntilRendered(map, await center(map));

  const proxied = "/proxy/server/_public/https/tiles.example";
  await expect.poll(() => requested).toEqual(expect.arrayContaining([
    `${proxied}/sprites/assets${density}.json`,
    `${proxied}/sprites/assets${density}.png`,
    `${proxied}/urn:x:1/2/0/1${density}.png`,
  ]));
  expect(await map.eventTypes()).not.toContain("error");
});

test("a finger held in place is a long press and not a tap", async ({ map, page }) => {
  await showMap(map);
  const point = await center(map);
  const touch = { identifier: 1, clientX: point.x, clientY: point.y };
  const canvas = page.locator("canvas");

  await canvas.dispatchEvent("touchstart", { touches: [touch], targetTouches: [touch], changedTouches: [touch] });
  const pressed = await map.next("mapLongPressed");
  await canvas.dispatchEvent("touchend", { touches: [], targetTouches: [], changedTouches: [touch] });

  expect(pressed.screenPoint).toEqual(point);
  expect(pressed.coordinate.latitude).toBeCloseTo(coordinate.latitude, 6);
  expect(pressed.coordinate.longitude).toBeCloseTo(coordinate.longitude, 6);
  expect((await map.eventTypes()).filter(type => /Tapped|LongPressed/.test(type))).toEqual(["mapLongPressed"]);
});

test("a finger tap next to a 2-pixel line selects the line", async ({ map, page }) => {
  await showMap(map);
  await map.send({ type: "applyLayerDiff", added: [layer] });
  const line = pointFeature("main-7");
  line.geometry = { type: "LineString", coordinates: [[coordinate.longitude - 20, coordinate.latitude], [coordinate.longitude + 20, coordinate.latitude]] };
  await map.send({ type: "setFeatureLayerData", layerId: layer.id, inlineGeoJson: JSON.stringify(line) });
  const point = await center(map);
  await waitUntilRendered(map, point);

  await page.touchscreen.tap(point.x, point.y + 8);
  await expect.poll(async () => (await map.eventTypes()).some(type => type.endsWith("Tapped"))).toBe(true);

  test.fail(true, "A tap checks one pixel only.");
  expect(await map.eventTypes()).toContain("featureTapped");
});

test("annotations are drawn after a bad annotation", async ({ map }) => {
  await showMap(map);
  await map.send({ type: "applyAnnotationDiff", added: [{ id: "first", annotationType: "Point", coordinates: [coordinate] }] });
  const point = await center(map);
  await waitUntilRendered(map, point);
  await map.send({ type: "applyAnnotationDiff", removedIds: ["first"], added: [
    { id: "bad", annotationType: "Text", text: "Off the map", coordinates: [{ latitude: 95, longitude: 0 }] },
  ] });
  expect((await map.next("error")).message).toContain("latitude");

  await map.send({ type: "applyAnnotationDiff", added: [{ id: "second", annotationType: "Point", coordinates: [coordinate] }] });

  test.fail(true, "One bad annotation stops the drawing of all annotations.");
  await expect.poll(async () => (await map.rpc("queryRenderedFeatures", { point, hitRadiusDips: 4 })).features.map(feature => feature.id), { timeout: 3_000 })
    .toEqual(["second"]);
});
