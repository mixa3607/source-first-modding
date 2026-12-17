/** Hex-Rays/IDA global names whose value lives at a fixed VA inside the image. */
const dataSymbolPattern = /\b(xmmword|ymmword|qword|dword|word|byte|flt|dbl|unk|off)_([\da-f]{8,16})\b/gi;
const stringLiteralPattern = /\bStringLiteral_(\d+)\b/g;

export interface DataSymbolRef {
  address: number;
  kind: string;
}

export function collectDataSymbolRefs(text: string): DataSymbolRef[] {
  const seen = new Set<string>();
  const refs: DataSymbolRef[] = [];
  for (const match of text.matchAll(dataSymbolPattern)) {
    const kind = match[1].toLowerCase();
    const address = Number.parseInt(match[2], 16);
    if (!Number.isSafeInteger(address)) continue;
    const key = `${address}:${kind}`;
    if (seen.has(key)) continue;
    seen.add(key);
    refs.push({ address, kind });
  }
  return refs;
}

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

const gcWriteBarrierVarGuard = /^if\s*\(\s*(?:!v\d+|v\d+\s*(?:!=|==)\s*0)\s*\)$/i;
const gcBarrierAllowedCalls = new Set(["while", "_m_prefetchw", "_InterlockedCompareExchange64"]);

function buildGcWriteBarrierGlobalGuard(globals: readonly number[]): RegExp | null {
  if (globals.length === 0) return null;
  const names = globals.map((addr) => `(?:dword|qword|byte)_${addr.toString(16)}`);
  return new RegExp(`^if\\s*\\(\\s*(?:${names.join("|")})\\s*!=\\s*0\\s*\\)$`, "i");
}

