import { ensureDir } from "@std/fs/ensure-dir";
import { dirname, join, resolve } from "@std/path";
import { parse as parseYaml } from "@std/yaml";
import { z } from "zod";

const relativeFile = z
  .string()
  .trim()
  .min(1)
  .refine(
    (value) =>
      !value.startsWith("/") &&
      !value.includes("\\") &&
      !value.split("/").some((part) => part === "" || part === "." || part === ".."),
    "Expected a normalized relative file path",
  );

const manifestSchema = z.strictObject({
  plugins: z.array(
    z.strictObject({
      name: z.string().trim().regex(/^[a-z0-9][a-z0-9._-]*$/),
      version: z.string().trim().min(1),
      source: z.string().trim().min(1).optional(),
      files: z.array(
        z.strictObject({
          url: z.url({ protocol: /^https?$/ }),
          sha256: z.string().trim().regex(/^[0-9a-f]{64}$/),
          dest: relativeFile,
        }),
      ).min(1),
    }),
  ).default([]),
});

async function sha256Hex(bytes: Uint8Array<ArrayBuffer>): Promise<string> {
  const digest = await crypto.subtle.digest("SHA-256", bytes);
  return Array.from(new Uint8Array(digest), (b) => b.toString(16).padStart(2, "0")).join("");
}

async function fetchWithRetry(url: string, attempts = 3): Promise<Uint8Array<ArrayBuffer>> {
  let lastError: unknown;
  for (let i = 1; i <= attempts; i++) {
    try {
      const response = await fetch(url);
      if (!response.ok) {
        throw new Error(`HTTP ${response.status} ${response.statusText} for ${url}`);
      }
      return new Uint8Array(await response.arrayBuffer());
    } catch (error) {
      lastError = error;
      if (i < attempts) await new Promise((r) => setTimeout(r, 1000 * i));
    }
  }
  throw lastError;
}

const here = import.meta.dirname!;
const manifestPath = join(here, "plugins.yaml");
const installRoot = join(here, "install");

const raw = parseYaml(await Deno.readTextFile(manifestPath));
const manifest = manifestSchema.parse(raw ?? { plugins: [] });

if (manifest.plugins.length === 0) {
  console.log("No external Unity plugins configured in plugins.yaml.");
  Deno.exit(0);
}

for (const plugin of manifest.plugins) {
  const pluginDir = join(installRoot, plugin.name);
  let allPresent = true;
  for (const file of plugin.files) {
    const target = join(pluginDir, file.dest);
    try {
      const existing = await Deno.readFile(target);
      const actual = await sha256Hex(existing);
      if (actual !== file.sha256) {
        allPresent = false;
        break;
      }
    } catch {
      allPresent = false;
      break;
    }
  }

  if (allPresent) {
    console.log(`${plugin.name} ${plugin.version}: already installed and verified in ${pluginDir}`);
    continue;
  }

  const workDir = await Deno.makeTempDir({ dir: here, prefix: `.fetch.${plugin.name}.` });
  try {
    for (const file of plugin.files) {
      console.log(`Downloading ${plugin.name} ${plugin.version} (${file.dest})...`);
      const bytes = await fetchWithRetry(file.url);
      const actual = await sha256Hex(bytes);
      if (actual !== file.sha256) {
        throw new Error(
          `SHA-256 mismatch for ${plugin.name}/${file.dest}: expected ${file.sha256}, got ${actual}`,
        );
      }
      const staged = resolve(workDir, file.dest);
      await ensureDir(dirname(staged));
      await Deno.writeFile(staged, bytes);
    }

    await ensureDir(installRoot);
    await Deno.remove(pluginDir, { recursive: true }).catch((error) => {
      if (!(error instanceof Deno.errors.NotFound)) throw error;
    });
    await Deno.rename(workDir, pluginDir);
    console.log(`Installed ${plugin.name} ${plugin.version} in ${pluginDir}`);
  } catch (error) {
    await Deno.remove(workDir, { recursive: true }).catch(() => {});
    throw error;
  }
}
