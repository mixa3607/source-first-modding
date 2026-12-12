import { assertEquals, assertRejects } from "@std/assert";
import { join } from "@std/path";
import { createExclusiveDir, sanitizeName, writeNewText } from "../../lib/paths.ts";

Deno.test("output creation refuses to overwrite an existing batch", async () => {
  const root = await Deno.makeTempDir({ prefix: "class-reconstruct-paths-" });
  try {
    const batch = await createExclusiveDir(root, "batch");
    await writeNewText(join(batch, "summary.json"), "first");
    await assertRejects(() => createExclusiveDir(root, "batch"), Deno.errors.AlreadyExists);
    await assertRejects(() => writeNewText(join(batch, "summary.json"), "second"), Deno.errors.AlreadyExists);
    assertEquals(await Deno.readTextFile(join(batch, "summary.json")), "first");
  } finally {
    await Deno.remove(root, { recursive: true });
  }
});

Deno.test("output directory names cannot escape their parent", async () => {
  const root = await Deno.makeTempDir({ prefix: "class-reconstruct-paths-" });
  try {
    await assertRejects(() => createExclusiveDir(root, "../escape"), Error);
    await assertRejects(() => createExclusiveDir(root, "a/b"), Error);
  } finally {
    await Deno.remove(root, { recursive: true });
  }
  assertEquals(sanitizeName("Namespace.Type<T>"), "Namespace.Type_T");
});
