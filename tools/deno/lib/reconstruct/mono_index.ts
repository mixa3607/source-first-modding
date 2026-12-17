import type { DatabaseSync, StatementSync } from "node:sqlite";
import type { CSharpReference } from "./csharp.ts";
import { type BaseTypeRow, createSharedMetadataQueries, qualify, shortMethodName } from "./metadata_index.ts";
import { splitTypeCandidates } from "./types.ts";

const assemblyCSharp = "Assembly-CSharp.dll";

export type MonoTypeRow = BaseTypeRow & { kind: string };

type MonoFieldRow = {
  is_static: number;
  declaration: string;
};

type MonoMethodRow = {
  token_hex: string;
  declaration: string;
};

type MonoFieldMatchRow = {
  namespace: string;
  name: string;
  declaration: string;
};

type MonoStringRow = {
  id: number;
  method_label: string;
  value: string;
};

function resolveTypeWithStatement(
  selectExact: StatementSync,
  fullType: string,
  image: string,
): MonoTypeRow | undefined {
  for (const { namespace, name } of splitTypeCandidates(fullType)) {
    const direct = selectExact.get(namespace, name, image) as MonoTypeRow | undefined;
    if (direct) return direct;
  }
  return undefined;
}

export function createMonoIndex(database: DatabaseSync, source: CSharpReference, assemblyImage = assemblyCSharp) {
  const selectExactType = database.prepare(
    "SELECT id, image, namespace, name, kind, declaration FROM types WHERE namespace = ? AND name = ? AND image = ?",
  );
  const selectNested = database.prepare(
    `SELECT id, image, namespace, name, kind, declaration FROM types
     WHERE image = ? AND namespace = ? AND instr(name, ?) = 1
     ORDER BY id`,
  );

  function getTypeRows(fullType: string): MonoTypeRow[] {
    const main = resolveTypeWithStatement(selectExactType, fullType, assemblyImage);
    if (!main) return [];
    const nested = selectNested.all(main.image, main.namespace, `${main.name}.`) as MonoTypeRow[];
    return [main, ...nested];
  }

  const shared = createSharedMetadataQueries<
    MonoTypeRow,
    MonoFieldRow,
    MonoMethodRow,
    MonoFieldMatchRow,
    MonoStringRow
  >(
    database,
    source,
    getTypeRows,
    {
      fieldsSelect: "is_static, declaration",
      fieldsOrderBy: "is_static, rowid",
      methodsTable: "methods",
      methodsSelect: "token_hex, declaration",
      methodsOrderBy: "rowid",
      lookupFieldsSelect: "t.namespace, t.name, f.declaration",
      stringsSelect: "id, method_label, value",
      stringsSelectQualified: "s.id, s.method_label, s.value",
      fallbackToSourceOnMiss: true,
      blockSeparator: "\n\n",
      formatSummaryHeader: (main) => `\n## Mono Type: ${main.declaration} (${main.image})`,
      formatMissingSummary: (fullType) => [`Type '${fullType}' was not found in Mono metadata for ${assemblyImage}.`],
      nestedSectionTitle: "Nested Mono Types:",
      includeNestedOverflowNotice: true,
      formatField: (field) => `  ${field.declaration}`,
      formatMethod: (method) => `  [${method.token_hex}] ${method.declaration}`,
      formatNestedMethodTag: (method) => `[${method.token_hex}] ${shortMethodName(method.declaration)}`,
      formatTypeLookupHeader: (row, file) =>
        `${qualify(row)} (${row.image}) — ${row.declaration}${file ? `  [cs: ${file}]` : ""}`,
      formatFieldMatch: (row) => `${qualify(row)}: ${row.declaration}`,
      formatString: (row) => `[${row.method_label}] ${JSON.stringify(row.value)}`,
      notFoundFieldMessage: (query) => `No Mono field matched '${query}'.`,
      notFoundStringMessage: (query) => `No Mono string literal matched '${query}'.`,
    },
  );

  return {
    hasType: (fullType: string) => Boolean(resolveTypeWithStatement(selectExactType, fullType, assemblyImage)),
    ...shared,
  };
}
