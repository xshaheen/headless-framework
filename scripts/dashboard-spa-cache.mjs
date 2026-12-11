#!/usr/bin/env node
/**
 * Content-addressed build cache for embedded dashboard SPAs (eng/DashboardSpa.targets).
 *
 * Hashes every input file in the MSBuild manifest plus eng/DashboardSpa.targets, Node version,
 * platform/arch, build configuration, build script, and VITE_* environment variables so worktrees
 * building identical SPA sources reuse an existing dist bundle instead of running pnpm install + Vite
 * again. Uses only Node 22+ built-in modules so plain `dotnet build` needs no extra toolchain.
 */

import crypto from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";

const CACHE_VERSION = "v1";
const DEFAULT_MAX_ENTRIES = 50;

export function resolveCacheDir(overrideDir) {
  if (overrideDir) {
    return path.resolve(overrideDir);
  }
  const envDir = process.env.DASHBOARD_SPA_CACHE_DIR?.trim();
  if (envDir) {
    return path.resolve(envDir);
  }
  const xdg = process.env.XDG_CACHE_HOME?.trim();
  const base = xdg || path.join(os.homedir(), ".cache");
  return path.join(base, "headless-dashboard-spa");
}

function collectManifestFiles(manifestPath, targetsPath, repoRoot) {
  const rawLines = fs.readFileSync(manifestPath, "utf8").split(/\r?\n/);
  const seen = new Set();
  const files = [];
  for (const candidate of [targetsPath, ...rawLines]) {
    const trimmed = candidate.trim();
    if (!trimmed) continue;
    const abs = path.resolve(trimmed);
    if (seen.has(abs)) continue;
    seen.add(abs);
    if (!fs.existsSync(abs)) continue;
    const stat = fs.statSync(abs);
    if (!stat.isFile()) continue;
    const rel = path.relative(repoRoot, abs).split(path.sep).join("/");
    files.push({ abs, rel });
  }
  files.sort((a, b) => (a.rel < b.rel ? -1 : a.rel > b.rel ? 1 : 0));
  return files;
}

export function computeCacheKey({
  manifestPath,
  targetsPath,
  repoRoot,
  project,
  configuration,
  buildScript,
  stampRel,
  env = process.env,
}) {
  const hash = crypto.createHash("sha256");
  const feed = (label, value) => {
    hash.update(label);
    hash.update("\0");
    hash.update(value);
    hash.update("\0");
  };

  feed("version", CACHE_VERSION);
  feed("project", project);
  feed("configuration", configuration);
  feed("buildScript", buildScript);
  feed("stampRel", stampRel.split(path.sep).join("/"));
  feed("node", process.version);
  feed("platform", `${process.platform}/${process.arch}`);

  const viteKeys = Object.keys(env)
    .filter((k) => k.startsWith("VITE_"))
    .sort();
  for (const key of viteKeys) {
    feed(`env:${key}`, env[key] ?? "");
  }

  for (const file of collectManifestFiles(manifestPath, targetsPath, repoRoot)) {
    hash.update("file\0");
    hash.update(file.rel);
    hash.update("\0");
    hash.update(fs.readFileSync(file.abs));
    hash.update("\0");
  }

  return hash.digest("hex");
}

function removeIfExists(target) {
  fs.rmSync(target, { recursive: true, force: true });
}

function touch(filePath) {
  const now = new Date();
  try {
    fs.utimesSync(filePath, now, now);
  } catch {
    // Ignore timestamp update errors on read-only filesystems.
  }
}

export function restoreFromCache({ cacheDir, project, key, distDir, stampPath, hitFile }) {
  const entryDir = path.join(cacheDir, project, key);
  const completeMarker = path.join(entryDir, ".complete");
  const cachedDist = path.join(entryDir, "dist");
  const stampRel = path.relative(distDir, stampPath);
  const cachedStamp = path.join(cachedDist, stampRel);

  removeIfExists(hitFile);

  if (!fs.existsSync(completeMarker) || !fs.existsSync(cachedStamp)) {
    return false;
  }

  const distParent = path.dirname(distDir);
  fs.mkdirSync(distParent, { recursive: true });
  const stageDir = path.join(distParent, `.dist-restore-${process.pid}-${Date.now()}`);
  try {
    fs.cpSync(cachedDist, stageDir, { recursive: true, force: true });
    removeIfExists(distDir);
    fs.renameSync(stageDir, distDir);
  } catch (error) {
    removeIfExists(stageDir);
    throw error;
  }

  touch(stampPath);
  touch(completeMarker);
  fs.mkdirSync(path.dirname(hitFile), { recursive: true });
  fs.writeFileSync(hitFile, `${key}\n`, "utf8");
  return true;
}

