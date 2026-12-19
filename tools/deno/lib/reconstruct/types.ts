import { z } from "zod";

const identifierPattern = /^[A-Za-z_][A-Za-z0-9_]*$/;

export function splitTopLevel(text: string, delimiters: string): string[] {
  const parts: string[] = [];
  let depth = 0;
  let start = 0;
  for (let i = 0; i < text.length; i++) {
    const ch = text[i];
    if (ch === "<") {
      depth++;
    } else if (ch === ">") {
      if (depth > 0) depth--;
    } else if (depth === 0 && delimiters.includes(ch)) {
      parts.push(text.slice(start, i));
      start = i + 1;
    }
  }
  parts.push(text.slice(start));
  return parts;
}

export function stripGenericArguments(name: string): string {
  let out = "";
  let depth = 0;
  for (let i = 0; i < name.length; i++) {
    const ch = name[i];
    if (ch === "<") {
      depth++;
    } else if (ch === ">") {
      if (depth > 0) depth--;
      else out += ch;
    } else if (depth === 0) {
      out += ch;
    }
  }
  return out.replace(/`\d+/g, "");
}

function isValidTypeSegment(segment: string): boolean {
  const open = segment.indexOf("<");
  if (open === -1) return identifierPattern.test(segment);
  if (!segment.endsWith(">")) return false;
  const head = segment.slice(0, open);
  if (!identifierPattern.test(head)) return false;

  const inner = segment.slice(open + 1, -1);
  if (inner.trim().length === 0) return false;
  let depth = 0;
  for (const ch of inner) {
    if (ch === "<") depth++;
    else if (ch === ">") {
      depth--;
      if (depth < 0) return false;
    }
  }
  if (depth !== 0) return false;
  return splitTopLevel(inner, ",").every((arg) => isValidFullType(arg.trim()));
}

export function isValidFullType(fullType: string): boolean {
  if (fullType.length === 0) return false;
  let depth = 0;
  for (const ch of fullType) {
    if (ch === "<") depth++;
    else if (ch === ">") {
      depth--;
      if (depth < 0) return false;
    }
  }
  if (depth !== 0) return false;
  return splitTopLevel(fullType, ".").every(isValidTypeSegment);
}

export const fullTypeName = z.string().trim().refine(
  isValidFullType,
  "Expected a fully-qualified Assembly-CSharp type",
);

export function parseFullType(fullType: string): string[] {
  if (!isValidFullType(fullType)) {
    throw new Error(`Expected a fully-qualified Assembly-CSharp type, got '${fullType}'`);
  }
  return splitTopLevel(fullType, ".");
}

export function* splitTypeCandidates(fullType: string): Generator<{ namespace: string; name: string }> {
  const dots: number[] = [];
  let depth = 0;
  for (let i = 0; i < fullType.length; i++) {
    const ch = fullType[i];
    if (ch === "<") depth++;
    else if (ch === ">" && depth > 0) depth--;
    else if (ch === "." && depth === 0) dots.push(i);
  }
  for (let idx = dots.length - 1; idx >= 0; idx--) {
    const dot = dots[idx];
    yield { namespace: fullType.slice(0, dot), name: fullType.slice(dot + 1) };
  }
  yield { namespace: "", name: fullType };
}
