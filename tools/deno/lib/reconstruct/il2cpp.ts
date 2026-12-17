import type { DatabaseSync, StatementSync } from "node:sqlite";
import type { CSharpReference } from "./csharp.ts";
import {
  type BaseTypeRow,
  createSharedMetadataQueries,
  escapeLike,
  qualify,
  shortMethodName,
  splitFullType,
  unmangleIlspyName,
} from "./metadata_index.ts";
import { splitTypeCandidates } from "./types.ts";

export { shortMethodName, splitFullType, unmangleIlspyName };

const assemblyCSharp = "Assembly-CSharp.dll";

export type TypeRow = BaseTypeRow;

interface MethodMatch {
  ea: string;
  label: string;
}

type FieldRow = {
  offset_hex: string | null;
  is_static: number;
  declaration: string;
};

type MethodRow = {
  rva_hex: string | null;
  declaration: string;
};

type FieldMatchRow = Pick<TypeRow, "namespace" | "name"> & Pick<FieldRow, "offset_hex" | "declaration">;

type StringRow = {
  id: number;
  va_hex: string;
  value: string;
};

function resolveTypeWithStatements(
  selectExact: StatementSync,
  selectPreceding: StatementSync,
  fullType: string,
  image: string,
): TypeRow | undefined {
  for (const { namespace, name } of splitTypeCandidates(fullType)) {
    const direct = selectExact.get(namespace, name, image) as TypeRow | undefined;
    if (direct) return direct;
    if (namespace && name.includes(".")) {
      const outerName = name.slice(0, name.indexOf("."));
      const outer = selectExact.get(namespace, outerName, image) as TypeRow | undefined;
      if (outer) {
        for (const row of selectPreceding.iterate(outer.id, image) as Iterable<TypeRow>) {
          if (row.namespace !== "" || !row.name.startsWith(`${outerName}.`)) break;
          if (row.name === name) return { ...row, namespace };
        }
      }
    }
  }
  return undefined;
}

export function resolveAssemblyType(
  database: DatabaseSync,
  fullType: string,
  image = assemblyCSharp,
): TypeRow | undefined {
  const selectExact = database.prepare(
    "SELECT id, namespace, name, declaration, image FROM types WHERE namespace = ? AND name = ? AND image = ?",
  );
  const selectPreceding = database.prepare(
    "SELECT id, namespace, name, declaration, image FROM types WHERE id < ? AND image = ? ORDER BY id DESC",
  );
  return resolveTypeWithStatements(selectExact, selectPreceding, fullType, image);
}

