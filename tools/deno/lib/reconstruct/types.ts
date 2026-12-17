import { z } from "zod";

const genericParams = "(?:<[A-Za-z_][A-Za-z0-9_]*(?:\\s*,\\s*[A-Za-z_][A-Za-z0-9_]*)*>)?";
const typeSegment = `[A-Za-z_][A-Za-z0-9_]*${genericParams}`;
const fullTypePattern = new RegExp(`^${typeSegment}(?:\\.${typeSegment})*$`);

export const fullTypeName = z.string().trim().regex(
  fullTypePattern,
  "Expected a fully-qualified Assembly-CSharp type",
);

export function parseFullType(fullType: string): string[] {
  if (!fullTypePattern.test(fullType)) {
    throw new Error(`Expected a fully-qualified Assembly-CSharp type, got '${fullType}'`);
  }
  return fullType.split(".");
}

export function* splitTypeCandidates(fullType: string): Generator<{ namespace: string; name: string }> {
  for (let dot = fullType.lastIndexOf(".");; dot = dot > 0 ? fullType.lastIndexOf(".", dot - 1) : -1) {
    yield {
      namespace: dot === -1 ? "" : fullType.slice(0, dot),
      name: dot === -1 ? fullType : fullType.slice(dot + 1),
    };
    if (dot === -1) return;
  }
}
