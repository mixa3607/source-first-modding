import { NtExecutable } from "pe-library";

const IMAGE_SCN_MEM_WRITE = 0x8000_0000;
const IMAGE_DIRECTORY_ENTRY_EXCEPTION = 3;
const UNW_FLAG_EHANDLER = 0x01;
const UNW_FLAG_UHANDLER = 0x02;
const UNW_FLAG_CHAININFO = 0x04;
const FH4_COMPRESSED_LENGTH = [1, 2, 1, 3, 1, 2, 1, 4, 1, 2, 1, 3, 1, 2, 1, 5];
const FH4_COMPRESSED_SHIFT = [25, 18, 25, 11, 25, 18, 25, 4, 25, 18, 25, 11, 25, 18, 25, 0];
const hexAddressPattern = /^(?:0x[\da-f]{1,16}|(?=.*\d)[\da-f]{8,16})$/i;

export function formatAddress(address: number): string {
  return `0x${address.toString(16)}`;
}

export function isAddress(input: string): boolean {
  return hexAddressPattern.test(input);
}

export interface CatchFuncletInfo {
  address: number;
  continuations: number[];
}

export async function readGameImage(path: string) {
  const image = NtExecutable.from(await Deno.readFile(path), { ignoreCert: true });
  const base = image.getImageBase();
  const end = base + image.newHeader.optionalHeader.sizeOfImage;
  const allSections = image.getAllSections();
  const readOnlySections = allSections.filter(({ info }) => (info.characteristics & IMAGE_SCN_MEM_WRITE) === 0);

  function readRvaSlice(rva: number): { view: DataView; offset: number; available: number } | null {
    if (!Number.isSafeInteger(rva) || rva < 0) return null;
    for (const { info, data } of allSections) {
      const offset = rva - info.virtualAddress;
      if (!data || offset < 0 || offset >= info.virtualSize || offset >= data.byteLength) continue;
      return {
        view: new DataView(data),
        offset,
        available: Math.min(info.virtualSize - offset, data.byteLength - offset),
      };
    }
    return null;
  }

  // Parse PE x64 .pdata RUNTIME_FUNCTION table once for fast O(log N) lookup.
  const exceptionDir = image.newHeader.optionalHeaderDataDirectory.get(IMAGE_DIRECTORY_ENTRY_EXCEPTION);
  const pdataSlice = exceptionDir && exceptionDir.virtualAddress > 0 && exceptionDir.size >= 12
    ? readRvaSlice(exceptionDir.virtualAddress)
    : null;
  const pdataCount = pdataSlice ? Math.floor(Math.min(exceptionDir!.size, pdataSlice.available) / 12) : 0;

  function findRuntimeFunction(rva: number): { begin: number; end: number; unwind: number } | null {
    if (!pdataSlice || pdataCount === 0) return null;
    let lo = 0;
    let hi = pdataCount - 1;
    while (lo <= hi) {
      const mid = (lo + hi) >>> 1;
      const off = pdataSlice.offset + mid * 12;
      const begin = pdataSlice.view.getUint32(off, true);
      const fnEnd = pdataSlice.view.getUint32(off + 4, true);
      if (rva < begin) {
        hi = mid - 1;
      } else if (rva >= fnEnd) {
        lo = mid + 1;
      } else {
        const unwind = pdataSlice.view.getUint32(off + 8, true);
        return { begin, end: fnEnd, unwind };
      }
    }
    return null;
  }

  function findCatchFunclets(address: number): CatchFuncletInfo[] {
    const rva = address - base;
    if (rva <= 0 || address >= end) return [];
    const rf = findRuntimeFunction(rva);
    if (!rf) return [];

    let unwindSlice = readRvaSlice(rf.unwind);
    if (!unwindSlice || unwindSlice.available < 4) return [];

    // Follow UNW_FLAG_CHAININFO to the root UNWIND_INFO carrying the language-specific handler.
    for (let chain = 0; chain < 8; chain++) {
      const flags = unwindSlice.view.getUint8(unwindSlice.offset) >>> 3;
      if ((flags & UNW_FLAG_CHAININFO) === 0) break;
      const codes = unwindSlice.view.getUint8(unwindSlice.offset + 2);
      const parentOff = unwindSlice.offset + 4 + ((codes + 1) & ~1) * 2;
      if (parentOff + 12 > unwindSlice.offset + unwindSlice.available) return [];
      const parentUnwindRva = unwindSlice.view.getUint32(parentOff + 8, true);
      unwindSlice = readRvaSlice(parentUnwindRva);
      if (!unwindSlice || unwindSlice.available < 4) return [];
    }

    const flags = unwindSlice.view.getUint8(unwindSlice.offset) >>> 3;
    if ((flags & (UNW_FLAG_EHANDLER | UNW_FLAG_UHANDLER)) === 0) return [];

    const codeCount = unwindSlice.view.getUint8(unwindSlice.offset + 2);
    const handlerDataOff = unwindSlice.offset + 4 + ((codeCount + 1) & ~1) * 2 + 4;
    if (handlerDataOff + 4 > unwindSlice.offset + unwindSlice.available) return [];
    const funcInfoRva = unwindSlice.view.getUint32(handlerDataOff, true);
    if (funcInfoRva === 0) return [];

    const fiSlice = readRvaSlice(funcInfoRva);
    if (!fiSlice || fiSlice.available < 4) return [];

    const funclets = new Map<number, Set<number>>();
    const addFuncletRva = (funcletRva: number, contVas: number[] = []) => {
      if (funcletRva === 0 || funcletRva === rf.begin) return;
      const va = base + funcletRva;
      if (va <= base || va >= end) return;
      // Sanity-check that the target is a real RUNTIME_FUNCTION entry (prevents garbage on non-C++ handlers).
      const targetRf = findRuntimeFunction(funcletRva);
      if (!targetRf || targetRf.begin !== funcletRva) return;
      let conts = funclets.get(va);
      if (!conts) {
        conts = new Set<number>();
        funclets.set(va, conts);
      }
      for (const c of contVas) {
        if (c >= base + rf.begin && c < base + rf.end) conts.add(c);
      }
    };

    try {
      const magic = fiSlice.view.getUint32(fiSlice.offset, true);
      if ((magic & 0xFFFF_FFF0) === 0x1993_0520) {
        // MSVC __CxxFrameHandler3 (FH3) FuncInfo
        if (fiSlice.available < 20) return [];
        const nTryBlocks = fiSlice.view.getUint32(fiSlice.offset + 12, true);
        const dispTryBlockMap = fiSlice.view.getUint32(fiSlice.offset + 16, true);
        if (nTryBlocks === 0 || nTryBlocks > 256 || dispTryBlockMap === 0) return [];
        const tbSlice = readRvaSlice(dispTryBlockMap);
        if (!tbSlice || tbSlice.available < nTryBlocks * 20) return [];
        for (let i = 0; i < nTryBlocks; i++) {
          const tbOff = tbSlice.offset + i * 20;
          const nCatches = tbSlice.view.getInt32(tbOff + 12, true);
          const dispHandlers = tbSlice.view.getUint32(tbOff + 16, true);
          if (nCatches <= 0 || nCatches > 64 || dispHandlers === 0) continue;
          const hSlice = readRvaSlice(dispHandlers);
          if (!hSlice || hSlice.available < nCatches * 20) continue;
          for (let j = 0; j < nCatches; j++) {
            const dispOfHandler = hSlice.view.getUint32(hSlice.offset + j * 20 + 12, true);
            addFuncletRva(dispOfHandler);
          }
        }
      } else {
        // MSVC __CxxFrameHandler4 (FH4) FuncInfo4
        const readCompressed = (slice: { view: DataView; offset: number; available: number }, pos: { at: number }) => {
          const endPos = slice.offset + slice.available;
          if (pos.at >= endPos) throw new RangeError("FH4 EOF");
          const low = slice.view.getUint8(pos.at) & 0xF;
          const len = FH4_COMPRESSED_LENGTH[low];
          if (pos.at + len > endPos || pos.at + len < 4) throw new RangeError("FH4 truncated");
          const val = slice.view.getUint32(pos.at + len - 4, true) >>> FH4_COMPRESSED_SHIFT[low];
          pos.at += len;
          return val;
        };

        const header = fiSlice.view.getUint8(fiSlice.offset);
        // Reject separated/BBT tables whose layouts differ; require TryBlockMap bit (0x10).
        if ((header & 0b110) !== 0 || (header & 0x10) === 0) return [];
        let pos = fiSlice.offset + 1;
        if ((header & 0x08) !== 0) pos += 4; // skip UnwindMap RVA
        if (pos + 4 > fiSlice.offset + fiSlice.available) return [];
        const dispTryBlockMap = fiSlice.view.getUint32(pos, true);
        if (dispTryBlockMap === 0) return [];

        const tbSlice = readRvaSlice(dispTryBlockMap);
        if (!tbSlice) return [];
        const tbPos = { at: tbSlice.offset };
        const tryCount = readCompressed(tbSlice, tbPos);
        if (tryCount === 0 || tryCount > 256) return [];

        for (let i = 0; i < tryCount; i++) {
          readCompressed(tbSlice, tbPos); // tryLow
          readCompressed(tbSlice, tbPos); // tryHigh
          readCompressed(tbSlice, tbPos); // catchHigh
          if (tbPos.at + 4 > tbSlice.offset + tbSlice.available) break;
          const handlerMapRva = tbSlice.view.getUint32(tbPos.at, true);
          tbPos.at += 4;
          if (handlerMapRva === 0) continue;

          const hSlice = readRvaSlice(handlerMapRva);
          if (!hSlice) continue;
          const hPos = { at: hSlice.offset };
          const hCount = readCompressed(hSlice, hPos);
          if (hCount === 0 || hCount > 64) continue;

          for (let j = 0; j < hCount; j++) {
            if (hPos.at >= hSlice.offset + hSlice.available) break;
            const hFlags = hSlice.view.getUint8(hPos.at++);
            if ((hFlags & 0x01) !== 0) readCompressed(hSlice, hPos); // adjectives
            if ((hFlags & 0x02) !== 0) hPos.at += 4; // dispType
            if ((hFlags & 0x04) !== 0) readCompressed(hSlice, hPos); // dispCatchObj
            if (hPos.at + 4 > hSlice.offset + hSlice.available) break;
            const funcletRva = hSlice.view.getUint32(hPos.at, true);
            hPos.at += 4;

            const contCount = (hFlags >>> 4) & 3;
            const contVas: number[] = [];
            for (let k = 0; k < contCount; k++) {
              if ((hFlags & 0x08) !== 0) {
                if (hPos.at + 4 > hSlice.offset + hSlice.available) break;
                contVas.push(base + hSlice.view.getUint32(hPos.at, true));
                hPos.at += 4;
              } else {
                contVas.push(base + rf.begin + readCompressed(hSlice, hPos));
              }
            }
            addFuncletRva(funcletRva, contVas);
          }
        }
      }
    } catch {
      return [];
    }

    return [...funclets.entries()]
      .sort((a, b) => a[0] - b[0])
      .map(([va, conts]) => ({ address: va, continuations: [...conts].sort((a, b) => a - b) }));
  }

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

  return { base, end, isAddress, parseAddress, describeConstant, findCatchFunclets };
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
