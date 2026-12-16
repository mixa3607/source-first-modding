# Recovered IL assemblies

Run from the repository root:

```bash
./extracted/cpp2il/extract.sh
```

Requires Bash, Python 3.11+, the installed
[Cpp2IL recovery fork](../../vendor/cpp2il/README.md), and the database and
running IDA MCP server described in [IDA Pro database](../ida-db/README.md).
If the database is missing, run its extraction recipe first.

The recipe exports required hints from a disposable copy of the IDA database
and passes them to Cpp2IL with the verified `original/files/` game baseline.
`IDA_MCP_URL` overrides the IDA MCP endpoint.

`output/` contains the recovered assemblies, `recovery-report.json` (per-method
recovery diagnostics consumed by `sfm-tools reconstruct triage` and
`mcp-reconstruct`), and `extract.log` with both the IDA export summary and the
Cpp2IL log.

Recovered IL is not the original source and may contain invalid or incomplete
method bodies. Successful extraction does not establish semantic correctness.
For C# decompilation, see [Decompiled C#](../decompiled-cs/README.md) and
[`vendor/ilspy/`](../../vendor/ilspy/README.md).
Generated assembly hashes may vary between runs.
