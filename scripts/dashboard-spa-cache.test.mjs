import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import {
  computeCacheKey,
  pruneProjectCache,
  restoreFromCache,
  storeToCache,
} from "./dashboard-spa-cache.mjs";

function makeTempFixture() {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "spa-cache-test-"));
  const repo = path.join(root, "repo");
  const cacheDir = path.join(root, "cache");
  const targets = path.join(repo, "eng", "DashboardSpa.targets");
  const spaSrc = path.join(repo, "src", "Demo.Dashboard", "wwwroot", "src", "main.ts");
  const sdkSrc = path.join(repo, "src", "Headless.Dashboard", "wwwroot", "packages", "sdk", "index.ts");
  const manifest = path.join(repo, "obj", "dashboard-spa-inputs.txt");

  fs.mkdirSync(path.dirname(targets), { recursive: true });
  fs.mkdirSync(path.dirname(spaSrc), { recursive: true });
  fs.mkdirSync(path.dirname(sdkSrc), { recursive: true });
  fs.mkdirSync(path.dirname(manifest), { recursive: true });

  fs.writeFileSync(targets, "<Project />\n");
  fs.writeFileSync(spaSrc, "export const x = 1;\n");
  fs.writeFileSync(sdkSrc, "export const sdk = 1;\n");
  fs.writeFileSync(manifest, `${spaSrc}\n${sdkSrc}\n`);

  return { root, repo, cacheDir, targets, spaSrc, sdkSrc, manifest };
}

test("cache key changes on source, shared package, configuration, or VITE_ env edits", (t) => {
  const fx = makeTempFixture();
  t.after(() => fs.rmSync(fx.root, { recursive: true, force: true }));

  const base = {
    manifestPath: fx.manifest,
    targetsPath: fx.targets,
    repoRoot: fx.repo,
    project: "Demo.Dashboard",
    configuration: "Release",
    buildScript: "build",
    stampRel: ".build-complete",
    env: {},
  };

  const k1 = computeCacheKey(base);
  const k2 = computeCacheKey({ ...base, configuration: "Debug" });
  const k3 = computeCacheKey({ ...base, env: { VITE_BASE: "/dash" } });
  assert.notEqual(k1, k2);
  assert.notEqual(k1, k3);

  fs.writeFileSync(fx.sdkSrc, "export const sdk = 2;\n");
  const k4 = computeCacheKey(base);
  assert.notEqual(k1, k4);
});

test("store and restore round-trip dist and stamp, and prune keeps newest entries", (t) => {
  const fx = makeTempFixture();
  t.after(() => fs.rmSync(fx.root, { recursive: true, force: true }));

  const dist1 = path.join(fx.root, "wt1", "dist");
  const stamp1 = path.join(dist1, ".build-complete");
  fs.mkdirSync(path.join(dist1, "assets"), { recursive: true });
  fs.writeFileSync(path.join(dist1, "assets", "app.js"), "console.log('ok');\n");
  fs.writeFileSync(stamp1, "done\n");

  const key = "a".repeat(64);
  assert.equal(
    storeToCache({ cacheDir: fx.cacheDir, project: "Demo.Dashboard", key, distDir: dist1, stampPath: stamp1 }),
    true,
  );

  const dist2 = path.join(fx.root, "wt2", "dist");
  const stamp2 = path.join(dist2, ".build-complete");
  const hitFile = path.join(fx.root, "wt2", "obj", "hit.txt");
  assert.equal(
    restoreFromCache({
      cacheDir: fx.cacheDir,
      project: "Demo.Dashboard",
      key,
      distDir: dist2,
      stampPath: stamp2,
      hitFile,
    }),
    true,
  );
  assert.equal(fs.readFileSync(path.join(dist2, "assets", "app.js"), "utf8"), "console.log('ok');\n");
  assert.equal(fs.existsSync(stamp2), true);
  assert.equal(fs.readFileSync(hitFile, "utf8").trim(), key);

  // Cache miss clears stale hit file.
  assert.equal(
    restoreFromCache({
      cacheDir: fx.cacheDir,
      project: "Demo.Dashboard",
      key: "b".repeat(64),
      distDir: dist2,
      stampPath: stamp2,
      hitFile,
    }),
    false,
  );
  assert.equal(fs.existsSync(hitFile), false);

  // LRU pruning keeps at most maxEntries.
  const projectDir = path.join(fx.cacheDir, "Demo.Dashboard");
  for (let i = 0; i < 4; i += 1) {
    const dir = path.join(projectDir, `entry-${i}`);
    fs.mkdirSync(dir, { recursive: true });
    const marker = path.join(dir, ".complete");
    fs.writeFileSync(marker, `${i}\n`);
    const ts = new Date(Date.now() - (10 - i) * 1000);
    fs.utimesSync(marker, ts, ts);
  }
  pruneProjectCache(projectDir, 2);
  const remaining = fs.readdirSync(projectDir).filter((name) => !name.startsWith(".tmp-"));
  assert.equal(remaining.length, 2);
});
