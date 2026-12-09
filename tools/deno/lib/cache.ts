export function memoizeAsync<Args extends unknown[], Result>(
  fn: (...args: Args) => Promise<Result>,
  getKey: (...args: Args) => string,
): (...args: Args) => Promise<Result> {
  const cache = new Map<string, Promise<Result>>();
  return (...args: Args): Promise<Result> => {
    const key = getKey(...args);
    const existing = cache.get(key);
    if (existing !== undefined) return existing;
    const pending = fn(...args).catch((error) => {
      cache.delete(key);
      throw error;
    });
    cache.set(key, pending);
    return pending;
  };
}
