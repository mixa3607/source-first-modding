import { z } from "zod";
import { stripGenericArguments } from "./reconstruct/types.ts";

const typePrefixSegmentPattern = /^[A-Za-z_][A-Za-z0-9_]*$/;

export function normalizePathPrefix(raw: string): string {
  let normalized = raw.trim().replaceAll("\\", "/");
  while (normalized.startsWith("./")) normalized = normalized.slice(2);
  normalized = normalized.replace(/^\/+/, "").replace(/\/+$/, "");
  return normalized;
}

export const pathPrefixSchema = z
  .string()
  .transform(normalizePathPrefix)
  .refine(
    (value) =>
      value.length > 0 &&
      !/^[A-Za-z]:/.test(value) &&
      !value.split("/").some((part) => part === "" || part === "." || part === ".."),
    "Expected a non-empty normalized relative path prefix without '..' (e.g. GameCore or Scripts/Game/)",
  );

export function matchesPathPrefix(relativePath: string, prefix: string): boolean {
  const normalizedPath = normalizePathPrefix(relativePath);
  const normalizedPrefix = normalizePathPrefix(prefix);
  if (normalizedPrefix.length === 0) return false;
  return normalizedPath === normalizedPrefix || normalizedPath.startsWith(`${normalizedPrefix}/`);
}

export function normalizeTypePrefix(raw: string): string {
  return raw.trim().replace(/\.+$/, "");
}

export const typePrefixSchema = z
  .string()
  .transform(normalizeTypePrefix)
  .refine(
    (value) => value.length > 0 && value.split(".").every((segment) => typePrefixSegmentPattern.test(segment)),
    "Expected a non-empty dot-separated namespace or type prefix (e.g. GameCore or GameCore.Audio.)",
  );

export function matchesTypePrefix(fullType: string, prefix: string): boolean {
  const normalizedPrefix = normalizeTypePrefix(prefix);
  if (normalizedPrefix.length === 0) return false;
  const candidate = stripGenericArguments(fullType);
  return candidate === normalizedPrefix || candidate.startsWith(`${normalizedPrefix}.`);
}

export function filterByPrefixes<T>(
  items: readonly T[],
  includePrefixes: readonly string[],
  excludePrefixes: readonly string[],
  matcher: (item: T, prefix: string) => boolean,
  normalizePrefix: (prefix: string) => string = (prefix) => prefix,
): T[] {
  const normalizedIncludes = includePrefixes.map(normalizePrefix);
  const normalizedExcludes = excludePrefixes.map(normalizePrefix);
  return items.filter((item) => {
    if (normalizedIncludes.length > 0 && !normalizedIncludes.some((prefix) => matcher(item, prefix))) {
      return false;
    }
    if (normalizedExcludes.some((prefix) => matcher(item, prefix))) {
      return false;
    }
    return true;
  });
}

export function formatPrefixFilterSummary(
  includePrefixes: readonly string[],
  excludePrefixes: readonly string[],
): string {
  const filters = [
    ...(includePrefixes.length > 0 ? [`includePrefixes=${JSON.stringify(includePrefixes)}`] : []),
    ...(excludePrefixes.length > 0 ? [`excludePrefixes=${JSON.stringify(excludePrefixes)}`] : []),
  ];
  return filters.length > 0 ? ` with ${filters.join(", ")}` : "";
}

export function validateAllAndPrefixSelection(
  selection: {
    all: boolean;
    items: readonly string[];
    includePrefixes: readonly string[];
    excludePrefixes: readonly string[];
  },
  ctx: z.RefinementCtx,
  options: {
    itemsKey: string;
    itemDescription: string;
    requireAllForPrefixes?: boolean;
  },
): void {
  const { all, items, includePrefixes, excludePrefixes } = selection;
  const { itemsKey, itemDescription, requireAllForPrefixes = false } = options;

  if (all && items.length > 0) {
    ctx.addIssue({
      code: "custom",
      path: [itemsKey],
      message: `Cannot combine all=true with an explicit ${itemsKey} list`,
    });
  }
  if (!all && items.length === 0) {
    ctx.addIssue({
      code: "custom",
      path: [itemsKey],
      message: `Set all=true or provide at least one ${itemDescription} in ${itemsKey}`,
    });
  }
  if (requireAllForPrefixes && !all) {
    if (includePrefixes.length > 0) {
      ctx.addIssue({
        code: "custom",
        path: ["includePrefixes"],
        message: `includePrefixes can only be used with all=true (cannot combine with explicit ${itemsKey})`,
      });
    }
    if (excludePrefixes.length > 0) {
      ctx.addIssue({
        code: "custom",
        path: ["excludePrefixes"],
        message: `excludePrefixes can only be used with all=true (cannot combine with explicit ${itemsKey})`,
      });
    }
  }
  for (
    const [key, values] of [
      [itemsKey, items],
      ["includePrefixes", includePrefixes],
      ["excludePrefixes", excludePrefixes],
    ] as const
  ) {
    if (new Set(values).size !== values.length) {
      ctx.addIssue({
        code: "custom",
        path: [key],
        message: `${key} must be unique`,
      });
    }
  }
}
