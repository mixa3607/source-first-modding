import { assertEquals, assertRejects, assertThrows } from "@std/assert";
import { join } from "@std/path";
import { fetchPlugins, manifestSchema, sha256Hex } from "./fetch.ts";

async function runCmd(command: string, args: string[], cwd?: string): Promise<string> {
  const out = await new Deno.Command(command, {
    args,
    cwd,
    stdin: "null",
    stdout: "piped",
    stderr: "piped",
  }).output();
  if (!out.success) {
    throw new Error(`${command} failed: ${new TextDecoder().decode(out.stderr)}`);
  }
  return new TextDecoder().decode(out.stdout).trim();
}

async function createZip(zipPath: string, entries: Record<string, string>): Promise<Uint8Array> {
  const py = `
import json, sys, zipfile
with zipfile.ZipFile(sys.argv[1], "w", zipfile.ZIP_DEFLATED) as zf:
    for name, content in json.loads(sys.argv[2]).items():
        zf.writestr(name, content)
`;
  await runCmd("python3", ["-c", py, zipPath, JSON.stringify(entries)]);
  return await Deno.readFile(zipPath);
}

Deno.test("manifestSchema enforces pinned commits, SHA-256, and safe relative paths", () => {
  // Reject floating git branch/tag instead of 40-char commit SHA
  assertThrows(() =>
    manifestSchema.parse({
      plugins: [
        {
          name: "bad-git",
          version: "1.0.0",
          git: {
            url: "https://example.com/repo.git",
            commit: "main",
            paths: [{ from: "src", to: "src" }],
          },
        },
      ],
    })
  );

  // Reject path traversal in archive extract mappings
  assertThrows(() =>
    manifestSchema.parse({
      plugins: [
        {
          name: "bad-archive",
          version: "1.0.0",
          archives: [
            {
              url: "https://example.com/pkg.nupkg",
              sha256: "a".repeat(64),
              extract: [{ from: "lib/net45/Pkg.dll", to: "../escape.dll" }],
            },
          ],
        },
      ],
    })
  );
});

Deno.test("fetchPlugins extracts verified .nupkg archives and pinned git repos idempotently and rejects zip traversal", async () => {
  const temp = await Deno.makeTempDir({ prefix: "sfm-unity-plugins-test-" });
  try {
    // 1. Build a valid .nupkg archive and a malicious path-traversal .zip
    const goodZipBytes = await createZip(join(temp, "good.nupkg"), {
      "lib/net45/DemoLib.dll": "FAKE-DLL-BYTES",
      "content/Scripts/Helper.cs": "public class Helper {}",
      "content/Scripts/Sub/Util.cs": "public class Util {}",
    });
    const goodZipHash = await sha256Hex(goodZipBytes);

    const evilZipBytes = await createZip(join(temp, "evil.zip"), {
      "../escape.txt": "pwned",
    });
    const evilZipHash = await sha256Hex(evilZipBytes);

    // 2. Build a local Git repository with a pinned commit
    const gitOrigin = join(temp, "origin-repo");
    await Deno.mkdir(join(gitOrigin, "Assets", "ColorPicker"), { recursive: true });
    await Deno.writeTextFile(join(gitOrigin, "Assets", "ColorPicker", "Picker.cs"), "public class Picker {}");
    await runCmd("git", ["init", "-q"], gitOrigin);
    await runCmd("git", ["config", "user.email", "test@example.com"], gitOrigin);
    await runCmd("git", ["config", "user.name", "Test"], gitOrigin);
    await runCmd("git", ["add", "."], gitOrigin);
    await runCmd("git", ["commit", "-q", "-m", "init"], gitOrigin);
    const commitSha = await runCmd("git", ["rev-parse", "HEAD"], gitOrigin);

    // 3. Serve the archives over localhost HTTP
    const controller = new AbortController();
    let requestCount = 0;
    const server = Deno.serve({ hostname: "127.0.0.1", port: 0, signal: controller.signal, onListen() {} }, (req) => {
      const path = new URL(req.url).pathname;
      if (path === "/good.nupkg") {
        requestCount++;
        return new Response(new Uint8Array(goodZipBytes));
      }
      if (path === "/evil.zip") {
        return new Response(new Uint8Array(evilZipBytes));
      }
      return new Response("Not found", { status: 404 });
    });

    try {
      const port = (server.addr as Deno.NetAddr).port;
      const baseDir = join(temp, "vendor");
      await Deno.mkdir(baseDir, { recursive: true });
      const manifestPath = join(baseDir, "plugins.yaml");

      await Deno.writeTextFile(
        manifestPath,
        `plugins:
  - name: demo-nupkg
    version: "1.0.0"
    archives:
      - url: http://127.0.0.1:${port}/good.nupkg
        sha256: "${goodZipHash}"
        extract:
          - from: lib/net45/DemoLib.dll
            to: DemoLib.dll
          - from: content/Scripts
            to: Scripts
  - name: demo-git
    version: "1.0.0"
    git:
      url: "file://${gitOrigin}"
      commit: "${commitSha}"
      paths:
        - from: Assets/ColorPicker
          to: ColorPicker
        - from: Assets/ColorPicker/Picker.cs
          to: ""
`,
      );

      const logs: string[] = [];
      await fetchPlugins({ baseDir, log: (m) => logs.push(m) });

      assertEquals(await Deno.readTextFile(join(baseDir, "install", "demo-nupkg", "DemoLib.dll")), "FAKE-DLL-BYTES");
      assertEquals(
        await Deno.readTextFile(join(baseDir, "install", "demo-nupkg", "Scripts", "Sub", "Util.cs")),
        "public class Util {}",
      );
      assertEquals(
        await Deno.readTextFile(join(baseDir, "install", "demo-git", "ColorPicker", "Picker.cs")),
        "public class Picker {}",
      );
      assertEquals(
        await Deno.readTextFile(join(baseDir, "install", "demo-git", "Picker.cs")),
        "public class Picker {}",
      );
      assertEquals(requestCount, 1);

      // Second run must be idempotent (no re-download)
      await fetchPlugins({ baseDir, log: (m) => logs.push(m) });
      assertEquals(requestCount, 1);

      // Malicious archive with '../' member must fail and leave no installed directory
      const evilManifest = join(baseDir, "evil.yaml");
      await Deno.writeTextFile(
        evilManifest,
        `plugins:
  - name: evil-zip
    version: "1.0.0"
    archives:
      - url: http://127.0.0.1:${port}/evil.zip
        sha256: "${evilZipHash}"
        extract:
          - from: escape.txt
            to: escape.txt
`,
      );
      await assertRejects(() => fetchPlugins({ baseDir, manifestPath: evilManifest, log: () => {} }));
      assertEquals(await Deno.stat(join(baseDir, "install", "evil-zip")).then(() => true, () => false), false);
    } finally {
      controller.abort();
      await server.finished;
    }
  } finally {
    await Deno.remove(temp, { recursive: true }).catch(() => {});
  }
});
