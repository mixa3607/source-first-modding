import type { DatabaseSync } from "node:sqlite";
import { parse as parseYaml, stringify as stringifyYaml } from "@std/yaml";
import { escapeLike } from "./metadata_index.ts";

const buttonType = "UnityEngine.UI.Button";
const unityBoilerplateKeys = new Set([
  "m_ObjectHideFlags",
  "m_CorrespondingSourceObject",
  "m_PrefabInstance",
  "m_PrefabAsset",
  "m_GameObject",
  "m_Enabled",
  "m_EditorHideFlags",
  "m_Script",
  "m_Name",
  "m_EditorClassIdentifier",
]);

type ComponentRow = {
  container_path: string;
  hierarchy_path: string;
  script_name: string;
  yaml_body: string;
};

export function createUnityIndex(database: DatabaseSync) {
  const findComponents = database.prepare(
    "SELECT hierarchy_path, yaml_body FROM v_monobehaviours WHERE container_path = ? AND script_name = ? LIMIT 15",
  );
  const findBindings = database.prepare(
    "SELECT container_path, hierarchy_path, yaml_body FROM v_monobehaviours WHERE script_name = ? LIMIT 4",
  );
  const lookupComponents = database.prepare(
    `SELECT container_path, hierarchy_path, script_name, yaml_body
     FROM v_monobehaviours
     WHERE script_name = ?
        OR script_name LIKE ? ESCAPE '\\'
        OR container_path LIKE ? ESCAPE '\\'
        OR hierarchy_path LIKE ? ESCAPE '\\'
     LIMIT 5`,
  );

  function summarizeBindings(fullType: string): string[] {
    const components = findBindings.all(fullType) as Omit<ComponentRow, "script_name">[];
    if (components.length === 0) return [];

    const lines = ["\n## Unity Prefab/Scene Bindings (compact):"];
    const seenButtonContainers = new Set<string>();
    for (const component of components) {
      lines.push(`- ${component.container_path} @ ${component.hierarchy_path}`);
      lines.push(...summarizeFields(component.yaml_body, 30));

      if (seenButtonContainers.has(component.container_path)) continue;
      seenButtonContainers.add(component.container_path);
      for (
        const button of findComponents.all(component.container_path, buttonType) as Pick<
          ComponentRow,
          "hierarchy_path" | "yaml_body"
        >[]
      ) {
        for (const callback of extractButtonCallbacks(button.yaml_body)) {
          lines.push(`  [Button] ${button.hierarchy_path} -> ${callback}()`);
        }
      }
    }
    return lines;
  }

  function lookup(query: string): string {
    const escaped = escapeLike(query);
    const lines: string[] = [];
    const components = lookupComponents.all(
      query,
      `%${escaped}`,
      `%${escaped}%`,
      `%${escaped}%`,
    ) as ComponentRow[];
    for (const component of components) {
      lines.push(
        `MonoBehaviour ${component.script_name} in ${component.container_path} @ ${component.hierarchy_path}:`,
      );
      lines.push(...summarizeFields(component.yaml_body, 25));
    }
    return lines.length > 0 ? lines.join("\n") : `No Unity assets matching '${query}'.`;
  }

  return { summarizeBindings, lookup };
}

function isPlainRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function collectButtonCallbacks(node: unknown, out: Set<string>): void {
  if (Array.isArray(node)) {
    for (const item of node) collectButtonCallbacks(item, out);
    return;
  }
  if (!isPlainRecord(node)) return;

  const methodName = node.m_MethodName;
  if (typeof methodName === "string") {
    const trimmed = methodName.trim();
    if (trimmed.length > 0) out.add(trimmed);
  }
  for (const value of Object.values(node)) {
    collectButtonCallbacks(value, out);
  }
}

export function extractButtonCallbacks(yaml: string): string[] {
  if (!yaml) return [];
  try {
    const parsed = parseYaml(yaml);
    const callbacks = new Set<string>();
    collectButtonCallbacks(parsed, callbacks);
    return [...callbacks];
  } catch {
    return [];
  }
}

function summarizeFields(yaml: string, limit: number): string[] {
  if (!yaml) return [];
  try {
    const parsed = parseYaml(yaml);
    if (!isPlainRecord(parsed)) return [];
    const root = isPlainRecord(parsed.MonoBehaviour) ? parsed.MonoBehaviour : parsed;
    const filtered: Record<string, unknown> = {};
    for (const [key, value] of Object.entries(root)) {
      if (!unityBoilerplateKeys.has(key)) {
        filtered[key] = value;
      }
    }
    if (Object.keys(filtered).length === 0) return [];
    return stringifyYaml(filtered, { useAnchors: false })
      .trimEnd()
      .split("\n")
      .slice(0, limit)
      .map((line) => `  ${line}`);
  } catch {
    return yaml
      .split("\n")
      .filter((line) => {
        const trimmed = line.trim();
        if (trimmed === "MonoBehaviour:" || trimmed.length === 0) return false;
        if (!line.startsWith("  ") || line.startsWith("   ")) return true;
        const colon = line.indexOf(":", 2);
        return colon < 0 || !unityBoilerplateKeys.has(line.slice(2, colon).trim());
      })
      .slice(0, limit)
      .map((line) => `  ${line}`);
  }
}