export function createIl2CppIndex(database: DatabaseSync, source: CSharpReference, assemblyImage = assemblyCSharp) {
  const stringById = database.prepare("SELECT id, va_hex, value FROM strings WHERE id = ?");
  const selectExactType = database.prepare(
    "SELECT id, namespace, name, declaration, image FROM types WHERE namespace = ? AND name = ? AND image = ?",
  );
  const selectPrecedingTypes = database.prepare(
    "SELECT id, namespace, name, declaration, image FROM types WHERE id < ? AND image = ? ORDER BY id DESC",
  );
  const selectOtherNested = database.prepare(
    `SELECT id, namespace, name, declaration, image FROM types
     WHERE image = ? AND ((namespace = ? AND instr(name, ?) = 1) OR (namespace = '' AND instr(name, ?) = 1))`,
  );
  const selectExternalTypes = database.prepare(
    `SELECT id, namespace, name, declaration, image FROM types
     WHERE namespace || '.' || name = ? OR name = ? OR name LIKE ? ESCAPE '\\'
     ORDER BY CASE
       WHEN namespace || '.' || name = ? THEN 0
       WHEN name = ? THEN 1
       ELSE 2
     END, length(name) ASC
     LIMIT 6`,
  );
  const selectScriptMethodsPair = database.prepare(
    "SELECT va_hex, name FROM script_methods WHERE name LIKE ? ESCAPE '\\' AND name LIKE ? ESCAPE '\\' LIMIT 6",
  );
  const selectScriptMethodsFallback = database.prepare(
    "SELECT va_hex, name FROM script_methods WHERE name LIKE ? ESCAPE '\\' OR name LIKE ? ESCAPE '\\' LIMIT 6",
  );
  const selectGenericScriptMethods = database.prepare(
    `SELECT va_hex, name FROM script_methods
     WHERE va_hex IS NOT NULL AND (instr(name, ?) = 1 OR instr(name, ?) = 1 OR instr(name, ?) = 1)
     ORDER BY id`,
  );

  function resolveStringLiteral(id: number): string | undefined {
    return (stringById.get(id) as StringRow | undefined)?.value;
  }

  function getTypeRows(fullType: string, image: string): TypeRow[] {
    const main = resolveTypeWithStatements(selectExactType, selectPrecedingTypes, fullType, image);
    if (!main) return [];

    const types = new Map<number, TypeRow>();
    function addType(row: TypeRow): void {
      if (types.has(row.id)) return;
      types.set(row.id, row);
    }

    addType(main);
    // In dump.cs, contiguous nested rows precede the outer type and have an empty namespace.
    const nested: TypeRow[] = [];
    for (const row of selectPrecedingTypes.iterate(main.id, main.image) as Iterable<TypeRow>) {
      if (row.namespace !== "" || !row.name.startsWith(`${main.name}.`)) break;
      nested.push(row);
    }
    for (const row of nested.reverse()) addType(row);

    const otherNested = selectOtherNested.all(
      main.image,
      main.namespace,
      `${main.name}.`,
      `${fullType}.`,
    ) as TypeRow[];
    for (const row of otherNested) addType(row);
    return [...types.values()];
  }

  function queryMethods(types: TypeRow[], filter?: string): MethodMatch[] {
    if (types.length === 0) return [];
    const byId = new Map(types.map((type) => [type.id, type]));
    const placeholders = types.map(() => "?").join(",");
    const methods = database
      .prepare(
        `SELECT type_id, va_hex, declaration FROM dump_methods WHERE type_id IN (${placeholders}) AND va_hex IS NOT NULL`,
      )
      .all(...byId.keys()) as { type_id: number; va_hex: string; declaration: string }[];

    const query = filter ? unmangleIlspyName(filter).trim().toLowerCase() : "";
    const exact: MethodMatch[] = [];
    const partial: MethodMatch[] = [];
    for (const method of methods) {
      const type = byId.get(method.type_id)!;
      const match = { ea: method.va_hex, label: `${type.name} :: ${method.declaration}` };
      if (!query) {
        exact.push(match);
        continue;
      }
      const fullName = qualify(type);
      const methodName = shortMethodName(method.declaration);
      const qualifiedNames = [methodName, `${type.name}.${methodName}`, `${fullName}.${methodName}`];
      if (qualifiedNames.some((name) => name.toLowerCase() === query)) {
        exact.push(match);
      } else {
        const searchable = `${qualifiedNames[2]} ${qualifiedNames[1]} ${fullName}.${method.declaration} ` +
          `${type.name}.${method.declaration}`;
        if (searchable.toLowerCase().includes(query)) partial.push(match);
      }
    }
    return [...exact, ...partial];
  }

  function queryGenericInstantiations(fullType: string, filter?: string): MethodMatch[] {
    const stripped = fullType.replace(/<[^>]*>/g, "");
    const rows = selectGenericScriptMethods.all(
      `${stripped}<`,
      `${stripped}.`,
      `${stripped}$$`,
    ) as { va_hex: string; name: string }[];
    if (rows.length === 0) return [];

    const query = filter ? unmangleIlspyName(filter).trim().toLowerCase() : "";
    const exact: MethodMatch[] = [];
    const partial: MethodMatch[] = [];
    for (const row of rows) {
      const match = { ea: row.va_hex, label: row.name };
      if (!query) {
        exact.push(match);
        continue;
      }
      const sep = row.name.indexOf("$$");
      const methodName = sep >= 0 ? row.name.slice(sep + 2).toLowerCase() : "";
      if (methodName === query || methodName.startsWith(`${query}<`)) {
        exact.push(match);
      } else if (row.name.toLowerCase().includes(query)) {
        partial.push(match);
      }
    }
    return [...exact, ...partial];
  }

  function getMethodAddresses(fullType: string, filter?: string): MethodMatch[] {
    let local = queryMethods(getTypeRows(fullType, assemblyImage), filter);
    if (local.length === 0) {
      local = queryGenericInstantiations(fullType, filter);
    }
    if (local.length > 0 || !filter) return local;

    const query = unmangleIlspyName(filter).trim();
    const splitCrossClass = (text: string): { typeQuery: string; methodQuery: string } | null => {
      if (text.endsWith("..ctor") && text.length > "..ctor".length) {
        return { typeQuery: text.slice(0, -"..ctor".length), methodQuery: ".ctor" };
      }
      if (text.endsWith("..cctor") && text.length > "..cctor".length) {
        return { typeQuery: text.slice(0, -"..cctor".length), methodQuery: ".cctor" };
      }
      const dot = text.lastIndexOf(".");
      if (dot > 0 && !text.endsWith(".ctor") && !text.endsWith(".cctor")) {
        return { typeQuery: text.slice(0, dot), methodQuery: text.slice(dot + 1) };
      }
      return null;
    };

    const crossTarget = splitCrossClass(query);
    if (crossTarget) {
      const { typeQuery, methodQuery } = crossTarget;
      const external = selectExternalTypes.all(
        typeQuery,
        typeQuery,
        `%.${escapeLike(typeQuery)}`,
        typeQuery,
        typeQuery,
      ) as TypeRow[];
      const types = new Map<number, TypeRow>();
      for (const type of external) {
        for (const row of getTypeRows(qualify(type), type.image)) {
          if (!types.has(row.id)) types.set(row.id, row);
        }
      }
      const crossClass = queryMethods([...types.values()], methodQuery);
      if (crossClass.length > 0) return crossClass;
    }

    const { name } = splitFullType(fullType);
    const escapedQuery = escapeLike(query);
    let symbols = selectScriptMethodsPair.all(
      `%${escapeLike(name)}%`,
      `%${escapedQuery}%`,
    ) as { va_hex: string; name: string }[];
    if (symbols.length === 0) {
      const needle = crossTarget ? `${crossTarget.typeQuery}$$${crossTarget.methodQuery}` : query;
      symbols = selectScriptMethodsFallback.all(
        `%${escapeLike(needle)}%`,
        `%${escapedQuery}%`,
      ) as typeof symbols;
    }
    return symbols.map((symbol) => ({ ea: symbol.va_hex, label: symbol.name }));
  }

  const shared = createSharedMetadataQueries<TypeRow, FieldRow, MethodRow, FieldMatchRow, StringRow>(
    database,
    source,
    (fullType) => getTypeRows(fullType, assemblyImage),
    {
      fieldsSelect: "offset_hex, is_static, declaration",
      fieldsOrderBy: "is_static, offset",
      methodsTable: "dump_methods",
      methodsSelect: "rva_hex, declaration",
      lookupFieldsSelect: "t.namespace, t.name, f.offset_hex, f.declaration",
      stringsSelect: "id, va_hex, value",
      stringsSelectQualified: "s.id, s.va_hex, s.value",
      fallbackToSourceOnMiss: false,
      blockSeparator: "\n",
      formatSummaryHeader: (main) => `\n## IL2CPP Type: ${main.declaration}`,
      formatMissingSummary: () => [],
      nestedSectionTitle: "Nested IL2CPP Types:",
      includeNestedOverflowNotice: false,
      formatField: (field) => `  [${field.is_static ? "static " : ""}${field.offset_hex ?? "-"}] ${field.declaration}`,
      formatMethod: (method) => `  [${method.rva_hex ?? "-"}] ${method.declaration}`,
      formatNestedMethodTag: (method) => `[${method.rva_hex ?? "-"}] ${shortMethodName(method.declaration)}`,
      formatTypeLookupHeader: (type, file) => `${qualify(type)}: ${type.declaration}${file ? `  [cs: ${file}]` : ""}`,
      formatFieldMatch: (row) => `${qualify(row)} [${row.offset_hex ?? "-"}]: ${row.declaration}`,
      formatString: (row) => `StringLiteral_${row.id} (${row.va_hex}): ${JSON.stringify(row.value)}`,
      notFoundFieldMessage: (query) => `No fields matching '${query}'.`,
      notFoundStringMessage: (query) => `No strings matching '${query}'.`,
      lookupStringDirect(query) {
        const literal = query.match(/^StringLiteral_(\d+)$/i)?.[1];
        if (!literal) return null;
        const row = stringById.get(Number(literal)) as StringRow | undefined;
        return row
          ? `StringLiteral_${row.id} (${row.va_hex}): ${JSON.stringify(row.value)}`
          : `StringLiteral_${literal} not found.`;
      },
    },
  );

  return {
    getMethodAddresses,
    resolveStringLiteral,
    ...shared,
  };
}
