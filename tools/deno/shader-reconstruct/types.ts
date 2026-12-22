import { z } from "zod";

const serializedFloatValueSchema = z.object({
  m_Name: z.string().optional(),
  m_Value: z.number().optional(),
});

const rtBlendStateSchema = z.object({
  m_BlendOp: serializedFloatValueSchema.optional(),
  m_BlendOpAlpha: serializedFloatValueSchema.optional(),
  m_ColMask: serializedFloatValueSchema.optional(),
  m_DestinationBlend: serializedFloatValueSchema.optional(),
  m_DestinationBlendAlpha: serializedFloatValueSchema.optional(),
  m_SourceBlend: serializedFloatValueSchema.optional(),
  m_SourceBlendAlpha: serializedFloatValueSchema.optional(),
});

const stencilOpStateSchema = z.object({
  m_Comp: serializedFloatValueSchema.optional(),
  m_Fail: serializedFloatValueSchema.optional(),
  m_Pass: serializedFloatValueSchema.optional(),
  m_ZFail: serializedFloatValueSchema.optional(),
});

const shaderPropertyMetaSchema = z.object({
  name: z.string(),
  desc: z.string(),
  type: z.number(),
  flags: z.number(),
  def: z.array(z.number()),
  defTex: z.object({
    m_DefaultName: z.string().optional(),
    m_TexDim: z.number().optional(),
  }).nullable().optional(),
  attributes: z.array(z.string()).nullable().optional(),
});

const shaderVariantMetaSchema = z.object({
  stage: z.string(),
  tag: z.string(),
  blobIndex: z.number(),
  globalKeywords: z.array(z.string()),
  localKeywords: z.array(z.string()),
  customKeywords: z.array(z.string()).default([]),
  dxbcFile: z.string(),
  hlslFile: z.string(),
  dxbcBytes: z.number(),
  params: z.record(z.string(), z.unknown()),
});

const shaderPassMetaSchema = z.object({
  index: z.number(),
  name: z.string(),
  type: z.number().nullable().optional(),
  tags: z.record(z.string(), z.string()).nullable().optional(),
  cull: serializedFloatValueSchema.nullable().optional(),
  zWrite: serializedFloatValueSchema.nullable().optional(),
  zTest: serializedFloatValueSchema.nullable().optional(),
  rtBlend0: rtBlendStateSchema.nullable().optional(),
  alphaToMask: serializedFloatValueSchema.nullable().optional(),
  keywords: z.array(z.string()),
  coOccurringKeywords: z.array(z.array(z.string())),
  vpCount: z.number(),
  fpCount: z.number(),
  variants: z.array(shaderVariantMetaSchema),
  useName: z.string().nullable().optional(),
  textureName: z.string().nullable().optional(),
  offsetFactor: serializedFloatValueSchema.nullable().optional(),
  offsetUnits: serializedFloatValueSchema.nullable().optional(),
  stencilRef: serializedFloatValueSchema.nullable().optional(),
  stencilReadMask: serializedFloatValueSchema.nullable().optional(),
  stencilWriteMask: serializedFloatValueSchema.nullable().optional(),
  stencilOp: stencilOpStateSchema.nullable().optional(),
});

export const shaderExtractMetaSchema = z.object({
  name: z.string(),
  fallback: z.string(),
  props: z.array(shaderPropertyMetaSchema),
  passes: z.array(shaderPassMetaSchema),
  customEditor: z.string().nullable().optional(),
  subShaderLod: z.number().nullable().optional(),
  subShaderTags: z.record(z.string(), z.string()).nullable().optional(),
  sourceSha256: z.string().nullable().optional(),
  guid: z.string().nullable().optional(),
  assetPath: z.string().nullable().optional(),
});

export type SerializedFloatValue = z.infer<typeof serializedFloatValueSchema>;
export type ShaderPropertyMeta = z.infer<typeof shaderPropertyMetaSchema>;
export type ShaderVariantMeta = z.infer<typeof shaderVariantMetaSchema>;
export type ShaderPassMeta = z.infer<typeof shaderPassMetaSchema>;
export type ShaderExtractMeta = z.infer<typeof shaderExtractMetaSchema>;

export interface ShaderContractVariant {
  tag: string;
  keywords: string[];
  vsDxbc: string;
  psDxbc: string;
  vsParams: Record<string, unknown>;
  psParams: Record<string, unknown>;
}

export type ShaderContractPass =
  | { index: number; type: "GrabPass"; textureName: string; variants: [] }
  | { index: number; type: "UsePass"; useName: string; variants: [] }
  | {
    index: number;
    type: "Normal";
    name: string;
    tags: Record<string, string>;
    customKeywords: string[];
    engineKeywords: string[];
    variants: ShaderContractVariant[];
  };

export interface ShaderContract {
  name: string;
  slug: string;
  architecture: string;
  customEditor: string;
  fallback: string;
  properties: Array<{ name: string; type: number; def: number[] }>;
  passes: ShaderContractPass[];
}

export interface PreparedShaderBundle {
  shaderName: string;
  slug: string;
  architecture: string;
  sourceSha256: string;
  guid: string | null;
  assetPath: string | null;
  scaffoldText: string;
  contextMarkdown: string;
  contract: ShaderContract;
  contractVariantCount: number;
  origHlslByKey: ReadonlyMap<string, string>;
}
