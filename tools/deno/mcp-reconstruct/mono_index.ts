import type { DatabaseSync, StatementSync } from "node:sqlite";
import type { CSharpReference } from "./csharp.ts";

const assemblyCSharp = "Assembly-CSharp.dll";

export type MonoTypeRow = {
  id: number;
  image: string;
  namespace: string;
  name: string;
  kind: string;
  declaration: string;
};

type MonoFieldRow = {
  is_static: number;
  declaration: string;
};

type MonoMethodRow = {
  token_hex: string;
  declaration: string;
};

type MonoStringRow = {
  id: number;
  method_label: string;
  value: string;
};

function escapeLike(value: string): string {
  return value.replaceAll("\\", "\\\\").replaceAll("%", "\\%").replaceAll("_", "\\_");
}

function resolveTypeWithStatement(
  selectExact: StatementSync,
  fullType: string,
  image: string,
): MonoTypeRow | undefined {
  for (let dot = fullType.lastIndexOf(".");; dot = dot > 0 ? fullType.lastIndexOf(".", dot - 1) : -1) {
    const namespace = dot === -1 ? "" : fullType.slice(0, dot);
    const name = dot === -1 ? fullType : fullType.slice(dot + 1);
    const direct = selectExact.get(namespace, name, image) as MonoTypeRow | undefined;
    if (direct) return direct;
    if (dot === -1) return undefined;
  }
}

