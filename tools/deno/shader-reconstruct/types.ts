export const ENGINE_STANDARD_KEYWORDS = new Set([
  "FOG_LINEAR",
  "FOG_EXP",
  "FOG_EXP2",
  "INSTANCING_ON",
  "DOTS_INSTANCING_ON",
  "PROCEDURAL_INSTANCING_ON",
  "STEREO_INSTANCING_ON",
  "UNITY_SINGLE_PASS_STEREO",
  "STEREO_MULTIVIEW_ON",
  "STEREO_CUBEMAP_RENDER_ON",
  "LIGHTMAP_ON",
  "DIRLIGHTMAP_COMBINED",
  "LIGHTMAP_SHADOW_MIXING",
  "DYNAMICLIGHTMAP_ON",
  "LIGHTPROBE_SH",
  "SHADOWS_SHADOWMASK",
  "UNITY_HDR_ON",
  "UNITY_SPECCUBE_BOX_PROJECTION",
  "UNITY_SPECCUBE_BLENDING",
  "UNITY_ENABLE_REFLECTION_BUFFERS",
  "UNITY_USE_DITHER_MASK_FOR_ALPHABLENDED_SHADOWS",
  "UNITY_PBS_USE_BRDF1",
  "UNITY_PBS_USE_BRDF2",
  "UNITY_PBS_USE_BRDF3",
  "UNITY_NO_FULL_STANDARD_SHADER",
  "UNITY_LIGHT_PROBE_PROXY_VOLUME",
  "EDITOR_VISUALIZATION",
  "META_PASS",
  "DIRECTIONAL",
  "DIRECTIONAL_COOKIE",
  "POINT",
  "POINT_COOKIE",
  "SPOT",
  "SHADOWS_SCREEN",
  "SHADOWS_DEPTH",
  "SHADOWS_CUBE",
  "SHADOWS_SOFT",
  "SHADOWS_NATIVE",
  "SHADOWS_SPLIT_SPHERES",
  "SHADOWS_SINGLE_CASCADE",
  "VERTEXLIGHT_ON",
  "POINT_LIGHT_COOKIES",
  "_MAIN_LIGHT_SHADOWS",
  "_MAIN_LIGHT_SHADOWS_CASCADE",
  "_MAIN_LIGHT_SHADOWS_SCREEN",
  "_ADDITIONAL_LIGHTS",
  "_ADDITIONAL_LIGHTS_VERTEX",
  "_ADDITIONAL_LIGHT_SHADOWS",
  "_SHADOWS_SOFT",
  "_SAMPLE_GI",
  "_SCREEN_SPACE_OCCLUSION",
  "_MIXED_LIGHTING_SUBTRACTIVE",
  "_CASTING_PUNCTUAL_LIGHT_SHADOW",
  "_FORWARD_PLUS",
  "_CLUSTER_LIGHT_LOOP",
  "_LIGHT_LAYERS",
  "_LIGHT_COOKIES",
  "DEBUG_DISPLAY",
  "_DBUFFER_MRT1",
  "_DBUFFER_MRT2",
  "_DBUFFER_MRT3",
]);

export interface SerializedFloatValue {
  m_Name?: string;
  m_Value?: number;
}

export interface RtBlendState {
  m_BlendOp?: SerializedFloatValue;
  m_BlendOpAlpha?: SerializedFloatValue;
  m_ColMask?: SerializedFloatValue;
  m_DestinationBlend?: SerializedFloatValue;
  m_DestinationBlendAlpha?: SerializedFloatValue;
  m_SourceBlend?: SerializedFloatValue;
  m_SourceBlendAlpha?: SerializedFloatValue;
}

export interface StencilOpState {
  m_Comp?: SerializedFloatValue;
  m_Fail?: SerializedFloatValue;
  m_Pass?: SerializedFloatValue;
  m_ZFail?: SerializedFloatValue;
}

export interface ShaderPropertyMeta {
  name: string;
  desc: string;
  type: number;
  flags: number;
  def: number[];
  defTex?: { m_DefaultName?: string; m_TexDim?: number } | null;
  attributes?: string[] | null;
}

export interface ShaderVariantMeta {
  stage: string;
  tag: string;
  blobIndex: number;
  globalKeywords: string[];
  localKeywords: string[];
  dxbcFile: string;
  hlslFile: string;
  dxbcBytes: number;
  params: Record<string, unknown>;
}

export interface ShaderPassMeta {
  index: number;
  name: string;
  type?: number | null;
  tags?: Record<string, string> | null;
  cull?: SerializedFloatValue | null;
  zWrite?: SerializedFloatValue | null;
  zTest?: SerializedFloatValue | null;
  rtBlend0?: RtBlendState | null;
  alphaToMask?: SerializedFloatValue | null;
  keywords: string[];
  coOccurringKeywords: string[][];
  vpCount: number;
  fpCount: number;
  variants: ShaderVariantMeta[];
  useName?: string | null;
  textureName?: string | null;
  offsetFactor?: SerializedFloatValue | null;
  offsetUnits?: SerializedFloatValue | null;
  stencilRef?: SerializedFloatValue | null;
  stencilReadMask?: SerializedFloatValue | null;
  stencilWriteMask?: SerializedFloatValue | null;
  stencilOp?: StencilOpState | null;
}

export interface ShaderExtractMeta {
  name: string;
  fallback: string;
  props: ShaderPropertyMeta[];
  passes: ShaderPassMeta[];
  customEditor?: string | null;
  subShaderLod?: number | null;
  subShaderTags?: Record<string, string> | null;
  sourceSha256?: string | null;
  guid?: string | null;
  assetPath?: string | null;
}

export interface ShaderContract {
  name: string;
  slug: string;
  architecture: string;
  customEditor: string;
  fallback: string;
  properties: Array<{ name: string; type: number; def: number[] }>;
  passes: Array<Record<string, unknown>>;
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
}
