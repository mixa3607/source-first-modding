import { extractYaml, test as hasFrontMatter } from "@std/front-matter";
import { walk } from "@std/fs/walk";
import { dirname, globToRegExp, isAbsolute, relative, resolve } from "@std/path";
import GithubSlugger from "github-slugger";
import remarkGfm from "remark-gfm";
import remarkParse from "remark-parse";
import { unified } from "unified";
import { isWithin } from "../lib/paths.ts";
import type { DocsCheckConfig } from "./config.ts";
import { validateMermaidDiagram } from "./mermaid.ts";

export type CheckRule =
  | "frontmatter"
  | "unclosed-fence"
  | "mermaid"
  | "empty-link"
  | "file-url"
  | "escaping-link"
  | "broken-link"
  | "broken-anchor"
  | "broken-reference";

export interface DocsIssue {
  file: string;
  line: number;
  rule: CheckRule;
  message: string;
}

export interface DocsCheckReport {
  passed: boolean;
  root: string;
  filesChecked: number;
  mermaidBlocksChecked: number;
  linksChecked: number;
  issues: DocsIssue[];
}

interface MdastPoint {
  line: number;
  column: number;
  offset?: number;
}

interface MdastNode {
  type: string;
  value?: string;
  lang?: string | null;
  url?: string;
  identifier?: string;
  alt?: string | null;
  position?: {
    start: MdastPoint;
    end: MdastPoint;
  };
  children?: MdastNode[];
}

interface ParsedMarkdown {
  absPath: string;
  relPath: string;
  rawText: string;
  bodyText: string;
  bodyLineOffset: number;
  tree: MdastNode;
  anchors: Set<string>;
}

const parser = unified().use(remarkParse).use(remarkGfm);

function toPosix(path: string): string {
  return path.replaceAll("\\", "/");
}

function walkAst(node: MdastNode, visit: (node: MdastNode) => void): void {
  visit(node);
  if (!node.children) return;
  for (const child of node.children) {
    walkAst(child, visit);
  }
}

function extractPlainText(node: MdastNode): string {
  if (typeof node.value === "string") {
    return node.value;
  }
  if (node.type === "image") {
    return node.alt ?? "";
  }
  if (!node.children) return "";
  return node.children.map(extractPlainText).join("");
}

function collectAnchors(tree: MdastNode): Set<string> {
  const slugger = new GithubSlugger();
  const anchors = new Set<string>();
  walkAst(tree, (node) => {
    if (node.type === "heading") {
      const text = extractPlainText(node).trim();
      if (text) anchors.add(slugger.slug(text));
    }
  });
  return anchors;
}

function splitUrlFragment(rawUrl: string): { pathPart: string; fragment: string | null } {
  const hashIndex = rawUrl.indexOf("#");
  if (hashIndex === -1) {
    return { pathPart: rawUrl, fragment: null };
  }
  return {
    pathPart: rawUrl.slice(0, hashIndex),
    fragment: rawUrl.slice(hashIndex + 1),
  };
}

function decodeUriSafe(value: string): string {
  try {
    return decodeURIComponent(value);
  } catch {
    return value;
  }
}

function getUriScheme(url: string): string | null {
  const match = /^([A-Za-z][A-Za-z0-9+.-]*):/.exec(url);
  return match ? match[1].toLowerCase() : null;
}

