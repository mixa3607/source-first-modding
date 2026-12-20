import type { DatabaseSync } from "node:sqlite";
import type { CSharpReference } from "./csharp.ts";
import { createSharedMetadataQueries, createTypeRowsResolver, qualify } from "./metadata_index.ts";

const assemblyCSharp = "Assembly-CSharp.dll";

type MonoFieldRow = {
  is_static: number;
  declaration: string;
};

type MonoMethodRow = {
  token_hex: string;
  name: string;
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

export function createMonoIndex(database: DatabaseSync, source: CSharpReference, assemblyImage = assemblyCSharp) {
  const { resolveExact, getTypeRows } = createTypeRowsResolver(database);

  const shared = createSharedMetadataQueries<
    MonoFieldRow,
    MonoMethodRow,
    MonoFieldMatchRow,
    MonoStringRow
  >(
    database,
    source,
    (fullType) => getTypeRows(fullType, assemblyImage),
    {
      fieldsSelect: "is_static, declaration",
      fieldsOrderBy: "is_static, rowid",
      methodsSelect: "token_hex, name, declaration",
      methodsOrderBy: "rowid",
      lookupFieldsSelect: "t.namespace, t.name, f.declaration",
      stringsSelect: "id, method_label, value",
      stringsSelectQualified: "s.id, s.method_label, s.value",
      formatField: (field) => `  ${field.declaration}`,
      formatMethod: (method) => `  [${method.token_hex}] ${method.declaration}`,
      formatNestedMethodTag: (method) => `[${method.token_hex}] ${method.name}`,
      formatFieldMatch: (row) => `${qualify(row)}: ${row.declaration}`,
      formatString: (row) => `[${row.method_label}] ${JSON.stringify(row.value)}`,
    },
  );

  return {
    hasType: (fullType: string) => Boolean(resolveExact(fullType, assemblyImage)),
    ...shared,
  };
}
