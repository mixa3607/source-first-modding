import { TextLineStream } from "@std/streams";

export interface ProcessTerminator {
  stop(): void;
  clear(): void;
}

export async function drainTextLines(
  stream: ReadableStream<Uint8Array>,
  onLine: (line: string) => void,
): Promise<void> {
  const lines = stream
    .pipeThrough(new TextDecoderStream())
    .pipeThrough(new TextLineStream({ allowCR: true }));
  try {
    for await (const line of lines) {
      onLine(line);
    }
  } catch {
    // Ignore stream close errors during shutdown.
  }
}

export function createProcessTerminator(child: Deno.ChildProcess, graceMs = 5_000): ProcessTerminator {
  let killTimer: ReturnType<typeof setTimeout> | undefined;
  return {
    stop() {
      try {
        child.kill("SIGTERM");
      } catch {
        return;
      }
      killTimer ??= setTimeout(() => {
        try {
          child.kill("SIGKILL");
        } catch {
          // Process already exited.
        }
      }, graceMs);
    },
    clear() {
      if (killTimer !== undefined) {
        clearTimeout(killTimer);
        killTimer = undefined;
      }
    },
  };
}

export async function withTimeout<T>(promise: Promise<T>, timeoutMs: number, message: string): Promise<T> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    return await Promise.race([
      promise,
      new Promise<never>((_, reject) => {
        timer = setTimeout(() => reject(new Error(message)), timeoutMs);
      }),
    ]);
  } finally {
    if (timer !== undefined) clearTimeout(timer);
  }
}
