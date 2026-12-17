import type { DatabaseSync } from "node:sqlite";
import type { CSharpReference } from "./csharp.ts";

export type BaseTypeRow = {
  id: number;
  image: string;
  namespace: string;
  name: string;
  declaration: string;
};

export function escapeLike(value: string): string {
  return value.replaceAll("\\", "\\\\").replaceAll("%", "\\%").replaceAll("_", "\\_");
}

export function qualify(type: { namespace: string; name: string }): string {
  return type.namespace ? `${type.namespace}.${type.name}` : type.name;
}

export function splitFullType(fullType: string): { namespace: string; name: string } {
  const dot = fullType.lastIndexOf(".");
  if (dot === -1) return { namespace: "", name: fullType };
  return { namespace: fullType.slice(0, dot), name: fullType.slice(dot + 1) };
}

export function shortMethodName(declaration: string): string {
  const open = declaration.indexOf("(");
  if (open <= 0) return declaration;
  const prefix = declaration.slice(0, open).trim();
  const name = prefix.slice(prefix.lastIndexOf(" ") + 1);
  const lastDot = name.lastIndexOf(".");
  const generic = name.indexOf("<", lastDot + 1);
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

export interface MetadataDialect<TType extends BaseTypeRow, TField, TMethod, TFieldMatch, TString> {
  fieldsSelect: string;
  fieldsOrderBy: string;
  methodsTable: string;
  methodsSelect: string;
  methodsOrderBy?: string;
  lookupFieldsSelect: string;
  stringsSelect: string;
  stringsSelectQualified: string;
  fallbackToSourceOnMiss: boolean;
  blockSeparator: string;
  formatSummaryHeader(main: TType): string;
  formatMissingSummary(fullType: string): string[];
  nestedSectionTitle: string;
  includeNestedOverflowNotice: boolean;
  formatField(field: TField): string;
  formatMethod(method: TMethod): string;
  formatNestedMethodTag(method: TMethod): string;
  formatTypeLookupHeader(row: TType, file: string | null): string;
  formatFieldMatch(row: TFieldMatch): string;
  formatString(row: TString): string;
  notFoundFieldMessage(query: string): string;
  notFoundStringMessage(query: string): string;
  lookupStringDirect?(query: string): string | null;
}

export function createSharedMetadataQueries<
  TType extends BaseTypeRow,
  TField,
  TMethod,
  TFieldMatch,
  TString,
>(
  database: DatabaseSync,
  source: CSharpReference,
  getTypeRows: (fullType: string) => TType[],
  dialect: MetadataDialect<TType, TField, TMethod, TFieldMatch, TString>,
) {
  const methodsOrder = dialect.methodsOrderBy ? ` ORDER BY ${dialect.methodsOrderBy}` : "";

  const selectAllFields = database.prepare(
    `SELECT ${dialect.fieldsSelect} FROM fields WHERE type_id = ? ORDER BY ${dialect.fieldsOrderBy}`,
  );
  const selectAllMethods = database.prepare(
    `SELECT ${dialect.methodsSelect} FROM ${dialect.methodsTable} WHERE type_id = ?${methodsOrder}`,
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
    `SELECT ${dialect.fieldsSelect} FROM fields WHERE type_id = ? ORDER BY ${dialect.fieldsOrderBy} LIMIT 80`,
  );
  const selectTypeMethods = database.prepare(
    `SELECT ${dialect.methodsSelect} FROM ${dialect.methodsTable} WHERE type_id = ?${methodsOrder} LIMIT 80`,
  );
  const selectFields = database.prepare(
    `SELECT ${dialect.lookupFieldsSelect}
     FROM fields f JOIN types t ON t.id = f.type_id
     WHERE f.name = ? OR f.name LIKE ? ESCAPE '\\' OR t.name || '.' || f.name LIKE ? ESCAPE '\\'
     ORDER BY CASE WHEN f.name = ? THEN 0 ELSE 1 END, length(t.name) ASC
     LIMIT 35`,
  );
  const selectStringsFts = database.prepare(
    `SELECT ${dialect.stringsSelectQualified} FROM fts_strings f
     JOIN strings s ON s.id = f.rowid WHERE fts_strings MATCH ? LIMIT 30`,
  );
  const selectStringsLike = database.prepare(
    `SELECT ${dialect.stringsSelect} FROM strings WHERE value LIKE ? ESCAPE '\\' LIMIT 30`,
  );

  function summarizeType(fullType: string): string[] {
    const [main, ...nested] = getTypeRows(fullType);
    if (!main) return dialect.formatMissingSummary(fullType);

    const lines = [dialect.formatSummaryHeader(main)];
    const fields = selectAllFields.all(main.id) as TField[];
    if (fields.length > 0) {
      lines.push("Fields:", ...fields.slice(0, 80).map((f) => dialect.formatField(f)));
      if (fields.length > 80) lines.push(`  ... (${fields.length - 80} more fields)`);
    }

    const methods = selectAllMethods.all(main.id) as TMethod[];
    if (methods.length > 0) {
      lines.push("Methods:", ...methods.slice(0, 100).map((m) => dialect.formatMethod(m)));
      if (methods.length > 100) lines.push(`  ... (${methods.length - 100} more methods)`);
    }

    if (nested.length > 0) {
      lines.push(dialect.nestedSectionTitle);
      for (const type of nested.slice(0, 14)) {
        const nestedMethods = selectAllMethods.all(type.id) as TMethod[];
        const summary = nestedMethods.map((m) => dialect.formatNestedMethodTag(m));
        lines.push(`  ${type.name}: ${type.declaration}${summary.length ? ` -> ${summary.join(", ")}` : ""}`);
      }
      if (dialect.includeNestedOverflowNotice && nested.length > 14) {
        lines.push(`  ... (${nested.length - 14} more nested types)`);
      }
    }
    return lines;
  }

  async function lookupEnum(query: string): Promise<string> {
    const name = query.trim();
    const escapedName = escapeLike(name);
    let rows = selectEnumsExact.all(name, name, `%.${escapedName}`, name, name) as Pick<
      BaseTypeRow,
      "id" | "namespace" | "name"
    >[];
    if (rows.length === 0) {
      rows = selectEnumsFuzzy.all(`%${escapedName}%`, `%${escapedName}%`) as typeof rows;
    }
    if (rows.length === 0) {
      return dialect.fallbackToSourceOnMiss ? await source.lookup(name) : `No enum found matching '${name}'.`;
    }

    const blocks: string[] = [];
    for (const row of rows.slice(0, 4)) {
      const members = selectEnumMembers.all(row.id) as { declaration: string }[];
      const lines = [
        `Enum ${qualify(row)} (${members.length} members):`,
        ...members.slice(0, 120).map(({ declaration }) => `  ${declaration}`),
      ];
      if (members.length > 120) lines.push(`  ... (${members.length - 120} more members)`);
      blocks.push(lines.join("\n"));
    }
    return blocks.join(dialect.blockSeparator);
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
    ) as unknown as TType[];
    if (rows.length === 0) {
      return dialect.fallbackToSourceOnMiss ? await source.lookup(query) : `No type found matching '${query}'.`;
    }

    const exactQualified = name.includes(".") ? rows.filter((row) => qualify(row) === name) : [];
    const selected = exactQualified.length > 0 ? exactQualified : rows.slice(0, 3);
    const blocks: string[] = [];
    for (const row of selected) {
      const file = await source.findTypeSource(row.namespace, row.name);
      const fields = selectTypeFields.all(row.id) as TField[];
      const methods = selectTypeMethods.all(row.id) as TMethod[];
      blocks.push(
        [
          dialect.formatTypeLookupHeader(row, file),
          ...fields.map((f) => dialect.formatField(f)),
          ...methods.map((m) => dialect.formatMethod(m)),
        ].join("\n"),
      );
    }
    return blocks.join(dialect.blockSeparator);
  }

  function lookupField(query: string): string {
    const escaped = escapeLike(query);
    const rows = selectFields.all(query, `%${escaped}%`, `%${escaped}%`, query) as TFieldMatch[];
    if (rows.length === 0) return dialect.notFoundFieldMessage(query);
    return rows.map((row) => dialect.formatFieldMatch(row)).join("\n");
  }

  function lookupString(query: string): string {
    if (dialect.lookupStringDirect) {
      const direct = dialect.lookupStringDirect(query);
      if (direct !== null) return direct;
    }
    const phrase = `"${query.replaceAll('"', '""')}"`;
    let rows: TString[] = [];
    try {
      rows = selectStringsFts.all(phrase) as TString[];
    } catch {
      // Fall back to LIKE for queries with punctuation FTS5 rejects.
    }
    if (rows.length === 0) {
      rows = selectStringsLike.all(`%${escapeLike(query)}%`) as TString[];
    }
    if (rows.length === 0) return dialect.notFoundStringMessage(query);
    return rows.map((row) => dialect.formatString(row)).join("\n");
  }

  return { summarizeType, lookupEnum, lookupType, lookupField, lookupString };
}