function isPureGcWriteBarrierBlock(blockText: string): boolean {
  if (!blockText.includes("_InterlockedCompareExchange64") || !blockText.includes("_m_prefetchw")) {
    return false;
  }
  if (blockText.includes("->") || /\b(?:if|else|for|switch|return|goto|break|continue)\b/.test(blockText)) {
    return false;
  }
  for (const match of blockText.matchAll(/\b([A-Za-z_]\w*)\s*\(/g)) {
    if (!gcBarrierAllowedCalls.has(match[1])) return false;
  }
  for (const rawLine of blockText.split("\n")) {
    const line = rawLine.trim();
    if (
      line === "" ||
      line === "{" ||
      line === "}" ||
      line === "do" ||
      line === "do {" ||
      line.startsWith("while (") ||
      line.startsWith("} while (") ||
      line.startsWith("_m_prefetchw(") ||
      line.startsWith("_InterlockedCompareExchange64(") ||
      /^v\d+\s*=/.test(line)
    ) {
      continue;
    }
    return false;
  }
  return true;
}

function hasFollowingElse(lines: readonly string[], endIdx: number): boolean {
  for (let j = endIdx + 1; j < lines.length; j++) {
    const t = lines[j].trim();
    if (t === "") continue;
    return /^else\b/.test(t);
  }
  return false;
}

function buildHelperCallPattern(name: string | null): RegExp | null {
  return name ? new RegExp(`\\b${name}\\([^)]*\\);`, "g") : null;
}

/**
 * Collapse the Hex-Rays local-variable declaration preamble (`  type name; // <register>`).
 * Dropping that block keeps whole methods compact enough to read without pagination noise.
 */
function stripDeclarationPreamble(lines: string[]): string[] {
  const isDecl = (line: string): boolean => {
    const m = /^ {2}([^;]+);\s*\/\/\s*([A-Za-z0-9_:\s[\]+-]+)$/.exec(line);
    if (!m) return false;
    const stmt = m[1];
    if (!/[\s*]/.test(stmt.trim())) return false;
    if (/\b(?:return|break|continue|goto|throw)\b/.test(stmt)) return false;
    if (stmt.includes("=") || stmt.includes("++") || stmt.includes("--") || stmt.includes("->")) return false;
    if (stmt.includes("(") && !/\(\s*(?:__[a-z]+\s+)?\*+\s*[A-Za-z_]\w*\s*\)\s*\(/.test(stmt)) return false;
    return true;
  };

  const declStart = lines.findIndex((l) => l.trimStart().startsWith("{"));
  if (declStart < 0) return lines;

  let i = declStart + 1;
  while (i < lines.length && (lines[i].trim() === "" || isDecl(lines[i]))) i++;
  return [...lines.slice(0, declStart + 1), "", ...lines.slice(i)];
}

/** Mark unresolved Hex-Rays indirect-call thunks so they read as callbacks, not normal calls. */
function annotateIndirectThunks(line: string): string {
  return line.replace(/\bv\d+\(a1:/g, (m) => `/* indirect */ ${m}`);
}

/**
 * Annotate source lanes in the 128-bit result. What gets written back depends on later stores.
 */
function annotateLanePacking(line: string): string {
  if (/_mm_unpacklo_ps\(/.test(line)) {
    const zeroSecondArg = /,\s*\(__m128i?\)\s*0(?:\.0*)?(?:LL)?\s*\)/.test(line);
    return `${line} /* sse.lanes: ${zeroSecondArg ? "(a.x, 0, a.y, 0)" : "(a.x, b.x, a.y, b.y)"} */`;
  }
  if (/_mm_unpackhi_ps\(/.test(line)) return `${line} /* sse.lanes: (a.z, b.z, a.w, b.w) */`;
  if (/_mm_movelh_ps\(/.test(line)) return `${line} /* sse.lanes: (a.x, a.y, b.x, b.y) */`;
  if (/_mm_movehl_ps\(/.test(line)) return `${line} /* sse.lanes: (b.z, b.w, a.z, a.w) */`;

  const sh = /_mm_shuffle_ps\([^,]+,\s*[^,]+,\s*((?:0x[\da-f]+|\d+))u?\s*\)/i.exec(line);
  if (sh) {
    const rawImm = sh[1];
    const imm = Number.parseInt(rawImm, rawImm.toLowerCase().startsWith("0x") ? 16 : 10) & 0xff;
    const lane = (i: number) => "xyzw"[imm >> i & 3];
    return `${line} /* sse.lanes imm=${imm}: (a.${lane(0)}, a.${lane(2)}, b.${lane(4)}, b.${lane(6)}) */`;
  }

  return line;
}

const vtableCallSitePattern = /->klass->vtable\._(\d+)_(\w+)\.methodPtr\s*\)\s*\(/g;
const vtableReceiverPattern = /([A-Za-z_]\w*(?:(?:\.|->)[A-Za-z_]\w*)*)$/;
const vtableCastPattern = /^\(\s*[^;{}]+\(\s*(?:__\w+\s+)?\*\s*\)\s*\([^;{}]*\)\s*\)$/;
const syntheticArgLabelPattern = /^a\d+:\s*/;

function findMatchingOpenParen(text: string, closeIdx: number): number {
  let depth = 0;
  for (let i = closeIdx; i >= 0; i--) {
    const ch = text[i];
    if (ch === ";") return -1;
    if (ch === "{" || ch === "}") return -1;
    if (ch === ")") {
      depth++;
    } else if (ch === "(") {
      depth--;
      if (depth === 0) return i;
    }
  }
  return -1;
}

function parseCallArguments(text: string, openParenIdx: number): { closeIdx: number; args: string[] } | null {
  const args: string[] = [];
  let depth = 1;
  let argStart = openParenIdx + 1;
  let quote: string | null = null;
  let inBlockComment = false;

  for (let i = openParenIdx + 1; i < text.length; i++) {
    const ch = text[i];
    const next = text[i + 1];

    if (inBlockComment) {
      if (ch === "*" && next === "/") {
        inBlockComment = false;
        i++;
      }
      continue;
    }

    if (quote !== null) {
      if (ch === "\\") {
        i++;
      } else if (ch === quote) {
        quote = null;
      }
      continue;
    }

    if (ch === "/" && next === "*") {
      inBlockComment = true;
      i++;
      continue;
    }
    if (ch === "/" && next === "/") {
      // Never flatten a call whose arguments contain a line comment.
      return null;
    }
    if (ch === '"' || ch === "'") {
      quote = ch;
      continue;
    }

    if (ch === "(" || ch === "[" || ch === "{") {
      depth++;
    } else if (ch === ")" || ch === "]" || ch === "}") {
      depth--;
      if (depth === 0) {
        if (ch !== ")") return null;
        args.push(text.slice(argStart, i));
        return { closeIdx: i, args };
      }
    } else if (ch === "," && depth === 1) {
      args.push(text.slice(argStart, i));
      argStart = i + 1;
    }
  }

  return null;
}

/**
 * Mechanically collapse Hex-Rays virtual-dispatch boilerplate:
 * `((Ret (__fastcall *)(...))recv->klass->vtable._NN_Name.methodPtr)(a1: recv, a2: x, a3: recv->klass->vtable._NN_Name.method)`
 * into `recv->Name(x)` (or `recv->vtable_NN_unknown(x)` when the slot name is `unknown`).
 * Leaves hoisted `methodPtr` loads and non-standard receiver/MethodInfo calls untouched.
 */
function collapseVtableCalls(text: string): string {
  if (!text.includes("->klass->vtable.")) return text;

  const matches = [...text.matchAll(vtableCallSitePattern)];
  if (matches.length === 0) return text;

  let result = text;
  // Process right-to-left so nested vtable calls inside arguments collapse before their enclosing call.
  for (let m = matches.length - 1; m >= 0; m--) {
    const match = matches[m];
    const arrowIdx = match.index;
    const slot = match[1];
    const name = match[2];
    const callOpenIdx = arrowIdx + match[0].length - 1;

    const recvMatch = vtableReceiverPattern.exec(result.slice(0, arrowIdx));
    if (!recvMatch) continue;
    const recv = recvMatch[1];
    const recvStart = arrowIdx - recv.length;

    let castCloseIdx = recvStart - 1;
    while (castCloseIdx >= 0 && /\s/.test(result[castCloseIdx])) castCloseIdx--;
    if (castCloseIdx < 0 || result[castCloseIdx] !== ")") continue;

    const castOpenIdx = findMatchingOpenParen(result, castCloseIdx);
    if (castOpenIdx < 0) continue;
    if (!vtableCastPattern.test(result.slice(castOpenIdx, castCloseIdx + 1))) continue;

    let outerOpenIdx = castOpenIdx - 1;
    while (outerOpenIdx >= 0 && /\s/.test(result[outerOpenIdx])) outerOpenIdx--;
    if (outerOpenIdx < 0 || result[outerOpenIdx] !== "(") continue;

    const parsed = parseCallArguments(result, callOpenIdx);
    if (!parsed || parsed.args.length < 2) continue;

    const normalizedArgs = parsed.args.map((arg) => arg.replace(/\s*\n\s*/g, " ").trim());
    const firstArg = normalizedArgs[0].replace(syntheticArgLabelPattern, "");
    const lastArg = normalizedArgs[normalizedArgs.length - 1].replace(syntheticArgLabelPattern, "");
    const expectedMethodArg = `${recv}->klass->vtable._${slot}_${name}.method`;

    if (firstArg !== recv || lastArg !== expectedMethodArg) continue;

    const middleArgs = normalizedArgs.slice(1, -1).map((arg) => arg.replace(syntheticArgLabelPattern, ""));
    const displaySlot = name === "unknown" ? `vtable_${slot}_unknown` : name;
    const replacement = `${recv}->${displaySlot}(${middleArgs.join(", ")})`;
    result = result.slice(0, outerOpenIdx) + replacement + result.slice(parsed.closeIdx + 1);
  }

  return result;
}

export function cleanHexRays(
  raw: string,
  resolveString: (id: number) => string | undefined,
  describeConstant: (address: number, kind?: string) => string | null,
  helpers: HexRaysHelpers = emptyHexRaysHelpers,
): string {
  const metadataInit = helpers.metadataInit;
  const gcWriteBarrierGlobalGuard = buildGcWriteBarrierGlobalGuard(helpers.gcWriteBarrierGlobals);
  const nullReferenceCall = buildHelperCallPattern(helpers.nullReference);
  const indexOutOfRangeCall = buildHelperCallPattern(helpers.indexOutOfRange);
  const lines = raw.split("\n");
  const out: string[] = [];
  let i = 0;

  const collectBlock = (startIdx: number): { endIdx: number; text: string } | null => {
    let depth = 0;
    let seenBrace = false;
    const buf: string[] = [];
    for (let j = startIdx; j < lines.length; j++) {
      const line = lines[j];
      buf.push(line);
      for (const ch of line) {
        if (ch === "{") {
          depth++;
          seenBrace = true;
        } else if (ch === "}") {
          depth--;
        }
      }
      if (seenBrace && depth <= 0) {
        return { endIdx: j, text: buf.join("\n") };
      }
      if (!seenBrace && j > startIdx && line.trim().endsWith(";")) {
        return { endIdx: j, text: buf.join("\n") };
      }
    }
    return null;
  };

  while (i < lines.length) {
    const line = lines[i];
    const trimmed = line.trim();

    // 1. One-time IL2CPP metadata init guard: if ( byte_... == 0 ) { <metadataInit>(...); ... byte_... = 1; }
    if (metadataInit) {
      const byteGuard = trimmed.match(/^if\s*\(\s*(byte_[0-9A-Fa-f]+)\s*==\s*0\s*\)$/);
      if (byteGuard) {
        const blk = collectBlock(i + 1);
        if (blk && blk.text.includes(`${byteGuard[1]} = 1;`) && blk.text.includes(metadataInit)) {
          i = blk.endIdx + 1;
          continue;
        }
      }
    }

    // 2. Class cctor init check: if ( ...cctor_finished == 0 ) il2cpp_runtime_class_init(...);
    if (
      /^if\s*\(.*(?:_2\.cctor_finished|\*\(_DWORD \*\)\(.*\+ 224\))\s*==\s*0\s*\)$/.test(trimmed) &&
      i + 1 < lines.length &&
      lines[i + 1].includes("il2cpp_runtime_class_init(")
    ) {
      i += 2;
      continue;
    }

    // 3. GC write-barrier blocks (known GC global or pure hoisted-var write barrier)
    const isKnownGcGlobal = gcWriteBarrierGlobalGuard !== null && gcWriteBarrierGlobalGuard.test(trimmed);
    const isVarGcGuard = !isKnownGcGlobal && gcWriteBarrierVarGuard.test(trimmed);
    if (isKnownGcGlobal || isVarGcGuard) {
      const blk = collectBlock(i + 1);
      if (blk && !hasFollowingElse(lines, blk.endIdx)) {
        const shouldStrip = isKnownGcGlobal
          ? blk.text.includes("_InterlockedCompareExchange64") && blk.text.includes("_m_prefetchw")
          : isPureGcWriteBarrierBlock(blk.text);
        if (shouldStrip) {
          i = blk.endIdx + 1;
          continue;
        }
      }
    }

    // 4. Inline GC write-barrier snippet starting at _m_prefetchw
    if (trimmed.startsWith("_m_prefetchw(")) {
      let j = i + 1;
      let sawCas = false;
      let stripped = false;
      while (j < lines.length && j < i + 12) {
        if (lines[j].includes("_InterlockedCompareExchange64")) sawCas = true;
        if (lines[j].includes("while (") && sawCas) {
          while (j < lines.length && !lines[j].trim().endsWith(";")) j++;
          i = j + 1;
          stripped = true;
          break;
        }
        j++;
      }
      if (stripped) {
        const prev = out.at(-1)?.trim();
        if (prev === "do" || prev === "do {") {
          out.pop();
        } else if (prev === "{" && out.at(-2)?.trim() === "do") {
          out.pop();
          out.pop();
        }
        continue;
      }
    }

    let cleaned = line
      .replace(/,\s*method:\s*nullptr\)/g, ")")
      .replace(/\(\s*method:\s*nullptr\)/g, "()");
    if (nullReferenceCall) cleaned = cleaned.replace(nullReferenceCall, "/* throw NullRef */;");
    if (indexOutOfRangeCall) cleaned = cleaned.replace(indexOutOfRangeCall, "/* throw IndexOutOfRange */;");
    cleaned = cleaned
      .replace(stringLiteralPattern, (full, idStr) => {
        const val = resolveString(Number(idStr));
        return val !== undefined ? `${full} /* ${JSON.stringify(val)} */` : full;
      })
      .replace(dataSymbolPattern, (full, kind: string, hex: string) => {
        const desc = describeConstant(Number.parseInt(hex, 16), kind.toLowerCase());
        return desc ? `${full} /* ${desc} */` : full;
      });

    out.push(annotateLanePacking(annotateIndirectThunks(cleaned)));
    i++;
  }

  const compacted = stripDeclarationPreamble(out);
  return collapseVtableCalls(compacted.join("\n")).replace(/\n{3,}/g, "\n\n").trim();
}

export function annotateDisassembly(text: string, resolveString: (id: number) => string | undefined): string {
  return text.replace(stringLiteralPattern, (match, id: string) => {
    const value = resolveString(Number(id));
    return value === undefined ? match : `${match} ; ${JSON.stringify(value)}`;
  });
}
