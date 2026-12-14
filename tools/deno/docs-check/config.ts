import { z } from "zod";
import { loadRepoToolConfigWithRoot, type Override } from "../lib/config.ts";

const directory = import.meta.dirname!;

const sectionSchema = z.strictObject({
  root: z.string().trim().min(1).nullable().default(null),
  files: z.array(z.string().trim().min(1)).default([]),
  excludeGlobs: z.array(z.string().trim().min(1)).default([]),
  checkLinks: z.boolean().default(true),
  checkAnchors: z.boolean().default(true),
  checkMermaid: z.boolean().default(true),
  checkFrontmatter: z.boolean().default(true),
  checkFences: z.boolean().default(true),
});

const schema = z.object({
  docsCheck: sectionSchema,
});

export interface DocsCheckConfig {
  root: string;
  files: string[];
  excludeGlobs: string[];
  checkLinks: boolean;
  checkAnchors: boolean;
  checkMermaid: boolean;
  checkFrontmatter: boolean;
  checkFences: boolean;
}

export async function loadConfig(
  profiles: string[] = [],
  overrides: Override[] = [],
): Promise<DocsCheckConfig> {
  const { repoRoot, config: loaded } = await loadRepoToolConfigWithRoot({
    tool: "docs-check",
    startDirectory: directory,
    profiles,
    overrides,
    schema,
    pathAnchors: (root) => ({
      "docsCheck.root": root,
    }),
  });

  const section = loaded.docsCheck;
  return {
    root: section.root ?? repoRoot,
    files: section.files,
    excludeGlobs: section.excludeGlobs,
    checkLinks: section.checkLinks,
    checkAnchors: section.checkAnchors,
    checkMermaid: section.checkMermaid,
    checkFrontmatter: section.checkFrontmatter,
    checkFences: section.checkFences,
  };
}
