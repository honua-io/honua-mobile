import { defineConfig } from "@playwright/test";

export default defineConfig({
  testDir: ".",
  outputDir: "../../../TestResults/map-host-browser",
  testMatch: ["map-host.spec.mjs", "bundled-consumer.spec.mjs"],
  use: {
    viewport: { width: 640, height: 480 },
    launchOptions: { args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader"] },
  },
});
