import { coordinate, expect, test } from "./map-page.mjs";

const emptyStyle = { version: 8, sources: {}, layers: [] };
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
