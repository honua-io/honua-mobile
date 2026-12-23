import { defineConfig } from "@playwright/test";

const chromium = {
  browserName: "chromium",
  launchOptions: { args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader"] },
};
const webkit = { browserName: "webkit" };
const packageCheck = Boolean(process.env.HONUA_MAP_BROWSER_ASSET_DIR);
const browsers = packageCheck ? [chromium] : [chromium, webkit];
const scales = packageCheck ? [1] : [1, 2, 3];

export default defineConfig({
  testDir: ".",
  outputDir: "../../../TestResults/map-host-browser",
  testMatch: ["*.spec.mjs"],
  timeout: 60_000,
  expect: { timeout: 15_000 },
  use: { viewport: { width: 640, height: 480 }, hasTouch: true },
  projects: browsers.flatMap(browser => scales.map(deviceScaleFactor => ({
    name: `${browser.browserName} at scale ${deviceScaleFactor}`,
    use: { ...browser, deviceScaleFactor },
  }))),
});
