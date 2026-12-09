import { DatabaseSync } from "node:sqlite";
import { z } from "zod";
import { createCSharpReference } from "./csharp.ts";
import { createIl2CppIndex } from "./il2cpp.ts";
import { createUnityIndex } from "./unity.ts";

export const lookupKind = z.enum(["enum", "type", "field", "cs", "string", "asset"]);
export type Evidence = ReturnType<typeof openEvidence>;

export function openEvidence(
  layout: { il2cppDatabase: string; unityDatabase: string; sourceRoot: string; assembly?: string },
) {
  using startup = new DisposableStack();
  const metadataDb = startup.use(new DatabaseSync(layout.il2cppDatabase, { readOnly: true }));
  const assetsDb = startup.use(new DatabaseSync(layout.unityDatabase, { readOnly: true }));
  const source = createCSharpReference(layout.sourceRoot);
  const metadata = createIl2CppIndex(metadataDb, source, `${layout.assembly ?? "Assembly-CSharp"}.dll`);
  const unity = createUnityIndex(assetsDb);

  const lookups = {
    enum: metadata.lookupEnum,
    type: metadata.lookupType,
    field: metadata.lookupField,
    cs: source.lookup,
    string: metadata.lookupString,
    asset: unity.lookup,
  };

  function summarize(fullType: string): string[] {
    return [...metadata.summarizeType(fullType), ...unity.summarizeBindings(fullType)];
  }

  async function lookup(kind: z.infer<typeof lookupKind>, queries: string[]): Promise<string> {
    const expanded = queries.flatMap((query) => splitQuery(kind, query)).map((query) => query.trim()).filter(Boolean);
    if (expanded.length === 0) return "ERROR: Provide a non-empty query or queries array.";

    const results: string[] = [];
    for (const query of expanded.slice(0, 12)) results.push(await lookups[kind](query));
    return results.join("\n\n");
  }

  const databases = startup.move();
  return {
    sourceRoot: source.root,
    summarize,
    lookup,
    getMethodAddresses: metadata.getMethodAddresses,
    resolveStringLiteral: metadata.resolveStringLiteral,
    [Symbol.dispose]: () => databases.dispose(),
  };
}

function splitQuery(kind: z.infer<typeof lookupKind>, query: string): string[] {
  switch (kind) {
    case "type":
    case "field":
      return query.includes("<") ? [query] : query.split(/[,;|]/);
    case "cs":
      return [query];
    default:
      return query.split(/[;|]/);
  }
}
