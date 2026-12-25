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
  gsDxbc?: string | null;
  gsParams?: Record<string, unknown> | null;
  hsDxbc?: string | null;
  hsParams?: Record<string, unknown> | null;
  dsDxbc?: string | null;
  dsParams?: Record<string, unknown> | null;
}

export interface ShaderStateValue {
  val: number;
  name?: string;
}

export interface ShaderContractBlendState {
  srcBlend?: ShaderStateValue;
  destBlend?: ShaderStateValue;
  srcBlendAlpha?: ShaderStateValue;
  destBlendAlpha?: ShaderStateValue;
  blendOp?: ShaderStateValue;
  blendOpAlpha?: ShaderStateValue;
  colorMask?: ShaderStateValue;
}

export interface ShaderContractStencilState {
  ref?: ShaderStateValue;
  readMask?: ShaderStateValue;
  writeMask?: ShaderStateValue;
  comp?: ShaderStateValue;
  pass?: ShaderStateValue;
  fail?: ShaderStateValue;
  zFail?: ShaderStateValue;
}

export interface ShaderContractPassState {
  cull?: ShaderStateValue;
  zWrite?: ShaderStateValue;
  zTest?: ShaderStateValue;
  blend?: ShaderContractBlendState;
  offsetFactor?: ShaderStateValue;
  offsetUnits?: ShaderStateValue;
  alphaToMask?: ShaderStateValue;
  stencil?: ShaderContractStencilState;
}

export type ShaderContractPass =
  | { index: number; type: "GrabPass"; textureName: string; variants: [] }
  | { index: number; type: "UsePass"; useName: string; variants: [] }
  | {
    index: number;
    type: "Normal";
    name: string;
    tags: Record<string, string>;
    state?: ShaderContractPassState;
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
  subShaderTags?: Record<string, string>;
  properties: Array<{ name: string; type: number; def: number[] }>;
  passes: ShaderContractPass[];
}

export interface PreparedShaderBundle {
  kind: "shader";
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

// --- Compute Shader Extraction & Contract Types ---

const computeBufferFieldSchema = z.object({
  name: z.string(),
  offset: z.number().int(),
  reg: z.string().optional(),
  compOffset: z.number().int().optional(),
  rows: z.number().int(),
  cols: z.number().int(),
  arraySize: z.number().int(),
  type: z.number().int().default(0),
});

const computeMatrixFieldSchema = z.object({
  name: z.string(),
  offset: z.number().int(),
  reg: z.string().optional(),
  rows: z.number().int(),
  cols: z.number().int(),
  arraySize: z.number().int(),
  type: z.number().int().default(0),
});

const computeConstantBufferSchema = z.object({
  name: z.string(),
  size: z.number().int(),
  fields: z.array(computeBufferFieldSchema).default([]),
  matrices: z.array(computeMatrixFieldSchema).default([]),
});

const computeCbBindingSchema = z.object({
  name: z.string(),
  cbSlot: z.number().int(),
});

const computeResourceBindingSchema = z.object({
  name: z.string(),
  bindPoint: z.number().int(),
  samplerBindPoint: z.number().int(),
  texDimension: z.number().int(),
});

const computeBuiltinSamplerSchema = z.object({
  sampler: z.number().int(),
  bindPoint: z.number().int(),
  name: z.string(),
});

const computeKernelParamsSchema = z.object({
  cbBindings: z.array(computeCbBindingSchema).default([]),
  constantBuffers: z.array(computeConstantBufferSchema).default([]),
  textures: z.array(computeResourceBindingSchema).default([]),
  builtinSamplers: z.array(computeBuiltinSamplerSchema).default([]),
  inBuffers: z.array(computeResourceBindingSchema).default([]),
  outBuffers: z.array(computeResourceBindingSchema).default([]),
});

const computeVariantMetaSchema = z.object({
  tag: z.string(),
  keywords: z.array(z.string()).default([]),
  threadGroupSize: z.array(z.number().int()),
  requirements: z.number().default(0),
  dxbcFile: z.string(),
  hlslFile: z.string(),
  dxbcBytes: z.number().int(),
  params: computeKernelParamsSchema,
});

const computeKernelMetaSchema = z.object({
  index: z.number().int(),
  name: z.string(),
  globalKeywords: z.array(z.string()).default([]),
  localKeywords: z.array(z.string()).default([]),
  dynamicKeywords: z.array(z.string()).default([]),
  variants: z.array(computeVariantMetaSchema),
});

export const computeExtractMetaSchema = z.object({
  name: z.string(),
  slug: z.string(),
  guid: z.string().nullable().optional(),
  assetPath: z.string().nullable().optional(),
  sourceSha256: z.string(),
  kernels: z.array(computeKernelMetaSchema),
});

export type ComputeKernelParams = z.infer<typeof computeKernelParamsSchema>;
export type ComputeExtractMeta = z.infer<typeof computeExtractMetaSchema>;

export interface ComputeContractKernel {
  name: string;
  tag: string;
  keywords: string[];
  csDxbc: string;
  csParams: Record<string, unknown>;
  dispatch?: number[];
}

export interface ComputeContract {
  name: string;
  kernels: ComputeContractKernel[];
}

export interface PreparedComputeBundle {
  kind: "compute";
  shaderName: string;
  slug: string;
  architecture: "compute-shader";
  sourceSha256: string;
  guid: string | null;
  assetPath: string | null;
  scaffoldText: string;
  contextMarkdown: string;
  contract: ComputeContract;
  contractVariantCount: number;
  origHlslByKey: ReadonlyMap<string, string>;
  kernelIndexByName: ReadonlyMap<string, number>;
}

export type PreparedBundle = PreparedShaderBundle | PreparedComputeBundle;
