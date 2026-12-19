const stringLiteralPattern = /\bStringLiteral_(\d+)\b(?!\s*\/\*)/g;

export interface HexRaysHelpers {
  metadataInit: string | null;
  nullReference: string | null;
  indexOutOfRange: string | null;
  gcWriteBarrierGlobals: readonly number[];
}

export interface HexRaysHelperLog {
  level: "info" | "warn";
  message: string;
}

export interface ResolvedHexRaysHelpers {
  helpers: HexRaysHelpers;
  logs: HexRaysHelperLog[];
}

export const emptyHexRaysHelpers: HexRaysHelpers = {
  metadataInit: null,
  nullReference: null,
  indexOutOfRange: null,
  gcWriteBarrierGlobals: [],
};

function formatHexList(values: readonly number[]): string {
  return `[${values.map((v) => `0x${v.toString(16).toUpperCase()}`).join(", ")}]`;
}

function sameAddressSet(a: readonly number[], b: readonly number[]): boolean {
  const setA = new Set(a);
  const setB = new Set(b);
  if (setA.size !== setB.size) return false;
  for (const addr of setA) {
    if (!setB.has(addr)) return false;
  }
  return true;
}

function resolveHelperValue<T>(options: {
  field: string;
  configured: T;
  detected: T;
  empty: T;
  isPresent: (value: T) => boolean;
  isEqual: (a: T, b: T) => boolean;
  format: (value: T) => string;
  logs: HexRaysHelperLog[];
  missingInfoMessage?: string;
}): T {
  const { field, configured, detected, empty, isPresent, isEqual, format, logs, missingInfoMessage } = options;
  if (isPresent(configured)) {
    if (!isPresent(detected)) {
      logs.push({
        level: "info",
        message: `hexraysHelpers.${field}: ${format(configured)} (from config; auto-detection found no match)`,
      });
    } else if (isEqual(configured, detected)) {
      logs.push({
        level: "info",
        message: `hexraysHelpers.${field}: ${format(configured)} (from config, matches auto-detected)`,
      });
    } else {
      logs.push({
        level: "warn",
        message: `hexraysHelpers.${field}: config=${format(configured)} differs from auto-detected=${
          format(detected)
        } (using config)`,
      });
    }
    return configured;
  }

  if (isPresent(detected)) {
    logs.push({
      level: "info",
      message: `hexraysHelpers.${field}: auto-detected ${format(detected)}`,
    });
    return detected;
  }

  if (missingInfoMessage) {
    logs.push({ level: "info", message: `hexraysHelpers.${field}: ${missingInfoMessage}` });
  } else {
    logs.push({
      level: "warn",
      message: `hexraysHelpers.${field}: not configured and auto-detection found no match`,
    });
  }
  return empty;
}

function resolveScalarHelper(
  field: string,
  configured: string | null,
  detected: string | null,
  logs: HexRaysHelperLog[],
): string | null {
  return resolveHelperValue({
    field,
    configured,
    detected,
    empty: null,
    isPresent: (v): v is string => v !== null,
    isEqual: (a, b) => a === b,
    format: (v) => String(v),
    logs,
  });
}

export interface ResolveHexRaysHelpersOptions {
  gcWriteBarriersPresent?: boolean;
}

export function resolveHexRaysHelpers(
  configured: HexRaysHelpers,
  detected: HexRaysHelpers,
  options: ResolveHexRaysHelpersOptions = {},
): ResolvedHexRaysHelpers {
  const logs: HexRaysHelperLog[] = [];
  const metadataInit = resolveScalarHelper("metadataInit", configured.metadataInit, detected.metadataInit, logs);
  const nullReference = resolveScalarHelper("nullReference", configured.nullReference, detected.nullReference, logs);
  const indexOutOfRange = resolveScalarHelper(
    "indexOutOfRange",
    configured.indexOutOfRange,
    detected.indexOutOfRange,
    logs,
  );

  const cfgGlobals = [...new Set(configured.gcWriteBarrierGlobals)].sort((a, b) => a - b);
  const detGlobals = [...new Set(detected.gcWriteBarrierGlobals)].sort((a, b) => a - b);
  const gcWriteBarrierGlobals = resolveHelperValue({
    field: "gcWriteBarrierGlobals",
    configured: cfgGlobals,
    detected: detGlobals,
    empty: [],
    isPresent: (v) => v.length > 0,
    isEqual: sameAddressSet,
    format: formatHexList,
    logs,
    missingInfoMessage: options.gcWriteBarriersPresent === false
      ? "none (no inline GC write barriers detected in sample)"
      : undefined,
  });

  return {
    helpers: { metadataInit, nullReference, indexOutOfRange, gcWriteBarrierGlobals },
    logs,
  };
}

/** Annotate any `StringLiteral_<id>` not already annotated by IDA repeatable comments. */
export function annotateStringLiterals(text: string, resolveString: (id: number) => string | undefined): string {
  return text.replace(stringLiteralPattern, (match, id: string) => {
    const value = resolveString(Number(id));
    return value === undefined ? match : `${match} /* ${JSON.stringify(value)} */`;
  });
}

export function annotateDisassembly(text: string, resolveString: (id: number) => string | undefined): string {
  return text.replace(/\bStringLiteral_(\d+)\b/g, (match, id: string) => {
    const value = resolveString(Number(id));
    return value === undefined ? match : `${match} ; ${JSON.stringify(value)}`;
  });
}
