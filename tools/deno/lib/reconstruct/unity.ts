import type { DatabaseSync } from "node:sqlite";
import { escapeLike } from "./metadata_index.ts";

const buttonType = "UnityEngine.UI.Button";
const unityFields =
  /^\s*(MonoBehaviour:|m_ObjectHideFlags|m_CorrespondingSourceObject|m_PrefabInstance|m_PrefabAsset|m_GameObject|m_Enabled|m_EditorHideFlags|m_Script|m_Name|m_EditorClassIdentifier)/;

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
        const callback = button.yaml_body.match(/m_MethodName:\s*(\S+)/)?.[1];
        if (callback) lines.push(`  [Button] ${button.hierarchy_path} -> ${callback}()`);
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

function summarizeFields(yaml: string, limit: number): string[] {
  return yaml.split("\n").filter((line) => !unityFields.test(line)).slice(0, limit).map((line) => `  ${line}`);
}