export function resolveMonoAssemblyType(
  database: DatabaseSync,
  fullType: string,
  image = assemblyCSharp,
): MonoTypeRow | undefined {
  const selectExact = database.prepare(
    "SELECT id, image, namespace, name, kind, declaration FROM types WHERE namespace = ? AND name = ? AND image = ?",
  );
  return resolveTypeWithStatement(selectExact, fullType, image);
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
  const selectAllFields = database.prepare(
    "SELECT is_static, declaration FROM fields WHERE type_id = ? ORDER BY is_static, rowid",
  );
  const selectAllMethods = database.prepare(
    "SELECT token_hex, declaration FROM methods WHERE type_id = ? ORDER BY rowid",
  );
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
    `SELECT id, image, namespace, name, declaration FROM types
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
    "SELECT is_static, declaration FROM fields WHERE type_id = ? ORDER BY is_static, rowid LIMIT 80",
  );
  const selectTypeMethods = database.prepare(
    "SELECT token_hex, declaration FROM methods WHERE type_id = ? ORDER BY rowid LIMIT 80",
  );
  const selectFields = database.prepare(
    `SELECT t.namespace, t.name, f.declaration
     FROM fields f JOIN types t ON t.id = f.type_id
     WHERE f.name = ? OR f.name LIKE ? ESCAPE '\\' OR t.name || '.' || f.name LIKE ? ESCAPE '\\'
     ORDER BY CASE WHEN f.name = ? THEN 0 ELSE 1 END, length(t.name) ASC
     LIMIT 35`,
  );
  const selectStringsFts = database.prepare(
    `SELECT s.id, s.method_label, s.value FROM fts_strings f
     JOIN strings s ON s.id = f.rowid WHERE fts_strings MATCH ? LIMIT 30`,
  );

  function getTypeRows(fullType: string): MonoTypeRow[] {
    const main = resolveTypeWithStatement(selectExactType, fullType, assemblyImage);
    if (!main) return [];
    const nested = selectNested.all(main.image, main.namespace, `${main.name}.`) as MonoTypeRow[];
    return [main, ...nested];
  }

  function summarizeType(fullType: string): string[] {
    const types = getTypeRows(fullType);
    if (types.length === 0) return [`Type '${fullType}' was not found in Mono metadata for ${assemblyImage}.`];

    const lines = ["\n## Mono metadata"];
    for (const type of types) {
      lines.push(`\n### ${qualify(type)} (${type.image})`);
      lines.push(type.declaration);
      const fields = selectAllFields.all(type.id) as MonoFieldRow[];
      if (fields.length > 0) {
        lines.push("Fields:");
        for (const field of fields) lines.push(`  ${field.declaration}`);
      }
      const methods = selectAllMethods.all(type.id) as MonoMethodRow[];
      if (methods.length > 0) {
        lines.push("Methods:");
        for (const method of methods) lines.push(`  [${method.token_hex}] ${method.declaration}`);
      }
    }
    return lines;
  }

  async function lookupEnum(query: string): Promise<string> {
    const escaped = escapeLike(query);
    let rows = selectEnumsExact.all(query, query, `%.${escaped}`, query, query) as Pick<
      MonoTypeRow,
      "id" | "namespace" | "name"
    >[];
    if (rows.length === 0) {
      rows = selectEnumsFuzzy.all(`%${escaped}%`, `%${escaped}%`) as Pick<
        MonoTypeRow,
        "id" | "namespace" | "name"
      >[];
    }
    if (rows.length === 0) return await source.lookup(query);

    const blocks: string[] = [];
    for (const row of rows) {
      const members = selectEnumMembers.all(row.id) as { declaration: string }[];
      blocks.push([`enum ${qualify(row)}`, ...members.map((member) => `  ${member.declaration}`)].join("\n"));
    }
    return blocks.join("\n\n");
  }

  async function lookupType(query: string): Promise<string> {
    const escaped = escapeLike(query);
    const rows = selectTypes.all(
      query,
      query,
      `%${escaped}%`,
      `%${escaped}%`,
      query,
      query,
      `%.${escaped}`,
      `%${escaped}%`,
    ) as Pick<MonoTypeRow, "id" | "image" | "namespace" | "name" | "declaration">[];
    if (rows.length === 0) return await source.lookup(query);

    const blocks: string[] = [];
    for (const row of rows) {
      const fields = selectTypeFields.all(row.id) as MonoFieldRow[];
      const methods = selectTypeMethods.all(row.id) as MonoMethodRow[];
      blocks.push(
        [
          `${qualify(row)} (${row.image}) — ${row.declaration}`,
          ...fields.map((field) => `  ${field.declaration}`),
          ...methods.map((method) => `  [${method.token_hex}] ${method.declaration}`),
        ].join("\n"),
      );
    }
    return blocks.join("\n\n");
  }

  function lookupField(query: string): string {
    const escaped = escapeLike(query);
    const rows = selectFields.all(query, `%${escaped}%`, `%${escaped}%`, query) as {
      namespace: string;
      name: string;
      declaration: string;
    }[];
    if (rows.length === 0) return `No Mono field matched '${query}'.`;
    return rows.map((row) => `${qualify(row)}: ${row.declaration}`).join("\n");
  }

  function lookupString(query: string): string {
    const escaped = escapeLike(query);
    let rows: MonoStringRow[] = [];
    try {
      rows = selectStringsFts.all(`"${query.replaceAll('"', '""')}"`) as MonoStringRow[];
    } catch {
      // Fall back to LIKE for queries with punctuation FTS5 rejects.
    }
    if (rows.length === 0) {
      rows = database
        .prepare("SELECT id, method_label, value FROM strings WHERE value LIKE ? ESCAPE '\\' LIMIT 30")
        .all(`%${escaped}%`) as MonoStringRow[];
    }
    if (rows.length === 0) return `No Mono string literal matched '${query}'.`;
    return rows.map((row) => `[${row.method_label}] ${JSON.stringify(row.value)}`).join("\n");
  }

  return {
    hasType: (fullType: string) => Boolean(resolveTypeWithStatement(selectExactType, fullType, assemblyImage)),
    summarizeType,
    lookupEnum,
    lookupType,
    lookupField,
    lookupString,
  };
}

function qualify(type: { namespace: string; name: string }): string {
  return type.namespace ? `${type.namespace}.${type.name}` : type.name;
}
