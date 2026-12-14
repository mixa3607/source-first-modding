import type { DatabaseSync, StatementSync } from "node:sqlite";
import type { CSharpReference } from "./csharp.ts";
import { shortMethodName, splitFullType, unmangleIlspyName } from "./il2cpp.ts";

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
    const [main, ...nested] = getTypeRows(fullType);
    if (!main) return [`Type '${fullType}' was not found in Mono metadata for ${assemblyImage}.`];

    const lines = [`\n## Mono Type: ${main.declaration} (${main.image})`];
    const fields = selectAllFields.all(main.id) as MonoFieldRow[];
    if (fields.length > 0) {
      lines.push("Fields:", ...fields.slice(0, 80).map((field) => `  ${field.declaration}`));
      if (fields.length > 80) lines.push(`  ... (${fields.length - 80} more fields)`);
    }
    const methods = selectAllMethods.all(main.id) as MonoMethodRow[];
    if (methods.length > 0) {
      lines.push("Methods:", ...methods.slice(0, 100).map((method) => `  [${method.token_hex}] ${method.declaration}`));
      if (methods.length > 100) lines.push(`  ... (${methods.length - 100} more methods)`);
    }
    if (nested.length > 0) {
      lines.push("Nested Mono Types:");
      for (const type of nested.slice(0, 14)) {
        const nestedMethods = selectAllMethods.all(type.id) as MonoMethodRow[];
        const summary = nestedMethods.map((method) => `[${method.token_hex}] ${shortMethodName(method.declaration)}`);
        lines.push(`  ${type.name}: ${type.declaration}${summary.length ? ` -> ${summary.join(", ")}` : ""}`);
      }
      if (nested.length > 14) lines.push(`  ... (${nested.length - 14} more nested types)`);
    }
    return lines;
  }

  async function lookupEnum(query: string): Promise<string> {
    const name = query.trim();
    const escaped = escapeLike(name);
    let rows = selectEnumsExact.all(name, name, `%.${escaped}`, name, name) as Pick<
      MonoTypeRow,
      "id" | "namespace" | "name"
    >[];
    if (rows.length === 0) {
      rows = selectEnumsFuzzy.all(`%${escaped}%`, `%${escaped}%`) as Pick<
        MonoTypeRow,
        "id" | "namespace" | "name"
      >[];
    }
    if (rows.length === 0) return await source.lookup(name);

    const blocks: string[] = [];
    for (const row of rows.slice(0, 4)) {
      const members = selectEnumMembers.all(row.id) as { declaration: string }[];
      const lines = [
        `Enum ${qualify(row)} (${members.length} members):`,
        ...members.slice(0, 120).map((member) => `  ${member.declaration}`),
      ];
      if (members.length > 120) lines.push(`  ... (${members.length - 120} more members)`);
      blocks.push(lines.join("\n"));
    }
    return blocks.join("\n\n");
  }

  async function lookupType(query: string): Promise<string> {
    const name = unmangleIlspyName(query);
    const shortName = splitFullType(name).name;
    const escapedName = escapeLike(name);
    const escapedShort = escapeLike(shortName);
    const rows = selectTypes.all(
      name,
      name,
      `%${escapedShort}%`,
      `%${escapedName}%`,
      name,
      name,
      `%.${escapedShort}`,
      `${escapedName}%`,
    ) as Pick<MonoTypeRow, "id" | "image" | "namespace" | "name" | "declaration">[];
    if (rows.length === 0) return await source.lookup(query);

    const blocks: string[] = [];
    for (const row of rows.slice(0, 3)) {
      const file = await source.findTypeSource(row.namespace, row.name);
      const fields = selectTypeFields.all(row.id) as MonoFieldRow[];
      const methods = selectTypeMethods.all(row.id) as MonoMethodRow[];
      blocks.push(
        [
          `${qualify(row)} (${row.image}) — ${row.declaration}${file ? `  [cs: ${file}]` : ""}`,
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
