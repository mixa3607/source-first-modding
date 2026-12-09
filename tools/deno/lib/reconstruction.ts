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

export interface ModelSelection {
  providerId: string;
  modelId: string;
  variant?: string;
}

export function parseModelRef(model: string): ModelSelection {
  if (model !== model.trim() || /\s/.test(model)) {
    throw new Error(`Model must not contain whitespace, got '${model}'`);
  }
  const hash = model.lastIndexOf("#");
  const base = hash >= 0 ? model.slice(0, hash) : model;
  const variant = hash >= 0 ? model.slice(hash + 1) : undefined;
  const slash = base.indexOf("/");
  if (slash <= 0 || slash === base.length - 1) {
    throw new Error(`Model must use provider/model or provider/model#variant, got '${model}'`);
  }
  if (variant === "") throw new Error(`Model variant is empty in '${model}'`);
  return { providerId: base.slice(0, slash), modelId: base.slice(slash + 1), variant };
}
