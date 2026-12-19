import { dirname, join, resolve } from "@std/path";
import { z } from "zod";
import { httpUrl, loadRepoToolConfigWithRoot, type Override } from "../lib/config.ts";

const directory = import.meta.dirname!;

const positiveInt = z.number().int().positive();

const timeoutsSchema = z.strictObject({
  connectSec: positiveInt.default(30),
  openSec: positiveInt.default(1800),
  beginSec: positiveInt.default(120),
  parseHeadersSec: positiveInt.default(900),
  enumsSec: positiveInt.default(600),
  addressesSec: positiveInt.default(600),
  methodsSec: positiveInt.default(600),
  stringsMetadataSec: positiveInt.default(600),
  pdataSec: positiveInt.default(600),
  finishSec: positiveInt.default(1200),
  saveSec: positiveInt.default(600),
  closeSec: positiveInt.default(300),
  cleanupSec: positiveInt.default(30),
  httpGraceSec: positiveInt.default(300),
});

const sectionSchema = z.strictObject({
  binary: z.string().trim().min(1).nullable().default(null),
  scriptJson: z.string().trim().min(1).nullable().default(null),
  il2cppH: z.string().trim().min(1).nullable().default(null),
  dumpCs: z.string().trim().min(1).nullable().default(null),
  helperScript: z.string().trim().min(1),
  methodBatchSize: positiveInt.default(25000),
  timeouts: timeoutsSchema,
});

const schema = z.object({
  mcp: z.object({
    idaPro: z.object({
      url: httpUrl,
    }),
  }),
  idaDb: sectionSchema,
});

export interface IdaDbTimeouts {
  connectSec: number;
  openSec: number;
  beginSec: number;
  parseHeadersSec: number;
  enumsSec: number;
  addressesSec: number;
  methodsSec: number;
  stringsMetadataSec: number;
  pdataSec: number;
  finishSec: number;
  saveSec: number;
  closeSec: number;
  cleanupSec: number;
  httpGraceSec: number;
}

export interface IdaDbConfig {
  mcpUrl: URL;
  binary: string;
  scriptJson: string;
  il2cppH: string;
  dumpCs: string;
  helperScript: string;
  methodBatchSize: number;
  timeouts: IdaDbTimeouts;
}

function requirePath(value: string | null, key: string): string {
  if (!value) {
    throw new Error(`Missing required configuration path '${key}' (pass via --set ${key}=<path>).`);
  }
  return resolve(value);
}

export async function loadConfig(
  profiles: string[] = [],
  overrides: Override[] = [],
): Promise<IdaDbConfig> {
  const { config: loaded } = await loadRepoToolConfigWithRoot({
    tool: "ida-db",
    startDirectory: directory,
    profiles,
    overrides,
    schema,
    pathAnchors: (root) => ({
      "idaDb.binary": root,
      "idaDb.scriptJson": root,
      "idaDb.il2cppH": root,
      "idaDb.dumpCs": root,
      "idaDb.helperScript": root,
    }),
  });

  const section = loaded.idaDb;
  const binary = requirePath(section.binary, "idaDb.binary");
  const scriptJson = requirePath(section.scriptJson, "idaDb.scriptJson");
  const il2cppH = requirePath(section.il2cppH, "idaDb.il2cppH");
  const dumpCs = section.dumpCs ? resolve(section.dumpCs) : join(dirname(scriptJson), "dump.cs");
  const helperScript = resolve(section.helperScript);

  return {
    mcpUrl: new URL(loaded.mcp.idaPro.url),
    binary,
    scriptJson,
    il2cppH,
    dumpCs,
    helperScript,
    methodBatchSize: section.methodBatchSize,
    timeouts: section.timeouts,
  };
}
