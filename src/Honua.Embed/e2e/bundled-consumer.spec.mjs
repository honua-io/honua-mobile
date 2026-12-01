import { expect, test } from "@playwright/test";
import { execFile } from "node:child_process";
import { mkdir, mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { build, preview } from "vite";

const exec = promisify(execFile);
const packageDirectory = fileURLToPath(new URL("../", import.meta.url));
const base = "/field/";
let consumer;
let server;

function npm(args, cwd) {
  const cli = process.env.npm_execpath;
  return cli?.endsWith("npm-cli.js")
    ? exec(process.execPath, [cli, ...args], { cwd })
    : exec("npm", args, { cwd });
}

test.beforeAll(async ({}, testInfo) => {
  testInfo.setTimeout(120_000);
  consumer = await mkdtemp(join(tmpdir(), "honua-embed-consumer-"));
  const { stdout } = await npm(["pack", "--ignore-scripts", "--json", "--pack-destination", consumer], packageDirectory);
  const [{ filename }] = JSON.parse(stdout);
  await writeFile(join(consumer, "package.json"), JSON.stringify({ name: "field-map-consumer", private: true, type: "module" }));
  await npm(["install", "--ignore-scripts", "--prefer-offline", "--no-audit", "--no-fund", "./" + filename], consumer);
  await writeFile(join(consumer, "index.html"), `<!doctype html>
    <script type="module" src="./main.js"></script>
    <honua-map style="width: 480px; height: 320px" interactive zoom="4" basemap="${base}sites.json"></honua-map>`);
  await writeFile(join(consumer, "main.js"), 'import "@honua-io/embed";');
  await mkdir(join(consumer, "public"));
  await writeFile(join(consumer, "public", "sites.json"), JSON.stringify({
    version: 8,
    sources: { sites: { type: "geojson", data: { type: "Point", coordinates: [0, 0] } } },
    layers: [
      { id: "background", type: "background", paint: { "background-color": "#ffffff" } },
      { id: "site", type: "circle", source: "sites", paint: { "circle-radius": 20, "circle-color": "#ff0000" } },
    ],
  }));
  const config = { root: consumer, base, configFile: false, logLevel: "error" };
  await build(config);
  server = await preview({ ...config, preview: { host: "127.0.0.1", port: 0 } });
});

test.afterAll(async () => {
  await server?.close();
  if (consumer) await rm(consumer, { recursive: true, force: true });
});

test("installed npm package renders worker-processed data and supports zoom through 24", async ({ page }) => {
  const errors = [];
  page.on("pageerror", error => errors.push(error.message));
  await page.exposeFunction("recordMapError", message => errors.push(message));
  await page.addInitScript(() => {
    document.addEventListener("honua-map-error", event => window.recordMapError(event.detail.message));
  });
  await page.goto(`http://127.0.0.1:${server.httpServer.address().port}${base}`);
  const map = page.locator("honua-map");
  const canvas = map.locator("canvas.maplibregl-canvas");
  await expect(canvas).toBeVisible();
  await expect.poll(() => page.workers().map(worker => new URL(worker.url()).pathname))
    .toContainEqual(expect.stringMatching(/^\/field\/assets\/maplibre-gl-csp-worker-.*\.js$/));
  await expect.poll(async () => {
    const pixels = await canvas.screenshot();
    return page.evaluate(async base64 => {
      const image = await createImageBitmap(await (await fetch("data:image/png;base64," + base64)).blob());
      const context = new OffscreenCanvas(1, 1).getContext("2d");
      context.drawImage(image, Math.floor(image.width / 2), Math.floor(image.height / 2), 1, 1, 0, 0, 1, 1);
      image.close();
      return Array.from(context.getImageData(0, 0, 1, 1).data);
    }, pixels.toString("base64"));
  }).toEqual([255, 0, 0, 255]);

  await map.evaluate(element => element.setView({ latitude: 0, longitude: 0 }, 22));
  await map.getByRole("button", { name: "Zoom in" }).click();
  await expect(map).toHaveAttribute("zoom", "23");
  await map.getByRole("button", { name: "Zoom in" }).click();
  await expect(map).toHaveAttribute("zoom", "24");
  await map.getByRole("button", { name: "Zoom out" }).click();
  await expect(map).toHaveAttribute("zoom", "23");
  expect(errors).toEqual([]);
});
