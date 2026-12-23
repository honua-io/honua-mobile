import { expect, test as base } from "@playwright/test";
import { createServer } from "node:http";
import { readFile } from "node:fs/promises";
import { resolve, sep } from "node:path";
import { pathToFileURL } from "node:url";
import { once } from "node:events";

const assets = new URL("../dist/", import.meta.url);
const installedHost = process.env.HONUA_MAP_BROWSER_ASSET_DIR
  ? pathToFileURL(resolve(process.env.HONUA_MAP_BROWSER_ASSET_DIR) + sep) : null;

export const origin = "https://honua-local.invalid";
export const coordinate = { latitude: 21.31, longitude: -157.86 };

async function serveMapHost(request, response) {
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
}

/** The page of the map host with the native side of the bridge replaced by the test. */
class MapPage {
  violations = [];

  constructor(page, host) {
    this.page = page;
    this.host = host;
  }

  async open() {
    await this.page.exposeFunction("recordCspViolation", directive => this.violations.push(directive));
    await this.page.addInitScript(() => {
      const channel = new EventTarget();
      window.bridgeEvents = [];
      channel.postMessage = message => window.bridgeEvents.push(message);
      window.chrome ??= {};
      window.chrome.webview = channel;
      window.addEventListener("securitypolicyviolation", event => window.recordCspViolation(event.violatedDirective));
    });
    await this.page.goto(this.host + "/map-host/map-host.html");
  }

  send = message => this.page.evaluate(
    data => window.chrome.webview.dispatchEvent(new MessageEvent("message", { data })), { v: 1, ...message });

  next = async (type, requestId) => {
    const handle = await this.page.waitForFunction(([type, id]) => window.bridgeEvents.find(event =>
      event.v === 1 && event.type === type && (!id || event.requestId === id)), [type, requestId]);
    return handle.jsonValue();
  };

  rpc = async (type, payload) => {
    const requestId = crypto.randomUUID();
    await this.send({ type, requestId, ...payload });
    const result = await this.next("rpcResponse", requestId);
    expect(result.success).toBe(true);
    return result;
  };

  initialize = (style, camera) => this.send({
    type: "init", virtualResourceOrigin: origin, camera: { center: coordinate, zoom: 1, bearing: 0, pitch: 0, ...camera },
    isInteractive: true, minZoom: 0, maxZoom: 22, styleJson: JSON.stringify(style),
  });

  forgetEvents = () => this.page.evaluate(() => { window.bridgeEvents.length = 0; });

  eventTypes = () => this.page.evaluate(() => window.bridgeEvents.map(event => event.type));
}

export const test = base.extend({
  host: [async ({}, use) => {
    const server = createServer(serveMapHost);
    server.listen(0, "127.0.0.1");
    await once(server, "listening");
    await use("http://127.0.0.1:" + server.address().port);
    await new Promise(resolve => server.close(resolve));
  }, { scope: "worker" }],
  map: async ({ page, host }, use) => {
    const map = new MapPage(page, host);
    await map.open();
    await use(map);
  },
});

export { expect };