export function pruneProjectCache(projectDir, maxEntries = DEFAULT_MAX_ENTRIES) {
  if (maxEntries <= 0 || !fs.existsSync(projectDir)) return;
  const entries = [];
  for (const dirent of fs.readdirSync(projectDir, { withFileTypes: true })) {
    if (!dirent.isDirectory() || dirent.name.startsWith(".tmp-")) continue;
    const full = path.join(projectDir, dirent.name);
    const marker = path.join(full, ".complete");
    let mtimeMs = 0;
    try {
      mtimeMs = fs.statSync(fs.existsSync(marker) ? marker : full).mtimeMs;
    } catch {
      continue;
    }
    entries.push({ full, mtimeMs });
  }
  entries.sort((a, b) => b.mtimeMs - a.mtimeMs);
  for (const stale of entries.slice(maxEntries)) {
    removeIfExists(stale.full);
  }
}

export function storeToCache({ cacheDir, project, key, distDir, stampPath, maxEntries = DEFAULT_MAX_ENTRIES }) {
  if (!key || !fs.existsSync(stampPath) || !fs.existsSync(distDir)) {
    return false;
  }
  const projectDir = path.join(cacheDir, project);
  fs.mkdirSync(projectDir, { recursive: true });
  const entryDir = path.join(projectDir, key);
  const completeMarker = path.join(entryDir, ".complete");
  if (fs.existsSync(completeMarker)) {
    touch(completeMarker);
    return true;
  }

  const stageDir = path.join(projectDir, `.tmp-${key.slice(0, 12)}-${process.pid}-${Date.now()}`);
  try {
    fs.mkdirSync(stageDir, { recursive: true });
    fs.cpSync(distDir, path.join(stageDir, "dist"), { recursive: true, force: true });
    fs.writeFileSync(path.join(stageDir, ".complete"), `${new Date().toISOString()}\n`, "utf8");
    try {
      fs.renameSync(stageDir, entryDir);
    } catch {
      // Another process populated the exact same content-addressed key concurrently.
      removeIfExists(stageDir);
    }
  } catch (error) {
    removeIfExists(stageDir);
    throw error;
  }

  pruneProjectCache(projectDir, maxEntries);
  return true;
}

function parseArgs(argv) {
  const [command, ...rest] = argv;
  const opts = {};
  for (let i = 0; i < rest.length; i += 1) {
    const arg = rest[i];
    if (!arg.startsWith("--")) {
      throw new Error(`Unexpected argument: ${arg}`);
    }
    const name = arg.slice(2);
    const value = rest[i + 1];
    if (value === undefined) {
      throw new Error(`Missing value for --${name}`);
    }
    opts[name] = value;
    i += 1;
  }
  return { command, opts };
}

function main() {
  const { command, opts } = parseArgs(process.argv.slice(2));
  const cacheDir = resolveCacheDir(opts["cache-dir"]);

  if (command === "restore") {
    const distDir = path.resolve(opts.dist);
    const stampPath = path.resolve(opts.stamp);
    const keyFile = path.resolve(opts["key-file"]);
    const hitFile = path.resolve(opts["hit-file"]);
    const key = computeCacheKey({
      manifestPath: path.resolve(opts.manifest),
      targetsPath: path.resolve(opts.targets),
      repoRoot: path.resolve(opts["repo-root"]),
      project: opts.project,
      configuration: opts.configuration || "Release",
      buildScript: opts["build-script"] || "build",
      stampRel: path.relative(distDir, stampPath),
    });
    fs.mkdirSync(path.dirname(keyFile), { recursive: true });
    fs.writeFileSync(keyFile, `${key}\n`, "utf8");
    const hit = restoreFromCache({
      cacheDir,
      project: opts.project,
      key,
      distDir,
      stampPath,
      hitFile,
    });
    if (hit) {
      console.log(`[${opts.project}] Restored SPA bundle from cache (${key.slice(0, 12)}).`);
    }
    return;
  }

  if (command === "store") {
    const keyFile = path.resolve(opts["key-file"]);
    if (!fs.existsSync(keyFile)) return;
    const key = fs.readFileSync(keyFile, "utf8").trim();
    const maxEntries = opts["max-entries"] ? Number.parseInt(opts["max-entries"], 10) : DEFAULT_MAX_ENTRIES;
    storeToCache({
      cacheDir,
      project: opts.project,
      key,
      distDir: path.resolve(opts.dist),
      stampPath: path.resolve(opts.stamp),
      maxEntries: Number.isFinite(maxEntries) ? maxEntries : DEFAULT_MAX_ENTRIES,
    });
    return;
  }

  throw new Error(`Unknown command: ${command ?? "(none)"}. Expected 'restore' or 'store'.`);
}

if (import.meta.url === `file://${process.argv[1]}`) {
  try {
    main();
  } catch (error) {
    console.error(`[dashboard-spa-cache] ${error instanceof Error ? error.message : String(error)}`);
    process.exit(1);
  }
}
