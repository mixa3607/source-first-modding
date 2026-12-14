import type { DatabaseSync, StatementSync } from "node:sqlite";
import type { CSharpReference } from "./csharp.ts";

const assemblyCSharp = "Assembly-CSharp.dll";

export type TypeRow = {
  id: number;
  namespace: string;
  name: string;
  declaration: string;
  image: string;
};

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

type StringRow = {
  id: number;
  va_hex: string;
  value: string;
};

export function splitFullType(fullType: string): { namespace: string; name: string } {
  const dot = fullType.lastIndexOf(".");
  if (dot === -1) return { namespace: "", name: fullType };
  return { namespace: fullType.slice(0, dot), name: fullType.slice(dot + 1) };
}

function escapeLike(value: string): string {
  return value.replaceAll("\\", "\\\\").replaceAll("%", "\\%").replaceAll("_", "\\_");
}

function resolveTypeWithStatements(
  selectExact: StatementSync,
  selectPreceding: StatementSync,
  fullType: string,
  image: string,
): TypeRow | undefined {
  for (let dot = fullType.lastIndexOf(".");; dot = dot > 0 ? fullType.lastIndexOf(".", dot - 1) : -1) {
    const namespace = dot === -1 ? "" : fullType.slice(0, dot);
    const name = dot === -1 ? fullType : fullType.slice(dot + 1);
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
    if (dot === -1) return undefined;
  }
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
  const selectAllFields = database.prepare(
    "SELECT offset_hex, is_static, declaration FROM fields WHERE type_id = ? ORDER BY is_static, offset",
  );
  const selectAllMethods = database.prepare("SELECT rva_hex, declaration FROM dump_methods WHERE type_id = ?");
  const selectEnumsExact = database.prepare(
    `SELECT id, namespace, name FROM types
     WHERE kind = 'enum' AND (namespace || '.' || name = ? OR name = ? OR name LIKE ? ESCAPE '\\')
     ORDER BY CASE
       WHEN namespace || '.' || name = ? THEN 0
       WHEN name = ? THEN 1
       ELSE 2
     END, length(name) ASC
     LIMIT 8`,
  );
  const selectEnumsFuzzy = database.prepare(
    "SELECT id, namespace, name FROM types WHERE kind = 'enum' AND (name LIKE ? ESCAPE '\\' OR declaration LIKE ? ESCAPE '\\') LIMIT 8",
  );
  const selectEnumMembers = database.prepare("SELECT declaration FROM fields WHERE type_id = ? AND is_const = 1");
  const selectTypes = database.prepare(
    `SELECT id, namespace, name, declaration FROM types
     WHERE namespace || '.' || name = ?
        OR name = ?
        OR name LIKE ? ESCAPE '\\'
        OR namespace || '.' || name LIKE ? ESCAPE '\\'
     ORDER BY CASE
       WHEN namespace || '.' || name = ? THEN 0
       WHEN name = ? THEN 1
       WHEN name LIKE ? ESCAPE '\\' AND name NOT LIKE '%<%' THEN 2
       WHEN name NOT LIKE '%<%' AND name LIKE ? ESCAPE '\\' THEN 3
       WHEN name NOT LIKE '%<%' THEN 4
       ELSE 5
     END, length(name) ASC
     LIMIT 8`,
  );
  const selectTypeFields = database.prepare(
    "SELECT offset_hex, is_static, declaration FROM fields WHERE type_id = ? ORDER BY is_static, offset LIMIT 80",
  );
  const selectTypeMethods = database.prepare(
    "SELECT rva_hex, declaration FROM dump_methods WHERE type_id = ? LIMIT 80",
  );
  const selectFields = database.prepare(
    `SELECT t.namespace, t.name, f.offset_hex, f.declaration
     FROM fields f JOIN types t ON t.id = f.type_id
     WHERE f.name = ? OR f.name LIKE ? ESCAPE '\\' OR t.name || '.' || f.name LIKE ? ESCAPE '\\'
     ORDER BY CASE WHEN f.name = ? THEN 0 ELSE 1 END, length(t.name) ASC
     LIMIT 35`,
  );
  const selectStringsFts = database.prepare(
    `SELECT s.id, s.va_hex, s.value FROM fts_strings f
     JOIN strings s ON s.id = f.rowid WHERE fts_strings MATCH ? LIMIT 30`,
  );
  const selectStringsLike = database.prepare(
    "SELECT id, va_hex, value FROM strings WHERE value LIKE ? ESCAPE '\\' LIMIT 30",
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

  function summarizeType(fullType: string): string[] {
    const [main, ...nested] = getTypeRows(fullType, assemblyImage);
    if (!main) return [];
    const lines = [`\n## IL2CPP Type: ${main.declaration}`];
    const fields = selectAllFields.all(main.id) as FieldRow[];
    if (fields.length > 0) {
      lines.push("Fields:", ...fields.slice(0, 80).map(formatField));
      if (fields.length > 80) lines.push(`  ... (${fields.length - 80} more fields)`);
    }

    const methods = selectAllMethods.all(main.id) as MethodRow[];
    if (methods.length > 0) {
      lines.push("Methods:", ...methods.slice(0, 100).map(formatMethod));
      if (methods.length > 100) lines.push(`  ... (${methods.length - 100} more methods)`);
    }
    if (nested.length > 0) {
      lines.push("Nested IL2CPP Types:");
      for (const type of nested.slice(0, 14)) {
        const nestedMethods = selectAllMethods.all(type.id) as MethodRow[];
        const summary = nestedMethods.map((method) =>
          `[${method.rva_hex ?? "-"}] ${shortMethodName(method.declaration)}`
        );
        lines.push(`  ${type.name}: ${type.declaration}${summary.length ? ` -> ${summary.join(", ")}` : ""}`);
      }
    }
    return lines;
  }

  function lookupEnum(query: string): string {
    const name = query.trim();
    const escapedName = escapeLike(name);
    let types = selectEnumsExact.all(
      name,
      name,
      `%.${escapedName}`,
      name,
      name,
    ) as Pick<TypeRow, "id" | "namespace" | "name">[];
    if (types.length === 0) {
      types = selectEnumsFuzzy.all(`%${escapedName}%`, `%${escapedName}%`) as typeof types;
    }
    if (types.length === 0) return `No enum found matching '${name}'.`;
    const lines: string[] = [];
    for (const type of types.slice(0, 4)) {
      const members = selectEnumMembers.all(type.id) as { declaration: string }[];
      lines.push(`Enum ${qualify(type)} (${members.length} members):`);
      lines.push(...members.slice(0, 120).map(({ declaration }) => `  ${declaration}`));
      if (members.length > 120) {
        lines.push(`  ... (${members.length - 120} more members)`);
      }
    }
    return lines.join("\n");
  }

  async function lookupType(query: string): Promise<string> {
    const name = unmangleIlspyName(query);
    const shortName = splitFullType(name).name;
    const escapedName = escapeLike(name);
    const escapedShort = escapeLike(shortName);
    const types = selectTypes.all(
      name,
      name,
      `%${escapedShort}%`,
      `%${escapedName}%`,
      name,
      name,
      `%.${escapedShort}`,
      `${escapedName}%`,
    ) as Omit<TypeRow, "image">[];
    if (types.length === 0) return `No type found matching '${query}'.`;
    const lines: string[] = [];
    for (const type of types.slice(0, 3)) {
      const file = await source.findTypeSource(type.namespace, type.name);
      lines.push(`${qualify(type)}: ${type.declaration}${file ? `  [cs: ${file}]` : ""}`);
      lines.push(...(selectTypeFields.all(type.id) as FieldRow[]).map(formatField));
      lines.push(...(selectTypeMethods.all(type.id) as MethodRow[]).map(formatMethod));
    }
    return lines.join("\n");
  }

  function lookupField(query: string): string {
    const escaped = escapeLike(query);
    const rows = selectFields.all(
      query,
      `%${escaped}%`,
      `%${escaped}%`,
      query,
    ) as (Pick<TypeRow, "namespace" | "name"> & Pick<FieldRow, "offset_hex" | "declaration">)[];
    if (rows.length === 0) return `No fields matching '${query}'.`;
    return rows.map((row) => `${qualify(row)} [${row.offset_hex ?? "-"}]: ${row.declaration}`).join("\n");
  }

  function lookupString(query: string): string {
    const literal = query.match(/^StringLiteral_(\d+)$/i)?.[1];
    if (literal) {
      const row = stringById.get(Number(literal)) as StringRow | undefined;
      return row ? formatString(row) : `StringLiteral_${literal} not found.`;
    }
    const phrase = `"${query.replaceAll('"', '""')}"`;
    let rows: StringRow[] = [];
    try {
      rows = selectStringsFts.all(phrase) as StringRow[];
    } catch {
      // Fall back to LIKE for queries with punctuation FTS5 rejects.
    }
    if (rows.length === 0) {
      rows = selectStringsLike.all(`%${escapeLike(query)}%`) as StringRow[];
    }
    return rows.length ? rows.map(formatString).join("\n") : `No strings matching '${query}'.`;
  }

  return { getMethodAddresses, summarizeType, resolveStringLiteral, lookupEnum, lookupType, lookupField, lookupString };
}

function qualify(type: Pick<TypeRow, "namespace" | "name">): string {
  return type.namespace ? `${type.namespace}.${type.name}` : type.name;
}

function formatField(field: FieldRow): string {
  return `  [${field.is_static ? "static " : ""}${field.offset_hex ?? "-"}] ${field.declaration}`;
}

function formatMethod(method: MethodRow): string {
  return `  [${method.rva_hex ?? "-"}] ${method.declaration}`;
}

function formatString(row: StringRow): string {
  return `StringLiteral_${row.id} (${row.va_hex}): ${JSON.stringify(row.value)}`;
}

export function shortMethodName(declaration: string): string {
  const open = declaration.indexOf("(");
  if (open <= 0) return declaration;
  const prefix = declaration.slice(0, open).trim();
  const name = prefix.slice(prefix.lastIndexOf(" ") + 1);
  const generic = name.indexOf("<");
  return generic > 0 ? name.slice(0, generic) : name;
}

export function unmangleIlspyName(name: string): string {
  return name
    .replaceAll("_003C", "<")
    .replaceAll("_003E", ">")
    .replaceAll("_002E", ".")
    .replaceAll("_007C", "|")
    .replaceAll("$$", ".");
}
