import { emptyWorkerSummary, type WorkerSummary } from "../lib/opencode/batch.ts";
import type { WorkerMetrics } from "../lib/opencode/process.ts";
import type { ClassPolishConfig } from "./config.ts";
import type { VerificationAttempt } from "./mcp_server.ts";
import type { ApplyResult } from "./sfm_polish.ts";

export type PolishTaskStatus = "passed" | "verify-failed" | "infra-failed" | "not-run";

export interface PolishTaskResult {
  index: number;
  relativePath: string;
  primaryType: string;
  directory: string;
  status: PolishTaskStatus;
  finishedAt: string;
  durationMs: number;
  uninformativeCandidates: number;
  neighborCount: number;
  incomingNeighborCount: number;
  appliedRenames: number;
  appliedComments: number;
  rejectedAttempts: number;
  attempts: VerificationAttempt[];
  checkedInstructions: number;
  error?: string;
  worker: WorkerSummary;
  finalVerify?: {
    passed: boolean;
    validationErrors: string[];
    compileErrors: string[];
    ilDiffs: ApplyResult["ilDiffs"];
  };
}

export interface PolishBatchSummary {
  schemaVersion: 1;
  batchId: string;
  assembly: string;
  batchDirectory: string;
  status: "passed" | "failed" | "aborted";
  startedAt: string;
  finishedAt: string;
  durationMs: number;
  model: string;
  concurrency: number;
  verifyConcurrency: number;
  steps: number;
  counts: {
    passed: number;
    verifyFailed: number;
    infraFailed: number;
    notRun: number;
  };
  totals: {
    uninformativeCandidates: number;
    appliedRenames: number;
    appliedComments: number;
    rejectedAttempts: number;
    tokens: WorkerMetrics["tokens"];
    cost: number;
  };
  tasks: PolishTaskResult[];
}

export function buildPolishSummary(options: {
  config: ClassPolishConfig;
  assembly: string;
  batchId: string;
  batchDirectory: string;
  startedMs: number;
  startedAt: string;
  aborted: boolean;
  results: PolishTaskResult[];
}): PolishBatchSummary {
  const { config, results } = options;
  const finishedMs = Date.now();
  const counts = {
    passed: results.filter((r) => r.status === "passed").length,
    verifyFailed: results.filter((r) => r.status === "verify-failed").length,
    infraFailed: results.filter((r) => r.status === "infra-failed").length,
    notRun: results.filter((r) => r.status === "not-run").length,
  };

  return {
    schemaVersion: 1,
    batchId: options.batchId,
    assembly: options.assembly,
    batchDirectory: options.batchDirectory,
    status: options.aborted ? "aborted" : counts.passed === results.length ? "passed" : "failed",
    startedAt: options.startedAt,
    finishedAt: new Date(finishedMs).toISOString(),
    durationMs: finishedMs - options.startedMs,
    model: config.model,
    concurrency: config.concurrency,
    verifyConcurrency: config.verifyConcurrency,
    steps: config.steps,
    counts,
    totals: {
      uninformativeCandidates: results.reduce((s, r) => s + r.uninformativeCandidates, 0),
      appliedRenames: results.reduce((s, r) => s + r.appliedRenames, 0),
      appliedComments: results.reduce((s, r) => s + r.appliedComments, 0),
      rejectedAttempts: results.reduce((s, r) => s + r.rejectedAttempts, 0),
      tokens: {
        input: results.reduce((s, r) => s + r.worker.tokens.input, 0),
        output: results.reduce((s, r) => s + r.worker.tokens.output, 0),
        reasoning: results.reduce((s, r) => s + r.worker.tokens.reasoning, 0),
        cacheRead: results.reduce((s, r) => s + r.worker.tokens.cacheRead, 0),
      },
      cost: results.reduce((s, r) => s + r.worker.cost, 0),
    },
    tasks: results,
  };
}

export function classifyPolishTask(
  outcome: {
    started: boolean;
    exitCode: number | null;
    timedOut: boolean;
    aborted: boolean;
    fatalProviderError?: string;
    error?: string;
  },
  finalResult: { passed: boolean } | undefined,
  verifyError: string | undefined,
): { status: PolishTaskStatus; error?: string } {
  let error = outcome.error ?? verifyError;
  if (outcome.fatalProviderError) {
    return { status: "infra-failed", error: outcome.fatalProviderError };
  }
  if (outcome.aborted) {
    return { status: outcome.started ? "infra-failed" : "not-run", ...(error ? { error } : {}) };
  }
  if (verifyError || !outcome.started || outcome.timedOut || outcome.exitCode !== 0) {
    return { status: "infra-failed", ...(error ? { error } : {}) };
  }
  if (finalResult?.passed) {
    return { status: "passed", ...(error ? { error } : {}) };
  }
  error ??= "Final IL verification failed";
  return { status: "verify-failed", error };
}

export function buildNotRunResult(
  index: number,
  relativePath: string,
  primaryType: string,
  directory: string,
  reason?: string,
): PolishTaskResult {
  const error = reason ?? "Batch was stopped before this task started";
  return {
    index,
    relativePath,
    primaryType,
    directory,
    status: "not-run",
    finishedAt: new Date().toISOString(),
    durationMs: 0,
    uninformativeCandidates: 0,
    neighborCount: 0,
    incomingNeighborCount: 0,
    appliedRenames: 0,
    appliedComments: 0,
    rejectedAttempts: 0,
    attempts: [],
    checkedInstructions: 0,
    error,
    worker: emptyWorkerSummary({ aborted: true, error }),
  };
}
