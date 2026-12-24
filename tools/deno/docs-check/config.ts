import { z } from "zod";
import { loadRepoToolConfigWithRoot, type Override } from "../lib/config.ts";

const directory = import.meta.dirname!;

const sectionSchema = z.strictObject({
  root: z.string().trim().min(1).nullable(),
  files: z.array(z.string().trim().min(1)),
  excludeGlobs: z.array(z.string().trim().min(1)),
  checkLinks: z.boolean(),
  checkAnchors: z.boolean(),
  checkMermaid: z.boolean(),
  checkFrontmatter: z.boolean(),
  checkFences: z.boolean(),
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