function isUnclosedFencedBlock(rawSlice: string): boolean {
  const lines = rawSlice.split(/\r?\n/);
  if (lines.length === 0) return false;
  const openMatch = /^\s*(`{3,}|~{3,})/.exec(lines[0]);
  if (!openMatch) return false;
  if (lines.length === 1) return true;
  const fenceChar = openMatch[1][0];
  const fenceLen = openMatch[1].length;
  const lastLine = lines[lines.length - 1];
  const closeRegex = new RegExp(`^\\s*${fenceChar}{${fenceLen},}\\s*$`);
  return !closeRegex.test(lastLine);
}

async function discoverMarkdownFiles(config: DocsCheckConfig): Promise<string[]> {
  const root = await Deno.realPath(config.root);
  const excludeMatchers = config.excludeGlobs.map((pattern) =>
    globToRegExp(pattern, { extended: true, globstar: true })
  );
  const isExcluded = (relPosix: string): boolean => excludeMatchers.some((rx) => rx.test(relPosix));

  if (config.files.length > 0) {
    const resolved: string[] = [];
    for (const file of config.files) {
      const abs = isAbsolute(file) ? resolve(file) : resolve(root, file);
      resolved.push(abs);
    }
    return resolved.sort();
  }

  // Prefer git file listing inside a repository so .gitignore and submodules are respected cleanly.
  const gitCheck = new Deno.Command("git", {
    args: ["-C", root, "rev-parse", "--is-inside-work-tree"],
    stdin: "null",
    stdout: "piped",
    stderr: "null",
  });
  const gitCheckOut = await gitCheck.output().catch(() => null);
  if (gitCheckOut?.success) {
    const ls = new Deno.Command("git", {
      args: ["-C", root, "ls-files", "--cached", "--others", "--exclude-standard", "--", "*.md"],
      stdin: "null",
      stdout: "piped",
      stderr: "piped",
    });
    const lsOut = await ls.output();
    if (lsOut.success) {
      const relPaths = new TextDecoder().decode(lsOut.stdout)
        .split(/\r?\n/)
        .map((line) => line.trim())
        .filter((line) => line.length > 0 && !isExcluded(toPosix(line)));
      const unique = [...new Set(relPaths)].sort();
      const existing: string[] = [];
      for (const relPath of unique) {
        const abs = resolve(root, relPath);
        try {
          const stat = await Deno.stat(abs);
          if (stat.isFile) existing.push(abs);
        } catch {
          // Tracked file deleted locally; skip.
        }
      }
      return existing;
    }
  }

  const found: string[] = [];
  for await (const entry of walk(root, { includeDirs: false, exts: [".md"] })) {
    const relPosix = toPosix(relative(root, entry.path));
    if (relPosix.startsWith(".git/") || isExcluded(relPosix)) continue;
    found.push(entry.path);
  }
  return found.sort();
}

async function parseMarkdownFile(
  root: string,
  absPath: string,
  checkFrontmatter: boolean,
  issues: DocsIssue[],
): Promise<ParsedMarkdown> {
  const relPath = toPosix(relative(root, absPath));
  const rawText = await Deno.readTextFile(absPath);

  let bodyText = rawText;
  let bodyLineOffset = 0;

  if (hasFrontMatter(rawText, ["yaml"])) {
    try {
      const extracted = extractYaml(rawText);
      const prefixLength = rawText.length - extracted.body.length;
      bodyLineOffset = rawText.slice(0, prefixLength).split(/\r?\n/).length - 1;
      bodyText = extracted.body;
    } catch (error) {
      if (checkFrontmatter) {
        issues.push({
          file: relPath,
          line: 1,
          rule: "frontmatter",
          message: `Invalid YAML frontmatter: ${error instanceof Error ? error.message : String(error)}`,
        });
      }
    }
  }

  const tree = parser.parse(bodyText) as unknown as MdastNode;
  const anchors = collectAnchors(tree);

  return {
    absPath,
    relPath,
    rawText,
    bodyText,
    bodyLineOffset,
    tree,
    anchors,
  };
}

export async function checkDocs(config: DocsCheckConfig): Promise<DocsCheckReport> {
  const root = await Deno.realPath(config.root);
  const files = await discoverMarkdownFiles(config);
  const issues: DocsIssue[] = [];

  const parsedFiles = new Map<string, ParsedMarkdown>();
  for (const absPath of files) {
    const parsed = await parseMarkdownFile(root, absPath, config.checkFrontmatter, issues);
    parsedFiles.set(absPath, parsed);
  }

  const anchorCache = new Map<string, Set<string>>();
  for (const [absPath, parsed] of parsedFiles) {
    anchorCache.set(absPath, parsed.anchors);
  }

  async function getAnchorsForFile(absPath: string): Promise<Set<string>> {
    const cached = anchorCache.get(absPath);
    if (cached) return cached;
    const extraIssues: DocsIssue[] = [];
    const parsed = await parseMarkdownFile(root, absPath, false, extraIssues);
    anchorCache.set(absPath, parsed.anchors);
    return parsed.anchors;
  }

  let mermaidBlocksChecked = 0;
  let linksChecked = 0;

  for (const parsed of parsedFiles.values()) {
    const lineOf = (node: MdastNode): number => (node.position?.start.line ?? 1) + parsed.bodyLineOffset;

    const definitions = new Set<string>();
    const references: { identifier: string; line: number }[] = [];
    const linkTargets: { url: string; line: number }[] = [];
    const mermaidBlocks: { value: string; line: number }[] = [];

    walkAst(parsed.tree, (node) => {
      if (node.type === "code") {
        if (config.checkFences && node.position?.start.offset !== undefined && node.position.end.offset !== undefined) {
          const slice = parsed.bodyText.slice(node.position.start.offset, node.position.end.offset);
          if (isUnclosedFencedBlock(slice)) {
            issues.push({
              file: parsed.relPath,
              line: lineOf(node),
              rule: "unclosed-fence",
              message: "Unclosed fenced code block reaches end of file",
            });
          }
        }
        if (config.checkMermaid && node.lang?.toLowerCase() === "mermaid") {
          mermaidBlocks.push({ value: node.value ?? "", line: lineOf(node) });
        }
        return;
      }

      if (node.type === "definition" && node.identifier) {
        definitions.add(node.identifier.toLowerCase());
        if (typeof node.url === "string") {
          linkTargets.push({ url: node.url, line: lineOf(node) });
        }
        return;
      }

      if ((node.type === "linkReference" || node.type === "imageReference") && node.identifier) {
        references.push({ identifier: node.identifier.toLowerCase(), line: lineOf(node) });
        return;
      }

      if (node.type === "link" || node.type === "image") {
        linkTargets.push({ url: node.url ?? "", line: lineOf(node) });
      }
    });

    if (config.checkLinks) {
      for (const ref of references) {
        if (!definitions.has(ref.identifier)) {
          issues.push({
            file: parsed.relPath,
            line: ref.line,
            rule: "broken-reference",
            message: `Undefined reference link identifier '[${ref.identifier}]'`,
          });
        }
      }

      for (const target of linkTargets) {
        const url = target.url.trim();
        if (!url) {
          issues.push({
            file: parsed.relPath,
            line: target.line,
            rule: "empty-link",
            message: "Empty link or image destination",
          });
          continue;
        }

        const scheme = getUriScheme(url);
        if (scheme === "file") {
          linksChecked++;
          issues.push({
            file: parsed.relPath,
            line: target.line,
            rule: "file-url",
            message: `Use a relative repository path instead of '${url}'`,
          });
          continue;
        }
        if (scheme !== null) {
          continue;
        }

        linksChecked++;
        const { pathPart, fragment } = splitUrlFragment(url);
        const decodedPath = decodeUriSafe(pathPart.split("?")[0]);
        const targetAbs = decodedPath ? resolve(dirname(parsed.absPath), decodedPath) : parsed.absPath;

        if (!isWithin(root, targetAbs)) {
          issues.push({
            file: parsed.relPath,
            line: target.line,
            rule: "escaping-link",
            message: `Relative link '${url}' escapes repository root`,
          });
          continue;
        }

        let targetStat: Deno.FileInfo | null = null;
        try {
          targetStat = await Deno.stat(targetAbs);
        } catch {
          targetStat = null;
        }

        if (!targetStat) {
          issues.push({
            file: parsed.relPath,
            line: target.line,
            rule: "broken-link",
            message: `Broken relative link '${url}' (resolved to '${toPosix(relative(root, targetAbs))}')`,
          });
          continue;
        }

        if (
          config.checkAnchors && fragment !== null && fragment.length > 0 && targetStat.isFile &&
          targetAbs.endsWith(".md")
        ) {
          const decodedFragment = decodeUriSafe(fragment).toLowerCase();
          const targetAnchors = await getAnchorsForFile(targetAbs);
          if (!targetAnchors.has(decodedFragment)) {
            issues.push({
              file: parsed.relPath,
              line: target.line,
              rule: "broken-anchor",
              message: `Heading anchor '#${fragment}' not found in '${toPosix(relative(root, targetAbs))}'`,
            });
          }
        }
      }
    }

    if (config.checkMermaid) {
      for (const block of mermaidBlocks) {
        mermaidBlocksChecked++;
        const error = await validateMermaidDiagram(block.value);
        if (error !== null) {
          issues.push({
            file: parsed.relPath,
            line: block.line,
            rule: "mermaid",
            message: `Invalid Mermaid diagram: ${error}`,
          });
        }
      }
    }
  }

  issues.sort((a, b) => a.file.localeCompare(b.file) || a.line - b.line || a.rule.localeCompare(b.rule));

  return {
    passed: issues.length === 0,
    root,
    filesChecked: files.length,
    mermaidBlocksChecked,
    linksChecked,
    issues,
  };
}
