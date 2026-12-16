import { DatabaseSync } from "node:sqlite";
import { z } from "zod";
import { splitLookupQuery } from "./backend.ts";
import { createCSharpReference } from "./csharp.ts";
import { createIl2CppIndex } from "./il2cpp.ts";
import { loadRecoveryReport } from "./recovery_report.ts";
import { createUnityIndex } from "./unity.ts";

export const lookupKind = z.enum(["enum", "type", "field", "cs", "string", "asset"]);
export type Evidence = ReturnType<typeof openEvidence>;

export function openEvidence(
  layout: {
    il2cppDatabase: string;
    unityDatabase: string | null;
    sourceRoot: string;
    assembly?: string;
    recoveryReportPath?: string | null;
  },
) {
  using startup = new DisposableStack();
  const metadataDb = startup.use(new DatabaseSync(layout.il2cppDatabase, { readOnly: true }));
  const assetsDb = layout.unityDatabase
    ? startup.use(new DatabaseSync(layout.unityDatabase, { readOnly: true }))
    : null;
  const source = createCSharpReference(layout.sourceRoot);
  const assembly = layout.assembly ?? "Assembly-CSharp";
  const metadata = createIl2CppIndex(metadataDb, source, `${assembly}.dll`);
  const unity = assetsDb ? createUnityIndex(assetsDb) : null;
  const recoveryReport = loadRecoveryReport(layout.recoveryReportPath ?? null, assembly);

  const lookups = {
    enum: metadata.lookupEnum,
    type: metadata.lookupType,
    field: metadata.lookupField,
    cs: source.lookup,
    string: metadata.lookupString,
    asset: (query: string) => unity ? unity.lookup(query) : "Unity asset index is not configured for this session.",
  };

  function summarize(fullType: string): string[] {
    return [
      ...metadata.summarizeType(fullType),
      ...(recoveryReport ? recoveryReport.summarizeType(fullType) : []),
      ...(unity ? unity.summarizeBindings(fullType) : []),
    ];
  }

  async function lookup(kind: z.infer<typeof lookupKind>, queries: string[]): Promise<string> {
    const expanded = queries
      .flatMap((query) => splitLookupQuery(kind, query))
      .map((query) => query.trim())
      .filter(Boolean);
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
