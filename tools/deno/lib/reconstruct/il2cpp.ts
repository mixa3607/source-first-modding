import type { DatabaseSync, StatementSync } from "node:sqlite";
import type { CSharpReference } from "./csharp.ts";
import {
  type BaseTypeRow,
  createSharedMetadataQueries,
  escapeLike,
  qualify,
  splitFullType,
  unmangleIlspyName,
} from "./metadata_index.ts";
import { splitTypeCandidates, stripGenericArguments } from "./types.ts";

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
  name: string;
  declaration: string;
};

type FieldMatchRow = Pick<TypeRow, "namespace" | "name"> & Pick<FieldRow, "offset_hex" | "declaration">;

type StringRow = {
  id: number;
  va_hex: string;
  value: string;
};

function resolveTypeWithStatement(
  selectExact: StatementSync,
  fullType: string,
  image: string,
): TypeRow | undefined {
  for (const { namespace, name } of splitTypeCandidates(fullType)) {
    const direct = selectExact.get(namespace, name, image) as TypeRow | undefined;
    if (direct) return direct;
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
  return resolveTypeWithStatement(selectExact, fullType, image);
}

export function createIl2CppIndex(database: DatabaseSync, source: CSharpReference, assemblyImage = assemblyCSharp) {
  const stringById = database.prepare("SELECT id, va_hex, value FROM strings WHERE id = ?");
  const selectExactType = database.prepare(
    "SELECT id, namespace, name, declaration, image FROM types WHERE namespace = ? AND name = ? AND image = ?",
  );
  const selectNestedTypes = database.prepare(
    `WITH RECURSIVE tree(id, namespace, name, declaration, image) AS (
       SELECT id, namespace, name, declaration, image FROM types WHERE enclosing_type_id = ?
       UNION ALL
       SELECT t.id, t.namespace, t.name, t.declaration, t.image
       FROM types t JOIN tree ON t.enclosing_type_id = tree.id
     )
     SELECT id, namespace, name, declaration, image FROM tree`,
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
  const selectMethodTypesAtVa = database.prepare(
    "SELECT DISTINCT type_id FROM methods WHERE va_hex = ?",
  );
  const selectScriptNamesAtVa = database.prepare(
    "SELECT name FROM script_methods WHERE va_hex = ? LIMIT 8",
  );

  function resolveStringLiteral(id: number): string | undefined {
    return (stringById.get(id) as StringRow | undefined)?.value;
  }

  function getTypeRows(fullType: string, image: string): TypeRow[] {
    const main = resolveTypeWithStatement(selectExactType, fullType, image);
    if (!main) return [];
    const nested = selectNestedTypes.all(main.id) as TypeRow[];
    return [main, ...nested];
  }

  function queryMethods(types: TypeRow[], filter?: string): MethodMatch[] {
    if (types.length === 0) return [];
    const byId = new Map(types.map((type) => [type.id, type]));
    const placeholders = types.map(() => "?").join(",");
    const methods = database
      .prepare(
        `SELECT type_id, va_hex, name, declaration FROM methods WHERE type_id IN (${placeholders}) AND va_hex IS NOT NULL`,
      )
      .all(...byId.keys()) as { type_id: number; va_hex: string; name: string; declaration: string }[];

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
      const methodName = method.name;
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
    const stripped = stripGenericArguments(fullType);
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
      methodsTable: "methods",
      methodsSelect: "rva_hex, name, declaration",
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
      formatNestedMethodTag: (method) => `[${method.rva_hex ?? "-"}] ${method.name}`,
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

  function isSharedAddress(fullType: string, vaHex: string): boolean {
    const ownIds = new Set(getTypeRows(fullType, assemblyImage).map((row) => row.id));
    const methodTypes = selectMethodTypesAtVa.all(vaHex) as { type_id: number }[];
    if (ownIds.size > 0 && methodTypes.some((row) => !ownIds.has(row.type_id))) {
      return true;
    }
    const stripped = stripGenericArguments(fullType);
    const prefixes = [`${stripped}<`, `${stripped}.`, `${stripped}$$`];
    const scriptRows = selectScriptNamesAtVa.all(vaHex) as { name: string }[];
    return scriptRows.some((row) => !prefixes.some((prefix) => row.name.startsWith(prefix)));
  }

  return {
    getMethodAddresses,
    isSharedAddress,
    resolveStringLiteral,
    ...shared,
  };
}
