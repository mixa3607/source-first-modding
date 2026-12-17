import { join } from "@std/path";

const workspaceDir = import.meta.dirname;
if (!workspaceDir) {
  throw new Error("audit.ts must be executed from a local file path");
}

const auditDir = join(workspaceDir, ".audit");
const denoTypesPath = join(auditDir, "deno-types.d.ts");
const versionBanner = `// deno-version: ${Deno.version.deno}\n`;
const tsgolintBin = join(
  workspaceDir,
  "node_modules",
  ".bin",
  Deno.build.os === "windows" ? "tsgolint.cmd" : "tsgolint",
);

async function fileExists(path: string): Promise<boolean> {
  try {
    await Deno.stat(path);
    return true;
  } catch (error) {
    if (error instanceof Deno.errors.NotFound) return false;
    throw error;
  }
}

async function runChecked(args: string[]): Promise<number> {
  const command = new Deno.Command(Deno.execPath(), {
    args,
    cwd: workspaceDir,
    stdin: "null",
    stdout: "inherit",
    stderr: "inherit",
  });
  const { code } = await command.output();
  return code;
}

async function ensureNodeModules(): Promise<void> {
  if (await fileExists(tsgolintBin)) return;
  const code = await runChecked(["install", "--frozen"]);
  if (code !== 0) {
    throw new Error(`deno install --frozen failed with exit code ${code}`);
  }
}

async function ensureDenoTypes(): Promise<void> {
  if (await fileExists(denoTypesPath)) {
    const existing = await Deno.readTextFile(denoTypesPath);
    if (existing.startsWith(versionBanner)) return;
  }
  const result = await new Deno.Command(Deno.execPath(), {
    args: ["types"],
    cwd: workspaceDir,
    stdin: "null",
    stdout: "piped",
    stderr: "inherit",
  }).output();
  if (result.code !== 0) {
    throw new Error(`deno types failed with exit code ${result.code}`);
  }
  await Deno.mkdir(auditDir, { recursive: true });
  await Deno.writeTextFile(denoTypesPath, versionBanner + new TextDecoder().decode(result.stdout));
}

await ensureNodeModules();
await ensureDenoTypes();

console.error("=== oxlint (type-aware) ===");
const oxlintCode = await runChecked(["run", "-A", "oxlint", "--deny-warnings", "."]);

console.error("\n=== knip (production dead code) ===");
const knipCode = await runChecked(["run", "-A", "knip", "--production"]);

if (oxlintCode !== 0 || knipCode !== 0) {
  Deno.exit(1);
}
