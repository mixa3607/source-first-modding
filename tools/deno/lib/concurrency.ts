export class Semaphore {
  #active = 0;
  readonly #limit: number;
  readonly #waiters: Array<() => void> = [];

  constructor(limit: number) {
    if (!Number.isInteger(limit) || limit < 1) {
      throw new Error(`Semaphore limit must be a positive integer, got ${limit}`);
    }
    this.#limit = limit;
  }

  #createPermit(): Disposable {
    let released = false;
    return {
      [Symbol.dispose]: () => {
        if (released) return;
        released = true;
        this.#release();
      },
    };
  }

  #release(): void {
    const next = this.#waiters.shift();
    if (next) {
      next();
    } else {
      this.#active--;
    }
  }

  #waitForPermit(signal?: AbortSignal): Promise<void> {
    return new Promise<void>((resolveWaiter, rejectWaiter) => {
      const onAcquire = () => {
        signal?.removeEventListener("abort", onAbort);
        resolveWaiter();
      };
      const onAbort = () => {
        const idx = this.#waiters.indexOf(onAcquire);
        if (idx >= 0) this.#waiters.splice(idx, 1);
        rejectWaiter(signal?.reason ?? new DOMException("Aborted", "AbortError"));
      };
      signal?.addEventListener("abort", onAbort, { once: true });
      this.#waiters.push(onAcquire);
    });
  }

  async acquire(signal?: AbortSignal): Promise<Disposable> {
    if (signal?.aborted) throw signal.reason ?? new DOMException("Aborted", "AbortError");
    if (this.#active >= this.#limit) {
      await this.#waitForPermit(signal);
    } else {
      this.#active++;
    }
    return this.#createPermit();
  }

  async tryAcquire(timeoutMs: number): Promise<Disposable | null> {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), timeoutMs);
    try {
      return await this.acquire(controller.signal);
    } catch (error) {
      if (controller.signal.aborted) return null;
      throw error;
    } finally {
      clearTimeout(timer);
    }
  }

  async run<T>(fn: () => Promise<T>, signal?: AbortSignal): Promise<T> {
    if (signal?.aborted) throw signal.reason ?? new DOMException("Aborted", "AbortError");
    if (this.#active >= this.#limit) {
      await this.#waitForPermit(signal);
    } else {
      this.#active++;
    }
    try {
      return await fn();
    } finally {
      this.#release();
    }
  }
}

export async function runWithSlots<T>(
  slotCount: number,
  items: readonly T[],
  worker: (item: T, slotIndex: number) => Promise<void>,
): Promise<void> {
  const count = Math.min(slotCount, items.length);
  if (count <= 0) return;
  let nextIndex = 0;
  const runners = Array.from({ length: count }, async (_, slotIndex) => {
    while (nextIndex < items.length) {
      const current = nextIndex++;
      await worker(items[current], slotIndex);
    }
  });
  await Promise.all(runners);
}
