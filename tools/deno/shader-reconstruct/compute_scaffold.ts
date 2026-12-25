import type { ComputeExtractMeta, ComputeKernelParams } from "./types.ts";

interface MergedField {
  name: string;
  offset: number;
  rows: number;
  cols: number;
  arraySize: number;
  type: number;
  isMatrix: boolean;
}

function formatScalarType(type: number): string {
  switch (type) {
    case 1:
      return "int";
    case 2:
      return "bool";
    case 3:
      return "half";
    case 4:
      return "min16int";
    case 5:
      return "uint";
    default:
      return "float";
  }
}

function formatFieldType(f: MergedField): string {
  const base = formatScalarType(f.type);
  if (f.isMatrix || (f.rows > 1 && f.cols > 1)) {
    return `${base}${f.rows}x${f.cols}`;
  }
  const width = Math.max(1, Math.min(4, f.cols));
  return width === 1 ? base : `${base}${width}`;
}

function formatTexDecl(name: string, dim: number, isUav: boolean): string {
  if (isUav) {
    switch (dim) {
      case -1:
        return `RWStructuredBuffer<uint> ${name}; // verify element type (uint/float/struct) from HLSL`;
      case 1:
        return `RWTexture1D<float4> ${name};`;
      case 2:
        return `RWTexture2D<float4> ${name};`;
      case 3:
        return `RWTexture3D<float4> ${name};`;
      case 5:
        return `RWTexture2DArray<float4> ${name};`;
      default:
        return `RWTexture2D<float4> ${name}; // dim=${dim}`;
    }
  }
  switch (dim) {
    case -1:
      return `StructuredBuffer<uint> ${name}; // verify element type (uint/float/struct) from HLSL`;
    case 1:
      return `Texture1D<float4> ${name};`;
    case 2:
      return `Texture2D<float4> ${name};`;
    case 3:
      return `Texture3D<float4> ${name};`;
    case 4:
      return `TextureCube<float4> ${name};`;
    case 5:
      return `Texture2DArray<float4> ${name};`;
    case 6:
      return `TextureCubeArray<float4> ${name};`;
    default:
      return `Texture2D<float4> ${name}; // dim=${dim}`;
  }
}

export function generateComputeScaffold(meta: ComputeExtractMeta): string {
  const lines: string[] = [];

  for (const kernel of meta.kernels) {
    lines.push(`#pragma kernel ${kernel.name}`);
  }

  const allGlobalKws = new Set<string>();
  const allLocalKws = new Set<string>();
  for (const kernel of meta.kernels) {
    for (const kw of kernel.globalKeywords) allGlobalKws.add(kw);
    for (const kw of kernel.localKeywords) allLocalKws.add(kw);
    for (const v of kernel.variants) {
      for (const kw of v.keywords) {
        if (!allGlobalKws.has(kw) && !allLocalKws.has(kw)) {
          allLocalKws.add(kw);
        }
      }
    }
  }
  for (const kw of [...allGlobalKws].sort()) {
    lines.push(`#pragma multi_compile __ ${kw}`);
  }
  for (const kw of [...allLocalKws].sort()) {
    lines.push(`#pragma multi_compile_local __ ${kw}`);
  }

  lines.push("");
  lines.push('#include "HLSLSupport.cginc"');
  lines.push("");

  // Collect union of constant buffers, textures, samplers, inBuffers, and outBuffers across all kernels.
  const cbsByName = new Map<string, Map<string, MergedField>>();
  const textures = new Map<string, { dim: number; hasPairedSampler: boolean }>();
  const builtinSamplers = new Set<string>();
  const inBuffers = new Map<string, number>();
  const outBuffers = new Map<string, number>();

  const ingestParams = (p: ComputeKernelParams) => {
    for (const cb of p.constantBuffers) {
      let fieldMap = cbsByName.get(cb.name);
      if (!fieldMap) {
        fieldMap = new Map<string, MergedField>();
        cbsByName.set(cb.name, fieldMap);
      }
      for (const f of cb.fields) {
        if (!fieldMap.has(f.name)) {
          fieldMap.set(f.name, {
            name: f.name,
            offset: f.offset,
            rows: f.rows,
            cols: f.cols,
            arraySize: f.arraySize,
            type: f.type,
            isMatrix: false,
          });
        }
      }
      for (const m of cb.matrices) {
        if (!fieldMap.has(m.name)) {
          fieldMap.set(m.name, {
            name: m.name,
            offset: m.offset,
            rows: m.rows,
            cols: m.cols,
            arraySize: m.arraySize,
            type: m.type,
            isMatrix: true,
          });
        }
      }
    }

    for (const t of p.textures) {
      const prev = textures.get(t.name);
      textures.set(t.name, {
        dim: prev?.dim ?? t.texDimension,
        hasPairedSampler: (prev?.hasPairedSampler ?? false) || t.samplerBindPoint >= 0,
      });
    }
    for (const bs of p.builtinSamplers) {
      if (bs.name) builtinSamplers.add(bs.name);
    }
    for (const b of p.inBuffers) {
      if (!inBuffers.has(b.name)) inBuffers.set(b.name, b.texDimension);
    }
    for (const u of p.outBuffers) {
      if (!outBuffers.has(u.name)) outBuffers.set(u.name, u.texDimension);
    }
  };

  for (const kernel of meta.kernels) {
    for (const v of kernel.variants) {
      ingestParams(v.params);
    }
  }

  for (const [cbName, fieldMap] of cbsByName.entries()) {
    const fields = [...fieldMap.values()].sort((a, b) => a.offset - b.offset || a.name.localeCompare(b.name));
    if (fields.length === 0) continue;
    lines.push(`CBUFFER_START(${cbName})`);
    for (const f of fields) {
      const arr = f.arraySize > 0 ? `[${f.arraySize}]` : "";
      lines.push(`    ${formatFieldType(f)} ${f.name}${arr};`);
    }
    lines.push("CBUFFER_END");
    lines.push("");
  }

  if (textures.size > 0 || builtinSamplers.size > 0) {
    for (const [name, info] of textures.entries()) {
      lines.push(formatTexDecl(name, info.dim, false));
      if (info.hasPairedSampler) {
        lines.push(`SamplerState sampler${name};`);
      }
    }
    for (const sName of [...builtinSamplers].sort()) {
      lines.push(`SamplerState ${sName};`);
    }
    lines.push("");
  }

  if (inBuffers.size > 0) {
    for (const [name, dim] of inBuffers.entries()) {
      lines.push(formatTexDecl(name, dim, false));
    }
    lines.push("");
  }

  if (outBuffers.size > 0) {
    for (const [name, dim] of outBuffers.entries()) {
      lines.push(formatTexDecl(name, dim, true));
    }
    lines.push("");
  }

  for (const kernel of meta.kernels) {
    const baseVariant = kernel.variants.find((v) => v.tag === "base") ?? kernel.variants[0];
    const [tx = 1, ty = 1, tz = 1] = baseVariant?.threadGroupSize ?? [1, 1, 1];
    lines.push(`[numthreads(${tx}, ${ty}, ${tz})]`);
    lines.push(
      `void ${kernel.name}(uint3 dispatchThreadId : SV_DispatchThreadID, uint3 groupThreadId : SV_GroupThreadID, uint3 groupId : SV_GroupID, uint groupIndex : SV_GroupIndex)`,
    );
    lines.push("{");
    lines.push("    // TODO: reconstruct kernel body from context.md");
    lines.push("}");
    lines.push("");
  }

  return `${lines.join("\n").trimEnd()}\n`;
}
