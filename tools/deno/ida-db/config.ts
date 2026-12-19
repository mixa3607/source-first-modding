import { dirname, join } from "@std/path";
import { z } from "zod";
import { httpUrl, loadRepoToolConfig, type Override } from "../lib/config.ts";

const directory = import.meta.dirname!;

const positiveInt = z.number().int().positive();

const timeoutsSchema = z.strictObject({
  connectSec: positiveInt,
  openSec: positiveInt,
  beginSec: positiveInt,
  parseHeadersSec: positiveInt,
  enumsSec: positiveInt,
  addressesSec: positiveInt,
  methodsSec: positiveInt,
  stringsMetadataSec: positiveInt,
  pdataSec: positiveInt,
  finishSec: positiveInt,
  saveSec: positiveInt,
  closeSec: positiveInt,
  cleanupSec: positiveInt,
  httpGraceSec: positiveInt,
});

const sectionSchema = z.strictObject({
  binary: z.string().trim().min(1).nullable().default(null),
  scriptJson: z.string().trim().min(1).nullable().default(null),
  il2cppH: z.string().trim().min(1).nullable().default(null),
  il2cppDb: z.string().trim().min(1).nullable().default(null),
  helperScript: z.string().trim().min(1),
  methodBatchSize: positiveInt,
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

export type IdaDbTimeouts = z.infer<typeof timeoutsSchema>;

export interface IdaDbConfig {
  mcpUrl: URL;
  binary: string;
  scriptJson: string;
  il2cppH: string;
  il2cppDb: string;
  helperScript: string;
  methodBatchSize: number;
  timeouts: IdaDbTimeouts;
}

function requirePath(value: string | null, key: string): string {
  if (!value) {
    throw new Error(`Missing required configuration path '${key}' (pass via --set ${key}=<path>).`);
  }
  return value;
}

export async function loadConfig(
  profiles: string[] = [],
  overrides: Override[] = [],
): Promise<IdaDbConfig> {
  const loaded = await loadRepoToolConfig({
    tool: "ida-db",
    startDirectory: directory,
    profiles,
    overrides,
    schema,
    pathAnchors: (root) => ({
      "idaDb.binary": root,
      "idaDb.scriptJson": root,
      "idaDb.il2cppH": root,
      "idaDb.il2cppDb": root,
      "idaDb.helperScript": root,
    }),
  });

  const section = loaded.idaDb;
  const binary = requirePath(section.binary, "idaDb.binary");
  const scriptJson = requirePath(section.scriptJson, "idaDb.scriptJson");
  const il2cppH = requirePath(section.il2cppH, "idaDb.il2cppH");
  const il2cppDb = section.il2cppDb ?? join(dirname(scriptJson), "il2cpp.sqlite");

  return {
    mcpUrl: new URL(loaded.mcp.idaPro.url),
    binary,
    scriptJson,
    il2cppH,
    il2cppDb,
    helperScript: section.helperScript,
    methodBatchSize: section.methodBatchSize,
    timeouts: section.timeouts,
  };
}
