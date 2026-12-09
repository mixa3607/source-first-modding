import { NtExecutable } from "pe-library";

const IMAGE_SCN_MEM_WRITE = 0x8000_0000;
const hexAddressPattern = /^(?:0x[\da-f]{1,16}|(?=.*\d)[\da-f]{5,16})$/i;

export function formatAddress(address: number): string {
  return `0x${address.toString(16)}`;
}

export function isAddress(input: string): boolean {
  return hexAddressPattern.test(input);
}

export async function readGameImage(path: string) {
  const image = NtExecutable.from(await Deno.readFile(path), { ignoreCert: true });
  const base = image.getImageBase();
  const end = base + image.newHeader.optionalHeader.sizeOfImage;
  const readOnlySections = image.getAllSections().filter(({ info }) =>
    (info.characteristics & IMAGE_SCN_MEM_WRITE) === 0
  );

  function parseAddress(input: string): number {
    if (!hexAddressPattern.test(input)) throw new Error(`Invalid hex address: ${input}`);
    const value = Number.parseInt(input, 16);
    if (!Number.isSafeInteger(value)) throw new Error(`Address outside GameAssembly.dll: ${input}`);
    const address = value < base ? base + value : value;
    if (address >= end) throw new Error(`Address outside GameAssembly.dll: ${input}`);
    return address;
  }

  function describeConstant(address: number, kind?: string): string | null {
    const rva = address - base;
    const normalizedKind = kind?.toLowerCase();
    const requested = constantWidth(normalizedKind);
    const exactWidth = normalizedKind === "byte" || normalizedKind === "word" || normalizedKind === "dword" ||
      normalizedKind === "flt" || normalizedKind === "qword" || normalizedKind === "dbl";
    for (const { info, data } of readOnlySections) {
      const offset = rva - info.virtualAddress;
      if (!data || offset < 0 || offset >= info.virtualSize || offset >= data.byteLength) continue;
      const available = Math.min(info.virtualSize - offset, data.byteLength - offset);
      if (exactWidth && available < requested) return null;
      return describeTypedValue(new DataView(data, offset, Math.min(requested, available)), normalizedKind);
    }
    return null;
  }

  return { base, end, isAddress, parseAddress, describeConstant };
}

function constantWidth(kind?: string): number {
  switch (kind) {
    case "byte":
      return 1;
    case "word":
      return 2;
    case "dword":
    case "flt":
      return 4;
    case "qword":
    case "dbl":
      return 8;
    default:
      return 16;
  }
}

function formatFloatLiteral(number: number): string {
  return Number.isInteger(number) ? `${number}.0f` : `${Number(number.toPrecision(9))}f`;
}

function formatLikelyFloat32(number: number): string | null {
  if (!Number.isFinite(number)) return null;
  if (Object.is(number, -0)) return null;
  if (number !== 0 && (Math.abs(number) < 1e-6 || Math.abs(number) > 1e9)) return null;
  return formatFloatLiteral(number);
}

export function describeTypedValue(value: DataView, kind?: string): string {
  const normalizedKind = kind?.toLowerCase();
  if (normalizedKind === "byte") return `uint8(${value.getUint8(0)})`;
  if (normalizedKind === "word") return `uint16(${value.getUint16(0, true)})`;

  if (normalizedKind === "flt") {
    const f = value.getFloat32(0, true);
    if (Number.isFinite(f)) return `float(${formatFloatLiteral(f)})`;
    return `uint32(${formatAddress(value.getUint32(0, true))})`;
  }

  if (normalizedKind === "dword") {
    const u32 = value.getUint32(0, true);
    const i32 = value.getInt32(0, true);
    if (i32 >= 0 && i32 < 0x10000) return `int(${i32})`;
    const floatText = formatLikelyFloat32(value.getFloat32(0, true));
    if (floatText !== null) return `float(${floatText})`;
    return `uint32(${formatAddress(u32)})`;
  }

  if (normalizedKind === "dbl") {
    const d = value.getFloat64(0, true);
    if (Number.isFinite(d)) return `double(${Number(d.toPrecision(12))})`;
    return `uint64(0x${value.getBigUint64(0, true).toString(16)})`;
  }

  if (normalizedKind === "qword") {
    const d = value.getFloat64(0, true);
    if (Number.isFinite(d) && !Object.is(d, -0) && Math.abs(d) > 1e-12 && Math.abs(d) < 1e12) {
      return `double(${Number(d.toPrecision(12))})`;
    }
    const u64 = value.getBigUint64(0, true);
    return u64 <= 0xffffn ? `uint64(${u64})` : `uint64(0x${u64.toString(16)})`;
  }

  if (value.byteLength >= 16) {
    const floats = [0, 1, 2, 3].map((index) => formatLikelyFloat32(value.getFloat32(index * 4, true)));
    if (floats.every((float) => float !== null)) {
      const [a, b, c, d] = floats;
      if (a === b && a === c && a === d) return `float(${a})`;
      const nonZero = floats.filter((float) => float !== "0.0f").length;
      if (nonZero === 1 && a !== "0.0f") return `float(${a})`;
      if (nonZero <= 3 && d === "0.0f") return `float3(${a}, ${b}, ${c})`;
      return `float4(${a}, ${b}, ${c}, ${d})`;
    }
  }

  if (value.byteLength >= 8) {
    const double = value.getFloat64(0, true);
    if (Number.isFinite(double) && !Object.is(double, -0) && Math.abs(double) > 1e-12 && Math.abs(double) < 1e12) {
      return `double(${Number(double.toPrecision(12))})`;
    }
  }

  if (value.byteLength >= 4) {
    const integer = value.getInt32(0, true);
    if (integer >= 0 && integer < 0x10000) return `int(${integer})`;
    if (value.byteLength < 16) {
      const floatText = formatLikelyFloat32(value.getFloat32(0, true));
      if (floatText !== null) return `float(${floatText})`;
    }
    return `uint32(${formatAddress(value.getUint32(0, true))})`;
  }

  if (value.byteLength >= 2) return `uint16(${value.getUint16(0, true)})`;
  return `uint8(${value.getUint8(0)})`;
}
