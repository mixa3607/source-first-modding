import { DatabaseSync } from "node:sqlite";
import { type LookupKind, lookupKind, type ReconstructionEvidence, splitLookupQuery } from "./backend.ts";
import { createCSharpReference, type CSharpReference } from "./csharp.ts";
import { createIl2CppIndex } from "./il2cpp.ts";
import { loadRecoveryReport } from "./recovery_report.ts";
import { createUnityIndex } from "./unity.ts";

export { lookupKind };
export type Evidence = ReturnType<typeof openEvidence>;

export interface MetadataLookupSource {
  summarizeType(fullType: string): string[];
  lookupEnum(query: string): string | Promise<string>;
  lookupType(query: string): string | Promise<string>;
  lookupField(query: string): string | Promise<string>;
  lookupString(query: string): string | Promise<string>;
}

export function createEvidence(options: {
  source: CSharpReference;
  metadata: MetadataLookupSource;
  unity: ReturnType<typeof createUnityIndex> | null;
  extraSummaries?: (fullType: string) => string[];
  missingUnityMessage?: string;
  dispose?: () => void;
}): ReconstructionEvidence {
  const { source, metadata, unity, extraSummaries } = options;
  const missingUnityMessage = options.missingUnityMessage ?? "Unity asset index is not configured for this session.";

  const lookups: Record<LookupKind, (query: string) => string | Promise<string>> = {
    enum: metadata.lookupEnum,
    type: metadata.lookupType,
    field: metadata.lookupField,
    cs: source.lookup,
    string: metadata.lookupString,
    asset: (query: string) => unity ? unity.lookup(query) : missingUnityMessage,
  };

  return {
    sourceRoot: source.root,
    summarize(fullType: string): string[] {
      return [
        ...metadata.summarizeType(fullType),
        ...(extraSummaries ? extraSummaries(fullType) : []),
        ...(unity ? unity.summarizeBindings(fullType) : []),
      ];
    },
    async lookup(kind: LookupKind, queries: string[]): Promise<string> {
      const expanded = queries
        .flatMap((query) => splitLookupQuery(kind, query))
        .map((query) => query.trim())
        .filter(Boolean);
      if (expanded.length === 0) return "ERROR: Provide a non-empty query or queries array.";

      const results: string[] = [];
      for (const query of expanded.slice(0, 12)) results.push(await lookups[kind](query));
      return results.join("\n\n");
    },
    [Symbol.dispose]() {
      options.dispose?.();
    },
  };
}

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
  const databases = startup.move();

  const evidence = createEvidence({
    source,
    metadata,
    unity,
    extraSummaries: recoveryReport ? (fullType) => recoveryReport.summarizeType(fullType) : undefined,
    dispose: () => databases.dispose(),
  });

  return {
    ...evidence,
    getMethodAddresses: metadata.getMethodAddresses,
    resolveStringLiteral: metadata.resolveStringLiteral,
  };
}
