import { assertEquals } from "@std/assert";
import { join } from "@std/path";
import { checkDocs } from "../checker.ts";
import type { DocsCheckConfig } from "../config.ts";

function makeConfig(root: string, overrides: Partial<DocsCheckConfig> = {}): DocsCheckConfig {
  return {
    root,
    files: [],
    excludeGlobs: [],
    checkLinks: true,
    checkAnchors: true,
    checkMermaid: true,
    checkFrontmatter: true,
    checkFences: true,
    ...overrides,
  };
}

Deno.test("checkDocs passes valid links, anchors, frontmatter, and Mermaid diagrams", async () => {
  const dir = await Deno.makeTempDir({ prefix: "docs-check-ok-" });
  try {
    await Deno.writeTextFile(
      join(dir, "guide.md"),
      [
        "---",
        "name: sample",
        "---",
        "",
        "# Main Guide",
        "",
        "See [Other Section](other.md#sub-section) and [local](#main-guide).",
        "",
        "```mermaid",
        "flowchart LR",
        '    orig["a"] -. "Mono Managed/*.dll" .-> decompiled["b"]',
        "```",
        "",
      ].join("\n"),
    );
    await Deno.writeTextFile(
      join(dir, "other.md"),
      "# Other\n\n## Sub Section\n\nHello.\n",
    );

    const report = await checkDocs(makeConfig(dir));
    assertEquals(report.passed, true);
    assertEquals(report.filesChecked, 2);
    assertEquals(report.mermaidBlocksChecked, 1);
    assertEquals(report.issues, []);
  } finally {
    await Deno.remove(dir, { recursive: true });
  }
});

Deno.test("checkDocs catches Mermaid lexical errors, broken links/anchors, escaping links, and unclosed fences", async () => {
  const dir = await Deno.makeTempDir({ prefix: "docs-check-bad-" });
  try {
    await Deno.writeTextFile(
      join(dir, "bad.md"),
      [
        "# Broken Doc",
        "",
        "[missing](nope.md)",
        "[bad anchor](target.md#does-not-exist)",
        "[escape](../../etc/passwd)",
        "[abs](file:///tmp/x.md)",
        "[empty]()",
        "",
        "```mermaid",
        "flowchart LR",
        "    orig -. Mono Managed/*.dll .-> decompiled",
        "```",
        "",
        "```bash",
        "echo unclosed",
      ].join("\n"),
    );
    await Deno.writeTextFile(join(dir, "target.md"), "# Real Heading\n");

    const report = await checkDocs(makeConfig(dir));
    assertEquals(report.passed, false);
    const rules = report.issues.map((i) => i.rule);
    assertEquals(rules.includes("broken-link"), true);
    assertEquals(rules.includes("broken-anchor"), true);
    assertEquals(rules.includes("escaping-link"), true);
    assertEquals(rules.includes("file-url"), true);
    assertEquals(rules.includes("empty-link"), true);
    assertEquals(rules.includes("mermaid"), true);
    assertEquals(rules.includes("unclosed-fence"), true);
  } finally {
    await Deno.remove(dir, { recursive: true });
  }
});

Deno.test("checkDocs catches invalid YAML frontmatter", async () => {
  const dir = await Deno.makeTempDir({ prefix: "docs-check-fm-" });
  try {
    await Deno.writeTextFile(
      join(dir, "bad-fm.md"),
      "---\nkey: [unterminated\n---\n\n# Title\n",
    );

    const report = await checkDocs(makeConfig(dir));
    assertEquals(report.passed, false);
    assertEquals(report.issues.length, 1);
    assertEquals(report.issues[0].rule, "frontmatter");
  } finally {
    await Deno.remove(dir, { recursive: true });
  }
});
