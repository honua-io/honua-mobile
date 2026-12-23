import { defineConfig } from "@playwright/test";

export default defineConfig({
  testDir: ".",
  outputDir: "../../../TestResults/map-host-browser",
  testMatch: ["*.spec.mjs"],
  use: {
    viewport: { width: 640, height: 480 },
    hasTouch: true,
    launchOptions: { args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader"] },
  },
});
